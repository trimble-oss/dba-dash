using LiveChartsCore;
using LiveChartsCore.Defaults;
using LiveChartsCore.Kernel.Sketches;
using LiveChartsCore.Painting;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Drawing.Geometries;
using LiveChartsCore.SkiaSharpView.Painting;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;

namespace DBADashGUI.Charts
{
    /// <summary>The text of a chart: its axes and legend</summary>
    public class ChartTextStyle
    {
        public SolidColorPaint Paint { get; init; }
        public float LabelFontSize { get; init; }
        public float NameFontSize { get; init; }

        /// <summary>The label for a date on an axis that covers the period</summary>
        public Func<DateTime, TimeSpan, string> FormatDate { get; init; } = (date, duration) => ChartBuilder.FormatDateForChartLabel(date, duration);
    }

    /// <summary>
    /// Turns a table and its <see cref="ChartConfiguration"/> into the series and axes of a chart.  Has no user interface, so the app's chart
    /// controls (ChartHelper) and the charts in emailed reports are drawn the same way.
    /// </summary>
    public static class ChartBuilder
    {
        /// <summary>The series and axes of a cartesian chart</summary>
        public static (List<ISeries> Series, Axis[] XAxes, Axis[] YAxes) BuildCartesian(DataTable dt, ChartConfiguration config, ChartTextStyle style, IReadOnlyList<ChartOverlayData> overlays = null)
        {
            ValidateConfiguration(dt, config);

            var series = CreateSeriesFromDataTable(dt, config, out var categories);

            // Determine X axis kind to create appropriate axes
            var xKind = DetectXAxisKind(dt, config.XColumn);
            var overlaySeries = CreateOverlaySeries(overlays, config, xKind);
            // The axis spans the overlays too, but the date unit (the width of a column) is the chart's own
            var allSeries = series.Concat(overlaySeries.SelectMany(o => o.Series)).ToList();

            // Only extract date range from series if not fully specified in config
            DateTime minDate, maxDate;
            if (config.XAxisMin.HasValue && config.XAxisMax.HasValue)
            {
                minDate = config.XAxisMin.Value;
                maxDate = config.XAxisMax.Value;
            }
            else
            {
                (minDate, maxDate) = GetDateRangeFromSeries(allSeries);
                minDate = config.XAxisMin ?? minDate;
                maxDate = config.XAxisMax ?? maxDate;
            }

            Axis[] xAxes;
            if (xKind == XAxisKind.DateTime)
            {
                var unit = CalculateDateUnit(minDate, maxDate, config.ChartType, series, config);
                // Only a chart that asked for it gets the right hand edge pinned as well - see FixXAxisToRange.
                var fixToRange = config.FixXAxisToRange && config.XAxisMin.HasValue && config.XAxisMax.HasValue;
                xAxes = CreateXAxes(unit, style, minDate, maxDate, config.XAxisLabel, fixToRange);
            }
            else if (xKind == XAxisKind.Numeric)
            {
                var xAxis = new Axis
                {
                    LabelsPaint = style.Paint,
                    TextSize = style.LabelFontSize,
                    Name = config.XAxisLabel
                };
                xAxes = new Axis[] { xAxis };
            }
            else
            {
                // Category axis: set labels from extracted categories if available
                var xAxis = new Axis
                {
                    LabelsPaint = style.Paint,
                    TextSize = style.LabelFontSize,
                    Labels = categories ?? Array.Empty<string>(),
                    Name = config.XAxisLabel
                };
                xAxes = new Axis[] { xAxis };
            }

            var yAxes = CreateYAxes(config, style);
            ApplyYAxisMinimumMax(yAxes, dt, config);

            // An overlay with an axis of its own gets it after the chart's axes, so the chart's axis indexes
            // are the same with or without overlays.
            var allYAxes = yAxes.ToList();
            foreach (var (overlay, overlaySeriesList) in overlaySeries)
            {
                if (overlay.YAxis == null)
                {
                    var named = overlay.YAxisName == null ? -1 : Array.FindIndex(config.YAxes ?? Array.Empty<YAxisConfiguration>(), a => a.Name == overlay.YAxisName);
                    foreach (var s in overlaySeriesList.Where(_ => named > 0)) SetScalesYAt(s, named);
                    continue;
                }
                var axis = CreateYAxis(overlay.YAxis, style);
                // The chart's own axis draws the grid.  A second set of lines at a different scale is noise.
                axis.ShowSeparatorLines = false;
                allYAxes.Add(axis);
                foreach (var s in overlaySeriesList)
                {
                    SetScalesYAt(s, allYAxes.Count - 1);
                }
            }

            // Assign series to Y-axes
            // Priority: ColumnAxisNames (name-based) > MetricColumnAxisMap (index-based)
            if (config.ColumnAxisNames != null && config.MetricColumns != null)
            {
                AssignSeriesToYAxesByName(series, config, yAxes);
            }
            else if (config.MetricColumnAxisMap != null && config.MetricColumns != null)
            {
                AssignSeriesToYAxes(series, config);
            }

            return (allSeries, xAxes, allYAxes.ToArray());
        }

        /// <summary>The rows and columns to lay charts out in, given either or neither</summary>
        public static (int rows, int columns) CalculateLayout(int chartCount, int? rows = null, int? columns = null)
        {
            if (columns.HasValue && columns.Value > 0)
            {
                columns = Math.Min(columns.Value, chartCount);
                columns = Math.Max(1, columns.Value);
                rows = (chartCount + columns.Value - 1) / columns.Value;
                return (rows.Value, columns.Value);
            }
            if (rows.HasValue && rows.Value > 0)
            {
                rows = Math.Min(rows.Value, chartCount);
                rows = Math.Max(1, rows.Value);
                columns = (chartCount + rows.Value - 1) / rows.Value;
                return (rows.Value, columns.Value);
            }
            // Determine layout: 1 col for up to 3 charts, 2 cols for 4-6, 3 cols for 7+.
            columns = chartCount <= 3 ? 1 : (chartCount <= 6 ? 2 : 3);
            rows = (chartCount + columns - 1) / columns;
            return (rows.Value, columns.Value);
        }

