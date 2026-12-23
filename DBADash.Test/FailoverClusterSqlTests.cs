using DBADash.FailoverClusters;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;

namespace DBADash.Test
{
    /// <summary>
    /// Failover cluster instances: the collection query runs and matches the table types, and snapshots made up for a cluster are imported with
    /// dbo.FailoverCluster_Upd as DBImporter does, then the history, status and report read back.  The test server isn't clustered, so the query
    /// returns no nodes or disks here.  Same server as <see cref="MessageAuthorizationSqlTests"/>.  The database is dropped afterwards.
    /// </summary>
    [TestClass]
    [TestCategory("SqlServer")]
    public class FailoverClusterSqlTests
    {
        private const int Up = 0, Down = 1, Paused = 2;
        private static readonly string? ServerConnectionString = Environment.GetEnvironmentVariable(MessageAuthorizationSqlTests.ServerEnvironmentVariable) is { Length: > 0 } cs ? cs : null;
        private static readonly string Repository = "DBADashFCITest_" + Guid.NewGuid().ToString("N");
        private static readonly DateTime Now = new(DateTime.UtcNow.Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, DateTimeKind.Utc); // Whole seconds

        private static string ConnectionStringFor(string database)
        {
            var builder = ServerConnectionString == null
                ? new SqlConnectionStringBuilder { DataSource = @"(localdb)\MSSQLLocalDB", IntegratedSecurity = true, TrustServerCertificate = true, ConnectTimeout = 60 }
                : new SqlConnectionStringBuilder(ServerConnectionString);
            builder.InitialCatalog = database;
            return builder.ConnectionString;
        }

        [ClassInitialize]
        public static void ClassInitialize(TestContext _)
        {
            try
            {
                using var master = new SqlConnection(ConnectionStringFor("master"));
                master.Open();
            }
            catch (SqlException ex) when (ServerConnectionString == null)
            {
                Assert.Inconclusive($"LocalDB isn't available: {ex.Message}");
                return;
            }
            new DacpacUtility.DacpacService().ProcessDacPac(ConnectionStringFor("master"), Repository, MessageAuthorizationSqlTests.FindDacpac(), DBValidations.DBVersionStatusEnum.CreateDB);
        }

        [ClassCleanup]
        public static void ClassCleanup()
        {
            try
            {
                SqlConnection.ClearAllPools();
                using var master = new SqlConnection(ConnectionStringFor("master"));
                master.Open();
                Execute(master, $"IF DB_ID('{Repository}') IS NOT NULL BEGIN ALTER DATABASE [{Repository}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Repository}]; END");
            }
            catch (SqlException)
            {
                // The server wasn't available - nothing to clean up
            }
        }

        private static void Execute(SqlConnection cn, string sql)
        {
            using var cmd = new SqlCommand(sql, cn) { CommandTimeout = 120 };
            cmd.ExecuteNonQuery();
        }

        private static SqlConnection Open()
        {
            var cn = new SqlConnection(ConnectionStringFor(Repository));
            cn.Open();
            return cn;
        }

        private static DataTable Query(string sql)
        {
            using var cn = Open();
            using var da = new SqlDataAdapter(sql, cn);
            var dt = new DataTable();
            da.Fill(dt);
            return dt;
        }

        private static int AddInstance(string name)
        {
            return (int)Query($"INSERT INTO dbo.Instances(Instance,ConnectionID,EngineEdition,IsActive,UTCOffset,ShowInSummary,IsClustered) OUTPUT INSERTED.InstanceID VALUES(N'{name}',N'{name}',3,1,0,1,1)").Rows[0][0];
        }

        private static DataSet Collect()
        {
            var ds = new DataSet();
            using var da = new SqlDataAdapter(SqlStrings.FailoverCluster, ConnectionStringFor("master"));
            da.Fill(ds);
            return ds;
        }

        /// <summary>Import a snapshot with the instance running on a node.  startTicks identifies the SQL Server process.</summary>
        private static void Import(int instanceID, DateTime snapshotDate, string owner, long startTicks, DateTime started, params (string Name, int Status)[] nodes)
        {
            using var cn = Open();
            Import(cn, null, instanceID, snapshotDate, owner, startTicks, started, nodes);
        }

