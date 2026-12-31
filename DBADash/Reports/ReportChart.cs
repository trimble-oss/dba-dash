using DBADash.PerformanceInsights;
using DBADashGUI.Charts;
using DBADashSharedGUI;
using LiveChartsCore;
using LiveChartsCore.Defaults;
using LiveChartsCore.Kernel;
using LiveChartsCore.Kernel.Drawing;
using LiveChartsCore.Kernel.Sketches;
using LiveChartsCore.Measure;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using LiveChartsCore.SkiaSharpView.SKCharts;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;

namespace DBADash.Reports
{
    /// <summary>A report's chart and the data to draw it with.  Dates are in the report's time zone</summary>
    public record ReportChart(string Title, DataTable Table, ChartConfigurationBase Config, IReadOnlyList<ChartOverlayData> Overlays = null)
    {
        /// <summary>Which of the layout's charts it is, or null if it isn't from a layout</summary>
        public int? LayoutIndex { get; init; }

        /// <summary>What a baseline can be drawn of on it, or null.  See <see cref="PerformanceBaseline"/></summary>
        public BaselineMeasure Baseline { get; init; }

        /// <summary>Drawn at twice the size, so it's sharp on a high DPI screen</summary>
        private const int Scale = 2;
        private const float FontSize = 12;
        /// <summary>A smaller slice of a pie doesn't have space for its label</summary>
        private const double MinLabelledShare = 0.05;

        /// <summary>
        /// The charts of a report's layout, from its results (without any insights).  Leaves out a chart whose result isn't there, and any
        /// the app leaves out for the parameters the report runs with.
        /// </summary>
        public static List<ReportChart> FromLayout(ReportLayout layout, IReadOnlyList<DataTable> tables, ScheduledReportOptions options, DateTime from, DateTime to)
        {
            DataTable Table(int index) => index >= 0 && index < tables.Count ? tables[index] : null;
            var set = options.Parameters.Where(p => p.Value != null).Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (options.InstanceID.HasValue) set.Add("@InstanceID");
            if (options.DatabaseID.HasValue) set.Add("@DatabaseID");
            return (layout.Charts ?? new List<ReportChartLayout>())
                .Select((chart, index) => (Chart: chart, Index: index))
                .Where(c => IsFor(c.Chart, Table(c.Chart.TableIndex)) && (c.Chart.HideWhenParameterSet == null || !set.Contains(c.Chart.HideWhenParameterSet)))
                .Select(c => FromLayout(c.Chart) with { LayoutIndex = c.Index })
                .ToList();

            ReportChart FromLayout(ReportChartLayout c) => new(
                    c.Title,
                    Table(c.TableIndex),
                    c.Cartesian == null ? c.Pie : c.BindXAxisToDateRange ? BindXAxis(c.Cartesian, Table(c.TableIndex), from, to) : c.Cartesian,
                    c.Overlays?.Where(o => o.Overlay != null && Table(o.TableIndex) != null).Select(o => new ChartOverlayData(o.Overlay, Table(o.TableIndex))).ToList());
        }

        /// <summary>
        /// Whether the table is what the chart is of.  A procedure can return a message in place of its results, such as that the collection isn't
        /// enabled, which is shown as a table.
        /// </summary>
        private static bool IsFor(ReportChartLayout chart, DataTable table)
        {
            if (table == null) return false;
            // A slice for each of the columns there are, rather than for each category
            if (chart.Cartesian == null && chart.Pie?.MetricColumns is { Length: > 0 } columns) return columns.Any(table.Columns.Contains);
            return (chart.Cartesian?.XColumn ?? chart.Pie?.CategoryColumn) is { } column && table.Columns.Contains(column);
        }

        /// <summary>Draws the chart over the report's period.  The first point can be before it, as a group of dates has the time it starts</summary>
        private static ChartConfiguration BindXAxis(ChartConfiguration config, DataTable table, DateTime from, DateTime to)
        {
            var first = table.Columns.Contains(config.XColumn) ? table.Rows.Cast<DataRow>().Min(r => r[config.XColumn] as DateTime?) : null;
            return config with { XAxisMin = first < from ? first : from, XAxisMax = to, FixXAxisToRange = true };
        }

        public bool HasData => Table.Rows.Count > 0 || Overlays?.Any(o => o.Table.Rows.Count > 0) == true;

