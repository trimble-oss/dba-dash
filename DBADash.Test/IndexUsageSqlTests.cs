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
            Assert.IsFalse(byName.ContainsKey("UX_T1_c"), "Unique: enforces uniqueness unread - hidden unless included");
            var withUnique = Report(instanceID, minDaysTracked: 0, includeUnique: true).Unused.ToDictionary(r => (string)r["IndexName"]);
            Assert.AreEqual(true, withUnique["UX_T1_c"]["IndexUnique"]);
            Assert.AreEqual(DBNull.Value, withUnique["UX_T1_c"]["DropScript"], "Included, but no drop script");
            Assert.IsTrue(withUnique.ContainsKey("IX_T1_b"), "Including unique indexes keeps the rest");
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
        public async Task WithOnlyThePrimaryMonitored_TheReplicasItReportsAreCounted_AndTheirReadsWarnedOf()
        {
            var primary = AddInstance();
            await ImportDefinitionsAsync(primary);
            await ImportAsync(primary, T0, Start0, []);
            using (var cn = new SqlConnection(RepositoryConnectionString))
            {
                cn.Open();
                // The primary reports a row for each replica, all with its own DatabaseID: the secondary isn't monitored
                Execute(cn, $@"DECLARE @Group UNIQUEIDENTIFIER = NEWID();
INSERT INTO dbo.DatabasesHADR(InstanceID,DatabaseID,group_database_id,is_primary_replica,replica_id,is_local)
SELECT InstanceID, DatabaseID, @Group, 1, NEWID(), 1 FROM dbo.Databases WHERE InstanceID = {primary}
UNION ALL
SELECT InstanceID, DatabaseID, @Group, 0, NEWID(), 0 FROM dbo.Databases WHERE InstanceID = {primary};");
            }

            var unused = Report(primary, minDaysTracked: 7).Unused.Single(r => (string)r["IndexName"] == "IX_T2_a");
            Assert.AreEqual(2, (int)unused["Replicas"]);
            Assert.AreEqual(1, (int)unused["ReplicasCollected"]);
            StringAssert.Contains((string)unused["Advice"], "1 of the database's availability group replicas aren't collected");

            var databaseID = (int)Scalar("SELECT DatabaseID FROM dbo.Databases WHERE InstanceID=@InstanceID", primary)!;
            var table = TableIndexes(primary, databaseID, (int)unused["object_id"]);
            Assert.IsTrue(table.All(r => (int)r["Replicas"] == 2 && (int)r["ReplicasCollected"] == 1));
            Assert.IsTrue(table.All(r => (string)r["SchemaName"] == "dbo" && (string)r["ObjectName"] == "T2"), "The names apart, for the table's script");
        }

        [TestMethod]
        public async Task AnIndexHintedOnAnotherReplica_HasNoDropScript_AndTheTableShowsItsQueries()
        {
            var primary = AddInstance();
            var secondary = AddInstance();
            await ImportDefinitionsAsync(primary);
            await ImportDefinitionsAsync(secondary);
            await ImportAsync(primary, T0, Start0, []);
            await ImportAsync(secondary, T0, Start0, []);
            var group = Guid.NewGuid();
            using (var cn = new SqlConnection(RepositoryConnectionString))
            {
                cn.Open();
                foreach (var (instanceID, isPrimary) in new[] { (primary, 1), (secondary, 0) })
                {
                    Execute(cn, $@"INSERT INTO dbo.DatabasesHADR(InstanceID,DatabaseID,group_database_id,is_primary_replica,replica_id,is_local)
SELECT InstanceID, DatabaseID, '{group}', {isPrimary}, NEWID(), 1 FROM dbo.Databases WHERE InstanceID = {instanceID}");
                }
                // A query on the primary reads IX_T2_a; one on the secondary names it in a hint, before usage was tracked
                Execute(cn, $@"INSERT INTO dbo.PlanIndexes(InstanceID, DatabaseID, SchemaName, TableName, IndexName, FirstSeen)
SELECT InstanceID, DatabaseID, N'dbo', N'T2', N'IX_T2_a', SYSUTCDATETIME() FROM dbo.Databases WHERE InstanceID IN ({primary}, {secondary});
INSERT INTO dbo.QueryStatsPlanIndexes(InstanceID, PlanIndexID, StatementID, query_plan_hash, IsSeek, IsScan, IsLookup, ForcedIndex, ForceSeek, ForceScan)
SELECT InstanceID, PlanIndexID, CASE WHEN InstanceID = {primary} THEN -11 ELSE -12 END, 0x01, 1, 0, 0, CASE WHEN InstanceID = {primary} THEN 0 ELSE 1 END, 0, 0
FROM dbo.PlanIndexes WHERE InstanceID IN ({primary}, {secondary});");
            }

            var unused = Report([primary, secondary], minDaysTracked: 7).Unused.ToDictionary(r => (string)r["IndexName"]);
            var hinted = unused["IX_T2_a"];
            Assert.AreEqual(primary, hinted["InstanceID"]);
            Assert.AreEqual(DBNull.Value, hinted["DropScript"], "A query on the secondary fails once it is gone");
            Assert.AreEqual(2, hinted["PlanQueries"], "On both replicas");
            Assert.AreEqual(1, hinted["HintedQueries"]);
            StringAssert.Contains((string)hinted["Advice"], "names it in a hint");
            StringAssert.Contains((string)unused["IX_T1_b"]["DropScript"], "DROP INDEX", "No plan reads it");
            Assert.AreEqual(DBNull.Value, unused["IX_T1_b"]["PlanQueries"]);

            var databaseID = (int)Scalar("SELECT DatabaseID FROM dbo.Databases WHERE InstanceID=@InstanceID", primary)!;
            var objectID = (int)Scalar("SELECT object_id FROM dbo.IndexDefinitions WHERE InstanceID=@InstanceID AND IndexName='IX_T2_a'", primary)!;
            var indexes = TableIndexes(primary, databaseID, objectID).ToDictionary(r => (string)r["IndexName"]);
            Assert.AreEqual(1, indexes["IX_T2_a"]["PlanQueries"], "This instance's, to drill down to");
            Assert.AreEqual(Scalar($"SELECT PlanIndexID FROM dbo.PlanIndexes WHERE InstanceID = {primary}", primary), indexes["IX_T2_a"]["PlanIndexID"]);
            Assert.AreEqual(1, indexes["IX_T2_a"]["HintedQueries"], "Any replica's");
            Assert.AreEqual(DBNull.Value, indexes["IX_T2_a"]["LastHintedRun"], "The statement isn't stored here");
            Assert.AreEqual(DBNull.Value, indexes.Values.Single(r => (string)r["IndexType"] == "Clustered")["PlanQueries"]);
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

        [TestMethod]
        public async Task AnIndexCreatedInPlaceOfOneDropped_DoesntTakeOnItsUsage()
        {
            using var target = new SqlConnection(ConnectionStringFor(Target));
            target.Open();
            Execute(target, @"CREATE TABLE dbo.Swap(id INT NOT NULL PRIMARY KEY, a INT, b INT); CREATE INDEX IX_Swap_a ON dbo.Swap(a);
CREATE TABLE dbo.Gone(id INT NOT NULL PRIMARY KEY, a INT, b INT); CREATE INDEX IX_Gone_a ON dbo.Gone(a);");
            try
            {
                // Usage collected before the database's first definitions: the indexes' own - kept
                var first = AddInstance();
                await ImportDefinitionsAsync(first, T0);
                var swap = IndexOf(first, "IX_Swap_a");
                var gone = IndexOf(first, "IX_Gone_a");
                var other = AddInstance();
                await ImportAsync(other, T0, Start0, [new Row(swap.ObjectID, swap.IndexID, 3)]);
                await ImportDefinitionsAsync(other, T0.AddHours(1));
                Assert.AreEqual(3L, UsageOf(other, swap), "No definitions before it to say the index wasn't there");

                var instanceID = AddInstance();
                await ImportDefinitionsAsync(instanceID, T0);
                await ImportAsync(instanceID, T0.AddHours(1), Start0, [new Row(swap.ObjectID, swap.IndexID, 7), new Row(gone.ObjectID, gone.IndexID, 9)]);

                // Swap: dropped and another created in its place between two definitions collections - stored with another name
                // Gone: dropped, and its definition removed by a collection, before another takes its place
                Execute(target, "DROP INDEX IX_Swap_a ON dbo.Swap; CREATE INDEX IX_Swap_b ON dbo.Swap(b); DROP INDEX IX_Gone_a ON dbo.Gone;");
                await ImportDefinitionsAsync(instanceID, T0.AddHours(2));
                Assert.AreEqual(swap, IndexOf(instanceID, "IX_Swap_b"), "The same id");
                Assert.IsNull(UsageOf(instanceID, swap), "The old index's reads aren't the new one's");
                Assert.AreEqual(9L, UsageOf(instanceID, gone), "Kept for its retention, as for any index gone");

                Execute(target, "CREATE INDEX IX_Gone_b ON dbo.Gone(b);");
                await ImportDefinitionsAsync(instanceID, T0.AddHours(3));
                Assert.AreEqual(gone, IndexOf(instanceID, "IX_Gone_b"), "The same id");
                Assert.IsNull(UsageOf(instanceID, gone), "First collected while the definitions said there was no such index");

                // The new index's counters, when next sent, are all its own
                await ImportAsync(instanceID, T0.AddHours(4), Start0, [new Row(swap.ObjectID, swap.IndexID, 2)]);
                Assert.AreEqual(2L, UsageOf(instanceID, swap));

                // A new index whose usage was first collected after the definitions were last current: its own - kept.
                // The one stored with the same name keeps its usage too.
                Execute(target, "CREATE INDEX IX_Swap_c ON dbo.Swap(a, b);");
                var swapC = (swap.ObjectID, IndexID: swap.IndexID + 1);
                await ImportAsync(instanceID, T0.AddHours(4).AddMinutes(30), Start0, [new Row(swap.ObjectID, swap.IndexID, 2), new Row(swapC.ObjectID, swapC.IndexID, 4)]);
                await ImportDefinitionsAsync(instanceID, T0.AddHours(5));
                Assert.AreEqual(swapC, IndexOf(instanceID, "IX_Swap_c"));
                Assert.AreEqual(4L, UsageOf(instanceID, swapC));
                Assert.AreEqual(2L, UsageOf(instanceID, swap));
            }
            finally
            {
                Execute(target, "DROP TABLE dbo.Swap; DROP TABLE dbo.Gone;");
            }
        }

        [TestMethod]
        public async Task AMemoryOptimizedTablesIndexes_AreNotUnused_AndShowNoUsage()
        {
            var instanceID = AddInstance();
            await using (var cn = new SqlConnection(ConnectionStringFor("master")))
            {
                await cn.OpenAsync();
                var definitions = await IndexDefinitionCollector.CollectAsync(cn, false, DatabaseNameFilter.Parse(Target), new IndexDefinitionLimits(), null, DateTime.UtcNow);
                Assert.IsTrue(definitions.Indexes.Columns.Contains("is_memory_optimized"));
                Assert.IsTrue(definitions.Indexes.Rows.Cast<DataRow>().All(r => (bool)r["is_memory_optimized"] == false), "Disk-based tables");
                await DBImporter.UpdateIndexDefinitionsAsync(definitions.Databases, definitions.Indexes, definitions.Columns, instanceID, T0, RepositoryConnectionString);
            }
            await ImportAsync(instanceID, T0, Start0, []);
            Assert.IsTrue(Report(instanceID, minDaysTracked: 0).Unused.Any(r => (string)r["IndexName"] == "IX_T2_a"), "Disk-based: unused");

            // LocalDB has no In-Memory OLTP: T2 marked memory-optimized as the collection would mark it
            using (var cn = new SqlConnection(RepositoryConnectionString))
            {
                cn.Open();
                Execute(cn, $"UPDATE dbo.IndexDefinitions SET is_memory_optimized = 1 WHERE InstanceID = {instanceID} AND ObjectName = 'T2'");
            }
            Assert.IsFalse(Report(instanceID, minDaysTracked: 0).Unused.Any(r => (string)r["IndexName"] == "IX_T2_a"), "The DMV doesn't count its reads");
            Assert.IsTrue(Report(instanceID, minDaysTracked: 0).Unused.Any(r => (string)r["IndexName"] == "IX_T1_b"), "The rest still listed");

            var databaseID = (int)Scalar("SELECT DatabaseID FROM dbo.Databases WHERE InstanceID=@InstanceID", instanceID)!;
            var t2 = IndexOf(instanceID, "IX_T2_a");
            Assert.IsTrue(TableIndexes(instanceID, databaseID, t2.ObjectID).All(r => r["Reads"] == DBNull.Value && r["Writes"] == DBNull.Value), "Not known, rather than 0");
        }

        [TestMethod]
        public async Task PurgeData_KeepsEverything_WhereTheRetentionIsZero()
        {
            var instanceID = AddInstance();
            // T0 is over a month ago: past the 30 days kept by default
            await ImportDefinitionsAsync(instanceID, T0);
            await ImportAsync(instanceID, T0, Start0, [new Row(1, 2, 10)]);
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            try
            {
                Execute(cn, "UPDATE dbo.DataRetention SET RetentionDays = 0 WHERE SchemaName = 'dbo' AND TableName IN ('IndexDefinitionDatabases', 'IndexUsageDatabases', 'MissingIndexStatsDaily')");
                Execute(cn, "EXEC dbo.PurgeData @Force = 1");
                Assert.AreEqual(1, Scalar("SELECT COUNT(*) FROM dbo.IndexUsageDatabases WHERE InstanceID=@InstanceID", instanceID), "Kept: 0 is keep everything");
                Assert.AreEqual(1, Scalar("SELECT COUNT(*) FROM dbo.IndexDefinitionDatabases WHERE InstanceID=@InstanceID", instanceID));
            }
            finally
            {
                Execute(cn, @"UPDATE dbo.DataRetention SET RetentionDays = 30 WHERE SchemaName = 'dbo' AND TableName IN ('IndexDefinitionDatabases', 'IndexUsageDatabases');
UPDATE dbo.DataRetention SET RetentionDays = 90 WHERE SchemaName = 'dbo' AND TableName = 'MissingIndexStatsDaily';");
            }
            Execute(cn, "EXEC dbo.PurgeData @Force = 1");
            Assert.AreEqual(0, Scalar("SELECT COUNT(*) FROM dbo.IndexUsageDatabases WHERE InstanceID=@InstanceID", instanceID), "30 days: removed");
            Assert.AreEqual(0, Scalar("SELECT COUNT(*) FROM dbo.IndexDefinitionDatabases WHERE InstanceID=@InstanceID", instanceID));
        }

        [TestMethod]
        public async Task TableSize_FallsBackToIndexSizes_WhereTheTableSizeCollectionHasntGotTheDatabase()
        {
            var instanceID = AddInstance();
            await ImportDefinitionsAsync(instanceID);
            var databaseID = (int)Scalar("SELECT DatabaseID FROM dbo.Databases WHERE InstanceID=@InstanceID", instanceID)!;

            var fromIndexes = Proc("dbo.TableSize_Get", [instanceID], ("DatabaseID", DBNull.Value)).Tables[0].Rows.Cast<DataRow>().ToDictionary(r => (string)r["ObjectName"]);
            CollectionAssert.AreEquivalent(new[] { "T1", "T2" }, fromIndexes.Keys.ToList());
            Assert.IsTrue(fromIndexes.Values.All(r => (string)r["Source"] == "Index definitions"));
            Assert.AreEqual(4, fromIndexes["T1"]["Indexes"], "The primary key and three indexes");
            Assert.AreEqual(2, fromIndexes["T2"]["Indexes"]);
            var clusteredKB = Convert.ToInt64(Scalar("SELECT used_pages * 8 FROM dbo.IndexDefinitions WHERE InstanceID=@InstanceID AND ObjectName='T1' AND index_id=1", instanceID));
            var allKB = Convert.ToInt64(Scalar("SELECT SUM(used_pages) * 8 FROM dbo.IndexDefinitions WHERE InstanceID=@InstanceID AND ObjectName='T1'", instanceID));
            Assert.AreEqual(clusteredKB, Convert.ToInt64(fromIndexes["T1"]["Data_KB"]), "Data: the clustered index");
            Assert.AreEqual(allKB - clusteredKB, Convert.ToInt64(fromIndexes["T1"]["Index_KB"]), "Index: the others");
            Assert.AreEqual(DBNull.Value, fromIndexes["T1"]["Avg_KB_Per_Day"], "Current only - no growth");

            // The TableSize collection has the database: its tables, not the index sizes
            using (var cn = new SqlConnection(RepositoryConnectionString))
            {
                cn.Open();
                Execute(cn, $@"DECLARE @ObjectID BIGINT = (SELECT ObjectID FROM dbo.DBObjects WHERE DatabaseID = {databaseID} AND ObjectName = 'T1' AND SchemaName = 'dbo' AND ObjectType = 'U');
IF @ObjectID IS NULL
BEGIN
    INSERT INTO dbo.DBObjects(DatabaseID, ObjectType, object_id, SchemaName, ObjectName, IsActive)
    SELECT {databaseID}, 'U', object_id, SchemaName, ObjectName, 1 FROM dbo.IndexDefinitions WHERE InstanceID = {instanceID} AND ObjectName = 'T1' AND index_id = 1;
    SET @ObjectID = SCOPE_IDENTITY();
END
INSERT INTO dbo.TableSize(InstanceID, DatabaseID, ObjectID, SnapshotDate, row_count, reserved_pages, used_pages, data_pages)
VALUES({instanceID}, {databaseID}, @ObjectID, DATEADD(d, -2, SYSUTCDATETIME()), 40, 100, 90, 80),
      ({instanceID}, {databaseID}, @ObjectID, SYSUTCDATETIME(), 42, 110, 100, 85);");
            }
            var fromTableSize = Proc("dbo.TableSize_Get", [instanceID], ("DatabaseID", DBNull.Value)).Tables[0].Rows.Cast<DataRow>().ToList();
            Assert.AreEqual(1, fromTableSize.Count, "T2 is under the collection's threshold: not from the index sizes either");
            Assert.AreEqual("Table Size", fromTableSize[0]["Source"]);
            Assert.AreEqual(42L, fromTableSize[0]["Rows"]);
            Assert.AreEqual(4, fromTableSize[0]["Indexes"], "Indexes from the IndexDefinitions collection all the same");
            Assert.AreNotEqual(DBNull.Value, fromTableSize[0]["Avg_Rows_Per_Day"]);

            // The table's history with two snapshots in the same second: no rate for the later, rather than a divide by zero
            var dbObjectID = Convert.ToInt64(Scalar($"SELECT ObjectID FROM dbo.DBObjects WHERE DatabaseID = {databaseID} AND ObjectName = 'T1' AND SchemaName = 'dbo' AND ObjectType = 'U'", instanceID));
            using (var cn = new SqlConnection(RepositoryConnectionString))
            {
                cn.Open();
                Execute(cn, $@"DECLARE @Second DATETIME2 = DATEADD(d, -1, CAST(CAST(SYSUTCDATETIME() AS DATE) AS DATETIME2));
INSERT INTO dbo.TableSize(InstanceID, DatabaseID, ObjectID, SnapshotDate, row_count, reserved_pages, used_pages, data_pages)
VALUES({instanceID}, {databaseID}, {dbObjectID}, DATEADD(ms, 100, @Second), 41, 105, 95, 82),
      ({instanceID}, {databaseID}, {dbObjectID}, DATEADD(ms, 600, @Second), 41, 105, 95, 82);");
                using var cmd = new SqlCommand("dbo.TableSizeHistory_Get", cn) { CommandType = CommandType.StoredProcedure };
                cmd.Parameters.AddWithValue("ObjectID", dbObjectID);
                using var da = new SqlDataAdapter(cmd);
                var ds = new DataSet();
                da.Fill(ds);
                var history = ds.Tables[0].Rows.Cast<DataRow>().ToList();
                Assert.AreEqual(4, history.Count);
                Assert.AreEqual(DBNull.Value, history[1]["Rows_Per_Hour"], "Under a second after the one before");
                Assert.AreEqual(DBNull.Value, history[1]["KB_Per_Hour"]);
                Assert.AreNotEqual(DBNull.Value, history[0]["Rows_Per_Hour"]);
            }
        }

        [TestMethod]
        public async Task TableIndexes_ListsTheTablesIndexes_WithTheirUsage()
        {
            var instanceID = AddInstance();
            await ImportDefinitionsAsync(instanceID);
            var databaseID = (int)Scalar("SELECT DatabaseID FROM dbo.Databases WHERE InstanceID=@InstanceID", instanceID)!;
            var objectID = (int)Scalar("SELECT object_id FROM dbo.IndexDefinitions WHERE InstanceID=@InstanceID AND IndexName='IX_T2_a'", instanceID)!;
            var indexID = (int)Scalar("SELECT index_id FROM dbo.IndexDefinitions WHERE InstanceID=@InstanceID AND IndexName='IX_T2_a'", instanceID)!;

            var notCollected = TableIndexes(instanceID, databaseID, objectID);
            Assert.AreEqual(2, notCollected.Count);
            Assert.IsTrue(notCollected.All(r => r["Reads"] == DBNull.Value), "Usage isn't collected");

            await ImportAsync(instanceID, T0, Start0, [new Row(objectID, indexID, 5, Updates: 2)]);
            var indexes = TableIndexes(instanceID, databaseID, objectID).ToDictionary(r => (string)r["IndexType"]);
            Assert.AreEqual("Primary key", indexes["Clustered"]["IndexConstraint"]);
            Assert.AreEqual(0L, indexes["Clustered"]["Reads"]);
            Assert.AreEqual("IX_T2_a", indexes["Nonclustered"]["IndexName"]);
            Assert.AreEqual(5L, indexes["Nonclustered"]["Reads"]);
            Assert.AreEqual(2L, indexes["Nonclustered"]["Writes"]);

            // The table's history: its indexes second
            using (var cn = new SqlConnection(RepositoryConnectionString))
            {
                cn.Open();
                Execute(cn, $"INSERT INTO dbo.DBObjects(DatabaseID, ObjectType, object_id, SchemaName, ObjectName, IsActive) VALUES({databaseID}, 'U', {objectID}, 'dbo', 'T2', 1)");
            }
            var dbObjectID = Convert.ToInt32(Scalar($"SELECT ObjectID FROM dbo.DBObjects WHERE DatabaseID = {databaseID} AND ObjectName = 'T2'", instanceID));
            using (var cn = new SqlConnection(RepositoryConnectionString))
            {
                cn.Open();
                using var cmd = new SqlCommand("dbo.TableSizeHistory_Get", cn) { CommandType = CommandType.StoredProcedure };
                cmd.Parameters.AddWithValue("ObjectID", dbObjectID);
                using var da = new SqlDataAdapter(cmd);
                var ds = new DataSet();
                da.Fill(ds);
                Assert.AreEqual(2, ds.Tables.Count);
                Assert.AreEqual(0, ds.Tables[0].Rows.Count, "No TableSize history");
                Assert.AreEqual(2, ds.Tables[1].Rows.Count, "The indexes");
            }
        }

        [TestMethod]
        public void DBSpace_LinksADatabaseToItsTables_AtEachLevel()
        {
            var instanceID = AddInstance();
            var other = AddInstance();
            var databaseID = (int)Scalar("SELECT DatabaseID FROM dbo.Databases WHERE InstanceID=@InstanceID", instanceID)!;
            using (var cn = new SqlConnection(RepositoryConnectionString))
            {
                cn.Open();
                Execute(cn, $@"INSERT INTO dbo.DBFiles(InstanceID, DatabaseID, file_id, data_space_id, name, filegroup_name, physical_name, type, size, space_used, is_read_only, is_percent_growth, growth, max_size, IsActive)
SELECT InstanceID, DatabaseID, 1, 1, 'data', 'PRIMARY', 'x.mdf', 0, 1280, 640, 0, 0, 8192, -1, 1 FROM dbo.Databases WHERE InstanceID IN ({instanceID}, {other})");
            }

            var databases = Proc("dbo.DBSpace_Get", [instanceID]).Tables[0];
            Assert.AreEqual(databaseID, databases.Rows[0]["DatabaseID"], "A single instance: the database level");
            Assert.AreEqual("View", databases.Rows[0]["Tables"]);

            var instances = Proc("dbo.DBSpace_Get", [instanceID, other]).Tables[0];
            Assert.IsTrue(instances.Rows.Cast<DataRow>().All(r => r["Tables"] == DBNull.Value), "The instance level");

            var files = Proc("dbo.DBSpace_Get", [instanceID], ("DatabaseID", databaseID)).Tables[0];
            Assert.AreEqual("data", files.Rows[0]["Grp"]);
            Assert.AreEqual(DBNull.Value, files.Rows[0]["Tables"], "The file level");
        }

        private static async Task ImportDefinitionsAsync(int instanceID, DateTime? snapshot = null)
        {
            await using var cn = new SqlConnection(ConnectionStringFor("master"));
            await cn.OpenAsync();
            var definitions = await IndexDefinitionCollector.CollectAsync(cn, false, DatabaseNameFilter.Parse(Target), new IndexDefinitionLimits(), null, DateTime.UtcNow);
            await DBImporter.UpdateIndexDefinitionsAsync(definitions.Databases, definitions.Indexes, definitions.Columns, instanceID, snapshot ?? T0, RepositoryConnectionString);
        }

        private static (int ObjectID, int IndexID) IndexOf(int instanceID, string indexName) =>
            ((int)Scalar($"SELECT object_id FROM dbo.IndexDefinitions WHERE InstanceID=@InstanceID AND IndexName='{indexName}'", instanceID)!,
             (int)Scalar($"SELECT index_id FROM dbo.IndexDefinitions WHERE InstanceID=@InstanceID AND IndexName='{indexName}'", instanceID)!);

        private static object? UsageOf(int instanceID, (int ObjectID, int IndexID) index) =>
            Scalar($"SELECT TotalSeeks FROM dbo.IndexUsageStats WHERE InstanceID=@InstanceID AND object_id={index.ObjectID} AND index_id={index.IndexID}", instanceID);

        private static List<DataRow> TableIndexes(int instanceID, int databaseID, int objectID)
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            using var cmd = new SqlCommand("dbo.TableIndexes_Get", cn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("InstanceID", instanceID);
            cmd.Parameters.AddWithValue("DatabaseID", databaseID);
            cmd.Parameters.AddWithValue("object_id", objectID);
            using var da = new SqlDataAdapter(cmd);
            var ds = new DataSet();
            da.Fill(ds);
            return ds.Tables[0].Rows.Cast<DataRow>().ToList();
        }

        /// <summary>A report proc for these instances, with any other parameters</summary>
        private static DataSet Proc(string name, int[] instanceIDs, params (string Name, object Value)[] parameters)
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            using var cmd = new SqlCommand(name, cn) { CommandType = CommandType.StoredProcedure };
            var ids = new DataTable();
            ids.Columns.Add("ID", typeof(int));
            foreach (var id in instanceIDs) ids.Rows.Add(id);
            cmd.Parameters.Add(new SqlParameter("InstanceIDs", SqlDbType.Structured) { TypeName = "dbo.IDs", Value = ids });
            foreach (var (paramName, value) in parameters) cmd.Parameters.AddWithValue(paramName, value);
            using var da = new SqlDataAdapter(cmd);
            var ds = new DataSet();
            da.Fill(ds);
            return ds;
        }

        private static (List<DataRow> Unused, List<DataRow> Databases) Report(int instanceID, int minDaysTracked, bool includeRarelyUsed = false, bool includeUnique = false) =>
            Report([instanceID], minDaysTracked, includeRarelyUsed, includeUnique);

        private static (List<DataRow> Unused, List<DataRow> Databases) Report(int[] instanceIDs, int minDaysTracked, bool includeRarelyUsed = false, bool includeUnique = false)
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
            cmd.Parameters.AddWithValue("IncludeUnique", includeUnique);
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
