using LiveChartsCore;
using LiveChartsCore.Kernel;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using static DBADashGUI.Charts.ChartBuilder;

namespace DBADashGUI.Charts
{
    /// <summary>
    /// Finds the row that a point of a chart was drawn from, for what clicking it opens.
    ///
    /// Matched on value rather than on the point's position in its series: rows the chart could not plot are dropped as the series is
    /// built, so the nth point is not reliably the nth row.
    /// </summary>
    /// <param name="overlays">Those the chart was drawn with, or null if their points aren't wanted</param>
    public sealed class ChartSourceRows(DataTable table, ChartConfigurationBase config, IReadOnlyList<ChartOverlayData> overlays = null)
    {
        private readonly record struct Source(double X, double Y, DataRow Row);

        private readonly Dictionary<ISeries, (XAxisKind Kind, Source[] Rows)> bySeries = new();
        private Dictionary<string, DataRow> byCategory;

        /// <summary>
        /// Null if the point isn't of a single row: several series drawn together as Other, a slice that adds up several rows, or an overlay
        /// when there are none here.
        /// </summary>
        public DataRow Find(ISeries series, double x, double y)
        {
            if (series == null) return null;
            if (config is PieChartConfiguration pie) return FindSlice(pie, series.Name);
            if (config is not ChartConfiguration cartesian || double.IsNaN(x)) return null;
            if (!bySeries.TryGetValue(series, out var source)) bySeries[series] = source = GetRows(cartesian, series);
            var (kind, rows) = source;
            if (rows.Length == 0) return null;

            // Nearest rather than exact.  A tick count is larger than a double holds exactly, so what comes back from the chart is a few
            // ticks off what went in.  A second is far below the gap between the points of any chart of time.
            var tolerance = kind switch
            {
                XAxisKind.DateTime => TimeSpan.TicksPerSecond,
                XAxisKind.Numeric => Math.Max(1e-6, Math.Abs(x) * 1e-9),
                _ => 0.5
            };
            var after = Array.BinarySearch(rows, new Source(x, 0, null), Comparer<Source>.Create((a, b) => a.X.CompareTo(b.X)));
            if (after < 0) after = ~after;
            var nearest = after == rows.Length || (after > 0 && x - rows[after - 1].X < rows[after].X - x) ? after - 1 : after;
            if (Math.Abs(rows[nearest].X - x) > tolerance) return null;

            // There can be more than one at the same place on the X axis
            var at = rows[nearest].X;
            var best = rows[nearest];
            for (var i = nearest - 1; i >= 0 && rows[i].X == at; i--) best = Closer(rows[i], best, y);
            for (var i = nearest + 1; i < rows.Length && rows[i].X == at; i++) best = Closer(rows[i], best, y);
            return best.Row;
        }

        public DataRow Find(ChartPoint point) => point == null ? null : Find(point.Context?.Series, point.Coordinate.SecondaryValue, point.Coordinate.PrimaryValue);

        private static Source Closer(Source a, Source b, double y) => Math.Abs(a.Y - y) < Math.Abs(b.Y - y) ? a : b;

        /// <summary>
        /// Each slice is a series named for its category.  Rows without a value aren't in it, as in <see cref="BuildPie"/>.  A pie of MetricColumns
        /// adds up every row, so there is none to find.
        /// </summary>
        private DataRow FindSlice(PieChartConfiguration pie, string name)
        {
            if (string.IsNullOrEmpty(name) || pie.MetricColumns is { Length: > 0 } || string.IsNullOrWhiteSpace(pie.CategoryColumn) || !table.Columns.Contains(pie.CategoryColumn)) return null;
            if (byCategory == null)
            {
                var nullLabel = string.IsNullOrWhiteSpace(pie.NullCategoryLabel) ? "(null)" : pie.NullCategoryLabel;
                byCategory = new Dictionary<string, DataRow>(StringComparer.Ordinal);
                foreach (DataRow row in table.Rows)
                {
                    if (!pie.CountRows && !TryConvertToDouble(row[pie.ValueColumn], out _)) continue;
                    var category = row[pie.CategoryColumn] is DBNull ? nullLabel : row[pie.CategoryColumn].ToString();
                    if (!byCategory.TryAdd(category, row)) byCategory[category] = null; // Of several rows
                }
            }
            return byCategory.GetValueOrDefault(name);
        }

        /// <summary>The rows of a series, in order of their X values</summary>
        private (XAxisKind, Source[]) GetRows(ChartConfiguration cartesian, ISeries series)
        {
            var (rows, xColumn, yColumn) = (table, cartesian.XColumn, cartesian.MetricColumn);
            if (GetOverlay(series) is { } overlay)
            {
                rows = overlays?.FirstOrDefault(o => ReferenceEquals(o.Overlay, overlay))?.Table;
                xColumn = overlay.XColumn ?? xColumn;
                yColumn = overlay.MetricColumns.FirstOrDefault(c => GetFriendlyColumnName(c, overlay.SeriesNames) == series.Name);
            }
            else if (cartesian.MetricColumns is { Length: > 0 } columns)
            {
                yColumn = columns.FirstOrDefault(c => GetFriendlyColumnName(c, cartesian.SeriesNames) == series.Name);
            }
            if (rows == null || string.IsNullOrWhiteSpace(xColumn) || string.IsNullOrWhiteSpace(yColumn) || !rows.Columns.Contains(xColumn) || !rows.Columns.Contains(yColumn)) return (default, []);

            var ofSeries = rows.Rows.Cast<DataRow>();
            if (!string.IsNullOrWhiteSpace(cartesian.SeriesColumn) && ReferenceEquals(rows, table) && !IsOverlaySeries(series))
            {
                // Rows for the same X value are told apart by the series
                if (!rows.Columns.Contains(cartesian.SeriesColumn) || IsRestOfSeries(cartesian, series.Name)) return (default, []);
                ofSeries = ofSeries.Where(r => r[cartesian.SeriesColumn] is not DBNull && r[cartesian.SeriesColumn].ToString() == series.Name);
            }

            var kind = DetectXAxisKind(rows, xColumn);
            var categories = kind == XAxisKind.Category ? BuildCategoriesFromTable(rows, xColumn).Select((name, index) => (name, index)).ToDictionary(c => c.name, c => c.index, StringComparer.Ordinal) : null;
            var found = new List<Source>();
            foreach (var row in ofSeries)
            {
                if (!TryConvertToDouble(row[yColumn], out var y)) continue;
                double x;
                switch (kind)
                {
                    case XAxisKind.DateTime when TryConvertToDateTime(row[xColumn], out var date):
                        x = date.Ticks;
                        break;
                    case XAxisKind.Numeric when TryConvertToDouble(row[xColumn], out var number):
                        x = number;
                        break;
                    case XAxisKind.Category when categories.TryGetValue(row[xColumn].ToString(), out var index):
                        x = index;
                        break;
                    default:
                        continue;
                }
                found.Add(new Source(x, y, row));
            }
            return (kind, found.OrderBy(s => s.X).ToArray());
        }

        /// <summary>Is it the series that those over the most there can be are together in?</summary>
        private bool IsRestOfSeries(ChartConfiguration cartesian, string name) =>
            name == ChartConfiguration.OtherSeriesName && cartesian.MaxSeries is { } most
            && table.Rows.Cast<DataRow>().Select(r => r[cartesian.SeriesColumn]).Where(v => v is not DBNull).Select(v => v.ToString()).Distinct().Skip(most).Any();
    }
}
