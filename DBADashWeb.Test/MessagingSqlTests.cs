using DBADash;
using DBADash.Messaging;
using DBADashWeb.Data;
using DBADashWeb.Reports;
using DBADashWeb.Security;
using DBADashWeb.Tree;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Data;

namespace DBADashWeb.Test;

/// <summary>What is done on the monitored instances, with the service's own code answering the messages.  The server the tests use is the instance.</summary>
public partial class RepositorySqlTests
{
    private const string Monitored = "Monitored";

    private static RepositoryConnections messagingConnections = null!;

    /// <summary>Before anything else has a connection to the database, as turning its broker on would end them</summary>
    private static void SetUpMessaging()
    {
        var agentID = DBADashAgent.GetCurrent().GetDBADashAgentID(ConnectionStringFor(Database));
        Execute($"""
            EXEC Messaging.Setup @DBADashAgentID = {agentID};
            INSERT INTO dbo.Instances(Instance,ConnectionID,IsActive,EngineEdition,ProductVersion,UTCOffset,ImportAgentID,CollectAgentID) VALUES('{Monitored}','{Monitored}',1,3,'16.0.1',DATEDIFF(mi,GETUTCDATE(),GETDATE()),{agentID},{agentID});
            INSERT INTO dbo.Databases(InstanceID,name,database_id,create_date,IsActive,compatibility_level,is_auto_close_on,is_master_key_encrypted_by_server,is_published,is_subscribed,is_merge_published,is_distributor,is_sync_with_backup,is_broker_enabled,is_date_correlation_on)
            SELECT InstanceID,DB_NAME(),DB_ID(),GETUTCDATE(),1,0,0,0,0,0,0,0,0,0,0 FROM dbo.Instances WHERE ConnectionID = '{Monitored}';
            UPDATE dbo.Instances SET ImportAgentID = {agentID}, CollectAgentID = {agentID} WHERE ConnectionID IN('SQL1','az|DB1');
            """);
        Execute($"ALTER DATABASE [{Database}] SET QUERY_STORE = ON (OPERATION_MODE = READ_WRITE, QUERY_CAPTURE_MODE = ALL);");
        var config = new CollectionConfig { Destination = ConnectionStringFor(Database), EnableMessaging = true, AllowKillSession = true, AllowPlanForcing = true, AllowedJobs = $"{Database}_Allowed" };
        config.SourceConnections.Add(new DBADashSource(ConnectionStringFor("master")) { ConnectionID = Monitored });
        _ = Task.Run(() => new MessageProcessing(config).Process(config.DestinationConnection, agentID));
    }

    /// <summary>A person's own services</summary>
    private static (Repository Repository, InstanceMessenger Messenger) MessengerFor(bool canSend, RecentCollections? recent, params AccessProfile[] profiles)
    {
        messagingConnections ??= new RepositoryConnections(new ConfigurationBuilder().AddInMemoryCollection([new("ConnectionStrings:Repository", appConnectionString)]).Build(), NullLogger<RepositoryConnections>.Instance);
        profiles = profiles.Select(p => p.Copy()).ToArray();
        foreach (var (index, profile) in profiles.Index()) (profile.Name, profile.Members) = ($"Test {index}", [TestAccess.User("someone")]);
        var store = new TestAccess(profiles) { CanSend = canSend };
        var session = SessionFor(new Person("someone", Person.Set(["someone"]), Person.Set([]), DateTimeOffset.UtcNow), TestAccess.Resolver(store));
        var scopes = new InstanceScopes(messagingConnections, TimeProvider.System, NullLogger<InstanceScopes>.Instance);
        var limits = new WorkLimits();
        var repository = new Repository(session, messagingConnections, scopes, limits, NullLogger<Repository>.Instance);
        return (repository, new InstanceMessenger(session, repository, scopes, new AvailableActions(store, TimeProvider.System), new ServiceMessages(messagingConnections, TimeProvider.System, NullLogger<ServiceMessages>.Instance), new ChangeLog(messagingConnections, NullLogger<ChangeLog>.Instance),
            recent ?? new RecentCollections(TimeProvider.System), limits, NullLogger<InstanceMessenger>.Instance));
    }

