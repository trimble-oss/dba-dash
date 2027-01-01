using DBADashGUI.CustomReports;
using DBADashWeb.Data;
using DBADashWeb.Reports;
using DBADashWeb.Security;
using DBADashWeb.Tree;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Data.SqlClient;
using System.Data;

namespace DBADashWeb.Test;

/// <summary>Every tab and report, run as the web app runs them.</summary>
public partial class RepositorySqlTests
{
    /// <summary>Tabs that aren't reports.  They have their own tests</summary>
    private static readonly string[] NotReports = ["Timeline"];

    private static void CreateReports()
    {
        Execute("CREATE PROC UserReport.ByInstance(@InstanceIDs dbo.IDs READONLY, @Name NVARCHAR(128) = NULL) AS SELECT I.InstanceID, I.ConnectionID FROM dbo.Instances I WHERE EXISTS(SELECT 1 FROM @InstanceIDs T WHERE T.ID = I.InstanceID) AND (@Name IS NULL OR I.ConnectionID = @Name);");
        Execute("CREATE PROC UserReport.Everyone AS SELECT ConnectionID FROM dbo.Instances;");
        Execute("CREATE PROC UserReport.Secret(@InstanceIDs dbo.IDs READONLY) AS SELECT 1 AS Secret;");
        Execute("""INSERT INTO dbo.CustomReport(SchemaName,ProcedureName,MetaData) VALUES('UserReport','Secret','{"ReportName":"For DBAs","ReportVisibilityRole":"NotTheirs"}')""");
        Execute("CREATE PROC UserReport.Broken(@InstanceIDs dbo.IDs READONLY) AS SELECT 1 AS Broken;");
        Execute("""INSERT INTO dbo.CustomReport(SchemaName,ProcedureName,MetaData) VALUES('UserReport','Broken','{"CustomReportResults":{"0":{"Columns":{"Broken":{"Link":{"$type":"System.IO.FileInfo, System.Private.CoreLib","fileName":"x"}}}}}}')""");
    }

    private sealed record ReportPage(Repository Repository, ReportCatalogue Catalogue, ReportRunner Runner, TreeNode Root)
    {
        public ReportScope Scope(TreeNode node) => new(node, DateTime.UtcNow.AddHours(-1), DateTime.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Tokyo Standard Time")) { AppliesTo = Catalogue.AppliesTo };

        public Task<ReportRun> RunAsync(ReportRequest request, TreeNode node) => Runner.RunAsync(request, Scope(node), CancellationToken.None);

        public TreeNode Node(string text) => All(Root).First(n => n.Text == text);
    }

    private static IEnumerable<TreeNode> All(TreeNode node) => node.Children.SelectMany(All).Prepend(node);

    private static async Task<ReportPage> OpenAsync(AccessProfile profile)
    {
        WebParts.Register();
        var repository = RepositoryFor(profile);
        var messenger = MessengerFor(true, null, profile).Messenger;
        var catalogue = new ReportCatalogue(repository, NullLogger<ReportCatalogue>.Instance);
        await catalogue.LoadAsync(await repository.GetUserAsync());
        // With every tab, whatever has been collected
        var rows = (await messenger.WithActionsAsync((await repository.GetInstancesAsync(null, null, [])).Rows.Cast<DataRow>().Select(InstanceRow.From)))
            .Select(r => r with { HasMetadata = true, HasResourceGovernor = true, HasLatchStats = true, HasSpinlockStats = true, HasServiceBroker = true, HasFailoverCluster = true, HasElasticJobs = r.IsAzure, ElasticPool = r.IsAzure ? "Pool" : null }).ToList();
        var root = TreeBuilder.Build("Test", rows, [], catalogue.AddTo);
        foreach (var folder in All(root).Where(n => n.Kind == NodeKind.DatabasesFolder).ToList())
        {
            var databases = await repository.GetDatabasesAsync(folder.Instances[0].InstanceID);
            TreeBuilder.AddDatabases(folder, databases.Rows.Cast<DataRow>().Select(r => ((int)r["DatabaseID"], (string)r["name"], (string)r["Status"])), true);
            foreach (var database in folder.Children.Where(c => c.Kind == NodeKind.Database)) catalogue.AddTo(database);
        }
        return new ReportPage(repository, catalogue, new ReportRunner(repository, catalogue, messenger, NullLogger<ReportRunner>.Instance), root);
    }

