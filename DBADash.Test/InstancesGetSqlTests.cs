using DBADash;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Data;

namespace DBADash.Test
{
    /// <summary>
    /// dbo.Instances_Get builds its query dynamically - check it's valid for each level of tag grouping, alone and with every filter (the longest query).
    /// Same server as <see cref="MessageAuthorizationSqlTests"/>: the <see cref="MessageAuthorizationSqlTests.ServerEnvironmentVariable"/>
    /// connection string, or LocalDB.  The database is dropped afterwards.
    /// </summary>
    [TestClass]
    [TestCategory("SqlServer")]
    public class InstancesGetSqlTests
    {
        private static readonly string? ServerConnectionString = Environment.GetEnvironmentVariable(MessageAuthorizationSqlTests.ServerEnvironmentVariable) is { Length: > 0 } cs ? cs : null;
        private static readonly string Repository = "DBADashInstancesGetTest_" + Guid.NewGuid().ToString("N");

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
            Execute(Repository, "INSERT INTO dbo.Instances(Instance,ConnectionID,EngineEdition,IsActive,UTCOffset) VALUES(N'Active',N'Active',3,1,0),(N'Deleted',N'Deleted',3,0,0)");
        }

        [ClassCleanup]
        public static void ClassCleanup()
        {
            try
            {
                SqlConnection.ClearAllPools();
                Execute("master", $"IF DB_ID('{Repository}') IS NOT NULL BEGIN ALTER DATABASE [{Repository}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Repository}]; END");
            }
            catch (SqlException)
            {
                // The server wasn't available - nothing to clean up
            }
        }

        [TestMethod]
        [DataRow(0, false)]
        [DataRow(1, false)]
        [DataRow(2, false)]
        [DataRow(3, false)]
        [DataRow(0, true)]
        [DataRow(1, true)]
        [DataRow(2, true)]
        [DataRow(3, true)]
        public void GroupByTagLevels(int levels, bool allFilters)
        {
            using var cn = new SqlConnection(ConnectionStringFor(Repository));
            cn.Open();
            using var cmd = new SqlCommand("dbo.Instances_Get", cn) { CommandType = CommandType.StoredProcedure };
            for (var i = 1; i <= levels; i++)
            {
                cmd.Parameters.AddWithValue(i == 1 ? "GroupByTag" : "GroupByTag" + i, "Tag" + i);
            }
            if (allFilters)
            {
                cmd.Parameters.AddWithValue("IsAzure", false);
                cmd.Parameters.AddWithValue("SearchString", "%Act%");
                cmd.Parameters.AddWithValue("ConnectionID", "Active");
            }
            using var rdr = cmd.ExecuteReader();
            var instances = new List<string>();
            while (rdr.Read())
            {
                instances.Add((string)rdr["ConnectionID"]);
                for (var i = 1; i <= 3; i++)
                {
                    Assert.AreEqual(i <= levels ? "[N/A]" : (object)DBNull.Value, rdr[i == 1 ? "TagGroup" : "TagGroup" + i], $"Level {i}");
                }
            }
            CollectionAssert.AreEqual(new[] { "Active" }, instances, "Deleted instances are filtered out");
        }

        private static void Execute(string database, string sql)
        {
            using var cn = new SqlConnection(ConnectionStringFor(database));
            cn.Open();
            using var cmd = new SqlCommand(sql, cn);
            cmd.ExecuteNonQuery();
        }
    }
}