    private static AccessProfile Allow(AccessProfile profile, params InstanceAction[] actions)
    {
        profile.Actions = [.. actions.Select(a => a.Id)];
        return profile;
    }

    private static InstanceMessenger Reader() => MessengerFor(true, null, Allow(ByInstance(Monitored), InstanceAction.Read)).Messenger;

    private static Task<string?> DefinitionAsync(InstanceMessenger messenger, string instance, string database) => messenger.GetDefinitionAsync(ids[instance], database, "dbo", "Instances", default);

    [TestMethod]
    public async Task Definition_IsReadFromTheInstance()
    {
        StringAssert.Contains(await DefinitionAsync(Reader(), Monitored, Database), "CREATE TABLE [dbo].[Instances]");
        Assert.IsNull(await Reader().GetDefinitionAsync(ids[Monitored], Database, "dbo", "NoSuchTable", default));
        // Nothing is left behind.  The service ends its side after its reply, so the web app's side is shortly after
        for (var i = 0; i < 100 && Conversations() > 0; i++) await Task.Delay(100);
        Assert.AreEqual(0, Conversations());

        static int Conversations() => (int)Query("SELECT COUNT(*) FROM sys.conversation_endpoints WHERE is_initiator = 1").Rows[0][0];
    }

    [TestMethod]
    public async Task Messages_DecipherAWaitResource()
    {
        var found = Query("SELECT TOP(1) CONCAT('KEY: ', DB_ID(), ':', hobt_id, ' (8194443284a0)') FROM sys.partitions WHERE object_id = OBJECT_ID('dbo.Instances') AND index_id = 1").Rows[0][0];
        var row = (await Reader().DecipherWaitResourceAsync(ids[Monitored], (string)found, default))!.Rows[0];
        Assert.AreEqual("Instances", row["object_name"]);
        await Assert.ThrowsAsync<InstanceAccessException>(() => Reader().DecipherWaitResourceAsync(ids["SQL2"], (string)found, default));
    }

    [TestMethod]
    public async Task Actions_AreOnlyForTheInstancesOfTheirProfile()
    {
        // The first profile is what they see everything with, and only reads the repository
        var (_, messenger) = MessengerFor(true, null, Everything("web_app"), Allow(ByInstance("SQL1", Monitored), InstanceAction.Read));
        StringAssert.Contains(await DefinitionAsync(messenger, Monitored, Database), "CREATE TABLE");
        await Assert.ThrowsAsync<InstanceAccessException>(() => DefinitionAsync(messenger, "SQL2", "Sales"));
        await Assert.ThrowsAsync<InstanceAccessException>(() => messenger.CollectAsync(ids[Monitored], ["TraceFlags"], false, null, default));

        // An action doesn't let them see an instance: the second profile is for another level, so its instances aren't added
        (_, messenger) = MessengerFor(true, null, ByInstance("SQL1"), Allow(Everything("web_app"), InstanceAction.Read));
        await Assert.ThrowsAsync<InstanceAccessException>(() => DefinitionAsync(messenger, Monitored, Database));

        await Assert.ThrowsAsync<InstanceAccessException>(() => DefinitionAsync(MessengerFor(true, null, Everything()).Messenger, Monitored, Database));
    }

    [TestMethod]
    public async Task Messages_AreOnlyForWhatTheRepositoryHas()
    {
        var (_, messenger) = MessengerFor(true, null, Allow(Everything(), InstanceAction.Read));
        await Assert.ThrowsAsync<MessageException>(() => DefinitionAsync(messenger, Monitored, "master")); // On the instance, but not in dbo.Databases
        await Assert.ThrowsAsync<MessageException>(() => DefinitionAsync(messenger, "SQL3", "Sales")); // It has no service
        await Assert.ThrowsAsync<MessageException>(() => messenger.GetDefinitionAsync(int.MaxValue, Database, "dbo", "Instances", default));

        // The web app hasn't been given the user
        await Assert.ThrowsAsync<MessageException>(() => DefinitionAsync(MessengerFor(false, null, Allow(Everything(), InstanceAction.Read)).Messenger, Monitored, Database));
        // A message for another instance than the one that was checked
        await Assert.ThrowsAsync<InvalidOperationException>(() => messenger.ReadAsync(ids[Monitored], null, _ => new QueryStoreForcedPlansMessage { ConnectionID = "SQL1" }, default));
    }

