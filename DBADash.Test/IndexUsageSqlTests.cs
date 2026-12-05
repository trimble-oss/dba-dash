using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;

namespace DBADash.Test
{
    /// <summary>
    /// The IndexUsage collection's import - the diff of the cumulative counters across collections, restarts and resets,
    /// with made up counters - and the Unused Indexes report, with the collection query run against the server itself on a
    /// database made with known indexes.  Same server as <see cref="MessageAuthorizationSqlTests"/>: the
    /// <see cref="MessageAuthorizationSqlTests.ServerEnvironmentVariable"/> connection string, or LocalDB.  The databases are
    /// dropped afterwards.
    /// </summary>
    [TestClass]
    [TestCategory("SqlServer")]
    public class IndexUsageSqlTests
    {
        private static readonly string? ServerConnectionString = Environment.GetEnvironmentVariable(MessageAuthorizationSqlTests.ServerEnvironmentVariable) is { Length: > 0 } cs ? cs : null;
        private static readonly string Target = "DBADashIndexUsageTarget_" + Guid.NewGuid().ToString("N");
        private static readonly string Repository = "DBADashIndexUsageTest_" + Guid.NewGuid().ToString("N");
        private static string RepositoryConnectionString => ConnectionStringFor(Repository);
        /// <summary>Collections at whole hours from here.  The made up counters are of an instance at UTC, so local times are UTC.</summary>
        private static readonly DateTime T0 = new(2026, 11, 2, 9, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime Start0 = T0.AddDays(-10);
        private static readonly DateTime Created = T0.AddYears(-1);
        private static bool available;

        private static string ConnectionStringFor(string database)
        {
            var builder = ServerConnectionString == null
                ? new SqlConnectionStringBuilder { DataSource = @"(localdb)\MSSQLLocalDB", IntegratedSecurity = true, TrustServerCertificate = true, ConnectTimeout = 60 }
                : new SqlConnectionStringBuilder(ServerConnectionString);
            builder.InitialCatalog = database;
            return builder.ConnectionString;
        }

        /// <summary>
        /// T1: IX_T1_a read, IX_T1_b only written, UX_T1_c unique and only written.  T2: IX_T2_a neither read nor written.
        /// </summary>
        private const string TargetSchema = @"
CREATE TABLE dbo.T1(id INT NOT NULL PRIMARY KEY, a INT, b INT, c INT);
CREATE INDEX IX_T1_a ON dbo.T1(a);
CREATE INDEX IX_T1_b ON dbo.T1(b);
CREATE UNIQUE INDEX UX_T1_c ON dbo.T1(c);
CREATE TABLE dbo.T2(id INT NOT NULL PRIMARY KEY, a INT);
CREATE INDEX IX_T2_a ON dbo.T2(a);";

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
            using (var master = new SqlConnection(ConnectionStringFor("master")))
            {
                master.Open();
                Execute(master, $"CREATE DATABASE [{Target}];");
            }
            using (var target = new SqlConnection(ConnectionStringFor(Target)))
            {
                target.Open();
                Execute(target, TargetSchema);
            }
            available = true;
        }

        [ClassCleanup]
        public static void ClassCleanup()
        {
            try
            {
                SqlConnection.ClearAllPools();
                using var master = new SqlConnection(ConnectionStringFor("master"));
                master.Open();
                foreach (var db in new[] { Repository, Target })
                {
                    Execute(master, $"IF DB_ID('{db}') IS NOT NULL BEGIN ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]; END");
                }
            }
            catch (SqlException)
            {
                // The server wasn't available - nothing to clean up
            }
        }

        private sealed record Row(int ObjectID, int IndexID, long Seeks, long Updates = 0, long Scans = 0, long Lookups = 0);