    /// <summary>Runs all of the tabs of all of the nodes, and what the first row of each links to</summary>
    private static async Task<(int Count, List<string> Problems)> RunEverythingAsync(ReportPage page, Func<ReportRun, string?> check)
    {
        var problems = new List<string>();
        var done = new HashSet<string>();
        foreach (var node in All(page.Root))
        {
            foreach (var tab in TabRules.For(node, true).Where(t => t is not ("DBA Dash" or "Reports")))
            {
                var requests = TabReports.For(tab, node, page.Catalogue);
                if (requests.Count == 0 && !NotReports.Contains(tab) && tab != "Security") problems.Add($"{node.Path} {tab}: nothing to show");
                foreach (var request in requests) await RunAsync($"{node.Kind} {tab}", request, node, 0);
            }
        }
        return (done.Count, problems);

        async Task RunAsync(string path, ReportRequest request, TreeNode node, int depth)
        {
            path += $" > {request.Report.ReportName}";
            // Each instance only once for each report and way to get to it
            if (!done.Add($"{path} {string.Join(",", node.Instances.Select(i => i.InstanceID))}")) return;
            try
            {
                var run = await page.RunAsync(request, node);
                if (check(run) is { } problem) problems.Add($"{path}: {problem}");
                foreach (var result in run.Results.Where(r => r.Rows.Count > 0 && depth < 2))
                {
                    foreach (var (column, link) in result.Links)
                    {
                        if (ReportLinks.Open(link, column, result.Rows[0], run, page.Catalogue) is LinkTarget.Report target) await RunAsync($"{path}.{column}", target.Request, node, depth + 1);
                    }
                }
            }
            catch (Exception ex)
            {
                problems.Add($"{path}: {ex.GetType().Name} {ex.Message}");
            }
        }
    }

    [TestMethod]
    public async Task EveryTabAndReport_Runs()
    {
        var (count, problems) = await RunEverythingAsync(await OpenAsync(Everything("web_app")), _ => null);

        Assert.AreEqual(0, problems.Count, string.Join("\n", problems));
        Assert.IsTrue(count > 200, $"{count} reports");
    }

    /// <summary>Someone with some of the instances has the same tabs, and there is nothing in them about the others</summary>
    [TestMethod]
    public async Task EveryTabAndReport_IsOnlyForInstancesTheyCanSee()
    {
        var page = await OpenAsync(ByInstance("SQL1", "az|DB1"));
        var hidden = new[] { "SQL2", "SQL3", "DB2" };
        var hiddenIDs = new[] { ids["SQL2"], ids["SQL3"], ids["az|DB2"] };
        var rows = 0;

        var (_, problems) = await RunEverythingAsync(page, run =>
        {
            foreach (DataTable table in run.Results.Select(r => r.Result.Table).Concat(run.Charts.Select(c => c.Table)))
            {
                foreach (DataRow row in table.Rows)
                {
                    rows++;
                    if (table.Columns.Contains("InstanceID") && row["InstanceID"] is int id && hiddenIDs.Contains(id)) return $"has instance {id}";
                    if (row.ItemArray.OfType<string>().FirstOrDefault(text => hidden.Any(text.Contains)) is { } text) return $"has \"{text}\"";
                }
            }
            return null;
        });

        // One doesn't say which instances it is for, and the other only does for one of them
        problems.RemoveAll(p => (p.Contains("> Everyone:") || p.Contains("> GoBack:")) && p.Contains(nameof(InstanceAccessException)));
        Assert.IsTrue(rows > 500, $"{rows} rows");
        Assert.AreEqual(0, problems.Count, string.Join("\n", problems));
    }

