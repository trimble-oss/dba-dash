using DBADashWeb.Reports;
using DBADashWeb.Tree;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Data;

namespace DBADashWeb.Test;

/// <summary>The Slow Queries tab.  SQL1 also has queries from another database, app and session, and one that has no object and failed</summary>
public partial class RepositorySqlTests
{
    private static async Task WithSlowQueriesAsync(Func<ReportPage, Task> test)
    {
        // At 20 minutes ago, for 3, 7 and 45 seconds, and 2 seconds of CPU
        Execute($"""
            INSERT INTO dbo.Databases(InstanceID,name,database_id,create_date,IsActive,compatibility_level,is_auto_close_on,is_master_key_encrypted_by_server,is_published,is_subscribed,is_merge_published,is_distributor,is_sync_with_backup,is_broker_enabled,is_date_correlation_on,state)
            VALUES({ids["SQL1"]},'Slow',61,GETUTCDATE(),1,160,0,0,0,0,0,0,0,0,0,6);
            DECLARE @DB INT = SCOPE_IDENTITY(), @Pool INT, @Time DATETIME2(3) = DATEADD(mi,-20,GETUTCDATE());
            INSERT INTO dbo.ResourceGovernorResourcePools(InstanceID,SnapshotDate,pool_id,name,total_cpu_usage_ms,cache_memory_kb,compile_memory_kb,used_memgrant_kb,total_memgrant_count,total_memgrant_timeout_count,active_memgrant_count,active_memgrant_kb,memgrant_waiter_count,max_memory_kb,used_memory_kb,target_memory_kb,out_of_memory_count,min_cpu_percent,max_cpu_percent,min_memory_percent,max_memory_percent,IsActive)
            VALUES({ids["SQL1"]},@Time,256,'SlowPool',0,0,0,0,0,0,0,0,0,0,0,0,0,0,100,0,100,1),({ids["SQL1"]},@Time,257,'OtherPool',0,0,0,0,0,0,0,0,0,0,0,0,0,0,100,0,100,1);
            SELECT @Pool = ResourcePoolID FROM dbo.ResourceGovernorResourcePools WHERE InstanceID = {ids["SQL1"]} AND name = 'SlowPool';
            INSERT INTO dbo.SlowQueries(InstanceID,DatabaseID,event_type,object_name,timestamp,duration,cpu_time,logical_reads,physical_reads,writes,username,text,client_hostname,client_app_name,result,Uniqueifier,session_id,context_info)
            VALUES({ids["SQL1"]},@DB,'rpc_completed','Slow_Get',@Time,3000000,2000000,1,1,1,'u1','EXEC Slow_Get','H1','A1','0 - OK',9001,1161,0x0A0B),
            ({ids["SQL1"]},@DB,'rpc_completed','Slow_Get',@Time,7000000,2000000,1,1,1,'u1','EXEC Slow_Get','H1','A1','0 - OK',9002,1161,NULL),
            ({ids["SQL1"]},@DB,'sql_batch_completed',NULL,@Time,45000000,2000000,1,1,1,'u2','SELECT 1','H1','A2','2 - Abort',9003,1162,NULL);
            UPDATE dbo.SlowQueries SET ResourcePoolID = CASE Uniqueifier WHEN 9003 THEN (SELECT ResourcePoolID FROM dbo.ResourceGovernorResourcePools WHERE InstanceID = {ids["SQL1"]} AND name = 'OtherPool') ELSE @Pool END WHERE Uniqueifier BETWEEN 9001 AND 9003;
            """);
        try
        {
            await test(await OpenAsync(ByInstance("SQL1", "SQL2")));
        }
        finally
        {
            Execute("DELETE dbo.SlowQueries WHERE Uniqueifier BETWEEN 9001 AND 9003; DELETE dbo.Databases WHERE name = 'Slow'; DELETE dbo.ResourceGovernorResourcePools WHERE name IN('SlowPool','OtherPool');");
        }
    }

    private static ReportRequest SlowQueries(ReportPage page, TreeNode node) => TabReports.For("Slow Queries", node, page.Catalogue).Single();

    private static List<string> Grouped(ReportRun run) => run.Results[0].Rows.Select(r => Convert.ToString(r["Grp"])!).Order(StringComparer.Ordinal).ToList();

    private static string GroupColumn(ReportRun run) => run.Results[0].Result.Columns.First(c => c.Column.ColumnName == "Grp").Header;