        /// <summary>A collection with made up counters, imported at <paramref name="snapshot"/> - all rows unless <paramref name="sinceLocal"/></summary>
        private static Task ImportAsync(int instanceID, DateTime snapshot, DateTime? start, IEnumerable<Row> rows, DateTime? sinceLocal = null, DateTime? created = null)
        {
            Assert.IsTrue(available);
            var collection = new DataTable();
            collection.Columns.Add("collected_local", typeof(DateTime));
            collection.Columns.Add("utc_offset", typeof(int));
            collection.Columns.Add("sqlserver_start_time", typeof(DateTime));
            collection.Columns.Add("since_local", typeof(DateTime));
            collection.Rows.Add(snapshot, 0, start.HasValue ? start.Value : DBNull.Value, sinceLocal.HasValue ? sinceLocal.Value : DBNull.Value);

            var databases = new DataTable();
            databases.Columns.Add("database_name", typeof(string));
            databases.Columns.Add("create_date", typeof(DateTime));
            databases.Columns.Add("all_rows", typeof(bool));
            databases.Rows.Add(Target, created ?? Created, sinceLocal == null);

            var usage = new DataTable();
            usage.Columns.Add("database_name", typeof(string));
            usage.Columns.Add("object_id", typeof(int));
            usage.Columns.Add("index_id", typeof(int));
            foreach (var c in new[] { "user_seeks", "user_scans", "user_lookups", "user_updates" }) usage.Columns.Add(c, typeof(long));
            foreach (var c in new[] { "last_user_seek", "last_user_scan", "last_user_lookup", "last_user_update" }) usage.Columns.Add(c, typeof(DateTime));
            foreach (var r in rows)
            {
                usage.Rows.Add(Target, r.ObjectID, r.IndexID, r.Seeks, r.Scans, r.Lookups, r.Updates,
                    r.Seeks > 0 ? snapshot.AddMinutes(-1) : DBNull.Value, DBNull.Value, DBNull.Value, r.Updates > 0 ? snapshot.AddMinutes(-1) : DBNull.Value);
            }

            return DBImporter.UpdateIndexUsageAsync(collection, databases, usage, instanceID, snapshot, RepositoryConnectionString);
        }

        private static int AddInstance()
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            var name = Guid.NewGuid().ToString("N");
            using var cmd = new SqlCommand("INSERT INTO dbo.Instances(Instance,ConnectionID,EngineEdition,IsActive,UTCOffset) OUTPUT INSERTED.InstanceID VALUES(@Name,@Name,3,1,0)", cn);
            cmd.Parameters.AddWithValue("Name", name);
            var instanceID = (int)cmd.ExecuteScalar()!;
            using var add = new SqlCommand(@"INSERT INTO dbo.Databases(InstanceID,name,database_id,create_date,compatibility_level,is_auto_close_on,is_master_key_encrypted_by_server,is_published,is_subscribed,is_merge_published,is_distributor,is_sync_with_backup,is_broker_enabled,is_date_correlation_on,IsActive,state,is_in_standby,recovery_model)
VALUES(@InstanceID,@Name,5,GETUTCDATE(),150,0,0,0,0,0,0,0,0,0,1,0,0,1)", cn);
            add.Parameters.AddWithValue("InstanceID", instanceID);
            add.Parameters.AddWithValue("Name", Target);
            add.ExecuteNonQuery();
            return instanceID;
        }

        private static object? Scalar(string sql, int instanceID)
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            using var cmd = new SqlCommand(sql, cn);
            cmd.Parameters.AddWithValue("InstanceID", instanceID);
            var value = cmd.ExecuteScalar();
            return value is DBNull ? null : value;
        }

        private static object? Stat(int instanceID, int indexID, string column) =>
            Scalar($"SELECT {column} FROM dbo.IndexUsageStats WHERE InstanceID=@InstanceID AND object_id=1 AND index_id={indexID}", instanceID);

        private static object? Daily(int instanceID, int indexID, string column) =>
            Scalar($"SELECT SUM({column}) FROM dbo.IndexUsageDaily WHERE InstanceID=@InstanceID AND object_id=1 AND index_id={indexID}", instanceID);

        private static object? TrackedSince(int instanceID) =>
            Scalar("SELECT TrackedSince FROM dbo.IndexUsageDatabases WHERE InstanceID=@InstanceID", instanceID);

