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
    /// The Index Findings report - dbo.IndexFindings_Get, with what it reads from the Missing, Duplicate and Unused Indexes
    /// reports and its own rules on the index definitions - from the collections of a database made with known problems.
    /// Same server as <see cref="MessageAuthorizationSqlTests"/>: the <see cref="MessageAuthorizationSqlTests.ServerEnvironmentVariable"/>
    /// connection string, or LocalDB.  The databases are dropped afterwards.
    /// </summary>
    [TestClass]
    [TestCategory("SqlServer")]
    public class IndexFindingsSqlTests
    {
        private static readonly string? ServerConnectionString = Environment.GetEnvironmentVariable(MessageAuthorizationSqlTests.ServerEnvironmentVariable) is { Length: > 0 } cs ? cs : null;
        private static readonly string Target = "DBADashIndexFindingsTarget_" + Guid.NewGuid().ToString("N");
        private static readonly string Repository = "DBADashIndexFindingsTest_" + Guid.NewGuid().ToString("N");
        private static string RepositoryConnectionString => ConnectionStringFor(Repository);
        /// <summary>Recent, for the missing index report's last 7 days.  An instance at UTC, so local times are UTC.</summary>
        private static readonly DateTime Now = new DateTime(DateTime.UtcNow.Ticks - DateTime.UtcNow.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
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
        /// T1: IX_T1_a read and written, IX_T1_a_copy its duplicate only written, IX_T1_wide six keys, IX_T1_ff a fill
        /// factor of 50, IX_T1_dis disabled, IX_T1_hyp hypothetical.  Heap: a heap.  Dead: its clustered index disabled.
        /// NCPK: a heap with a nonclustered primary key.  Wide: clustered on an int, a GUID and a varchar(20) - up to 40
        /// bytes - not unique.  Narrow: clustered on two GUIDs, 32 bytes - not wide.
        /// </summary>
        private const string TargetSchema = @"
CREATE TABLE dbo.T1(id INT NOT NULL PRIMARY KEY, a INT, b INT, c INT, d INT, e INT, f INT);
CREATE INDEX IX_T1_a ON dbo.T1(a);
CREATE INDEX IX_T1_a_copy ON dbo.T1(a);
CREATE INDEX IX_T1_wide ON dbo.T1(b, c, d, e, f, a);
CREATE INDEX IX_T1_ff ON dbo.T1(c) WITH (FILLFACTOR = 50);
CREATE INDEX IX_T1_dis ON dbo.T1(d);
ALTER INDEX IX_T1_dis ON dbo.T1 DISABLE;
CREATE INDEX IX_T1_hyp ON dbo.T1(e) WITH STATISTICS_ONLY = -1;
CREATE TABLE dbo.Heap(id INT, a INT);
INSERT INTO dbo.Heap(id, a) VALUES(1, 1);
CREATE TABLE dbo.Dead(id INT NOT NULL CONSTRAINT PK_Dead PRIMARY KEY CLUSTERED);
ALTER INDEX PK_Dead ON dbo.Dead DISABLE;
CREATE TABLE dbo.NCPK(id INT NOT NULL CONSTRAINT PK_NCPK PRIMARY KEY NONCLUSTERED, a INT);
CREATE TABLE dbo.Wide(a INT NOT NULL, b UNIQUEIDENTIFIER NOT NULL, c VARCHAR(20) NOT NULL, e INT);
CREATE CLUSTERED INDEX CX_Wide ON dbo.Wide(a, b, c);
CREATE INDEX IX_Wide_e ON dbo.Wide(e);
CREATE TABLE dbo.Narrow(a UNIQUEIDENTIFIER NOT NULL, b UNIQUEIDENTIFIER NOT NULL, e INT);
CREATE UNIQUE CLUSTERED INDEX CX_Narrow ON dbo.Narrow(a, b);
CREATE INDEX IX_Narrow_e ON dbo.Narrow(e);";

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

        private static (int InstanceID, string Name) AddInstance()
        {
            Assert.IsTrue(available);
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
            return (instanceID, name);
        }

        /// <summary>The definitions collection run against the target database, imported for the instance</summary>
        private static async Task ImportDefinitionsAsync(int instanceID)
        {
            await using var cn = new SqlConnection(ConnectionStringFor("master"));
            await cn.OpenAsync();
            var definitions = await IndexDefinitionCollector.CollectAsync(cn, false, DatabaseNameFilter.Parse(Target), new IndexDefinitionLimits(), null, DateTime.UtcNow);
            await DBImporter.UpdateIndexDefinitionsAsync(definitions.Databases, definitions.Indexes, definitions.Columns, instanceID, Now, RepositoryConnectionString);
        }

        private static int IndexID(int instanceID, string indexName, out int objectID)
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            using var cmd = new SqlCommand("SELECT object_id, index_id FROM dbo.IndexDefinitions WHERE InstanceID=@InstanceID AND IndexName=@IndexName", cn);
            cmd.Parameters.AddWithValue("InstanceID", instanceID);
            cmd.Parameters.AddWithValue("IndexName", indexName);
            using var reader = cmd.ExecuteReader();
            Assert.IsTrue(reader.Read(), indexName);
            objectID = reader.GetInt32(0);
            return reader.GetInt32(1);
        }

        /// <summary>A usage collection with made up counters for T1's two indexes on column a: IX_T1_a read and written, IX_T1_a_copy only written</summary>
        private static Task ImportUsageAsync(int instanceID)
        {
            var collection = new DataTable();
            collection.Columns.Add("collected_local", typeof(DateTime));
            collection.Columns.Add("utc_offset", typeof(int));
            collection.Columns.Add("sqlserver_start_time", typeof(DateTime));
            collection.Columns.Add("since_local", typeof(DateTime));
            collection.Rows.Add(Now, 0, Now.AddDays(-10), DBNull.Value);

            var databases = new DataTable();
            databases.Columns.Add("database_name", typeof(string));
            databases.Columns.Add("create_date", typeof(DateTime));
            databases.Columns.Add("all_rows", typeof(bool));
            databases.Rows.Add(Target, Now.AddYears(-1), true);

            var usage = new DataTable();
            usage.Columns.Add("database_name", typeof(string));
            usage.Columns.Add("object_id", typeof(int));
            usage.Columns.Add("index_id", typeof(int));
            foreach (var c in new[] { "user_seeks", "user_scans", "user_lookups", "user_updates" }) usage.Columns.Add(c, typeof(long));
            foreach (var c in new[] { "last_user_seek", "last_user_scan", "last_user_lookup", "last_user_update" }) usage.Columns.Add(c, typeof(DateTime));
            var read = IndexID(instanceID, "IX_T1_a", out var objectID);
            var written = IndexID(instanceID, "IX_T1_a_copy", out _);
            usage.Rows.Add(Target, objectID, read, 10L, 0L, 0L, 50L, Now.AddMinutes(-1), DBNull.Value, DBNull.Value, Now.AddMinutes(-1));
            usage.Rows.Add(Target, objectID, written, 0L, 0L, 0L, 50L, DBNull.Value, DBNull.Value, DBNull.Value, Now.AddMinutes(-1));

            return DBImporter.UpdateIndexUsageAsync(collection, databases, usage, instanceID, Now, RepositoryConnectionString);
        }

        /// <summary>A missing index suggestion on T1 - none of its uses, then <paramref name="seeks"/> an hour later</summary>
        private static Task ImportMissingAsync(int instanceID, long seeks, double impact, string includedColumns = "[b]") =>
            ImportSuggestionsAsync(instanceID, seeks, impact, ("T1", "[f]", null, includedColumns));

        /// <summary>Missing index suggestions on these tables - none of their uses, then <paramref name="seeks"/> an hour later</summary>
        private static async Task ImportSuggestionsAsync(int instanceID, long seeks, double impact,
            params (string Table, string? Equality, string? Inequality, string? Included)[] suggestions)
        {
            foreach (var (snapshot, s) in new[] { (Now.AddHours(-2), 0L), (Now.AddHours(-1), seeks) })
            {
                var stats = new DataTable(MissingIndexTables.StatsTableName);
                stats.Columns.Add("database_name", typeof(string));
                stats.Columns.Add("schema_name", typeof(string));
                stats.Columns.Add("object_name", typeof(string));
                stats.Columns.Add("index_handle", typeof(int));
                stats.Columns.Add("equality_columns", typeof(string));
                stats.Columns.Add("inequality_columns", typeof(string));
                stats.Columns.Add("included_columns", typeof(string));
                stats.Columns.Add("unique_compiles", typeof(long));
                stats.Columns.Add("user_seeks", typeof(long));
                stats.Columns.Add("user_scans", typeof(long));
                stats.Columns.Add("last_user_seek", typeof(DateTime));
                stats.Columns.Add("last_user_scan", typeof(DateTime));
                stats.Columns.Add("avg_total_user_cost", typeof(double));
                stats.Columns.Add("avg_user_impact", typeof(double));
                stats.Columns.Add("sqlserver_start_time", typeof(DateTime));
                for (var i = 0; i < suggestions.Length; i++)
                {
                    var (table, equality, inequality, included) = suggestions[i];
                    stats.Rows.Add(Target, "dbo", table, i + 1, (object?)equality ?? DBNull.Value, (object?)inequality ?? DBNull.Value, (object?)included ?? DBNull.Value,
                        1L, s, 0L, snapshot, DBNull.Value, 10.0, impact, Now.AddDays(-1));
                }

                var queries = new DataTable(MissingIndexTables.QueriesTableName);
                queries.Columns.Add("index_handle", typeof(int));
                queries.Columns.Add("query_hash", typeof(byte[]));
                queries.Columns.Add("query_plan_hash", typeof(byte[]));
                queries.Columns.Add("user_seeks", typeof(long));
                queries.Columns.Add("user_scans", typeof(long));
                queries.Columns.Add("last_user_seek", typeof(DateTime));
                queries.Columns.Add("last_user_scan", typeof(DateTime));
                queries.Columns.Add("avg_total_user_cost", typeof(double));
                queries.Columns.Add("avg_user_impact", typeof(double));

                await DBImporter.UpdateMissingIndexesAsync(stats, queries, instanceID, snapshot, RepositoryConnectionString);
            }
        }

        /// <summary>The findings for these instances, with thresholds low enough for the target's tiny tables</summary>
        private static (List<DataRow> Findings, List<DataRow> Summary) Findings(params int[] instanceIDs) =>
            Findings(instanceIDs, ("MinSizeMB", 0));

        /// <summary>The findings for these instances, with these parameters as well as the low thresholds - <paramref name="parameters"/> win</summary>
        private static (List<DataRow> Findings, List<DataRow> Summary) Findings(int[] instanceIDs, params (string Name, object Value)[] parameters)
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            using var cmd = new SqlCommand("dbo.IndexFindings_Get", cn) { CommandType = CommandType.StoredProcedure, CommandTimeout = 120 };
            var ids = new DataTable();
            ids.Columns.Add("ID", typeof(int));
            foreach (var id in instanceIDs) ids.Rows.Add(id);
            cmd.Parameters.Add(new SqlParameter("InstanceIDs", SqlDbType.Structured) { TypeName = "dbo.IDs", Value = ids });
            var values = new Dictionary<string, object> { ["MinDaysTracked"] = 0, ["HeapMinMB"] = 0, ["FillFactorMinMB"] = 0, ["MaxNonclusteredIndexes"] = 4 };
            foreach (var (name, value) in parameters) values[name] = value;
            foreach (var (name, value) in values) cmd.Parameters.AddWithValue(name, value);
            using var da = new SqlDataAdapter(cmd);
            var ds = new DataSet();
            da.Fill(ds);
            Assert.AreEqual(2, ds.Tables.Count);
            return (ds.Tables[1].Rows.Cast<DataRow>().ToList(), ds.Tables[0].Rows.Cast<DataRow>().ToList());
        }

        private static DataRow Single(List<DataRow> findings, string finding, string? indexName = null) =>
            findings.Single(r => (string)r["Finding"] == finding && (indexName == null || r["IndexName"] as string == indexName));

        [TestMethod]
        public async Task Findings_FromEveryRule_InPriorityOrder()
        {
            var (instanceID, _) = AddInstance();
            await ImportDefinitionsAsync(instanceID);
            await ImportUsageAsync(instanceID);
            await ImportMissingAsync(instanceID, seeks: 500, impact: 80);

            var (findings, summary) = Findings(instanceID);

            var dead = Single(findings, "Disabled clustered index", "PK_Dead");
            Assert.AreEqual((byte)1, dead["Priority"]);
            StringAssert.Contains((string)dead["Script"], "ALTER INDEX [PK_Dead] ON [dbo].[Dead] REBUILD;");
            StringAssert.StartsWith((string)dead["Script"], $"USE [{Target}];");

            var unused = Single(findings, "Unused index", "IX_T1_a_copy");
            Assert.AreEqual((byte)2, unused["Priority"], "Written, never read - but neither big nor busy");
            Assert.AreEqual(50L, unused["Writes"]);
            Assert.AreEqual(5m, unused["WritesPerDay"], "50 writes in the 10 days tracked");
            StringAssert.Contains((string)unused["Script"], "DROP INDEX [IX_T1_a_copy] ON [dbo].[T1];");
            Assert.AreEqual((byte)3, Single(findings, "Unused index", "IX_T1_ff")["Priority"], "Neither read nor written");
            Assert.IsFalse(findings.Any(r => (string)r["Finding"] == "Unused index" && r["IndexName"] as string == "IX_T1_a"), "Read");

            var duplicate = findings.Single(r => (string)r["Finding"] == "Duplicate index");
            Assert.AreEqual((byte)2, duplicate["Priority"], "Neither big nor busy");
            Assert.AreEqual(5m, duplicate["WritesPerDay"], "Both copies are written 50 times in 10 days");
            Assert.AreEqual("dbo.T1", duplicate["TableName"]);

            var missing = Single(findings, "Missing index");
            Assert.AreEqual((byte)2, missing["Priority"]);
            Assert.AreEqual(DBNull.Value, missing["IndexName"]);
            IndexID(instanceID, "IX_T1_a", out var t1);
            Assert.AreEqual(t1, missing["object_id"], "The table, for its indexes");
            StringAssert.Contains((string)missing["Detail"], "wanted 500 times");

            Assert.AreEqual((byte)2, Single(findings, "Disabled index", "IX_T1_dis")["Priority"]);
            StringAssert.Contains((string)Single(findings, "Hypothetical index", "IX_T1_hyp")["Script"], "DROP INDEX [IX_T1_hyp] ON [dbo].[T1];");
            var heap = findings.Single(r => (string)r["Finding"] == "Large heap" && (string)r["TableName"] == "dbo.Heap");
            Assert.AreEqual(DBNull.Value, heap["Script"], "Nothing to script");

            var ncpk = Single(findings, "Heap with nonclustered primary key", "PK_NCPK");
            Assert.AreEqual("dbo.NCPK", ncpk["TableName"]);
            Assert.AreEqual((byte)3, ncpk["Priority"]);
            Assert.IsFalse(findings.Any(r => (string)r["Finding"] == "Heap with nonclustered primary key" && (string)r["TableName"] != "dbo.NCPK"), "Only a heap's");

            var wideKey = Single(findings, "Wide clustered key", "CX_Wide");
            StringAssert.StartsWith((string)wideKey["Detail"], "Up to 40 bytes in 3 key columns", "A varchar counts as its maximum");
            StringAssert.EndsWith((string)wideKey["Detail"], "copied into 1 nonclustered index");
            Assert.IsFalse(findings.Any(r => (string)r["Finding"] == "Wide clustered key" && r["IndexName"] as string == "CX_Narrow"), "Two GUIDs are 32 bytes - not over the limit");
            Assert.AreEqual((byte)3, wideKey["Priority"], "Low however wide - a longer key can be the right one");
            Assert.IsFalse(findings.Any(r => (string)r["Finding"] == "Wide index" && r["IndexName"] as string == "CX_Wide"), "A clustered key is a wide clustered key, not a wide index");
            Assert.AreEqual("Non-unique clustered index", Single(findings, "Non-unique clustered index")["Finding"]);
            Assert.AreEqual("CX_Wide", Single(findings, "Non-unique clustered index")["IndexName"], "Not the clustered primary keys");
            StringAssert.StartsWith((string)Single(findings, "Many indexes")["Detail"], "5 nonclustered indexes", "Not the hypothetical one");
            StringAssert.StartsWith((string)Single(findings, "Wide index", "IX_T1_wide")["Detail"], "6 key columns");
            StringAssert.StartsWith((string)Single(findings, "Low fill factor", "IX_T1_ff")["Detail"], "Fill factor 50%");

            var priorities = findings.Select(r => (byte)r["Priority"]).ToList();
            CollectionAssert.AreEqual(priorities.Order().ToList(), priorities, "Most important first");
            Assert.AreEqual("Disabled clustered index", findings[0]["Finding"], "First of the high ones");

            Assert.AreEqual(findings.Count, summary.Sum(r => (int)r["Findings"]), "Every finding counted");
            Assert.AreEqual(2, summary.Count(r => (string)r["Finding"] == "Unused index"), "One row for each finding and priority - unused indexes are high or low");
            Assert.IsTrue(summary.All(r => r["Description"] is string { Length: > 0 }));
        }

        [TestMethod]
        public async Task ADisabledConstraint_IsRebuiltNotDropped_AMemoryOptimizedIndexIsDroppedWithAlterTable_AndALongSuggestionIsListedWhole()
        {
            using var target = new SqlConnection(ConnectionStringFor(Target));
            target.Open();
            Execute(target, @"CREATE TABLE dbo.UQ(id INT NOT NULL PRIMARY KEY, a INT CONSTRAINT UQ_UQ_a UNIQUE NONCLUSTERED);
ALTER INDEX UQ_UQ_a ON dbo.UQ DISABLE;");
            try
            {
                var (instanceID, _) = AddInstance();
                await ImportDefinitionsAsync(instanceID);
                await ImportUsageAsync(instanceID);
                // 30 included columns with 128-character names: a list that fits the table's 4,000 characters, and a detail
                // and script that don't
                var included = string.Join(", ", Enumerable.Range(1, 30).Select(i => $"[{new string('c', 126)}{i:00}]"));
                await ImportMissingAsync(instanceID, seeks: 500, impact: 80, includedColumns: included);

                // LocalDB has no In-Memory OLTP: T1 marked memory-optimized as the collection would mark it
                using (var cn = new SqlConnection(RepositoryConnectionString))
                {
                    cn.Open();
                    Execute(cn, $"UPDATE dbo.IndexDefinitions SET is_memory_optimized = 1 WHERE InstanceID = {instanceID} AND ObjectName = 'T1'");
                }

                var (findings, _) = Findings(instanceID);

                var constraint = Single(findings, "Disabled index", "UQ_UQ_a");
                StringAssert.StartsWith((string)constraint["Detail"], "Disabled unique constraint");
                StringAssert.Contains((string)constraint["Script"], "ALTER INDEX [UQ_UQ_a] ON [dbo].[UQ] REBUILD;");
                Assert.IsFalse(((string)constraint["Script"]).Contains("DROP INDEX"), "SQL Server refuses DROP INDEX for a constraint's index");
                StringAssert.Contains((string)Single(findings, "Disabled index", "IX_T1_dis")["Script"], "DROP INDEX [IX_T1_dis] ON [dbo].[T1];", "Not a constraint: can be dropped");

                Assert.IsTrue(included.Length < 4000, $"{included.Length} characters");
                var missingFinding = Single(findings, "Missing index");
                var missing = (string)missingFinding["Detail"];
                Assert.IsTrue(missing.Length > 4000, $"{missing.Length} characters");
                StringAssert.Contains(missing, $"{new string('c', 126)}30])", "Not cut short");
                StringAssert.EndsWith(missing, "% cheaper on average", "Not cut short");
                var script = (string)missingFinding["Script"];
                Assert.IsTrue(script.Length > 4000, $"{script.Length} characters");
                StringAssert.EndsWith(script, $"{new string('c', 126)}30]);", "Not cut short");

                var duplicate = findings.Single(r => (string)r["Finding"] == "Duplicate index");
                StringAssert.Contains((string)duplicate["Script"], "ALTER TABLE [dbo].[T1] DROP INDEX [");
                Assert.IsFalse(((string)duplicate["Script"]).Contains("] ON [dbo].[T1]"), "Not DROP INDEX ... ON");
                Assert.IsFalse(findings.Any(r => (string)r["Finding"] == "Unused index" && (string)r["TableName"] == "dbo.T1"), "Its reads aren't counted by the DMV");
            }
            finally
            {
                Execute(target, "DROP TABLE dbo.UQ;");
            }
        }

        [TestMethod]
        public async Task MissingIndexes_AreWeighedAgainstTheTablesIndexes()
        {
            using var target = new SqlConnection(ConnectionStringFor(Target));
            target.Open();
            Execute(target, @"CREATE TABLE dbo.M1(id INT NOT NULL PRIMARY KEY, a INT, b INT, c INT, d INT, e INT, g INT, h INT, i INT, j INT);
CREATE INDEX IX_M1_a ON dbo.M1(a, g) INCLUDE (b) WITH (FILLFACTOR = 90);
CREATE INDEX IX_M1_d ON dbo.M1(d);
CREATE TABLE dbo.M2(id INT NOT NULL PRIMARY KEY, [we]]ird, col] INT, z INT);
CREATE INDEX IX_M2_w ON dbo.M2([we]]ird, col]);");
            try
            {
                var (instanceID, _) = AddInstance();
                await ImportDefinitionsAsync(instanceID);
                await ImportSuggestionsAsync(instanceID, 500, 80,
                    ("M1", "[a]", null, "[b], [c]"),
                    ("M1", "[a]", null, "[g]"),
                    ("M1", "[d], [e]", null, "[h]"),
                    ("M1", "[a], [c]", null, "[b], [g]"),
                    ("M1", "[a], [h]", null, "[c], [i], [j]"),
                    ("M2", "[we]]ird, col]", null, "[z]"));

                var findings = Findings(instanceID).Findings;
                var missing = findings.Where(r => (string)r["Finding"] == "Missing index").ToList();
                DataRow On(string detail) => missing.Single(r => ((string)r["Detail"]).StartsWith(detail + ":", StringComparison.Ordinal));
                string Create(string name, string columns) => $"USE [{Target}];\r\nCREATE NONCLUSTERED INDEX [{name}] ON [dbo].[M1] {columns};";

                // Leading on the same column: the existing index with the column it lacks included, rather than another index.
                // The script is the suggestion's own - the report's link re-creates the index, from its full definition.
                var widen = On("On [a] INCLUDE ([b], [c])");
                Assert.AreEqual((byte)2, widen["Priority"]);
                StringAssert.EndsWith((string)widen["Detail"], " - or add [c] to IX_M1_a");
                StringAssert.Contains((string)widen["Advice"], "IX_M1_a ([a], [g]) INCLUDE ([b]) already seeks on these columns and lacks only [c]: adding it as an included column");
                Assert.AreEqual(Create("IX_M1_a", "([a]) INCLUDE ([b], [c])"), widen["Script"]);
                StringAssert.Contains((string)widen["Advice"], "already has an index named IX_M1_a", "The suggestion's script would fail");

                // The suggestion, for the link
                Assert.AreEqual("dbo", widen["SchemaName"]);
                Assert.AreEqual("M1", widen["ObjectName"]);
                Assert.AreEqual("[a]", widen["EqualityColumns"]);
                Assert.AreEqual(DBNull.Value, widen["InequalityColumns"]);
                Assert.AreEqual("[b], [c]", widen["IncludedColumns"]);
                Assert.AreEqual(80.0, (double)widen["AvgImpact"], 0.001);
                Assert.IsTrue(findings.Where(r => (string)r["Finding"] != "Missing index")
                    .All(r => r["EqualityColumns"] == DBNull.Value && r["InequalityColumns"] == DBNull.Value), "Only a suggestion has them - how the link tells them apart");

                var covered = On("On [a] INCLUDE ([g])");
                Assert.AreEqual((byte)3, covered["Priority"], "Covered already: nothing to do");
                StringAssert.EndsWith((string)covered["Detail"], " - already covered by IX_M1_a");
                Assert.AreEqual(DBNull.Value, covered["Script"], "No index to add");
                Assert.IsFalse(((string)covered["Advice"]).Contains("rename it"), "No script to rename in");

                var replace = On("On [d], [e] INCLUDE ([h])");
                StringAssert.EndsWith((string)replace["Detail"], " - or re-create IX_M1_d with a wider key");
                StringAssert.Contains((string)replace["Advice"], "re-created as ([d], [e]) with the included columns of both");
                Assert.AreEqual(Create("IX_M1_d_e", "([d], [e]) INCLUDE ([h])"), replace["Script"]);

                var compromise = On("On [a], [c] INCLUDE ([b], [g])");
                StringAssert.EndsWith((string)compromise["Detail"], " - or, as a compromise, add [c] to IX_M1_a");
                StringAssert.Contains((string)compromise["Advice"], "seeks on [a] and holds every other column this suggestion wants but [c]");
                StringAssert.Contains((string)compromise["Advice"], "ahead of [g]", "Why seeking on [c] too needs another index");

                var overlap = On("On [a], [h] INCLUDE ([c], [i], [j])");
                StringAssert.EndsWith((string)overlap["Detail"], " - overlaps IX_M1_a");
                StringAssert.Contains((string)overlap["Advice"], "starts with 1 of this suggestion's 2 equality columns");
                Assert.IsFalse(((string)overlap["Advice"]).Contains("rename it"), "IX_M1_a_h isn't taken");

                var weird = On("On [we]]ird, col] INCLUDE ([z])");
                StringAssert.EndsWith((string)weird["Detail"], " - or add [z] to IX_M2_w", "A name with ] and a comma in it is one column");
                StringAssert.Contains((string)weird["Advice"], "IX_M2_w ([we]]ird, col]) already seeks on these columns and lacks only [z]");
            }
            finally
            {
                Execute(target, "DROP TABLE dbo.M1; DROP TABLE dbo.M2;");
            }
        }

        [TestMethod]
        public async Task MissingIndexes_AreWeighedAgainstAnEnabledIndex_BeforeADisabledOneThatServesAsWell()
        {
            using var target = new SqlConnection(ConnectionStringFor(Target));
            target.Open();
            // The disabled one first by name in each pair
            Execute(target, @"CREATE TABLE dbo.M3(id INT NOT NULL PRIMARY KEY, a INT, b INT, c INT, d INT);
CREATE INDEX IX_M3_1 ON dbo.M3(a) INCLUDE (b);
CREATE INDEX IX_M3_2 ON dbo.M3(a) INCLUDE (b);
CREATE INDEX IX_M3_3 ON dbo.M3(d);
ALTER INDEX IX_M3_1 ON dbo.M3 DISABLE;
ALTER INDEX IX_M3_3 ON dbo.M3 DISABLE;");
            try
            {
                var (instanceID, _) = AddInstance();
                await ImportDefinitionsAsync(instanceID);
                await ImportSuggestionsAsync(instanceID, 500, 80,
                    ("M3", "[a]", null, "[b]"),
                    ("M3", "[a]", null, "[b], [c]"),
                    ("M3", "[d]", null, null));

                var missing = Findings(instanceID).Findings.Where(r => (string)r["Finding"] == "Missing index").ToList();
                DataRow On(string detail) => missing.Single(r => ((string)r["Detail"]).StartsWith(detail + ":", StringComparison.Ordinal));

                var covered = On("On [a] INCLUDE ([b])");
                StringAssert.EndsWith((string)covered["Detail"], " - already covered by IX_M3_2");
                Assert.AreEqual((byte)3, covered["Priority"]);
                StringAssert.EndsWith((string)On("On [a] INCLUDE ([b], [c])")["Detail"], " - or add [c] to IX_M3_2");

                var disabled = On("On [d]");
                StringAssert.EndsWith((string)disabled["Detail"], " - IX_M3_3 would cover it, but is disabled", "No enabled one to prefer");
                Assert.AreEqual((byte)2, disabled["Priority"]);
            }
            finally
            {
                Execute(target, "DROP TABLE dbo.M3;");
            }
        }

        [TestMethod]
        public async Task MissingIndexes_OnACaseSensitiveDatabase_TellNamesApartByCase()
        {
            using var target = new SqlConnection(ConnectionStringFor(Target));
            target.Open();
            Execute(target, "CREATE TABLE dbo.M4(id INT NOT NULL PRIMARY KEY, a INT, b INT); CREATE INDEX IX_M4_a ON dbo.M4(a) INCLUDE (b);");
            try
            {
                var (instanceID, _) = AddInstance();
                await ImportDefinitionsAsync(instanceID);
                // As for a table with both a and A, beside a table m4 - the target isn't case-sensitive, so it can't have them
                await ImportSuggestionsAsync(instanceID, 500, 80,
                    ("M4", "[A]", null, "[b]"),
                    ("M4", "[a]", null, "[b], [A]"),
                    ("m4", "[a]", null, "[c]"));

                var missing = Findings(instanceID).Findings.Where(r => (string)r["Finding"] == "Missing index").ToList();
                DataRow On(string detail) => missing.Single(r => ((string)r["Detail"]).StartsWith(detail + ":", StringComparison.Ordinal));

                var other = On("On [A] INCLUDE ([b])");
                Assert.AreEqual((byte)2, other["Priority"], "IX_M4_a is on a, not A");
                StringAssert.Contains((string)other["Advice"], "None of them is close to it.");
                Assert.AreNotEqual(DBNull.Value, other["Script"]);
                StringAssert.EndsWith((string)On("On [a] INCLUDE ([b], [A])")["Detail"], " - or add [A] to IX_M4_a");
                Assert.AreEqual(DBNull.Value, On("On [a] INCLUDE ([c])")["object_id"], "Another table, whose indexes aren't collected");
            }
            finally
            {
                Execute(target, "DROP TABLE dbo.M4;");
            }
        }

        [TestMethod]
        public async Task SmallRarelyWrittenIndexes_AreLeftOut_AndOnlyBigOrBusyOnesAreHigh()
        {
            var (instanceID, _) = AddInstance();
            await ImportDefinitionsAsync(instanceID);
            await ImportUsageAsync(instanceID);

            // 10 MB: every index in the target is smaller, and none is written 1,000 times a day
            var small = Findings([instanceID], ("MinSizeMB", 10)).Findings;
            foreach (var finding in new[] { "Unused index", "Rarely used index", "Duplicate index", "Covered index", "Wide index", "Wide clustered key", "Non-unique clustered index", "Heap with nonclustered primary key" })
            {
                Assert.IsFalse(small.Any(r => (string)r["Finding"] == finding), finding);
            }
            Assert.IsTrue(small.Any(r => (string)r["Finding"] == "Disabled clustered index"), "Not about cost - always listed");
            Assert.IsTrue(small.Any(r => (string)r["Finding"] == "Hypothetical index"), "Clean up, whatever its size");

            // Written often enough, a small index matters: 5 writes a day is enough here
            var written = Findings([instanceID], ("MinSizeMB", 10), ("MinWritesPerDay", 5)).Findings;
            Assert.IsTrue(written.Any(r => (string)r["Finding"] == "Unused index" && r["IndexName"] as string == "IX_T1_a_copy"));
            Assert.IsFalse(written.Any(r => (string)r["Finding"] == "Unused index" && r["IndexName"] as string == "IX_T1_ff"), "Small and not written");

            // Busy enough to be high
            var busy = Findings([instanceID], ("MinSizeMB", 0), ("HighWritesPerDay", 5)).Findings;
            Assert.AreEqual((byte)1, Single(busy, "Unused index", "IX_T1_a_copy")["Priority"]);
            Assert.AreEqual((byte)1, busy.Single(r => (string)r["Finding"] == "Duplicate index")["Priority"]);
            Assert.AreEqual((byte)3, Single(busy, "Unused index", "IX_T1_ff")["Priority"], "Not written, and small");
        }

        [TestMethod]
        public async Task FindingAndPriority_NarrowTheListAndTheSummary_ForTheSummarysDrillDown()
        {
            var (instanceID, _) = AddInstance();
            await ImportDefinitionsAsync(instanceID);
            await ImportUsageAsync(instanceID);
            var (all, _) = Findings(instanceID);

            var (unused, unusedSummary) = Findings([instanceID], ("MinSizeMB", 0), ("Finding", "Unused index"));
            Assert.IsTrue(unused.Count > 0 && unused.All(r => (string)r["Finding"] == "Unused index"));
            Assert.AreEqual(all.Count(r => (string)r["Finding"] == "Unused index"), unused.Count, "All of them, at any priority");
            Assert.IsTrue(unusedSummary.All(r => (string)r["Finding"] == "Unused index"));

            var (low, lowSummary) = Findings([instanceID], ("MinSizeMB", 0), ("Priority", 3));
            Assert.AreEqual(all.Count(r => (byte)r["Priority"] == 3), low.Count);
            Assert.IsTrue(lowSummary.All(r => (byte)r["Priority"] == 3));

            var (lowUnused, lowUnusedSummary) = Findings([instanceID], ("MinSizeMB", 0), ("Finding", "Unused index"), ("Priority", 3));
            Assert.AreEqual(all.Count(r => (string)r["Finding"] == "Unused index" && (byte)r["Priority"] == 3), lowUnused.Count);
            Assert.AreEqual(lowUnused.Count, (int)lowUnusedSummary.Single()["Findings"], "The count clicked is the rows listed");
        }

        [TestMethod]
        public async Task MissingIndexes_BelowTheThresholds_AreNotFindings()
        {
            var (instanceID, _) = AddInstance();
            await ImportDefinitionsAsync(instanceID);
            await ImportMissingAsync(instanceID, seeks: 50, impact: 80);
            Assert.IsFalse(Findings(instanceID).Findings.Any(r => (string)r["Finding"] == "Missing index"), "Too few uses");

            var (other, _) = AddInstance();
            await ImportDefinitionsAsync(other);
            await ImportMissingAsync(other, seeks: 500, impact: 20);
            Assert.IsFalse(Findings(other).Findings.Any(r => (string)r["Finding"] == "Missing index"), "Too little benefit");
        }

        [TestMethod]
        public async Task AvailabilityGroupReplicas_ShowTheDefinitionFindingsOnce_FromThePrimary()
        {
            var (secondary, _) = AddInstance();
            var (primary, _) = AddInstance();
            await ImportDefinitionsAsync(primary);
            await ImportDefinitionsAsync(secondary);
            Assert.AreEqual(2, Findings(primary, secondary).Findings.Count(r => (string)r["Finding"] == "Disabled clustered index"), "Not an availability group yet");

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

            var (findings, _) = Findings(primary, secondary);
            Assert.IsNotEmpty(findings);
            Assert.IsTrue(findings.All(r => (int)r["InstanceID"] == primary), "Shown once, from the primary");
            Assert.AreEqual(1, findings.Count(r => (string)r["Finding"] == "Duplicate index"));
            Assert.IsTrue(Findings(secondary).Findings.Any(r => (string)r["Finding"] == "Disabled clustered index"), "The secondary alone in scope shows its own");
        }

        [TestMethod]
        public async Task AiProcedure_ReadsTheInstancesNamed()
        {
            var (instanceID, name) = AddInstance();
            await ImportDefinitionsAsync(instanceID);

            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            using var cmd = new SqlCommand("AI.IndexFindings_Get", cn) { CommandType = CommandType.StoredProcedure, CommandTimeout = 120 };
            cmd.Parameters.AddWithValue("MaxRows", 2);
            cmd.Parameters.AddWithValue("InstanceFilter", name);
            using var da = new SqlDataAdapter(cmd);
            var ds = new DataSet();
            da.Fill(ds);
            Assert.AreEqual(2, ds.Tables.Count);
            Assert.AreEqual(2, ds.Tables[1].Rows.Count, "@MaxRows of them");
            Assert.IsTrue(ds.Tables[1].Rows.Cast<DataRow>().All(r => (int)r["InstanceID"] == instanceID));
            Assert.IsGreaterThan(2, ds.Tables[0].Rows.Cast<DataRow>().Sum(r => (int)r["Findings"]), "The summary, first, counts them all");
        }

        [TestMethod]
        public async Task DailyReport_ReadsTheTopFindingsAndTheirCounts()
        {
            var (instanceID, _) = AddInstance();
            await ImportDefinitionsAsync(instanceID);

            var findings = DailyReport.DailyReportIndexFindingsRepository.Get(RepositoryConnectionString, [instanceID], 2);
            Assert.HasCount(2, findings.Top);
            Assert.AreEqual("Disabled clustered index", findings.Top[0].Finding);
            Assert.AreEqual(1, findings.Top[0].Priority);
            Assert.AreEqual(Target, findings.Top[0].Database);
            Assert.IsGreaterThan(2, findings.Counts.Sum(c => c.Findings), "Counted in all, not just the top");
        }

        private static void Execute(SqlConnection cn, string sql)
        {
            using var cmd = new SqlCommand(sql, cn) { CommandTimeout = 120 };
            cmd.ExecuteNonQuery();
        }
    }
}