        /// <summary>
        /// The slices of a pie chart.  Supports either MetricColumns (each column becomes a slice summed across rows),
        /// CategoryColumn+ValueColumn (group by category and sum values), or
        /// CategoryColumn with CountRows=true (group by category and count rows).
        /// </summary>
        public static List<ISeries> BuildPie(DataTable dt, PieChartConfiguration config)
        {
            ArgumentNullException.ThrowIfNull(dt);
            ArgumentNullException.ThrowIfNull(config);

            // High-level validation
            config.Validate();

            // Build raw slices as (name, value) pairs first
            var slices = new List<(string name, double value)>();

            // MetricColumns mode: each metric column becomes one slice (aggregated across rows)
            if (config.MetricColumns != null && config.MetricColumns.Length > 0)
            {
                foreach (var metricCol in config.MetricColumns)
                {
                    if (!dt.Columns.Contains(metricCol))
                        continue;

                    double sum = 0;
                    foreach (DataRow r in dt.Rows)
                    {
                        var val = r[metricCol];
                        if (TryConvertToDouble(val, out var d))
                        {
                            sum += d;
                        }
                    }

                    if (sum > 0)
                    {
                        var name = GetFriendlyColumnName(metricCol, config);
                        slices.Add((name, sum));
                    }
                }
            }
            else
            {
                // Category + value or count mode. Include NULL/DBNull as a named category instead of filtering it out.
                if (!dt.Columns.Contains(config.CategoryColumn))
                    throw new ArgumentException("CategoryColumn not found in DataTable", nameof(config));

                // Get label for null categories
                var nullLabel = string.IsNullOrWhiteSpace(config.NullCategoryLabel) ? "(null)" : config.NullCategoryLabel;

                if (config.CountRows)
                {
                    var groups = dt.Rows.Cast<DataRow>()
                        .GroupBy(r => r[config.CategoryColumn] == null || r[config.CategoryColumn] == DBNull.Value ? nullLabel : r[config.CategoryColumn].ToString());

                    foreach (var g in groups)
                    {
                        var count = g.Count();
                        if (count > 0)
                        {
                            slices.Add((g.Key, count));
                        }
                    }
                }
                else
                {
                    if (!dt.Columns.Contains(config.ValueColumn))
                        throw new ArgumentException("ValueColumn not found in DataTable", nameof(config));

                    var groups = dt.Rows.Cast<DataRow>()
                        .GroupBy(r => r[config.CategoryColumn] == null || r[config.CategoryColumn] == DBNull.Value ? nullLabel : r[config.CategoryColumn].ToString());

                    foreach (var g in groups)
                    {
                        double sum = 0;
                        foreach (var r in g)
                        {
                            var v = r[config.ValueColumn];
                            if (TryConvertToDouble(v, out var d))
                            {
                                sum += d;
                            }
                        }
                        if (sum > 0)
                        {
                            slices.Add((g.Key, sum));
                        }
                    }
                }
            }

            // Apply "Other" grouping if requested
            var total = slices.Sum(s => s.value);
            if (config.MinSlicePercent > 0 && total > 0)
            {
                var thresholdFraction = config.MinSlicePercent / 100.0;
                var small = slices.Where(s => (s.value / total) < thresholdFraction).ToList();
                if (small.Any())
                {
                    var otherSum = small.Sum(s => s.value);
                    slices = slices.Where(s => (s.value / total) >= thresholdFraction).ToList();
                    slices.Add((config.OtherLabel ?? "Other", otherSum));
                }
            }

            // Sort slices descending by value for consistent display
            slices = slices.OrderByDescending(s => s.value).ToList();

            // Convert to ISeries list. Don't attempt to compute pixel sizes yet - chart size is needed.
            return slices.Select(s => (ISeries)new PieSeries<ObservableValue>
            {
                Name = s.name,
                Values = new ObservableValue[] { new ObservableValue(s.value) },
                // initialize to unlimited; will be computed once the chart control has a size
                MaxRadialColumnWidth = double.MaxValue,
                DataLabelsPaint = config.DataLabelMode != PieLabelMode.None ? new SolidColorPaint(SKColors.White) : null,
                DataLabelsPosition = LiveChartsCore.Measure.PolarLabelsPosition.Middle,
                DataLabelsFormatter = config.DataLabelMode == PieLabelMode.None ? null : point =>
                {
                    var val = FormatPieValue(point.Model?.Value ?? 0, config);
                    var pct = $"{point.StackedValue?.Share:P1}";
                    return config.DataLabelMode switch
                    {
                        PieLabelMode.ValueOnly       => $"{point.Context.Series.Name} {val}",
                        PieLabelMode.PercentOnly     => $"{point.Context.Series.Name} {pct}",
                        _                            => $"{point.Context.Series.Name} {val} ({pct})",
                    };
                },
                ToolTipLabelFormatter = point =>
                {
                    var val = FormatPieValue(point.Model?.Value ?? 0, config);
                    var pct = $"{point.StackedValue?.Share:P1}";
                    return config.DataLabelMode switch
                    {
                        PieLabelMode.PercentOnly => pct,
                        PieLabelMode.None        => $"{val} ({pct})",
                        _                        => $"{val} ({pct})",
                    };
                },
            }).ToList();
        }

        /// <summary>The size of a slice as the chart's labels and tooltips have it</summary>
        public static string FormatPieValue(double value, PieChartConfiguration config) => $"{value.ToString(SafeNumericFormat(config.DataLabelsValueFormat))}{config.DataLabelsValueSuffix}";

        /// <summary>Makes a pie a donut with a hole of the fraction (0 to 1) of its radius, for a chart of the size in pixels</summary>
        public static void SetInnerRadius(IEnumerable<ISeries> series, double innerFraction, int width, int height)
        {
            var radius = Math.Min(width, height) / 2.0;
            // At least a pixel - zero may hide slices
            var thickness = Math.Max(radius * (1.0 - Math.Clamp(innerFraction, 0.0, 1.0)), 1.0);
            foreach (var pieSeries in series.OfType<PieSeries<ObservableValue>>())
            {
                pieSeries.MaxRadialColumnWidth = thickness;
            }
        }

        public enum XAxisKind
        {
            DateTime,
            Numeric,
            Category
        }

        private static readonly LiveChartsCore.Drawing.Padding DefaultYAxisPadding = new LiveChartsCore.Drawing.Padding(10, 0, 10, 0);

        /// <summary>
        /// The stroke width LiveCharts' own theme gives a line series.  Only used when a series is being
        /// recoloured before the theme has painted it, which would otherwise leave it a zero width line.
        /// </summary>
        private const float DefaultLineStrokeThickness = 4;

        /// <summary>
        /// Returns the supplied numeric format string if it is valid, otherwise a safe default ("N1").
        /// Guards against user-entered format strings throwing inside chart formatter delegates at render time.
        /// </summary>
        private static string SafeNumericFormat(string format)
        {
            if (string.IsNullOrWhiteSpace(format)) return "N1";
            try
            {
                _ = 0d.ToString(format);
                return format;
            }
            catch (FormatException)
            {
                return "N1";
            }
        }

        /// <summary>
        /// Safely creates a DateTimePoint from a DataRow, returning null if conversion fails
        /// </summary>
        private static DateTimePoint TryCreateDateTimePoint(DataRow row, string dateColumn, string metricColumn)
        {
            try
            {
                var dateValue = row[dateColumn];
                var metricValue = row[metricColumn];

                // Convert date using pattern matching
                if (!TryConvertToDateTime(dateValue, out var date))
                {
                    return null;
                }

                // Convert metric using pattern matching
                if (!TryConvertToDouble(metricValue, out var metric))
                {
                    return null;
                }

                return new DateTimePoint(date, metric);
            }
            catch (Exception ex)
            {
                // Suppress conversion errors but log for diagnostics
                Debug.WriteLine($"ChartHelper.TryCreateDateTimePoint conversion error: {ex}");
                return null;
            }
        }

