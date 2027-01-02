using DBADashGUI.CustomReports;
using DBADashWeb.Reports;
using DBADashWeb.Security;
using DBADashWeb.Tree;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Data;

namespace DBADashWeb.Test;

/// <summary>The Waits tab</summary>
public partial class RepositorySqlTests
{
    private static ReportRequest Waits(ReportPage page, TreeNode node) => TabReports.For("Waits", node, page.Catalogue).Single();

    [TestMethod]
    public async Task Waits_HaveARowEachAndAChartOfTheOneClicked()
    {
        var page = await OpenAsync(ByInstance("SQL1"));
        var node = page.Node("SQL1");
        var scope = page.Scope(node);
        var list = await page.Runner.RunAsync(Waits(page, node), scope, default);
        var rows = list.Results.Single().Rows;

        CollectionAssert.AreEquivalent(new[] { "LCK_M_X", "PAGEIOLATCH_SH", "RESOURCE_SEMAPHORE" }, rows.Select(r => r["WaitType"]).ToArray());
        Assert.IsTrue(rows.Select(r => Convert.ToDouble(r["WaitTimeMsPerSec"])).SequenceEqual(rows.Select(r => Convert.ToDouble(r["WaitTimeMsPerSec"])).OrderDescending()));
        Assert.IsFalse(list.Results[0].Result.Columns.Any(c => c.Header.StartsWith("Baseline") || c.Header.StartsWith("Diff")));
        Assert.IsNull(list.Note);
        Assert.AreEqual(1, list.Charts.Count);
        Assert.IsNull(list.Charts[0].Overlays);
        Assert.IsFalse(WaitsReport.Report.Behaviour!.Offers(list.Request, scope, "@Measures"));

        var row = rows.Single(r => (string)r["WaitType"] == "RESOURCE_SEMAPHORE");
        var clicked = Follow(page, list, "WaitType", row)!;
        var open = await page.Runner.RunAsync(clicked, scope, default, list);
        Assert.AreSame(list.Results, open.Results, "Not loaded again");
        CollectionAssert.AreEqual(new[] { "RESOURCE_SEMAPHORE", "Waits (ms/sec)" }, open.Charts.Select(c => c.Title).ToArray());
        Assert.IsTrue(open.Charts[0].Table.Rows.Cast<DataRow>().All(r => (string)r["WaitType"] == "RESOURCE_SEMAPHORE"));
        Assert.AreEqual(Convert.ToDouble(row["TotalWaitSec"]), open.Charts[0].Table.Rows.Cast<DataRow>().Sum(r => Convert.ToDouble(r["TotalWaitSec"])), 0.001);
        Assert.IsTrue(WaitsReport.Report.Behaviour!.Offers(open.Request, scope, "@Measures"));
        Assert.IsTrue(WaitsReport.Report.Behaviour.IsCurrent(open.Request, row));

        // In their time zone
        var last = open.Charts[0].Table.Rows.Cast<DataRow>().Max(r => (DateTime)r["Time"]);
        Assert.IsTrue(Math.Abs((last - DateTime.UtcNow.AddHours(9)).TotalMinutes) < 30, last.ToString("o"));

        // Again to take it away
        Assert.IsFalse(Follow(page, open, "WaitType", row)!.Values.ContainsKey("@ChartWaitType"));
        Assert.IsFalse(WaitsReport.Report.Behaviour.WithoutChart(open)!.Values.ContainsKey("@ChartWaitType"));
        Assert.IsNull(WaitsReport.Report.Behaviour.WithoutChart(list));

        // One that there is none of, as when it was chosen for another instance
        var none = await page.Runner.RunAsync(list.Request.With("@ChartWaitType", "THREADPOOL"), scope, default);
        Assert.AreEqual("THREADPOOL", none.Charts[0].Title);
        none.Charts[0].Render(600, 320, withPoints: true);
        Assert.IsFalse(WaitsReport.Report.Behaviour.WithoutChart(none)!.Values.ContainsKey("@ChartWaitType"));
        Assert.AreEqual("https://www.sqlskills.com/help/waits/resource_semaphore/", ((LinkTarget.Url)ReportLinks.Open(list.Results[0].Links["Help"], "Help", row, list, page.Catalogue)!).Address);
    }

    [TestMethod]
    public async Task Waits_OpenFromThePointsOfTheirChart()
    {
        var page = await OpenAsync(ByInstance("SQL1"));
        var node = page.Node("SQL1");
        var list = await page.RunAsync(Waits(page, node), node);
        var points = Points(page, list);
        var critical = points.First(p => (string)p.Row["WaitType"] == "!!RESOURCE_SEMAPHORE");
        var request = ((LinkTarget.Report)critical.Target).Request;
        Assert.AreEqual("RESOURCE_SEMAPHORE", request.Values["@ChartWaitType"]);

        var open = await page.RunAsync(request, node);
        Assert.IsTrue(open.Charts[0].HasData);
        var left = Points(page, open);
        Assert.IsTrue(left.Count > 0 && left.All(p => p.Chart == "Waits (ms/sec)" && (string)p.Row["WaitType"] != "!!RESOURCE_SEMAPHORE"), "Not the one that is there");
    }

