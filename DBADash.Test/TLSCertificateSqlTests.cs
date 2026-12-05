using DBADash;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Data;
using System.Threading.Tasks;

namespace DBADash.Test
{
    /// <summary>
    /// The status of certificates by when they expire, and that it reaches the summary.  Same server as <see cref="MessageAuthorizationSqlTests"/>:
    /// the <see cref="MessageAuthorizationSqlTests.ServerEnvironmentVariable"/> connection string, or LocalDB.  The database is dropped afterwards.
    /// </summary>
    [TestClass]
    [TestCategory("SqlServer")]
    public class TLSCertificateSqlTests
    {
        private static readonly string? ServerConnectionString = Environment.GetEnvironmentVariable(MessageAuthorizationSqlTests.ServerEnvironmentVariable) is { Length: > 0 } cs ? cs : null;
        private static readonly string Repository = "DBADashTLSCertificateTest_" + Guid.NewGuid().ToString("N");
        private static string RepositoryConnectionString => ConnectionStringFor(Repository);
        private static readonly Dictionary<string, int> Instances = new();

        private static string ConnectionStringFor(string database)
        {
            var builder = ServerConnectionString == null
                ? new SqlConnectionStringBuilder { DataSource = @"(localdb)\MSSQLLocalDB", IntegratedSecurity = true, TrustServerCertificate = true, ConnectTimeout = 60 }
                : new SqlConnectionStringBuilder(ServerConnectionString);
            builder.InitialCatalog = database;
            return builder.ConnectionString;
        }

        [ClassInitialize]
        public static async Task ClassInitialize(TestContext _)
        {
            try
            {
                await using var master = new SqlConnection(ConnectionStringFor("master"));
                await master.OpenAsync();
            }
            catch (SqlException ex) when (ServerConnectionString == null)
            {
                Assert.Inconclusive($"LocalDB isn't available: {ex.Message}");
                return;
            }
            new DacpacUtility.DacpacService().ProcessDacPac(ConnectionStringFor("master"), Repository, MessageAuthorizationSqlTests.FindDacpac(), DBValidations.DBVersionStatusEnum.CreateDB);

            await AddCertificateAsync("Expired", -1);
            await AddCertificateAsync("Critical", 6);
            await AddCertificateAsync("Warning", 29);
            await AddCertificateAsync("OK", 31);
            await AddCertificateAsync("LongLife", 36500);
            await AddCertificateAsync("SelfGenerated", 5, selfGenerated: true);
            await AddCertificateAsync("Unavailable", null);
            await using var cn = new SqlConnection(RepositoryConnectionString);
            await cn.OpenAsync();
            Instances.Add("NotCollected", AddInstance(cn, "NotCollected"));
            Execute(cn, "EXEC dbo.Summary_Upd");
        }

        /// <summary>Imported as the service does</summary>
        private static async Task AddCertificateAsync(string name, int? daysRemaining, bool selfGenerated = false)
        {
            await using var cn = new SqlConnection(RepositoryConnectionString);
            await cn.OpenAsync();
            var instanceID = AddInstance(cn, name);
            Instances.Add(name, instanceID);

            var dt = new DataTable(TLSCertificateCollector.TableName);
            foreach (var column in new[] { "Subject", "Issuer" }) dt.Columns.Add(column, typeof(string));
            foreach (var column in new[] { "ValidFrom", "ValidTo" }) dt.Columns.Add(column, typeof(DateTime));
            dt.Columns.Add("Thumbprint", typeof(string));
            dt.Columns.Add("IsSelfGenerated", typeof(bool));
            dt.Columns.Add("UnavailableReason", typeof(string));
            if (daysRemaining == null)
            {
                dt.Rows.Add(null, null, null, null, null, false, "No TCP");
            }
            else
            {
                // An hour over, so the days don't change while the tests run
                dt.Rows.Add("CN=" + name, "CN=Issuer", DateTime.UtcNow.AddDays(-365), DateTime.UtcNow.AddDays(daysRemaining.Value).AddHours(1), new string('A', 40), selfGenerated, null);
            }
            await DBImporter.UpdateCollectionAsync(dt, instanceID, DateTime.UtcNow, RepositoryConnectionString);
        }

        private static int AddInstance(SqlConnection cn, string name)
        {
            using var cmd = new SqlCommand("INSERT INTO dbo.Instances(Instance,ConnectionID,EngineEdition,IsActive,UTCOffset) OUTPUT INSERTED.InstanceID VALUES(@Name,@Name,3,1,0)", cn);
            cmd.Parameters.AddWithValue("Name", name);
            return (int)cmd.ExecuteScalar()!;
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

        [TestMethod]
        [DataRow("Expired", 1, "Expired ")]
        [DataRow("Critical", 1, "(6 days): CN=Critical")]
        [DataRow("Warning", 2, "(29 days): CN=Warning")]
        [DataRow("OK", 4, "(31 days): CN=OK")]
        [DataRow("LongLife", 4, "(36500 days): CN=LongLife")]
        [DataRow("SelfGenerated", 3, "Self-signed")]
        [DataRow("Unavailable", 3, "No TCP")]
        [DataRow("NotCollected", 3, null)]
        public void SummaryStatus(string name, int status, string? description)
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            using var cmd = new SqlCommand("dbo.Summary_Get", cn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("InstanceIDs", Instances[name].ToString());
            cn.Open();
            using var rdr = cmd.ExecuteReader();
            Assert.IsTrue(rdr.Read());
            Assert.AreEqual(status, rdr.GetInt32(rdr.GetOrdinal("TLSCertificateStatus")));
            var actual = rdr["TLSCertificateStatusDescription"] as string;
            if (description == null) Assert.IsNull(actual);
            else StringAssert.Contains(actual, description);
        }

        [TestMethod]
        public void ReportHasSoonestToExpireFirst()
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            using var cmd = new SqlCommand("DECLARE @IDs dbo.IDs; INSERT INTO @IDs SELECT InstanceID FROM dbo.Instances; EXEC dbo.TLSCertificate_Get @InstanceIDs=@IDs", cn);
            using var rdr = cmd.ExecuteReader();
            var subjects = new List<string?>();
            while (rdr.Read()) subjects.Add(rdr["Subject"] as string);
            CollectionAssert.AreEqual(new[] { "CN=Expired", "CN=Critical", "CN=Warning", "CN=OK", "CN=LongLife", null, "CN=SelfGenerated" }, subjects);
        }

        private static void Execute(SqlConnection cn, string sql)
        {
            using var cmd = new SqlCommand(sql, cn) { CommandTimeout = 120 };
            cmd.ExecuteNonQuery();
        }
    }
}