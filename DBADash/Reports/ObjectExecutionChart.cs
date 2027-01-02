using DBADashGUI.Charts;
using LiveChartsCore.Measure;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;

namespace DBADash.Reports
{
    /// <summary>The chart of one object's executions over time, from dbo.ObjectExecutionStats_Get, with a baseline to compare to</summary>
    public static class ObjectExecutionChart
    {
        /// <param name="Column">In the procedure's result</param>
        /// <param name="IsDefault">Shown until something else is chosen</param>
        public sealed record Measure(string Column, string Name, string Axis, bool IsDefault = false);

        private const string Primary = "Primary";
        private const string Executions = "Executions";
        private const string Pages = "Pages";
        private const string DateColumn = "SnapshotDate";

        public static readonly IReadOnlyList<Measure> Measures = new Measure[]
        {
            new("AvgCPU", "Avg CPU (sec)", Primary, true),
            new("TotalCPU", "Total CPU (sec)", Primary),
            new("cpu_ms_per_sec", "CPU (ms/sec)", Primary),
            new("ExecutionsPerMin", "Executions/min", Executions, true),
            new("MaxExecutionsPerMin", "Max Executions/min", Executions),
            new("ExecutionCount", "Execution Count", Executions),
            new("AvgDuration", "Avg Duration (sec)", Primary, true),
            new("TotalDuration", "Total Duration (sec)", Primary),
            new("duration_ms_per_sec", "Duration (ms/sec)", Primary),
            new("AvgLogicalReads", "Avg Logical Reads", Pages),
            new("TotalLogicalReads", "Total Logical Reads", Pages),
            new("AvgPhysicalReads", "Avg Physical Reads", Pages),
            new("TotalPhysicalReads", "Total Physical Reads", Pages),
            new("AvgWrites", "Avg Writes", Pages),
            new("TotalWrites", "Total Writes", Pages)
        };

        /// <param name="measures">Those to show, by column.  At least one</param>
        /// <param name="from">The period, in the time zone of the chart's dates</param>
        public static ChartConfiguration GetConfig(IEnumerable<string> measures, DateTime from, DateTime to, int dateGroupingMinutes)
        {
            var columns = measures.ToHashSet();
            var shown = Measures.Where(m => columns.Contains(m.Column)).ToList();
            var axes = new[]
            {
                new YAxisConfiguration { Name = Primary, Label = string.Empty, Format = "0.000###", MinLimit = 0, Position = AxisPosition.Start },
                new YAxisConfiguration { Name = Executions, Label = "Executions", Format = "0.0", MinLimit = 0, Position = AxisPosition.End },
                new YAxisConfiguration { Name = Pages, Label = "Pages", Format = "0.0", MinLimit = 0, Position = AxisPosition.End }
            };
            return new ChartConfiguration
            {
                XColumn = DateColumn,
                MetricColumns = shown.Select(m => m.Column).ToArray(),
                ChartType = ChartTypes.Line,
                LegendPosition = LegendPosition.Bottom,
                XAxisMin = from,
                XAxisMax = to,
                SeriesNames = shown.ToDictionary(m => m.Column, m => m.Name),
                // Each has its colour from the palette, so its baseline can be drawn in the same one
                SeriesStyles = shown.Select((m, i) => (m.Column, Style: ChartSeriesStyle.FromColor(ChartSeriesPalette.ColourAt(i)) with { ThemeMarkerFill = true })).ToDictionary(s => s.Column, s => s.Style),
                YAxes = axes.Where(a => shown.Any(m => m.Axis == a.Name)).ToArray(),
                ColumnAxisNames = shown.ToDictionary(m => m.Column, m => m.Axis),
                DateUnit = TimeSpan.FromMinutes(dateGroupingMinutes)
            };
        }

        /// <summary>
        /// The periods compared to, as dashed lines over the chart in the colours of what they are the baseline of.  Where there's more than one
        /// period (the baseline weeks), each point is the median of the periods' values at that time.
        /// </summary>
        /// <param name="periods">The result for each period, with its dates moved to line up with the period viewed</param>
        /// <param name="average">Draw a straight line at the average instead, across the whole period</param>
        public static List<ChartOverlayData> GetBaseline(ChartConfiguration config, IReadOnlyList<DataTable> periods, bool average) => ChartBaseline.GetOverlays(config, periods, average);
    }
}