    /// <summary>The access is checked again when it is their turn, which can be minutes later</summary>
    [TestMethod]
    public async Task AccessTakenAwayWhileWaiting_StopsTheMessage()
    {
        var profile = Allow(Everything(), InstanceAction.Collect);
        (profile.Name, profile.Members) = ("Test", [TestAccess.User("someone")]);
        var clock = new Clock();
        var store = new TestAccess(profile);
        var limits = new WorkLimits();
        MessengerFor(true, null); // For the connections
        var turns = new List<IDisposable>();
        for (var i = 0; i < WorkLimits.MessagesPerPerson; i++) turns.Add(await limits.StartMessageAsync("someone", default));
        var scopes = new InstanceScopes(messagingConnections, TimeProvider.System, NullLogger<InstanceScopes>.Instance);
        var session = SessionFor(new Person("someone", Person.Set(["someone"]), Person.Set([]), DateTimeOffset.UtcNow), TestAccess.Resolver(store, clock));
        var repository = new Repository(session, messagingConnections, scopes, limits, NullLogger<Repository>.Instance);
        var messenger = new InstanceMessenger(session, repository, scopes, new AvailableActions(store, TimeProvider.System), new ServiceMessages(messagingConnections, TimeProvider.System, NullLogger<ServiceMessages>.Instance), new ChangeLog(messagingConnections, NullLogger<ChangeLog>.Instance), new RecentCollections(TimeProvider.System), limits, NullLogger<InstanceMessenger>.Instance);

        var collecting = messenger.CollectAsync(ids[Monitored], ["TraceFlags"], false, null, default);
        await Task.Delay(500);
        Assert.IsFalse(collecting.IsCompleted, "It is waiting for its turn");
        var now = profile.Copy();
        now.Actions = [];
        store.Version = new AccessVersion(2, [now]);
        clock.Ahead = AccessList.KeepFor;
        turns.ForEach(t => t.Dispose());

        await Assert.ThrowsAsync<InstanceAccessException>(() => collecting);
    }

    [TestMethod]
    public async Task AzureDatabase_IsAlwaysItself()
    {
        var (repository, _) = MessengerFor(true, null, Everything());
        Assert.AreEqual("DB1", (await repository.GetMessageTargetAsync(ids["az|DB1"], null))?.DatabaseName, "All databases would be another one's");
        Assert.AreEqual("DB1", (await repository.GetMessageTargetAsync(ids["az|DB1"], "DB1"))?.DatabaseName);
        Assert.IsNull(await repository.GetMessageTargetAsync(ids["az|DB1"], "DB2"));
        Assert.IsNull((await repository.GetMessageTargetAsync(ids["SQL1"], null))?.DatabaseName);
    }

    [TestMethod]
    public async Task WithActions_IsWhatToOffer()
    {
        var (repository, messenger) = MessengerFor(true, null, Everything(), Allow(ByInstance(Monitored, "SQL2"), InstanceAction.Read), Allow(ByInstance("SQL1"), InstanceAction.Collect));
        var rows = (await messenger.WithActionsAsync((await repository.GetInstancesAsync(null, null, [])).Rows.Cast<DataRow>().Select(InstanceRow.From))).ToDictionary(r => r.ConnectionID!);
        Assert.AreEqual((true, false), (rows[Monitored].CanRead, rows[Monitored].CanCollect));
        Assert.AreEqual((false, true), (rows["SQL1"].CanRead, rows["SQL1"].CanCollect));
        Assert.AreEqual((false, false), (rows["SQL2"].CanRead, rows["SQL2"].CanCollect), "It has no service");
    }

