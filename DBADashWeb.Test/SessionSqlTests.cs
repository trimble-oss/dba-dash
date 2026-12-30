using DBADashWeb.Reports;
using DBADashWeb.Security;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Data;

namespace DBADashWeb.Test;

/// <summary>From a query that was running to its completed event and its history, and from a slow query to what it was seen doing.  Session 60 is in the last six snapshots of SQL1</summary>
public partial class RepositorySqlTests
{
    private const string WithParameters = "exec sp_executesql N'SELECT * FROM dbo.Orders WHERE CustomerID = @CustomerID',N'@CustomerID int',@CustomerID=42";

    /// <param name="test">Is given the snapshot that it was running in.  It started a minute before that, and finished 10 seconds after</param>
    private static async Task WithCompletedQueryAsync(Func<ReportPage, DateTime, Task> test)
    {
        var sql1 = ids["SQL1"];
        // The second, as one of the queries for every test completes at the time of the first
        var snapshot = (DateTime)Query($"SELECT SnapshotDateUTC FROM dbo.RunningQueries WHERE InstanceID = {sql1} AND session_id = 60 ORDER BY SnapshotDateUTC").Rows[1][0];
        Execute($"""
            DECLARE @At DATETIME2(7) = '{snapshot:yyyy-MM-ddTHH:mm:ss.fffffff}';
            INSERT INTO dbo.SlowQueries(InstanceID,event_type,object_name,timestamp,duration,cpu_time,logical_reads,physical_reads,writes,username,text,client_hostname,client_app_name,result,Uniqueifier,session_id)
            VALUES({sql1},'rpc_completed','sp_executesql',DATEADD(s,10,@At),70000000,900000,123456,1,1,'app',N'{WithParameters.Replace("'", "''")}','H1','A1','0 - OK',9101,60),
            ({sql1},'rpc_completed','sp_executesql',DATEADD(s,9,@At),1000000,900000,1,1,1,'app',N'another session','H1','A1','0 - OK',9102,61),
            ({sql1},'sql_batch_completed',NULL,DATEADD(s,-30,@At),1000000,1,1,1,1,'app',N'before it','H1','A1','0 - OK',9103,60),
            ({sql1},'sql_batch_completed',NULL,DATEADD(s,12,@At),1000000,1,1,1,1,'app',N'no session','H1','A1','0 - OK',9104,NULL);
            """);
        try
        {
            await test(await OpenAsync(ByInstance("SQL1")), snapshot);
        }
        finally
        {
            Execute("DELETE dbo.SlowQueries WHERE Uniqueifier BETWEEN 9101 AND 9104");
        }
    }

    private static async Task<RunningSession> SessionAsync(ReportPage page, DateTime snapshot, int session = 60) =>
        RunningSession.Of(await page.RunAsync(TabReports.RunningQueries(ids["SQL1"], snapshot, session), page.Node("SQL1")))!;

    [TestMethod]
    public Task Session_HasTheCompletedQueryWithItsParameters() => WithCompletedQueryAsync(async (page, snapshot) =>
    {
        var session = await SessionAsync(page, snapshot);
        Assert.AreEqual((ids["SQL1"], 60, snapshot, false), (session.InstanceID, session.SessionID, session.SnapshotUtc, session.IsSleeping));
        StringAssert.Contains(session.BatchText, "@CustomerID", "Only its name");
        StringAssert.StartsWith(session.Waiting, "Waiting for LCK_M_S for 1,500 ms");

        var completed = (await session.GetCompletedAsync(page.Repository, TimeZoneInfo.Utc))!;
        Assert.AreEqual(WithParameters, completed.Text);
        var details = completed.Details.Rows.ToDictionary(r => (string)r["Name"], r => (string)r["Value"]);
        Assert.AreEqual(("123,456", "0 - OK", "70.000"), (details["Logical Reads"], details["Result"], details["Duration (sec)"]));
        Assert.AreEqual(snapshot.AddSeconds(-60).ToString("yyyy-MM-dd HH:mm:ss"), details["Started"][..19]);
        Assert.IsFalse(details.ContainsKey("Context Info"), "There is none");

        // An idle session's is the last that completed since it started
        var idle = session with { IsSleeping = true, StartUtc = snapshot.AddSeconds(-31) };
        Assert.AreEqual("before it", (await idle.GetCompletedAsync(page.Repository, TimeZoneInfo.Utc))!.Text);
        Assert.IsNull(await (idle with { StartUtc = snapshot.AddSeconds(-5) }).GetCompletedAsync(page.Repository, TimeZoneInfo.Utc));
        Assert.IsNull(await (idle with { StartUtc = null }).GetCompletedAsync(page.Repository, TimeZoneInfo.Utc));
    });

