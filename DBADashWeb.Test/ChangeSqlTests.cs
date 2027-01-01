using DBADashWeb.Data;
using DBADashWeb.Reports;
using DBADashWeb.Security;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Data;

namespace DBADashWeb.Test;

/// <summary>Changes to the monitored instances: that they are done, logged, and refused when they should be</summary>
public partial class RepositorySqlTests
{
    private const string WaitingQuery = "WAITFOR DELAY '00:02:00' /* ChangeTest */";

    private static InstanceMessenger Changer(params InstanceAction[] actions) => MessengerFor(true, null, Allow(ByInstance(Monitored), actions)).Messenger;

    /// <summary>As the service says when it starts.  The tests have no config file, and a collection updates it from that</summary>
    private static void AllowChanges() => Execute("UPDATE dbo.DBADashAgent SET KillSessionEnabled = 1, PlanForcingEnabled = 1;");

    /// <summary>A session that is running something, and a snapshot with it in</summary>
    private static async Task<(SqlConnection Connection, Task Query, DateTime SnapshotUtc)> StartSessionAsync()
    {
        var connection = new SqlConnection(ConnectionStringFor(Database) + ";Pooling=false");
        await connection.OpenAsync();
        var query = new SqlCommand(WaitingQuery, connection) { CommandTimeout = 150 }.ExecuteNonQueryAsync();
        for (var i = 0; i < 100 && Query($"SELECT 1 FROM sys.dm_exec_requests WHERE session_id = {connection.ServerProcessId}").Rows.Count == 0; i++) await Task.Delay(100);
        var collected = await Changer(InstanceAction.Collect).CollectAsync(ids[Monitored], ["RunningQueries"], false, null, default);
        Assert.IsTrue(collected.IsDone, collected.Message);
        AllowChanges();
        Execute($"DELETE dbo.KillSessionLog WHERE session_id = {connection.ServerProcessId}"); // Another test's, that had the same ID
        return (connection, query, (DateTime)Query($"SELECT MAX(SnapshotDateUTC) FROM dbo.RunningQueries WHERE InstanceID = {ids[Monitored]} AND session_id = {connection.ServerProcessId}").Rows[0][0]);
    }

    private static bool IsRunning(int session) => Query($"SELECT 1 FROM sys.dm_exec_requests R CROSS APPLY sys.dm_exec_sql_text(R.sql_handle) T WHERE R.session_id = {session} AND T.text LIKE '%ChangeTest%' AND R.command <> 'KILLED/ROLLBACK'").Rows.Count > 0;

    private static DataTable KillLog(int session) => Query($"SELECT killed_by, status, SnapshotDate FROM dbo.KillSessionLog WHERE session_id = {session} ORDER BY log_date");

    [TestMethod]
    public async Task Change_KillsTheSessionOfARowAndLogsIt()
    {
        var (connection, query, snapshot) = await StartSessionAsync();
        await using var _ = connection;
        var session = connection.ServerProcessId;

        // From the row that is clicked, in someone's own time zone
        var page = await OpenAsync(Allow(ByInstance(Monitored), InstanceAction.KillSession));
        var node = page.Node(Monitored);
        var run = await page.RunAsync(TabReports.RunningQueries(ids[Monitored], snapshot, null), node);
        var row = run.Results[0].Rows.Single(r => Convert.ToInt32(r["session_id"]) == session);
        Assert.AreEqual("Kill", row["Kill"]);
        var change = ((LinkTarget.Change)ReportLinks.Open(run.Results[0].Links["Kill"], "Kill", row, run, page.Catalogue)!).What;
        Assert.AreEqual((Monitored, $"Kill session {session}?"), (change.Instance, change.Title));
        Assert.IsTrue(change.Details.Any(d => d.Name == "Login") && change.Details.Any(d => d.Name == "Text" && d.Value.Contains("ChangeTest")));
        Assert.AreEqual(0, KillLog(session).Rows.Count, "Nothing is done until it is confirmed");

        StringAssert.Contains(await change.ApplyAsync(Changer(InstanceAction.KillSession), null), "was killed");
        await Assert.ThrowsAsync<SqlException>(() => query);
        Assert.IsFalse(IsRunning(session));
        var log = KillLog(session).Rows.Cast<DataRow>().Single();
        Assert.AreEqual(("someone", "KILLED", snapshot), ((string)log["killed_by"], (string)log["status"], (DateTime)log["SnapshotDate"]));

        // The service checks what the session is now
        var again = await Assert.ThrowsAsync<MessageException>(() => change.ApplyAsync(Changer(InstanceAction.KillSession), null));
        Assert.AreEqual(again.Message[..20], ((string)KillLog(session).Rows[1]["status"])[..20]);

        // Without the action there is no link
        page = await OpenAsync(Allow(ByInstance(Monitored), InstanceAction.Read, InstanceAction.Collect, InstanceAction.Jobs, InstanceAction.ForcePlans));
        Assert.IsFalse((await page.RunAsync(run.Request, page.Node(Monitored))).Results[0].Links.ContainsKey("Kill"));
    }

