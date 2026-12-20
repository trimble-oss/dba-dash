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
            // Whole hours are allowed for: the offset may have changed since the server started, which is what the query avoids
            var difference = Math.Abs((started - expected).TotalMinutes) % 60;
            Assert.IsTrue(difference is < 1 or > 59, $"{started} vs {expected}");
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

        [TestMethod]
        public void DeletedWithInstance()
        {
            var id = AddInstance("Deleted");
            Import(id, Now.AddDays(-3), "N1", 100, Now.AddDays(-1), ("N1", Up), ("N2", Up));
            Import(id, Now.AddDays(-2), "N2", 200, Now.AddDays(-2), ("N1", Down), ("N2", Up));
            Assert.AreEqual(1, NodeHistory(id).Length);
            using (var cn = Open()) Execute(cn, $"UPDATE dbo.Instances SET IsActive = 0 WHERE InstanceID = {id}; EXEC dbo.Instance_Del @InstanceID = {id}, @HardDelete = 1");
            Assert.AreEqual(0, Query($"SELECT InstanceID FROM dbo.Instances WHERE InstanceID = {id}").Rows.Count);
        }
    }
}
