using DBADashGUI.CustomReports;
using DBADashWeb.Reports;
using DBADashWeb.Security;
using DBADashWeb.Tree;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Data;

namespace DBADashWeb.Test;

/// <summary>The Object Execution tab.  SQL1 has a second object, and what both did the day before and for the last two weeks</summary>
public partial class RepositorySqlTests
{
    private static async Task WithHistoryAsync(Func<ReportPage, TreeNode, Task> test)
    {
        Execute($"""
            INSERT INTO dbo.DBObjects(DatabaseID,ObjectType,object_id,SchemaName,ObjectName,IsActive) SELECT DatabaseID, 'FN', 1002, 'sales', 'Order_Total', 1 FROM dbo.Databases WHERE database_id = 5 AND InstanceID = {ids["SQL1"]};
            INSERT INTO dbo.ObjectExecutionStats(InstanceID,ObjectID,SnapshotDate,PeriodTime,total_worker_time,total_elapsed_time,total_logical_reads,total_logical_writes,total_physical_reads,execution_count,IsCompile)
            SELECT D.InstanceID, O.ObjectID, DATEADD(mi,-P.m,DATEADD(mi,-20,CONVERT(DATETIME2(0),GETUTCDATE()))), 60000000, IIF(O.ObjectName = 'Order_Total',0,1000000), P.ms * 1000, 100, 0, 0, 100, 0
            FROM (VALUES('Order_Total',0,50),('Order_Total',1440,100),('Order_Get',1440,4000),('Order_Get',10080,1000),('Order_Get',20160,3000)) P(name,m,ms)
            JOIN dbo.DBObjects O ON O.ObjectName = P.name JOIN dbo.Databases D ON D.DatabaseID = O.DatabaseID AND D.InstanceID = {ids["SQL1"]};
            """);
        try
        {
            var page = await OpenAsync(ByInstance("SQL1"));
            await test(page, page.Node("SQL1"));
        }
        finally
        {
            Execute("""
                DELETE dbo.ObjectExecutionStats WHERE execution_count = 100;
                DELETE dbo.DBObjects WHERE ObjectName = 'Order_Total';
                """);
        }
    }

    private static ReportRequest ObjectExecution(ReportPage page, TreeNode node) => new(TabReports.For("Object Execution", node, page.Catalogue)[0].Report);

    private static ReportRequest? Follow(ReportPage page, ReportRun run, string column, DataRow row) => (ReportLinks.Open(run.Results[0].Links[column], column, row, run, page.Catalogue) as LinkTarget.Report)?.Request;