    [TestMethod]
    public async Task Change_IsRefusedWithoutTouchingTheSession()
    {
        var (connection, query, snapshot) = await StartSessionAsync();
        await using var _ = connection;
        var (session, instance) = (connection.ServerProcessId, ids[Monitored]);

        await Assert.ThrowsAsync<InstanceAccessException>(() => Changer(InstanceAction.Read, InstanceAction.Collect, InstanceAction.Jobs, InstanceAction.ForcePlans).KillSessionAsync(instance, snapshot, session));
        await Assert.ThrowsAsync<MessageException>(() => MessengerFor(false, null, Allow(Everything(), InstanceAction.KillSession)).Messenger.KillSessionAsync(instance, snapshot, session), "The web app hasn't been given the user");
        await Assert.ThrowsAsync<MessageException>(() => Changer(InstanceAction.KillSession).KillSessionAsync(instance, snapshot.AddSeconds(-1), session), "Not a snapshot");
        await Assert.ThrowsAsync<MessageException>(() => Changer(InstanceAction.KillSession).KillSessionAsync(instance, snapshot, InstanceMessenger.LastSystemSession));
        Assert.AreEqual(0, KillLog(session).Rows.Count);

        // It was running something else then
        Execute($"INSERT INTO dbo.RunningQueries(SnapshotDateUTC,InstanceID,session_id,blocking_session_id,login_name,start_time_utc,last_request_start_time_utc,status) SELECT DATEADD(s,-10,SnapshotDateUTC),InstanceID,session_id,blocking_session_id,login_name,DATEADD(s,-60,start_time_utc),DATEADD(s,-60,last_request_start_time_utc),status FROM dbo.RunningQueries WHERE InstanceID = {instance} AND session_id = {session};");
        var other = await Assert.ThrowsAsync<MessageException>(() => Changer(InstanceAction.KillSession).KillSessionAsync(instance, snapshot.AddSeconds(-10), session));
        StringAssert.Contains(other.Message, "no longer running the same request");
        StringAssert.Contains((string)KillLog(session).Rows[0]["status"], "no longer running the same request");

        // It is still there, but too old
        Execute($"UPDATE dbo.RunningQueries SET SnapshotDateUTC = DATEADD(mi,-6,SnapshotDateUTC) WHERE InstanceID = {instance} AND session_id = {session} AND SnapshotDateUTC < '{snapshot:yyyy-MM-ddTHH:mm:ss.fffffff}'");
        await Assert.ThrowsAsync<MessageException>(() => Changer(InstanceAction.KillSession).KillSessionAsync(instance, snapshot.AddSeconds(-10).AddMinutes(-6), session));
        Assert.AreEqual(1, KillLog(session).Rows.Count);
        Assert.IsTrue(IsRunning(session));

        connection.Close();
        await Assert.ThrowsAsync<Exception>(async () => { try { await query; } catch (Exception ex) { throw new Exception("Closed", ex); } });
    }

    [TestMethod]
    public async Task Change_IsNotMadeIfItCantBeLogged()
    {
        var (connection, _, snapshot) = await StartSessionAsync();
        await using var open = connection;
        Execute("DENY EXECUTE ON dbo.KillSessionLog_Add TO WebKillSession;");
        try
        {
            var error = await Assert.ThrowsAsync<MessageException>(() => Changer(InstanceAction.KillSession).KillSessionAsync(ids[Monitored], snapshot, connection.ServerProcessId));
            StringAssert.Contains(error.Message, "wasn't done");
        }
        finally
        {
            Execute("REVOKE EXECUTE ON dbo.KillSessionLog_Add TO WebKillSession;");
        }
        Assert.AreEqual(0, KillLog(connection.ServerProcessId).Rows.Count);
        Assert.IsTrue(IsRunning(connection.ServerProcessId));
    }