        /// <summary>
        /// The chart as an image and its legend, for the email to show as text.  Drawn on the chart, a legend of long names (the text of queries)
        /// leaves no space for the chart itself.
        /// </summary>
        /// <param name="text">The colour of the text.  Null for the colours of an email</param>
        /// <param name="background">What the chart is drawn on</param>
        /// <param name="withPoints">Include what tooltips need</param>
        /// <param name="scale">Pixels in the image for each of the size asked for.  Text is sharpest at what the screen has</param>
        /// <param name="canOpen">Whether there is something to open for a row.  Null if nothing can be</param>
        public ReportChartImage Render(int width, int height, System.Drawing.Color? text = null, System.Drawing.Color? background = null, bool withPoints = false, double scale = Scale, Func<DataRow, bool> canOpen = null)
        {
            var back = background is { } color ? Skia(color) : SKColors.White;
            var style = new ChartTextStyle
            {
                Paint = new SolidColorPaint(Skia(text ?? DashColors.TrimbleBlueDark)),
                LabelFontSize = FontSize,
                NameFontSize = FontSize,
                FormatDate = FormatDate
            };
            List<ISeries> series;
            InMemorySkiaSharpChart chart;
            if (Config is PieChartConfiguration pie)
            {
                series = ChartBuilder.BuildPie(Table, pie);
                SetPieLabels(series, pie);
                if (pie.InnerRadius.HasValue) ChartBuilder.SetInnerRadius(series, pie.InnerRadius.Value, width, height);
                chart = new SKPieChart { Series = series, LegendPosition = LegendPosition.Hidden };
            }
            else
            {
                (series, var xAxes, var yAxes) = ChartBuilder.BuildCartesian(Table, (ChartConfiguration)Config, style, Overlays);
                // More than one set of lines, each at a different scale, is hard to read
                foreach (var axis in yAxes.Skip(1)) axis.ShowSeparatorLines = false;
                chart = new SKCartesianChart { Series = series, XAxes = xAxes, YAxes = yAxes, LegendPosition = LegendPosition.Hidden };
            }
            chart.Width = width;
            chart.Height = height;
            chart.Background = back;

            using var surface = SKSurface.Create(new SKImageInfo((int)Math.Round(width * scale), (int)Math.Round(height * scale)));
            surface.Canvas.Clear(back);
            surface.Canvas.Scale((float)scale);
            chart.DrawOnCanvas(surface.Canvas);
            using var image = surface.Snapshot();
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            var rows = new List<DataRow>();
            return new ReportChartImage(data.ToArray(), GetLegend(series), withPoints ? GetPoints(series, chart, width, height, canOpen, rows) : null, rows);
        }

        /// <summary>
        /// The app's labels have the name, size and share of a slice, which overlap at the size these are drawn.  The names and sizes are in the
        /// legend instead.
        /// </summary>
        private static void SetPieLabels(List<ISeries> series, PieChartConfiguration pie)
        {
            if (pie.DataLabelMode == PieLabelMode.None) return;
            var slices = series.OfType<PieSeries<ObservableValue>>().ToList();
            var total = slices.Sum(SliceValue);
            foreach (var slice in slices)
            {
                var value = SliceValue(slice);
                var share = total > 0 ? value / total : 0;
                slice.DataLabelsSize = FontSize;
                slice.DataLabelsFormatter = _ => pie.DataLabelMode == PieLabelMode.ValueOnly ? ChartBuilder.FormatPieValue(value, pie) : share.ToString("0.0%", CultureInfo.InvariantCulture);
                if (share < MinLabelledShare) slice.DataLabelsPaint = null;
            }
        }

        private static double SliceValue(PieSeries<ObservableValue> slice) => slice.Values?.Sum(v => v.Value ?? 0) ?? 0;

        /// <summary>Where the points were drawn, and what the app's tooltips say about them.  Only known once the chart has been drawn</summary>
        /// <param name="rows">Has what each point that can be opened is of added to it</param>
        private ReportChartPoints GetPoints(List<ISeries> series, InMemorySkiaSharpChart chart, int width, int height, Func<DataRow, bool> canOpen, List<DataRow> rows)
        {
            var sources = canOpen == null ? null : new ChartSourceRows(Table, Config, Overlays);
            int? Id(ISeries of, double x, double y)
            {
                if (sources?.Find(of, x, y) is not { } row || !canOpen(row)) return null;
                rows.Add(row);
                return rows.Count - 1;
            }
            var core = ((IChartView)chart).CoreChart;
            var points = series.Select((s, i) => (Series: s, Index: i, Points: s.Fetch(core).Where(p => !p.IsEmpty).ToList())).ToList();
            var groups = new List<ReportChartPointGroup>();
            ReportChartPie pie = null;
            if (chart is SKCartesianChart cartesian)
            {
                var xAxis = cartesian.XAxes.First();
                var yAxes = cartesian.YAxes.ToList();
                var steps = points.Where(p => ChartBuilder.GetOverlay(p.Series)?.IsSteps == true).ToList();
                foreach (var group in points.Except(steps).SelectMany(s => s.Points.Select(p => (s.Series, s.Index, Point: p))).GroupBy(p => p.Point.Coordinate.SecondaryValue).OrderBy(g => g.Key))
                {
                    var items = new List<ReportChartPoint>();
                    ReportChartPoint Item(ISeries s, int index, double value, double from, double to)
                    {
                        var axis = (s as ICartesianSeries)?.ScalesYAt ?? 0;
                        double Pixel(double y) => Math.Round(cartesian.ScaleDataToPixels(new LiveChartsCore.Drawing.LvcPointD(group.Key, y), 0, axis).Y, 1);
                        var (y1, y2) = (Pixel(from), Pixel(to));
                        return new ReportChartPoint(index, axis < yAxes.Count && yAxes[axis].Labeler is { } labeler ? labeler(value) : value.ToString("N2"), Math.Min(y1, y2), Math.Max(y1, y2), Id(s, group.Key, value));
                    }
                    // The chart's own series first, as in the app
                    foreach (var (s, index, point) in group.OrderBy(p => ChartBuilder.IsOverlaySeries(p.Series)))
                    {
                        var value = point.Coordinate.PrimaryValue;
                        if (point.StackedValue != null && value == 0) continue; // There is nothing of it to point at
                        var (from, to) = point.StackedValue is { } stack ? (stack.Start, stack.End) : s is IBarSeries ? (0, value) : (value, value);
                        items.Add(Item(s, index, value, from, to));
                    }
                    if (items.Count == 0) continue;
                    foreach (var (s, index, ends) in steps)
                    {
                        if (StepAt(ends, group.Key) is { } value) items.Add(Item(s, index, value, value, value));
                    }
                    var x = Math.Round(cartesian.ScaleDataToPixels(new LiveChartsCore.Drawing.LvcPointD(group.Key, 0), 0, 0).X, 1);
                    groups.Add(new ReportChartPointGroup(x, XLabel(group.Key, xAxis), items));
                }
            }
            else
            {
                foreach (var (s, index, slicePoints) in points)
                {
                    foreach (var point in slicePoints)
                    {
                        if (point.Context.HoverArea is not SemicircleHoverArea area) continue;
                        // Radius is the width of the whole pie
                        pie ??= new ReportChartPie(area.CenterX, area.CenterY, area.InnerRadius, area.Radius / 2, new List<ReportChartSlice>());
                        pie.Slices.Add(new ReportChartSlice(index, s.GetPrimaryToolTipText(point), area.StartAngle, area.EndAngle, Id(s, 0, 0)));
                    }
                }
            }
            return new ReportChartPoints(width, height, series.Select(s => s.Name ?? "Value").ToList(), series.Select(GetHtmlColor).ToList(), groups, pie);
        }