        /// <summary>
        /// One series of a cartesian chart.  <typeparamref name="TModel"/> is the point type the X axis kind
        /// selected - <see cref="DateTimePoint"/> for a time axis, <see cref="ObservablePoint"/> otherwise.
        /// </summary>
        /// <param name="style">Optional colour/marker override.  Null leaves the series on the theme palette.</param>
        private static ISeries CreateSeriesForGroup<TModel>(string groupName, TModel[] values, ChartTypes chartType, double lineSmoothness = 0, double geometrySize = 0, bool lineFill = false, ChartSeriesStyle style = null)
        {
            ArgumentNullException.ThrowIfNull(values);
            if (values.Length == 0)
                throw new ArgumentException("Values array cannot be empty", nameof(values));

            if (string.IsNullOrWhiteSpace(groupName))
                groupName = "Unknown"; // Provide default instead of throwing

            var marker = style?.Marker ?? ChartMarkers.Default;
            ISeries series;

            switch (chartType)
            {
                case ChartTypes.StackedArea:
                    series = new StackedAreaSeries<TModel>()
                    {
                        Name = groupName,
                        Values = values,
                        GeometrySize = geometrySize,
                        LineSmoothness = lineSmoothness
                    };
                    break;

                case ChartTypes.StackedColumn:
                    series = new StackedColumnSeries<TModel>()
                    {
                        Name = groupName,
                        Values = values
                    };
                    break;

                case ChartTypes.Column:
                    series = new ColumnSeries<TModel>()
                    {
                        Name = groupName,
                        Values = values
                    };
                    break;

                case ChartTypes.Line:
                    var lineSeries = CreateLineSeries(groupName, values, geometrySize, lineSmoothness, marker);

                    // Only set Fill to null if lineFill is false (default behavior)
                    if (!lineFill && lineSeries is IStrokedAndFilled unfilled)
                    {
                        unfilled.Fill = null;
                    }

                    series = lineSeries;
                    break;

                case ChartTypes.Scatter:
                    series = CreateScatterSeries(groupName, values, geometrySize, marker);
                    break;

                default:
                    throw new ArgumentOutOfRangeException(nameof(chartType), $"Unsupported chart type: {chartType}");
            }

            ApplySeriesStyle(series, style);
            return series;
        }

        /// <summary>
        /// A scatter series drawn with the marker the style asks for.  The marker is the series' visual type
        /// argument rather than a property, so it has to be chosen as the series is created.
        /// </summary>
        private static ISeries CreateScatterSeries<TModel>(string name, TModel[] values, double geometrySize, ChartMarkers marker) =>
            marker switch
            {
                ChartMarkers.Square => new ScatterSeries<TModel, RectangleGeometry> { Name = name, Values = values, GeometrySize = geometrySize },
                ChartMarkers.Diamond => new ScatterSeries<TModel, DiamondGeometry> { Name = name, Values = values, GeometrySize = geometrySize },
                ChartMarkers.Cross => new ScatterSeries<TModel, CrossGeometry> { Name = name, Values = values, GeometrySize = geometrySize },
                ChartMarkers.Star => new ScatterSeries<TModel, StarGeometry> { Name = name, Values = values, GeometrySize = geometrySize },
                _ => new ScatterSeries<TModel> { Name = name, Values = values, GeometrySize = geometrySize }
            };

        /// <summary>
        /// A line series whose points are drawn with the marker the style asks for.  See
        /// <see cref="CreateScatterSeries"/> for why the marker cannot be set after construction.
        /// </summary>
        private static ISeries CreateLineSeries<TModel>(string name, TModel[] values, double geometrySize, double lineSmoothness, ChartMarkers marker) =>
            marker switch
            {
                ChartMarkers.Square => new LineSeries<TModel, RectangleGeometry> { Name = name, Values = values, GeometrySize = geometrySize, LineSmoothness = lineSmoothness },
                ChartMarkers.Diamond => new LineSeries<TModel, DiamondGeometry> { Name = name, Values = values, GeometrySize = geometrySize, LineSmoothness = lineSmoothness },
                ChartMarkers.Cross => new LineSeries<TModel, CrossGeometry> { Name = name, Values = values, GeometrySize = geometrySize, LineSmoothness = lineSmoothness },
                ChartMarkers.Star => new LineSeries<TModel, StarGeometry> { Name = name, Values = values, GeometrySize = geometrySize, LineSmoothness = lineSmoothness },
                _ => new LineSeries<TModel> { Name = name, Values = values, GeometrySize = geometrySize, LineSmoothness = lineSmoothness }
            };

        /// <summary>
        /// Paints a series in the colour its style names.  Which paint carries the colour depends on the
        /// series - a column or a point is its fill, a line is its stroke and its markers - so each is set
        /// so the series still reads as one colour.
        /// </summary>
        private static void ApplySeriesStyle(ISeries series, ChartSeriesStyle style)
        {
            if (series == null || style?.SkiaColor is not { } color) return;

            switch (series)
            {
                // Lines and stacked areas.  A stroke of zero thickness draws nothing, so a stroke the theme
                // has not painted yet - it paints on first draw, which is after this - takes the theme width.
                case ILineSeries lineSeries:
                    var thickness = (float?)style.StrokeThickness;
                    lineSeries.Stroke = Repaint(lineSeries.Stroke, color, thickness ?? DefaultLineStrokeThickness, thickness.HasValue);
                    if (style.Dashed && lineSeries.Stroke is SolidColorPaint dashedStroke)
                    {
                        dashedStroke.PathEffect = new LiveChartsCore.SkiaSharpView.Painting.Effects.DashEffect(new float[] { 6, 4 });
                    }
                    lineSeries.GeometryStroke = Repaint(lineSeries.GeometryStroke, color, thickness ?? DefaultLineStrokeThickness, thickness.HasValue);
                    if (!style.ThemeMarkerFill)
                    {
                        lineSeries.GeometryFill = Repaint(lineSeries.GeometryFill, color, 0);
                    }
                    if (lineSeries.Fill is not null)
                    {
                        // A line's area is see-through, as LiveCharts draws it by default.  A stacked area is opaque by default, so stays so.
                        var isStackedArea = series.GetType().Name.StartsWith("StackedArea", StringComparison.Ordinal);
                        var fillColor = style.TranslucentFill && !isStackedArea ? color.WithAlpha(LineFillAlpha) : color;
                        lineSeries.Fill = Repaint(lineSeries.Fill, fillColor, 0);
                    }
                    break;

                // Columns and scatter points, which are opaque by default
                case IStrokedAndFilled strokedAndFilled:
                    strokedAndFilled.Fill = Repaint(strokedAndFilled.Fill, color, 0);
                    break;
            }
        }

        /// <summary>The alpha of a line series' area: LiveCharts' default, about 20%</summary>
        private const byte LineFillAlpha = 50;

        /// <param name="thicknessWhenUnpainted">Used where the theme hasn't painted the series yet, or always with <paramref name="overrideThickness"/>.</param>
        /// <remarks>
        /// A series the theme hasn't painted has <see cref="Paint.Default"/> rather than null - a placeholder with a
        /// width of 1 that the theme replaces on first draw.  Keeping that width would draw a recoloured line at
        /// 1 rather than at the theme's width.
        /// </remarks>
        private static SolidColorPaint Repaint(Paint existing, SKColor color, float thicknessWhenUnpainted, bool overrideThickness = false) =>
            new(color)
            {
                StrokeThickness = overrideThickness || existing is null || ReferenceEquals(existing, Paint.Default)
                    ? thicknessWhenUnpainted
                    : existing.StrokeThickness
            };

        /// <summary>
        /// The colour/marker override for a series, if the configuration names one.  The key is the metric
        /// column, or the series value when SeriesColumn groups the data.
        /// </summary>
        private static ChartSeriesStyle GetSeriesStyle(ChartConfiguration config, string key) =>
            config?.SeriesStyles != null && key != null && config.SeriesStyles.TryGetValue(key, out var style)
                ? style
                : null;