        private static void Import(SqlConnection cn, SqlTransaction? tran, int instanceID, DateTime snapshotDate, string owner, long startTicks, DateTime started, params (string Name, int Status)[] nodes)
        {
            var ds = Collect(); // For the columns
            var cluster = ds.Tables[0];
            cluster.Rows.Clear();
            cluster.Rows.Add(owner, started, startTicks, 0L, 0L, "", 0L, 3L, 60000L);
            foreach (var (name, status) in nodes)
            {
                ds.Tables[1].Rows.Add(name, status, status switch { Up => "up", Down => "down", Paused => "paused", _ => "unknown" }, name == owner);
            }
            ds.Tables[2].Rows.Add(@"S:\", owner, false);

            using var cmd = new SqlCommand("dbo.FailoverCluster_Upd", cn, tran) { CommandType = CommandType.StoredProcedure };
            for (var i = 0; i < FailoverClusterTables.TableNames.Length; i++)
            {
                if (ds.Tables[i].Rows.Count > 0) cmd.Parameters.AddWithValue(FailoverClusterTables.TableNames[i], ds.Tables[i]);
            }
            cmd.Parameters.AddWithValue("InstanceID", instanceID);
            cmd.Parameters.AddWithValue("SnapshotDate", snapshotDate);
            cmd.ExecuteNonQuery();
        }

        private static DataRow Info(int instanceID) => Query($"SELECT * FROM dbo.FailoverClusterInfo WHERE InstanceID = {instanceID}").Rows.Cast<DataRow>().Single();

        private static DataRow[] History(int instanceID) =>
            Query($"SELECT * FROM dbo.FailoverClusterHistory WHERE InstanceID = {instanceID} ORDER BY ChangedBefore").Rows.Cast<DataRow>().ToArray();

        /// <summary>Table-valued parameters bind by ordinal, so the columns have to be in the same order as the type.</summary>
        [TestMethod]
        public void CollectionColumnsMatchTableTypes()
        {
            var ds = Collect();
            Assert.AreEqual(FailoverClusterTables.TableNames.Length, ds.Tables.Count, "Result sets returned by the collection");
            Assert.AreEqual(1, ds.Tables[0].Rows.Count, "Always a row for the instance - the import is keyed on it");
            for (var i = 0; i < FailoverClusterTables.TableNames.Length; i++)
            {
                var typeColumns = Query($"SELECT c.name FROM sys.table_types tt JOIN sys.columns c ON c.object_id = tt.type_table_object_id WHERE tt.name = '{FailoverClusterTables.TableNames[i]}' ORDER BY c.column_id")
                    .Rows.Cast<DataRow>().Select(r => (string)r[0]).ToList();
                CollectionAssert.AreEqual(typeColumns, ds.Tables[i].Columns.Cast<DataColumn>().Select(c => c.ColumnName).ToList(), FailoverClusterTables.TableNames[i]);
            }
        }

        [TestMethod]
        public void StartTimeMatchesSqlServer()
        {
            var started = (DateTime)Collect().Tables[0].Rows[0]["sqlserver_start_time_utc"];
            var expected = (DateTime)Query("SELECT DATEADD(mi,DATEDIFF(mi,GETDATE(),GETUTCDATE()),sqlserver_start_time) FROM sys.dm_os_sys_info").Rows[0][0];
            // To the second (it's rounded to one).  Whole hours are allowed for: the offset may have changed since the server started, which is what the query avoids
            var difference = Math.Abs((started - expected).TotalSeconds) % 3600;
            Assert.IsTrue(difference is <= 1 or >= 3599, $"{started:O} vs {expected:O}");
        }

        /// <summary>
        /// The time the nodes' event logs are read for is the same every time, and the same as the start in the history, so that reading them again (the agent
        /// restarted) doesn't add another 'Logs read' row.  The time from the ticks alone moves by a second between collections.
        /// </summary>
        [TestMethod]
        public void NodeEventsStartTimeIsStableAndMatchesCollection()
        {
            var sql = $"SELECT {FailoverClusterNodeEventCollector.StartTimeUtcSql} FROM sys.dm_os_sys_info SI";
            var times = new List<DateTime>();
            for (var i = 0; i < 5; i++)
            {
                times.Add((DateTime)Query(sql).Rows[0][0]);
                times.Add((DateTime)Collect().Tables[0].Rows[0]["sqlserver_start_time_utc"]);
                System.Threading.Thread.Sleep(250);
            }
            Assert.AreEqual(1, times.Distinct().Count(), string.Join(", ", times.Select(t => t.ToString("O"))));
        }

        [TestMethod]
        public void FailoverAndRestartHistory()
        {
            var id = AddInstance("History");
            var start = Now.AddHours(-5);
            Import(id, Now.AddHours(-4), "N1", 100, start, ("N1", Up), ("N2", Up));
            Import(id, Now.AddHours(-3), "N1", 100, start, ("N1", Up), ("N2", Up)); // No change
            Assert.AreEqual(0, History(id).Length);
            Import(id, Now.AddHours(-2), "N1", 200, Now.AddHours(-2).AddMinutes(-30), ("N1", Up), ("N2", Up)); // Restart
            Import(id, Now.AddHours(-1), "N2", 300, Now.AddHours(-1).AddMinutes(-30), ("N1", Up), ("N2", Up)); // Failover
            Import(id, Now.AddHours(-3), "N1", 100, start, ("N1", Up), ("N2", Up)); // Imported out of order - ignored

            var history = History(id);
            Assert.AreEqual(2, history.Length);
            Assert.AreEqual(false, history[0]["IsFailover"]);
            Assert.AreEqual(true, history[1]["IsFailover"]);
            Assert.AreEqual("N1", history[1]["PreviousNode"]);
            Assert.AreEqual("N2", history[1]["NewNode"]);
            Assert.AreEqual(0, Math.Abs(((DateTime)history[1]["ChangedAfter"] - Now.AddHours(-2)).TotalSeconds), 1, "The snapshot before the failover");

            DataRow[] Report(string changeType) => Query($"DECLARE @IDs IDs; INSERT INTO @IDs VALUES({id}); EXEC dbo.FailoverClusterHistory_Get @InstanceIDs=@IDs,@ChangeType='{changeType}'").Rows.Cast<DataRow>().ToArray();
            CollectionAssert.AreEqual(new[] { "Failover", "Restart" }, Report("All").Select(r => (string)r["ChangeType"]).ToArray(), "Latest first");
            var failover = Report("Failover").Single();
            Assert.AreEqual(true, failover["IsCurrent"]);
            Assert.AreEqual(30 * 60, Convert.ToInt32(failover["UptimeSeconds"]), 2, "To the latest collection");
            Assert.AreEqual("00 00:30:00", failover["Uptime"]);
            var restart = Report("Restart").Single();
            Assert.AreEqual(false, restart["IsCurrent"], "There's a failover after it, though that isn't shown");
            Assert.AreEqual(30 * 60, Convert.ToInt32(restart["UptimeSeconds"]), 2, "Until last seen before the failover");

            var info = Info(id);
            Assert.AreEqual("N2", info["OwnerNode"]);
            Assert.AreEqual("N1", info["LastFailoverFrom"]);
        }

        /// <summary>An older collection imported at the same time as a newer one waits for it, then is ignored</summary>
        [TestMethod]
        public void ConcurrentImports()
        {
            var id = AddInstance("Concurrent");
            Import(id, Now.AddMinutes(-30), "N1", 100, Now.AddDays(-1), ("N1", Up), ("N2", Up));
            using var cn = Open();
            using var tran = cn.BeginTransaction();
            Import(cn, tran, id, Now.AddMinutes(-10), "N2", 200, Now.AddMinutes(-11), ("N1", Up), ("N2", Up)); // Failover
            var older = System.Threading.Tasks.Task.Run(() => Import(id, Now.AddMinutes(-20), "N1", 100, Now.AddDays(-1), ("N1", Up), ("N2", Paused)));
            Assert.IsFalse(older.Wait(TimeSpan.FromSeconds(3)), "Waits for the newer import");
            tran.Commit();
            Assert.IsTrue(older.Wait(TimeSpan.FromSeconds(30)));

            Assert.AreEqual("N2", Info(id)["OwnerNode"]);
            Assert.AreEqual(1, History(id).Length, "Only the failover");
            Assert.AreEqual(0, NodeHistory(id).Length, "The older collection is ignored");
        }

        public static IEnumerable<object[]> StatusCases =>
        [
            ["AllUp", new[] { Up, Up }, 4, "All nodes are up"],
            ["OneNode", new[] { Up }, 2, "only has one node"],
            ["OtherDown", new[] { Up, Down }, 1, "No node is available to fail over to: N2 is down"],
            ["OtherPaused", new[] { Up, Paused }, 2, "No node is available to fail over to: N2 is paused"],
            ["OneOfThreeDown", new[] { Up, Down, Up }, 2, "N2 is down"],
            ["DownAndPaused", new[] { Up, Down, Paused }, 1, "N2 is down, N3 is paused"],
            ["NoNodes", Array.Empty<int>(), 2, "not available"]
        ];

        [TestMethod]
        [DynamicData(nameof(StatusCases))]
        public void Status(string name, int[] nodes, int status, string description)
        {
            var id = AddInstance(name);
            Import(id, Now.AddMinutes(-5), "N1", 100, Now.AddDays(-1), nodes.Select((s, i) => ($"N{i + 1}", s)).ToArray());
            var info = Info(id);
            Assert.AreEqual(status, info["Status"]);
            StringAssert.Contains((string)info["StatusDescription"], description);

            using (var cn = Open()) Execute(cn, "EXEC dbo.Summary_Upd");
            var summary = Query($"EXEC dbo.Summary_Get @InstanceIDs='{id}'").Rows.Cast<DataRow>().Single();
            Assert.AreEqual(status, summary["FailoverClusterStatus"]);
            StringAssert.Contains((string)summary["FailoverClusterStatusDescription"], "Running on N1.");
        }

        [TestMethod]
        public void NodeStatusChangeDate()
        {
            var id = AddInstance("StatusChange");
            DateTime? Changed(string node) => Query($"SELECT StatusChangedDate FROM dbo.FailoverClusterNodes WHERE InstanceID = {id} AND NodeName = N'{node}'").Rows[0][0] as DateTime?;
            Import(id, Now.AddMinutes(-30), "N1", 100, Now.AddDays(-1), ("N1", Up), ("N2", Up));
            Assert.IsNull(Changed("N2"));
            Import(id, Now.AddMinutes(-20), "N1", 100, Now.AddDays(-1), ("N1", Up), ("N2", Down));
            Import(id, Now.AddMinutes(-10), "N1", 100, Now.AddDays(-1), ("N1", Up), ("N2", Down));
            Assert.IsNull(Changed("N1"));
            Assert.AreEqual(0, (Changed("N2")!.Value - Now.AddMinutes(-20)).TotalSeconds, 1, "When it went down, not the last snapshot");
            Import(id, Now.AddMinutes(-5), "N1", 100, Now.AddDays(-1), ("N1", Up)); // Evicted
            Assert.AreEqual(1, Info(id)["NodeCount"]);
        }

        private static DataRow[] NodeHistory(int instanceID, string? nodeName = null) =>
            Query($"DECLARE @IDs IDs; INSERT INTO @IDs VALUES({instanceID}); EXEC dbo.FailoverClusterNodeHistory_Get @InstanceIDs=@IDs,@NodeName={(nodeName == null ? "NULL" : $"N'{nodeName}'")}").Rows.Cast<DataRow>().ToArray();

        [TestMethod]
        public void NodeStatusHistory()
        {
            var id = AddInstance("NodeHistory");
            void ImportNodes(int minutesAgo, params (string, int)[] nodes) => Import(id, Now.AddMinutes(-minutesAgo), "N1", 100, Now.AddDays(-1), nodes);
            ImportNodes(60, ("N1", Up), ("N2", Up)); // First collection
            ImportNodes(50, ("N1", Up), ("N2", Up)); // No change
            Assert.AreEqual(0, NodeHistory(id).Length);
            ImportNodes(40, ("N1", Up), ("N2", Paused));
            ImportNodes(30, ("N1", Up), ("N2", Paused));
            ImportNodes(20, ("N1", Up), ("N2", Up));
            ImportNodes(15, ("N1", Up), ("N2", Up), ("N3", Up));
            ImportNodes(12); // The nodes couldn't be read, which isn't all of them being removed and added again
            ImportNodes(10, ("N1", Up), ("N2", Up), ("N3", Up));
            ImportNodes(5, ("N1", Up), ("N2", Up));

            var n2 = NodeHistory(id, "N2"); // Latest first
            Assert.AreEqual(2, n2.Length);
            Assert.AreEqual("up", n2[0]["NewStatusDescription"]);
            Assert.AreEqual(true, n2[0]["IsCurrent"]);
            Assert.AreEqual(15 * 60, Convert.ToInt32(n2[0]["DurationSeconds"]), 2, "To the latest collection");
            Assert.AreEqual("up", n2[1]["PreviousStatusDescription"]);
            Assert.AreEqual("paused", n2[1]["NewStatusDescription"]);
            Assert.AreEqual(false, n2[1]["IsCurrent"]);
            Assert.AreEqual(20 * 60, Convert.ToInt32(n2[1]["DurationSeconds"]), 2, "To the next change");
            Assert.AreEqual(0, ((DateTime)n2[1]["ChangedAfter"] - Now.AddMinutes(-50)).TotalSeconds, 1);

            CollectionAssert.AreEqual(new[] { "Removed", "Added" }, NodeHistory(id, "N3").Select(r => (string)r["ChangeType"]).ToArray());
            Assert.AreEqual(4, NodeHistory(id).Length, "All nodes");
        }

        /// <summary>A collection that returns no nodes doesn't hide a change of status either side of it, and the last known nodes aren't shown as current</summary>
        [TestMethod]
        public void NodeStatusChangeAcrossCollectionWithoutNodes()
        {
            var id = AddInstance("NodesNotReturned");
            void ImportNodes(int minutesAgo, params (string, int)[] nodes) => Import(id, Now.AddMinutes(-minutesAgo), "N1", 100, Now.AddDays(-1), nodes);
            ImportNodes(40, ("N1", Up), ("N2", Up));
            ImportNodes(30, ("N1", Up), ("N2", Paused));
            ImportNodes(20);
            ImportNodes(15);
            Assert.AreEqual(0, Info(id)["NodeCount"]);
            StringAssert.Contains((string)Info(id)["StatusDescription"], "not available");
            Assert.AreEqual(0, Convert.ToInt32(NodeHistory(id).Single()["DurationSeconds"]), "To the last collection with nodes");
            ImportNodes(10, ("N1", Up), ("N2", Up));

            Assert.AreEqual(2, Info(id)["NodeCount"]);
            var history = NodeHistory(id);
            Assert.AreEqual(2, history.Length);
            Assert.AreEqual("paused", history[0]["PreviousStatusDescription"]);
            Assert.AreEqual("up", history[0]["NewStatusDescription"]);
            Assert.AreEqual(0, ((DateTime)history[0]["ChangedAfter"] - Now.AddMinutes(-30)).TotalSeconds, 1, "The last collection with nodes");
            var changed = (DateTime)Query($"SELECT StatusChangedDate FROM dbo.FailoverClusterNodes WHERE InstanceID = {id} AND NodeName = N'N2'").Rows[0][0];
            Assert.AreEqual(0, (changed - Now.AddMinutes(-10)).TotalSeconds, 1);
        }

        [TestMethod]
        public void Report()
        {
            var id = AddInstance("Report");
            Import(id, Now.AddMinutes(-3), "N1", 100, Now.AddDays(-1), ("N1", Up), ("N2", Up));
            Import(id, Now.AddMinutes(-1), "N2", 200, Now.AddMinutes(-2), ("N1", Down), ("N2", Up));
            using var cn = Open();
            using var da = new SqlDataAdapter($"DECLARE @IDs IDs; INSERT INTO @IDs VALUES({id}); EXEC dbo.FailoverClusterReport_Get @InstanceIDs=@IDs", cn);
            var ds = new DataSet();
            da.Fill(ds);
            CollectionAssert.AreEqual(new[] { 1, 2, 1, 1 }, ds.Tables.Cast<DataTable>().Select(t => t.Rows.Count).ToArray());
            Assert.AreEqual(1, ds.Tables[0].Rows[0]["FailoverCount"]);
            Assert.AreEqual(3, ds.Tables[0].Rows[0]["FailureConditionLevelStatus"], "Default isn't highlighted");
            Assert.AreEqual(60.0, Convert.ToDouble(ds.Tables[2].Rows[0]["MaxDowntimeSeconds"]), 2.0);
        }

        /// <summary>The size of the shared disks is from the Drives collection.  The sources can write the same path differently</summary>
        [TestMethod]
        [DataRow(@"S:\", @"S:\")]
        [DataRow("S:", @"S:\")]
        [DataRow("S", @"S:\")]
        [DataRow("S ", @"S:\")]
        [DataRow(@"C:\ClusterStorage\Volume1", @"C:\CLUSTERSTORAGE\VOLUME1\")]
        [DataRow(@"T:\", null)]
        public void SharedDiskSize(string path, string? drive)
        {
            const long gb = 1024L * 1024 * 1024;
            var id = AddInstance("Disk" + Guid.NewGuid().ToString("N"));
            Import(id, Now.AddMinutes(-1), "N1", 100, Now.AddDays(-1), ("N1", Up), ("N2", Up));
            using var cn = Open();
            Execute(cn, $"UPDATE dbo.FailoverClusterDisks SET path_name = N'{path}' WHERE InstanceID = {id}");
            Execute(cn, $@"INSERT INTO dbo.Drives(InstanceID,Name,Capacity,FreeSpace,Label,IsActive) VALUES({id},N'{drive ?? @"S:\"}',{100 * gb},{5 * gb},N'Data',1),({id},N'Z:\',{10 * gb},{10 * gb},N'Other',1);
                INSERT INTO dbo.DriveThresholds(InstanceID,DriveID,DriveWarningThreshold,DriveCriticalThreshold,DriveCheckType) VALUES({id},-1,0.2,0.1,'%');
                EXEC dbo.CollectionDates_Upd @InstanceID = {id}, @Reference = 'Drives', @SnapshotDate = '{Now.AddMinutes(-30):yyyy-MM-ddTHH:mm:ss}'");
            using var da = new SqlDataAdapter($"DECLARE @IDs IDs; INSERT INTO @IDs VALUES({id}); EXEC dbo.FailoverClusterReport_Get @InstanceIDs=@IDs", cn);
            var ds = new DataSet();
            da.Fill(ds);
            var disk = ds.Tables[3].Rows.Cast<DataRow>().Single();
            if (drive == null)
            {
                Assert.AreEqual(DBNull.Value, disk["TotalGB"]);
                Assert.AreEqual(3, Convert.ToInt32(disk["DriveStatus"]), "N/A - the disk is still listed");
                return;
            }
            Assert.AreEqual("Data", disk["Label"]);
            Assert.AreEqual(100.0, Convert.ToDouble(disk["TotalGB"]), 0.01);
            Assert.AreEqual(5.0, Convert.ToDouble(disk["FreeGB"]), 0.01);
            Assert.AreEqual(0.05, Convert.ToDouble(disk["PctFreeSpace"]), 0.001);
            Assert.AreEqual(1, Convert.ToInt32(disk["DriveStatus"]), "Below the critical threshold");
            Assert.AreEqual(Now.AddMinutes(-30), disk["DriveSnapshotDate"]);
        }

        private static void ImportEvents(int instanceID, params (DateTime Time, string Node, string Message)[] events)
        {
            var dt = FailoverClusterLogCollector.CreateTable();
            FailoverClusterLogCollector.AddEvents(dt, events.Select(e => FailoverClusterLogCollectorTests.Info(e.Time.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"), e.Node, "[sqsrvres] " + e.Message)), null, new HashSet<string>());
            using var cn = Open();
            using var cmd = new SqlCommand("dbo.FailoverClusterEvents_Upd", cn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue(FailoverClusterTables.EventsTableName, dt);
            cmd.Parameters.AddWithValue("InstanceID", instanceID);
            cmd.ExecuteNonQuery();
        }

        private static DataRow[] HistoryReport(int instanceID) =>
            Query($"DECLARE @IDs IDs; INSERT INTO @IDs VALUES({instanceID}); EXEC dbo.FailoverClusterHistory_Get @InstanceIDs=@IDs").Rows.Cast<DataRow>().ToArray();

        /// <summary>The reason for each failover and restart is from the log events between the collections either side of it</summary>
        [TestMethod]
        public void Reason()
        {
            var id = AddInstance("Reason");
            (string, int)[] nodes = [("N1", Up), ("N2", Up)];
            Import(id, Now.AddMinutes(-60), "N1", 100, Now.AddDays(-1), nodes);
            Import(id, Now.AddMinutes(-50), "N1", 200, Now.AddMinutes(-51), nodes); // Crashed twice
            Import(id, Now.AddMinutes(-40), "N2", 300, Now.AddMinutes(-41), nodes); // Moved
            Import(id, Now.AddMinutes(-30), "N1", 400, Now.AddMinutes(-31), nodes); // N2 lost power
            Import(id, Now.AddMinutes(-20), "N2", 500, Now.AddMinutes(-21), nodes); // Log not available
            (DateTime, string, string)[] events =
            [
                (Now.AddMinutes(-55), "N1", "Failure detected, SQL Server is down"),
                (Now.AddMinutes(-54), "N1", "Starting service MSSQLSERVER..."),
                (Now.AddMinutes(-52), "N1", "Online worker helper is stopped"),
                (Now.AddMinutes(-51.5), "N1", "Failure detected, SQL Server is down"),
                (Now.AddMinutes(-51), "N1", "Starting service MSSQLSERVER..."),
                (Now.AddMinutes(-42), "N1", "Diagnostics is stopped"),
                (Now.AddMinutes(-41), "N2", "Starting service MSSQLSERVER..."),
                (Now.AddMinutes(-31), "N1", "Starting service MSSQLSERVER...")
            ];
            ImportEvents(id, events);
            ImportEvents(id, events); // The log is read more than once
            Assert.AreEqual(events.Length, Query($"SELECT EventTime FROM dbo.FailoverClusterEvents WHERE InstanceID = {id}").Rows.Count);

            var history = HistoryReport(id); // Latest first
            CollectionAssert.AreEqual(new object[] { DBNull.Value, "Not logged", "No failure", "SQL Server failure" }, history.Select(r => r["Cause"]).ToArray());
            Assert.AreEqual(DBNull.Value, history[0]["Reason"]);
            Assert.AreEqual("Nothing was logged by N2 when the instance stopped", history[1]["Reason"]);
            Assert.AreEqual("Stopped without a failure being detected", history[2]["Reason"]);
            Assert.AreEqual("SQL Server is down.  2 failures", history[3]["Reason"]);
            Assert.AreEqual(Now.AddMinutes(-51.5), history[3]["FailureTime"]);

            // The health check was before the last collection that found it running
            using (var cn = Open()) Execute(cn, $"INSERT INTO dbo.FailoverClusterEvents(InstanceID,EventTime,EventHash,EventName,NodeName,Component,State) VALUES({id},'{Now.AddMinutes(-62):yyyy-MM-ddTHH:mm:ss}',0x01,N'component_health_result',N'N1',N'system',N'error'),({id},'{Now.AddMinutes(-58):yyyy-MM-ddTHH:mm:ss}',0x02,N'component_health_result',N'N1',N'query_processing',N'warning')");
            Assert.AreEqual("SQL Server is down.  Health check error: system.  2 failures", HistoryReport(id)[3]["Reason"]);

            var change = history[2];
            var detail = Query($"DECLARE @IDs IDs; INSERT INTO @IDs VALUES({id}); EXEC dbo.FailoverClusterEvents_Get @InstanceIDs=@IDs,@ChangedAfter='{change["ChangedAfter"]:yyyy-MM-ddTHH:mm:ss}',@ChangedBefore='{change["ChangedBefore"]:yyyy-MM-ddTHH:mm:ss}'").Rows.Cast<DataRow>().ToArray();
            CollectionAssert.IsSubsetOf(new[] { "Diagnostics is stopped", "Starting service MSSQLSERVER..." }, detail.Select(r => (string)r["Message"]).ToArray());
        }

        private const string Clean = "Diagnostics is stopped", SqlDown = "Failure detected, SQL Server is down";

        /// <summary>A failover from N1 to N2: seconds before N2 started, the node, the diagnostics log message or the System log event, and its message</summary>
        public static IEnumerable<object[]> CauseCases =>
        [
            ["Isolated", new object[][] { [20, "N1", 1135, "Cluster node 'N2' was removed"], [15, "N1", 1177, "Quorum lost"], [20, "N2", 1135, "Cluster node 'N1' was removed"] }, "Network", "N1 lost its network connection to the cluster, and quorum"],
            ["LostNetwork", new object[][] { [20, "N1", 1554, "No network"], [10, "N1", SqlDown, ""] }, "Network", "N1 lost its network connection to the cluster"],
            ["Quorum", new object[][] { [15, "N1", 1177, "Quorum lost"] }, "Quorum lost", "The cluster service on N1 stopped as it lost quorum"],
            ["Storage", new object[][] { [15, "N1", 1038, "Disk lost"], [10, "N1", SqlDown, ""] }, "Storage", "N1 lost ownership of a shared disk"],
            ["PowerLoss", new object[][] { [20, "N2", 1135, "Cluster node 'N1' was removed"], [-3600, "N1", 41, "Rebooted without cleanly shutting down"] }, "Server crash", "N1 stopped without shutting down: a crash, loss of power or a reset"],
            ["NotBackYet", new object[][] { [20, "N2", 1135, "Cluster node 'N1' was removed"], [20, "N2", 1127, "Interface 'N1 - LAN' failed"] }, "Node down", "N1 was down or lost contact with the cluster"],
            ["AnotherNode", new object[][] { [20, "N2", 1135, "Cluster node 'N10' was removed"], [1, "N2", "Starting service", ""] }, "Not logged", "Nothing was logged by N1 when the instance stopped"],
            ["Reboot", new object[][] { [30, "N1", 1074, "Restart"], [20, "N1", SqlDown, ""], [15, "N1", 1177, "Quorum lost"] }, "Server shutdown", "N1 was shut down or restarted"],
            ["RebootAfterCrash", new object[][] { [30, "N1", SqlDown, ""], [20, "N1", 1074, "Restart"] }, "SQL Server failure", "SQL Server is down"],
            ["PlannedMove", new object[][] { [20, "N1", Clean, ""], [21, "N1", 1641, "Clustered role 'SQL Server (MSSQLSERVER)' is moving from cluster node 'N1' to cluster node 'N2'."] }, "Moved", "Moved from N1 to N2"],
            ["MoveAfterFailure", new object[][] { [20, "N1", SqlDown, ""], [19, "N2", 1641, "Clustered role 'SQL Server (MSSQLSERVER)' is moving from cluster node 'N1' to cluster node 'N2'."] }, "SQL Server failure", "SQL Server is down"],
            ["MoveOtherWay", new object[][] { [20, "N1", Clean, ""], [21, "N1", 1641, "Clustered role 'SQL Server (MSSQLSERVER)' is moving from cluster node 'N2' to cluster node 'N1'."] }, "No failure", "Stopped without a failure being detected"],
            ["Move", new object[][] { [20, "N1", Clean, ""], [-60, "N2", 1135, "Cluster node 'N1' was removed"], [-3600, "N1", 6008, "Unexpected"] }, "No failure", "Stopped without a failure being detected"],
            // Events N1 logged about another node's network aren't its own network failing
            ["OtherNodesNetwork", new object[][] { [20, "N1", Clean, ""], [25, "N1", 1127, "Cluster network interface 'N3 - Ethernet' for cluster node 'N3' on network 'Cluster Network 1' failed."], [24, "N1", 1130, "Cluster network 'Cluster Network 1' is down."], [23, "N1", 1592, "Cluster node 'N1' lost communication with cluster node 'N3'."] }, "No failure", "Stopped without a failure being detected"],
            ["OwnInterface", new object[][] { [25, "N1", 1127, "Cluster network interface 'N1 - Ethernet' for cluster node 'N1' on network 'Cluster Network 1' failed."], [10, "N1", SqlDown, ""] }, "Network", "N1 lost its network connection to the cluster"],
            ["WitnessFailed", new object[][] { [60, "N2", 1074, "Shut down"], [30, "N1", 1564, "File share witness resource failed to arbitrate"], [30, "N1", 1556, "The cluster service encountered an unexpected problem and will be shut down."] }, "Quorum lost", "The cluster service on N1 stopped as it lost quorum: the file share witness failed, and N2 was down"],
            ["ClusterServiceFailed", new object[][] { [30, "N1", 1556, "The cluster service encountered an unexpected problem and will be shut down."] }, "Cluster service failed", "The cluster service on N1 shut down after an unexpected problem"],
            ["ClusterServiceCrash", new object[][] { [20, "N1", 7031, "The Cluster Service service terminated unexpectedly."], [19, "N2", 1135, "Cluster node 'N1' was removed"] }, "Cluster service failed", "The cluster service on N1 terminated unexpectedly"],
            // Windows also logs that the service terminated when it stops itself, so it isn't why
            ["QuorumThenTerminated", new object[][] { [15, "N1", 1177, "Quorum lost"], [14, "N1", 7031, "The Cluster Service service terminated unexpectedly."] }, "Quorum lost", "The cluster service on N1 stopped as it lost quorum"],
            ["FailedThenTerminated", new object[][] { [30, "N1", 1556, "The cluster service encountered an unexpected problem and will be shut down."], [29, "N1", 7034, "The Cluster Service service terminated unexpectedly."] }, "Cluster service failed", "The cluster service on N1 shut down after an unexpected problem"],
            ["WitnessThenCrash", new object[][] { [60, "N1", 1562, "File share witness resource failed a periodic health check"], [20, "N1", 7031, "The Cluster Service service terminated unexpectedly."] }, "Cluster service failed", "The cluster service on N1 terminated unexpectedly"],
            ["TerminatedInReboot", new object[][] { [30, "N1", 1074, "Restart"], [20, "N1", 7031, "The Cluster Service service terminated unexpectedly."] }, "Server shutdown", "N1 was shut down or restarted"],
            ["DiskRemoved", new object[][] { [40, "N1", 20, "Connection to the target was lost."], [30, "N1", 157, "Disk 1 has been surprise removed."], [10, "N1", SqlDown, ""] }, "Storage", "N1 lost its connection to the shared storage"],
            ["IscsiReconnected", new object[][] { [40, "N1", 20, "Connection to the target was lost."], [10, "N1", SqlDown, ""] }, "SQL Server failure", "SQL Server is down"],
            // Disks the events can't be matched to this instance: a local one, and another instance's
            ["LocalDiskRemoved", new object[][] { [30, "N1", 157, "Disk 5 has been surprise removed."], [10, "N1", SqlDown, ""] }, "SQL Server failure", "SQL Server is down"],
            ["SharedDiskRemoved", new object[][] { [30, "N1", 157, "Disk 1 has been surprise removed."], [29, "N1", 1069, "Cluster resource 'Cluster Disk 1' of type 'Physical Disk' in clustered role 'SQL Server (MSSQLSERVER)' failed."], [10, "N1", SqlDown, ""] }, "Storage", "N1 lost its connection to the shared storage"],
            ["OtherInstancesDisk", new object[][] { [30, "N1", 1038, "Ownership of cluster disk 'Cluster Disk 2' has been unexpectedly lost by this node."], [29, "N1", 1069, "Cluster resource 'Cluster Disk 2' of type 'Physical Disk' in clustered role 'SQL Server (OTHER)' failed."], [10, "N1", SqlDown, ""] }, "SQL Server failure", "SQL Server is down"],
            ["MoveOtherInstance", new object[][] { [20, "N1", Clean, ""], [21, "N1", 1641, "Clustered role 'SQL Server (OTHER)' is moving from cluster node 'N1' to cluster node 'N2'."] }, "No failure", "Stopped without a failure being detected"],
            ["MoveClusterGroup", new object[][] { [20, "N1", Clean, ""], [21, "N1", 1641, "Clustered role 'Cluster Group' is moving from cluster node 'N1' to cluster node 'N2'."] }, "No failure", "Stopped without a failure being detected"],
            ["MoveRenamedRole", new object[][] { [20, "N1", Clean, ""], [21, "N1", 1641, "Clustered role 'Sales SQL Cluster Group' is moving from cluster node 'N1' to cluster node 'N2'."] }, "Moved", "Moved from N1 to N2"],
            // N1 was back before the next collection, so its status doesn't show that it was down
            ["MovedAsNodeLost", new object[][] { [20, "N2", 1135, "Cluster node 'N1' was removed"], [18, "N2", 1641, "Clustered role 'SQL Server (MSSQLSERVER)' is moving from cluster node 'N1' to cluster node 'N2'."] }, "Node down", "N1 was down or lost contact with the cluster"],
            ["NodeDownAfterMove", new object[][] { [21, "N1", 1641, "Clustered role 'SQL Server (MSSQLSERVER)' is moving from cluster node 'N1' to cluster node 'N2'."], [20, "N1", Clean, ""], [-30, "N2", 1135, "Cluster node 'N1' was removed"] }, "Moved", "Moved from N1 to N2"],
            // Restarted after the move, e.g. to install updates, and what N1 logged as it stopped
            ["RestartAfterMove", new object[][] { [21, "N1", 1641, "Clustered role 'SQL Server (MSSQLSERVER)' is moving from cluster node 'N1' to cluster node 'N2'."], [20, "N1", Clean, ""], [-50, "N1", 1074, "Restart"], [-55, "N1", 1177, "Quorum lost"], [-60, "N2", 1135, "Cluster node 'N1' was removed"] }, "Moved", "Moved from N1 to N2"],
            // The role moves because of the restart.  N2 logged it first by its own clock, which is behind
            ["RestartMovedRole", new object[][] { [30, "N1", 1074, "Restart"], [29, "N1", 1641, "Clustered role 'SQL Server (MSSQLSERVER)' is moving from cluster node 'N1' to cluster node 'N2'."], [32, "N2", 1641, "Clustered role 'SQL Server (MSSQLSERVER)' is moving from cluster node 'N1' to cluster node 'N2'."], [20, "N1", Clean, ""] }, "Server shutdown", "N1 was shut down or restarted"],
            // A failure before the restart is still the cause, though the role moved in between
            ["FailedMovedRestarted", new object[][] { [30, "N1", SqlDown, ""], [28, "N1", 1641, "Clustered role 'SQL Server (MSSQLSERVER)' is moving from cluster node 'N1' to cluster node 'N2'."], [-30, "N1", 1074, "Restart"] }, "SQL Server failure", "SQL Server is down"],
            // A crash logged when the node next started, days later, after starting cleanly in between, is another outage
            ["LaterCrash", new object[][] { [20, "N2", 1135, "Cluster node 'N1' was removed"], [-600, "N1", 6005, "The Event log service was started."], [-172800, "N1", 6005, "The Event log service was started."], [-172790, "N1", 41, "Rebooted without cleanly shutting down"] }, "Node down", "N1 was down or lost contact with the cluster"],
            ["CrashAtNextStart", new object[][] { [20, "N2", 1135, "Cluster node 'N1' was removed"], [-600, "N1", 6005, "The Event log service was started."], [-610, "N1", 41, "Rebooted without cleanly shutting down"] }, "Server crash", "N1 stopped without shutting down: a crash, loss of power or a reset"]
        ];

        [TestMethod]
        [DynamicData(nameof(CauseCases))]
        public void Cause(string name, object[][] events, string cause, string reason)
        {
            var id = AddInstance("Cause" + name);
            var started = Now.AddHours(-3);
            Import(id, started.AddMinutes(-1), "N1", 100, Now.AddDays(-1), ("N1", Up), ("N2", Up));
            Import(id, started.AddMinutes(1), "N2", 200, started, ("N1", Up), ("N2", Up));
            ImportEvents(id, events.Where(e => e[2] is string).Select(e => (started.AddSeconds(-(int)e[0]), (string)e[1], (string)e[2])).ToArray());
            var dt = FailoverClusterNodeEventCollector.CreateTable();
            foreach (var e in events.Where(e => e[2] is int))
            {
                var source = e[2] switch { 1074 => "User32", 41 => "Microsoft-Windows-Kernel-Power", 6008 or 6005 => "EventLog", 157 => "disk", 20 => "iScsiPrt", 7031 or 7034 => "Service Control Manager", _ => "Microsoft-Windows-FailoverClustering" };
                Assert.IsTrue(FailoverClusterNodeEventCollector.AddEvent(dt, (string)e[1], source, (int)e[2], started.AddSeconds(-(int)e[0]), 1, (string)e[3],
                    (int)e[2] == 1641 ? FailoverClusterNodeEventCollector.OperationalEventName : FailoverClusterNodeEventCollector.EventName,
                    data: (int)e[2] is 7031 or 7034 ? System.Text.Encoding.Unicode.GetBytes("ClusSvc\0") : null));
            }
            Assert.AreEqual(events.Count(e => e[2] is int), dt.Rows.Count);
            FailoverClusterNodeEventCollector.AddReadEvent(dt, "N1", started, false);
            FailoverClusterNodeEventCollector.AddReadEvent(dt, "N2", started, true);
            using (var cn = Open())
            using (var cmd = new SqlCommand("dbo.FailoverClusterEvents_Upd", cn) { CommandType = CommandType.StoredProcedure })
            {
                if (dt.Rows.Count > 0) cmd.Parameters.AddWithValue("FailoverClusterEvents", dt);
                cmd.Parameters.AddWithValue("InstanceID", id);
                cmd.Parameters.AddWithValue("Reference", FailoverClusterTables.NodeEventsTableName);
                cmd.Parameters.AddWithValue("SnapshotDate", Now);
                cmd.ExecuteNonQuery();
            }
            var row = HistoryReport(id).Single();
            Assert.AreEqual(cause, row["Cause"]);
            Assert.AreEqual(reason, row["Reason"]);
            Assert.AreEqual(1, Query($"SELECT 1 FROM dbo.CollectionDates WHERE InstanceID = {id} AND Reference = 'FailoverClusterNodeEvents'").Rows.Count);
        }

        /// <summary>
        /// Two tests in the lab, as stored: SQLN1's network disconnected, then SQLN2 powered off.  The events of the node that failed were read once it
        /// was back, and the other node's say it was removed - so before then the cause was Node down or Not logged.
        /// </summary>
        [TestMethod]
        public void LabNetworkThenPowerFailure()
        {
            var id = AddInstance("LabFailures");
            Query($@"INSERT INTO dbo.FailoverClusterHistory(InstanceID,PreviousNode,NewNode,ChangedAfter,ChangedBefore,sqlserver_start_time_utc)
VALUES({id},N'SQLN1',N'SQLN2','2026-12-21 09:01:00.05','2026-12-21 09:03:00.06','2026-12-21 09:02:19'),
({id},N'SQLN2',N'SQLN1','2026-12-21 09:05:00.01','2026-12-21 09:07:00.00','2026-12-21 09:05:39');
INSERT INTO dbo.FailoverClusterNodeHistory(InstanceID,NodeName,ChangeType,PreviousStatus,PreviousStatusDescription,NewStatus,NewStatusDescription,ChangedAfter,ChangedBefore)
VALUES({id},N'SQLN1','S',0,'up',1,'down','2026-12-21 09:01:00.05','2026-12-21 09:03:00.06'),
({id},N'SQLN1','S',1,'down',0,'up','2026-12-21 09:03:00.06','2026-12-21 09:04:00.13');
INSERT INTO dbo.FailoverClusterEvents(InstanceID,EventTime,EventHash,EventName,NodeName,Component,State,Message,EventID)
SELECT {id},E.EventTime,HASHBYTES('SHA2_256',CONCAT(E.EventTime,E.NodeName,E.EventID)),N'System log',E.NodeName,E.Component,E.State,E.Message,E.EventID
FROM (VALUES('2026-12-21 09:01:40.177',N'SQLN1',N'FailoverClustering',1127,N'error',N'Cluster network interface ''SQLN1 - Ethernet'' for cluster node ''SQLN1'' on network ''Cluster Network 1'' failed.'),
('2026-12-21 09:01:44.785',N'SQLN1',N'FailoverClustering',1069,N'error',N'Cluster resource ''SQL IP Address 1 (LABSQLFCI)'' of type ''IP Address'' in clustered role ''SQL Server (MSSQLSERVER)'' failed.'),
('2026-12-21 09:02:00.791',N'SQLN2',N'FailoverClustering',1135,N'critical',N'Cluster node ''SQLN1'' was removed from the active failover cluster membership.'),
('2026-12-21 09:02:46.098',N'SQLN1',N'FailoverClustering',1130,N'error',N'Cluster network ''Cluster Network 1'' is down.'),
('2026-12-21 09:03:00.821',N'SQLN1',N'FailoverClustering',1135,N'critical',N'Cluster node ''SQLN2'' was removed from the active failover cluster membership.'),
('2026-12-21 09:03:00.892',N'SQLN1',N'FailoverClustering',1554,N'critical',N'This cluster node has lost all network connectivity.'),
('2026-12-21 09:05:22.477',N'SQLN1',N'FailoverClustering',1135,N'critical',N'Cluster node ''SQLN2'' was removed from the active failover cluster membership.'),
('2026-12-21 09:05:42.121',N'SQLN2',N'Kernel-Power',41,N'critical',N'The system has rebooted without cleanly shutting down first.'),
('2026-12-21 09:05:44.472',N'SQLN2',N'EventLog',6008,N'error',N'The previous system shutdown at 1:04:56 AM on 12/21/2026 was unexpected.')
) E(EventTime,NodeName,Component,EventID,State,Message);");
            var rows = Query($@"SELECT H.PreviousNode,R.Cause,R.Reason FROM dbo.FailoverClusterHistory H
CROSS APPLY dbo.FailoverClusterReason(H.InstanceID,H.PreviousNode,H.NewNode,H.ChangedAfter,H.ChangedBefore,H.sqlserver_start_time_utc) R
WHERE H.InstanceID = {id} ORDER BY H.ChangedBefore").Rows;
            Assert.AreEqual("Network", rows[0]["Cause"]);
            Assert.AreEqual("SQLN1 lost its network connection to the cluster", rows[0]["Reason"]);
            Assert.AreEqual("Server crash", rows[1]["Cause"]);
        }

        /// <summary>
        /// The newest change notes that the cause could change, until the previous node's logs have been read - waiting for it to come back up while it's down.
        /// If the agent gives up on reading them, the reason says so instead.
        /// </summary>
        [TestMethod]
        [DataRow(true, DisplayName = "Read")]
        [DataRow(false, DisplayName = "GaveUp")]
        public void PendingUntilPreviousNodeRead(bool isRead)
        {
            var id = AddInstance("PendingRead" + isRead);
            var started = Now.AddMinutes(-3);
            Import(id, started.AddMinutes(-1), "N1", 100, Now.AddDays(-1), ("N1", Up), ("N2", Up));
            Import(id, started.AddMinutes(1), "N2", 200, started, ("N1", Down), ("N2", Up));
            void ImportNodeEvents(params string[] nodesRead)
            {
                var dt = FailoverClusterNodeEventCollector.CreateTable();
                foreach (var node in nodesRead)
                {
                    if (node == "N1" && !isRead) FailoverClusterNodeEventCollector.AddReadFailedEvent(dt, node, started, new Exception("Access is denied"));
                    else FailoverClusterNodeEventCollector.AddReadEvent(dt, node, started, false);
                }
                using var cn = Open();
                using var cmd = new SqlCommand("dbo.FailoverClusterEvents_Upd", cn) { CommandType = CommandType.StoredProcedure };
                if (dt.Rows.Count > 0) cmd.Parameters.AddWithValue("FailoverClusterEvents", dt);
                cmd.Parameters.AddWithValue("InstanceID", id);
                cmd.Parameters.AddWithValue("Reference", FailoverClusterTables.NodeEventsTableName);
                cmd.Parameters.AddWithValue("SnapshotDate", Now);
                cmd.ExecuteNonQuery();
            }

            Assert.AreEqual("N1 was down or lost contact with the cluster", HistoryReport(id).Single()["Reason"], "Not pending until the node logs are collected");
            ImportNodeEvents("N2");
            Assert.AreEqual("N1 was down or lost contact with the cluster.  Waiting for N1 to come back up, which could change this", HistoryReport(id).Single()["Reason"]);
            Import(id, started.AddMinutes(2), "N2", 200, started, ("N1", Up), ("N2", Up));
            Assert.AreEqual("N1 was down or lost contact with the cluster.  Waiting for N1's event logs, which could change this", HistoryReport(id).Single()["Reason"], "Back up");
            ImportNodeEvents("N1");
            Assert.AreEqual(isRead ? "N1 was down or lost contact with the cluster" : "N1 was down or lost contact with the cluster.  Couldn't read N1's event logs",
                HistoryReport(id).Single()["Reason"]);
        }

        /// <summary>
        /// The lab's quorum test, as stored: SQLN2 was shut down, then the server with the file share witness and the iSCSI storage.  SQLN1's cluster service shut down
        /// as it had no quorum, and SQL Server restarted on it once the witness was back.  Nothing in the diagnostics log said why.
        /// </summary>
        [TestMethod]
        public void LabWitnessAndStorageLost()
        {
            var id = AddInstance("LabQuorum");
            Query($@"INSERT INTO dbo.FailoverClusterHistory(InstanceID,PreviousNode,NewNode,ChangedAfter,ChangedBefore,sqlserver_start_time_utc)
VALUES({id},N'SQLN1',N'SQLN1','2026-12-21 15:31:00.01','2026-12-21 15:34:00.14','2026-12-21 15:33:04');
INSERT INTO dbo.FailoverClusterEvents(InstanceID,EventTime,EventHash,EventName,NodeName,Component,State,Message,EventID)
SELECT {id},E.EventTime,HASHBYTES('SHA2_256',CONCAT(E.EventTime,E.NodeName,E.EventID,E.EventName)),E.EventName,E.NodeName,E.Component,E.State,E.Message,E.EventID
FROM (VALUES('2026-12-21 15:31:09.000',N'System log',N'SQLN1',N'iScsiPrt',20,N'error',N'Connection to the target was lost. The initiator will attempt to retry the connection.'),
('2026-12-21 15:31:32.101',N'System log',N'SQLN2',N'User32',1074,NULL,N'shut down by svchost.exe on behalf of NT AUTHORITY\SYSTEM: Other (Planned)'),
('2026-12-21 15:31:53.700',N'System log',N'SQLN1',N'FailoverClustering',1562,N'warning',N'File share witness resource ''File Share Witness'' failed a periodic health check on file share ''\\labdc\LABCLU-Witness''.'),
('2026-12-21 15:31:53.777',N'System log',N'SQLN1',N'FailoverClustering',1069,N'error',N'Cluster resource ''File Share Witness'' of type ''File Share Witness'' in clustered role ''Cluster Group'' failed.'),
('2026-12-21 15:31:53.778',N'System log',N'SQLN1',N'FailoverClustering',1564,N'critical',N'File share witness resource ''File Share Witness'' failed to arbitrate for the file share ''\\labdc\LABCLU-Witness''.'),
('2026-12-21 15:31:53.779',N'System log',N'SQLN1',N'FailoverClustering',1556,N'critical',N'The cluster service encountered an unexpected problem and will be shut down. The error code was ''53''.'),
('2026-12-21 15:31:53.780',N'Operational log',N'SQLN1',N'FailoverClustering',5417,N'error',N'Cluster Service has terminated due to a fatal error.'),
('2026-12-21 15:32:14.000',N'System log',N'SQLN1',N'disk',157,N'warning',N'Disk 1 has been surprise removed.'),
('2026-12-21 15:32:48.271',N'Operational log',N'SQLN1',N'FailoverClustering',1641,NULL,N'Clustered role ''Cluster Group'' is moving from cluster node ''SQLN1'' to cluster node ''SQLN1''.'),
('2026-12-21 15:33:04.056',N'info_message',N'SQLN1',NULL,NULL,NULL,N'Starting service MSSQLSERVER...'),
('2026-12-21 15:33:05.000',N'Logs read',N'SQLN1',NULL,NULL,NULL,N'System and Operational logs read'),
('2026-12-21 15:33:05.000',N'Logs read',N'SQLN2',NULL,NULL,NULL,N'System and Operational logs read'),
('2026-12-21 15:33:25.930',N'System log',N'SQLN2',N'EventLog',6005,NULL,N'The Event log service was started.')
) E(EventTime,EventName,NodeName,Component,EventID,State,Message);");
            var row = Query($@"SELECT R.Cause,R.Reason,R.FailureTime FROM dbo.FailoverClusterHistory H
CROSS APPLY dbo.FailoverClusterReason(H.InstanceID,H.PreviousNode,H.NewNode,H.ChangedAfter,H.ChangedBefore,H.sqlserver_start_time_utc) R
WHERE H.InstanceID = {id}").Rows[0];
            Assert.AreEqual("Quorum lost", row["Cause"]);
            Assert.AreEqual("The cluster service on SQLN1 stopped as it lost quorum: the file share witness failed, and SQLN2 was down.  SQLN1 had also lost its connection to the shared storage", row["Reason"]);
            Assert.AreEqual(new DateTime(2026, 12, 21, 15, 31, 53, 779), row["FailureTime"]);
        }

        /// <summary>
        /// The cluster service was killed on SQLN1 in the lab, as stored.  SQLN2 only saw that SQLN1 was gone, and nothing was logged by the cluster on SQLN1.
        /// </summary>
        [TestMethod]
        public void LabClusterServiceKilled()
        {
            var id = AddInstance("LabClusterService");
            Query($@"INSERT INTO dbo.FailoverClusterHistory(InstanceID,PreviousNode,NewNode,ChangedAfter,ChangedBefore,sqlserver_start_time_utc)
VALUES({id},N'SQLN1',N'SQLN2','2026-12-21 21:36:00.00','2026-12-21 21:38:00.00','2026-12-21 21:37:13');
INSERT INTO dbo.FailoverClusterEvents(InstanceID,EventTime,EventHash,EventName,NodeName,Component,State,Message,EventID)
SELECT {id},E.EventTime,HASHBYTES('SHA2_256',CONCAT(E.EventTime,E.NodeName,E.EventID,E.EventName)),E.EventName,E.NodeName,E.Component,E.State,E.Message,E.EventID
FROM (VALUES('2026-12-21 21:36:56.116',N'System log',N'SQLN1',N'Service Control Manager',7031,N'error',N'The Cluster Service service terminated unexpectedly.  It has done this 1 time(s).  The following corrective action will be taken in 15000 milliseconds: Restart the service.'),
('2026-12-21 21:36:56.893',N'System log',N'SQLN2',N'FailoverClustering',1135,N'critical',N'Cluster node ''SQLN1'' was removed from the active failover cluster membership.'),
('2026-12-21 21:37:13.000',N'Logs read',N'SQLN1',NULL,NULL,NULL,N'System and Operational logs read'),
('2026-12-21 21:37:13.000',N'Logs read',N'SQLN2',NULL,NULL,NULL,N'System and Operational logs read')
) E(EventTime,EventName,NodeName,Component,EventID,State,Message);");
            var row = Query($@"SELECT R.Cause,R.Reason,R.FailureTime FROM dbo.FailoverClusterHistory H
CROSS APPLY dbo.FailoverClusterReason(H.InstanceID,H.PreviousNode,H.NewNode,H.ChangedAfter,H.ChangedBefore,H.sqlserver_start_time_utc) R
WHERE H.InstanceID = {id}").Rows[0];
            Assert.AreEqual("Cluster service failed", row["Cause"]);
            Assert.AreEqual("The cluster service on SQLN1 terminated unexpectedly", row["Reason"]);
            Assert.AreEqual(new DateTime(2026, 12, 21, 21, 36, 56, 116), row["FailureTime"]);
        }

        private static void AddNodeEvents(int instanceID, params (DateTime Time, string Node, string Source, int EventID, string Message)[] events)
        {
            var dt = FailoverClusterNodeEventCollector.CreateTable();
            foreach (var e in events)
            {
                Assert.IsTrue(FailoverClusterNodeEventCollector.AddEvent(dt, e.Node, e.Source, e.EventID, e.Time, 1, e.Message,
                    e.EventID == 1641 ? FailoverClusterNodeEventCollector.OperationalEventName : FailoverClusterNodeEventCollector.EventName, properties: e.EventID == 19 ? [e.Message] : null));
            }
            using var cn = Open();
            using var cmd = new SqlCommand("dbo.FailoverClusterEvents_Upd", cn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("FailoverClusterEvents", dt);
            cmd.Parameters.AddWithValue("InstanceID", instanceID);
            cmd.ExecuteNonQuery();
        }

        private const string ClusterSource = "Microsoft-Windows-FailoverClustering", WindowsStarted = "The Event log service was started.";

        /// <summary>The role of a named instance has its name, which is from the instance until the server properties have been collected</summary>
        [TestMethod]
        [DataRow("NAMED\\I1", null)]
        [DataRow("NAMED2", "I1")]
        public void MovedNamedInstance(string instance, string? instanceName)
        {
            var id = AddInstance(instance);
            if (instanceName != null) Query($"UPDATE dbo.Instances SET InstanceName = N'{instanceName}' WHERE InstanceID = {id}");
            var started = Now.AddHours(-3);
            Import(id, started.AddMinutes(-1), "N1", 100, Now.AddDays(-1), ("N1", Up), ("N2", Up));
            Import(id, started.AddMinutes(1), "N2", 200, started, ("N1", Up), ("N2", Up));
            ImportEvents(id, (started.AddSeconds(-20), "N1", Clean));
            AddNodeEvents(id, (started.AddSeconds(-22), "N1", ClusterSource, 1641, "Clustered role 'SQL Server (MSSQLSERVER)' is moving from cluster node 'N1' to cluster node 'N2'."));
            Assert.AreEqual("No failure", HistoryReport(id).Single()["Cause"], "The default instance's role");
            AddNodeEvents(id, (started.AddSeconds(-21), "N1", ClusterSource, 1641, "Clustered role 'SQL Server (I1)' is moving from cluster node 'N1' to cluster node 'N2'."));
            Assert.AreEqual("Moved", HistoryReport(id).Single()["Cause"]);
        }

        /// <summary>The nodes that were down when quorum was lost: not one that had recovered, and one however long it had been down</summary>
        [TestMethod]
        public void QuorumOtherNodes()
        {
            var id = AddInstance("QuorumNodes");
            var started = Now.AddHours(-3);
            void ImportNodes(double minutesBefore, int n2, int n3, int n4, long ticks = 100) =>
                Import(id, started.AddMinutes(-minutesBefore), "N1", ticks, ticks == 100 ? Now.AddDays(-1) : started, ("N1", Up), ("N2", n2), ("N3", n3), ("N4", n4), ("N5", Down), ("N6", Up));
            ImportNodes(300, Up, Up, Up); // N5 has always been down
            ImportNodes(200, Up, Down, Up); // N3 goes down, and stays down
            ImportNodes(20, Down, Down, Up);
            ImportNodes(10, Up, Down, Up); // N2 recovered
            ImportNodes(1, Up, Down, Up);
            ImportNodes(-1, Up, Down, Down, 200); // N4 went down as quorum was lost
            AddNodeEvents(id,
                (started.AddMinutes(-15), "N6", "User32", 1074, "Restart"),
                (started.AddMinutes(-12), "N6", "EventLog", 6005, WindowsStarted), // Back before quorum was lost
                (started.AddSeconds(-30), "N1", ClusterSource, 1177, "Quorum lost"));
            var row = HistoryReport(id).Single();
            Assert.AreEqual("Quorum lost", row["Cause"]);
            Assert.AreEqual("The cluster service on N1 stopped as it lost quorum: N3, N4, N5 were down", row["Reason"]);
        }

        /// <summary>A node that lost contact, recovered without a restart, then crashed later: that crash is another outage</summary>
        [TestMethod]
        [DataRow(true, true, DisplayName = "Back up in the cluster")]
        [DataRow(false, true, DisplayName = "Running the instance again")]
        [DataRow(false, false, DisplayName = "Still down")]
        public void CrashAfterRecovery(bool isUp, bool isRecovered)
        {
            var id = AddInstance($"Recovery{isUp}{isRecovered}");
            var started = Now.AddHours(-10);
            Import(id, started.AddMinutes(-1), "N1", 100, Now.AddDays(-1), ("N1", Up), ("N2", Up));
            Import(id, started.AddMinutes(1), "N2", 200, started, ("N1", isRecovered && !isUp ? Up : Down), ("N2", Up));
            if (isUp) Import(id, started.AddMinutes(10), "N2", 200, started, ("N1", Up), ("N2", Up));
            else if (isRecovered) Import(id, started.AddMinutes(60), "N1", 300, started.AddMinutes(59), ("N1", Up), ("N2", Up));
            var crash = started.AddHours(5);
            AddNodeEvents(id, (started.AddSeconds(-20), "N2", ClusterSource, 1135, "Cluster node 'N1' was removed"),
                (crash, "N1", "EventLog", 6005, WindowsStarted),
                (crash.AddSeconds(5), "N1", "Microsoft-Windows-Kernel-Power", 41, "Rebooted without cleanly shutting down"));
            var row = HistoryReport(id).Last(); // Latest first
            Assert.AreEqual(isRecovered ? "Node down" : "Server crash", row["Cause"]);
            var detail = Query($"DECLARE @IDs IDs; INSERT INTO @IDs VALUES({id}); EXEC dbo.FailoverClusterEvents_Get @InstanceIDs=@IDs,@ChangedAfter='{row["ChangedAfter"]:yyyy-MM-ddTHH:mm:ss}',@ChangedBefore='{row["ChangedBefore"]:yyyy-MM-ddTHH:mm:ss}',@PreviousNode=N'N1'").Rows.Cast<DataRow>();
            Assert.AreEqual(isRecovered ? 0 : 1, detail.Count(r => r["EventID"] is 41), "The drill-down has the crash only if it's the cause");
        }

        /// <summary>Updates are logged once the node is back, which could be days after it was restarted</summary>
        [TestMethod]
        public void UpdatesWhenNodeBackLater()
        {
            var id = AddInstance("BackLater");
            var started = Now.AddDays(-4);
            Import(id, started.AddMinutes(-1), "N1", 100, Now.AddDays(-5), ("N1", Up), ("N2", Up));
            Import(id, started.AddMinutes(1), "N2", 200, started, ("N1", Down), ("N2", Up));
            const string updates = "Microsoft-Windows-WindowsUpdateClient";
            var back = started.AddDays(2);
            AddNodeEvents(id, (started.AddSeconds(-40), "N1", "User32", 1074, "Restart"), (back, "N1", "EventLog", 6005, WindowsStarted),
                (back.AddMinutes(10), "N1", updates, 19, "Cumulative Update (KB5070000)"), (back.AddMinutes(20), "N1", updates, 19, "Later update (KB5080000)"));
            var row = HistoryReport(id).Single();
            Assert.AreEqual("N1 was shut down or restarted.  Updates installed: KB5070000", row["Reason"]);
            var detail = Query($"DECLARE @IDs IDs; INSERT INTO @IDs VALUES({id}); EXEC dbo.FailoverClusterEvents_Get @InstanceIDs=@IDs,@ChangedAfter='{row["ChangedAfter"]:yyyy-MM-ddTHH:mm:ss}',@ChangedBefore='{row["ChangedBefore"]:yyyy-MM-ddTHH:mm:ss}',@PreviousNode=N'N1'").Rows.Cast<DataRow>();
            CollectionAssert.AreEqual(new[] { "Cumulative Update (KB5070000)" }, detail.Where(r => r["EventID"] is 19).Select(r => (string)r["Message"]).ToArray());
        }

        [TestMethod]
        public void PendingOnlyForNewestChange()
        {
            var id = AddInstance("PendingNewest");
            var started = Now.AddMinutes(-30);
            Import(id, started.AddMinutes(-1), "N1", 100, Now.AddDays(-1), ("N1", Up), ("N2", Up));
            Import(id, started.AddMinutes(1), "N2", 200, started, ("N1", Up), ("N2", Up));
            Import(id, Now.AddMinutes(-2), "N2", 300, Now.AddMinutes(-3), ("N1", Up), ("N2", Up));
            Query($"INSERT INTO dbo.CollectionDates(InstanceID,Reference,SnapshotDate) VALUES({id},'FailoverClusterNodeEvents',SYSUTCDATETIME())");
            var history = HistoryReport(id);
            Assert.AreEqual(2, history.Length);
            Assert.AreEqual(1, history.Count(r => r["Reason"] is string reason && reason.Contains("Waiting for")), "Only the newest");
        }

        public static IEnumerable<object[]> RestartCases =>
        [
            ["WindowsUpdate", @"C:\WINDOWS\uus\AMD64\MoUsoCoreWorker.exe (N1)", "Operating System: Service pack (Planned)", "0x80020010", @"NT AUTHORITY\SYSTEM",
                "N1 was restarted for Windows Update: KB5070000, KB5136058, KB890830"],
            ["Manual", @"C:\Windows\system32\shutdown.exe (N1)", "Other (Planned)", "0x80000000", @"LAB\David",
                @"N1 was restarted by shutdown.exe on behalf of LAB\David: Other (Planned).  Updates installed: KB5070000, KB5136058, KB890830"]
        ];

        /// <summary>A node restarted after installing updates, which moved the instance off it first</summary>
        [TestMethod]
        [DynamicData(nameof(RestartCases))]
        public void RestartReason(string name, string process, string reason, string reasonCode, string user, string expected)
        {
            var id = AddInstance("Restart" + name);
            var started = Now.AddHours(-3);
            Import(id, started.AddMinutes(-1), "N1", 100, Now.AddDays(-1), ("N1", Up), ("N2", Up));
            Import(id, started.AddMinutes(1), "N2", 200, started, ("N1", Up), ("N2", Up));
            ImportEvents(id, (started.AddSeconds(-20), "N1", "Diagnostics is stopped"));
            var dt = FailoverClusterNodeEventCollector.CreateTable();
            const string updates = "Microsoft-Windows-WindowsUpdateClient";
            Assert.IsTrue(FailoverClusterNodeEventCollector.AddEvent(dt, "N1", updates, 19, started.AddHours(-2), 1, null, properties: ["2026-12 Cumulative Update for Microsoft server operating system (KB5070000)"]));
            Assert.IsTrue(FailoverClusterNodeEventCollector.AddEvent(dt, "N1", updates, 19, started.AddHours(-2), 2, null, properties: ["Windows Malicious Software Removal Tool x64 - v5.130 (KB890830)"]));
            Assert.IsTrue(FailoverClusterNodeEventCollector.AddEvent(dt, "N1", updates, 19, started.AddMinutes(10), 6, null, properties: ["Security Update for SQL Server 2025 RTM GDR (KB5136058)"]), "Logged once the server is back");
            Assert.IsTrue(FailoverClusterNodeEventCollector.AddEvent(dt, "N1", updates, 19, started.AddHours(2), 7, null, properties: ["Too long after (KB5090000)"]));
            Assert.IsTrue(FailoverClusterNodeEventCollector.AddEvent(dt, "N1", updates, 19, started.AddHours(-4), 8, null, properties: ["Applied by the restart before (KB5007651)"]));
            Assert.IsTrue(FailoverClusterNodeEventCollector.AddEvent(dt, "N1", "EventLog", 6005, started.AddHours(-3), 9, "The Event log service was started."), "Windows started before");
            Assert.IsTrue(FailoverClusterNodeEventCollector.AddEvent(dt, "N1", "EventLog", 6005, started.AddMinutes(5), 10, "The Event log service was started."), "Windows back after the restart");
            Assert.IsTrue(FailoverClusterNodeEventCollector.AddEvent(dt, "N1", updates, 19, started.AddMinutes(25), 11, null, properties: ["After Windows was back (KB5080000)"]));
            Assert.IsTrue(FailoverClusterNodeEventCollector.AddEvent(dt, "N1", updates, 19, started.AddHours(-30), 3, null, properties: ["An older update (KB5060000)"]));
            Assert.IsTrue(FailoverClusterNodeEventCollector.AddEvent(dt, "N2", updates, 19, started.AddHours(-2), 4, null, properties: ["Another node (KB5050000)"]));
            Assert.IsTrue(FailoverClusterNodeEventCollector.AddEvent(dt, "N1", "User32", 1074, started.AddSeconds(-40), 5, "The process ...", properties:
                [process, "N1", reason, reasonCode, "restart", "", user]));
            FailoverClusterNodeEventCollector.AddReadEvent(dt, "N1", started, false);
            using (var cn = Open())
            using (var cmd = new SqlCommand("dbo.FailoverClusterEvents_Upd", cn) { CommandType = CommandType.StoredProcedure })
            {
                cmd.Parameters.AddWithValue("FailoverClusterEvents", dt);
                cmd.Parameters.AddWithValue("InstanceID", id);
                cmd.ExecuteNonQuery();
            }
            var row = HistoryReport(id).Single();
            Assert.AreEqual("Server shutdown", row["Cause"]);
            Assert.AreEqual(expected, row["Reason"]);
            // The drill-down has the updates the reason lists, and the Windows starts
            var detail = Query($"DECLARE @IDs IDs; INSERT INTO @IDs VALUES({id}); EXEC dbo.FailoverClusterEvents_Get @InstanceIDs=@IDs,@ChangedAfter='{row["ChangedAfter"]:yyyy-MM-ddTHH:mm:ss}',@ChangedBefore='{row["ChangedBefore"]:yyyy-MM-ddTHH:mm:ss}',@PreviousNode=N'N1'").Rows.Cast<DataRow>().ToArray();
            Assert.IsTrue(detail.Any(r => r["Message"] is string m && m.Contains("KB5070000")));
            Assert.AreEqual(2, detail.Count(r => r["EventID"] is 6005));
            Assert.IsFalse(detail.Any(r => r["Message"] is string m && m.Contains("KB5060000")), "Over a day before");
            Assert.IsFalse(detail.Any(r => r["NodeName"] is "N2" && r["EventID"] is 19), "Another node");
        }

        /// <summary>Without access to the System log, the node's status is the only evidence that it went down</summary>
        [TestMethod]
        public void CauseFromNodeStatus()
        {
            var id = AddInstance("CauseNodeStatus");
            Import(id, Now.AddMinutes(-20), "N1", 100, Now.AddDays(-1), ("N1", Up), ("N2", Up));
            Import(id, Now.AddMinutes(-19), "N2", 200, Now.AddMinutes(-19.5), ("N1", Down), ("N2", Up));
            Assert.AreEqual("Node down", HistoryReport(id).Single()["Cause"]);
        }

        /// <summary>N1's status is down soon after the instance moved from it.  That isn't why it moved if N1 was still up after the move, or was removed from the cluster after it</summary>
        [TestMethod]
        [DataRow(4, null, "Moved", DisplayName = "Down in a later collection")]
        [DataRow(1, -10, "Moved", DisplayName = "Removed after the move")]
        [DataRow(1, 25, "Node down", DisplayName = "Removed before the move")]
        [DataRow(1, null, "Node down", DisplayName = "Not known which was first")]
        public void NodeStatusDownAfterMove(int downMinutes, int? removedSecondsBefore, string cause)
        {
            var id = AddInstance($"DownAfterMove{downMinutes}{removedSecondsBefore}");
            var started = Now.AddHours(-3);
            Import(id, started.AddMinutes(-1), "N1", 100, Now.AddDays(-1), ("N1", Up), ("N2", Up));
            Import(id, started.AddMinutes(1), "N2", 200, started, ("N1", downMinutes == 1 ? Down : Up), ("N2", Up));
            if (downMinutes > 1)
            {
                Import(id, started.AddMinutes(downMinutes - 1), "N2", 200, started, ("N1", Up), ("N2", Up));
                Import(id, started.AddMinutes(downMinutes), "N2", 200, started, ("N1", Down), ("N2", Up));
            }
            AddNodeEvents(id, (started.AddSeconds(-20), "N2", ClusterSource, 1641, "Clustered role 'SQL Server (MSSQLSERVER)' is moving from cluster node 'N1' to cluster node 'N2'."));
            if (removedSecondsBefore is { } seconds) AddNodeEvents(id, (started.AddSeconds(-seconds), "N2", ClusterSource, 1135, "Cluster node 'N1' was removed"));
            Assert.AreEqual(cause, HistoryReport(id).Single()["Cause"]);
        }

        [TestMethod]
        public async System.Threading.Tasks.Task NodeEventsNotClustered()
        {
            var result = await FailoverClusterNodeEventCollector.CollectAsync(ConnectionStringFor("master"), Guid.NewGuid().ToString(), 60, System.Threading.CancellationToken.None);
            Assert.AreEqual(0, result.Events.Rows.Count + result.Errors.Count + result.Completed.Count);
        }

        /// <summary>The test server has no cluster log, so this only checks that the queries run - on its own log folder and event files</summary>
        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async System.Threading.Tasks.Task LogQueriesRun(bool canListFiles)
        {
            await FailoverClusterLogCollector.CollectAsync(ConnectionStringFor("master"), Now, 60, System.Threading.CancellationToken.None);
            var folder = (string)Query("SELECT LEFT(P.Path,LEN(P.Path)-CHARINDEX('\\',REVERSE(P.Path))+1) FROM (SELECT CAST(SERVERPROPERTY('ErrorLogFileName') AS NVARCHAR(260)) AS Path) P").Rows[0][0];
            var dt = FailoverClusterLogCollector.CreateTable();
            using var cn = Open();
            await FailoverClusterLogCollector.ReadFilesAsync(dt, cn, folder, "system_health*.xel", canListFiles, DateTime.UtcNow, 60, System.Threading.CancellationToken.None);
            Assert.AreEqual(0, dt.Rows.Count);
        }

        /// <summary>The log's events are filtered by matching their text: messages, and health checks with a warning or error, in the time range</summary>
        [TestMethod]
        public void LogEventsFilter()
        {
            const string function = "sys.fn_xe_file_target_read_file(@path,NULL,NULL,NULL)";
            StringAssert.Contains(FailoverClusterLogCollector.ReadSql, function);
            (string Name, string Xml)[] events =
            [
                ("info_message", FailoverClusterLogCollectorTests.Info("2026-12-20T17:20:41.430Z", "N1", "In range")),
                ("info_message", FailoverClusterLogCollectorTests.Info("2026-12-20T17:19:59.999Z", "N1", "Before")),
                ("info_message", FailoverClusterLogCollectorTests.Info("2026-12-20T17:22:01.000Z", "N1", "After")),
                ("component_health_result", FailoverClusterLogCollectorTests.Health("2026-12-20T17:20:42.000Z", 3, "error")),
                ("component_health_result", FailoverClusterLogCollectorTests.Health("2026-12-20T17:20:43.000Z", 2, "warning")),
                ("component_health_result", FailoverClusterLogCollectorTests.Health("2026-12-20T17:20:44.000Z", 1, "clean")),
                ("other", FailoverClusterLogCollectorTests.Info("2026-12-20T17:20:41.430Z", "N1", "Other event"))
            ];
            var values = string.Join(",", events.Select(e => $"(N'{e.Name}',N'{e.Xml.Replace("'", "''")}')"));
            using var cn = Open();
            using var cmd = new SqlCommand(FailoverClusterLogCollector.ReadSql.Replace(function, $"(VALUES{values}) X(object_name,event_data)").Replace("event_data) X CROSS", "event_data) CROSS"), cn);
            cmd.Parameters.AddWithValue("@max", 10);
            cmd.Parameters.AddWithValue("@from", "2026-12-20T17:20:00");
            cmd.Parameters.AddWithValue("@to", "2026-12-20T17:22:00");
            using var da = new SqlDataAdapter(cmd);
            var dt = new DataTable();
            da.Fill(dt);
            CollectionAssert.AreEqual(new[] { events[4].Xml, events[3].Xml, events[0].Xml }, dt.Rows.Cast<DataRow>().Select(r => (string)r[0]).ToArray(), "Latest first");
        }

        [TestMethod]
        public void DeletedWithInstance()
        {
            var id = AddInstance("Deleted");
            Import(id, Now.AddDays(-3), "N1", 100, Now.AddDays(-1), ("N1", Up), ("N2", Up));
            Import(id, Now.AddDays(-2), "N2", 200, Now.AddDays(-2), ("N1", Down), ("N2", Up));
            Assert.AreEqual(1, NodeHistory(id).Length);
            ImportEvents(id, (Now.AddDays(-2), "N1", "Failure detected, SQL Server is down"));
            using (var cn = Open()) Execute(cn, $"UPDATE dbo.Instances SET IsActive = 0 WHERE InstanceID = {id}; EXEC dbo.Instance_Del @InstanceID = {id}, @HardDelete = 1");
            Assert.AreEqual(0, Query($"SELECT InstanceID FROM dbo.Instances WHERE InstanceID = {id}").Rows.Count);
        }
    }
}
