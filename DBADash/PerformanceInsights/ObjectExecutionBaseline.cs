using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;

namespace DBADash.PerformanceInsights
{
    /// <summary>The baseline columns of dbo.ObjectExecutionStatsSummary_Get for more than one period, which the procedure doesn't work out itself</summary>
    public static class ObjectExecutionBaseline
    {
        /// <summary>
        /// Sets the compare_ and diff_ columns of the summary.  Each compare_ value is the median of the periods' values for that object (where the
        /// object had activity in the period).  The diff columns are then worked out from those medians, as the summary does for a single period.
        /// </summary>
        /// <param name="periods">The summary for each of the periods</param>
        /// <param name="byName">The periods are another instance's, where an object is the one with the same database, schema, name and type</param>
        /// <returns>The ObjectID on the other instance of each object that's there, by its ObjectID in the summary.  Empty unless they're matched by name</returns>
        public static Dictionary<long, long> Add(DataTable summary, IReadOnlyList<DataTable> periods, bool byName = false)
        {
            string KeyOf(DataRow row) => byName
                ? string.Join('\0', row["DB"], row["SchemaName"], row["ObjectName"], row["ObjectType"])
                : $"{row["InstanceID"]}|{row["ObjectID"]}";
            static bool IsMeasure(DataColumn c) =>
                !c.ColumnName.StartsWith("compare_", StringComparison.Ordinal) && !c.ColumnName.StartsWith("diff_", StringComparison.Ordinal) &&
                c.ColumnName is not ("InstanceID" or "ObjectID" or "ConnectionID") &&
                c.DataType is var t && (t == typeof(double) || t == typeof(decimal) || t == typeof(long) || t == typeof(int) || t == typeof(float));

            var matches = new Dictionary<long, long>();
            var measures = periods.SelectMany(w => w.Columns.Cast<DataColumn>()).Where(IsMeasure).Select(c => c.ColumnName).Distinct().ToList();
            foreach (var name in measures.Append("diff_avg_duration_pct").Append("diff_avg_cpu_pct"))
            {
                var compareName = name.StartsWith("diff_", StringComparison.Ordinal) ? name : "compare_" + name;
                // The summary always has compare_ columns, as integers for the counts.  A median can be fractional, so each is replaced as a double
                if (summary.Columns.Contains(compareName)) summary.Columns.Remove(compareName);
                summary.Columns.Add(compareName, typeof(double));
            }

            // Names are unique for an instance, unless the repository's collation is case sensitive - then it's the one that was used most
            var periodRows = periods.Select(w => w.AsEnumerable()
                .GroupBy(KeyOf, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.MaxBy(r => Convert.ToInt64(r["execution_count"])), StringComparer.OrdinalIgnoreCase)).ToList();
            foreach (DataRow row in summary.Rows)
            {
                var key = KeyOf(row);
                if (byName && periodRows.Select(p => p.GetValueOrDefault(key)).FirstOrDefault(r => r != null) is { } match)
                {
                    matches[Convert.ToInt64(row["ObjectID"])] = Convert.ToInt64(match["ObjectID"]);
                }
                foreach (var name in measures)
                {
                    var values = periodRows.Select(p => p.TryGetValue(key, out var found) && found.Table.Columns.Contains(name) && found[name] != DBNull.Value
                        ? Convert.ToDouble(found[name]) : (double?)null).Where(v => v.HasValue).Select(v => v!.Value).ToList();
                    row["compare_" + name] = values.Count == 0 ? DBNull.Value : BaselinePeriods.Median(values);
                }
                AddDiff(row, "avg_duration_sec", "diff_avg_duration_pct");
                AddDiff(row, "avg_cpu_sec", "diff_avg_cpu_pct");
            }
            return matches;

            static void AddDiff(DataRow row, string measure, string diffName)
            {
                if (row["compare_" + measure] == DBNull.Value || row[measure] == DBNull.Value) return;
                var compare = Convert.ToDouble(row["compare_" + measure]);
                if (compare == 0) return;
                row[diffName] = (Convert.ToDouble(row[measure]) - compare) / compare;
            }
        }
    }
}