    [TestMethod]
    public Task Session_DoesntTakeALaterQueryForTheOneThatWasRunning() => WithCompletedQueryAsync(async (page, snapshot) =>
    {
        Execute("DELETE dbo.SlowQueries WHERE Uniqueifier = 9101; UPDATE dbo.SlowQueries SET session_id = 60 WHERE Uniqueifier = 9104;");
        Assert.IsNull(await (await SessionAsync(page, snapshot)).GetCompletedAsync(page.Repository, TimeZoneInfo.Utc), "It started after the snapshot");
    });

    [TestMethod]
    public async Task Session_HasItsHistoryAndWaits()
    {
        var page = await OpenAsync(ByInstance("SQL1"));
        var snapshots = Query($"SELECT SnapshotDateUTC FROM dbo.RunningQueries WHERE InstanceID = {ids["SQL1"]} AND session_id = 60 ORDER BY SnapshotDateUTC").Rows.Cast<DataRow>().Select(r => (DateTime)r[0]).ToList();
        var last = snapshots[^1];
        var session = await SessionAsync(page, last);
        Assert.AreEqual(last.AddSeconds(-90), session.HistoryFromUtc, "When its request started");
        var history = await page.RunAsync(session.RequestFor(SessionTab.SessionHistory)!, page.Node("SQL1"));
        CollectionAssert.AreEqual(snapshots.TakeLast(2).ToList(), history.Results[0].Rows.Select(r => ReportLinks.ToUtc((DateTime)r["SnapshotDateUTC"], "SnapshotDateUTC", r, history)).ToList());
        CollectionAssert.AreEqual(new[] { "Snapshot Date", "Session ID", "Duration" }, history.Results[0].Result.Columns.Take(3).Select(c => c.Header).ToList());
        Assert.IsFalse(history.Results[0].Links.ContainsKey("Kill") || history.Results[0].Links.ContainsKey("Live Plan"));
        var one = Follow(page, history, "session_id", history.Results[0].Rows[0])!;
        Assert.AreEqual((snapshots[^2], 60), (one.Values["@SnapshotDate"], one.Values["@SessionID"]));
        Assert.IsNull(RunningSession.Of(history), "It is of more than one snapshot");

        var where = $"InstanceID = {ids["SQL1"]} AND session_id = 60 AND SnapshotDateUTC = '{last:yyyy-MM-ddTHH:mm:ss.fffffff}'";
        Execute($"""
            UPDATE dbo.RunningQueries SET login_time_utc = '20260101', open_transaction_count = 1, transaction_begin_time_utc = DATEADD(mi,-4,SnapshotDateUTC) WHERE {where};
            IF NOT EXISTS(SELECT 1 FROM dbo.WaitType WHERE WaitType = 'SESSION_TEST') INSERT INTO dbo.WaitType(WaitType) VALUES('SESSION_TEST');
            INSERT INTO dbo.SessionWaits(InstanceID,SnapshotDateUTC,session_id,WaitTypeID,waiting_tasks_count,wait_time_ms,max_wait_time_ms,signal_wait_time_ms,login_time_utc)
            SELECT InstanceID, SnapshotDateUTC, session_id, (SELECT WaitTypeID FROM dbo.WaitType WHERE WaitType = 'SESSION_TEST'), 3, 2000, 900, 500, login_time_utc FROM dbo.RunningQueries WHERE {where};
            """);
        try
        {
            session = await SessionAsync(page, last);
            var wait = (await session.GetWaitsAsync(page.Repository)).Rows.Single();
            Assert.AreEqual(("SESSION_TEST", 2000L), ((string)wait["WaitType"], Convert.ToInt64(wait["wait_time_ms"])));
            Assert.IsTrue(Math.Abs((last.AddMinutes(-4) - session.HistoryFromUtc).TotalSeconds) < 1, "When its transaction started");
        }
        finally
        {
            Execute($"DELETE dbo.SessionWaits WHERE {where}; UPDATE dbo.RunningQueries SET login_time_utc = NULL, open_transaction_count = NULL, transaction_begin_time_utc = NULL WHERE {where};");
        }
    }