        /// <summary>
        /// Converts various date types to DateTime using pattern matching
        /// </summary>
        public static bool TryConvertToDateTime(object value, out DateTime result)
        {
            result = default;

            if (value is null or DBNull)
                return false;

            // Use pattern matching for type conversion
            return value switch
            {
                DateTime dt => SetResult(dt, out result),
                DateTimeOffset dto => SetResult(dto.DateTime, out result),
                string str when DateTime.TryParse(str, out var parsed) => SetResult(parsed, out result),
                _ => false
            };
        }

        /// <summary>
        /// Converts various numeric types to double using pattern matching
        /// </summary>
        public static bool TryConvertToDouble(object value, out double result)
        {
            result = default;

            if (value is null or DBNull)
                return false;

            // Use pattern matching for efficient type conversion
            var success = value switch
            {
                double d => SetResult(d, out result),
                float f => SetResult(f, out result),
                decimal dec => SetResult((double)dec, out result),
                int i => SetResult(i, out result),
                long l => SetResult(l, out result),
                short s => SetResult(s, out result),
                byte b => SetResult(b, out result),
                uint ui => SetResult(ui, out result),
                ulong ul when ul <= long.MaxValue => SetResult(ul, out result),
                ushort us => SetResult(us, out result),
                sbyte sb => SetResult(sb, out result),
                string str when double.TryParse(str, out var parsed) => SetResult(parsed, out result),
                _ => false
            };

            // Validate the result is a valid number
            if (success && (double.IsNaN(result) || double.IsInfinity(result)))
            {
                result = default;
                return false;
            }

            return success;
        }

        /// <summary>
        /// Helper method to set result value in pattern matching expressions
        /// </summary>
        private static bool SetResult<T>(T value, out T result)
        {
            result = value;
            return true;
        }

        /// <summary>
        /// Series drawn over a chart from other tables, which is recorded so the app knows
        /// their points didn't come from the chart's own table.
        /// </summary>
        private static readonly ConditionalWeakTable<ISeries, ChartOverlay> OverlaySeries = new();

        /// <summary>
        /// True for a series drawn from a <see cref="ChartOverlay"/> rather than from the chart's own table.
        /// </summary>
        public static bool IsOverlaySeries(ISeries series) => GetOverlay(series) != null;

        /// <summary>The overlay that a series was drawn from, or null if it's one of the chart's own</summary>
        internal static ChartOverlay GetOverlay(ISeries series) => series != null && OverlaySeries.TryGetValue(series, out var overlay) ? overlay : null;

        /// <summary>
        /// The series for each overlay that can be drawn on the chart.  An overlay that doesn't fit - a missing
        /// column, or X values of a different kind to the chart's - is left off rather than failing the chart,
        /// which still means something without it.
        /// </summary>
        private static List<(ChartOverlay Overlay, List<ISeries> Series)> CreateOverlaySeries(IReadOnlyList<ChartOverlayData> overlays, ChartConfiguration config, XAxisKind chartXKind)
        {
            var result = new List<(ChartOverlay, List<ISeries>)>();
            if (overlays == null) return result;

            foreach (var (overlay, table) in overlays)
            {
                if (overlay == null || table == null) continue;
                try
                {
                    overlay.Validate();
                }
                catch (InvalidOperationException ex)
                {
                    Debug.WriteLine($"Chart overlay skipped - {ex.Message}");
                    continue;
                }

                var xColumn = overlay.XColumn ?? config.XColumn;
                if (!table.Columns.Contains(xColumn))
                {
                    Debug.WriteLine($"Chart overlay skipped - column '{xColumn}' not found");
                    continue;
                }
                var xKind = DetectXAxisKind(table, xColumn);
                if (xKind != chartXKind || xKind == XAxisKind.Category)
                {
                    Debug.WriteLine($"Chart overlay skipped - its X values ({xKind}) don't fit the chart's X axis ({chartXKind})");
                    continue;
                }

                var lineSmoothness = overlay.LineSmoothness ?? ChartConfiguration.DefaultLineSmoothness;
                var seriesList = new List<ISeries>();
                foreach (var metricColumn in overlay.MetricColumns)
                {
                    if (!table.Columns.Contains(metricColumn))
                    {
                        Debug.WriteLine($"Chart overlay series skipped - column '{metricColumn}' not found");
                        continue;
                    }
                    var name = GetFriendlyColumnName(metricColumn, overlay.SeriesNames);
                    var style = overlay.SeriesStyles != null && overlay.SeriesStyles.TryGetValue(metricColumn, out var s) ? s : null;

                    ISeries series = null;
                    if (xKind == XAxisKind.DateTime)
                    {
                        var values = ExtractDateTimePoints(table.AsEnumerable(), xColumn, metricColumn);
                        if (values.Length > 0)
                            series = CreateSeriesForGroup(name, values, overlay.ChartType, lineSmoothness, overlay.GeometrySize, false, style);
                    }
                    else
                    {
                        var values = ExtractNumericPoints(table.AsEnumerable(), xColumn, metricColumn);
                        if (values.Length > 0)
                            series = CreateSeriesForGroup(name, values, overlay.ChartType, lineSmoothness, overlay.GeometrySize, false, style);
                    }
                    if (series == null) continue;

                    OverlaySeries.AddOrUpdate(series, overlay);
                    seriesList.Add(series);
                }
                if (seriesList.Count > 0)
                {
                    result.Add((overlay, seriesList));
                }
            }
            return result;
        }

        private static void ValidateConfiguration(DataTable dt, ChartConfiguration config)
        {
            ArgumentNullException.ThrowIfNull(dt);
            ArgumentNullException.ThrowIfNull(config);

            // Validate high-level configuration rules first
            config.Validate();

            // X column is specified in configuration as XColumn
            var xCol = config.XColumn;
            // Validate input parameters
            if (string.IsNullOrWhiteSpace(xCol))
                throw new ArgumentException("X column name cannot be null or empty", nameof(config.XColumn));

            // Validate that either MetricColumn or MetricColumns is specified, but not both
            var hasMetricColumn = !string.IsNullOrWhiteSpace(config.MetricColumn);
            var hasMetricColumns = config.MetricColumns != null && config.MetricColumns.Length > 0;

            if (!hasMetricColumn && !hasMetricColumns)
                throw new ArgumentException("Either MetricColumn or MetricColumns must be specified", nameof(config.MetricColumn));

            if (hasMetricColumn && hasMetricColumns)
                throw new ArgumentException("Cannot specify both MetricColumn and MetricColumns", nameof(config.MetricColumn));

            // Validate that SeriesColumn is only used with MetricColumn
            if (hasMetricColumns && !string.IsNullOrWhiteSpace(config.SeriesColumn))
                throw new ArgumentException("SeriesColumn cannot be used with MetricColumns", nameof(config.SeriesColumn));

            // Validate required columns exist
            if (!dt.Columns.Contains(xCol))
                throw new ArgumentException($"Column '{xCol}' not found in DataTable", nameof(config));

            if (hasMetricColumn && !dt.Columns.Contains(config.MetricColumn))
                throw new ArgumentException($"Column '{config.MetricColumn}' not found in DataTable", nameof(config.MetricColumn));

            if (hasMetricColumns)
            {
                foreach (var metricCol in config.MetricColumns)
                {
                    if (!dt.Columns.Contains(metricCol))
                        throw new ArgumentException($"Column '{metricCol}' not found in DataTable", nameof(config.MetricColumns));
                }
            }

            // Validate series column if specified
            if (!string.IsNullOrWhiteSpace(config.SeriesColumn) && !dt.Columns.Contains(config.SeriesColumn))
                throw new ArgumentException($"Column '{config.SeriesColumn}' not found in DataTable", nameof(config.SeriesColumn));

            // Validate y_min and y_max relationship
            if (config.YAxisMin.HasValue && config.YAxisMax.HasValue && config.YAxisMin.Value > config.YAxisMax.Value)
                throw new ArgumentException("Y-axis minimum cannot be greater than maximum");
        }