    [TestMethod]
    public async Task CustomReports_AreShownAndRunAsTheirProcedureAndRoleAllow()
    {
        var some = await OpenAsync(ByInstance("SQL1"));
        var all = await OpenAsync(Everything());

        var byInstance = some.Node("ByInstance").Reports[0];
        Assert.AreEqual("SQL1", string.Join(",", (await some.RunAsync(new ReportRequest(byInstance), some.Root)).Results[0].Rows.Select(r => r["ConnectionID"])));
        await Assert.ThrowsAsync<InstanceAccessException>(() => some.RunAsync(new ReportRequest(byInstance).With("@InstanceIDs", ids["SQL2"]), some.Root));
        await Assert.ThrowsAsync<InstanceAccessException>(() => some.RunAsync(new ReportRequest(some.Catalogue.FindReport("Everyone")!), some.Root));
        Assert.AreEqual(6, (await all.RunAsync(new ReportRequest(all.Node("Everyone").Reports[0]), all.Root)).Results[0].Rows.Count);
        // The role isn't one the procedure knows about, so it is for the app to check
        Assert.IsFalse(All(all.Root).Any(n => n.Text is "For DBAs" or "Broken"));
        var secret = all.Catalogue.FindReport("Secret")!;
        Assert.AreEqual("For DBAs", secret.ReportName);
        await Assert.ThrowsAsync<ReportException>(() => all.RunAsync(new ReportRequest(secret), all.Root));
        await Assert.ThrowsAsync<ReportException>(() => all.RunAsync(new ReportRequest(all.Catalogue.FindReport("Broken")!), all.Root));
    }

    [TestMethod]
    public async Task Dates_AreInTheirTimeZoneAndGoBackInUtc()
    {
        var page = await OpenAsync(Everything());
        var instance = page.Node("SQL1");
        var run = await page.RunAsync(TabReports.For("Running Queries", instance, page.Catalogue)[0], instance);
        var utc = (DateTime)Query($"SELECT MIN(SnapshotDateUTC) FROM dbo.RunningQueriesSummary WHERE InstanceID = {ids["SQL1"]}").Rows[0][0];

        Assert.IsTrue(run.Results[0].Rows.Any(r => (DateTime)r["SnapshotDateUTC"] == utc.AddHours(9)));
        var latest = run.Results[0].Rows.MaxBy(r => (DateTime)r["SnapshotDateUTC"])!;
        var target = (LinkTarget.Report)ReportLinks.Open(run.Results[0].Links["SnapshotDateUTC"], "SnapshotDateUTC", latest, run, page.Catalogue)!;
        Assert.AreEqual(((DateTime)latest["SnapshotDateUTC"]).AddHours(-9), target.Request.Values["@SnapshotDate"]);
        Assert.AreEqual(3, (await page.RunAsync(target.Request, instance)).Results[0].Rows.Count, "The three sessions at that time");
    }

    /// <summary>For an instance the tab has the snapshots of all of its databases, as does the link from the list of instances</summary>
    [TestMethod]
    public async Task SchemaSnapshots_AreOfTheDatabaseOrAllOfThem()
    {
        Execute("INSERT INTO dbo.DDLSnapshots(DatabaseID,SnapshotDate,ValidatedDate,Created,Modified,Dropped) SELECT DatabaseID,'20200101','20200102',1,2,3 FROM dbo.Databases");
        try
        {
            var page = await OpenAsync(ByInstance("SQL1", "SQL2"));
            var instance = page.Node("SQL1");
            async Task<int> Rows(TreeNode node) => (await page.RunAsync(TabReports.For("Snapshot Summary", node, page.Catalogue).Single(), node)).Results[0].Rows.Count;
            var databases = (int)Query($"SELECT COUNT(*) FROM dbo.Databases WHERE InstanceID = {ids["SQL1"]}").Rows[0][0];
            Assert.IsTrue(databases > 0);

            Assert.AreEqual(databases, await Rows(instance));
            Assert.AreEqual(1, await Rows(All(instance).First(n => n.Kind == NodeKind.Database)));

            var links = await LinksAsync(page, TabReports.For("Snapshot Summary", page.Root, page.Catalogue).Single(), page.Root, "InstanceGroupName");
            Assert.AreEqual(2, links.Count);
            foreach (var link in links.Cast<LinkTarget.Report>()) Assert.IsTrue((await page.RunAsync(link.Request, page.Root)).Results[0].Rows.Count > 0);
        }
        finally
        {
            Execute("DELETE dbo.DDLSnapshots");
        }
    }