    [TestMethod]
    public Task SlowQueries_AreGroupedAsInTheWindowsApp() => WithSlowQueriesAsync(async page =>
    {
        async Task<ReportRun> Run(TreeNode node) => await page.RunAsync(SlowQueries(page, node), node);

        var all = await Run(page.Root);
        Assert.AreEqual("Instance", GroupColumn(all));
        Assert.AreEqual(2, all.Results[0].Rows.Count);
        var instance = await Run(page.Node("SQL1"));
        Assert.AreEqual("Database Name", GroupColumn(instance));
        CollectionAssert.AreEqual(new[] { "Sales", "Slow" }, Grouped(instance));

        // The state after the name in the tree isn't part of it, and the other databases of the instance aren't there
        var node = All(page.Root).First(n => n.Kind == NodeKind.Database && n.DatabaseName == "Slow");
        Assert.AreNotEqual("Slow", node.Text);
        var database = await Run(node);
        Assert.AreEqual("Object Name", GroupColumn(database));
        CollectionAssert.AreEqual(new[] { "", "Slow_Get" }, Grouped(database));

        List<string> Offered(TreeNode of) => ReportParameters.Pickers(SlowQueriesReport.Summary, page.Scope(of)).First(p => p.ParameterName == "@GroupBy").PickerItems.Values.ToList();
        CollectionAssert.IsSubsetOf(new[] { "Instance", "Database Name", "Workload Group" }, Offered(page.Node("SQL1")));
        Assert.IsFalse(Offered(node).Any(g => g is "Instance" or "Database Name"));
    });

    [TestMethod]
    public Task SlowQueries_OpenAGroupByTheNext() => WithSlowQueriesAsync(async page =>
    {
        var run = await page.RunAsync(SlowQueries(page, page.Root), page.Root);
        var groups = new List<string> { GroupColumn(run) };
        for (var i = 0; i < 20 && run.Request.Report == SlowQueriesReport.Summary; i++)
        {
            var row = run.Results[0].Rows.FirstOrDefault(r => Convert.ToString(r["Grp"]) is "SQL1" or "Slow" or "A1" or "H1" or "Slow_Get" or "u1" or "rpc_completed" or "0 - OK");
            Assert.IsNotNull(row, $"{GroupColumn(run)}: {string.Join(", ", Grouped(run))}");
            run = await page.RunAsync(Follow(page, run, "Grp", row)!, page.Root);
            if (run.Request.Report == SlowQueriesReport.Summary) groups.Add(GroupColumn(run));
        }

        Assert.AreEqual("Instance,Database Name,App,Client,Object Name,Username,Event Type,Result", string.Join(",", groups));
        Assert.AreEqual(2, run.Results[0].Rows.Count, "Then the queries");
        Assert.AreEqual("Slow Queries: SQL1 | Slow | A1 | H1 | Slow_Get | u1 | rpc_completed | 0 - OK", run.Request.Name);
    });

    [TestMethod]
    public Task SlowQueries_CountsOpenTheQueriesCounted() => WithSlowQueriesAsync(async page =>
    {
        var node = page.Node("SQL1");
        // By each thing there is, whether or not it has a value
        foreach (var group in ReportParameters.Pickers(SlowQueriesReport.Summary, page.Scope(node)).First(p => p.ParameterName == "@GroupBy").PickerItems.Keys)
        {
            foreach (var metric in new[] { "duration", "cpu_time" })
            {
                var scope = page.Scope(node);
                var run = await page.Runner.RunAsync(SlowQueries(page, node).With("@GroupBy", group).With("@Metric", metric), scope, default);
                var total = 0;
                foreach (var row in run.Results[0].Rows)
                {
                    foreach (var column in run.Results[0].Links.Keys.Where(c => c != "Grp" && Convert.ToInt32(row[c]) > 0))
                    {
                        var detail = await page.Runner.RunAsync(Follow(page, run, column, row)!, scope, default);
                        Assert.AreEqual(Convert.ToInt32(row[column]), detail.Results[0].Rows.Count, $"{group} {metric} {row["Grp"]} {column}");
                    }
                    total += Convert.ToInt32(row["Total"]);
                }
                Assert.IsTrue(total > 3, $"{group}");
            }
        }
    });

