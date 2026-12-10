using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Data;
using System.Threading.Tasks;

namespace DBADash.Test
{
    /// <summary>
    /// <see cref="TableValuedParameterFallback"/> against SQL Server: a table that's short of its table type's columns, as an older service
    /// sends to a newer repository, is imported with the missing columns as NULL - and refused as before where they can't be filled in
    /// safely.
    ///
    /// <para>Runs against the server in the <see cref="MessageAuthorizationSqlTests.ServerEnvironmentVariable"/> connection string, failing
    /// if it can't connect.  Without it, LocalDB is used and the tests are inconclusive if LocalDB isn't available.  Works in a new database
    /// that's dropped afterwards.</para>
    /// </summary>
    [TestClass]
    [TestCategory("SqlServer")]
    public class TableValuedParameterFallbackSqlTests
    {
        private static readonly string? ServerConnectionString = Environment.GetEnvironmentVariable(MessageAuthorizationSqlTests.ServerEnvironmentVariable) is { Length: > 0 } cs ? cs : null;
        private static readonly string Database = "DBADashTvpFallbackTest_" + Guid.NewGuid().ToString("N");

        private static string ConnectionString => ConnectionStringFor(Database);

        private static string ConnectionStringFor(string database)
        {
            var builder = ServerConnectionString == null
                // Long timeout: LocalDB stops when idle and the first connection starts it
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
                Execute("master", $"CREATE DATABASE {Quote(Database)}");
            }
            catch (SqlException ex) when (ServerConnectionString == null)
            {
                // A server given in the environment variable must be available - the tests fail rather than being skipped
                Assert.Inconclusive($"LocalDB isn't available: {ex.Message}");
            }

            /*
                Widget is the type as a newer repository has it: Code and Payload were added after Name, Payload in the middle.  Strict has a
                column that doesn't allow NULL.  Each proc returns what it was sent.
            */
            foreach (var sql in new[]
                     {
                         "CREATE SCHEMA Test",
                         """
                         CREATE TYPE dbo.Widget AS TABLE(
                             ID INT NOT NULL,
                             Payload VARBINARY(MAX) NULL,
                             Name NVARCHAR(128) NULL,
                             Code INT NULL
                         )
                         """,
                         """
                         CREATE TYPE dbo.Strict AS TABLE(
                             ID INT NOT NULL,
                             Required INT NOT NULL
                         )
                         """,
                         """
                         CREATE PROC Test.Widget_Upd(@Widget dbo.Widget READONLY, @Other dbo.Widget READONLY, @InstanceID INT)
                         AS
                         SELECT 'Widget' AS Source, ID, Payload, Name, Code FROM @Widget
                         UNION ALL
                         SELECT 'Other', ID, Payload, Name, Code FROM @Other
                         ORDER BY Source DESC, ID
                         """,
                         """
                         CREATE PROC dbo.Strict_Upd(@Strict dbo.Strict READONLY)
                         AS
                         SELECT ID, Required FROM @Strict
                         """
                     })
            {
                Execute(Database, sql);
            }
        }

        [ClassCleanup]
        public static void ClassCleanup()
        {
            SqlConnection.ClearAllPools();
            try
            {
                Execute("master", $"IF DB_ID({Literal(Database)}) IS NOT NULL BEGIN ALTER DATABASE {Quote(Database)} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {Quote(Database)}; END");
            }
            catch (SqlException) when (ServerConnectionString == null)
            {
                // LocalDB wasn't available, so there's nothing to drop
            }
        }

        /// <summary>The table as an older service sends it: ID and Name only.</summary>
        private static DataTable OldWidgets()
        {
            var dt = new DataTable("Widget");
            dt.Columns.Add("ID", typeof(int));
            dt.Columns.Add("Name", typeof(string));
            dt.Rows.Add(1, "one");
            dt.Rows.Add(2, "two");
            return dt;
        }

        [TestMethod]
        public async Task ShortTableIsImportedWithTheMissingColumnsAsNull()
        {
            var dt = OldWidgets();
            var rows = await ExecuteWidgetAsync(dt);

            Assert.HasCount(2, rows);
            Assert.AreEqual(1, rows[0]["ID"]);
            Assert.AreEqual("one", rows[0]["Name"], "Name is matched by name, though Payload was added ahead of it");
            Assert.AreEqual(DBNull.Value, rows[0]["Payload"], "varbinary sent as NULL - a string column wouldn't convert");
            Assert.AreEqual(DBNull.Value, rows[0]["Code"]);
            Assert.AreEqual("two", rows[1]["Name"]);
            // The table itself isn't changed: the same DataSet is imported into other repositories, which may be on another version
            Assert.HasCount(2, dt.Columns);
        }