    private static async Task<List<LinkTarget>> LinksAsync(ReportPage page, ReportRequest request, TreeNode node, string column)
    {
        var run = await page.RunAsync(request, node);
        var result = run.Results.First(r => r.Links.ContainsKey(column));
        return result.Rows.Select(row => ReportLinks.Open(result.Links[column], column, row, run, page.Catalogue)).OfType<LinkTarget>().ToList();
    }

    /// <summary>The plan of a query in a snapshot can be opened, and only by someone who has the instance it ran on</summary>
    [TestMethod]
    public async Task RunningQueryPlans_AreOnlyForInstancesTheyCanSee()
    {
        var everyone = await OpenAsync(Everything());
        var instance = everyone.Node("SQL1");
        var snapshot = (DateTime)Query($"SELECT MAX(SnapshotDateUTC) FROM dbo.RunningQueries WHERE InstanceID = {ids["SQL1"]}").Rows[0][0];
        var links = await LinksAsync(everyone, TabReports.RunningQueries(ids["SQL1"], snapshot, null), instance, "Plan");

        var plan = (LinkTarget.Plan)links.Single();
        StringAssert.Contains(await plan.Load(new PlanSource(everyone.Repository, Reader()), default), "ShowPlanXML");
        StringAssert.Contains(await plan.Load(new PlanSource(RepositoryFor(ByInstance("SQL1")), Reader()), default), "ShowPlanXML");
        await Assert.ThrowsAsync<InstanceAccessException>(() => plan.Load(new PlanSource(RepositoryFor(ByInstance("SQL2")), Reader()), default));

        // The plan of another instance can't be had by saying that it is of one they can see
        static byte[] Key(int id, int extra, int length) => [.. new byte[length - 4], .. BitConverter.GetBytes(System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(id * (length == 8 ? 10 : 1) + extra))];
        var other = new RunningQueryPlan(ids["SQL1"], snapshot, [6, 0, .. Key(ids["SQL2"], 0, 4)], Key(ids["SQL2"], 0, 8), 0, -1);
        Assert.IsNotNull(await everyone.Repository.GetRunningQueryPlanAsync(other), "It is there");
        await Assert.ThrowsAsync<InstanceAccessException>(() => RepositoryFor(ByInstance("SQL1")).GetRunningQueryPlanAsync(other));
    }

    [TestMethod]
    public async Task QueryStatsPlans_AreOnlyForInstancesTheyCanSee()
    {
        var hash = new byte[] { 0, 0, 0, 0, 0, 0, 0, 77 };
        var statements = Query($"SELECT StatementID FROM dbo.QueryStatements WHERE InstanceID = {ids["SQL1"]} ORDER BY StatementKey").Rows.Cast<DataRow>().Select(r => (long)r[0]).ToList();
        StringAssert.Contains(await RepositoryFor(ByInstance("SQL1")).GetQueryStatsPlanAsync(statements[0], hash), "ShowPlanXML");
        Assert.IsNull(await RepositoryFor(Everything()).GetQueryStatsPlanAsync(statements[2], hash), "It wasn't captured");
        Assert.IsNull(await RepositoryFor(Everything()).GetQueryStatsPlanAsync(-1, hash));
        foreach (var statement in statements) await Assert.ThrowsAsync<InstanceAccessException>(() => RepositoryFor(ByInstance("SQL2")).GetQueryStatsPlanAsync(statement, hash));
    }

