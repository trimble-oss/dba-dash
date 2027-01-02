using DBADash.PerformanceInsights;
using DBADashGUI.Charts;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;

namespace DBADash.Reports
{
    /// <summary>The periods a chart is compared to, drawn over it</summary>
    public static class ChartBaseline
    {
        /// <summary>
        /// The periods compared to, as dashed lines over the chart in the colours of what they are the baseline of.  Where there's more than one
        /// period (the baseline weeks), each point is the median of the periods' values at that time.
        /// </summary>
        /// <param name="config">Has the names and styles of its metric columns</param>
        /// <param name="periods">The result for each period, with its dates moved to line up with the period viewed</param>
        /// <param name="average">Draw a straight line at the average instead, across the whole period</param>
        public static List<ChartOverlayData> GetOverlays(ChartConfiguration config, IReadOnlyList<DataTable> periods, bool average)
        {
            var columns = config.MetricColumns.Where(c => periods.All(p => p.Columns.Contains(c))).ToList();
            if (periods.Count == 0 || columns.Count == 0) return null;

            var valuesByTime = new SortedDictionary<DateTime, Dictionary<string, List<double>>>();
            foreach (var row in periods.SelectMany(p => p.Rows.Cast<DataRow>()))
            {
                var time = (DateTime)row[config.XColumn];
                if (!valuesByTime.TryGetValue(time, out var values)) valuesByTime[time] = values = columns.ToDictionary(c => c, _ => new List<double>());
                foreach (var column in columns.Where(c => row[c] != DBNull.Value)) values[column].Add(Convert.ToDouble(row[column]));
            }

            var table = new DataTable();
            table.Columns.Add(config.XColumn, typeof(DateTime));
            foreach (var column in columns) table.Columns.Add(column, typeof(double));
            void Add(DateTime time, Func<string, double?> value)
            {
                var row = table.NewRow();
                row[config.XColumn] = time;
                foreach (var column in columns) row[column] = (object)value(column) ?? DBNull.Value;
                table.Rows.Add(row);
            }
            static double? MedianOf(List<double> values) => values.Count == 0 ? null : BaselinePeriods.Median(values);

            if (average)
            {
                var averages = columns.ToDictionary(c => c, c => valuesByTime.Values.Select(v => MedianOf(v[c])).Average());
                // A point at each interval, not just the ends, so the line has a point under the mouse to show its tooltip
                var (start, end) = ((DateTime)config.XAxisMin!, (DateTime)config.XAxisMax!);
                var step = config.DateUnit is { } unit && unit > TimeSpan.FromMinutes(1) ? unit : TimeSpan.FromMinutes(1);
                for (var time = start; time < end; time += step) Add(time, c => averages[c]);
                Add(end, c => averages[c]);
            }
            else
            {
                foreach (var (time, values) in valuesByTime) Add(time, c => MedianOf(values[c]));
            }

            return columns.GroupBy(c => config.ColumnAxisNames?.GetValueOrDefault(c)).Select(axis => new ChartOverlayData(new ChartOverlay
            {
                XColumn = config.XColumn,
                MetricColumns = axis.ToArray(),
                YAxisName = axis.Key,
                LineSmoothness = config.LineSmoothness,
                GeometrySize = 0,
                SeriesNames = axis.ToDictionary(c => c, c => config.SeriesNames[c] + " (baseline)"),
                SeriesStyles = axis.ToDictionary(c => c, c => config.SeriesStyles[c] with { Dashed = true, StrokeThickness = 2 })
            }, table)).ToList();
        }
    }
}