    [TestMethod]
    public Task ObjectExecution_HasTheChartOfTheObjectClicked() => WithHistoryAsync(async (page, node) =>
    {
        var scope = page.Scope(node);
        var list = await page.Runner.RunAsync(ObjectExecution(page, node), scope, default);
        var rows = list.Results[0].Rows;
        Assert.AreEqual("Order_Get,Order_Total", string.Join(",", rows.Select(r => r["ObjectName"])), "The most used first");
        Assert.AreEqual(0, list.Charts.Count);

        // Names only: the type is Stored Procedure
        Assert.AreEqual("Order_Get", rows[0]["ObjectName"]);
        Assert.AreEqual("Stored Procedure", rows[0]["TypeDescription"]);
        Assert.AreEqual(string.Empty, Filtered("proc"));
        Assert.AreEqual("Order_Total", Filtered("der_to"));
        Assert.AreEqual("Order_Total", Filtered("SALES"), "The schema, but not the database: that is Sales for both");
        Assert.AreEqual("Order_Get,Order_Total", Filtered("order"));
        string Filtered(string filter) => string.Join(",", list.Results[0].Matching(filter, GridState.Default).Select(r => r["ObjectName"]));

        Assert.IsFalse(list.Results[0].Result.Columns.Any(c => c.Header.StartsWith("Baseline") || c.Header.StartsWith("Diff")));

        var clicked = Follow(page, list, "ObjectName", rows[1])!;
        var open = await page.Runner.RunAsync(clicked, scope, default, list);
        Assert.AreSame(list.Results, open.Results, "Not loaded again");
        var chart = open.Charts.Single();
        Assert.AreEqual("Sales | sales.Order_Total", chart.Title);
        Assert.IsTrue(chart.HasData);
        Assert.AreEqual(0.0005d, chart.Table.Rows.Cast<DataRow>().Max(r => Convert.ToDouble(r["AvgDuration"])), 0.00001);
        // In their time zone
        var last = chart.Table.Rows.Cast<DataRow>().Where(r => Convert.ToDouble(r["ExecutionsPerMin"]) > 0).Max(r => (DateTime)r["SnapshotDate"]);
        Assert.AreEqual(0, (last - DateTime.UtcNow.AddHours(9).AddMinutes(-20)).TotalMinutes, 2.5);
        Assert.IsNull(Follow(page, open, "ObjectName", rows[1]), "It is there already");
        Assert.IsNotNull(Follow(page, open, "ObjectName", rows[0]));

        // What is loaded again, and what isn't
        Assert.AreSame(list.Results, (await page.Runner.RunAsync(clicked.With("@Measures", "TotalWrites"), scope, default, open)).Results);
        Assert.AreEqual(1, (await page.Runner.RunAsync(clicked.With("@Types", "P"), scope, default, open)).Results[0].Rows.Count);
        Assert.AreNotSame(list.Results, (await page.Runner.RunAsync(clicked, page.Scope(node), default, open)).Results);
    });

    [TestMethod]
    public Task ObjectExecution_IsComparedToAnEarlierPeriod() => WithHistoryAsync(async (page, node) =>
    {
        var id = (long)Query("SELECT ObjectID FROM dbo.DBObjects WHERE ObjectName = 'Order_Total'").Rows[0][0];
        async Task<ReportRun> Run(string baseline) => await page.RunAsync(ObjectExecution(page, node).With("@Baseline", baseline).With("@ChartInstanceID", ids["SQL1"]).With("@ChartObjectID", id), node);
        static DataRow Row(ReportRun run, string name) => run.Results[0].Rows.Single(r => (string)r["ObjectName"] == name);

        var day = await Run("1440");
        StringAssert.StartsWith(day.Note, "Baseline: ");
        Assert.AreEqual(-0.5, Convert.ToDouble(Row(day, "Order_Total")["diff_avg_duration_pct"]), 0.001);
        Assert.AreEqual(DBNull.Value, Row(day, "Order_Total")["diff_avg_cpu_pct"], "It had no CPU time to compare to");
        var headers = day.Results[0].Result.Columns.Select(c => c.Header).ToList();
        Assert.AreEqual(headers.IndexOf("Avg Duration (sec)") + 1, headers.IndexOf("Baseline Avg Duration (sec)"));
        Assert.AreEqual(headers.IndexOf("Avg Duration (sec)") + 2, headers.IndexOf("Diff Avg Duration (%)"));
        var diff = day.Results[0].Result.Columns.Single(c => c.Header == "Diff Avg Duration (%)");
        Assert.AreEqual(DBADashSharedGUI.DashColors.GreenLight, diff.GetStyle(Row(day, "Order_Total"))!.BackColor);
        // The day before's is at the time that it is compared to
        var chart = day.Charts.Single();
        DateTime When(DataTable table) => table.Rows.Cast<DataRow>().Single(r => r["AvgDuration"] is not DBNull && Convert.ToDouble(r["AvgDuration"]) > 0).Field<DateTime>("SnapshotDate");
        Assert.AreEqual(When(chart.Table), When(chart.Overlays![0].Table));

        var usual = await Run("Baseline");
        Assert.AreEqual("Baseline: median of the previous 4 weeks", usual.Note);
        Assert.AreEqual(0.02, Convert.ToDouble(Row(usual, "Order_Get")["compare_avg_duration_sec"]), 0.0001, "10ms and 30ms");
        Assert.AreEqual(DBNull.Value, Row(usual, "Order_Total")["compare_avg_duration_sec"]);
    });