        /// <summary>The value of the flat line that is over a place on the X axis.  Where one ends and the next starts, it's the next</summary>
        private static double? StepAt(List<ChartPoint> ends, double x)
        {
            double? value = null;
            for (var i = 0; i + 1 < ends.Count; i += 2)
            {
                if (x >= ends[i].Coordinate.SecondaryValue && x <= ends[i + 1].Coordinate.SecondaryValue) value = ends[i].Coordinate.PrimaryValue;
            }
            return value;
        }

        private static string XLabel(double value, ICartesianAxis axis)
        {
            var index = Math.Round(value);
            if (axis.Labels is { Count: > 0 } labels) return index >= 0 && index < labels.Count ? labels[(int)index] : string.Empty;
            // Dates are ticks.  Any other number that large isn't likely
            return value >= DateTime.UnixEpoch.Ticks && value < DateTime.MaxValue.Ticks
                ? new DateTime((long)value).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                : value.ToString("G6", CultureInfo.CurrentCulture);
        }

        /// <summary>
        /// There are no tooltips in an email, so a legend that's hidden in the app is needed to tell the series apart.  The colours are only set
        /// once the chart has been drawn.
        /// </summary>
        private List<ReportChartLegendItem> GetLegend(List<ISeries> series)
        {
            if (Config.LegendPosition == LegendPosition.Hidden && series.Count <= 1) return new List<ReportChartLegendItem>();
            static double? Value(ISeries s) => s is PieSeries<ObservableValue> slice ? SliceValue(slice) : null;
            var sizes = Config is PieChartConfiguration { DataLabelMode: PieLabelMode.ValueAndPercent or PieLabelMode.ValueOnly } pie ? pie : null;
            var total = series.Sum(Value);
            return series.Where(s => s.IsVisibleAtLegend).Select(s => new ReportChartLegendItem(s.Name ?? "", GetHtmlColor(s), total > 0 ? Value(s) / total : null,
                sizes != null && Value(s) is { } size ? ChartBuilder.FormatPieValue(size, sizes) : null)).ToList();
        }

        /// <summary>A line's fill is translucent, or it doesn't have one, so it's the stroke that has the colour</summary>
        private static string GetHtmlColor(ISeries series)
        {
            var colors = series is IStrokedAndFilled filled ? new[] { filled.Fill, filled.Stroke }.OfType<SolidColorPaint>().Select(p => p.Color).ToList() : new List<SKColor>();
            var color = colors.OrderByDescending(c => c.Alpha).FirstOrDefault(SKColors.Gray);
            return $"#{color.Red:X2}{color.Green:X2}{color.Blue:X2}";
        }

        /// <summary>The same wherever the service runs, and not to be read as a different day</summary>
        private static string FormatDate(DateTime date, TimeSpan duration) =>
            date.ToString(duration.TotalDays switch { <= 1 => "HH:mm", < 7 => "ddd HH:mm", <= 365 => "d MMM", _ => "d MMM yyyy" }, CultureInfo.InvariantCulture);

        private static SKColor Skia(System.Drawing.Color color) => new(color.R, color.G, color.B);
    }
}