    /// <summary>A statement says which instance it is from only to the procedure, which is to look at none but those it was given</summary>
    [TestMethod]
    public async Task QueryStatsOfAStatement_AreOnlyFromInstancesTheyCanSee()
    {
        var repository = RepositoryFor(ByInstance("SQL1"));
        async Task<int> Rows(string instance)
        {
            var statement = Query($"SELECT MIN(StatementID) FROM dbo.QueryStatements WHERE InstanceID = {ids[instance]}").Rows[0][0];
            return (await repository.QueryAsync("dbo.QueryStats_Get", [new SqlParameter("@InstanceID", ids["SQL1"]), new SqlParameter("@StatementID", statement)], default)).Rows.Count;
        }

        Assert.AreEqual(1, await Rows("SQL1"));
        Assert.AreEqual(0, await Rows("SQL2"));
        await Assert.ThrowsAsync<InstanceAccessException>(() => repository.QueryAsync("dbo.QueryStats_Get", [new SqlParameter("@StatementID", 1L)], default));
    }

    /// <summary>The time is in their zone in the report, and is part of what a graph is found by</summary>
    [TestMethod]
    public async Task DeadlockGraphs_AreOnlyForInstancesTheyCanSee()
    {
        var page = await OpenAsync(ByInstance("SQL1"));
        var links = new List<LinkTarget.Deadlock>();
        foreach (var node in All(page.Root).Where(n => n.Kind == NodeKind.Deadlocks))
        {
            foreach (var report in node.Reports)
            {
                var run = await page.RunAsync(new ReportRequest(report), node);
                links.AddRange(run.Results.SelectMany(r => r.Links.SelectMany(l => r.Rows.Select(row => ReportLinks.Open(l.Value, l.Key, row, run, page.Catalogue)))).OfType<LinkTarget.Deadlock>());
            }
        }
        var graphs = new List<string?>();
        foreach (var link in links) graphs.Add(await link.Load(page.Repository, default));
        Assert.IsTrue(graphs.Any(g => g?.Contains("deadlock") == true), $"{links.Count} links");
        Assert.IsTrue(graphs.Any(g => g == null), "One wasn't kept");
        await Assert.ThrowsAsync<InstanceAccessException>(() => links[0].Load(RepositoryFor(ByInstance("SQL2")), default));
    }

    /// <summary>The procedure returns a message, rather than something to chart, for an instance that they aren't collected for</summary>
    [TestMethod]
    public async Task QueryStatsCharts_SayWhenThereAreNone()
    {
        var page = await OpenAsync(Everything());
        async Task<ReportRun> Run(string name) => await page.RunAsync(TabReports.For("Query Stats", page.Node(name), page.Catalogue)[0], page.Node(name));

        var collected = await Run("SQL1");
        Assert.IsTrue(collected.Charts.Count > 0);
        foreach (var chart in collected.Charts.Where(c => c.HasData)) Assert.IsTrue(chart.Render(400, 300).Png.Length > 0);
        var none = await Run("SQL3");
        Assert.AreEqual(0, none.Charts.Count);
        StringAssert.Contains((string)none.Results[0].Rows[0]["Message"], "service config tool");
    }

    /// <summary>What the points of a chart open, as when one is clicked, and the chart they are on</summary>
    private static List<(string Chart, DataRow Row, LinkTarget Target)> Points(ReportPage page, ReportRun run)
    {
        var opened = new List<(string, DataRow, LinkTarget)>();
        foreach (var chart in run.Charts.Where(c => c.HasData))
        {
            if (ReportLinks.ForPoints(chart, run, page.Catalogue) is not var (link, isFor)) continue;
            var image = chart.Render(800, 300, withPoints: true, canOpen: isFor);
            foreach (var row in image.Rows) opened.Add((chart.Title ?? chart.Config.ChartTitle, row, ReportLinks.Open(link, chart.Title ?? string.Empty, row, run, page.Catalogue)!));
        }
        return opened;
    }

