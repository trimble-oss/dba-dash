using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;

namespace DBADash.PerformanceInsights
{
    /// <summary>What the waits of dbo.WaitsSummary_Get were in the periods they are compared to</summary>
    public static class WaitsBaseline
    {
        public const string WaitTime = "WaitTimeMsPerSec";
        public const string AvgWait = "AvgWaitTimeMs";
        public const string ComparePrefix = "compare_";
        public const string DiffPrefix = "diff_";

        private const string WaitType = "WaitType";

        /// <summary>What is zero for a wait that there was only some of before</summary>
        private static readonly string[] Amounts = { "TotalWaitSec", "SignalWaitSec", WaitTime, "WaitTimeMsPerCorePerSec", "WaitingTasksCount" };

        /// <summary>
        /// Adds compare_ and diff_ columns for the wait time and the average wait: the median of the periods, and the change from it as a fraction.
        /// A wait that there was only some of before is added to the end, with no wait time now.
        /// </summary>
        /// <param name="periods">The summary for each of the periods.  One with no rows wasn't collected, so there is nothing to compare to</param>
        public static void Add(DataTable summary, IReadOnlyList<DataTable> periods)
        {
            foreach (var name in new[] { WaitTime, AvgWait })
            {
                summary.Columns.Add(ComparePrefix + name, typeof(double));
                summary.Columns.Add(DiffPrefix + name, typeof(double));
            }
            var collected = periods.Where(p => p.Rows.Count > 0).Select(p => p.Rows.Cast<DataRow>().ToDictionary(r => (string)r[WaitType])).ToList();
            if (collected.Count == 0) return;

            // Nothing at all now is that it wasn't collected, rather than that the waits stopped
            if (summary.Rows.Count > 0) AddMissing(summary, collected);
            foreach (DataRow row in summary.Rows)
            {
                var found = collected.Select(p => p.GetValueOrDefault((string)row[WaitType])).ToList();
                // A wait type isn't recorded when there is none of it, so without a row there was no wait time.  There is no average then, though
                Set(row, WaitTime, found.Select(r => Value(r, WaitTime) ?? 0).ToList());
                Set(row, AvgWait, found.Select(r => Value(r, AvgWait)).OfType<double>().ToList());
            }
        }

        private static void AddMissing(DataTable summary, List<Dictionary<string, DataRow>> collected)
        {
            var there = summary.Rows.Cast<DataRow>().Select(r => (string)r[WaitType]).ToHashSet();
            var missing = collected.SelectMany(p => p.Values).GroupBy(r => (string)r[WaitType])
                .Where(g => !there.Contains(g.Key) && MedianOf(collected.Select(p => Value(p.GetValueOrDefault(g.Key), WaitTime) ?? 0).ToList()) > 0)
                .Select(g => g.First()).ToList();
            foreach (var before in missing)
            {
                var row = summary.NewRow();
                foreach (var column in before.Table.Columns.Cast<DataColumn>().Select(c => c.ColumnName).Where(summary.Columns.Contains))
                {
                    row[column] = Amounts.Contains(column) ? 0
                        : column is AvgWait or "SignalWaitPct" ? DBNull.Value
                        : column == "SampleDurationSec" ? summary.Rows[0][column]
                        : before[column];
                }
                summary.Rows.Add(row);
            }
        }

        private static void Set(DataRow row, string measure, List<double> before)
        {
            if (before.Count == 0) return;
            var compare = MedianOf(before);
            row[ComparePrefix + measure] = compare;
            if (compare > 0 && Value(row, measure) is { } now) row[DiffPrefix + measure] = (now - compare) / compare;
        }

        private static double MedianOf(List<double> values) => BaselinePeriods.Median(values);

        private static double? Value(DataRow row, string column) => row == null || row[column] == DBNull.Value ? null : Convert.ToDouble(row[column]);
    }
}