    [TestMethod]
    public Task Session_IsOpenedFromASlowQuery() => WithCompletedQueryAsync(async (page, snapshot) =>
    {
        var node = page.Node("SQL1");
        var run = await page.RunAsync(new ReportRequest(SlowQueriesReport.Detail).With("@Top", 1000), node);
        DataRow Row(short number) => run.Results[0].Rows.Single(r => Equals(r["Uniqueifier"], number));
        var column = run.Results[0].Result.Columns.Single(c => c.Header == SlowQueriesReport.WhileRunning);
        Assert.AreEqual((SlowQueriesReport.WhileRunning, string.Empty), (run.Results[0].Text(column, Row(9101)), run.Results[0].Text(column, Row(9104))));

        var seen = await page.RunAsync(Follow(page, run, SlowQueriesReport.WhileRunning, Row(9101))!, node);
        Assert.AreEqual(2, seen.Results[0].Rows.Count, "As it started, and this one");
        Assert.AreEqual(snapshot, ReportLinks.ToUtc((DateTime)seen.Results[0].Rows[^1]["SnapshotDateUTC"], "SnapshotDateUTC", seen.Results[0].Rows[^1], seen));
        Assert.IsNull(seen.Note);
        StringAssert.Contains((await page.RunAsync(Follow(page, run, SlowQueriesReport.WhileRunning, Row(9103))!, node)).Note, "Session 60 isn't in any of the snapshots");
    });

    /// <summary>Sessions 61 and 62 are blocked by 60 in every snapshot</summary>
    [TestMethod]
    public async Task Session_HasTheTabsThatThereIsSomethingFor()
    {
        var page = await OpenAsync(ByInstance("SQL1"));
        var instance = page.Node("SQL1").Instances[0];
        var last = (DateTime)Query($"SELECT MAX(SnapshotDateUTC) FROM dbo.RunningQueries WHERE InstanceID = {instance.InstanceID} AND session_id = 60").Rows[0][0];
        var blocker = await SessionAsync(page, last);
        SessionTab[] always = [SessionTab.Overview, SessionTab.SlowQueryCapture, SessionTab.BatchText, SessionTab.Text, SessionTab.SessionHistory, SessionTab.Waits];
        CollectionAssert.AreEqual(always.Append(SessionTab.BlockedSessions).ToList(), blocker.Tabs(instance, page.Catalogue).ToList());
        var blocked = await SessionAsync(page, last, 61);
        CollectionAssert.AreEqual(always.Append(SessionTab.BlockingChain).ToList(), blocked.Tabs(instance, page.Catalogue).ToList());

        async Task<List<int>> Sessions(RunningSession of, SessionTab tab) => (await page.RunAsync(of.RequestFor(tab)!, page.Node("SQL1"))).Results[0].Rows.Select(r => Convert.ToInt32(r["session_id"])).Order().ToList();
        CollectionAssert.AreEqual(new[] { 61, 62 }, await Sessions(blocker, SessionTab.BlockedSessions));
        CollectionAssert.AreEqual(new[] { 60, 61 }, await Sessions(blocked, SessionTab.BlockingChain));

        var overview = blocker.Overview.SelectMany(s => s.Details).Select(d => d.Column).ToList();
        CollectionAssert.IsSubsetOf(new[] { "SnapshotDateUTC", "start_time_utc", "batch_text", "wait_type", "sql_handle" }, overview);
        Assert.IsFalse(overview.Intersect(["Plan", "Kill", "InstanceID"]).Any(), "The links aren't about it");
    }

    [TestMethod]
    public async Task Session_OpensTheReportsOfItsQueryAndObject()
    {
        var page = await OpenAsync(ByInstance("SQL1"));
        var instance = page.Node("SQL1").Instances[0] with { MajorVersion = 16, CanRead = true };
        var last = (DateTime)Query($"SELECT MAX(SnapshotDateUTC) FROM dbo.RunningQueries WHERE InstanceID = {instance.InstanceID} AND session_id = 60").Rows[0][0];
        var objectID = (long)Query($"SELECT O.ObjectID FROM dbo.DBObjects O JOIN dbo.Databases D ON D.DatabaseID = O.DatabaseID WHERE D.InstanceID = {instance.InstanceID} AND O.ObjectName = 'Order_Get'").Rows[0][0];
        var session = await SessionAsync(page, last) with { Object = (objectID, "Order_Get"), QueryHash = "0x0000000000000001", DatabaseName = "Sales", IsQueryStoreOn = true, WaitResource = "PAGE: 5:1:1" };
        CollectionAssert.AreEqual(Enum.GetValues<SessionTab>().Except([SessionTab.BlockingChain]).ToList(), session.Tabs(instance, page.Catalogue).ToList());
        Assert.IsFalse(session.Tabs(instance with { CanRead = false }, page.Catalogue).Contains(SessionTab.QueryStore));
        Assert.IsFalse(session.Tabs(null, page.Catalogue).Contains(SessionTab.QueryStats));

        var now = page.Scope(page.Node("SQL1"));
        var scope = session.ScopeFor(now, instance, out var isMoved);
        Assert.IsFalse(isMoved);
        Assert.AreEqual((now.FromUtc, instance.InstanceID), (scope.FromUtc, scope.InstanceID));
        var objects = await page.Runner.RunAsync(session.RequestFor(SessionTab.ObjectExecution)!, scope, default);
        Assert.AreEqual("Order_Get", objects.Results[0].Rows.Single()["ObjectName"]);
        Assert.AreNotEqual(0, objects.Charts.Count);
        var queries = await page.Runner.RunAsync(session.RequestFor(SessionTab.QueryStats)!, scope, default);
        Assert.IsTrue(queries.Results[0].Rows.Count > 0 && queries.Results[0].Rows.All(r => ReportParameters.Bytes(r["QueryHash"])![^1] == 1));

        scope = session.ScopeFor(now with { FromUtc = last.AddDays(-3), ToUtc = last.AddDays(-2) }, instance, out isMoved);
        Assert.AreEqual((true, last.AddHours(-1), last.AddHours(1)), (isMoved, scope.FromUtc, scope.ToUtc));
    }