    [TestMethod]
    public async Task Change_ForcesAndUnforcesPlans()
    {
        AllowChanges();
        using var after = Afterwards("DROP PROC UserReport.ForceTest");
        Execute("CREATE PROC UserReport.ForceTest AS SELECT COUNT(*) FROM dbo.Instances I CROSS JOIN sys.all_objects WHERE I.Instance <> 'ForceTest';");
        Execute("EXEC UserReport.ForceTest; EXEC UserReport.ForceTest; EXEC sys.sp_query_store_flush_db;");
        var profile = Allow(ByInstance(Monitored), InstanceAction.Read, InstanceAction.ForcePlans);
        var (page, messenger) = (await OpenAsync(profile), MessengerFor(true, null, profile).Messenger);
        var node = page.Node(Monitored);
        var queries = TabReports.For(QueryStoreReports.TopQueriesTab, node, page.Catalogue).Single() with { IsAsked = true };
        queries = queries.With(QueryStoreReports.ObjectName, "ForceTest").With(QueryStoreReports.Database, Database);
        Assert.IsFalse((await page.RunAsync(queries, node)).Results[0].Links.ContainsKey("ForceUnforce"), "A query can have more than one plan");
        var plans = await page.RunAsync(queries.With(QueryStoreReports.GroupBy, "plan_id"), node);
        var plan = plans.Results[0].Rows.Single();
        Assert.AreEqual("Force", LinkText(plans, plan));

        StringAssert.Contains(await Change(plans, plan).ApplyAsync(messenger, "Because"), "is forced");
        Assert.AreEqual(1, Forced());
        var forced = await page.RunAsync(TabReports.For(QueryStoreReports.ForcedPlansTab, node, page.Catalogue).Single(), node);
        var row = forced.Results[0].Rows.Single(r => Equals(r["plan_id"], plan["plan_id"]) && Equals(r["DB"], Database));
        Assert.AreEqual("Unforce", LinkText(forced, row));
        StringAssert.Contains(await Change(forced, row).ApplyAsync(messenger, null), "isn't forced");
        Assert.AreEqual(0, Forced());

        var log = Query($"SELECT log_type, user_name, status, notes, database_name, object_name, query_hash FROM dbo.PlanForcingLog WHERE plan_id = {plan["plan_id"]} ORDER BY log_date").Rows;
        Assert.AreEqual(2, log.Count);
        Assert.AreEqual(("Force", "someone", "SUCCEEDED", "Because", Database), ((string)log[0][0], (string)log[0][1], (string)log[0][2], (string)log[0][3], (string)log[0][4]));
        Assert.AreEqual(("Unforce", "SUCCEEDED"), ((string)log[1][0], (string)log[1][2]));
        Assert.IsTrue(((byte[])log[0]["query_hash"]).Any(b => b != 0));

        // A plan that isn't there
        var id = (long)plan["query_id"];
        await Assert.ThrowsAsync<MessageException>(() => messenger.ForcePlanAsync(new StoredPlan(ids[Monitored], Database, id, 999999, null, null, null, null), true, null));
        StringAssert.StartsWith((string)Query("SELECT status FROM dbo.PlanForcingLog WHERE plan_id = 999999").Rows[0][0], "FAIL:");
        await Assert.ThrowsAsync<InstanceAccessException>(() => Reader().ForcePlanAsync(new StoredPlan(ids[Monitored], Database, id, (long)plan["plan_id"], null, null, null, null), true, null));
        Assert.AreEqual(0, Forced());

        InstanceChange Change(ReportRun run, DataRow of) => ((LinkTarget.Change)ReportLinks.Open(run.Results[0].Links["ForceUnforce"], "ForceUnforce", of, run, page.Catalogue)!).What;
        static string LinkText(ReportRun run, DataRow of) => run.Results[0].Text(run.Results[0].Result.Columns.Single(c => c.Column.ColumnName == "ForceUnforce"), of);
        int Forced() => (int)Query($"SELECT COUNT(*) FROM sys.query_store_plan WHERE is_forced_plan = 1 AND plan_id = {plan["plan_id"]}").Rows[0][0];
    }