    [TestMethod]
    public async Task Collect_RunsTheCollection()
    {
        var recent = new RecentCollections(TimeProvider.System);
        var (_, messenger) = MessengerFor(true, recent, Allow(Everything(), InstanceAction.Collect));
        var progress = new List<string>();
        var result = await messenger.CollectAsync(ids[Monitored], ["TraceFlags"], false, progress.Add, default);
        Assert.IsTrue(result.IsDone, result.Message);
        Assert.AreNotEqual(0, progress.Count);
        Assert.AreEqual(1, Query($"SELECT 1 FROM dbo.CollectionDates WHERE InstanceID = {ids[Monitored]} AND Reference = 'TraceFlags'").Rows.Count);

        // By someone else too, straight after
        var (_, other) = MessengerFor(true, recent, Allow(Everything(), InstanceAction.Collect));
        await Assert.ThrowsAsync<MessageException>(() => other.CollectAsync(ids[Monitored], ["TraceFlags"], false, null, default));
        await Assert.ThrowsAsync<MessageException>(() => other.CollectAsync(ids[Monitored], ["SlowQueries"], false, null, default));

        // A deadlock session isn't configured, but there is still something to read
        var disabled = await messenger.CollectAsync(ids[Monitored], ["Deadlocks"], false, null, default);
        Assert.IsFalse(disabled.IsDone);
        CollectionAssert.AreEqual(new[] { "Deadlocks" }, disabled.Disabled.ToList());
        CollectionAssert.AreEqual(Array.Empty<string>(), (await messenger.CollectAsync(ids[Monitored], ["Deadlocks"], true, null, default)).Disabled.ToList());
    }

    [TestMethod]
    public async Task LivePlan_IsOfTheQueryThatIsRunning()
    {
        await using var busy = new SqlConnection(ConnectionStringFor(Database));
        await busy.OpenAsync();
        // The plans of running queries are only kept by default from SQL 2019
        await using (var statistics = new SqlCommand("SET STATISTICS XML ON", busy)) await statistics.ExecuteNonQueryAsync();
        await using var command = new SqlCommand("SELECT COUNT_BIG(*) FROM sys.all_columns A CROSS JOIN sys.all_columns B CROSS JOIN sys.all_columns C OPTION(MAXDOP 1)", busy) { CommandTimeout = 120 };
        var query = command.ExecuteScalarAsync();
        // There is no plan until it has been compiled
        for (var i = 0; i < 100 && Query($"SELECT 1 FROM sys.dm_exec_query_statistics_xml({busy.ServerProcessId}) WHERE query_plan IS NOT NULL").Rows.Count == 0; i++) await Task.Delay(100);
        var row = Query($"SELECT CAST(session_id AS INT) AS session_id, DATEADD(mi,DATEDIFF(mi,GETDATE(),GETUTCDATE()),start_time) AS start_time FROM sys.dm_exec_requests WHERE session_id = {busy.ServerProcessId}").Rows[0];
        var (session, started) = ((int)row[0], (DateTime)row[1]);

        var plan = await Reader().GetLivePlanAsync(ids[Monitored], session, started, default);
        StringAssert.Contains(plan, "RunTimeInformation");
        // Another query of the same session
        await Assert.ThrowsAsync<MessageException>(() => Reader().GetLivePlanAsync(ids[Monitored], session, started.AddMinutes(-5), default));

        command.Cancel();
        await Assert.ThrowsAsync<SqlException>(() => query);
    }