    [TestMethod]
    public async Task SchemaHistory_HasEachDefinition()
    {
        var objects = Query("SELECT O.ObjectID, D.DatabaseID, D.InstanceID FROM dbo.DBObjects O JOIN dbo.Databases D ON D.DatabaseID = O.DatabaseID WHERE O.ObjectName = 'Order_Get'").Rows.Cast<DataRow>().ToDictionary(r => (int)r["InstanceID"], r => ((long)r["ObjectID"], (int)r["DatabaseID"]));
        var (objectID, databaseID) = objects[ids["SQL1"]];
        var definitions = new List<long>();
        foreach (var text in new[] { "CREATE PROC v1", "CREATE PROC v2", "Another object's" })
        {
            var zipped = "0x" + Convert.ToHexString(DBADash.SMOBaseClass.Zip(text));
            definitions.Add(Convert.ToInt64(Query($"INSERT INTO dbo.DDL(DDLHash,DDL) VALUES(HASHBYTES('SHA2_256','{text.Replace("'", "''")}'),{zipped}); SELECT SCOPE_IDENTITY()").Rows[0][0]));
        }
        Execute($"INSERT INTO dbo.DDLHistory(DatabaseID,ObjectID,DDLID,SnapshotValidFrom,SnapshotValidTo,object_id) VALUES({databaseID},{objectID},{definitions[0]},'20260101','20260201',1001),({databaseID},{objectID},{definitions[1]},'20260201','99991231',1001)");
        try
        {
            var repository = (await OpenAsync(ByInstance("SQL1"))).Repository;
            var changes = (await repository.GetObjectChangesAsync(objectID)).Rows.Cast<DataRow>().ToList();
            CollectionAssert.AreEqual(new[] { "Modified", "Created" }, changes.Select(r => r["Action"]).ToList());
            Assert.AreEqual((definitions[1], definitions[0]), ((long)changes[0]["DDLID"], (long)changes[0]["DDLIDOld"]));
            var found = await repository.GetObjectDefinitionsAsync(objectID, definitions);
            CollectionAssert.AreEquivalent(new[] { "CREATE PROC v1", "CREATE PROC v2" }, found.Values.ToList(), "Not one that it never had");

            var others = (await OpenAsync(ByInstance("SQL2"))).Repository;
            await Assert.ThrowsAsync<InstanceAccessException>(() => others.GetObjectChangesAsync(objectID));
            await Assert.ThrowsAsync<InstanceAccessException>(() => others.GetObjectDefinitionsAsync(objectID, definitions));
        }
        finally
        {
            Execute($"DELETE dbo.DDLHistory WHERE ObjectID = {objectID}; DELETE dbo.DDL WHERE DDLID IN({string.Join(",", definitions)});");
        }
    }

    [TestMethod]
    public async Task Session_IsOnlyOfInstancesTheyCanSee()
    {
        var page = await OpenAsync(ByInstance("SQL1"));
        var session = new RunningSession(ids["SQL2"], 60, DateTime.UtcNow, DateTime.UtcNow, DateTime.UtcNow, false, string.Empty, string.Empty, string.Empty);
        await Assert.ThrowsAsync<InstanceAccessException>(() => session.GetCompletedAsync(page.Repository, TimeZoneInfo.Utc));
        await Assert.ThrowsAsync<InstanceAccessException>(() => session.GetWaitsAsync(page.Repository));
    }
}
