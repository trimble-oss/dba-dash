using DBADash;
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
    /// The IndexDefinitions collection against the server itself - two databases made with known duplicate indexes - its
    /// import, and the Duplicate Indexes report.  Same server as <see cref="MessageAuthorizationSqlTests"/>: the
    /// <see cref="MessageAuthorizationSqlTests.ServerEnvironmentVariable"/> connection string, or LocalDB.  The databases are
    /// dropped afterwards.
    /// </summary>
    [TestClass]
    [TestCategory("SqlServer")]
    public class IndexDefinitionSqlTests
    {
        private static readonly string? ServerConnectionString = Environment.GetEnvironmentVariable(MessageAuthorizationSqlTests.ServerEnvironmentVariable) is { Length: > 0 } cs ? cs : null;
        private static readonly string Prefix = "DBADashIndexDefTarget_" + Guid.NewGuid().ToString("N");
        private static readonly string Repository = "DBADashIndexDefTest_" + Guid.NewGuid().ToString("N");
        private static readonly string Target = Prefix + "_1";
        private static readonly string Target2 = Prefix + "_2";
        private static string RepositoryConnectionString => ConnectionStringFor(Repository);
        private static readonly DateTime T0 = new(2026, 11, 2, 9, 0, 0, DateTimeKind.Utc);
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
        /// T1: an exact duplicate.  T2: an index covered by a wider one, and a filtered one that isn't.  T3: a unique index
        /// covered by a wider one that isn't unique.  T4: a nonclustered index keyed as the clustered index.  T5: two sharing
        /// only a leading column.  T6: covered thanks to the clustered key every nonclustered index carries.  T7: the same
        /// index but for an included clustered key column - each covers the other, so an exact duplicate, shown once.
        /// </summary>
        private const string TargetSchema = @"
CREATE TABLE dbo.T1(id INT NOT NULL PRIMARY KEY, a INT, b INT, c INT);
CREATE INDEX IX_T1_a ON dbo.T1(a);
CREATE INDEX IX_T1_a2 ON dbo.T1(a);
CREATE TABLE dbo.T2(id INT NOT NULL PRIMARY KEY, a INT, b INT, c INT);
CREATE INDEX IX_T2_a ON dbo.T2(a) INCLUDE(c);
CREATE INDEX IX_T2_ab ON dbo.T2(a, b) INCLUDE(c);
CREATE INDEX IX_T2_a_filtered ON dbo.T2(a) WHERE c > 0;
CREATE TABLE dbo.T3(id INT NOT NULL PRIMARY KEY, a INT, b INT);
CREATE UNIQUE INDEX UX_T3_a ON dbo.T3(a);
CREATE INDEX IX_T3_ab ON dbo.T3(a, b);
CREATE TABLE dbo.T4(a INT NOT NULL, b INT);
CREATE CLUSTERED INDEX CX_T4 ON dbo.T4(a);
CREATE INDEX IX_T4_a ON dbo.T4(a);
CREATE TABLE dbo.T5(id INT NOT NULL PRIMARY KEY, a INT, b INT, c INT);
CREATE INDEX IX_T5_ab ON dbo.T5(a, b);
CREATE INDEX IX_T5_ac ON dbo.T5(a, c);
CREATE TABLE dbo.T6(id INT NOT NULL PRIMARY KEY, a INT, b INT);
CREATE INDEX IX_T6_a ON dbo.T6(a) INCLUDE(id);
CREATE INDEX IX_T6_ab ON dbo.T6(a, b);
CREATE TABLE dbo.T7(id INT NOT NULL PRIMARY KEY, a INT);
CREATE INDEX IX_T7_a_id ON dbo.T7(a) INCLUDE(id);
CREATE INDEX IX_T7_a ON dbo.T7(a);";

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
                Execute(master, $"CREATE DATABASE [{Target}]; CREATE DATABASE [{Target2}];");
            }
            using (var target = new SqlConnection(ConnectionStringFor(Target)))
            {
                target.Open();
                Execute(target, TargetSchema);
            }
            using (var target2 = new SqlConnection(ConnectionStringFor(Target2)))
            {
                target2.Open();
                Execute(target2, "CREATE TABLE dbo.Only(id INT NOT NULL PRIMARY KEY, a INT); CREATE INDEX IX_Only_a ON dbo.Only(a);");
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
                foreach (var db in new[] { Repository, Target, Target2 })
                {
                    Execute(master, $"IF DB_ID('{db}') IS NOT NULL BEGIN ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]; END");
                }
            }
            catch (SqlException)
            {
                // The server wasn't available - nothing to clean up
            }
        }

        private static async Task<IndexDefinitionCollector.Result> CollectAsync(string filter, IReadOnlyDictionary<string, IndexDefinitionsSent>? previous = null,
            IndexDefinitionLimits? limits = null, DateTime? now = null)
        {
            Assert.IsTrue(available);
            await using var cn = new SqlConnection(ConnectionStringFor("master"));
            await cn.OpenAsync();
            return await IndexDefinitionCollector.CollectAsync(cn, false, DatabaseNameFilter.Parse(filter), limits ?? new IndexDefinitionLimits(), previous, now ?? DateTime.UtcNow);
        }

        private static Task ImportAsync(int instanceID, DateTime snapshotDate, IndexDefinitionCollector.Result result) =>
            DBImporter.UpdateIndexDefinitionsAsync(result.Databases, result.Indexes, result.Columns, instanceID, snapshotDate, RepositoryConnectionString);

        private static int AddInstance()
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            var name = Guid.NewGuid().ToString("N");
            using var cmd = new SqlCommand("INSERT INTO dbo.Instances(Instance,ConnectionID,EngineEdition,IsActive,UTCOffset) OUTPUT INSERTED.InstanceID VALUES(@Name,@Name,3,1,0)", cn);
            cmd.Parameters.AddWithValue("Name", name);
            var instanceID = (int)cmd.ExecuteScalar()!;
            var id = 5;
            foreach (var db in new[] { Target, Target2 })
            {
                using var add = new SqlCommand(@"INSERT INTO dbo.Databases(InstanceID,name,database_id,create_date,compatibility_level,is_auto_close_on,is_master_key_encrypted_by_server,is_published,is_subscribed,is_merge_published,is_distributor,is_sync_with_backup,is_broker_enabled,is_date_correlation_on,IsActive,state,is_in_standby,recovery_model)
VALUES(@InstanceID,@Name,@ID,GETUTCDATE(),150,0,0,0,0,0,0,0,0,0,1,0,0,1)", cn);
                add.Parameters.AddWithValue("InstanceID", instanceID);
                add.Parameters.AddWithValue("Name", db);
                add.Parameters.AddWithValue("ID", id++);
                add.ExecuteNonQuery();
            }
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

        private static (List<DataRow> Duplicates, List<DataRow> Databases) Report(int instanceID, bool includeOverlapping = false)
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            using var cmd = new SqlCommand("dbo.DuplicateIndexes_Get", cn) { CommandType = CommandType.StoredProcedure };
            var ids = new DataTable();
            ids.Columns.Add("ID", typeof(int));
            ids.Rows.Add(instanceID);
            cmd.Parameters.Add(new SqlParameter("InstanceIDs", SqlDbType.Structured) { TypeName = "dbo.IDs", Value = ids });
            cmd.Parameters.AddWithValue("IncludeOverlapping", includeOverlapping);
            using var da = new SqlDataAdapter(cmd);
            var ds = new DataSet();
            da.Fill(ds);
            return (ds.Tables[0].Rows.Cast<DataRow>().ToList(), ds.Tables[1].Rows.Cast<DataRow>().ToList());
        }

        private static Dictionary<string, string> Kinds(List<DataRow> rows) =>
            rows.ToDictionary(r => $"{r["IndexName"]}>{r["OtherIndexName"]}", r => (string)r["Kind"]);

        private static IndexDefinitionStatus StatusOf(IndexDefinitionCollector.Result result, string database) =>
            (IndexDefinitionStatus)(byte)result.Databases.Rows.Cast<DataRow>().Single(r => (string)r[IndexDefinitionTables.DatabaseNameColumn] == database)["status"];

        [TestMethod]
        public async Task Collection_ReadsTheIndexes_AndSkipsWhatHasntChanged()
        {
            var first = await CollectAsync(Target);
            Assert.AreEqual(IndexDefinitionStatus.Collected, StatusOf(first, Target));
            Assert.AreEqual(0, first.NotVisited);
            var names = first.Indexes.Rows.Cast<DataRow>().Select(r => r["index_name"] as string).ToList();
            CollectionAssert.Contains(names, "IX_T1_a2");
            Assert.AreEqual(Target, first.Indexes.Rows[0][IndexDefinitionTables.DatabaseNameColumn], "The database's name is the first column - the type's order");
            Assert.AreEqual(0, first.Indexes.Columns.IndexOf(IndexDefinitionTables.DatabaseNameColumn));

            var second = await CollectAsync(Target, first.Sent);
            Assert.AreEqual(IndexDefinitionStatus.Unchanged, StatusOf(second, Target));
            Assert.AreEqual(0, second.Indexes.Rows.Count, "Unchanged: only the status is sent");

            var limited = await CollectAsync(Target, limits: new IndexDefinitionLimits { MaxIndexesPerDatabase = 3 });
            Assert.AreEqual(IndexDefinitionStatus.TooManyIndexes, StatusOf(limited, Target));
            Assert.AreEqual(0, limited.Indexes.Rows.Count);
        }

        [TestMethod]
        public async Task Collection_VisitsTheLeastRecentlyVisitedFirst_WithinMaxDatabases()
        {
            var now = DateTime.UtcNow;
            var previous = new Dictionary<string, IndexDefinitionsSent>
            {
                [Target] = new(null, null, now.AddMinutes(-1)),
                [Target2] = new(null, null, now.AddDays(-1))
            };
            var result = await CollectAsync(Prefix + "*", previous, new IndexDefinitionLimits { MaxDatabases = 1 }, now);
            Assert.AreEqual(Target2, result.Databases.Rows.Cast<DataRow>().Single()[IndexDefinitionTables.DatabaseNameColumn]);
            Assert.AreEqual(1, result.NotVisited);
            Assert.AreEqual(now.AddMinutes(-1), result.Sent[Target].CheckedUtc, "Not visited - its turn is next");
            Assert.AreEqual(now, result.Sent[Target2].CheckedUtc);
        }

        [TestMethod]
        public async Task Report_FindsEachKindOfDuplicate()
        {
            var instanceID = AddInstance();
            await ImportAsync(instanceID, T0, await CollectAsync(Prefix + "*"));

            var (duplicates, databases) = Report(instanceID);
            var kinds = Kinds(duplicates);
            Assert.AreEqual("Exact duplicate", kinds["IX_T1_a2>IX_T1_a"], "The later one goes");
            Assert.IsFalse(kinds.ContainsKey("IX_T1_a>IX_T1_a2"), "Shown once");
            Assert.AreEqual("Covered by a wider index", kinds["IX_T2_a>IX_T2_ab"]);
            Assert.IsFalse(kinds.Keys.Any(k => k.Contains("filtered")), "A filtered index isn't covered by an unfiltered one");
            Assert.AreEqual("Covered, but unique", kinds["UX_T3_a>IX_T3_ab"]);
            Assert.AreEqual("Same keys as clustered", kinds["IX_T4_a>CX_T4"]);
            Assert.AreEqual("Covered by a wider index", kinds["IX_T6_a>IX_T6_ab"], "The clustered key is carried by every nonclustered index");
            Assert.IsFalse(kinds.Keys.Any(k => k.Contains("T5")), "Overlapping only on request");
            Assert.AreEqual("Exact duplicate", kinds["IX_T7_a>IX_T7_a_id"], "An included clustered key column is held anyway - the later one goes");
            Assert.IsFalse(kinds.ContainsKey("IX_T7_a_id>IX_T7_a"), "Not each covered by the other, both to drop");
            Assert.AreEqual(6, duplicates.Count, string.Join(", ", kinds.Keys));

            var dropT1 = duplicates.Single(r => (string)r["IndexName"] == "IX_T1_a2")["DropScript"] as string;
            StringAssert.Contains(dropT1, "DROP INDEX [IX_T1_a2] ON [dbo].[T1];");
            Assert.AreEqual(DBNull.Value, duplicates.Single(r => (string)r["IndexName"] == "UX_T3_a")["DropScript"], "It enforces uniqueness");
            Assert.AreEqual(2, databases.Count);

            var overlapping = Kinds(Report(instanceID, includeOverlapping: true).Duplicates);
            Assert.AreEqual("Same leading key column", overlapping["IX_T5_ab>IX_T5_ac"]);
            Assert.IsFalse(overlapping.ContainsKey("IX_T5_ac>IX_T5_ab"), "Once a pair");
            Assert.AreEqual("Same leading key column", overlapping["IX_T2_a>IX_T2_a_filtered"], "Filtered differently, so only overlapping");
            Assert.IsFalse(overlapping.ContainsKey("IX_T3_ab>UX_T3_a"), "Related another way already");
        }

        [TestMethod]
        public async Task Report_HasNoDropScriptForADuplicateAQueryNamesInAHint()
        {
            var instanceID = AddInstance();
            await ImportAsync(instanceID, T0, await CollectAsync(Prefix + "*"));
            var databaseID = (int)Scalar($"SELECT DatabaseID FROM dbo.Databases WHERE InstanceID=@InstanceID AND name = N'{Target}'", instanceID)!;

            // Captured plans: one reading IX_T1_a2 by a seek, one naming it in an INDEX hint; IX_T2_a only read
            using (var cn = new SqlConnection(RepositoryConnectionString))
            {
                cn.Open();
                Execute(cn, $@"INSERT INTO dbo.PlanIndexes(InstanceID, DatabaseID, SchemaName, TableName, IndexName, FirstSeen)
VALUES({instanceID}, {databaseID}, N'dbo', N'T1', N'IX_T1_a2', SYSUTCDATETIME()), ({instanceID}, {databaseID}, N'dbo', N'T2', N'IX_T2_a', SYSUTCDATETIME());
INSERT INTO dbo.QueryStatsPlanIndexes(InstanceID, PlanIndexID, StatementID, query_plan_hash, IsSeek, IsScan, IsLookup, ForcedIndex, ForceSeek, ForceScan)
SELECT InstanceID, PlanIndexID, S.StatementID, 0x01, 1, 0, 0, S.Forced, 0, 0
FROM dbo.PlanIndexes
CROSS JOIN (VALUES(-1, 0), (-2, 1)) S(StatementID, Forced)
WHERE InstanceID = {instanceID} AND (IndexName = N'IX_T1_a2' OR S.Forced = 0);");
            }

            var (duplicates, _) = Report(instanceID);
            var hinted = duplicates.Single(r => (string)r["IndexName"] == "IX_T1_a2");
            Assert.AreEqual(DBNull.Value, hinted["DropScript"], "Dropping it would fail the hinted query");
            Assert.AreEqual(2, hinted["PlanQueries"]);
            Assert.AreEqual(1, hinted["HintedQueries"]);
            StringAssert.Contains((string)hinted["Advice"], "1 captured query names it in a hint");
            var onlyRead = duplicates.Single(r => (string)r["IndexName"] == "IX_T2_a");
            StringAssert.Contains((string)onlyRead["DropScript"], "DROP INDEX [IX_T2_a]", "Read by a query, but not hinted: its plan can change");
            Assert.AreEqual(1, onlyRead["PlanQueries"]);
            Assert.AreEqual(DBNull.Value, onlyRead["HintedQueries"]);
        }

        [TestMethod]
        public async Task Import_RewritesOnlyWhatChanged()
        {
            var instanceID = AddInstance();
            var first = await CollectAsync(Target);
            await ImportAsync(instanceID, T0, first);
            Assert.AreEqual("[a], [b]", Scalar("SELECT KeyColumns FROM dbo.IndexDefinitions WHERE InstanceID=@InstanceID AND IndexName='IX_T2_ab'", instanceID));
            Assert.AreEqual("[c]", Scalar("SELECT IncludedColumns FROM dbo.IndexDefinitions WHERE InstanceID=@InstanceID AND IndexName='IX_T2_ab'", instanceID));

            // Unchanged: the database's state moves on, the indexes stay
            await ImportAsync(instanceID, T0.AddDays(1), await CollectAsync(Target, first.Sent));
            Assert.AreEqual(T0.AddDays(1), Scalar("SELECT CollectedDate FROM dbo.IndexDefinitionDatabases WHERE InstanceID=@InstanceID", instanceID));
            Assert.AreEqual(T0, Scalar("SELECT ChangedDate FROM dbo.IndexDefinitionDatabases WHERE InstanceID=@InstanceID", instanceID));

            // An index dropped and another created: rewritten
            using (var target = new SqlConnection(ConnectionStringFor(Target)))
            {
                target.Open();
                Execute(target, "DROP INDEX IX_T5_ac ON dbo.T5; CREATE INDEX IX_T5_new ON dbo.T5(c) INCLUDE(b);");
            }
            try
            {
                await ImportAsync(instanceID, T0.AddDays(2), await CollectAsync(Target, first.Sent));
                Assert.AreEqual(0, Scalar("SELECT COUNT(*) FROM dbo.IndexDefinitions WHERE InstanceID=@InstanceID AND IndexName='IX_T5_ac'", instanceID));
                Assert.AreEqual(T0.AddDays(2), Scalar("SELECT FirstSeen FROM dbo.IndexDefinitions WHERE InstanceID=@InstanceID AND IndexName='IX_T5_new'", instanceID));
                Assert.AreEqual(T0, Scalar("SELECT FirstSeen FROM dbo.IndexDefinitions WHERE InstanceID=@InstanceID AND IndexName='IX_T5_ab'", instanceID));
                Assert.AreEqual(T0.AddDays(2), Scalar("SELECT ChangedDate FROM dbo.IndexDefinitionDatabases WHERE InstanceID=@InstanceID", instanceID));
                Assert.AreEqual(0, Scalar(@"SELECT COUNT(*) FROM dbo.IndexDefinitionColumns C WHERE C.InstanceID=@InstanceID
AND NOT EXISTS(SELECT 1 FROM dbo.IndexDefinitions I WHERE I.InstanceID=C.InstanceID AND I.DatabaseID=C.DatabaseID AND I.object_id=C.object_id AND I.index_id=C.index_id)", instanceID));

                // An older visit is ignored
                await ImportAsync(instanceID, T0.AddDays(1).AddHours(1), first);
                Assert.AreEqual(0, Scalar("SELECT COUNT(*) FROM dbo.IndexDefinitions WHERE InstanceID=@InstanceID AND IndexName='IX_T5_ac'", instanceID));
            }
            finally
            {
                using var target = new SqlConnection(ConnectionStringFor(Target));
                target.Open();
                Execute(target, "DROP INDEX IX_T5_new ON dbo.T5; CREATE INDEX IX_T5_ac ON dbo.T5(a, c);");
            }
        }

        [TestMethod]
        public async Task Deletes_RemoveDatabasesNoLongerVisited()
        {
            var instanceID = AddInstance();
            await ImportAsync(instanceID, T0, await CollectAsync(Prefix + "*"));
            // Target visited again recently; Target2 not since T0
            using (var cn = new SqlConnection(RepositoryConnectionString))
            {
                cn.Open();
                Execute(cn, $"UPDATE S SET SnapshotDate = SYSUTCDATETIME() FROM dbo.IndexDefinitionDatabases S JOIN dbo.Databases D ON D.DatabaseID = S.DatabaseID WHERE S.InstanceID = {instanceID} AND D.name = '{Target}'");
                Execute(cn, "EXEC dbo.IndexDefinitions_Del @DaysToKeep = 7");
            }
            Assert.AreEqual(1, Scalar("SELECT COUNT(*) FROM dbo.IndexDefinitionDatabases WHERE InstanceID=@InstanceID", instanceID));
            Assert.AreEqual(1, Scalar("SELECT COUNT(DISTINCT DatabaseID) FROM dbo.IndexDefinitions WHERE InstanceID=@InstanceID", instanceID));

            using (var cn = new SqlConnection(RepositoryConnectionString))
            {
                cn.Open();
                Execute(cn, $"UPDATE dbo.Instances SET IsActive = 0 WHERE InstanceID = {instanceID}; EXEC dbo.Instance_Del @InstanceID = {instanceID}, @HardDelete = 1");
            }
            Assert.AreEqual(0, Scalar("SELECT COUNT(*) FROM dbo.IndexDefinitionColumns WHERE InstanceID=@InstanceID", instanceID));
            Assert.AreEqual(0, Scalar("SELECT COUNT(*) FROM dbo.IndexDefinitionDatabases WHERE InstanceID=@InstanceID", instanceID));
        }

        private static void Execute(SqlConnection cn, string sql)
        {
            using var cmd = new SqlCommand(sql, cn) { CommandTimeout = 120 };
            cmd.ExecuteNonQuery();
        }
    }
}