    [TestMethod]
    public async Task QueryStore_OpensQueriesAndPlans()
    {
        using var after = Afterwards("DROP PROC UserReport.QueryStoreTest");
        Execute("CREATE PROC UserReport.QueryStoreTest AS SELECT COUNT(*) FROM dbo.Instances I CROSS JOIN sys.all_columns WHERE I.Instance <> 'QueryStoreTest';");
        Execute("EXEC UserReport.QueryStoreTest; EXEC UserReport.QueryStoreTest; EXEC sys.sp_query_store_flush_db;");
        var page = await OpenAsync(Allow(ByInstance(Monitored), InstanceAction.Read));
        var node = page.Node(Monitored);
        CollectionAssert.IsSubsetOf(new[] { QueryStoreReports.TopQueriesTab, QueryStoreReports.ForcedPlansTab }, TabRules.For(node, false).ToList());

        var request = TabReports.For(QueryStoreReports.TopQueriesTab, node, page.Catalogue).Single();
        var waiting = await page.RunAsync(request, node);
        Assert.AreEqual(0, waiting.Results.Count);
        Assert.IsNotNull(waiting.Note, "Opening the tab doesn't ask the instance for anything");

        // Not every database: tests that are run at the same time drop theirs, which ends whatever is reading them
        request = (request with { IsAsked = true }).With(QueryStoreReports.Database, Database);
        var run = await page.RunAsync(request.With(QueryStoreReports.ObjectName, "QueryStoreTest"), node);
        var query = run.Results[0].Rows.Single();
        Assert.AreEqual(Database, query["DB"]);

        // The query's plans, and one of them
        var plans = await page.RunAsync(((LinkTarget.Report)Follow(run, "query_id", query)!).Request, node);
        var plan = (LinkTarget.Plan)Follow(plans, "plan_id", plans.Results[0].Rows.Single())!;
        StringAssert.Contains(await plan.Load(new PlanSource(page.Repository, Reader()), default), "ShowPlanXML");
        Assert.IsFalse(plans.Results[0].Links.ContainsKey("query_id"), "It would open what is shown");

        foreach (var column in new[] { "query_hash", "object_name" })
        {
            Assert.AreEqual(1, (await page.RunAsync(((LinkTarget.Report)Follow(run, column, query)!).Request, node)).Results[0].Rows.Count, column);
        }
        foreach (var group in new[] { "query_hash", "query_plan_hash", "object_id" })
        {
            Assert.AreNotEqual(0, (await page.RunAsync(request.With(QueryStoreReports.GroupBy, group).With(QueryStoreReports.SortBy, "avg_duration_ms"), node)).Results[0].Rows.Count, group);
        }
        // What isn't one of the choices isn't sent
        await page.RunAsync(request.With(QueryStoreReports.GroupBy, "x").With(QueryStoreReports.SortBy, "x]").With(QueryStoreReports.Top, "2000000"), node);
        await Assert.ThrowsAsync<ReportException>(() => page.RunAsync(request.With(QueryStoreReports.QueryHash, new byte[] { 1 }), node));

        var forced = await page.RunAsync(TabReports.For(QueryStoreReports.ForcedPlansTab, node, page.Catalogue).Single(), node);
        Assert.AreEqual(0, Own(forced).Count());
        Execute($"DECLARE @q BIGINT = {query["query_id"]}, @p BIGINT = {plans.Results[0].Rows[0]["plan_id"]}; EXEC sys.sp_query_store_force_plan @q, @p;");
        forced = await page.RunAsync(forced.Request, node);
        Assert.IsNotNull(Follow(forced, "query_id", Own(forced).Single()));

        // It is of every database, which others could have forced plans in
        static IEnumerable<DataRow> Own(ReportRun from) => from.Results[0].Rows.Where(r => Equals(r["DB"], Database));
        LinkTarget? Follow(ReportRun from, string column, DataRow row) => ReportLinks.Open(from.Results[0].Links[column], column, row, from, page.Catalogue);
    }