        [TestMethod]
        public async Task Import_FirstIsTheBaseline_ThenDiffsIntoTheDay()
        {
            var instanceID = AddInstance();
            await ImportAsync(instanceID, T0, Start0, [new Row(1, 2, 10, 5)]);
            Assert.AreEqual(10L, Stat(instanceID, 2, "TotalSeeks"), "Use since the counters started");
            Assert.AreEqual(5L, Stat(instanceID, 2, "TotalUpdates"));
            Assert.IsNull(Daily(instanceID, 2, "user_seeks"), "Could be from any time before - not put on a day");
            Assert.AreEqual(Start0, DateTime.SpecifyKind((DateTime)TrackedSince(instanceID)!, DateTimeKind.Utc));

            await ImportAsync(instanceID, T0.AddHours(1), Start0, [new Row(1, 2, 15, 8), new Row(1, 3, 2)]);
            Assert.AreEqual(15L, Stat(instanceID, 2, "TotalSeeks"));
            Assert.AreEqual(8L, Stat(instanceID, 2, "TotalUpdates"));
            Assert.AreEqual(5L, Daily(instanceID, 2, "user_seeks"));
            Assert.AreEqual(3L, Daily(instanceID, 2, "user_updates"));
            Assert.AreEqual(2L, Stat(instanceID, 3, "TotalSeeks"), "First used since the previous collection");
            Assert.AreEqual(2L, Daily(instanceID, 3, "user_seeks"));

            // Only the changed rows sent: index 3 not used since, so not sent, and keeps its figures
            await ImportAsync(instanceID, T0.AddHours(2), Start0, [new Row(1, 2, 16, 8)], sinceLocal: T0.AddHours(1));
            Assert.AreEqual(16L, Stat(instanceID, 2, "TotalSeeks"));
            Assert.AreEqual(2L, Stat(instanceID, 3, "TotalSeeks"));
            Assert.AreEqual(6L, Daily(instanceID, 2, "user_seeks"), "Added to the day's row");

            // Older than the latest: ignored
            await ImportAsync(instanceID, T0.AddMinutes(90), Start0, [new Row(1, 2, 100)]);
            Assert.AreEqual(16L, Stat(instanceID, 2, "TotalSeeks"));
        }

        [TestMethod]
        public async Task Import_TakesCountersWhole_AfterARestart_OrWhenTheyGoDown()
        {
            var instanceID = AddInstance();
            await ImportAsync(instanceID, T0, Start0, [new Row(1, 2, 10), new Row(1, 3, 15)]);

            // Restarted since: counters from zero again.  Index 3 not used since the restart, so not in the DMV.
            var start1 = T0.AddMinutes(30);
            await ImportAsync(instanceID, T0.AddHours(1), start1, [new Row(1, 2, 3)]);
            Assert.AreEqual(13L, Stat(instanceID, 2, "TotalSeeks"));
            Assert.AreEqual(3L, Daily(instanceID, 2, "user_seeks"));
            Assert.AreEqual(2, Scalar("SELECT Epoch FROM dbo.IndexUsageDatabases WHERE InstanceID=@InstanceID", instanceID));
            Assert.AreEqual(Start0, DateTime.SpecifyKind((DateTime)TrackedSince(instanceID)!, DateTimeKind.Utc), "Nothing lost - still tracked from the start");

            // Index 3's stored counters are from before the restart: 20 now is all since, not 5 more
            await ImportAsync(instanceID, T0.AddHours(2), start1, [new Row(1, 2, 3), new Row(1, 3, 20)]);
            Assert.AreEqual(35L, Stat(instanceID, 3, "TotalSeeks"));
            Assert.AreEqual(20L, Daily(instanceID, 3, "user_seeks"));

            // Lower than before, without a restart - an index rebuild on some versions: taken whole
            await ImportAsync(instanceID, T0.AddHours(3), start1, [new Row(1, 2, 1)]);
            Assert.AreEqual(14L, Stat(instanceID, 2, "TotalSeeks"));

            // The database restored: a new epoch too
            await ImportAsync(instanceID, T0.AddHours(4), start1, [new Row(1, 2, 4)], created: T0.AddHours(3).AddMinutes(30));
            Assert.AreEqual(18L, Stat(instanceID, 2, "TotalSeeks"));
            Assert.AreEqual(3, Scalar("SELECT Epoch FROM dbo.IndexUsageDatabases WHERE InstanceID=@InstanceID", instanceID));
        }