        [TestMethod]
        public async Task OnlyTheShortTableIsFilledIn()
        {
            var full = new DataTable("Other");
            full.Columns.Add("ID", typeof(int));
            full.Columns.Add("Payload", typeof(byte[]));
            full.Columns.Add("Name", typeof(string));
            full.Columns.Add("Code", typeof(int));
            full.Rows.Add(10, new byte[] { 1, 2 }, "ten", 100);

            var rows = await ExecuteWidgetAsync(OldWidgets(), full);

            Assert.HasCount(3, rows);
            Assert.AreEqual("Other", rows[2]["Source"]);
            Assert.AreEqual("ten", rows[2]["Name"]);
            Assert.AreEqual(100, rows[2]["Code"]);
            CollectionAssert.AreEqual(new byte[] { 1, 2 }, (byte[])rows[2]["Payload"]);
        }

        [TestMethod]
        public async Task TableThatFitsIsSentAsItIs()
        {
            var full = new DataTable("Widget");
            full.Columns.Add("A", typeof(int));
            full.Columns.Add("B", typeof(byte[]));
            full.Columns.Add("C", typeof(string));
            full.Columns.Add("D", typeof(int));
            full.Rows.Add(1, null, "one", 5);

            // Bound by position, as always - the names only matter when columns are missing
            var rows = await ExecuteWidgetAsync(full);

            Assert.HasCount(1, rows);
            Assert.AreEqual("one", rows[0]["Name"]);
            Assert.AreEqual(5, rows[0]["Code"]);
        }

        [TestMethod]
        public async Task ColumnNotInTheTypeIsRefusedAsBefore()
        {
            // The names don't line up, so there's no telling where the type's other columns go
            var dt = new DataTable("Widget");
            dt.Columns.Add("ID", typeof(int));
            dt.Columns.Add("Description", typeof(string));
            dt.Rows.Add(1, "one");

            var ex = await Assert.ThrowsExactlyAsync<SqlException>(() => ExecuteWidgetAsync(dt));
            Assert.AreEqual(TableValuedParameterFallback.ColumnCountMismatchError, ex.Number);
        }

        [TestMethod]
        public async Task MissingColumnThatDoesNotAllowNullIsRefusedAsBefore()
        {
            var dt = new DataTable("Strict");
            dt.Columns.Add("ID", typeof(int));
            dt.Rows.Add(1);

            await using var cn = new SqlConnection(ConnectionString);
            await cn.OpenAsync();
            await using var cmd = new SqlCommand("dbo.Strict_Upd", cn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("Strict", dt);

            var ex = await Assert.ThrowsExactlyAsync<SqlException>(() => cmd.ExecuteNonQueryWithTvpFallbackAsync());
            Assert.AreEqual(TableValuedParameterFallback.ColumnCountMismatchError, ex.Number);
        }

        /// <summary>Runs Test.Widget_Upd through the fallback (as a reader, to see what arrived) and returns the rows it was sent.</summary>
        private static async Task<List<DataRow>> ExecuteWidgetAsync(DataTable widget, DataTable? other = null)
        {
            await using var cn = new SqlConnection(ConnectionString);
            await cn.OpenAsync();
            // Schema-qualified with a schema other than dbo, and parameter names without the @, as the importer sends them
            await using var cmd = new SqlCommand("Test.Widget_Upd", cn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("Widget", widget);
            if (other != null)
            {
                cmd.Parameters.AddWithValue("Other", other);
            }
            cmd.Parameters.AddWithValue("InstanceID", 1);

            await cmd.ExecuteNonQueryWithTvpFallbackAsync();

            // ExecuteNonQuery doesn't return the rows, so read them with the parameters as the fallback left them
            var result = new DataTable();
            using var da = new SqlDataAdapter(cmd);
            da.Fill(result);
            var rows = new List<DataRow>();
            foreach (DataRow r in result.Rows) rows.Add(r);
            return rows;
        }

        private static void Execute(string database, string sql)
        {
            using var cn = new SqlConnection(ConnectionStringFor(database));
            cn.Open();
            using var cmd = new SqlCommand(sql, cn);
            cmd.ExecuteNonQuery();
        }

        private static string Quote(string name) => "[" + name.Replace("]", "]]") + "]";

        private static string Literal(string value) => "N'" + value.Replace("'", "''") + "'";
    }
}
