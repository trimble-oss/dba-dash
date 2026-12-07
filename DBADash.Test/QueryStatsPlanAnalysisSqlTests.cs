using DBADash.QueryStats;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;

namespace DBADash.Test
{
    /// <summary>
    /// What the collector reads from query stats plans, through the repository: stored by dbo.QueryStats_Upd and
    /// dbo.QueryStatsPlan_Add, shown by dbo.QueryStats_Get, and removed with the plans.  Driven with the collector's
    /// own table shapes, so the table type and the procs are tested as the service calls them.
    /// </summary>
    [TestClass]
    [TestCategory("SqlServer")]
    public class QueryStatsPlanAnalysisSqlTests
    {
        private static readonly string? ServerConnectionString = Environment.GetEnvironmentVariable(MessageAuthorizationSqlTests.ServerEnvironmentVariable) is { Length: > 0 } cs ? cs : null;
        private static readonly string Database = "DBADashPlanAnalysisTest_" + Guid.NewGuid().ToString("N");
        private static string MasterConnectionString => ConnectionStringFor("master");
        private static string ConnectionString => ConnectionStringFor(Database);
        private static readonly DateTime Snapshot = DateTime.UtcNow.AddMinutes(-30);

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
                using var master = new SqlConnection(MasterConnectionString);
                master.Open();
            }
            catch (SqlException ex) when (ServerConnectionString == null)
            {
                Assert.Inconclusive($"LocalDB isn't available: {ex.Message}");
                return;
            }
            new DacpacUtility.DacpacService().ProcessDacPac(MasterConnectionString, Database, MessageAuthorizationSqlTests.FindDacpac(), DBValidations.DBVersionStatusEnum.CreateDB);
        }

        [ClassCleanup]
        public static void ClassCleanup()
        {
            try
            {
                SqlConnection.ClearAllPools();
                using var master = new SqlConnection(MasterConnectionString);
                master.Open();
                using var cmd = new SqlCommand($"IF DB_ID('{Database}') IS NOT NULL BEGIN ALTER DATABASE [{Database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Database}]; END", master);
                cmd.ExecuteNonQuery();
            }
            catch (SqlException)
            {
                // The server wasn't available - nothing to clean up
            }
        }

        [TestMethod]
        public void ImportStoresTheReadingAndTheMissingIndex()
        {
            var instanceId = CreateInstance();
            Import(instanceId, Snapshot, Statement("GetOrders", 0x11, MissingIndexPlan("[CustomerID]", 87.5, seek: true)));

            var plan = Single($"SELECT P.AnalysisVersion, P.MissingIndexCount, P.MaxMissingIndexImpact, P.HasImplicitConvertSeek, P.HasKeyLookup, P.CompileCPUms FROM dbo.QueryStatsPlans P JOIN dbo.QueryStatements S ON S.StatementID = P.StatementID WHERE S.InstanceID = {instanceId}");
            Assert.AreEqual((byte)PlanAnalysis.CurrentVersion, plan["AnalysisVersion"]);
            Assert.AreEqual((short)1, plan["MissingIndexCount"]);
            Assert.AreEqual(87.5f, plan["MaxMissingIndexImpact"]);
            Assert.AreEqual(true, plan["HasImplicitConvertSeek"]);
            Assert.AreEqual(false, plan["HasKeyLookup"]);
            Assert.AreEqual(7, plan["CompileCPUms"]);

            var index = Single($"SELECT M.SchemaName, M.TableName, M.EqualityColumns, M.InequalityColumns, M.IncludedColumns, MI.Impact, D.name AS DatabaseName FROM dbo.MissingIndexes M JOIN dbo.Databases D ON D.DatabaseID = M.DatabaseID JOIN dbo.QueryStatsPlanMissingIndexes MI ON MI.InstanceID = M.InstanceID AND MI.MissingIndexID = M.MissingIndexID WHERE M.InstanceID = {instanceId}");
            Assert.AreEqual("Sales", index["DatabaseName"]);
            Assert.AreEqual("dbo", index["SchemaName"]);
            Assert.AreEqual("Orders", index["TableName"]);
            Assert.AreEqual("[CustomerID]", index["EqualityColumns"]);
            Assert.AreEqual("[OrderDate]", index["InequalityColumns"]);
            Assert.AreEqual(DBNull.Value, index["IncludedColumns"]);
            Assert.AreEqual(87.5f, index["Impact"]);
        }

        [TestMethod]
        public void TableRowCount_IsTheLatestTableSizeCollection_ForTheMissingIndexScript()
        {
            var instanceId = CreateInstance();
            Import(instanceId, Snapshot, Statement("GetOrders", 0x15, MissingIndexPlan("[CustomerID]", 50)));
            var databaseId = Scalar($"SELECT DatabaseID FROM dbo.Databases WHERE InstanceID = {instanceId} AND name = N'Sales'");
            var objectId = Convert.ToInt64(Scalar($"INSERT dbo.DBObjects (DatabaseID, ObjectType, object_id, SchemaName, ObjectName, IsActive) OUTPUT INSERTED.ObjectID VALUES ({databaseId}, 'U', 101, N'dbo', N'Orders', 1)"));
            Execute($@"INSERT dbo.TableSize (InstanceID, DatabaseID, ObjectID, SnapshotDate, row_count, reserved_pages, used_pages, data_pages)
                      VALUES ({instanceId}, {databaseId}, {objectId}, DATEADD(DAY, -3, SYSUTCDATETIME()), 1000, 10, 10, 8),
                             ({instanceId}, {databaseId}, {objectId}, DATEADD(DAY, -1, SYSUTCDATETIME()), 1200, 12, 12, 9),
                             ({instanceId}, {databaseId}, {objectId}, DATEADD(DAY, -40, SYSUTCDATETIME()), 5, 1, 1, 1)");

            using var cn = new SqlConnection(ConnectionString);
            using var cmd = new SqlCommand("dbo.TableRowCount_Get", cn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("InstanceID", instanceId);
            cmd.Parameters.AddWithValue("DatabaseID", databaseId);
            cmd.Parameters.AddWithValue("SchemaName", "dbo");
            cmd.Parameters.AddWithValue("ObjectName", "Orders");
            cn.Open();
            using (var reader = cmd.ExecuteReader())
            {
                Assert.IsTrue(reader.Read());
                Assert.AreEqual(1200L, reader["row_count"], "the latest collection");
            }

            // A table the collection doesn't keep: no row
            cmd.Parameters["ObjectName"].Value = "Customers";
            using (var reader = cmd.ExecuteReader()) Assert.IsFalse(reader.Read());
        }

        [TestMethod]
        public void TwoPlansWantingTheSameIndexShareOneSuggestion()
        {
            var instanceId = CreateInstance();
            Import(instanceId, Snapshot,
                Statement("GetOrders", 0x21, MissingIndexPlan("[CustomerID]", 80)),
                Statement("GetOrderCount", 0x22, MissingIndexPlan("[CustomerID]", 60)),
                Statement("GetOrdersByStatus", 0x23, MissingIndexPlan("[Status]", 40)));

            Assert.AreEqual(2, Scalar($"SELECT COUNT(*) FROM dbo.MissingIndexes M JOIN dbo.Databases D ON D.DatabaseID = M.DatabaseID WHERE D.InstanceID = {instanceId}"));
            Assert.AreEqual(2, Scalar($"SELECT COUNT(*) FROM dbo.QueryStatsPlanMissingIndexes MI JOIN dbo.MissingIndexes M ON M.MissingIndexID = MI.MissingIndexID JOIN dbo.Databases D ON D.DatabaseID = M.DatabaseID WHERE D.InstanceID = {instanceId} AND M.EqualityColumns = N'[CustomerID]'"));
        }

        [TestMethod]
        public void APlanStoredWithoutAReadingIsReplacedByTheOneItsReadingIsOf()
        {
            var instanceId = CreateInstance();
            Import(instanceId, Snapshot, Statement("GetOrders", 0x31, null, plan: new byte[] { 1 }));
            Assert.AreEqual(DBNull.Value, StoredPlan(instanceId)["AnalysisVersion"]);

            // A day on, the collector sends the plan again - another compile, now with what it read from it
            Import(instanceId, Snapshot.AddMinutes(5), Statement("GetOrders", 0x31, MissingIndexPlan("[CustomerID]", 50), plan: new byte[] { 2 }));
            var plan = StoredPlan(instanceId);
            CollectionAssert.AreEqual(new byte[] { 2 }, (byte[])plan["query_plan_compressed"], "The plan the reading is of");
            Assert.AreEqual((short)1, plan["MissingIndexCount"]);
            AssertSameTime(Snapshot.AddMinutes(5), (DateTime)plan["CaptureDate"]);

            // And again within the week, at this version: nothing changes
            Import(instanceId, Snapshot.AddMinutes(10), Statement("GetOrders", 0x31, MissingIndexPlan("[CustomerID]", 70), plan: new byte[] { 3 }));
            plan = StoredPlan(instanceId);
            CollectionAssert.AreEqual(new byte[] { 2 }, (byte[])plan["query_plan_compressed"]);
            Assert.AreEqual(50f, plan["MaxMissingIndexImpact"]);
            Assert.AreEqual(1, Scalar($"SELECT COUNT(*) FROM dbo.QueryStatsPlanMissingIndexes MI JOIN dbo.QueryStatements S ON S.StatementID = MI.StatementID WHERE S.InstanceID = {instanceId}"));
        }

        [TestMethod]
        public void AWeekOldPlanIsReplacedWithItsReading()
        {
            var instanceId = CreateInstance();
            Import(instanceId, Snapshot, Statement("GetOrders", 0x32, MissingIndexPlan("[CustomerID]", 50), plan: new byte[] { 1 }));
            Execute($"UPDATE P SET CaptureDate = DATEADD(d, -8, P.CaptureDate) FROM dbo.QueryStatsPlans P JOIN dbo.QueryStatements S ON S.StatementID = P.StatementID WHERE S.InstanceID = {instanceId}");

            // The data has grown since: the same plan shape wants the index more, and wants another
            Import(instanceId, Snapshot.AddMinutes(5), Statement("GetOrders", 0x32, MissingIndexPlan("[Status]", 70), plan: new byte[] { 2 }));

            var plan = StoredPlan(instanceId);
            CollectionAssert.AreEqual(new byte[] { 2 }, (byte[])plan["query_plan_compressed"]);
            Assert.AreEqual(70f, plan["MaxMissingIndexImpact"]);
            AssertSameTime(Snapshot.AddMinutes(5), (DateTime)plan["CaptureDate"]);
            var suggestion = Single($"SELECT M.EqualityColumns, MI.Impact FROM dbo.QueryStatsPlanMissingIndexes MI JOIN dbo.MissingIndexes M ON M.InstanceID = MI.InstanceID AND M.MissingIndexID = MI.MissingIndexID WHERE MI.InstanceID = {instanceId}");
            Assert.AreEqual("[Status]", suggestion["EqualityColumns"], "The old plan's suggestion is replaced by the new one's");
            Assert.AreEqual(70f, suggestion["Impact"]);
        }

        [TestMethod]
        public void AnOlderVersionsReadingIsReplacedButNeverReplacesANewerOne()
        {
            var instanceId = CreateInstance();
            Import(instanceId, Snapshot, Statement("GetOrders", 0x33, AtVersion(MissingIndexPlan("[CustomerID]", 50)!, PlanAnalysis.CurrentVersion - 1), plan: new byte[] { 1 }));

            // A service with the current reading: the plan is replaced with its reading, however recent the old one is
            Import(instanceId, Snapshot.AddMinutes(5), Statement("GetOrders", 0x33, MissingIndexPlan("[CustomerID]", 60), plan: new byte[] { 2 }));
            var plan = StoredPlan(instanceId);
            CollectionAssert.AreEqual(new byte[] { 2 }, (byte[])plan["query_plan_compressed"]);
            Assert.AreEqual((byte)PlanAnalysis.CurrentVersion, plan["AnalysisVersion"]);

            // A service not yet upgraded sends it a week on: its older reading doesn't replace the newer one
            Execute($"UPDATE P SET CaptureDate = DATEADD(d, -8, P.CaptureDate) FROM dbo.QueryStatsPlans P JOIN dbo.QueryStatements S ON S.StatementID = P.StatementID WHERE S.InstanceID = {instanceId}");
            Import(instanceId, Snapshot.AddMinutes(10), Statement("GetOrders", 0x33, AtVersion(MissingIndexPlan("[CustomerID]", 90)!, PlanAnalysis.CurrentVersion - 1), plan: new byte[] { 3 }));
            plan = StoredPlan(instanceId);
            CollectionAssert.AreEqual(new byte[] { 2 }, (byte[])plan["query_plan_compressed"]);
            Assert.AreEqual(60f, plan["MaxMissingIndexImpact"]);
        }

        [TestMethod]
        public void APlanWithoutAReadingNeverReplacesOne()
        {
            var instanceId = CreateInstance();
            Import(instanceId, Snapshot, Statement("GetOrders", 0x34, MissingIndexPlan("[CustomerID]", 50), plan: new byte[] { 1 }));
            Execute($"UPDATE P SET CaptureDate = DATEADD(d, -8, P.CaptureDate) FROM dbo.QueryStatsPlans P JOIN dbo.QueryStatements S ON S.StatementID = P.StatementID WHERE S.InstanceID = {instanceId}");

            // An older service, which doesn't read plans: replacing the plan would leave its reading against another plan
            Import(instanceId, Snapshot.AddMinutes(5), Statement("GetOrders", 0x34, null, plan: new byte[] { 2 }));

            var plan = StoredPlan(instanceId);
            CollectionAssert.AreEqual(new byte[] { 1 }, (byte[])plan["query_plan_compressed"]);
            Assert.AreEqual(50f, plan["MaxMissingIndexImpact"]);
        }

        [TestMethod]
        public void AReadingThatIsNotXmlDoesNotFailTheImport()
        {
            var instanceId = CreateInstance();
            Import(instanceId, Snapshot,
                Statement("GetOrders", 0x91, "<PlanAnalysis Version=\"1\""),
                Statement("GetCustomers", 0x92, MissingIndexPlan("[CustomerID]", 50)));

            Assert.AreEqual(2, Scalar($"SELECT COUNT(*) FROM dbo.QueryStats WHERE InstanceID = {instanceId}"), "The statistics are stored");
            Assert.AreEqual(1, Scalar($"SELECT COUNT(*) FROM dbo.QueryStatsPlans P JOIN dbo.QueryStatements S ON S.StatementID = P.StatementID WHERE S.InstanceID = {instanceId} AND P.AnalysisVersion IS NOT NULL"),
                "The good reading is stored, the bad one left out");
        }

        [TestMethod]
        public void AnIndexInADatabaseDBADashDoesNotKnowIsCountedButNotStored()
        {
            var instanceId = CreateInstance();
            Import(instanceId, Snapshot, Statement("GetOrders", 0x41, MissingIndexPlan("[CustomerID]", 50, database: "Dropped")));

            Assert.AreEqual((short)1, Single($"SELECT P.MissingIndexCount FROM dbo.QueryStatsPlans P JOIN dbo.QueryStatements S ON S.StatementID = P.StatementID WHERE S.InstanceID = {instanceId}")["MissingIndexCount"]);
            Assert.AreEqual(0, Scalar($"SELECT COUNT(*) FROM dbo.QueryStatsPlanMissingIndexes MI JOIN dbo.QueryStatements S ON S.StatementID = MI.StatementID WHERE S.InstanceID = {instanceId}"));
        }

        [TestMethod]
        public void TheGridShowsTheReadingAndCanFilterToMissingIndexes()
        {
            var instanceId = CreateInstance();
            Import(instanceId, Snapshot,
                Statement("GetOrders", 0x51, MissingIndexPlan("[CustomerID]", 87.5, seek: true), workerTime: 3_000_000),
                Statement("GetCustomers", 0x52, PlanWithoutIndex(), workerTime: 1_000_000),
                Statement("GetProducts", 0x53, null, workerTime: 1_000_000),
                Statement("GetSuppliers", 0x54, null, workerTime: 1_000_000, sendPlan: false));

            var all = Grid(instanceId, missingIndexOnly: false);
            Assert.AreEqual(4, all.Rows.Count);
            Assert.AreEqual("{No plan captured}", Row(all, "dbo.GetSuppliers")["PlanWarnings"], "No plan stored, so nothing will ever be read");
            var orders = Row(all, "dbo.GetOrders");
            Assert.AreEqual(87.5, Convert.ToDouble(orders["MissingIndexImpact"]), 0.001);
            Assert.AreEqual("Missing index, Implicit conversion prevents seek", orders["PlanWarnings"]);
            Assert.AreEqual(DBNull.Value, Row(all, "dbo.GetCustomers")["PlanWarnings"], "Read, and nothing to say");
            Assert.AreEqual("{Not analysed}", Row(all, "dbo.GetProducts")["PlanWarnings"]);

            var filtered = Grid(instanceId, missingIndexOnly: true);
            Assert.AreEqual(1, filtered.Rows.Count);
            Assert.AreEqual(Convert.ToDouble(orders["PercentCPU"]), Convert.ToDouble(filtered.Rows[0]["PercentCPU"]), 0.001,
                "CPU % stays a share of all the instance's work");
        }

        [TestMethod]
        public void TheMissingIndexesResultRanksByBenefitAndLinksToTheQueries()
        {
            var instanceId = CreateInstance();
            Import(instanceId, Snapshot,
                Statement("GetOrders", 0xA1, MissingIndexPlan("[CustomerID]", 80), workerTime: 3_000_000),
                Statement("GetOrderCount", 0xA2, MissingIndexPlan("[CustomerID]", 50), workerTime: 1_000_000),
                // The highest impact, on a query that hardly ran
                Statement("GetOrdersByStatus", 0xA3, MissingIndexPlan("[Status]", 90), workerTime: 100_000),
                Statement("GetCustomers", 0xA4, PlanWithoutIndex(), workerTime: 5_000_000));

            var indexes = Results(instanceId).Tables[2];
            Assert.AreEqual(2, indexes.Rows.Count);

            var customer = indexes.Rows[0];
            Assert.AreEqual("[CustomerID]", customer["EqualityColumns"], "Ranked first: more work weighted by its impact");
            Assert.AreEqual("dbo.Orders", customer["TableName"]);
            Assert.AreEqual(3_000 * 0.8 + 1_000 * 0.5, Convert.ToDouble(customer["EstimatedBenefitCPUms"]), 0.01);
            Assert.AreEqual(4_000, Convert.ToDouble(customer["CPUms"]), 0.01, "Only the plans that wanted it");
            Assert.AreEqual(80, Convert.ToDouble(customer["MaxImpact"]), 0.001);
            Assert.AreEqual(2, Convert.ToInt32(customer["Statements"]));
            Assert.AreEqual(2, Convert.ToInt32(customer["Plans"]));
            Assert.AreEqual(1, Convert.ToInt32(customer["OtherSuggestionsOnTable"]), "The Status suggestion is on the same table");
            // The statement for the cell, after a USE, as the grid can list several databases; the link opens it advised
            // on.  The names apart, for the link to read the table's definition by.
            Assert.AreEqual("USE [Sales];\r\nCREATE NONCLUSTERED INDEX [IX_Orders_CustomerID_OrderDate] ON [dbo].[Orders] ([CustomerID], [OrderDate]);", customer["CreateIndex"]);
            Assert.AreEqual("dbo", customer["SchemaName"]);
            Assert.AreEqual("Orders", customer["ObjectName"]);
            Assert.AreEqual("[Status]", indexes.Rows[1]["EqualityColumns"]);

            // How old the readings are, on both grids
            AssertSameTime(Snapshot, (DateTime)customer["PlanCaptured"]);
            AssertSameTime(Snapshot, (DateTime)Row(Results(instanceId).Tables[0], "dbo.GetOrders")["PlanCaptured"]);

            // The Plan link opens the plan that gave the most of the benefit: GetOrders, 3s at 80% against 1s at 50%
            Assert.AreEqual("View", customer["ViewPlan"]);
            Assert.AreEqual("0x000000000000ABA1", customer["PlanHash"]);
            Assert.AreEqual(Scalar($"SELECT StatementID FROM dbo.QueryStatements WHERE InstanceID = {instanceId} AND ObjectName = N'GetOrders'"),
                customer["PlanStatementID"]);

            // The Queries link: only the statements with a plan that wanted it
            var queries = Results(instanceId, missingIndexId: Convert.ToInt32(customer["MissingIndexID"]));
            var names = queries.Tables[0].Rows.Cast<DataRow>().Select(r => (string)r["QueryName"]).OrderBy(n => n).ToArray();
            CollectionAssert.AreEqual(new[] { "dbo.GetOrderCount", "dbo.GetOrders" }, names);
            Assert.AreEqual(1, queries.Tables[2].Rows.Count, "Their plans wanted no other index");
        }

        /// <summary>
        /// The Missing Indexes report's Plan Queries count is the rows its link opens (dbo.QueryStats_Get @MissingIndexID)
        /// for the same window, whatever part of the window the statement ran in.  Times are minutes from 10:00, two days
        /// ago: the statement ran at each of <paramref name="ranAt"/>, and the window is [<paramref name="from"/>,
        /// <paramref name="to"/>], both ends included as the report has them.
        /// </summary>
        [TestMethod]
        [DataRow(new[] { 20 }, -60, 120, false, true, DisplayName = "In a whole hour of the window")]
        [DataRow(new[] { 20 }, 10, 50, false, true, DisplayName = "Inside a window shorter than an hour")]
        [DataRow(new[] { 20 }, 30, 120, false, false, DisplayName = "Before the window starts, in its first hour")]
        [DataRow(new[] { 20 }, 20, 120, false, true, DisplayName = "At the start of the window")]
        [DataRow(new[] { 20 }, -60, 20, false, true, DisplayName = "At the end of the window")]
        [DataRow(new[] { 20 }, -120, 15, false, false, DisplayName = "After the window ends, in its last hour")]
        [DataRow(new[] { 5, 20 }, -120, 15, false, true, DisplayName = "In the window's last hour, and again after it ends")]
        [DataRow(new[] { 20 }, -10, 25, false, true, DisplayName = "Short window across the hour, in its second hour")]
        [DataRow(new[] { 20 }, -10, 15, false, false, DisplayName = "Short window across the hour, after it ends")]
        [DataRow(new[] { 20 }, 10, 120, true, false, DisplayName = "In a part hour whose raw rows have aged out")]
        [DataRow(new[] { 20 }, -60, 120, true, true, DisplayName = "In a whole hour whose raw rows have aged out")]
        public void PlanQueriesCountsTheQueriesItsLinkLists(int[] ranAt, int from, int to, bool rawAgedOut, bool expected)
        {
            var hour = DateTime.UtcNow.Date.AddDays(-2).AddHours(10);
            var instanceId = CreateInstance();
            foreach (var minutes in ranAt)
            {
                Import(instanceId, hour.AddMinutes(minutes), Statement("GetOrders", 0xC1, MissingIndexPlan("[CustomerID]", 80), workerTime: 1_000_000));
            }
            if (rawAgedOut) Execute($"DELETE dbo.QueryStats WHERE InstanceID = {instanceId}");
            // Still suggested by the DMVs, so the report lists it
            Execute($"""
                INSERT INTO dbo.MissingIndexStats (InstanceID, MissingIndexID, index_handle, unique_compiles, user_seeks, user_scans, avg_total_user_cost, avg_user_impact, IsCurrent, FirstCollected, SnapshotDate)
                SELECT DISTINCT InstanceID, MissingIndexID, 1, 1, 1, 0, 1, 80, 1, SYSUTCDATETIME(), SYSUTCDATETIME()
                FROM dbo.QueryStatsPlanMissingIndexes
                WHERE InstanceID = {instanceId}
                """);
            var fromDate = hour.AddMinutes(from);
            var toDate = hour.AddMinutes(to);

            var suggestion = MissingIndexes(instanceId, fromDate, toDate).Rows.Cast<DataRow>().Single();
            var listed = Results(instanceId, missingIndexId: Convert.ToInt32(suggestion["MissingIndexID"]), fromDate: fromDate, toDate: toDate).Tables[0].Rows.Count;

            Assert.AreEqual(expected ? 1 : 0, listed, "The link's rows");
            Assert.AreEqual(expected ? 1 : DBNull.Value, suggestion["PlanStatements"], "The count, blank where the link lists nothing");
        }

        [TestMethod]
        public void MissingIndexPercentLinksToThePlanItIsFrom()
        {
            var instanceId = CreateInstance();
            // The same query in two procedures, under one plan shape: the busier one's compile wanted no index
            Import(instanceId, Snapshot,
                Statement("GetOrders", 0xB1, PlanWithoutIndex(), workerTime: 3_000_000, shapeId: 0xB0),
                Statement("GetOrdersCopy", 0xB2, MissingIndexPlan("[CustomerID]", 60), workerTime: 1_000_000, shapeId: 0xB0));
            var busier = Scalar($"SELECT StatementID FROM dbo.QueryStatements WHERE InstanceID = {instanceId} AND ObjectName = N'GetOrders'");
            var wanting = Scalar($"SELECT StatementID FROM dbo.QueryStatements WHERE InstanceID = {instanceId} AND ObjectName = N'GetOrdersCopy'");

            var family = Results(instanceId, groupBy: "Family").Tables[0];

            Assert.AreEqual(1, family.Rows.Count);
            var row = family.Rows[0];
            Assert.AreEqual(60, Convert.ToDouble(row["MissingIndexImpact"]), 0.001);
            Assert.AreEqual(busier, row["PlanStatementID"], "The row's plan is the busier statement's");
            Assert.AreEqual(wanting, row["MissingIndexStatementID"], "Missing Index % opens the plan the 60% is from");
            Assert.AreEqual("0x000000000000ABB0", row["MissingIndexPlanHash"]);
        }

        [TestMethod]
        public void SuggestionsThatDifferPastFourThousandCharactersAreKeptApart()
        {
            var instanceId = CreateInstance();
            var databaseId = Convert.ToInt32(Scalar($"SELECT DatabaseID FROM dbo.Databases WHERE InstanceID = {instanceId}"));

            // The lists together run past 4,000 characters, and differ only at the end
            Execute($"""
                INSERT INTO dbo.MissingIndexes (InstanceID, DatabaseID, SchemaName, TableName, EqualityColumns, InequalityColumns, IncludedColumns, FirstSeen)
                VALUES ({instanceId}, {databaseId}, N'dbo', N'Wide', N'[ID]', REPLICATE(N'i', 3000), REPLICATE(N'x', 2000) + N'1', SYSUTCDATETIME()),
                       ({instanceId}, {databaseId}, N'dbo', N'Wide', N'[ID]', REPLICATE(N'i', 3000), REPLICATE(N'x', 2000) + N'2', SYSUTCDATETIME());
                """);

            Assert.AreEqual(2, Scalar($"SELECT COUNT(DISTINCT ColumnsHash) FROM dbo.MissingIndexes WHERE InstanceID = {instanceId} AND TableName = N'Wide'"));
        }

        [TestMethod]
        public void APlanFetchedFromTheGridIsStoredWithItsReading()
        {
            var instanceId = CreateInstance();
            Import(instanceId, Snapshot, Statement("GetOrders", 0x61, null, sendPlan: false));
            var statementId = Convert.ToInt64(Scalar($"SELECT StatementID FROM dbo.QueryStatements WHERE InstanceID = {instanceId}"));

            using var cn = Open();
            using var cmd = new SqlCommand("dbo.QueryStatsPlan_Add", cn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.Add("@StatementID", SqlDbType.BigInt).Value = statementId;
            cmd.Parameters.Add("@query_plan_hash", SqlDbType.Binary, 8).Value = PlanHash(0x61);
            cmd.Parameters.Add("@query_plan_compressed", SqlDbType.VarBinary, -1).Value = new byte[] { 1, 2, 3 };
            cmd.Parameters.Add("@PlanAnalysis", SqlDbType.NVarChar, -1).Value = MissingIndexPlan("[CustomerID]", 25)!;
            cmd.ExecuteNonQuery();

            Assert.AreEqual(25f, Single($"SELECT MaxMissingIndexImpact FROM dbo.QueryStatsPlans WHERE StatementID = {statementId}")["MaxMissingIndexImpact"]);
            Assert.AreEqual(1, Scalar($"SELECT COUNT(*) FROM dbo.QueryStatsPlanMissingIndexes WHERE StatementID = {statementId}"));
        }

        [TestMethod]
        public void DeletingAnInstancesQueryStatsRemovesItsSuggestions()
        {
            var instanceId = CreateInstance();
            var otherInstanceId = CreateInstance();
            Import(instanceId, Snapshot, Statement("GetOrders", 0x71, MissingIndexPlan("[CustomerID]", 50)));
            Import(otherInstanceId, Snapshot, Statement("GetOrders", 0x71, MissingIndexPlan("[CustomerID]", 50)));

            Execute($"EXEC dbo.QueryStats_60MIN_Del @InstanceID = {instanceId}, @DaysToKeep = 0; EXEC dbo.QueryStats_Del @InstanceID = {instanceId}, @DaysToKeep = 0;");

            Assert.AreEqual(0, Scalar($"SELECT COUNT(*) FROM dbo.MissingIndexes WHERE InstanceID = {instanceId}"));
            Assert.AreEqual(1, Scalar($"SELECT COUNT(*) FROM dbo.MissingIndexes WHERE InstanceID = {otherInstanceId}"), "Another instance's suggestion is left alone");
            Assert.AreEqual(1, Scalar($"SELECT COUNT(*) FROM dbo.QueryStatsPlanMissingIndexes WHERE InstanceID = {otherInstanceId}"));
            Assert.AreEqual(0, Scalar($"SELECT COUNT(*) FROM dbo.QueryStatsPlans P WHERE NOT EXISTS (SELECT 1 FROM dbo.QueryStatements S WHERE S.StatementID = P.StatementID)"));
            Assert.AreEqual(0, Scalar("SELECT COUNT(*) FROM dbo.QueryStatsPlanMissingIndexes MI WHERE NOT EXISTS (SELECT 1 FROM dbo.QueryStatements S WHERE S.StatementID = MI.StatementID)"));
        }

        [TestMethod]
        public void ThePurgeRemovesOnlyOldSuggestionsNoPlanWants()
        {
            var instanceId = CreateInstance();
            Import(instanceId, Snapshot, Statement("GetOrders", 0x81, MissingIndexPlan("[CustomerID]", 50)));
            var databaseId = Convert.ToInt32(Scalar($"SELECT DatabaseID FROM dbo.Databases WHERE InstanceID = {instanceId}"));
            // Wanted by nothing: one a week old, and one stored a moment ago by an import that may not have committed
            Execute($"""
                INSERT INTO dbo.MissingIndexes (InstanceID, DatabaseID, SchemaName, TableName, EqualityColumns, FirstSeen)
                VALUES ({instanceId}, {databaseId}, N'dbo', N'Old', N'[ID]', DATEADD(d, -7, SYSUTCDATETIME())),
                       ({instanceId}, {databaseId}, N'dbo', N'New', N'[ID]', SYSUTCDATETIME());
                UPDATE dbo.MissingIndexes SET FirstSeen = DATEADD(d, -7, SYSUTCDATETIME()) WHERE DatabaseID = {databaseId} AND TableName = N'Orders';
                """);

            Execute("EXEC dbo.PurgeQueryStatements");

            // Counted rather than STRING_AGG, so the test runs against SQL 2016, which the repository supports
            Assert.AreEqual(0, Scalar($"SELECT COUNT(*) FROM dbo.MissingIndexes WHERE DatabaseID = {databaseId} AND TableName = N'Old'"), "Old and unused: purged");
            Assert.AreEqual(1, Scalar($"SELECT COUNT(*) FROM dbo.MissingIndexes WHERE DatabaseID = {databaseId} AND TableName = N'New'"), "Too new to be sure it's unused");
            Assert.AreEqual(1, Scalar($"SELECT COUNT(*) FROM dbo.MissingIndexes WHERE DatabaseID = {databaseId} AND TableName = N'Orders'"), "Still wanted by a plan");
        }

        [TestMethod]
        public void ImportStoresTheIndexesEachPlanReads_AndTheGridFiltersToThem()
        {
            var instanceId = CreateInstance();
            Import(instanceId, Snapshot,
                Statement("GetOrdersHinted", 0x91, HintedIndexPlan()),
                Statement("GetOrders", 0x92, MissingIndexPlan("[CustomerID]", 50)),
                Statement("GetCustomer", 0x93, PlanWithoutIndex()));

            var indexes = Rows($"""
                SELECT P.TableName, P.IndexName, S.ObjectName, QPI.IsSeek, QPI.IsScan, QPI.IsLookup, QPI.ForcedIndex, QPI.ForceSeek, D.name AS DatabaseName
                FROM dbo.PlanIndexes P
                JOIN dbo.Databases D ON D.DatabaseID = P.DatabaseID
                JOIN dbo.QueryStatsPlanIndexes QPI ON QPI.InstanceID = P.InstanceID AND QPI.PlanIndexID = P.PlanIndexID
                JOIN dbo.QueryStatements S ON S.StatementID = QPI.StatementID
                WHERE P.InstanceID = {instanceId}
                """);
            Assert.AreEqual(4, indexes.Count, "IX_Orders_Customer and PK_Orders for the hinted query, PK_Orders and PK_Customers for the others");
            Assert.AreEqual(3, Scalar($"SELECT COUNT(*) FROM dbo.PlanIndexes WHERE InstanceID = {instanceId}"), "PK_Orders once, for both plans reading it");
            var hinted = indexes.Single(r => (string)r["IndexName"] == "IX_Orders_Customer");
            Assert.AreEqual("Sales", hinted["DatabaseName"]);
            Assert.AreEqual(true, hinted["IsSeek"]);
            Assert.AreEqual(true, hinted["ForcedIndex"]);
            var lookup = indexes.Single(r => (string)r["IndexName"] == "PK_Orders" && (string)r["ObjectName"] == "GetOrdersHinted");
            Assert.AreEqual(true, lookup["IsLookup"]);
            Assert.AreEqual(false, lookup["ForcedIndex"]);
            Assert.AreEqual(true, indexes.Single(r => (string)r["IndexName"] == "PK_Orders" && (string)r["ObjectName"] == "GetOrders")["IsScan"]);

            var pkOrders = Convert.ToInt32(Scalar($"SELECT PlanIndexID FROM dbo.PlanIndexes WHERE InstanceID = {instanceId} AND IndexName = N'PK_Orders'"));
            var grid = Results(instanceId, planIndexId: pkOrders).Tables[0];
            CollectionAssert.AreEquivalent(new[] { "dbo.GetOrders", "dbo.GetOrdersHinted" },
                grid.Rows.Cast<DataRow>().Select(r => r["QueryName"] as string).Where(n => n != null && !n.StartsWith('{')).ToArray(),
                "Only the queries whose plans read the index: " + string.Join(", ", grid.Rows.Cast<DataRow>().Select(r => r["QueryName"])));

            // A week later, read again with a plan that reads another index: the plan's indexes are replaced
            Execute($"UPDATE P SET CaptureDate = DATEADD(d, -8, P.CaptureDate) FROM dbo.QueryStatsPlans P JOIN dbo.QueryStatements S ON S.StatementID = P.StatementID WHERE S.InstanceID = {instanceId}");
            Import(instanceId, Snapshot.AddMinutes(5), Statement("GetCustomer", 0x93, MissingIndexPlan("[CustomerID]", 50)));
            Assert.AreEqual(0, Scalar($"SELECT COUNT(*) FROM dbo.QueryStatsPlanIndexes QPI JOIN dbo.PlanIndexes P ON P.InstanceID = QPI.InstanceID AND P.PlanIndexID = QPI.PlanIndexID WHERE P.InstanceID = {instanceId} AND P.IndexName = N'PK_Customers'"));
        }

        [TestMethod]
        public void DeletingAnInstancesQueryStatsAndThePurgeRemoveThePlanIndexes()
        {
            var instanceId = CreateInstance();
            var otherInstanceId = CreateInstance();
            Import(instanceId, Snapshot, Statement("GetOrdersHinted", 0xA1, HintedIndexPlan()));
            Import(otherInstanceId, Snapshot, Statement("GetOrdersHinted", 0xA1, HintedIndexPlan()));
            var otherDatabaseId = Convert.ToInt32(Scalar($"SELECT DatabaseID FROM dbo.Databases WHERE InstanceID = {otherInstanceId}"));

            Execute($"EXEC dbo.QueryStats_60MIN_Del @InstanceID = {instanceId}, @DaysToKeep = 0; EXEC dbo.QueryStats_Del @InstanceID = {instanceId}, @DaysToKeep = 0;");
            Assert.AreEqual(0, Scalar($"SELECT COUNT(*) FROM dbo.PlanIndexes WHERE InstanceID = {instanceId}"));
            Assert.AreEqual(0, Scalar($"SELECT COUNT(*) FROM dbo.QueryStatsPlanIndexes WHERE InstanceID = {instanceId}"));
            Assert.AreEqual(2, Scalar($"SELECT COUNT(*) FROM dbo.QueryStatsPlanIndexes WHERE InstanceID = {otherInstanceId}"), "Another instance's are left alone");

            // Read by nothing: one a week old, and one stored a moment ago by an import that may not have committed
            Execute($"""
                INSERT INTO dbo.PlanIndexes (InstanceID, DatabaseID, SchemaName, TableName, IndexName, FirstSeen)
                VALUES ({otherInstanceId}, {otherDatabaseId}, N'dbo', N'Old', N'IX_Old', DATEADD(d, -7, SYSUTCDATETIME())),
                       ({otherInstanceId}, {otherDatabaseId}, N'dbo', N'New', N'IX_New', SYSUTCDATETIME());
                UPDATE dbo.PlanIndexes SET FirstSeen = DATEADD(d, -7, SYSUTCDATETIME()) WHERE InstanceID = {otherInstanceId};
                UPDATE dbo.PlanIndexes SET FirstSeen = SYSUTCDATETIME() WHERE InstanceID = {otherInstanceId} AND TableName = N'New';
                """);
            Execute("EXEC dbo.PurgeQueryStatements");
            Assert.AreEqual(0, Scalar($"SELECT COUNT(*) FROM dbo.PlanIndexes WHERE InstanceID = {otherInstanceId} AND TableName = N'Old'"), "Old and unread: purged");
            Assert.AreEqual(1, Scalar($"SELECT COUNT(*) FROM dbo.PlanIndexes WHERE InstanceID = {otherInstanceId} AND TableName = N'New'"), "Too new to be sure it's unread");
            Assert.AreEqual(2, Scalar($"SELECT COUNT(*) FROM dbo.PlanIndexes WHERE InstanceID = {otherInstanceId} AND TableName = N'Orders'"), "Still read by a plan");
        }

        // ------------------------------------------------------------------ helpers

        /// <summary>The reading of a plan seeking Sales.dbo.Orders by an index named in an INDEX hint, then looking up the clustered index</summary>
        private static string HintedIndexPlan() =>
            PlanAnalysis.Analyse("""
                <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan" Version="1.564" Build="16.0.4222.2">
                  <BatchSequence><Batch><Statements>
                    <StmtSimple StatementId="1" StatementText="SELECT 1" StatementType="SELECT" StatementSubTreeCost="0.1">
                      <QueryPlan CompileCPU="1">
                        <RelOp NodeId="0" PhysicalOp="Nested Loops" LogicalOp="Inner Join" EstimateRows="1" AvgRowSize="10" EstimatedTotalSubtreeCost="1">
                          <OutputList /><NestedLoops Optimized="0">
                            <RelOp NodeId="1" PhysicalOp="Index Seek" LogicalOp="Index Seek" EstimateRows="1" AvgRowSize="10" EstimatedTotalSubtreeCost="1">
                              <OutputList /><IndexScan Ordered="1" ForcedIndex="1" ForceSeek="0" ForceScan="0"><Object Database="[Sales]" Schema="[dbo]" Table="[Orders]" Index="[IX_Orders_Customer]" /></IndexScan>
                            </RelOp>
                            <RelOp NodeId="2" PhysicalOp="Clustered Index Seek" LogicalOp="Clustered Index Seek" EstimateRows="1" AvgRowSize="10" EstimatedTotalSubtreeCost="1">
                              <OutputList /><IndexScan Lookup="1" Ordered="1" ForcedIndex="1" ForceSeek="0" ForceScan="0"><Object Database="[Sales]" Schema="[dbo]" Table="[Orders]" Index="[PK_Orders]" /></IndexScan>
                            </RelOp>
                          </NestedLoops>
                        </RelOp>
                      </QueryPlan>
                    </StmtSimple>
                  </Statements></Batch></BatchSequence>
                </ShowPlanXML>
                """)!.ToXml();

        private static List<Dictionary<string, object>> Rows(string sql)
        {
            using var cn = Open();
            using var cmd = new SqlCommand(sql, cn);
            using var reader = cmd.ExecuteReader();
            var rows = new List<Dictionary<string, object>>();
            while (reader.Read())
            {
                rows.Add(Enumerable.Range(0, reader.FieldCount).ToDictionary(reader.GetName, reader.GetValue));
            }
            return rows;
        }

        private sealed record StatementRow(string ObjectName, byte Id, string? Analysis, long WorkerTime, bool SendPlan, byte[] Plan, byte ShapeId);

        /// <param name="shapeId">The query and plan hash, where it isn't the statement's own: the same query in two procedures</param>
        private static StatementRow Statement(string objectName, byte id, string? analysis, long workerTime = 1_000_000, bool sendPlan = true, byte[]? plan = null, byte? shapeId = null) =>
            new(objectName, id, analysis, workerTime, sendPlan, plan ?? new byte[] { 1, 2, 3 }, shapeId ?? id);

        private static byte[] PlanHash(byte id) => new byte[] { 0, 0, 0, 0, 0, 0, 0xAB, id };

        /// <summary>The instance's one stored plan, with its reading's columns.</summary>
        private static Dictionary<string, object> StoredPlan(int instanceId) =>
            Single($"SELECT P.* FROM dbo.QueryStatsPlans P JOIN dbo.QueryStatements S ON S.StatementID = P.StatementID WHERE S.InstanceID = {instanceId}");

        /// <summary>A reading as another version of the collector would have sent it.</summary>
        private static string AtVersion(string analysis, int version) =>
            analysis.Replace($"Version=\"{PlanAnalysis.CurrentVersion}\"", $"Version=\"{version}\"");

        /// <summary>The same time to the millisecond the repository keeps.</summary>
        private static void AssertSameTime(DateTime expected, DateTime actual) =>
            Assert.IsTrue(Math.Abs((expected - actual).TotalMilliseconds) < 1, $"Expected {expected:O}, was {actual:O}");

        /// <summary>The reading of a plan wanting an index on Sales.dbo.Orders, made by the collector's own reader.</summary>
        private static string? MissingIndexPlan(string equality, double impact, bool seek = false, string database = "Sales") =>
            PlanAnalysis.Analyse($"""
                <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan" Version="1.564" Build="16.0.4222.2">
                  <BatchSequence><Batch><Statements>
                    <StmtSimple StatementId="1" StatementText="SELECT 1" StatementType="SELECT" StatementSubTreeCost="3.5">
                      <QueryPlan CompileCPU="7" CompileTime="9" CompileMemory="512">
                        {(seek ? """<Warnings><PlanAffectingConvert ConvertIssue="Seek Plan" Expression="x" /></Warnings>""" : "")}
                        <MissingIndexes><MissingIndexGroup Impact="{impact.ToString(System.Globalization.CultureInfo.InvariantCulture)}">
                          <MissingIndex Database="[{database}]" Schema="[dbo]" Table="[Orders]">
                            <ColumnGroup Usage="EQUALITY"><Column Name="{equality}" ColumnId="2" /></ColumnGroup>
                            <ColumnGroup Usage="INEQUALITY"><Column Name="[OrderDate]" ColumnId="4" /></ColumnGroup>
                          </MissingIndex>
                        </MissingIndexGroup></MissingIndexes>
                        <RelOp NodeId="0" PhysicalOp="Clustered Index Scan" LogicalOp="Clustered Index Scan" EstimateRows="1" AvgRowSize="10" EstimatedTotalSubtreeCost="1">
                          <OutputList /><IndexScan Ordered="0"><Object Database="[Sales]" Schema="[dbo]" Table="[Orders]" Index="[PK_Orders]" /></IndexScan>
                        </RelOp>
                      </QueryPlan>
                    </StmtSimple>
                  </Statements></Batch></BatchSequence>
                </ShowPlanXML>
                """)!.ToXml();

        private static string PlanWithoutIndex() =>
            PlanAnalysis.Analyse("""
                <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan" Version="1.564" Build="16.0.4222.2">
                  <BatchSequence><Batch><Statements>
                    <StmtSimple StatementId="1" StatementText="SELECT 1" StatementType="SELECT" StatementSubTreeCost="0.1">
                      <QueryPlan CompileCPU="1">
                        <RelOp NodeId="0" PhysicalOp="Clustered Index Seek" LogicalOp="Clustered Index Seek" EstimateRows="1" AvgRowSize="10" EstimatedTotalSubtreeCost="1">
                          <OutputList /><IndexScan Ordered="1"><Object Database="[Sales]" Schema="[dbo]" Table="[Customers]" Index="[PK_Customers]" /></IndexScan>
                        </RelOp>
                      </QueryPlan>
                    </StmtSimple>
                  </Statements></Batch></BatchSequence>
                </ShowPlanXML>
                """)!.ToXml();

        private static int CreateInstance()
        {
            var name = "SQL_" + Guid.NewGuid().ToString("N")[..8];
            return Convert.ToInt32(Scalar($"""
                DECLARE @InstanceID INT
                INSERT INTO dbo.Instances(Instance,ConnectionID,IsActive,ShowInSummary,EngineEdition,UTCOffset,cpu_count) VALUES(N'{name}',N'{name}',1,1,3,0,4)
                SET @InstanceID = SCOPE_IDENTITY()
                INSERT INTO dbo.CollectionDates(InstanceID,Reference,SnapshotDate) VALUES(@InstanceID,'QueryStats',SYSUTCDATETIME())
                INSERT INTO dbo.Databases(InstanceID,name,database_id,create_date,compatibility_level,is_auto_close_on,is_master_key_encrypted_by_server,is_published,is_subscribed,is_merge_published,is_distributor,is_sync_with_backup,is_broker_enabled,is_date_correlation_on,IsActive,state,is_in_standby,recovery_model)
                VALUES(@InstanceID,N'Sales',5,DATEADD(d,-30,GETUTCDATE()),150,0,0,0,0,0,0,0,0,0,1,0,0,1)
                SELECT @InstanceID
                """));
        }

        /// <summary>One collection, as the service sends it: a first collection, so it is never refused as an overlap.</summary>
        private static void Import(int instanceId, DateTime snapshot, params StatementRow[] statements)
        {
            var stats = QueryStatsTables.GetQueryStatsSchema();
            foreach (var s in statements)
            {
                var row = stats.NewRow();
                row["StatementType"] = (byte)QueryStatsTables.StatementTypes.Module;
                row["database_name"] = "Sales";
                row["schema_name"] = "dbo";
                row["object_name"] = s.ObjectName;
                row["object_id"] = s.Id;
                row["sql_handle"] = new byte[] { 3, 0, 0, s.Id };
                row["statement_start_offset"] = 0;
                row["statement_end_offset"] = -1;
                row["query_hash"] = new byte[] { 0, 0, 0, 0, 0, 0, 0xCD, s.ShapeId };
                row["query_plan_hash"] = PlanHash(s.ShapeId);
                row["SnapshotDate"] = snapshot;
                row["PeriodTime"] = 300_000_000L;
                row["execution_count"] = 10L;
                row["total_worker_time"] = s.WorkerTime;
                row["total_elapsed_time"] = s.WorkerTime;
                row["total_logical_reads"] = 100L;
                row["total_logical_writes"] = 0L;
                row["total_physical_reads"] = 0L;
                row["total_clr_time"] = 0L;
                row["PlanCount"] = 1;
                row["IsCompile"] = false;
                row["IsOtherPlans"] = false;
                if (s.SendPlan) row["query_plan_compressed"] = s.Plan;
                if (s.SendPlan && s.Analysis != null) row["PlanAnalysis"] = s.Analysis;
                stats.Rows.Add(row);
            }

            var collection = QueryStatsTables.GetCollectionSchema();
            collection.Rows.Add(snapshot, 300_000_000L, statements.Length, statements.Length, 0, 0L, 0L, 0L,
                statements.Length, statements.Length, statements.Length, statements.Length, statements.Length, 0, 10, 10, true, false);

            using var cn = Open();
            using var cmd = new SqlCommand("dbo.QueryStats_Upd", cn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.Add(new SqlParameter("@QueryStats", SqlDbType.Structured) { TypeName = "dbo.QueryStats", Value = stats });
            cmd.Parameters.Add(new SqlParameter("@QueryStatsCollection", SqlDbType.Structured) { TypeName = "dbo.QueryStatsCollection", Value = collection });
            cmd.Parameters.Add("@InstanceID", SqlDbType.Int).Value = instanceId;
            cmd.Parameters.Add("@SnapshotDate", SqlDbType.DateTime2).Value = snapshot;
            cmd.ExecuteNonQuery();
        }

        private static DataTable Grid(int instanceId, bool missingIndexOnly) => Results(instanceId, missingIndexOnly).Tables[0];

        /// <summary>All of the grid's results: the queries, the collection quality and the missing indexes.</summary>
        private static DataSet Results(int instanceId, bool missingIndexOnly = false, int? missingIndexId = null, string groupBy = "Statement", int? planIndexId = null,
            DateTime? fromDate = null, DateTime? toDate = null)
        {
            var ids = new DataTable();
            ids.Columns.Add("ID", typeof(int));
            ids.Rows.Add(instanceId);
            using var cn = Open();
            using var cmd = new SqlCommand("dbo.QueryStats_Get", cn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.Add(new SqlParameter("@InstanceIDs", SqlDbType.Structured) { TypeName = "dbo.IDs", Value = ids });
            cmd.Parameters.Add("@FromDate", SqlDbType.DateTime2).Value = fromDate ?? Snapshot.AddHours(-1);
            cmd.Parameters.Add("@ToDate", SqlDbType.DateTime2).Value = toDate ?? DateTime.UtcNow;
            cmd.Parameters.Add("@GroupBy", SqlDbType.VarChar, 20).Value = groupBy;
            cmd.Parameters.Add("@MissingIndexOnly", SqlDbType.Bit).Value = missingIndexOnly;
            cmd.Parameters.Add("@MissingIndexID", SqlDbType.Int).Value = (object?)missingIndexId ?? DBNull.Value;
            cmd.Parameters.Add("@PlanIndexID", SqlDbType.Int).Value = (object?)planIndexId ?? DBNull.Value;
            var ds = new DataSet();
            using var da = new SqlDataAdapter(cmd);
            da.Fill(ds);
            return ds;
        }

        /// <summary>The Missing Indexes report's suggestions for a window</summary>
        private static DataTable MissingIndexes(int instanceId, DateTime fromDate, DateTime toDate)
        {
            var ids = new DataTable();
            ids.Columns.Add("ID", typeof(int));
            ids.Rows.Add(instanceId);
            using var cn = Open();
            using var cmd = new SqlCommand("dbo.MissingIndexes_Get", cn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.Add(new SqlParameter("@InstanceIDs", SqlDbType.Structured) { TypeName = "dbo.IDs", Value = ids });
            cmd.Parameters.Add("@FromDate", SqlDbType.DateTime2).Value = fromDate;
            cmd.Parameters.Add("@ToDate", SqlDbType.DateTime2).Value = toDate;
            var ds = new DataSet();
            using var da = new SqlDataAdapter(cmd);
            da.Fill(ds);
            return ds.Tables[0];
        }

        private static DataRow Row(DataTable dt, string queryName)
        {
            foreach (DataRow r in dt.Rows)
            {
                if (Equals(r["QueryName"], queryName)) return r;
            }
            Assert.Fail($"No row for {queryName}");
            return null!;
        }

        private static SqlConnection Open()
        {
            var cn = new SqlConnection(ConnectionString);
            cn.Open();
            return cn;
        }

        private static void Execute(string sql)
        {
            using var cn = Open();
            using var cmd = new SqlCommand(sql, cn);
            cmd.ExecuteNonQuery();
        }

        private static object Scalar(string sql)
        {
            using var cn = Open();
            using var cmd = new SqlCommand(sql, cn);
            return cmd.ExecuteScalar()!;
        }

        private static Dictionary<string, object> Single(string sql)
        {
            using var cn = Open();
            using var cmd = new SqlCommand(sql, cn);
            using var rdr = cmd.ExecuteReader();
            Assert.IsTrue(rdr.Read(), "No row: " + sql);
            var row = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < rdr.FieldCount; i++) row[rdr.GetName(i)] = rdr.GetValue(i);
            Assert.IsFalse(rdr.Read(), "More than one row: " + sql);
            return row;
        }
    }
}