        [TestMethod]
        public async Task Import_TracksAgain_WhenUseWasLostToALongGap()
        {
            var instanceID = AddInstance();
            await ImportAsync(instanceID, T0, Start0, [new Row(1, 2, 10), new Row(1, 3, 7)]);

            // Not collected for five days, restarted on the fourth: the use before the restart is lost
            var start1 = T0.AddDays(4);
            await ImportAsync(instanceID, T0.AddDays(5), start1, [new Row(1, 2, 3)]);
            Assert.AreEqual(start1, DateTime.SpecifyKind((DateTime)TrackedSince(instanceID)!, DateTimeKind.Utc));
            Assert.AreEqual(3L, Stat(instanceID, 2, "TotalSeeks"), "Totals from the new start");
            Assert.AreEqual(0L, Stat(instanceID, 3, "TotalSeeks"), "Not sent, but from the new start too");
            Assert.IsNull(Daily(instanceID, 2, "user_seeks"), "Could be from any of the days since");

            // A long gap without a restart loses nothing - diffed, but not put on a day
            await ImportAsync(instanceID, T0.AddDays(9), start1, [new Row(1, 2, 5)]);
            Assert.AreEqual(5L, Stat(instanceID, 2, "TotalSeeks"));
            Assert.AreEqual(start1, DateTime.SpecifyKind((DateTime)TrackedSince(instanceID)!, DateTimeKind.Utc));
            Assert.IsNull(Daily(instanceID, 2, "user_seeks"));
        }

        [TestMethod]
        public async Task Import_ANewDatabaseWithOnlyChangedRows_IsTrackedFromWhenTheyChangedSince()
        {
            var instanceID = AddInstance();
            await ImportAsync(instanceID, T0, Start0, [new Row(1, 2, 10)], sinceLocal: T0.AddHours(-1));
            Assert.AreEqual(T0.AddHours(-1), DateTime.SpecifyKind((DateTime)TrackedSince(instanceID)!, DateTimeKind.Utc),
                "An index used before then and not since wasn't sent, so its use isn't known");
        }

        [TestMethod]
        public async Task Report_ListsTheIndexesNotRead()
        {
            var instanceID = AddInstance();
            using (var target = new SqlConnection(ConnectionStringFor(Target)))
            {
                target.Open();
                Execute(target, "INSERT INTO dbo.T1(id,a,b,c) VALUES(1,1,1,1); INSERT INTO dbo.T1(id,a,b,c) VALUES(2,2,2,2); INSERT INTO dbo.T1(id,a,b,c) VALUES(3,3,3,3);");
                Execute(target, "SELECT a FROM dbo.T1 WITH (INDEX(IX_T1_a)) WHERE a = 1;");
            }

            await using (var cn = new SqlConnection(ConnectionStringFor("master")))
            {
                await cn.OpenAsync();
                var definitions = await IndexDefinitionCollector.CollectAsync(cn, false, DatabaseNameFilter.Parse(Target), new IndexDefinitionLimits(), null, DateTime.UtcNow);
                await DBImporter.UpdateIndexDefinitionsAsync(definitions.Databases, definitions.Indexes, definitions.Columns, instanceID, T0, RepositoryConnectionString);

                // The collection query itself
                await using var cmd = new SqlCommand(SqlStrings.IndexUsage, cn);
                using var da = new SqlDataAdapter(cmd);
                var ds = new DataSet();
                da.Fill(ds);
                Assert.AreEqual(3, ds.Tables.Count);
                IndexUsageTables.Apply(ds.Tables[0], ds.Tables[1], ds.Tables[2], DatabaseNameFilter.Parse(Target), null);
                Assert.AreEqual(1, ds.Tables[1].Rows.Count);
                await DBImporter.UpdateIndexUsageAsync(ds.Tables[0], ds.Tables[1], ds.Tables[2], instanceID, DateTime.UtcNow, RepositoryConnectionString);
            }

            var (unused, databases) = Report(instanceID, minDaysTracked: 0);
            var byName = unused.ToDictionary(r => (string)r["IndexName"]);
            Assert.IsFalse(byName.ContainsKey("IX_T1_a"), "Read");
            Assert.AreEqual("Unused", byName["IX_T1_b"]["Kind"]);
            Assert.AreEqual(3L, byName["IX_T1_b"]["Writes"]);
            StringAssert.Contains((string)byName["IX_T1_b"]["DropScript"], "DROP INDEX [IX_T1_b] ON [dbo].[T1];");
            Assert.AreEqual(DBNull.Value, byName["UX_T1_c"]["DropScript"], "Unique: enforces uniqueness unread");
            Assert.AreEqual(0L, byName["IX_T2_a"]["Writes"]);
            StringAssert.StartsWith((string)byName["IX_T2_a"]["Advice"], "Neither read nor written");
            Assert.IsFalse(unused.Any(r => ((string)r["IndexName"]).StartsWith("PK_")), "Constraints aren't listed");
            Assert.AreEqual("Tracked", databases.Single()["Status"]);

            Assert.AreEqual(0, Report(instanceID, minDaysTracked: 7).Unused.Count, "Not tracked for long enough");

            // Tracked for 30 days: read once, written three times - rarely used
            using (var cn = new SqlConnection(RepositoryConnectionString))
            {
                cn.Open();
                Execute(cn, $"UPDATE dbo.IndexUsageDatabases SET TrackedSince = DATEADD(d, -30, SnapshotDate) WHERE InstanceID = {instanceID}");
            }
            var rarely = Report(instanceID, minDaysTracked: 7, includeRarelyUsed: true).Unused.ToDictionary(r => (string)r["IndexName"]);
            Assert.AreEqual("Rarely used", rarely["IX_T1_a"]["Kind"]);
            Assert.IsFalse(Report(instanceID, minDaysTracked: 7).Unused.Any(r => (string)r["IndexName"] == "IX_T1_a"), "Rarely used only on request");
        }

