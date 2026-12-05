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
    /// The MissingIndexes collection's import - the diff of the DMV's cumulative figures into days, and what resets it - its
    /// report, and its collection query run against the server itself.  Same server as <see cref="MessageAuthorizationSqlTests"/>:
    /// the <see cref="MessageAuthorizationSqlTests.ServerEnvironmentVariable"/> connection string, or LocalDB.  The databases
    /// are dropped afterwards.
    /// </summary>
    [TestClass]
    [TestCategory("SqlServer")]
    public class MissingIndexSqlTests
    {
        private static readonly string? ServerConnectionString = Environment.GetEnvironmentVariable(MessageAuthorizationSqlTests.ServerEnvironmentVariable) is { Length: > 0 } cs ? cs : null;
        private static readonly string Repository = "DBADashMissingIndexTest_" + Guid.NewGuid().ToString("N");
        private static readonly string Target = "DBADashMissingIndexTarget_" + Guid.NewGuid().ToString("N");
        private static string RepositoryConnectionString => ConnectionStringFor(Repository);

        /// <summary>Clear of midnight, so an hour or two later is the same day</summary>
        private static readonly DateTime T0 = new(2026, 11, 2, 9, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime Started = new(2026, 11, 1, 0, 0, 0);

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

        /// <summary>A row of the DMV as the collection sends it</summary>
        private sealed record Suggestion(string Table, int Handle, long Seeks, long Scans = 0, double Cost = 10, double Impact = 50,
            DateTime? Start = null, string Equality = "[a]", string Database = "DB1", long Compiles = 1);

        private static DataTable Stats(params Suggestion[] rows)
        {
            // Column order is the dbo.MissingIndexStats type's
            var dt = new DataTable(MissingIndexTables.StatsTableName);
            dt.Columns.Add("database_name", typeof(string));
            dt.Columns.Add("schema_name", typeof(string));
            dt.Columns.Add("object_name", typeof(string));
            dt.Columns.Add("index_handle", typeof(int));
            dt.Columns.Add("equality_columns", typeof(string));
            dt.Columns.Add("inequality_columns", typeof(string));
            dt.Columns.Add("included_columns", typeof(string));
            dt.Columns.Add("unique_compiles", typeof(long));
            dt.Columns.Add("user_seeks", typeof(long));
            dt.Columns.Add("user_scans", typeof(long));
            dt.Columns.Add("last_user_seek", typeof(DateTime));
            dt.Columns.Add("last_user_scan", typeof(DateTime));
            dt.Columns.Add("avg_total_user_cost", typeof(double));
            dt.Columns.Add("avg_user_impact", typeof(double));
            dt.Columns.Add("sqlserver_start_time", typeof(DateTime));
            foreach (var r in rows)
            {
                dt.Rows.Add(r.Database, "dbo", r.Table, r.Handle, r.Equality, DBNull.Value, "[c]", r.Compiles, r.Seeks, r.Scans,
                    T0, DBNull.Value, r.Cost, r.Impact, r.Start ?? Started);
            }
            return dt;
        }

        private static DataTable Queries(params (int Handle, byte QueryHash, long Seeks)[] rows)
        {
            // Column order is the dbo.MissingIndexQueries type's
            var dt = new DataTable(MissingIndexTables.QueriesTableName);
            dt.Columns.Add("index_handle", typeof(int));
            dt.Columns.Add("query_hash", typeof(byte[]));
            dt.Columns.Add("query_plan_hash", typeof(byte[]));
            dt.Columns.Add("user_seeks", typeof(long));
            dt.Columns.Add("user_scans", typeof(long));
            dt.Columns.Add("last_user_seek", typeof(DateTime));
            dt.Columns.Add("last_user_scan", typeof(DateTime));
            dt.Columns.Add("avg_total_user_cost", typeof(double));
            dt.Columns.Add("avg_user_impact", typeof(double));
            foreach (var (handle, hash, seeks) in rows)
            {
                dt.Rows.Add(handle, new byte[] { 0, 0, 0, 0, 0, 0, 0, hash }, new byte[] { 0, 0, 0, 0, 0, 0, 1, hash }, seeks, 0L, T0, DBNull.Value, 10.0, 50.0);
            }
            return dt;
        }

        private static Task ImportAsync(int instanceID, DateTime snapshotDate, DataTable stats, DataTable? queries = null) =>
            DBImporter.UpdateMissingIndexesAsync(stats, queries ?? Queries(), instanceID, snapshotDate, RepositoryConnectionString);

        private static int AddInstance(params string[] databases)
        {
            using var cn = Open();
            var name = Guid.NewGuid().ToString("N");
            using var cmd = new SqlCommand("INSERT INTO dbo.Instances(Instance,ConnectionID,EngineEdition,IsActive,UTCOffset) OUTPUT INSERTED.InstanceID VALUES(@Name,@Name,3,1,0)", cn);
            cmd.Parameters.AddWithValue("Name", name);
            var instanceID = (int)cmd.ExecuteScalar()!;
            var id = 5;
            foreach (var db in databases.DefaultIfEmpty("DB1"))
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

        private static SqlConnection Open()
        {
            var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            return cn;
        }

        private static object? Scalar(string sql, int instanceID)
        {
            using var cn = Open();
            using var cmd = new SqlCommand(sql, cn);
            cmd.Parameters.AddWithValue("InstanceID", instanceID);
            var value = cmd.ExecuteScalar();
            return value is DBNull ? null : value;
        }

        private sealed record Day(long Seeks, long Scans, double Cost, double Impact, double Benefit);

        private static List<Day> Days(int instanceID)
        {
            using var cn = Open();
            using var cmd = new SqlCommand("SELECT user_seeks,user_scans,total_user_cost,total_user_impact,estimated_benefit FROM dbo.MissingIndexStatsDaily WHERE InstanceID=@InstanceID ORDER BY SnapshotDate,MissingIndexID", cn);
            cmd.Parameters.AddWithValue("InstanceID", instanceID);
            using var rdr = cmd.ExecuteReader();
            var days = new List<Day>();
            while (rdr.Read()) days.Add(new Day(rdr.GetInt64(0), rdr.GetInt64(1), rdr.GetDouble(2), rdr.GetDouble(3), rdr.GetDouble(4)));
            return days;
        }

        [TestMethod]
        public async Task FirstCollection_IsTheBaselineOnly()
        {
            var instanceID = AddInstance();
            await ImportAsync(instanceID, T0, Stats(new Suggestion("T1", 1, 100)));

            Assert.AreEqual(1, Scalar("SELECT COUNT(*) FROM dbo.MissingIndexes WHERE InstanceID=@InstanceID", instanceID));
            Assert.AreEqual(true, Scalar("SELECT IsCurrent FROM dbo.MissingIndexStats WHERE InstanceID=@InstanceID", instanceID));
            Assert.AreEqual(0, Days(instanceID).Count, "Since-start figures could be from any time - nothing is put on a day");
        }

        [TestMethod]
        public async Task LaterCollections_DiffIntoTheDay()
        {
            var instanceID = AddInstance();
            await ImportAsync(instanceID, T0, Stats(new Suggestion("T1", 1, 100, Cost: 10, Impact: 50)));
            // 10 more seeks at cost 20, impact 80: cost 1000 -> 1200, impact sum 5000 -> 5800
            await ImportAsync(instanceID, T0.AddHours(1), Stats(new Suggestion("T1", 1, 110, Cost: 1200.0 / 110, Impact: 5800.0 / 110)));

            var day = Days(instanceID).Single();
            Assert.AreEqual(10, day.Seeks);
            Assert.AreEqual(200, day.Cost, 0.001);
            Assert.AreEqual(800, day.Impact, 0.001);
            Assert.AreEqual(160, day.Benefit, 0.001, "The interval's cost, 200, at its average impact, 80%");

            // A third the same day adds to the day's row
            await ImportAsync(instanceID, T0.AddHours(2), Stats(new Suggestion("T1", 1, 120, Scans: 5, Cost: 1200.0 / 110, Impact: 5800.0 / 110)));
            day = Days(instanceID).Single();
            Assert.AreEqual(20, day.Seeks);
            Assert.AreEqual(5, day.Scans);
        }

        [TestMethod]
        public async Task NoActivity_NoRow()
        {
            var instanceID = AddInstance();
            await ImportAsync(instanceID, T0, Stats(new Suggestion("T1", 1, 100, Cost: 1.0 / 3, Impact: 2.0 / 3)));
            await ImportAsync(instanceID, T0.AddHours(1), Stats(new Suggestion("T1", 1, 100, Cost: 1.0 / 3, Impact: 2.0 / 3)));
            Assert.AreEqual(0, Days(instanceID).Count);
        }

        [TestMethod]
        [DataRow("Restart")]
        [DataRow("Handle")]
        [DataRow("Lower")]
        [DataRow("Reappeared")]
        public async Task Reset_TakesTheFiguresWhole(string reset)
        {
            var instanceID = AddInstance();
            await ImportAsync(instanceID, T0, Stats(new Suggestion("T1", 1, 100)));
            if (reset == "Reappeared")
            {
                await ImportAsync(instanceID, T0.AddHours(1), Stats());
            }
            var after = reset switch
            {
                // Higher than before, so only the start time says it restarted
                "Restart" => new Suggestion("T1", 1, 130, Start: Started.AddDays(1)),
                // An index created on the table clears its suggestions - back with a new handle
                "Handle" => new Suggestion("T1", 2, 130),
                "Lower" => new Suggestion("T1", 1, 30),
                _ => new Suggestion("T1", 1, 130)
            };
            await ImportAsync(instanceID, T0.AddHours(2), Stats(after));

            Assert.AreEqual(after.Seeks, Days(instanceID).Single().Seeks);
        }

        [TestMethod]
        public async Task NewSuggestion_AfterTheFirstCollection_TakesItsFiguresWhole()
        {
            var instanceID = AddInstance();
            await ImportAsync(instanceID, T0, Stats(new Suggestion("T1", 1, 100)));
            await ImportAsync(instanceID, T0.AddHours(1), Stats(new Suggestion("T1", 1, 100), new Suggestion("T2", 2, 7)));
            Assert.AreEqual(7, Days(instanceID).Single().Seeks);
        }

        [TestMethod]
        public async Task LongGap_IsANewBaseline()
        {
            var instanceID = AddInstance();
            await ImportAsync(instanceID, T0, Stats(new Suggestion("T1", 1, 100)));
            await ImportAsync(instanceID, T0.AddDays(3), Stats(new Suggestion("T1", 1, 500)));
            Assert.AreEqual(0, Days(instanceID).Count);
            await ImportAsync(instanceID, T0.AddDays(3).AddHours(1), Stats(new Suggestion("T1", 1, 510)));
            Assert.AreEqual(10, Days(instanceID).Single().Seeks);
        }

        [TestMethod]
        public async Task OlderSnapshot_IsIgnored()
        {
            var instanceID = AddInstance();
            await ImportAsync(instanceID, T0, Stats(new Suggestion("T1", 1, 100)));
            await ImportAsync(instanceID, T0.AddHours(-1), Stats(new Suggestion("T1", 1, 50)));
            Assert.AreEqual(100L, Scalar("SELECT user_seeks FROM dbo.MissingIndexStats WHERE InstanceID=@InstanceID", instanceID));
        }

        /// <summary>
        /// The same collection imported more than once at a time - a scheduled run and a triggered one - is diffed once:
        /// the others wait on the previous snapshot's row, then find this one there.
        /// </summary>
        [TestMethod]
        public async Task ConcurrentImports_CountTheActivityOnce()
        {
            var instanceID = AddInstance();
            await ImportAsync(instanceID, T0, Stats(new Suggestion("T1", 1, 100)));
            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => ImportAsync(instanceID, T0.AddHours(1), Stats(new Suggestion("T1", 1, 110))))));
            Assert.AreEqual(10, Days(instanceID).Single().Seeks);
        }

        [TestMethod]
        public async Task Gone_IsNoLongerCurrent_AndTheReportLeavesItOut()
        {
            var instanceID = AddInstance();
            await ImportAsync(instanceID, T0, Stats(new Suggestion("T1", 1, 100), new Suggestion("T2", 2, 100)));
            await ImportAsync(instanceID, T0.AddHours(1), Stats(new Suggestion("T1", 1, 150), new Suggestion("T2", 2, 110)));
            await ImportAsync(instanceID, T0.AddHours(2), Stats(new Suggestion("T1", 1, 150)));

            Assert.AreEqual(false, Scalar("SELECT S.IsCurrent FROM dbo.MissingIndexStats S JOIN dbo.MissingIndexes M ON M.InstanceID=S.InstanceID AND M.MissingIndexID=S.MissingIndexID WHERE S.InstanceID=@InstanceID AND M.TableName=N'T2'", instanceID));
            CollectionAssert.AreEqual(new[] { "dbo.T1" }, Report(instanceID, stillSuggested: true).Select(r => r["TableName"]).ToArray());
            CollectionAssert.AreEqual(new[] { "dbo.T1", "dbo.T2" }, Report(instanceID, stillSuggested: false).Select(r => r["TableName"]).ToArray(),
                "Ranked by the window's benefit: T1 was wanted 50 times, T2 10");
        }

        [TestMethod]
        public async Task PlanSuggestion_IsTheSameRow()
        {
            var instanceID = AddInstance();
            using (var cn = Open())
            {
                using var cmd = new SqlCommand(@"INSERT INTO dbo.MissingIndexes(InstanceID,DatabaseID,SchemaName,TableName,EqualityColumns,InequalityColumns,IncludedColumns,FirstSeen)
SELECT @InstanceID,DatabaseID,N'dbo',N'T1',N'[a]',NULL,N'[c]',SYSUTCDATETIME() FROM dbo.Databases WHERE InstanceID=@InstanceID", cn);
                cmd.Parameters.AddWithValue("InstanceID", instanceID);
                cmd.ExecuteNonQuery();
            }
            await ImportAsync(instanceID, T0, Stats(new Suggestion("T1", 1, 100)));
            Assert.AreEqual(1, Scalar("SELECT COUNT(*) FROM dbo.MissingIndexes WHERE InstanceID=@InstanceID", instanceID));
            Assert.AreEqual(1, Scalar("SELECT COUNT(*) FROM dbo.MissingIndexStats WHERE InstanceID=@InstanceID", instanceID));
        }

        [TestMethod]
        public async Task UnknownDatabase_IsLeftOut()
        {
            var instanceID = AddInstance();
            await ImportAsync(instanceID, T0, Stats(new Suggestion("T1", 1, 100, Database: "NotYetCollected")));
            Assert.AreEqual(0, Scalar("SELECT COUNT(*) FROM dbo.MissingIndexes WHERE InstanceID=@InstanceID", instanceID));
            Assert.AreEqual(1, Scalar("SELECT COUNT(*) FROM dbo.CollectionDates WHERE InstanceID=@InstanceID AND Reference='MissingIndexes'", instanceID));
        }

        [TestMethod]
        public async Task Queries_AreReplaced_AndReported()
        {
            var instanceID = AddInstance();
            await ImportAsync(instanceID, T0, Stats(new Suggestion("T1", 1, 100)), Queries((1, 1, 60), (1, 2, 40)));
            Assert.AreEqual(2, Scalar("SELECT COUNT(*) FROM dbo.MissingIndexQueries WHERE InstanceID=@InstanceID", instanceID));
            await ImportAsync(instanceID, T0.AddHours(1), Stats(new Suggestion("T1", 1, 110)), Queries((1, 3, 110)));
            Assert.AreEqual(3L, Convert.ToInt64(((byte[])Scalar("SELECT query_hash FROM dbo.MissingIndexQueries WHERE InstanceID=@InstanceID", instanceID)!)[7]));

            var (suggestions, queries) = ReportResults(instanceID, true);
            Assert.AreEqual(1, suggestions.Single()["DMVQueries"]);
            Assert.AreEqual("0x0000000000000003", queries.Single()["QueryHash"]);
        }

        [TestMethod]
        public async Task Deletes_ReleaseTheSuggestions()
        {
            var instanceID = AddInstance();
            await ImportAsync(instanceID, T0, Stats(new Suggestion("T1", 1, 100)), Queries((1, 1, 60)));
            await ImportAsync(instanceID, T0.AddHours(1), Stats(new Suggestion("T1", 1, 110)), Queries((1, 1, 70)));

            using var cn = Open();
            // The purge mustn't fail on, or remove, a suggestion the collection still holds
            Execute(cn, "EXEC dbo.PurgeQueryStatements");
            Assert.AreEqual(1, Scalar("SELECT COUNT(*) FROM dbo.MissingIndexes WHERE InstanceID=@InstanceID", instanceID));
            // Still current, so the daily purge leaves it
            Execute(cn, "EXEC dbo.MissingIndexStats_Del @DaysToKeep = 1");
            Assert.AreEqual(1, Scalar("SELECT COUNT(*) FROM dbo.MissingIndexStats WHERE InstanceID=@InstanceID", instanceID));

            Execute(cn, $"EXEC dbo.MissingIndexStats_Del @InstanceID = {instanceID}, @DaysToKeep = 0; EXEC dbo.QueryStats_Del @InstanceID = {instanceID}, @DaysToKeep = 0");
            Assert.AreEqual(0, Scalar("SELECT COUNT(*) FROM dbo.MissingIndexes WHERE InstanceID=@InstanceID", instanceID));
            Assert.AreEqual(0, Scalar("SELECT COUNT(*) FROM dbo.MissingIndexStatsDaily WHERE InstanceID=@InstanceID", instanceID));
        }

        /// <summary>
        /// A suggestion no longer suggested is kept while it has daily history - checked by its latest day, so the purge
        /// needn't look through the history for it - and released for the dimension's purge once the last day is gone.
        /// </summary>
        [TestMethod]
        public async Task NoLongerSuggested_IsKeptUntilItsLastDayIsGone()
        {
            var instanceID = AddInstance();
            await ImportAsync(instanceID, T0, Stats(new Suggestion("T1", 1, 100)));
            Assert.IsNull(Scalar("SELECT LastActivityDate FROM dbo.MissingIndexStats WHERE InstanceID=@InstanceID", instanceID), "The baseline puts nothing on a day");
            await ImportAsync(instanceID, T0.AddHours(1), Stats(new Suggestion("T1", 1, 110)));
            await ImportAsync(instanceID, T0.AddDays(1), Stats(new Suggestion("T1", 1, 120)));
            // Not wanted since: no day's row, so the latest day stays
            await ImportAsync(instanceID, T0.AddDays(1).AddHours(1), Stats(new Suggestion("T1", 1, 120)));
            Assert.AreEqual(T0.Date.AddDays(1), Scalar("SELECT LastActivityDate FROM dbo.MissingIndexStats WHERE InstanceID=@InstanceID", instanceID));
            await ImportAsync(instanceID, T0.AddDays(1).AddHours(2), Stats());

            using var cn = Open();
            // Old enough for the dimension's purge, which must leave it while the collection holds it
            Execute(cn, $"UPDATE dbo.MissingIndexes SET FirstSeen = DATEADD(d, -2, SYSUTCDATETIME()) WHERE InstanceID = {instanceID}");
            const string purge = "EXEC dbo.MissingIndexStats_Del @DaysToKeep = 1; EXEC dbo.PurgeQueryStatements";

            Execute(cn, purge);
            Assert.AreEqual(1, Scalar("SELECT COUNT(*) FROM dbo.MissingIndexStats WHERE InstanceID=@InstanceID", instanceID), "Both days are still there");

            // The days age out oldest first
            Execute(cn, $"DELETE dbo.MissingIndexStatsDaily WHERE InstanceID = {instanceID} AND SnapshotDate = '{T0.Date:yyyyMMdd}'");
            Execute(cn, purge);
            Assert.AreEqual(1, Scalar("SELECT COUNT(*) FROM dbo.MissingIndexStats WHERE InstanceID=@InstanceID", instanceID), "The latest day is still there");

            Execute(cn, $"DELETE dbo.MissingIndexStatsDaily WHERE InstanceID = {instanceID}");
            Execute(cn, purge);
            Assert.AreEqual(0, Scalar("SELECT COUNT(*) FROM dbo.MissingIndexStats WHERE InstanceID=@InstanceID", instanceID));
            Assert.AreEqual(0, Scalar("SELECT COUNT(*) FROM dbo.MissingIndexes WHERE InstanceID=@InstanceID", instanceID));
        }

        /// <summary>
        /// The collection query against the server itself: it compiles on this version, returns the result sets in the
        /// order and with the columns the types bind them by, and finds a suggestion made for the purpose - which then
        /// imports.
        /// </summary>
        [TestMethod]
        public async Task CollectionQuery_FindsASuggestion_AndImportsIt()
        {
            using (var master = new SqlConnection(ConnectionStringFor("master")))
            {
                master.Open();
                Execute(master, $"CREATE DATABASE [{Target}]");
            }
            using (var target = new SqlConnection(ConnectionStringFor(Target)))
            {
                target.Open();
                Execute(target, @"CREATE TABLE dbo.Orders(OrderID INT IDENTITY PRIMARY KEY, CustomerID INT NOT NULL, Amount MONEY NOT NULL, Note CHAR(200) NOT NULL);
INSERT INTO dbo.Orders(CustomerID,Amount,Note) SELECT TOP (20000) ABS(CHECKSUM(NEWID())) % 1000, 1, 'x' FROM sys.all_columns a CROSS JOIN sys.all_columns b;");
                // A join, so the plan is fully optimized - a trivial plan records no missing index
                Execute(target, "SELECT COUNT(*) FROM dbo.Orders o JOIN dbo.Orders o2 ON o2.OrderID = o.OrderID WHERE o.CustomerID = 42 OPTION (RECOMPILE)");
            }

            var ds = new DataSet();
            using (var cn = new SqlConnection(ConnectionStringFor("master")))
            using (var cmd = new SqlCommand(SqlStrings.MissingIndexes, cn))
            {
                cmd.Parameters.AddWithValue("MaxQueriesPerIndex", 10);
                using var da = new SqlDataAdapter(cmd);
                da.Fill(ds);
            }
            Assert.AreEqual(MissingIndexTables.TableNames.Length, ds.Tables.Count);
            var stats = ds.Tables[0];
            var queries = ds.Tables[1];
            MissingIndexTables.ApplyFilter(stats, queries, DatabaseNameFilter.Parse(Target));
            var row = stats.Rows.Cast<DataRow>().Single();
            Assert.AreEqual("dbo", row["schema_name"]);
            Assert.AreEqual("Orders", row["object_name"]);
            Assert.AreEqual("[CustomerID]", row["equality_columns"]);

            var instanceID = AddInstance(Target);
            await DBImporter.UpdateMissingIndexesAsync(stats, queries, instanceID, DateTime.UtcNow, RepositoryConnectionString);
            Assert.AreEqual("Orders", Scalar("SELECT TableName FROM dbo.MissingIndexes WHERE InstanceID=@InstanceID", instanceID));
            if (queries.Rows.Count > 0)
            {
                Assert.AreEqual(queries.Rows.Count, Scalar("SELECT COUNT(*) FROM dbo.MissingIndexQueries WHERE InstanceID=@InstanceID", instanceID));
            }
        }

        private static List<DataRow> Report(int instanceID, bool stillSuggested) => ReportResults(instanceID, stillSuggested).Suggestions;

        private static (List<DataRow> Suggestions, List<DataRow> Queries) ReportResults(int instanceID, bool stillSuggested)
        {
            using var cn = Open();
            using var cmd = new SqlCommand("dbo.MissingIndexes_Get", cn) { CommandType = CommandType.StoredProcedure };
            var ids = new DataTable();
            ids.Columns.Add("ID", typeof(int));
            ids.Rows.Add(instanceID);
            cmd.Parameters.Add(new SqlParameter("InstanceIDs", SqlDbType.Structured) { TypeName = "dbo.IDs", Value = ids });
            cmd.Parameters.AddWithValue("FromDate", T0.AddDays(-1));
            cmd.Parameters.AddWithValue("ToDate", T0.AddDays(1));
            cmd.Parameters.AddWithValue("StillSuggested", stillSuggested);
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