        private static List<ISeries> CreateSeriesFromDataTable(DataTable dt, ChartConfiguration config, out string[] categories)
        {
            var series = new List<ISeries>();
            categories = null;
            // detect x-axis kind
            var xKind = DetectXAxisKind(dt, config.XColumn);

            // If category axis, build global deterministic categories from whole table
            if (xKind == XAxisKind.Category)
            {
                categories = BuildCategoriesFromTable(dt, config.XColumn);
            }

            // Determine effective line smoothness: if config.LineSmoothness is null, choose a per-chart-type default
            var effectiveLineSmoothness = config.LineSmoothness
                ?? (config.ChartType == ChartTypes.StackedArea
                    ? ChartConfiguration.DefaultAreaLineSmoothness
                    : ChartConfiguration.DefaultLineSmoothness);

            // Check if using MetricColumns (multiple columns as series)
            if (config.MetricColumns != null && config.MetricColumns.Length > 0)
            {
                // Each metric column becomes its own series
                foreach (var metricColumn in config.MetricColumns)
                {
                    if (xKind == XAxisKind.DateTime)
                    {
                        var values = ExtractDateTimePoints(dt.AsEnumerable(), config.XColumn, metricColumn);
                        if (values.Length > 0)
                        {
                            var seriesName = GetFriendlyColumnName(metricColumn, config);
                            series.Add(CreateSeriesForGroup(seriesName, values, config.ChartType, effectiveLineSmoothness, config.GeometrySize, config.LineFill, GetSeriesStyle(config, metricColumn)));
                        }
                    }
                    else if (xKind == XAxisKind.Numeric)
                    {
                        var values = ExtractNumericPoints(dt.AsEnumerable(), config.XColumn, metricColumn);
                        if (values.Length > 0)
                        {
                            var seriesName = GetFriendlyColumnName(metricColumn, config);
                            series.Add(CreateSeriesForGroup(seriesName, values, config.ChartType, effectiveLineSmoothness, config.GeometrySize, config.LineFill, GetSeriesStyle(config, metricColumn)));
                        }
                    }
                    else
                    {
                        // category: use index as X value and label categories on axis
                        var values = ExtractCategoryPoints(dt.AsEnumerable(), config.XColumn, metricColumn, categories);
                        if (values.Length > 0)
                        {
                            var seriesName = GetFriendlyColumnName(metricColumn, config);
                            series.Add(CreateSeriesForGroup(seriesName, values, config.ChartType, effectiveLineSmoothness, config.GeometrySize, config.LineFill, GetSeriesStyle(config, metricColumn)));
                        }
                    }
                }
            }
            else if (string.IsNullOrWhiteSpace(config.SeriesColumn))
            {
                // Single series logic
                if (xKind == XAxisKind.DateTime)
                {
                    var values = ExtractDateTimePoints(dt.AsEnumerable(), config.XColumn, config.MetricColumn);
                    if (values.Length > 0)
                    {
                        var seriesName = GetFriendlyColumnName(config.MetricColumn, config);
                        series.Add(CreateSeriesForGroup(seriesName, values, config.ChartType, effectiveLineSmoothness, config.GeometrySize, config.LineFill, GetSeriesStyle(config, config.MetricColumn)));
                    }
                }
                else if (xKind == XAxisKind.Numeric)
                {
                    var values = ExtractNumericPoints(dt.AsEnumerable(), config.XColumn, config.MetricColumn);
                    if (values.Length > 0)
                    {
                        var seriesName = GetFriendlyColumnName(config.MetricColumn, config);
                        series.Add(CreateSeriesForGroup(seriesName, values, config.ChartType, effectiveLineSmoothness, config.GeometrySize, config.LineFill, GetSeriesStyle(config, config.MetricColumn)));
                    }
                }
                else
                {
                    var values = ExtractCategoryPoints(dt.AsEnumerable(), config.XColumn, config.MetricColumn, categories);
                    if (values.Length > 0)
                    {
                        var seriesName = GetFriendlyColumnName(config.MetricColumn, config);
                        series.Add(CreateSeriesForGroup(seriesName, values, config.ChartType, effectiveLineSmoothness, config.GeometrySize, config.LineFill, GetSeriesStyle(config, config.MetricColumn)));
                    }
                }
            }
            else
            {
                // Multi-series logic using SeriesColumn
                foreach (var (name, rows, isOther) in GroupBySeries(dt, config))
                {
                    if (xKind == XAxisKind.DateTime)
                    {
                        var values = ExtractDateTimePoints(rows, config.XColumn, config.MetricColumn);
                        if (isOther && config.ChartType != ChartTypes.Scatter)
                        {
                            values = values.GroupBy(p => p.DateTime).Select(g => new DateTimePoint(g.Key, g.Sum(p => p.Value))).ToArray();
                        }
                        if (values.Length > 0)
                            series.Add(CreateSeriesForGroup(name, values, config.ChartType, effectiveLineSmoothness, config.GeometrySize, config.LineFill, GetSeriesStyle(config, name)));
                    }
                    else
                    {
                        var values = xKind == XAxisKind.Numeric
                            ? ExtractNumericPoints(rows, config.XColumn, config.MetricColumn)
                            : ExtractCategoryPoints(rows, config.XColumn, config.MetricColumn, categories);
                        if (isOther && config.ChartType != ChartTypes.Scatter)
                        {
                            values = values.GroupBy(p => p.X).Select(g => new ObservablePoint(g.Key, g.Sum(p => p.Y))).ToArray();
                        }
                        if (values.Length > 0)
                            series.Add(CreateSeriesForGroup(name, values, config.ChartType, effectiveLineSmoothness, config.GeometrySize, config.LineFill, GetSeriesStyle(config, name)));
                    }
                }
            }

            return series;
        }

