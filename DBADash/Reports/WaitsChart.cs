using DBADashGUI.Charts;
using DBADashSharedGUI;
using LiveChartsCore.Measure;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;

namespace DBADash.Reports
{
    /// <summary>The charts of an instance's waits over time, from dbo.Waits_Get: all of them by type, and one of them</summary>
    public static class WaitsChart
    {
        /// <param name="Column">In the procedure's result</param>
        /// <param name="IsDefault">Shown until something else is chosen</param>
        public sealed record Measure(string Column, string Name, string Axis, bool IsDefault = false);

        public const string TimeColumn = "Time";
        /// <summary>The procedure's name for the waits that aren't among the largest</summary>
        public const string Other = "{Other}";
        private const string CriticalPrefix = "!!";
        private const string WaitTime = "WaitTimeMsPerSec";
        private const string Rate = "Rate";
        private const string Average = "Average";
        private const string Total = "Total";
        private const string Percent = "Percent";
        private const string Tasks = "Tasks";

        /// <summary>What there is to show for one type of wait</summary>
        public static readonly IReadOnlyList<Measure> Measures = new Measure[]
        {
            new(WaitTime, "Wait (ms/sec)", Rate, true),
            new("SignalWaitMsPerSec", "Signal Wait (ms/sec)", Rate, true),
            new("WaitTimeMsPerCorePerSec", "Wait (ms/sec/core)", Rate),
            new("SignalWaitMsPerCorePerSec", "Signal Wait (ms/sec/core)", Rate),
            new("AvgWaitTimeMs", "Avg Wait (ms)", Average),
            new("TotalWaitSec", "Total Wait (sec)", Total),
            new("SignalWaitSec", "Signal Wait (sec)", Total),
            new("SignalWaitPct", "Signal Wait %", Percent),
            new("WaitingTasksCount", "Waiting Tasks", Tasks)
        };

        /// <summary>The type of a wait from the name it has in the chart of all of them, where critical ones are marked.  Null for the rest added together</summary>
        public static string GetWaitType(string name) =>
            string.IsNullOrEmpty(name) || name == Other ? null : name.StartsWith(CriticalPrefix, StringComparison.Ordinal) ? name[CriticalPrefix.Length..] : name;

        /// <summary>All of the waits, stacked by type</summary>
        /// <param name="from">The period, in the time zone of the chart's dates</param>
        public static ChartConfiguration GetConfig(DateTime from, DateTime to, int dateGroupingMinutes) => New(from, to, dateGroupingMinutes) with
        {
            MetricColumn = WaitTime,
            SeriesColumn = "WaitType",
            ChartType = ChartTypes.StackedColumn,
            YAxisLabel = "ms/sec",
            YAxisFormat = "#,##0.###",
            YAxisMin = 0
        };

        /// <summary>One type of wait</summary>
        /// <param name="measures">Those to show, by column.  At least one</param>
        /// <param name="from">The period, in the time zone of the chart's dates</param>
        public static ChartConfiguration GetWaitConfig(IEnumerable<string> measures, DateTime from, DateTime to, int dateGroupingMinutes)
        {
            var columns = measures.ToHashSet();
            var shown = Measures.Where(m => columns.Contains(m.Column)).ToList();
            var axes = new[]
            {
                Axis(Rate, "ms/sec"), Axis(Average, "Avg (ms)"), Axis(Total, "Total (sec)"), Axis(Percent, "Signal Wait %") with { MaxLimit = 100 }, Axis(Tasks, "Waiting Tasks")
            }.Where(a => shown.Any(m => m.Axis == a.Name)).ToArray();
            return New(from, to, dateGroupingMinutes) with
            {
                MetricColumns = shown.Select(m => m.Column).ToArray(),
                ChartType = ChartTypes.Line,
                SeriesNames = shown.ToDictionary(m => m.Column, m => m.Name),
                // Each has its colour from the palette, so its baseline can be drawn in the same one
                SeriesStyles = shown.Select((m, i) => (m.Column, Style: ChartSeriesStyle.FromColor(ChartSeriesPalette.ColourAt(i)) with { ThemeMarkerFill = true })).ToDictionary(s => s.Column, s => s.Style),
                // The first is on the left, and the rest on the right
                YAxes = axes.Select((a, i) => a with { Position = i == 0 ? AxisPosition.Start : AxisPosition.End }).ToArray(),
                ColumnAxisNames = shown.ToDictionary(m => m.Column, m => m.Axis)
            };

            static YAxisConfiguration Axis(string name, string label) => new() { Name = name, Label = label, Format = "#,##0.###", MinLimit = 0 };
        }

        /// <summary>The periods compared to, as a line over the chart of all of the waits at what they came to</summary>
        /// <param name="periods">The procedure's totals for each period, with the dates moved to line up with the period viewed</param>
        /// <param name="average">Draw a straight line at the average instead</param>
        public static List<ChartOverlayData> GetTotalBaseline(ChartConfiguration config, IReadOnlyList<DataTable> periods, bool average) => ChartBaseline.GetOverlays(config with
        {
            MetricColumn = null,
            SeriesColumn = null,
            MetricColumns = new[] { WaitTime },
            SeriesNames = new Dictionary<string, string> { { WaitTime, "Total" } },
            SeriesStyles = new Dictionary<string, ChartSeriesStyle> { { WaitTime, ChartSeriesStyle.FromColor(DashColors.Gray4) } }
        }, periods, average);

        private static ChartConfiguration New(DateTime from, DateTime to, int dateGroupingMinutes) => new()
        {
            XColumn = TimeColumn,
            LegendPosition = LegendPosition.Bottom,
            XAxisMin = from,
            XAxisMax = to,
            FixXAxisToRange = true,
            GeometrySize = 0,
            DateUnit = TimeSpan.FromMinutes(dateGroupingMinutes)
        };
    }
}