        [TestMethod]
        public async Task Report_CountsReadsOnTheOtherAvailabilityGroupReplicas()
        {
            var primary = AddInstance();
            var secondary = AddInstance();
            await using (var cn = new SqlConnection(ConnectionStringFor("master")))
            {
                await cn.OpenAsync();
                var definitions = await IndexDefinitionCollector.CollectAsync(cn, false, DatabaseNameFilter.Parse(Target), new IndexDefinitionLimits(), null, DateTime.UtcNow);
                await DBImporter.UpdateIndexDefinitionsAsync(definitions.Databases, definitions.Indexes, definitions.Columns, primary, T0, RepositoryConnectionString);
                await DBImporter.UpdateIndexDefinitionsAsync(definitions.Databases, definitions.Indexes, definitions.Columns, secondary, T0, RepositoryConnectionString);
            }
            var objectID = (int)Scalar("SELECT object_id FROM dbo.IndexDefinitions WHERE InstanceID=@InstanceID AND IndexName='IX_T2_a'", primary)!;
            var indexID = (int)Scalar("SELECT index_id FROM dbo.IndexDefinitions WHERE InstanceID=@InstanceID AND IndexName='IX_T2_a'", primary)!;

            // Read only on the secondary
            await ImportAsync(primary, T0, Start0, []);
            await ImportAsync(secondary, T0, Start0, [new Row(objectID, indexID, 4)]);
            Assert.IsTrue(Report(primary, minDaysTracked: 7).Unused.Any(r => (string)r["IndexName"] == "IX_T2_a"), "Not an availability group yet");

            var group = Guid.NewGuid();
            using (var cn = new SqlConnection(RepositoryConnectionString))
            {
                cn.Open();
                foreach (var (instanceID, isPrimary) in new[] { (primary, 1), (secondary, 0) })
                {
                    Execute(cn, $@"INSERT INTO dbo.DatabasesHADR(InstanceID,DatabaseID,group_database_id,is_primary_replica,replica_id,is_local)
SELECT InstanceID, DatabaseID, '{group}', {isPrimary}, NEWID(), 1 FROM dbo.Databases WHERE InstanceID = {instanceID}");
                }
            }

            var both = Report([primary, secondary], minDaysTracked: 7).Unused;
            Assert.IsFalse(both.Any(r => (string)r["IndexName"] == "IX_T2_a"), "Read on the secondary");
            Assert.IsTrue(both.All(r => (int)r["InstanceID"] == primary), "Shown once, from the primary");
            Assert.IsTrue(both.All(r => (int)r["Replicas"] == 2 && (int)r["ReplicasCollected"] == 2));
            Assert.IsFalse(Report(primary, minDaysTracked: 7).Unused.Any(r => (string)r["IndexName"] == "IX_T2_a"), "The secondary counts when only the primary is in scope");
        }

        [TestMethod]
        public async Task Deletes_RemoveDatabasesNoLongerCollected_AndTheInstance()
        {
            var instanceID = AddInstance();
            await ImportAsync(instanceID, T0, Start0, [new Row(1, 2, 10)]);
            await ImportAsync(instanceID, T0.AddHours(1), Start0, [new Row(1, 2, 12)]);
            using (var cn = new SqlConnection(RepositoryConnectionString))
            {
                cn.Open();
                Execute(cn, "EXEC dbo.IndexUsage_Del @DaysToKeep = 3650");
            }
            Assert.AreEqual(1, Scalar("SELECT COUNT(*) FROM dbo.IndexUsageDatabases WHERE InstanceID=@InstanceID", instanceID), "Collected within the days kept");

            using (var cn = new SqlConnection(RepositoryConnectionString))
            {
                cn.Open();
                Execute(cn, "EXEC dbo.IndexUsage_Del @DaysToKeep = 1");
            }
            Assert.AreEqual(0, Scalar("SELECT COUNT(*) FROM dbo.IndexUsageDatabases WHERE InstanceID=@InstanceID", instanceID));
            Assert.AreEqual(0, Scalar("SELECT COUNT(*) FROM dbo.IndexUsageStats WHERE InstanceID=@InstanceID", instanceID));

            await ImportAsync(instanceID, T0.AddHours(2), Start0, [new Row(1, 2, 13)]);
            using (var cn = new SqlConnection(RepositoryConnectionString))
            {
                cn.Open();
                Execute(cn, $"UPDATE dbo.Instances SET IsActive = 0 WHERE InstanceID = {instanceID}; EXEC dbo.Instance_Del @InstanceID = {instanceID}, @HardDelete = 1");
            }
            Assert.AreEqual(0, Scalar("SELECT COUNT(*) FROM dbo.IndexUsageDaily WHERE InstanceID=@InstanceID", instanceID));
            Assert.AreEqual(0, Scalar("SELECT COUNT(*) FROM dbo.IndexUsageDatabases WHERE InstanceID=@InstanceID", instanceID));
        }

        private static (List<DataRow> Unused, List<DataRow> Databases) Report(int instanceID, int minDaysTracked, bool includeRarelyUsed = false) =>
            Report([instanceID], minDaysTracked, includeRarelyUsed);

        private static (List<DataRow> Unused, List<DataRow> Databases) Report(int[] instanceIDs, int minDaysTracked, bool includeRarelyUsed = false)
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            using var cmd = new SqlCommand("dbo.UnusedIndexes_Get", cn) { CommandType = CommandType.StoredProcedure };
            var ids = new DataTable();
            ids.Columns.Add("ID", typeof(int));
            foreach (var id in instanceIDs) ids.Rows.Add(id);
            cmd.Parameters.Add(new SqlParameter("InstanceIDs", SqlDbType.Structured) { TypeName = "dbo.IDs", Value = ids });
            cmd.Parameters.AddWithValue("MinDaysTracked", minDaysTracked);
            cmd.Parameters.AddWithValue("IncludeRarelyUsed", includeRarelyUsed);
            using var da = new SqlDataAdapter(cmd);
            var ds = new DataSet();
            da.Fill(ds);
            return (ds.Tables[0].Rows.Cast<DataRow>().ToList(), ds.Tables[1].Rows.Cast<DataRow>().ToList());
        }

        private static void Execute(SqlConnection cn, string sql)
        {
            using var cmd = new SqlCommand(sql, cn) { CommandTimeout = 120 };
            cmd.ExecuteNonQuery();
        }
    }
}