        /// <summary>
        /// The rows of each series, in the order they're first seen.  Where there are more than <see cref="ChartConfiguration.MaxSeries"/>,
        /// those with the smallest totals are together at the end, as one with IsOther set.  Its points are to be added up for each X
        /// value - except on a scatter chart, where each row is a point of its own.
        /// </summary>
        private static List<(string Name, IEnumerable<DataRow> Rows, bool IsOther)> GroupBySeries(DataTable dt, ChartConfiguration config)
        {
            var groups = dt.Rows.Cast<DataRow>()
                .Where(row => row[config.SeriesColumn] != null && row[config.SeriesColumn] != DBNull.Value)
                .GroupBy(row => row[config.SeriesColumn].ToString())
                .ToList();
            if (!config.MaxSeries.HasValue || groups.Count <= config.MaxSeries.Value)
            {
                return groups.Select(g => (g.Key, (IEnumerable<DataRow>)g, false)).ToList();
            }

            // A value that's already called Other goes with the rest, rather than there being two of them
            var kept = groups.Where(g => g.Key != ChartConfiguration.OtherSeriesName)
                .OrderByDescending(g => g.Sum(row => TryConvertToDouble(row[config.MetricColumn], out var value) && double.IsFinite(value) ? Math.Abs(value) : 0))
                .Take(config.MaxSeries.Value - 1)
                .ToHashSet();
            var result = groups.Where(kept.Contains).Select(g => (g.Key, (IEnumerable<DataRow>)g, false)).ToList();
            result.Add((ChartConfiguration.OtherSeriesName, groups.Where(g => !kept.Contains(g)).SelectMany(g => g).ToList(), true));
            return result;
        }

        /// <summary>
        /// Converts a column name to a friendly display name by adding spaces before capitals
        /// and handling common abbreviations (e.g., "SizeGB" -> "Size (GB)", "UsedMB" -> "Used (MB)")
        /// </summary>
        private static string GetFriendlyColumnName(string columnName, ChartConfigurationBase config) =>
            GetFriendlyColumnName(columnName, config.SeriesNames);

        /// <param name="seriesNames">Overrides - key = column name.  May be null.</param>
        internal static string GetFriendlyColumnName(string columnName, Dictionary<string, string> seriesNames)
        {
            if (string.IsNullOrWhiteSpace(columnName))
                return columnName;

            // Check if there's an override in the configuration
            if (seriesNames != null && seriesNames.TryGetValue(columnName, out var customName))
                return customName;

            var result = columnName;

            // Add space before capital letter that is followed by a lowercase letter (word boundary)
            // This prevents splitting "GB" into "G B"
            // Pattern explanation:
            // (?<!^) = not at start
            // (?<=[a-z]) = preceded by lowercase (or)
            // ([A-Z]) = capital letter
            // (?=[A-Z][a-z]|[^A-Z]) = followed by capital+lowercase OR followed by non-capital
            result = System.Text.RegularExpressions.Regex.Replace(result, "(?<!^)(?<=[a-z])([A-Z])", " $1");

            // Also add space before a capital that follows multiple capitals and precedes lowercase
            // e.g., "IOPerformance" -> "IO Performance"
            result = System.Text.RegularExpressions.Regex.Replace(result, "(?<!^)([A-Z])(?=[a-z])", " $1");

            // Now handle common unit patterns - wrap in parentheses
            result = result.Replace(" GB", " (GB)")
                          .Replace(" MB", " (MB)")
                          .Replace(" KB", " (KB)")
                          .Replace(" TB", " (TB)")
                          .Replace(" Pct", " (%)")
                          .Replace(" Gb", " (Gb)")
                          .Replace(" Mb", " (Mb)")
                          .Replace(" Kb", " (Kb)")
                          .Replace(" Tb", " (Tb)");

            return result.Trim();
        }

        private static DateTimePoint[] ExtractDateTimePoints(IEnumerable<DataRow> rows, string xColumn, string metricColumn)
        {
            return rows
                .Where(row => row[xColumn] != null && row[xColumn] != DBNull.Value &&
                              row[metricColumn] != null && row[metricColumn] != DBNull.Value)
                .Select(row => TryCreateDateTimePoint(row, xColumn, metricColumn))
                .Where(point => point != null)
                .OrderBy(point => point.DateTime)
                .ToArray();
        }

        private static ObservablePoint[] ExtractNumericPoints(IEnumerable<DataRow> rows, string xColumn, string metricColumn)
        {
            var list = new List<ObservablePoint>();
            foreach (var row in rows)
            {
                var xVal = row[xColumn];
                var yVal = row[metricColumn];
                if (xVal == null || xVal == DBNull.Value || yVal == null || yVal == DBNull.Value)
                    continue;

                if (TryConvertToDouble(xVal, out var x) && TryConvertToDouble(yVal, out var y))
                {
                    list.Add(new ObservablePoint(x, y));
                }
            }
            return list.OrderBy(p => p.X).ToArray();
        }

        private static ObservablePoint[] ExtractCategoryPoints(IEnumerable<DataRow> rows, string xColumn, string metricColumn, string[] categories)
        {
            // Use provided global categories if available, otherwise build a deterministic
            // sorted list of distinct categories from the provided rows.
            // Build a lookup dictionary (category -> index) in one step.
            // If `categories` is provided use its ordering; otherwise derive a deterministic
            // ordered list of distinct categories from the rows and map them to indices.
            var catIndex = (categories != null)
                ? categories
                    .Select((c, i) => new { c, i })
                    .Where(x => !string.IsNullOrEmpty(x.c))
                    // collapse duplicates, keeping the first occurrence
                    .GroupBy(x => x.c, StringComparer.Ordinal)
                    .Select(g => g.First())
                    .ToDictionary(x => x.c, x => x.i, StringComparer.Ordinal)
                : rows
                    .Select(r => r[xColumn])
                    .Where(v => v != null && v != DBNull.Value)
                    .Select(v => v.ToString())
                    .Where(s => !string.IsNullOrEmpty(s))
                    .Distinct()
                    .OrderBy(s => s, StringComparer.Ordinal)
                    .Select((c, i) => new { c, i })
                    .ToDictionary(x => x.c, x => x.i, StringComparer.Ordinal);

            var list = new List<ObservablePoint>();

            foreach (var row in rows)
            {
                var xVal = row[xColumn];
                var yVal = row[metricColumn];
                if (xVal == null || xVal == DBNull.Value || yVal == null || yVal == DBNull.Value)
                    continue;

                var cat = xVal.ToString();

                if (!catIndex.TryGetValue(cat, out var xIndex))
                    continue; // skip unknown category

                if (TryConvertToDouble(yVal, out var y))
                {
                    list.Add(new ObservablePoint(xIndex, y));
                }
            }

            return list.OrderBy(p => p.X).ToArray();
        }

        public static string[] BuildCategoriesFromTable(DataTable dt, string xColumn)
        {
            return dt.Rows.Cast<DataRow>()
                .Select(r => r[xColumn])
                .Where(v => v != null && v != DBNull.Value)
                .Select(v => v.ToString())
                .Where(s => !string.IsNullOrEmpty(s))
                .Distinct()
                .OrderBy(s => s, StringComparer.Ordinal)
                .ToArray();
        }

        public static XAxisKind DetectXAxisKind(DataTable dt, string xColumn)
        {
            if (!dt.Columns.Contains(xColumn))
                return XAxisKind.Category;

            var col = dt.Columns[xColumn];
            // Check column data type
            if (col.DataType == typeof(DateTime) || col.DataType == typeof(DateTimeOffset))
                return XAxisKind.DateTime;

            if (col.DataType == typeof(byte) || col.DataType == typeof(short) || col.DataType == typeof(int) || col.DataType == typeof(long)
                || col.DataType == typeof(float) || col.DataType == typeof(double) || col.DataType == typeof(decimal))
                return XAxisKind.Numeric;

            // Fallback: scan some rows to see if they parse as dates or numbers
            int maxScan = Math.Min(50, dt.Rows.Count);
            int dateCount = 0, numCount = 0;
            for (int i = 0; i < maxScan; i++)
            {
                var v = dt.Rows[i][xColumn];
                if (v == null || v == DBNull.Value) continue;
                if (TryConvertToDateTime(v, out _)) dateCount++;
                if (TryConvertToDouble(v, out _)) numCount++;
            }
            if (dateCount > numCount && dateCount > 0) return XAxisKind.DateTime;
            if (numCount > 0 && numCount >= dateCount) return XAxisKind.Numeric;
            return XAxisKind.Category;
        }