    [TestMethod]
    public async Task ClosedPage_StopsWaitingAndLeavesNothing()
    {
        using var closed = new CancellationTokenSource(50);
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            while (true) await Reader().GetDefinitionAsync(ids[Monitored], Database, "dbo", "Instances", closed.Token);
        });
        for (var i = 0; i < 300 && Conversations() > 0; i++) await Task.Delay(100);
        Assert.AreEqual(0, Conversations());

        static int Conversations() => (int)Query("SELECT COUNT(*) FROM sys.conversation_endpoints WHERE is_initiator = 1").Rows[0][0];
    }

    private sealed class Clock : TimeProvider
    {
        public TimeSpan Ahead { get; set; }
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + Ahead;
    }

    [TestMethod]
    public async Task ClosedPages_OnlyUseAFewConnections()
    {
        // One that is stopped, so messages wait for it
        Execute("""
            INSERT INTO dbo.DBADashAgent(AgentHostName,AgentServiceName,AgentVersion,AgentPath,AgentIdentifier,MessagingEnabled) VALUES('NotRunning','NotRunning','1.0','','NotRunning',1);
            DECLARE @ID INT = SCOPE_IDENTITY();
            EXEC Messaging.Setup @DBADashAgentID = @ID;
            """);
        var stopped = (int)Query("SELECT DBADashAgentID FROM dbo.DBADashAgent WHERE AgentIdentifier = 'NotRunning'").Rows[0][0];
        var clock = new Clock();
        MessengerFor(true, null); // For the connections
        var messages = new ServiceMessages(messagingConnections, clock, NullLogger<ServiceMessages>.Instance);
        try
        {
            using var closed = new CancellationTokenSource();
            var asking = Enumerable.Range(0, ServiceMessages.MaxFinishing * 2)
                .Select(_ => messages.AskAsync(InstanceAction.Read.DatabaseUser, stopped, new QueryStoreForcedPlansMessage { ConnectionID = Monitored }, true, null, closed.Token)).ToList();
            for (var i = 0; i < 100 && Waiting() < asking.Count; i++) await Task.Delay(100);
            Assert.AreEqual(asking.Count, Waiting(), asking.FirstOrDefault(a => a.IsFaulted)?.Exception?.InnerException?.Message);

            closed.Cancel();
            foreach (var ask in asking) await Assert.ThrowsAsync<OperationCanceledException>(() => ask);

            for (var i = 0; i < 100 && Waiting() != ServiceMessages.MaxFinishing; i++) await Task.Delay(100);
            for (var i = 0; i < 20; i++)
            {
                Assert.IsTrue(Waiting() is > 0 and <= ServiceMessages.MaxFinishing, $"{Waiting()} are waiting");
                await Task.Delay(100);
            }
        }
        finally
        {
            clock.Ahead = TimeSpan.FromDays(1);
            for (var i = 0; i < 100 && Waiting() > 0; i++) await Task.Delay(100);
            Execute("""
                DECLARE @SQL NVARCHAR(MAX) = N'';
                SELECT @SQL += CONCAT('END CONVERSATION ''', conversation_handle, ''' WITH CLEANUP;') FROM sys.conversation_endpoints WHERE is_initiator = 1;
                EXEC sp_executesql @SQL;
                """);
        }

        static int Waiting() => (int)Query("SELECT COUNT(*) FROM sys.dm_exec_requests r CROSS APPLY sys.dm_exec_sql_text(r.sql_handle) t WHERE r.database_id = DB_ID() AND r.wait_type = 'BROKER_RECEIVE_WAITFOR' AND t.text LIKE '%FROM DBADashServiceInitiatorQueue%'").Rows[0][0];
    }

    [TestMethod]
    public async Task Links_AreOnlyForRowsTheyCanBeDoneFor()
    {
        var page = await OpenAsync(Everything());
        var node = page.Node("SQL1");
        // OpenAsync doesn't offer SQL1 anything, as there is no action in the profile
        Assert.IsFalse((await page.RunAsync(new ReportRequest(TabReports.For("Collection Dates", node.Children.First(c => c.Kind == NodeKind.Checks), page.Catalogue).Single().Report), node)).Results[0].Links.ContainsKey("Collect"));

        page = await OpenAsync(Allow(Everything(), InstanceAction.Collect));
        node = page.Node("SQL1");
        var dates = await page.RunAsync(new ReportRequest(TabReports.For("Collection Dates", node.Children.First(c => c.Kind == NodeKind.Checks), page.Catalogue).Single().Report), node);
        Assert.IsTrue(dates.Results[0].Links.ContainsKey("Collect"));
        foreach (var row in dates.Results[0].Rows)
        {
            Assert.AreEqual(InstanceMessenger.CanCollect((string)row["Reference"]), row["Collect"] is not DBNull, (string)row["Reference"]);
        }
        var target = (LinkTarget.Collect)ReportLinks.Open(dates.Results[0].Links["Collect"], "Collect", dates.Results[0].Rows.First(r => r["Collect"] is not DBNull), dates, page.Catalogue)!;
        Assert.AreEqual(ids["SQL1"], target.InstanceID);
    }
}