    [TestMethod]
    public async Task Waits_AreComparedToAnEarlierPeriod()
    {
        // A day before: twice the lock waits, and one that there is none of now.
        Execute($"""
            INSERT INTO dbo.WaitType(WaitType,IsCriticalWait) SELECT 'WRITELOG', 0 WHERE NOT EXISTS(SELECT 1 FROM dbo.WaitType WHERE WaitType = 'WRITELOG');
            INSERT INTO dbo.Waits(InstanceID,SnapshotDate,WaitTypeID,waiting_tasks_count,wait_time_ms,signal_wait_time_ms,sample_ms_diff)
            SELECT W.InstanceID, DATEADD(d,-1,W.SnapshotDate), W.WaitTypeID, W.waiting_tasks_count, W.wait_time_ms * 2, W.signal_wait_time_ms, W.sample_ms_diff FROM dbo.Waits W JOIN dbo.WaitType T ON T.WaitTypeID = W.WaitTypeID WHERE W.InstanceID = {ids["SQL1"]} AND T.WaitType = 'LCK_M_X' AND W.SnapshotDate > DATEADD(hh,-2,GETUTCDATE());
            INSERT INTO dbo.Waits(InstanceID,SnapshotDate,WaitTypeID,waiting_tasks_count,wait_time_ms,signal_wait_time_ms,sample_ms_diff)
            SELECT W.InstanceID, W.SnapshotDate, (SELECT WaitTypeID FROM dbo.WaitType WHERE WaitType = 'WRITELOG'), 1, 500, 0, W.sample_ms_diff FROM dbo.Waits W WHERE W.InstanceID = {ids["SQL1"]} AND W.SnapshotDate < DATEADD(hh,-20,GETUTCDATE());
            """);
        try
        {
            var page = await OpenAsync(ByInstance("SQL1"));
            var node = page.Node("SQL1");
            var request = Waits(page, node).With("@ChartWaitType", "LCK_M_X");
            var day = await page.RunAsync(request.With("@Baseline", "1440"), node);
            DataRow Row(ReportRun run, string wait) => run.Results[0].Rows.Single(r => (string)r["WaitType"] == wait);

            StringAssert.StartsWith(day.Note, "Baseline: ");
            Assert.AreEqual(-0.5, Convert.ToDouble(Row(day, "LCK_M_X")["diff_WaitTimeMsPerSec"]), 0.01);
            Assert.AreEqual(0d, Row(day, "PAGEIOLATCH_SH")["compare_WaitTimeMsPerSec"]);
            Assert.AreEqual(-1d, Row(day, "WRITELOG")["diff_WaitTimeMsPerSec"]);
            Assert.AreEqual("WRITELOG", day.Results[0].Rows[^1]["WaitType"], "After those there are now");
            var headers = day.Results[0].Result.Columns.Select(c => c.Header).ToList();
            Assert.AreEqual(headers.IndexOf("Wait (ms/sec)") + 1, headers.IndexOf("Baseline Wait (ms/sec)"));
            Assert.AreEqual(headers.IndexOf("Wait (ms/sec)") + 2, headers.IndexOf("Diff Wait (%)"));

            // The day before's are at the times that they are compared to
            var (one, all) = (day.Charts[0], day.Charts[1]);
            CollectionAssert.IsSubsetOf(Times(one.Overlays!.Single().Table).ToArray(), Times(one.Table).ToArray());
            CollectionAssert.IsSubsetOf(Times(all.Overlays!.Single().Table).ToArray(), Times(all.Table).ToArray());
            foreach (var chart in day.Charts) Assert.IsTrue(chart.Render(600, 320, withPoints: true).Points.Groups.Count > 0);
            static IEnumerable<DateTime> Times(DataTable table) => table.Rows.Cast<DataRow>().Where(r => r["WaitTimeMsPerSec"] is not DBNull).Select(r => (DateTime)r["Time"]);

            var average = await page.RunAsync(request.With("@Baseline", "1440").With("@BaselineLine", "Average"), node);
            Assert.AreEqual(1, average.Charts[0].Overlays!.Single().Table.Rows.Cast<DataRow>().Select(r => r["WaitTimeMsPerSec"]).Distinct().Count());

            var usual = await page.RunAsync(request.With("@Baseline", "Baseline"), node);
            Assert.AreEqual("Baseline: median of the previous 4 weeks", usual.Note);
            Assert.AreEqual(DBNull.Value, Row(usual, "LCK_M_X")["compare_WaitTimeMsPerSec"], "Nothing was collected then");
        }
        finally
        {
            Execute($"DELETE dbo.Waits WHERE SnapshotDate < DATEADD(hh,-20,GETUTCDATE()); DELETE dbo.WaitType WHERE WaitType = 'WRITELOG' AND NOT EXISTS(SELECT 1 FROM dbo.Waits W WHERE W.WaitTypeID = dbo.WaitType.WaitTypeID);");
        }
    }

    [TestMethod]
    public async Task Waits_AreOnlyForInstancesTheyCanSee()
    {
        var page = await OpenAsync(ByInstance("SQL1"));
        var node = page.Node("SQL1");
        await Assert.ThrowsAsync<InstanceAccessException>(() => page.RunAsync(Waits(page, node).With("@InstanceID", ids["SQL2"]), node));
    }
}