        /// <param name="fixToRange">
        /// Also pin the axis to <paramref name="maxDate"/>.  Off for every caller that doesn't ask, because a
        /// column or stacked chart draws its last bar centred on its own x value, so a hard right hand limit
        /// can clip half of it - see <see cref="ChartConfiguration.FixXAxisToRange"/>.
        /// </param>
        private static Axis[] CreateXAxes(TimeSpan unit, ChartTextStyle style, DateTime minDate, DateTime maxDate, string label, bool fixToRange = false)
        {
            var duration = maxDate - minDate;
            var labelFontSize = style.LabelFontSize;
            var nameFontSize = style.NameFontSize;
            return new Axis[]
            {
                new DateTimeAxis(unit, date => style.FormatDate(date, duration))
                {
                    LabelsPaint = style.Paint,
                    TextSize = labelFontSize,
                    NamePaint = style.Paint,
                    NameTextSize = nameFontSize,
                    MinLimit = minDate.Ticks,
                    MaxLimit = fixToRange ? maxDate.Ticks : null,
                    Name = label
                }
            };
        }

        /// <summary>
        /// Takes the Y-axis up to <see cref="ChartConfiguration.YAxisMinimumMax"/> while every value is below it.  A value above
        /// it leaves the axis to scale itself.
        /// </summary>
        private static void ApplyYAxisMinimumMax(Axis[] yAxes, DataTable dt, ChartConfiguration config)
        {
            if (config.YAxisMinimumMax is not { } minimumMax || config.YAxisMax.HasValue || config.YAxes is { Length: > 0 } || yAxes.Length != 1) return;
            var columns = (config.MetricColumns is { Length: > 0 } ? config.MetricColumns : new[] { config.MetricColumn })
                .Where(c => !string.IsNullOrWhiteSpace(c) && dt.Columns.Contains(c))
                .ToList();
            var max = dt.Rows.Cast<DataRow>()
                .SelectMany(r => columns.Select(c => r[c]))
                .Where(v => v is not (DBNull or string))
                .Select(Convert.ToDouble)
                .DefaultIfEmpty(0)
                .Max();
            if (max < minimumMax)
            {
                yAxes[0].MaxLimit = minimumMax;
            }
        }

        private static Axis[] CreateYAxes(ChartConfiguration config, ChartTextStyle style)
        {
            var labelFontSize = style.LabelFontSize;
            var nameFontSize = style.NameFontSize;

            // If multiple Y-axes are configured, use them
            if (config.YAxes != null && config.YAxes.Length > 0)
            {
                return config.YAxes.Select(axisConfig => CreateYAxis(axisConfig, style)).ToArray();
            }

            // Otherwise, create a single Y-axis using legacy properties
            var yAxis = new Axis
            {
                LabelsPaint = style.Paint,
                TextSize = labelFontSize,
                MinLimit = 0,
                Name = config.YAxisLabel,
                NamePaint = style.Paint,
                NameTextSize = nameFontSize,
                Padding = DefaultYAxisPadding
            };

            if (config.YAxisMax.HasValue)
                yAxis.MaxLimit = config.YAxisMax.Value;

            if (config.YAxisMin.HasValue)
                yAxis.MinLimit = config.YAxisMin.Value;

            if (!string.IsNullOrEmpty(config.YAxisFormat))
            {
                var fmt = config.YAxisFormat;
                yAxis.Labeler = value =>
                {
                    try
                    {
                        return value.ToString(fmt, CultureInfo.InvariantCulture);
                    }
                    catch (FormatException)
                    {
                        return value.ToString(CultureInfo.InvariantCulture);
                    }
                };
            }

            return new Axis[] { yAxis };
        }

        private static Axis CreateYAxis(YAxisConfiguration axisConfig, ChartTextStyle style)
        {
            var axis = new Axis
            {
                LabelsPaint = style.Paint,
                TextSize = style.LabelFontSize,
                MinLimit = axisConfig.MinLimit ?? 0,
                Name = axisConfig.Label,
                NamePaint = style.Paint,
                NameTextSize = style.NameFontSize,
                Position = axisConfig.Position,
                Padding = DefaultYAxisPadding
            };

            if (axisConfig.MaxLimit.HasValue)
                axis.MaxLimit = axisConfig.MaxLimit.Value;

            if (!string.IsNullOrEmpty(axisConfig.Format))
            {
                // Capture format locally to avoid closure issues and guard against invalid format strings
                var fmt = axisConfig.Format;
                axis.Labeler = value =>
                {
                    try
                    {
                        return value.ToString(fmt, CultureInfo.InvariantCulture);
                    }
                    catch (FormatException)
                    {
                        // Fall back to a safe invariant format if the provided format is invalid
                        return value.ToString(CultureInfo.InvariantCulture);
                    }
                };
            }

            return axis;
        }

        /// <summary>
        /// Draws a series against the Y axis at <paramref name="axisIndex"/>.  ScalesYAt is declared on each series
        /// type rather than on ISeries, hence the reflection.
        /// </summary>
        public static void SetScalesYAt(ISeries series, int axisIndex)
        {
            var property = series.GetType().GetProperty("ScalesYAt");
            if (property != null && property.CanWrite)
            {
                property.SetValue(series, axisIndex);
            }
        }

        /// <summary>
        /// Assigns series to the correct Y-axis based on MetricColumnAxisMap
        /// </summary>
        private static void AssignSeriesToYAxes(List<ISeries> series, ChartConfiguration config)
        {
            foreach (var s in series)
            {
                if (s.Name == null) continue;

                // Find the metric column name by looking up in SeriesNames (reverse lookup)
                string metricColumn = null;
                if (config.SeriesNames != null)
                {
                    // Series name might be a friendly name, find the original column name
                    metricColumn = config.SeriesNames.FirstOrDefault(kvp => kvp.Value == s.Name).Key;
                }

                // If not found in SeriesNames, the series name might be the column name itself
                if (string.IsNullOrEmpty(metricColumn))
                {
                    metricColumn = s.Name;
                }

                // Look up the axis index for this metric column
                if (config.MetricColumnAxisMap.TryGetValue(metricColumn, out var axisIndex))
                {
                    // In LiveChartsCore, assign using the ScalesYAt property
                    // Set the property via reflection
                    var seriesType = s.GetType();
                    var property = seriesType.GetProperty("ScalesYAt");
                    if (property != null && property.CanWrite)
                    {
                        property.SetValue(s, axisIndex);
                    }
                }
            }
        }