    [TestMethod]
    public async Task ChartPoints_OpenWhatIsBehindThem()
    {
        var page = await OpenAsync(ByInstance("SQL1"));
        var node = page.Node("SQL1");
        async Task<List<(string Chart, DataRow Row, LinkTarget Target)>> Open(ReportRequest request, TreeNode of) => Points(page, await page.RunAsync(request, of));

        // A bar is of a statement, between two times
        var stats = await Open(TabReports.For("Query Stats", node, page.Catalogue)[0], node);
        CollectionAssert.IsSubsetOf(new[] { "Over Time", "By Statement", "By Object" }, stats.Select(p => p.Chart).Distinct().ToList());
        foreach (var (_, row, target) in stats.Where(p => p.Chart == "Over Time"))
        {
            var request = ((LinkTarget.Report)target).Request;
            Assert.AreEqual(row["StatementID"], request.Values["@StatementID"] ?? DBNull.Value);
            Assert.AreEqual(((DateTime)row["TimeBucket"]).AddHours(-9), request.Values["@FromDate"]);
            Assert.AreEqual(((DateTime)row["TimeBucketEnd"]).AddHours(-9), request.Values["@ToDate"]);
        }
        Assert.IsTrue(stats.Where(p => p.Chart == "Over Time").Select(p => p.Row["StatementID"]).Distinct().Count() > 1, "Not only those of the first statement");
        Assert.IsFalse(stats.Any(p => p.Chart != "Over Time" && p.Row["Series"] is "{Other}" or "{Ad hoc}"));

        var running = await Open(TabReports.For("Running Queries", node, page.Catalogue)[0], node);
        Assert.IsTrue(running.Count > 0);
        Assert.AreEqual(((DateTime)running[0].Row["SnapshotDateUTC"]).AddHours(-9), ((LinkTarget.Report)running[0].Target).Request.Values["@SnapshotDate"]);

        var deadlocks = All(page.Root).First(n => n.Kind == NodeKind.Deadlocks);
        var charts = await Open(new ReportRequest(DeadlockChartsReport.Instance), deadlocks);
        Assert.IsTrue(charts.Count > 0);

        // Each opens something, that runs, and has something in it
        foreach (var of in stats.Concat(running).Concat(charts).GroupBy(p => p.Chart))
        {
            var target = (LinkTarget.Report)of.Last().Target; // The latest, as only some of the snapshots have their queries
            var run = await page.RunAsync(target.Request, node);
            Assert.IsTrue(run.Results.Sum(r => r.Rows.Count) > 0, of.Key);
        }
    }

