using DBADashGUI.Charts;
using DBADashSharedGUI;
using LiveChartsCore;
using LiveChartsCore.Defaults;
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
    /// <summary>A series or slice of a chart.  Share is the fraction of the pie</summary>
    public record ReportChartLegendItem(string Name, string HtmlColor, double? Share);

    /// <summary>A report's chart and the data to draw it with.  Dates are in the report's time zone</summary>
    public record ReportChart(string Title, DataTable Table, ChartConfigurationBase Config, IReadOnlyList<ChartOverlayData> Overlays = null)
    {
        /// <summary>Drawn at twice the size, so it's sharp on a high DPI screen</summary>
        private const int Scale = 2;
        private const float FontSize = 12;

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
                .Where(c => (c.Cartesian != null || c.Pie != null) && Table(c.TableIndex) != null && (c.HideWhenParameterSet == null || !set.Contains(c.HideWhenParameterSet)))
                .Select(c => new ReportChart(
                    c.Title,
                    Table(c.TableIndex),
                    c.Cartesian == null ? c.Pie : c.BindXAxisToDateRange ? BindXAxis(c.Cartesian, Table(c.TableIndex), from, to) : c.Cartesian,
                    c.Overlays?.Where(o => o.Overlay != null && Table(o.TableIndex) != null).Select(o => new ChartOverlayData(o.Overlay, Table(o.TableIndex))).ToList()))
                .ToList();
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
        public (byte[] Png, List<ReportChartLegendItem> Legend) Render(int width, int height, System.Drawing.Color? text = null, System.Drawing.Color? background = null)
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

            using var surface = SKSurface.Create(new SKImageInfo(width * Scale, height * Scale));
            surface.Canvas.Clear(back);
            surface.Canvas.Scale(Scale);
            chart.DrawOnCanvas(surface.Canvas);
            using var image = surface.Snapshot();
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            return (data.ToArray(), GetLegend(series));
        }

        /// <summary>
        /// There are no tooltips in an email, so a legend that's hidden in the app is needed to tell the series apart.  The colours are only set
        /// once the chart has been drawn.
        /// </summary>
        private List<ReportChartLegendItem> GetLegend(List<ISeries> series)
        {
            if (Config.LegendPosition == LegendPosition.Hidden && series.Count <= 1) return new List<ReportChartLegendItem>();
            static double? Value(ISeries s) => (s as PieSeries<ObservableValue>)?.Values?.Sum(v => v.Value ?? 0);
            var total = series.Sum(Value);
            return series.Where(s => s.IsVisibleAtLegend).Select(s => new ReportChartLegendItem(s.Name ?? "", GetHtmlColor(s), total > 0 ? Value(s) / total : null)).ToList();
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