    [TestMethod]
    public async Task Change_StartsOnlyTheJobsTheServiceAllows()
    {
        var prefix = $"{Database}_";
        try
        {
            foreach (var name in new[] { "Allowed", "Denied" })
            {
                Execute($"""
                    DECLARE @id UNIQUEIDENTIFIER;
                    EXEC msdb.dbo.sp_add_job @job_name = N'{prefix}{name}', @job_id = @id OUTPUT;
                    EXEC msdb.dbo.sp_add_jobstep @job_id = @id, @step_name = N'One', @command = N'SELECT 1', @on_success_action = 3;
                    EXEC msdb.dbo.sp_add_jobstep @job_id = @id, @step_name = N'Two', @command = N'SELECT 2';
                    EXEC msdb.dbo.sp_add_jobserver @job_id = @id;
                    INSERT INTO dbo.Jobs(InstanceID,job_id,name,enabled,description,category,owner,has_schedule,IsActive) VALUES({ids[Monitored]},@id,N'{prefix}{name}',1,'','','sa',0,1);
                    INSERT INTO dbo.JobSteps(InstanceID,job_id,step_id,step_name,subsystem,command,cmdexec_success_code,on_success_action,on_success_step_id,on_fail_action,on_fail_step_id,retry_attempts,retry_interval) VALUES({ids[Monitored]},@id,1,'One','TSQL','SELECT 1',0,3,0,2,0,0,0),({ids[Monitored]},@id,2,'Two','TSQL','SELECT 2',0,1,0,2,0,0,0);
                    """);
            }
            var (allowed, denied) = (Job("Allowed"), Job("Denied"));

            // From the row
            var page = await OpenAsync(Allow(ByInstance(Monitored), InstanceAction.Jobs));
            var node = page.Node(Monitored);
            var jobs = await page.RunAsync(TabReports.For("Job Status", All(node).First(n => TabReports.For("Job Status", n, page.Catalogue).Count > 0 && n.Instances.Count == 1), page.Catalogue).Single().With("@IncludeNA", true).With("@IncludeOK", true), node);
            var row = jobs.Results[0].Rows.Single(r => Equals(r["job_id"], allowed));
            var change = ((LinkTarget.Change)ReportLinks.Open(jobs.Results[0].Links["Start"], "Start", row, jobs, page.Catalogue)!).What;
            CollectionAssert.AreEqual(new[] { "One", "Two" }, (await change.LoadSteps!(page.Repository, default)).ToList());

            var messenger = Changer(InstanceAction.Jobs);
            // LocalDB has no SQL Server Agent to start it, which is what the instance then says
            var hasAgent = Query("SELECT 1 FROM sys.dm_server_services WHERE servicename LIKE 'SQL Server Agent%' AND status = 4").Rows.Count > 0;
            if (hasAgent) await change.ApplyAsync(messenger, "Two");
            else StringAssert.Contains((await Assert.ThrowsAsync<MessageException>(() => change.ApplyAsync(messenger, "Two"))).Message, "SQLServerAgent");
            var log = Log(allowed).Single();
            Assert.AreEqual(("someone", "Start Job", ids[Monitored]), ((string)log["user_name"], (string)log["action_type"], (int)log["InstanceID"]));
            StringAssert.Contains((string)log["details"], "\"Step\":\"Two\"");
            StringAssert.StartsWith((string)log["status"], hasAgent ? "Succeeded" : "Failed: ");
            Assert.AreEqual(hasLogin ? Database : (string)Query("SELECT SUSER_SNAME()").Rows[0][0], log["login_name"]);

            var refused = await Assert.ThrowsAsync<MessageException>(() => messenger.RunJobAsync(ids[Monitored], denied, true, null));
            StringAssert.StartsWith((string)Log(denied).Single()["status"], "Failed: ");
            StringAssert.Contains(refused.Message, "Denied");

            // Not one of its steps, or its jobs
            await Assert.ThrowsAsync<MessageException>(() => messenger.RunJobAsync(ids[Monitored], allowed, true, "Three"));
            await Assert.ThrowsAsync<MessageException>(() => messenger.RunJobAsync(ids[Monitored], allowed, false, "One"));
            await Assert.ThrowsAsync<MessageException>(() => messenger.RunJobAsync(ids[Monitored], Guid.NewGuid(), true, null));
            await Assert.ThrowsAsync<InstanceAccessException>(() => messenger.RunJobAsync(ids["SQL1"], allowed, true, null));
            await Assert.ThrowsAsync<InstanceAccessException>(() => Reader().RunJobAsync(ids[Monitored], allowed, false, null));
            Assert.AreEqual(1, Log(allowed).Count);
        }
        finally
        {
            Execute($"""
                IF EXISTS(SELECT 1 FROM msdb.dbo.sysjobs WHERE name = N'{prefix}Allowed') EXEC msdb.dbo.sp_delete_job @job_name = N'{prefix}Allowed';
                IF EXISTS(SELECT 1 FROM msdb.dbo.sysjobs WHERE name = N'{prefix}Denied') EXEC msdb.dbo.sp_delete_job @job_name = N'{prefix}Denied';
                """);
        }

        Guid Job(string name) => (Guid)Query($"SELECT job_id FROM msdb.dbo.sysjobs WHERE name = N'{prefix}{name}'").Rows[0][0];
        static List<DataRow> Log(Guid job) => Query($"SELECT * FROM dbo.UserActionLog WHERE details LIKE '%{job}%'").Rows.Cast<DataRow>().ToList();
    }