        /// <summary>
        /// Assigns series to Y-axes using name-based mapping (more intuitive than index-based)
        /// </summary>
        private static void AssignSeriesToYAxesByName(List<ISeries> series, ChartConfiguration config, Axis[] yAxes)
        {
            // Build a map from axis name to physical index
            var axisNameToIndex = new Dictionary<string, int>();
            for (int i = 0; i < config.YAxes.Length; i++)
            {
                if (!string.IsNullOrEmpty(config.YAxes[i].Name))
                {
                    axisNameToIndex[config.YAxes[i].Name] = i;
                }
            }

            foreach (var s in series)
            {
                if (s.Name == null) continue;

                // Find the metric column name
                string metricColumn = null;
                if (config.SeriesNames != null)
                {
                    metricColumn = config.SeriesNames.FirstOrDefault(kvp => kvp.Value == s.Name).Key;
                }
                if (string.IsNullOrEmpty(metricColumn))
                {
                    metricColumn = s.Name;
                }

                // Look up the axis name for this column
                if (config.ColumnAxisNames.TryGetValue(metricColumn, out var axisName))
                {
                    // Convert axis name to physical index
                    if (axisNameToIndex.TryGetValue(axisName, out var axisIndex))
                    {
                        // Assign the series to the axis
                        var seriesType = s.GetType();
                        var property = seriesType.GetProperty("ScalesYAt");
                        if (property != null && property.CanWrite)
                        {
                            property.SetValue(s, axisIndex);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Extracts the min and max dates from all series in the chart
        /// </summary>
        /// <param name="series"></param>
        /// <returns>Tuple containing min and max DateTime values</returns>
        private static (DateTime minDate, DateTime maxDate) GetDateRangeFromSeries(List<ISeries> series)
        {
            var allDates = new List<DateTime>();
            foreach (var s in series)
            {
                if (s?.Values == null) continue;
                if (s.Values is IEnumerable<DateTimePoint> dtPoints)
                {
                    allDates.AddRange(dtPoints.Select(p => p.DateTime));
                }
            }
            if (allDates.Count > 0)
            {
                return (allDates.Min(), allDates.Max());
            }
            else
            {
                var now = DateTime.Now;
                return (now.AddMinutes(-1), now);
            }
        }

        /// <summary>
        /// Calculate date unit for x-axis based on the range of dates in the series and a target number of points to display
        /// </summary>
        /// <param name="minDate">Minimum date in the range</param>
        /// <param name="maxDate">Maximum date in the range</param>
        /// <param name="chartType">Type of chart being created</param>
        /// <param name="series">Series data for automatic calculation</param>
        /// <param name="config">Chart configuration (may contain explicit DateUnit)</param>
        /// <returns>The date unit interval for the X-axis</returns>
        private static TimeSpan CalculateDateUnit(DateTime minDate, DateTime maxDate, ChartTypes chartType, List<ISeries> series, ChartConfiguration config)
        {
            // If DateUnit is explicitly specified, use it
            if (config.DateUnit.HasValue && config.DateUnit.Value > TimeSpan.Zero)
                return config.DateUnit.Value;

            // Otherwise, calculate automatically
            if (chartType == ChartTypes.StackedColumn || chartType == ChartTypes.Column)
            {
                return CalculateDateUnitForStackedColumn(series);
            }

            // Calculate based on target number of points
            const int points = 200;
            const int chartMinGrouping = 1; // Minimum grouping of 1 minute
            var durationMins = (int)(maxDate - minDate).TotalMinutes;
            return TimeSpan.FromMinutes(ChartDateGroups.GetGrouping(durationMins, points, chartMinGrouping));
        }

        /// <summary>
        /// Automatically detect the date unit from the series data by finding the minimum
        /// interval between consecutive data points across all series. This represents the
        /// actual data collection interval and determines the width of the bars.
        /// </summary>
        /// <param name="series">The chart series containing DateTimePoint data</param>
        /// <returns>The detected interval as a TimeSpan, or a default of 1 minute if it cannot be determined</returns>
        private static TimeSpan CalculateDateUnitForStackedColumn(List<ISeries> series)
        {
            const int defaultIntervalMinutes = 1;
            const int maxSampleSize = 50;

            if (series == null || series.Count == 0)
                return TimeSpan.FromMinutes(defaultIntervalMinutes);

            // Find the global minimum interval across all series
            // Important: Check all series, not just the first one, because different series
            // may have different data densities (e.g., Series A every 5 min, Series B every 1 min)
            double minIntervalMinutes = double.MaxValue;
            int totalSamplesProcessed = 0;

            foreach (var s in series)
            {
                IEnumerable<DateTimePoint> points = s switch
                {
                    StackedColumnSeries<DateTimePoint> columnSeries => columnSeries.Values?.Cast<DateTimePoint>(),
                    StackedAreaSeries<DateTimePoint> areaSeries => areaSeries.Values?.Cast<DateTimePoint>(),
                    LineSeries<DateTimePoint> lineSeries => lineSeries.Values?.Cast<DateTimePoint>(),
                    _ => null
                };

                if (points == null)
                    continue;

                // Points are already sorted from ExtractDataPoints, so no need to OrderBy again
                DateTime? previousDate = null;

                foreach (var point in points)
                {
                    if (previousDate.HasValue)
                    {
                        var intervalMinutes = (point.DateTime - previousDate.Value).TotalMinutes;
                        if (intervalMinutes > 0 && intervalMinutes < minIntervalMinutes)
                        {
                            minIntervalMinutes = intervalMinutes;
                        }

                        if (++totalSamplesProcessed >= maxSampleSize)
                            break;
                    }
                    previousDate = point.DateTime;
                }

                // Stop if we've hit the sample budget
                if (totalSamplesProcessed >= maxSampleSize)
                    break;
            }

            if (minIntervalMinutes == double.MaxValue)
                return TimeSpan.FromMinutes(defaultIntervalMinutes);

            // Whole seconds rather than whole minutes - data collected more often than once a minute (e.g. every 30 seconds) would
            // otherwise get bars a minute wide, each overlapping the next.
            var detectedIntervalSeconds = Math.Round(minIntervalMinutes * 60);
            return detectedIntervalSeconds >= 1
                ? TimeSpan.FromSeconds(detectedIntervalSeconds)
                : TimeSpan.FromMinutes(defaultIntervalMinutes);
        }

        public static string FormatDateForChartLabel(DateTime date, TimeSpan duration, CultureInfo cultureInfo = null)
        {
            cultureInfo ??= CultureInfo.CurrentCulture;

            switch (duration.TotalDays)
            {
                case < 1:
                    // Less than 1 day: Show time only
                    return date.ToString(cultureInfo.DateTimeFormat.ShortTimePattern, cultureInfo);

                case < 7:
                    {
                        // Less than 7 days: Show day and time
                        var dayName = date.ToString("ddd", cultureInfo); // Short day name
                        return $"{dayName} {date.ToString(cultureInfo.DateTimeFormat.ShortTimePattern, cultureInfo)}";
                    }
                default:
                    {
                        // More than 7 days but within the current year: Show day and month
                        var dateFormat = duration.TotalDays <= 365
                            ? cultureInfo.DateTimeFormat.ShortDatePattern.Replace("yyyy", "").Replace("yy", "")
                                .Trim(',', '/', '-', '.')
                            :
                            // Different years: Show the full date
                            cultureInfo.DateTimeFormat.ShortDatePattern;
                        return date.ToString(dateFormat, cultureInfo).Trim();
                    }
            }
        }
    }
}
