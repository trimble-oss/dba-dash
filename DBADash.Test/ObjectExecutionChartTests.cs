using DBADash.PerformanceInsights;
using DBADash.Reports;
using DBADashGUI.Charts;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;

namespace DBADash.Test
{
    /// <summary>What the Object Execution tab of both apps is worked out with: the periods compared to, the baseline columns and the chart</summary>
    [TestClass]
    public class ObjectExecutionChartTests
    {
        private static readonly DateTime From = new(2026, 7, 1, 12, 0, 0);
        private static readonly DateTime To = From.AddHours(1);

        private static DataTable Stats(params (int Minute, double AvgCPU, double Executions)[] rows)
        {
            var table = new DataTable();
            table.Columns.Add("SnapshotDate", typeof(DateTime));
            foreach (var measure in ObjectExecutionChart.Measures) table.Columns.Add(measure.Column, typeof(double));
            foreach (var (minute, cpu, executions) in rows)
            {
                var row = table.Rows.Add(From.AddMinutes(minute));
                (row["AvgCPU"], row["ExecutionsPerMin"]) = (cpu, executions);
            }
            return table;
        }

        private static readonly string[] Shown = { "ExecutionsPerMin", "AvgCPU" };

        [TestMethod]
        public void Chart_DrawsTheBaselineAgainstTheAxisOfWhatItIsOf()
        {
            var config = ObjectExecutionChart.GetConfig(Shown, From, To, 1);
            CollectionAssert.AreEqual(new[] { "AvgCPU", "ExecutionsPerMin" }, config.MetricColumns);
            var stats = Stats((0, 0.1, 500), (30, 0.2, 1000));
            var overlays = ObjectExecutionChart.GetBaseline(config, new[] { Stats((0, 0.1, 500), (30, 0.2, 1000)) }, false);

            var points = new ReportChart("Test", stats, config, overlays).Render(800, 320, withPoints: true).Points;

            CollectionAssert.AreEqual(new[] { "Avg CPU (sec)", "Executions/min", "Avg CPU (sec) (baseline)", "Executions/min (baseline)" }, points.Names.ToArray());
            Assert.AreEqual(points.Colors[0], points.Colors[2]);
            Assert.AreEqual(points.Colors[1], points.Colors[3]);
            Assert.AreEqual(2, points.Groups.Count, "At the same times");
            foreach (var group in points.Groups)
            {
                double Top(int series) => group.Points.Single(p => p.Series == series).Top;
                // The same values, so in the same place
                Assert.AreEqual(Top(0), Top(2), 0.2);
                Assert.AreEqual(Top(1), Top(3), 0.2);
            }
        }

        [TestMethod]
        public void Baseline_IsTheMedianOfThePeriodsThatHaveTheTime()
        {
            var config = ObjectExecutionChart.GetConfig(Shown, From, To, 30);
            var weeks = new[] { Stats((0, 1, 10)), Stats((0, 5, 20), (30, 7, 70)), Stats((0, 2, 90)) };

            var line = ObjectExecutionChart.GetBaseline(config, weeks, false)[0].Table;
            Assert.AreEqual("12:00=2/20,12:30=7/70", string.Join(",", line.Rows.Cast<DataRow>().Select(r => $"{r[0]:HH:mm}={r["AvgCPU"]}/{r["ExecutionsPerMin"]}")));

            var average = ObjectExecutionChart.GetBaseline(config, weeks, true)[0].Table;
            Assert.AreEqual("12:00=4.5,12:30=4.5,13:00=4.5", string.Join(",", average.Rows.Cast<DataRow>().Select(r => FormattableString.Invariant($"{r[0]:HH:mm}={r["AvgCPU"]}"))));

            // Nothing ran then
            Assert.AreEqual(0, ObjectExecutionChart.GetBaseline(config, new[] { Stats() }, false)[0].Table.Rows.Count);
            Assert.IsTrue(ObjectExecutionChart.GetBaseline(config, new[] { Stats() }, true)[0].Table.Rows.Cast<DataRow>().All(r => r["AvgCPU"] is DBNull));
            Assert.IsNull(ObjectExecutionChart.GetBaseline(config, Array.Empty<DataTable>(), false));
        }