    [TestMethod]
    public async Task Change_WithoutAReplyIsLoggedAsUnknown()
    {
        using var after = Afterwards("""
            DELETE dbo.PlanForcingLog WHERE plan_id = 777777;
            DELETE D FROM dbo.Databases D JOIN dbo.Instances I ON I.InstanceID = D.InstanceID WHERE I.ConnectionID = 'Stopped';
            DELETE dbo.Instances WHERE ConnectionID = 'Stopped';
            """);
        // A service that isn't running
        Execute($"""
            INSERT INTO dbo.DBADashAgent(AgentHostName,AgentServiceName,AgentVersion,AgentPath,AgentIdentifier,MessagingEnabled,KillSessionEnabled,PlanForcingEnabled) VALUES('Stopped','Stopped','1.0','','Stopped',1,1,1);
            DECLARE @id INT = SCOPE_IDENTITY();
            EXEC Messaging.Setup @DBADashAgentID = @id;
            INSERT INTO dbo.Instances(Instance,ConnectionID,IsActive,EngineEdition,ProductVersion,ImportAgentID,CollectAgentID) VALUES('Stopped','Stopped',1,3,'16.0.1',@id,@id);
            DECLARE @instance INT = SCOPE_IDENTITY();
            INSERT INTO dbo.Databases(InstanceID,name,database_id,create_date,IsActive,compatibility_level,is_auto_close_on,is_master_key_encrypted_by_server,is_published,is_subscribed,is_merge_published,is_distributor,is_sync_with_backup,is_broker_enabled,is_date_correlation_on) VALUES(@instance,'Sales',5,GETUTCDATE(),1,0,0,0,0,0,0,0,0,0,0);
            """);
        var instance = (int)Query("SELECT InstanceID FROM dbo.Instances WHERE ConnectionID = 'Stopped'").Rows[0][0];
        var (_, messenger) = MessengerFor(true, null, Allow(ByInstance("Stopped"), InstanceAction.ForcePlans));
        messenger.ChangeLifetimeSeconds = 1;
        var error = await Assert.ThrowsAsync<MessageException>(() => messenger.ForcePlanAsync(new StoredPlan(instance, "Sales", 1, 777777, null, null, null, null), true, null));
        StringAssert.Contains(error.Message, "might have been done");
        StringAssert.StartsWith((string)Query("SELECT status FROM dbo.PlanForcingLog WHERE plan_id = 777777").Rows[0][0], "FAIL:Unknown");
    }

    [TestMethod]
    public async Task Change_IsOfferedWhereTheServiceAllowsIt()
    {
        AllowChanges();
        var (repository, messenger) = MessengerFor(true, null, Allow(Everything(), InstanceAction.Jobs, InstanceAction.KillSession, InstanceAction.ForcePlans));
        var rows = (await messenger.WithActionsAsync((await repository.GetInstancesAsync(null, null, [])).Rows.Cast<DataRow>().Select(Tree.InstanceRow.From))).ToDictionary(r => r.ConnectionID!);
        Assert.AreEqual((true, true, true, false, false), (rows[Monitored].CanRunJobs, rows[Monitored].CanKillSessions, rows[Monitored].CanForcePlans, rows[Monitored].CanRead, rows[Monitored].CanCollect));
        Assert.AreEqual((false, true), (rows["az|DB1"].CanRunJobs, rows["az|DB1"].CanForcePlans), "Azure SQL Database has no SQL Server Agent");
        Execute("UPDATE dbo.DBADashAgent SET KillSessionEnabled = 0;");
        var row = (await messenger.WithActionsAsync([rows[Monitored]])).Single();
        Assert.AreEqual((false, true), (row.CanKillSessions, row.CanForcePlans), "The service doesn't allow it");
        Assert.AreEqual((false, false, false), (rows["SQL2"].CanRunJobs, rows["SQL2"].CanKillSessions, rows["SQL2"].CanForcePlans), "It has no service");
    }
}