    [TestMethod]
    public Task ObjectExecution_SaysWhichInstanceForSeveral() => WithHistoryAsync(async (page, node) =>
    {
        var both = await OpenAsync(ByInstance("SQL1", "SQL2"));
        var list = await both.RunAsync(new ReportRequest(ObjectExecutionReport.Report), both.Root);
        Assert.AreEqual("Instance", list.Results[0].Result.Columns[0].Header);
        var other = list.Results[0].Rows.Single(r => (int)r["InstanceID"] == ids["SQL2"]);
        var open = await both.RunAsync(Follow(both, list, "ObjectName", other)!, both.Root);
        Assert.IsTrue(open.Charts.Single().HasData);
        var behaviour = ObjectExecutionReport.Report.Behaviour!;
        Assert.AreEqual(0, behaviour.WithoutChart(open)!.Values.Count);
        Assert.IsNull(behaviour.WithoutChart(list));
        Assert.IsTrue(open.Results[0].Rows.Where(r => ObjectExecutionReport.Report.Behaviour!.IsCurrent(open.Request, r)).SequenceEqual(open.Results[0].Rows.Where(r => (int)r["InstanceID"] == ids["SQL2"])));
        Assert.IsFalse((await page.RunAsync(ObjectExecution(page, node), node)).Results[0].Result.Columns.Any(c => c.Header == "Instance"));
    });

    [TestMethod]
    public Task ObjectExecution_OpensFromOtherTabs() => WithHistoryAsync(async (page, node) =>
    {
        // A bar on Performance
        var performance = await page.RunAsync(TabReports.For("Performance", node, page.Catalogue)[0], node);
        var bars = Points(page, performance).Where(p => p.Chart == "Object Execution").ToList();
        Assert.IsTrue(bars.Count > 0 && bars.All(b => (long)b.Row["ObjectID"] > 0));
        var one = await page.RunAsync(((LinkTarget.Report)bars[0].Target).Request, node);
        Assert.AreEqual(1, one.Results[0].Rows.Count);
        Assert.IsTrue(one.Charts.Single().HasData, "The only one has its chart");
        Assert.IsNull(ObjectExecutionReport.Report.Behaviour!.WithoutChart(one));
        Assert.IsNull(Follow(page, one, "ObjectName", one.Results[0].Rows[0]));

        // A name, in Query Stats and in deadlocks
        async Task<string> Names(string name) => string.Join(",", (await page.RunAsync(ObjectExecutionReport.ForName(ids["SQL1"], null, name)!, node)).Results[0].Rows.Select(r => r["ObjectName"]));
        Assert.AreEqual("Order_Total", await Names("Sales.sales.Order_Total"));
        Assert.AreEqual("", await Names("dbo.Order_Total"));
        Assert.AreEqual("", await Names("Other.sales.Order_Total"));
        await Assert.ThrowsAsync<InstanceAccessException>(() => page.RunAsync(ObjectExecutionReport.ForName(ids["SQL2"], null, "Order_Get")!, node));

        // Its statements
        var list = await page.RunAsync(ObjectExecution(page, node), node);
        var link = (LinkTarget.Lookup)ReportLinks.Open(list.Results[0].Links["Query Stats"], "Query Stats", list.Results[0].Rows[0], list, page.Catalogue)!;
        var statements = ((LinkTarget.Report)(await link.Find(page.Repository, default))!).Request;
        Assert.AreEqual("dbo.Order_Get", statements.Values["@ObjectName"]);
        await page.RunAsync(statements, node);
        await Assert.ThrowsAsync<InstanceAccessException>(() => link.Find(RepositoryFor(ByInstance("SQL2")), default));
    });
}