    [TestMethod]
    public async Task BlockingPoints_OpenTheQueriesOrTheDeadlocks()
    {
        Execute($"""
            DECLARE @Now DATETIME2(0) = DATEADD(mi,-20,GETUTCDATE());
            INSERT INTO dbo.BlockingSnapshotSummary(InstanceID,SnapshotDateUTC,BlockedSessionCount,BlockedWaitTime,UTCOffset) VALUES({ids["SQL1"]},@Now,3,5000,0);
            """);
        try
        {
            var page = await OpenAsync(ByInstance("SQL1"));
            var node = page.Node("SQL1");
            var run = await page.RunAsync(TabReports.For("Performance", node, page.Catalogue)[0], node);
            var points = Points(page, run);

            Assert.IsTrue(points.All(p => p.Chart is "Blocking" or "Object Execution"), "The others have nothing behind them");
            var blocked = points.Single(p => p.Chart == "Blocking" && p.Row["BlockedSessions"] is 3d);
            var queries = ((LinkTarget.Report)blocked.Target).Request;
            Assert.AreEqual(ids["SQL1"], queries.Values["@InstanceID"]);
            Assert.AreEqual(((DateTime)blocked.Row["Time"]).AddHours(-9), queries.Values["@SnapshotDate"]);

            // Whether they are collected decides if there is more to show
            var link = new BlockingLink();
            var events = blocked.Row.Table;
            var time = (DateTime)blocked.Row["Time"];
            var deadlock = (LinkTarget.Report)ReportLinks.Open(link, "Blocking", events.Rows.Add(time, DBNull.Value, 2d, time, time.AddMinutes(1)), run, page.Catalogue)!;
            Assert.AreEqual("DeadlockSummary_Get", deadlock.Request.Report.ProcedureName);
            Assert.AreEqual(time.AddHours(-9).AddMinutes(1), deadlock.Request.Values["@ToDate"]);
            await page.RunAsync(deadlock.Request, node);
            Assert.IsInstanceOfType<LinkTarget.Message>(ReportLinks.Open(link, "Blocking", events.Rows.Add(time, DBNull.Value, 2d), run, page.Catalogue));
        }
        finally
        {
            Execute("DELETE dbo.BlockingSnapshotSummary WHERE BlockedWaitTime = 5000");
        }
    }

    [TestMethod]
    public async Task Summary_ShowsStatusesInWords()
    {
        var page = await OpenAsync(Everything());
        var run = await page.RunAsync(TabReports.For("Summary", page.Root, page.Catalogue)[0], page.Root);
        var result = run.Results[0];
        var row = result.Rows.First(r => (string)r["Instance"] == "SQL1");

        var drives = result.Result.Columns.Single(c => c.Header == "Drive Space");
        CollectionAssert.Contains(new[] { "Critical", "Warning" }, drives.GetText(row));
        Assert.IsNotNull(drives.GetStyle(row));
        Assert.AreEqual(new LinkTarget.Node(ids["SQL1"], null, "Drives"), ReportLinks.Open(result.Links["DriveStatus"], "DriveStatus", row, run, page.Catalogue));
        Assert.IsFalse(result.Result.Columns.Any(c => c.Header is "Mirroring" or "InstanceID"), "Nothing it applies to");
    }

    [TestMethod]
    public async Task Filters_AndParametersAreUsed()
    {
        var page = await OpenAsync(Everything());
        var checks = TabReports.For("Custom", page.Node("Checks"), page.Catalogue)[0];
        async Task<int> Count(ReportRequest request) => (await page.RunAsync(request, page.Root)).Results[0].Rows.Count;

        Assert.AreEqual(6, await Count(checks), "Critical and warning for several instances");
        Assert.AreEqual(12, await Count(checks.With("@IncludeOK", true)));
        Assert.AreEqual(6, await Count(checks.With("@IncludeOK", true).With("@Context", "Orders")));
        Assert.AreEqual(1, await Count(checks with { Filters = new Dictionary<int, string> { [0] = "InstanceDisplayName = 'SQL3'" } }));
        Assert.AreEqual(4, ReportParameters.Parse(new Param { ParamName = "@N", ParamType = "INT" }, " 4 "));
        Assert.Throws<ReportException>(() => ReportParameters.Parse(new Param { ParamName = "@N", ParamType = "INT" }, "four"));
    }

    [TestMethod]
    public void WebAddresses_AreOnlyWebPages()
    {
        Assert.AreEqual("https://example.com/a", ReportLinks.WebAddress(" https://example.com/a "));
        foreach (var text in new[] { "javascript:alert(1)", "data:text/html,x", "file:///c:/x", "/local", "", null }) Assert.IsNull(ReportLinks.WebAddress(text), text);
        Assert.AreEqual("Avg CPU Percent", WebReport.Words("avg_cpu_percent"));
        Assert.AreEqual("Max IO Wait", WebReport.Words("MaxIOWait"));
    }

}