    [TestMethod]
    public Task SlowQueries_CountsKeepToTheRangeAskedFor() => WithSlowQueriesAsync(async page =>
    {
        var node = page.Node("SQL1");
        var run = await page.RunAsync(SlowQueries(page, node).With("@DurationFromMs", 6000L).With("@DurationToMs", 8000L).With("@DatabaseName", "Slow"), node);
        var opened = Follow(page, run, "5-10 seconds", run.Results[0].Rows.Single())!;
        Assert.AreEqual(6000L, opened.Values["@DurationFromMs"]);
        Assert.AreEqual(8000L, opened.Values["@DurationToMs"]);
        Assert.AreEqual(1, (await page.RunAsync(opened, node)).Results[0].Rows.Count);
    });

    [TestMethod]
    public Task SlowQueries_LinkToTheObjectAndSession() => WithSlowQueriesAsync(async page =>
    {
        var node = page.Node("SQL1");
        var run = await page.RunAsync(new ReportRequest(SlowQueriesReport.Detail).With("@SessionID", "1161"), node);
        var result = run.Results[0];
        Assert.AreEqual(2, result.Rows.Count);
        Assert.AreEqual("0x0A0B", result.Rows.Single(r => r["context_info"] is string)["context_info"]);
        Assert.IsFalse(result.Result.Columns.Any(c => c.Header == "Workload Group"), "There is nothing in it");
        Assert.IsNotNull(result.Result.Columns.First(c => c.Header == "Result").GetStyle(result.Rows[0]));

        var target = Follow(page, run, "object_name", result.Rows[0])!;
        Assert.AreSame(ObjectExecutionReport.Report, target.Report);
        Assert.AreEqual("Slow", target.Values["@DatabaseName"]);

        var slowest = Query("SELECT DATEADD(ms,-7000,timestamp), timestamp FROM dbo.SlowQueries WHERE Uniqueifier = 9002").Rows[0];
        var session = Follow(page, run, "session_id", result.Rows[0])!;
        Assert.AreEqual((1161, slowest[0], slowest[1]), ((int)session.Values["@SessionID"]!, session.Values["@SnapshotDateFrom"], session.Values["@SnapshotDateTo"]));
        Assert.AreEqual(0, (await page.RunAsync(session, node)).Results[0].Rows.Count, "It wasn't seen");
        // One that was
        var seen = await page.RunAsync(TabReports.RunningQueries(ids["SQL1"], DateTime.UtcNow.AddHours(-1), DateTime.UtcNow, 60), node);
        Assert.IsTrue(seen.Results[0].Rows.Count > 1);
        Assert.IsTrue(seen.Results[0].Rows.All(r => Convert.ToInt32(r["session_id"]) == 60));
    });

    [TestMethod]
    public Task SlowQueries_ByResourcePool() => WithSlowQueriesAsync(async page =>
    {
        var node = page.Node("SQL1");
        var byPool = SlowQueries(page, node).With("@GroupBy", "resource_pool");
        var run = await page.RunAsync(byPool, node);
        CollectionAssert.AreEqual(new[] { "", "OtherPool", "SlowPool" }, Grouped(run));
        CollectionAssert.AreEqual(new[] { "SlowPool" }, Grouped(await page.RunAsync(byPool.With("@ResourcePool", "SlowPool"), node)));
        CollectionAssert.AreEqual(new[] { "OtherPool" }, Grouped(await page.RunAsync(byPool.With("@ExcludeResourcePool", "SlowPool"), node)));
        // What the Windows app sent for a filter by a pool
        Assert.AreEqual(0, (await page.RunAsync(byPool.With("@ResourcePool", "SlowPool").With("@ExcludeResourcePool", "SlowPool"), node)).Results[0].Rows.Count);

        var opened = await page.RunAsync(Follow(page, run, "Grp", run.Results[0].Rows.First(r => r["Grp"] is "SlowPool"))!, node);
        CollectionAssert.AreEqual(new[] { "Slow" }, Grouped(opened));
    });

    [TestMethod]
    public Task SlowQueries_CanBeFilteredByBinary() => WithSlowQueriesAsync(async page =>
    {
        var node = page.Node("SQL1");
        var request = new ReportRequest(SlowQueriesReport.Detail);
        var typed = ReportParameters.Parse(request.Parameter("@ContextInfo")!, " 0x0a0b ");
        Assert.AreEqual("0x0A0B", ReportParameters.Text(typed));
        Assert.AreEqual(1, (await page.RunAsync(request.With("@ContextInfo", typed), node)).Results[0].Rows.Count);
        Assert.Throws<ReportException>(() => ReportParameters.Parse(request.Parameter("@ContextInfo")!, "nothing"));
    });
}
