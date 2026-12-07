using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Data;

namespace DBADash.Test
{
    /// <summary>
    /// dbo.CustomReportFolder_Upd - where a report goes in the Reports folder of the tree.  A system report can have a default
    /// folder in the app (the index reports start out in Indexes), which applies where the report has no row: so NULL
    /// removes the row, sending the report back to its default, and an empty path is kept, holding it at the top level.
    /// Same server as <see cref="MessageAuthorizationSqlTests"/>: the <see cref="MessageAuthorizationSqlTests.ServerEnvironmentVariable"/>
    /// connection string, or LocalDB.  The database is dropped afterwards.
    /// </summary>
    [TestClass]
    [TestCategory("SqlServer")]
    public class ReportFolderSqlTests
    {
        private static readonly string? ServerConnectionString = Environment.GetEnvironmentVariable(MessageAuthorizationSqlTests.ServerEnvironmentVariable) is { Length: > 0 } cs ? cs : null;
        private static readonly string Repository = "DBADashReportFolderTest_" + Guid.NewGuid().ToString("N");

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
                using var cmd = new SqlCommand($"IF DB_ID('{Repository}') IS NOT NULL BEGIN ALTER DATABASE [{Repository}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Repository}]; END", master);
                cmd.ExecuteNonQuery();
            }
            catch (SqlException)
            {
                // Best effort
            }
        }

        private static void Save(string procedureName, string? folderPath)
        {
            using var cn = new SqlConnection(ConnectionStringFor(Repository));
            using var cmd = new SqlCommand("dbo.CustomReportFolder_Upd", cn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("SchemaName", "dbo");
            cmd.Parameters.AddWithValue("ProcedureName", procedureName);
            cmd.Parameters.AddWithValue("FolderPath", (object?)folderPath ?? DBNull.Value);
            cn.Open();
            cmd.ExecuteNonQuery();
        }

        /// <summary>The saved path, or null where the report has no row</summary>
        private static string? Saved(string procedureName)
        {
            using var cn = new SqlConnection(ConnectionStringFor(Repository));
            using var cmd = new SqlCommand("SELECT FolderPath FROM dbo.CustomReportFolder WHERE SchemaName = N'dbo' AND ProcedureName = @ProcedureName", cn);
            cmd.Parameters.AddWithValue("ProcedureName", procedureName);
            cn.Open();
            return cmd.ExecuteScalar() as string;
        }

        [TestMethod]
        public void Folder_IsSavedAndMoved()
        {
            Save("Folder_Report", " Performance/Waits ");
            Assert.AreEqual("Performance/Waits", Saved("Folder_Report"));
            Save("Folder_Report", "Indexes");
            Assert.AreEqual("Indexes", Saved("Folder_Report"));
        }

        [TestMethod]
        public void Null_RemovesTheRow_SoTheReportGoesBackToItsDefault()
        {
            Save("Null_Report", "Somewhere");
            Save("Null_Report", null);
            Assert.IsNull(Saved("Null_Report"));
        }

        [TestMethod]
        public void Empty_IsKept_SoAReportWithADefaultFolderStaysAtTheTopLevel()
        {
            Save("Empty_Report", "Indexes");
            Save("Empty_Report", "  ");
            Assert.AreEqual(string.Empty, Saved("Empty_Report"), "Blank is the top level, held there");
        }
    }
}