        private static DataTable Summary(params (long ObjectID, string Name, double? Duration, long Executions)[] rows)
        {
            var table = new DataTable();
            foreach (var (name, type) in new (string, Type)[] { ("InstanceID", typeof(int)), ("ObjectID", typeof(long)), ("DB", typeof(string)), ("SchemaName", typeof(string)), ("ObjectName", typeof(string)), ("ObjectType", typeof(string)),
                         ("avg_duration_sec", typeof(double)), ("avg_cpu_sec", typeof(double)), ("execution_count", typeof(long)), ("compare_execution_count", typeof(long)), ("diff_avg_cpu_pct", typeof(decimal)) }) table.Columns.Add(name, type);
            foreach (var (id, name, duration, executions) in rows) table.Rows.Add(1, id, "DB", "dbo", name, "P", (object?)duration ?? DBNull.Value, 0d, executions);
            return table;
        }

        [TestMethod]
        public void Summary_IsComparedToTheMedian()
        {
            var summary = Summary((1, "A", 3, 10), (2, "B", 3, 10));
            Assert.AreEqual(0, ObjectExecutionBaseline.Add(summary, new[] { Summary((1, "A", 1, 5)), Summary((1, "A", 2, 8)) }).Count);
            var (a, b) = (summary.Rows[0], summary.Rows[1]);
            Assert.AreEqual(1.5, a["compare_avg_duration_sec"]);
            Assert.AreEqual(6.5, a["compare_execution_count"]);
            Assert.AreEqual(1d, a["diff_avg_duration_pct"]);
            Assert.AreEqual(DBNull.Value, a["diff_avg_cpu_pct"], "Not from nothing");
            Assert.AreEqual(DBNull.Value, b["compare_avg_duration_sec"]);

            // On another server, where it has another ID
            summary = Summary((1, "A", 3, 10));
            Assert.AreEqual(77, ObjectExecutionBaseline.Add(summary, new[] { Summary((77, "a", 6, 5)) }, byName: true)[1]);
            Assert.AreEqual(-0.5, summary.Rows[0]["diff_avg_duration_pct"]);
        }

        [TestMethod]
        public void Periods_AreTheSameLocalTime()
        {
            var uk = TimeZoneInfo.FindSystemTimeZoneById("GMT Standard Time");
            // The day after the clocks went back: 09:00 - 10:00, which was 08:00 UTC the week before
            var (from, to) = (new DateTime(2026, 10, 26, 9, 0, 0), new DateTime(2026, 10, 26, 10, 0, 0));
            var weeks = BaselinePeriods.Windows(BaselinePeriods.Baseline, from, to, uk);
            Assert.AreEqual(4, weeks.Count);
            Assert.AreEqual((new DateTime(2026, 10, 19, 8, 0, 0), new DateTime(2026, 10, 19, 9, 0, 0)), weeks[0]);
            Assert.AreEqual((from.AddHours(-1), from), BaselinePeriods.Windows(BaselinePeriods.Previous, from, to, uk).Single());
            Assert.AreEqual((from.AddDays(-1), to.AddDays(-1)), BaselinePeriods.Windows("1440", from, to, uk).Single());
            Assert.AreEqual(0, BaselinePeriods.Windows(BaselinePeriods.None, from, to, uk).Count);
        }

        [TestMethod]
        [DataRow("usp_Get", null, null, "usp_Get")]
        [DataRow("dbo.usp_Get", null, "dbo", "usp_Get")]
        [DataRow("[My DB].[dbo].[usp.Get]]x]", "My DB", "dbo", "usp.Get]x")]
        [DataRow("Sales..usp_Get", "Sales", null, "usp_Get")]
        [DataRow(" ", null, null, null)]
        public void Names_AreSplit(string name, string? database, string? schema, string? obj) => Assert.AreEqual((database, schema, obj), SqlObjectName.Split(name));
    }
}
