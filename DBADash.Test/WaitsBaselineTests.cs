using DBADash.PerformanceInsights;
using DBADash.Reports;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;

namespace DBADash.Test
{
    /// <summary>What the Waits tab of the web app compares waits to</summary>
    [TestClass]
    public class WaitsBaselineTests
    {
        private static readonly DateTime From = new(2026, 7, 1, 12, 0, 0);

        private static DataTable Summary(params (string Wait, decimal PerSec, decimal Avg)[] rows)
        {
            var table = new DataTable();
            foreach (var (name, type) in new[] { ("WaitType", typeof(string)), ("Description", typeof(string)), ("SignalWaitPct", typeof(decimal)), ("WaitTimeMsPerSec", typeof(decimal)), ("WaitingTasksCount", typeof(long)), ("AvgWaitTimeMs", typeof(decimal)), ("SampleDurationSec", typeof(long)) })
            {
                table.Columns.Add(name, type);
            }
            foreach (var (wait, perSec, avg) in rows) table.Rows.Add(wait, "About " + wait, 0.1m, perSec, 5L, avg, 3600L);
            return table;
        }

        private static DataRow Row(DataTable table, string wait) => table.Rows.Cast<DataRow>().Single(r => (string)r["WaitType"] == wait);

        [TestMethod]
        public void Baseline_IsTheMedianWithNoneWhereThereIsNoRow()
        {
            var summary = Summary(("A", 30, 4), ("B", 10, 2), ("New", 5, 1));

            // The last wasn't collected, so it isn't a week without waits
            WaitsBaseline.Add(summary, new[] { Summary(("A", 10, 2)), Summary(("A", 20, 8), ("B", 9, 6)), Summary(("A", 60, 6)), Summary() });

            Assert.AreEqual(20d, Row(summary, "A")["compare_WaitTimeMsPerSec"]);
            Assert.AreEqual(0.5, (double)Row(summary, "A")["diff_WaitTimeMsPerSec"], 1e-9);
            Assert.AreEqual(6d, Row(summary, "A")["compare_AvgWaitTimeMs"]);
            Assert.AreEqual(0d, Row(summary, "B")["compare_WaitTimeMsPerSec"], "None in two weeks of the three");
            Assert.AreEqual(DBNull.Value, Row(summary, "B")["diff_WaitTimeMsPerSec"]);
            Assert.AreEqual(6d, Row(summary, "B")["compare_AvgWaitTimeMs"], "Only the week that had any");
            Assert.AreEqual(0d, Row(summary, "New")["compare_WaitTimeMsPerSec"]);
            Assert.AreEqual(DBNull.Value, Row(summary, "New")["compare_AvgWaitTimeMs"]);
        }

        [TestMethod]
        public void Baseline_HasTheWaitsThatStopped()
        {
            var summary = Summary(("A", 30, 4));
            WaitsBaseline.Add(summary, new[] { Summary(("A", 30, 4), ("Gone", 8, 3), ("Zero", 0, 0)) });

            CollectionAssert.AreEqual(new[] { "A", "Gone" }, summary.Rows.Cast<DataRow>().Select(r => (string)r["WaitType"]).ToArray());
            var gone = Row(summary, "Gone");
            Assert.AreEqual(0m, gone["WaitTimeMsPerSec"]);
            Assert.AreEqual(0L, gone["WaitingTasksCount"]);
            Assert.AreEqual(DBNull.Value, gone["AvgWaitTimeMs"]);
            Assert.AreEqual("About Gone", gone["Description"]);
            Assert.AreEqual(-1d, gone["diff_WaitTimeMsPerSec"]);
        }

        [TestMethod]
        public void Baseline_IsEmptyWhereThereIsNothingToCompare()
        {
            var summary = Summary(("A", 30, 4));
            WaitsBaseline.Add(summary, new[] { Summary() });
            Assert.AreEqual(DBNull.Value, summary.Rows[0]["compare_WaitTimeMsPerSec"]);

            var nothing = Summary();
            WaitsBaseline.Add(nothing, new[] { Summary(("A", 30, 4)) });
            Assert.AreEqual(0, nothing.Rows.Count, "Not collected, rather than waits that stopped");
        }

        [TestMethod]
        public void Charts_DrawTheBaselineOverThem()
        {
            var waits = new DataTable();
            waits.Columns.Add("Time", typeof(DateTime));
            waits.Columns.Add("WaitType", typeof(string));
            waits.Columns.Add("WaitTimeMsPerSec", typeof(double));
            waits.Columns.Add("SignalWaitPct", typeof(double));
            var total = waits.Clone();
            for (var i = 0; i < 6; i++)
            {
                waits.Rows.Add(From.AddMinutes(i * 10), "A", 10 + i, 5);
                waits.Rows.Add(From.AddMinutes(i * 10), "!!B", 5, 5);
                total.Rows.Add(From.AddMinutes(i * 10), DBNull.Value, 40, 5);
            }
            var all = WaitsChart.GetConfig(From, From.AddHours(1), 10);
            var points = new ReportChart("All", waits, all, WaitsChart.GetTotalBaseline(all, new[] { total }, false)).Render(800, 320, withPoints: true).Points;
            CollectionAssert.AreEqual(new[] { "A", "!!B", "Total (baseline)" }, points.Names.ToArray());
            Assert.AreEqual(6, points.Groups.Count, "At the same times");
            Assert.IsNull(WaitsChart.GetTotalBaseline(all, Array.Empty<DataTable>(), false));

            var one = WaitsChart.GetWaitConfig(new[] { "WaitTimeMsPerSec", "SignalWaitPct" }, From, From.AddHours(1), 10);
            points = new ReportChart("A", total, one, ChartBaseline.GetOverlays(one, new[] { total }, true)).Render(800, 320, withPoints: true).Points;
            CollectionAssert.AreEqual(new[] { "Wait (ms/sec)", "Signal Wait %", "Wait (ms/sec) (baseline)", "Signal Wait % (baseline)" }, points.Names.ToArray());
            Assert.AreEqual(points.Colors[0], points.Colors[2]);
        }

        [TestMethod]
        public void WaitType_IsWithoutTheMarkOfACriticalOne()
        {
            Assert.AreEqual("RESOURCE_SEMAPHORE", WaitsChart.GetWaitType("!!RESOURCE_SEMAPHORE"));
            Assert.AreEqual("LCK_M_X", WaitsChart.GetWaitType("LCK_M_X"));
            Assert.IsNull(WaitsChart.GetWaitType("{Other}"));
        }
    }
}
