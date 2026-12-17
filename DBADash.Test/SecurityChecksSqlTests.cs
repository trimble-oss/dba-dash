using DBADash.Reports;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace DBADash.Test
{
    /// <summary>
    /// The security health check from a real collection imported by DBImporter into a new repository: a database and logins set up with a
    /// problem for each of a range of checks, then the evaluation (SecurityCheck.Results_Upd), configuration (enabled, severity, threshold),
    /// exclusions, the report and the Summary read back.
    ///
    /// <para>The test logins are disabled and dropped afterwards.  One is a member of sysadmin, to test the checks for privileged logins.</para>
    ///
    /// <para>Same server as <see cref="MessageAuthorizationSqlTests"/>: the <see cref="MessageAuthorizationSqlTests.ServerEnvironmentVariable"/>
    /// connection string, or LocalDB.  The repository and the test database are dropped afterwards.</para>
    /// </summary>
    [TestClass]
    [TestCategory("SqlServer")]
    public class SecurityChecksSqlTests
    {
        private static readonly string? ServerConnectionString = Environment.GetEnvironmentVariable(MessageAuthorizationSqlTests.ServerEnvironmentVariable) is { Length: > 0 } cs ? cs : null;
        private static readonly string Suffix = Guid.NewGuid().ToString("N")[..8];
        private static readonly string Repository = "DBADashSecRepoTest_" + Suffix;
        private static readonly string ConnectionID = "SecurityTest_" + Suffix;
        private static readonly string TestDB = "DBADashSec" + Suffix;
        private static readonly string ContainedAG = "DBADashSecCAG" + Suffix;
        private static readonly string ContainedAGMsdb = ContainedAG + "_msdb";
        private const string ContainedAGMsdbUser = "AgentJobWriter";
        private static readonly string BlankPasswordLogin = $"DBADashSec{Suffix}_Blank";
        private static readonly string SamePasswordLogin = $"DBADashSec{Suffix}_Same";
        private static readonly string AdminLogin = $"DBADashSec{Suffix}_Admin";
        private static readonly string OrphanLogin = $"DBADashSec{Suffix}_Orphan";
        private static readonly string CommonPasswordLogin = $"DBADashSec{Suffix}_Common";
        private static readonly string NameVariantLogin = $"DBADashSec{Suffix}_Variant";
        private static readonly string CustomPasswordLogin = $"DBADashSec{Suffix}_Custom";
        private static readonly string CustomWord = $"Fabrikam{Suffix}";
        private static readonly string Sha1Login = $"DBADashSec{Suffix}_Sha1";
        private static readonly string PrivilegedLogin = $"DBADashSec{Suffix}_Privileged";
        private static readonly string[] Logins = { BlankPasswordLogin, SamePasswordLogin, AdminLogin, OrphanLogin, CommonPasswordLogin, NameVariantLogin, CustomPasswordLogin, Sha1Login, PrivilegedLogin };
        private static readonly string ExtendedProc = $"xp_DBADashSec{Suffix}";
        private static readonly string BackupCertificate = $"DBADashSec{Suffix}_BackupCert";
        private static readonly string TrustedAssemblyDescription = $"DBADashSec{Suffix}";
        /// <summary>A SHA-512 hash's length (64 bytes) - sys.trusted_assemblies doesn't check it's the hash of an assembly.</summary>
        private static readonly string TrustedAssemblyHash = "0x" + Suffix.ToUpperInvariant() + new string('A', 120);
        private static string MasterConnectionString => ConnectionStringFor("master");
        private static string RepositoryConnectionString => ConnectionStringFor(Repository);
        private static string TestDBConnectionString => ConnectionStringFor(TestDB);

        private static readonly CollectionType[] Collections =
        {
            CollectionType.Instance, CollectionType.ServerProperties, CollectionType.Databases, CollectionType.SysConfig, CollectionType.ServerPrincipals, CollectionType.ServerRoleMembers,
            CollectionType.ServerPermissions, CollectionType.DatabasePrincipals, CollectionType.DatabaseRoleMembers, CollectionType.DatabasePermissions,
            CollectionType.ServerServices, CollectionType.Backups, CollectionType.TLSCertificate, CollectionType.SecurityConfig
        };

        private static DataSet collected = new();
        private static int instanceID;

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
                await using var test = new SqlConnection(MasterConnectionString);
                await test.OpenAsync();
            }
            catch (SqlException ex) when (ServerConnectionString == null)
            {
                Assert.Inconclusive($"LocalDB isn't available: {ex.Message}");
                return;
            }
            new DacpacUtility.DacpacService().ProcessDacPac(MasterConnectionString, Repository, MessageAuthorizationSqlTests.FindDacpac(), DBValidations.DBVersionStatusEnum.CreateDB);
            CreateTestObjects();

            // The agent's own list of common passwords, added to the built-in one
            var weakPasswordsFile = WeakPasswords.FilePath;
            File.WriteAllText(weakPasswordsFile, $"# Test{Environment.NewLine}{CustomWord}{Environment.NewLine}");
            try
            {
                var collector = await DBCollector.CreateAsync(new DBADashSource(MasterConnectionString) { ConnectionID = ConnectionID }, "DBADashTest", disableRetry: true);
                await collector.CollectAsync(Collections);
                collected = collector.Data;
            }
            finally
            {
                File.Delete(weakPasswordsFile);
            }
            // A collection that fails is logged in the Errors table rather than thrown - fail here with the error, not in each test that reads the data
            if (!collected.Tables.Contains(SecurityConfigTables.TableNames[0]))
            {
                var errors = collected.Tables["Errors"]?.Rows.Cast<DataRow>().Select(r => $"{r["ErrorSource"]} ({r["ErrorContext"]}): {r["ErrorMessage"]}") ?? Enumerable.Empty<string>();
                Assert.Fail("The SecurityConfig collection failed.  Collection errors: " + string.Join(" | ", errors));
            }
            await new DBImporter(collected, RepositoryConnectionString, DBADashAgent.GetCurrent()).UpdateAsync();

            await using var repo = new SqlConnection(RepositoryConnectionString);
            await repo.OpenAsync();
            instanceID = (int)Scalar(repo, $"SELECT InstanceID FROM dbo.Instances WHERE ConnectionID = N'{ConnectionID}'");
            Execute(repo, "EXEC SecurityCheck.Results_Upd");
        }

        [ClassCleanup]
        public static void ClassCleanup()
        {
            SqlConnection.ClearAllPools();
            using var master = new SqlConnection(MasterConnectionString);
            try
            {
                master.Open();
            }
            catch (SqlException)
            {
                return; // The server wasn't available - nothing to clean up
            }

            // Each on its own, so one that fails doesn't leave the rest behind.  Logins in reverse: the privileged login has IMPERSONATE on the
            // sysadmin login, which can't be dropped until the permission is gone.
            var statements = new[] { Repository, TestDB, ContainedAGMsdb }
                .Select(db => $"IF DB_ID('{db}') IS NOT NULL BEGIN ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]; END")
                .Append($"IF EXISTS(SELECT 1 FROM msdb.sys.database_principals WHERE name = N'{PrivilegedLogin}') EXEC msdb.sys.sp_executesql N'DROP USER [{PrivilegedLogin}]'")
                .Concat(Enumerable.Reverse(Logins).Select(login => $"IF SUSER_ID(N'{login}') IS NOT NULL DROP LOGIN [{login}]"))
                .Append($"IF OBJECT_ID(N'master.dbo.{ExtendedProc}') IS NOT NULL EXEC master.sys.sp_dropextendedproc N'{ExtendedProc}'")
                .Append($"IF CERT_ID(N'{BackupCertificate}') IS NOT NULL DROP CERTIFICATE [{BackupCertificate}]")
                .Append($"EXEC msdb.dbo.sp_delete_database_backuphistory @database_name = N'{TestDB}'")
                .Append($"IF OBJECT_ID('sys.trusted_assemblies') IS NOT NULL EXEC sp_executesql N'IF EXISTS(SELECT 1 FROM sys.trusted_assemblies WHERE hash = {TrustedAssemblyHash}) EXEC sys.sp_drop_trusted_assembly {TrustedAssemblyHash}'");
            var failures = new List<string>();
            foreach (var sql in statements)
            {
                try
                {
                    Execute(master, sql);
                }
                catch (SqlException ex)
                {
                    failures.Add(ex.Message);
                }
            }
            if (failures.Count > 0)
            {
                Assert.Fail("Cleanup failed: " + string.Join(" | ", failures));
            }
        }

        /// <summary>
        /// A TRUSTWORTHY database owned by the (sysadmin) test account with ownership chaining, guest access, an orphaned user, weak keys and a
        /// permission granted to public.  SQL logins with a blank password, a password that's the login name and a sysadmin without
        /// password expiration.  Compatibility level 120 allows the deprecated key algorithms to be created.
        /// </summary>
        private static void CreateTestObjects()
        {
            using (var master = new SqlConnection(MasterConnectionString))
            {
                master.Open();
                Execute(master, $"CREATE DATABASE [{TestDB}]");
                Execute(master, $"ALTER DATABASE [{TestDB}] SET TRUSTWORTHY ON, DB_CHAINING ON");
                Execute(master, $"ALTER DATABASE [{TestDB}] SET COMPATIBILITY_LEVEL = 120");
                Execute(master, $"CREATE LOGIN [{BlankPasswordLogin}] WITH PASSWORD = N'', CHECK_POLICY = OFF; ALTER LOGIN [{BlankPasswordLogin}] DISABLE;");
                Execute(master, $"CREATE LOGIN [{SamePasswordLogin}] WITH PASSWORD = N'{SamePasswordLogin}', CHECK_POLICY = OFF; ALTER LOGIN [{SamePasswordLogin}] DISABLE;");
                // The logins the common password checks are tested with have SHA-512 hashes (version 2), as on SQL 2012 to 2022.  SQL 2025 hashes a new password
                // with PBKDF2 (version 3), which isn't tried against the list - the blank and same-as-name logins get the server's own hash, so that's covered too.
                Execute(master, CreateHashedLogin(AdminLogin, $"{Guid.NewGuid()}aA1!", 2, "CHECK_POLICY = ON, CHECK_EXPIRATION = OFF") + $"; ALTER SERVER ROLE [sysadmin] ADD MEMBER [{AdminLogin}];");
                Execute(master, $"CREATE LOGIN [{OrphanLogin}] WITH PASSWORD = N'{Guid.NewGuid()}aA1!'; ALTER LOGIN [{OrphanLogin}] DISABLE;");
                Execute(master, CreateHashedLogin(CommonPasswordLogin, "Welcome123!", 2, "CHECK_POLICY = OFF"));
                Execute(master, CreateHashedLogin(NameVariantLogin, $"{NameVariantLogin.ToLowerInvariant()}123", 2, "CHECK_POLICY = OFF"));
                Execute(master, CreateHashedLogin(CustomPasswordLogin, $"{CustomWord.ToLowerInvariant()}123", 2, "CHECK_POLICY = OFF"));
                // A login created before SQL 2012 has a SHA-1 hash (version 0x0100), which can still be created with HASHED
                Execute(master, CreateHashedLogin(Sha1Login, $"{Guid.NewGuid()}aA1!", 1, "CHECK_POLICY = OFF"));
                // Can act as a sysadmin (critical), add linked servers and is a member of setupadmin.  The sysadmin's own ALTER ANY LOGIN isn't reported.
                Execute(master, $@"CREATE LOGIN [{PrivilegedLogin}] WITH PASSWORD = N'{Guid.NewGuid()}aA1!'; ALTER LOGIN [{PrivilegedLogin}] DISABLE;
GRANT IMPERSONATE ON LOGIN::[{AdminLogin}] TO [{PrivilegedLogin}];
GRANT ALTER ANY LINKED SERVER TO [{PrivilegedLogin}];
ALTER SERVER ROLE [setupadmin] ADD MEMBER [{PrivilegedLogin}];
GRANT ALTER ANY LOGIN TO [{AdminLogin}];");
                Execute(master, $"USE msdb; CREATE USER [{PrivilegedLogin}] FOR LOGIN [{PrivilegedLogin}]; ALTER ROLE [db_ddladmin] ADD MEMBER [{PrivilegedLogin}]; ALTER ROLE [SQLAgentOperatorRole] ADD MEMBER [{PrivilegedLogin}]; ALTER ROLE [db_ssisadmin] ADD MEMBER [{PrivilegedLogin}]; ALTER ROLE [dc_admin] ADD MEMBER [{PrivilegedLogin}];");
                Execute(master, $"EXEC master.sys.sp_addextendedproc N'{ExtendedProc}', N'dbadashtest.dll'");
                // SQL 2017+
                Execute(master, $"IF OBJECT_ID('sys.sp_add_trusted_assembly') IS NOT NULL EXEC sys.sp_add_trusted_assembly {TrustedAssemblyHash}, N'{TrustedAssemblyDescription}'");
                // A certificate that has encrypted a backup, with no backup of its own.  Express (LocalDB) can't encrypt backups, so the backup history is
                // marked as if it had been encrypted with the certificate.
                Execute(master, $@"USE master;
CREATE CERTIFICATE [{BackupCertificate}] ENCRYPTION BY PASSWORD = N'{Guid.NewGuid()}aA1!' WITH SUBJECT = N'DBA Dash test';
BACKUP DATABASE [{TestDB}] TO DISK = N'NUL' WITH COPY_ONLY;
UPDATE msdb.dbo.backupset
SET encryptor_thumbprint = (SELECT thumbprint FROM master.sys.certificates WHERE name = N'{BackupCertificate}'), encryptor_type = N'CERTIFICATE', key_algorithm = N'aes_256'
WHERE backup_set_id = (SELECT MAX(backup_set_id) FROM msdb.dbo.backupset WHERE database_name = N'{TestDB}');");
            }
            using var cn = new SqlConnection(TestDBConnectionString);
            cn.Open();
            Execute(cn, "GRANT CONNECT TO guest");
            Execute(cn, $"CREATE USER [{OrphanLogin}] FOR LOGIN [{OrphanLogin}]");
            Execute(cn, "CREATE ASYMMETRIC KEY WeakAsymmetricKey WITH ALGORITHM = RSA_1024 ENCRYPTION BY PASSWORD = N'Pa55word!Pa55word!'");
            Execute(cn, "CREATE SYMMETRIC KEY WeakSymmetricKey WITH ALGORITHM = TRIPLE_DES ENCRYPTION BY PASSWORD = N'Pa55word!Pa55word!'");
            Execute(cn, "CREATE TABLE dbo.PublicTable(ID INT, Name INT); GRANT SELECT ON dbo.PublicTable TO public; GRANT UPDATE ON dbo.PublicTable(ID) TO public; GRANT UPDATE ON dbo.PublicTable(Name) TO public;");
            using var master2 = new SqlConnection(MasterConnectionString);
            master2.Open();
            Execute(master2, $"DROP LOGIN [{OrphanLogin}]");

            // Named as a contained AG's msdb is on the instance, and set up as msdb is: TRUSTWORTHY, DB_CHAINING, guest access and permissions granted to public
            Execute(master2, $"CREATE DATABASE [{ContainedAGMsdb}]");
            Execute(master2, $"ALTER DATABASE [{ContainedAGMsdb}] SET TRUSTWORTHY ON, DB_CHAINING ON");
            using var agMsdb = new SqlConnection(ConnectionStringFor(ContainedAGMsdb));
            agMsdb.Open();
            Execute(agMsdb, "GRANT CONNECT TO guest");
            Execute(agMsdb, "CREATE TABLE dbo.AgentTable(ID INT); GRANT SELECT ON dbo.AgentTable TO public;");
            Execute(agMsdb, $"CREATE USER [{ContainedAGMsdbUser}] WITHOUT LOGIN; ALTER ROLE db_datawriter ADD MEMBER [{ContainedAGMsdbUser}];");
        }

        /// <summary>
        /// A disabled SQL login created from a password hash of the given version: 1 SHA-1 (before SQL 2012), 2 SHA-512 (SQL 2012 to 2022).  The hash is the
        /// version, a 4 byte salt, then the hash of the UTF-16 password followed by the salt.  Every version accepts these with HASHED.
        /// </summary>
        private static string CreateHashedLogin(string login, string password, byte version, string options) => $@"
DECLARE @Salt VARBINARY(4) = CRYPT_GEN_RANDOM(4);
DECLARE @Hash VARBINARY(70) = {(version == 1 ? "0x0100" : "0x0200")} + @Salt + HASHBYTES('{(version == 1 ? "SHA1" : "SHA2_512")}', CAST(N'{password}' AS VARBINARY(MAX)) + @Salt);
DECLARE @SQL NVARCHAR(MAX) = N'CREATE LOGIN [{login}] WITH PASSWORD = ' + CONVERT(VARCHAR(200), @Hash, 1) + N' HASHED, {options}; ALTER LOGIN [{login}] DISABLE;';
EXEC(@SQL);";

        /// <summary>
        /// Table-valued parameters bind by ordinal, so a column out of place in the collection query or its user defined type would be
        /// imported into the wrong column - possibly without an error.  The names have to line up as well as the count.
        /// </summary>
        [TestMethod]
        public void CollectionColumnsMatchTableTypes()
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            foreach (var tableName in SecurityConfigTables.TableNames)
            {
                Assert.IsTrue(collected.Tables.Contains(tableName), $"{tableName} collected");
                var typeColumns = new List<string>();
                using var cmd = new SqlCommand(@"
SELECT c.name
FROM sys.table_types tt
JOIN sys.columns c ON c.object_id = tt.type_table_object_id
WHERE tt.name = @name
AND tt.schema_id = SCHEMA_ID('dbo')
ORDER BY c.column_id", cn);
                cmd.Parameters.AddWithValue("name", tableName);
                using (var rdr = cmd.ExecuteReader())
                {
                    while (rdr.Read()) typeColumns.Add(rdr.GetString(0));
                }
                var collectedColumns = collected.Tables[tableName]!.Columns.Cast<DataColumn>().Select(c => c.ColumnName).ToList();
                CollectionAssert.AreEqual(typeColumns, collectedColumns, $"{tableName}: collection [{string.Join(",", collectedColumns)}] vs type [{string.Join(",", typeColumns)}]");
            }
        }

        [TestMethod]
        public void InstanceConfigCollected()
        {
            var config = Query($"SELECT * FROM SecurityCheck.InstanceConfig WHERE InstanceID = {instanceID}").Rows.Cast<DataRow>().Single();
            Assert.AreEqual(true, config["IsSysAdmin"], "The tests run as sysadmin");
            Assert.AreEqual(true, config["HasControlServer"]);
            Assert.AreEqual(true, config["CanViewServerState"]);
        }

        /// <summary>The password hashes are compared on the instance - only whether they match is collected.</summary>
        [TestMethod]
        public void WeakPasswordsCollected()
        {
            var logins = Query($"SELECT * FROM SecurityCheck.SQLLogins WHERE InstanceID = {instanceID}").Rows.Cast<DataRow>().ToDictionary(r => (string)r["name"]);
            Assert.AreEqual(true, logins[BlankPasswordLogin]["is_password_blank"]);
            Assert.AreEqual(false, logins[BlankPasswordLogin]["is_password_login_name"]);
            Assert.AreEqual(true, logins[SamePasswordLogin]["is_password_login_name"]);
            Assert.AreEqual(false, logins[SamePasswordLogin]["is_password_blank"]);
            Assert.AreEqual(false, logins[AdminLogin]["is_password_blank"]);
            Assert.AreEqual(false, logins[AdminLogin]["is_password_login_name"]);
            Assert.AreEqual(true, logins[AdminLogin]["is_disabled"]);
            Assert.AreEqual(false, logins[AdminLogin]["is_password_common"]);
            Assert.AreEqual(true, logins[CommonPasswordLogin]["is_password_common"], "On the built-in list");
            Assert.AreEqual(true, logins[NameVariantLogin]["is_password_common"], "The login name in lower case with 123");
            Assert.AreEqual(true, logins[CustomPasswordLogin]["is_password_common"], "A variant of a word in WeakPasswords.txt");
            Assert.AreEqual(false, logins[CommonPasswordLogin]["is_password_login_name"]);
            Assert.IsFalse(collected.Tables[SecurityConfigTables.SQLLoginsTableName]!.Columns.Contains("password_hash"), "Password hashes aren't collected");
        }

        [TestMethod]
        public void EveryCheckHasAResult()
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            var checks = (int)Scalar(cn, "SELECT COUNT(*) FROM SecurityCheck.Checks");
            Assert.IsTrue(checks > 50, $"Checks seeded by the post deployment script: {checks}");
            Assert.AreEqual(checks, (int)Scalar(cn, $"SELECT COUNT(*) FROM SecurityCheck.Results WHERE InstanceID = {instanceID}"));
            Assert.AreEqual(0, (int)Scalar(cn, $"SELECT COUNT(*) FROM SecurityCheck.Results WHERE InstanceID = {instanceID} AND Result = 'Unknown' AND (ResultDetails LIKE N'Waiting for%' OR ResultDetails LIKE N'The % collection %')"),
                "Every collection the checks read is running");
        }

        /// <summary>A check whose data is missing or out of date is Unknown, saying which collection and why, rather than passing or failing on it.</summary>
        [TestMethod]
        public void CollectionsNotRunning()
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            using var tran = cn.BeginTransaction();
            Execute(cn, tran, $@"
UPDATE dbo.Instances SET CollectionsPausedUntil = NULL WHERE InstanceID = {instanceID};
DELETE dbo.ScheduleInfo WHERE InstanceID = {instanceID} AND Reference IN('SecurityConfig', 'ServerPermissions', 'SysConfig', 'Databases');
INSERT INTO dbo.ScheduleInfo(InstanceID, Reference, Schedule, RunOnServiceStart, MaxIntervalMinutes, IsInstanceOverride, SnapshotDate)
VALUES({instanceID}, 'SecurityConfig', '', 0, NULL, 1, SYSUTCDATETIME()),
	({instanceID}, 'ServerPermissions', '', 0, NULL, 1, SYSUTCDATETIME()),
	({instanceID}, 'SysConfig', '0 * * * *', 1, 60, 1, SYSUTCDATETIME()),
	({instanceID}, 'Databases', '0 * * * *', 1, 60, 1, SYSUTCDATETIME());
DELETE dbo.CollectionDatesThresholds WHERE Reference = 'SysConfig';
DELETE dbo.CollectionDates WHERE InstanceID = {instanceID} AND Reference IN('ServerPermissions', 'Databases');
UPDATE dbo.CollectionDates SET SnapshotDate = '20260101 10:30', HeartbeatDate = NULL WHERE InstanceID = {instanceID} AND Reference = 'SysConfig';
DECLARE @IDs dbo.IDs;
INSERT INTO @IDs(ID) VALUES({instanceID});
EXEC SecurityCheck.Results_Upd @InstanceIDs = @IDs, @Force = 1;");
            var results = new DataTable();
            using (var cmd = new SqlCommand($"SELECT R.CheckID, R.Result, R.ResultDetails, R.FindingCount, C.Collections FROM SecurityCheck.Results R JOIN SecurityCheck.Checks C ON C.CheckID = R.CheckID WHERE R.InstanceID = {instanceID}", cn, tran))
            {
                new SqlDataAdapter(cmd).Fill(results);
            }
            tran.Rollback();
            var byCheck = results.Rows.Cast<DataRow>().ToDictionary(r => (int)r["CheckID"]);
            var securityConfigDate = (DateTime)Scalar(cn, $"SELECT SnapshotDate FROM dbo.CollectionDates WHERE InstanceID = {instanceID} AND Reference = 'SecurityConfig'");

            var check35 = byCheck[35]; /* SecurityConfig,ServerRoleMembers,ServerPermissions */
            Assert.AreEqual("Unknown", check35["Result"]);
            Assert.AreEqual($"The SecurityConfig collection is disabled - last collected {securityConfigDate:yyyy-MM-dd HH:mm} UTC.  The ServerPermissions collection isn't enabled.", check35["ResultDetails"]);
            Assert.AreEqual(0, check35["FindingCount"], "Not checked against the old data");

            bool Reads(DataRow r, string collection) => r["Collections"] is string c && $",{c.Replace(" ", "")},".Contains($",{collection},");
            var notManualOrNA = results.Rows.Cast<DataRow>().Where(r => (string)r["Result"] is not ("Manual" or "N/A")).ToList();
            var sysConfig = notManualOrNA.Where(r => Reads(r, "SysConfig") && !Reads(r, "SecurityConfig") && !Reads(r, "Databases")).ToList();
            Assert.IsTrue(sysConfig.Count > 0, "Checks that read SysConfig");
            Assert.IsTrue(sysConfig.All(r => (string)r["Result"] == "Unknown" && (string)r["ResultDetails"] == "The SysConfig collection is overdue - last collected 2026-01-01 10:30 UTC."), "Overdue");
            var databases = notManualOrNA.Where(r => Reads(r, "Databases") && !Reads(r, "SecurityConfig")).ToList();
            Assert.IsTrue(databases.Count > 0, "Checks that read Databases");
            Assert.IsTrue(databases.All(r => (string)r["Result"] == "Unknown" && ((string)r["ResultDetails"]).StartsWith("Waiting for the Databases collection.")), "Enabled, but hasn't run yet");
            Assert.IsTrue(results.Rows.Cast<DataRow>().Where(r => r["Collections"] is string && (string)r["Result"] == "Unknown").All(r => r["ResultDetails"] is string), "Unknown says why");
        }

        [TestMethod]
        public void ManualChecks()
        {
            foreach (var checkID in new[] { 3, 39, 65 })
            {
                var result = Result(checkID);
                Assert.AreEqual("Manual", result["Result"], $"Check {checkID}");
                Assert.AreEqual(3, result["Status"]);
            }
        }

        [TestMethod]
        [DataRow(20, "{db}", DisplayName = "TRUSTWORTHY")]
        [DataRow(21, "{db}", DisplayName = "TRUSTWORTHY with a sysadmin owner")]
        [DataRow(22, "{db}", DisplayName = "DB_CHAINING")]
        [DataRow(24, "{db}", DisplayName = "guest CONNECT")]
        [DataRow(25, "{db}.{orphan}", DisplayName = "Orphaned user")]
        [DataRow(40, "{admin}", DisplayName = "sysadmin member")]
        [DataRow(34, "{blank}", DisplayName = "CHECK_POLICY")]
        [DataRow(36, "{blank}", DisplayName = "Blank password")]
        [DataRow(37, "{same}", DisplayName = "Password is the login name")]
        [DataRow(68, "{common}", DisplayName = "Common password")]
        [DataRow(68, "{variant}", DisplayName = "Password is a variant of the login name")]
        [DataRow(68, "{custom}", DisplayName = "Password is a variant of a custom word")]
        [DataRow(70, "{sha1}", DisplayName = "SHA-1 password hash")]
        [DataRow(69, "{privileged}", DisplayName = "Privileged server permissions")]
        [DataRow(44, "msdb.{privileged}", DisplayName = "msdb db_ddladmin member")]
        [DataRow(74, "msdb.{privileged}", DisplayName = "msdb db_ssisadmin & dc_admin member")]
        [DataRow(73, "dbo.{xp}", DisplayName = "Extended stored procedure added")]
        [DataRow(56, "master.{backupcert}", DisplayName = "Backup encryption certificate not backed up")]
        [DataRow(58, "{db}.WeakSymmetricKey", DisplayName = "Weak symmetric key")]
        [DataRow(59, "{db}.WeakAsymmetricKey", DisplayName = "Weak asymmetric key")]
        [DataRow(27, "{db}.SELECT on dbo.PublicTable", DisplayName = "Permission granted to public")]
        public void CheckFails(int checkID, string item)
        {
            item = item.Replace("{db}", TestDB).Replace("{orphan}", OrphanLogin).Replace("{admin}", AdminLogin).Replace("{blank}", BlankPasswordLogin).Replace("{same}", SamePasswordLogin)
                .Replace("{common}", CommonPasswordLogin).Replace("{variant}", NameVariantLogin).Replace("{custom}", CustomPasswordLogin)
                .Replace("{sha1}", Sha1Login).Replace("{privileged}", PrivilegedLogin).Replace("{xp}", ExtendedProc).Replace("{backupcert}", BackupCertificate);
            Assert.AreEqual("Fail", Result(checkID)["Result"], $"Check {checkID}");
            var items = Findings(checkID).Select(r => (string)r["Item"]).ToList();
            CollectionAssert.Contains(items, item, $"Check {checkID} findings: {string.Join(", ", items)}");
        }

        /// <summary>Blank passwords and passwords that are the login name have checks of their own - they aren't common passwords as well.</summary>
        [TestMethod]
        public void CommonPasswordsExcludeBlankAndLoginName()
        {
            var items = Findings(68).Select(r => (string)r["Item"]).ToList();
            CollectionAssert.DoesNotContain(items, BlankPasswordLogin);
            CollectionAssert.DoesNotContain(items, SamePasswordLogin);
            CollectionAssert.DoesNotContain(items, AdminLogin);
        }

        /// <summary>
        /// One finding per login with everything that makes it privileged.  IMPERSONATE on a sysadmin is as good as sysadmin, so it's critical.
        /// Sysadmins aren't reported - they can do it all anyway.
        /// </summary>
        [TestMethod]
        public void PrivilegedServerPermissions()
        {
            var findings = Findings(69).ToDictionary(r => (string)r["Item"]);
            var details = (string)findings[PrivilegedLogin]["Details"];
            StringAssert.Contains(details, $"GRANT IMPERSONATE on {AdminLogin} (sysadmin)");
            StringAssert.Contains(details, "GRANT ALTER ANY LINKED SERVER");
            StringAssert.Contains(details, "Member of setupadmin");
            Assert.AreEqual(true, findings[PrivilegedLogin]["IsCritical"]);
            Assert.IsFalse(findings.ContainsKey(AdminLogin), "sysadmin");
        }

        /// <summary>
        /// The services get sysadmin from their NT SERVICE logins, so those are expected.  The accounts they run as don't need it, and nor do
        /// other services.  LocalDB has no services, so the logins and services are added to the collected data.
        /// </summary>
        [TestMethod]
        [DataRow(40, 3, "sysadmin")]
        [DataRow(41, 4, "securityadmin")]
        public void ServiceAccountsInAdminRoles(int checkID, int roleID, string role)
        {
            var allowed = new[] { @"NT SERVICE\SQLWriter", @"NT SERVICE\Winmgmt", @"NT SERVICE\MSSQLSERVER", @"NT SERVICE\SQLSERVERAGENT", @"NT SERVICE\MSSQL$INST1", @"NT SERVICE\SQLAgent$INST1" };
            const string engineAccount = @"CONTOSO\svc_sql";
            const string agentAccount = @"CONTOSO\svc_agent";
            const string otherService = @"NT SERVICE\MonitoringAgent";
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            using var tran = cn.BeginTransaction();
            Execute(cn, tran, $"DELETE dbo.ServerServices WHERE InstanceID = {instanceID}; DELETE dbo.ServerRoleMembers WHERE InstanceID = {instanceID} AND role_principal_id IN(3, 4);");
            var principalID = 100000;
            foreach (var login in allowed.Concat(new[] { engineAccount, agentAccount, otherService }))
            {
                principalID++;
                Execute(cn, tran, $@"
DELETE dbo.ServerPrincipals WHERE InstanceID = {instanceID} AND name = N'{login}';
INSERT INTO dbo.ServerPrincipals(InstanceID, name, principal_id, sid, type, type_desc, is_disabled, create_date, modify_date, is_fixed_role)
VALUES({instanceID}, N'{login}', {principalID}, CAST({principalID} AS VARBINARY(85)), 'U', N'WINDOWS_LOGIN', 0, GETUTCDATE(), GETUTCDATE(), 0);
INSERT INTO dbo.ServerRoleMembers(InstanceID, role_principal_id, member_principal_id) VALUES({instanceID}, {roleID}, {principalID});");
            }
            Execute(cn, tran, $@"
INSERT INTO dbo.ServerServices(InstanceID, SnapshotDate, servicename, startup_type, startup_type_desc, status_desc, service_account, filename, is_clustered)
VALUES({instanceID}, SYSUTCDATETIME(), N'SQL Server (MSSQLSERVER)', 2, N'Automatic', N'Running', N'{engineAccount}', N'', N'N'),
	({instanceID}, SYSUTCDATETIME(), N'SQL Server Agent (MSSQLSERVER)', 2, N'Automatic', N'Running', N'{agentAccount}', N'', N'N');
DECLARE @IDs dbo.IDs;
INSERT INTO @IDs(ID) VALUES({instanceID});
EXEC SecurityCheck.Results_Upd @InstanceIDs = @IDs, @Force = 1;");
            var findings = new DataTable();
            using (var cmd = new SqlCommand($"SELECT Item, Details FROM SecurityCheck.Findings WHERE InstanceID = {instanceID} AND CheckID = {checkID}", cn, tran))
            {
                new SqlDataAdapter(cmd).Fill(findings);
            }
            tran.Rollback();
            var details = findings.Rows.Cast<DataRow>().ToDictionary(r => (string)r["Item"], r => (string)r["Details"]);

            CollectionAssert.AreEquivalent(new[] { engineAccount, agentAccount, otherService }, details.Keys.ToList());
            var member = $"Member of {role} (WINDOWS_LOGIN).";
            var serviceAccount = member + "  The Database Engine or SQL Agent runs as this account, but gets its access from its NT SERVICE login.";
            Assert.AreEqual(serviceAccount, details[engineAccount]);
            Assert.AreEqual(serviceAccount, details[agentAccount]);
            Assert.AreEqual(member, details[otherService]);
        }

        /// <summary>The SQL Agent roles aren't admin roles.  PolicyAdministratorRole is in SQLAgentOperatorRole by default, so the check would never pass.</summary>
        [TestMethod]
        public void MsdbAdminRolesExcludeSQLAgentRoles()
        {
            var findings = Findings(44);
            Assert.AreEqual("Member of db_ddladmin.", findings.Single(r => (string)r["Item"] == $"msdb.{PrivilegedLogin}")["Details"], "Not for SQLAgentOperatorRole, which it's also in");
            Assert.IsFalse(findings.Any(r => (string)r["Item"] == "msdb.PolicyAdministratorRole"), "A member of SQLAgentOperatorRole by default");
        }

        /// <summary>The Integration Services and data collector admin roles have a check of their own, as they're not in the same benchmark check as the others.</summary>
        [TestMethod]
        public void MsdbSSISAndDataCollectorAdminRoles()
        {
            var findings = Findings(74);
            CollectionAssert.AreEquivalent(new[] { "Member of db_ssisadmin.", "Member of dc_admin." },
                findings.Where(r => (string)r["Item"] == $"msdb.{PrivilegedLogin}").Select(r => (string)r["Details"]).ToList());
            Assert.IsFalse(findings.Any(r => (string)r["Item"] == "msdb.MS_DataCollectorInternalUser"), "A member of dc_admin by default");
        }

        [TestMethod]
        public void Sha1PasswordHashCollected()
        {
            var logins = Query($"SELECT name, is_password_hash_sha1 FROM SecurityCheck.SQLLogins WHERE InstanceID = {instanceID}").Rows.Cast<DataRow>().ToDictionary(r => (string)r["name"]);
            Assert.AreEqual(true, logins[Sha1Login]["is_password_hash_sha1"]);
            Assert.AreEqual(false, logins[AdminLogin]["is_password_hash_sha1"]);
            var versions = Query($"SELECT name, password_hash_version FROM SecurityCheck.SQLLogins WHERE InstanceID = {instanceID}").Rows.Cast<DataRow>().ToDictionary(r => (string)r["name"]);
            Assert.AreEqual((byte)1, versions[Sha1Login]["password_hash_version"]);
            Assert.AreEqual((byte)2, versions[AdminLogin]["password_hash_version"]);
            // Created with a password, so the server's own hash: PBKDF2 from SQL 2025, where blank passwords and the login name are still checked
            using var master = new SqlConnection(MasterConnectionString);
            master.Open();
            var pbkdf2 = Convert.ToInt32(Scalar(master, "SELECT SERVERPROPERTY('ProductMajorVersion')")) >= 17;
            Assert.AreEqual(pbkdf2 ? (byte)3 : (byte)2, versions[SamePasswordLogin]["password_hash_version"]);
            var checks = Query($"SELECT name, is_password_blank, is_password_login_name, is_password_common FROM SecurityCheck.SQLLogins WHERE InstanceID = {instanceID}").Rows.Cast<DataRow>().ToDictionary(r => (string)r["name"]);
            Assert.AreEqual(true, checks[SamePasswordLogin]["is_password_login_name"]);
            Assert.AreEqual(true, checks[BlankPasswordLogin]["is_password_blank"]);
            Assert.AreEqual(pbkdf2, checks[SamePasswordLogin]["is_password_common"] is DBNull, "Only PBKDF2 hashes aren't tried against the list");
        }

        /// <summary>
        /// SQL 2025 (PBKDF2) password hashes aren't tried against the common passwords - too slow (hash version 3, is_password_common NULL).  Check 68 has a note
        /// saying how many logins were skipped, or is Unknown where none could be tried.
        /// </summary>
        [TestMethod]
        public void PBKDF2PasswordsArentTriedAgainstTheList()
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            using var tran = cn.BeginTransaction();
            (string Result, string? Details) Check68()
            {
                using var cmd = new SqlCommand($"SELECT Result, ResultDetails FROM SecurityCheck.Results WHERE InstanceID = {instanceID} AND CheckID = 68", cn, tran);
                using var rdr = cmd.ExecuteReader();
                Assert.IsTrue(rdr.Read());
                return (rdr.GetString(0), rdr.IsDBNull(1) ? null : rdr.GetString(1));
            }
            // From no PBKDF2 hashes - on SQL 2025 the logins created with a password have one
            Execute(cn, tran, $@"UPDATE SecurityCheck.SQLLogins SET is_password_common = 0, password_hash_version = 2 WHERE InstanceID = {instanceID} AND password_hash_version >= 3;
UPDATE SecurityCheck.SQLLogins SET is_password_common = NULL, password_hash_version = 3 WHERE InstanceID = {instanceID} AND name = N'{CommonPasswordLogin}';
EXEC SecurityCheck.Results_Upd @Force = 1;");
            var (result, details) = Check68();
            Assert.AreEqual("Fail", result, "The other logins with common passwords");
            Assert.AreEqual("1 login(s) with a SQL Server 2025 password hash (PBKDF2) weren't tried against the common passwords - too slow.  Blank passwords and the login name are checked (36, 37).", details);

            Execute(cn, tran, $@"UPDATE SecurityCheck.SQLLogins SET is_password_common = NULL, password_hash_version = 3 WHERE InstanceID = {instanceID} AND is_password_blank IS NOT NULL;
EXEC SecurityCheck.Results_Upd @Force = 1;");
            (result, details) = Check68();
            Assert.AreEqual("Unknown", result, "No login's password could be tried");
            Assert.AreEqual("SQL Server 2025 password hashes (PBKDF2) are too slow to try the common passwords against.  Blank passwords and the login name are checked (36, 37).", details);
            tran.Rollback();
        }

        /// <summary>Trusted assemblies are server level - they're kept with master's objects.</summary>
        [TestMethod]
        public void TrustedAssembly()
        {
            using var master = new SqlConnection(MasterConnectionString);
            master.Open();
            if (Scalar(master, "SELECT OBJECT_ID('sys.trusted_assemblies')") is DBNull)
            {
                Assert.Inconclusive("Trusted assemblies need SQL 2017 or later");
            }
            var finding = Findings(72).Single(r => ((string)r["Item"]).StartsWith(TrustedAssemblyDescription + " "));
            StringAssert.EndsWith((string)finding["Item"], TrustedAssemblyHash[2..]);
            StringAssert.StartsWith((string)finding["Details"], "Loads without a signature, even with 'clr strict security'.  Added ");
            Assert.AreEqual("Fail", Result(72)["Result"]);
        }

        /// <summary>Certificates that encrypt backups are found from msdb's backup history.</summary>
        [TestMethod]
        public void BackupEncryptionCertificate()
        {
            Assert.AreEqual("Encrypts backups.  Its private key has never been backed up.",
                Findings(56).Single(r => (string)r["Item"] == $"master.{BackupCertificate}")["Details"]);
            var certificate = Query($@"SELECT O.is_backup_encryptor, O.is_tde_encryptor FROM SecurityCheck.DatabaseObjects O JOIN dbo.Databases D ON D.DatabaseID = O.DatabaseID
WHERE O.InstanceID = {instanceID} AND D.database_id = 1 AND O.object_type = 'CERTIFICATE' AND O.name = N'{BackupCertificate}'").Rows.Cast<DataRow>().Single();
            Assert.AreEqual(true, certificate["is_backup_encryptor"]);
            Assert.AreEqual(false, certificate["is_tde_encryptor"]);
        }

        [TestMethod]
        public void ExtendedStoredProcedure()
        {
            Assert.AreEqual("Runs code from dbadashtest.dll inside the SQL Server process.",
                Findings(73).Single(r => (string)r["Item"] == $"dbo.{ExtendedProc}")["Details"]);
        }

        /// <summary>Critical where xp_cmdshell is enabled.  Simulated: the proxy needs a real Windows account.  The details say whether xp_cmdshell is enabled on the server.</summary>
        [TestMethod]
        public void XpCmdShellProxyAccount()
        {
            Assert.AreEqual("Pass", Result(71)["Result"]);
            bool xpCmdShellEnabled;
            using (var master = new SqlConnection(MasterConnectionString))
            {
                master.Open();
                xpCmdShellEnabled = Convert.ToInt32(Scalar(master, "SELECT value_in_use FROM sys.configurations WHERE name = N'xp_cmdshell'")) == 1;
            }
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            using var tran = cn.BeginTransaction();
            Execute(cn, tran, $@"
UPDATE SecurityCheck.InstanceConfig SET XpCmdShellProxyExists = 1 WHERE InstanceID = {instanceID};
DECLARE @IDs dbo.IDs;
INSERT INTO @IDs(ID) VALUES({instanceID});
EXEC SecurityCheck.Results_Upd @InstanceIDs = @IDs, @Force = 1;");
            using var cmd = new SqlCommand($"SELECT R.Result, F.Details FROM SecurityCheck.Results R JOIN SecurityCheck.Findings F ON F.InstanceID = R.InstanceID AND F.CheckID = R.CheckID WHERE R.InstanceID = {instanceID} AND R.CheckID = 71", cn, tran);
            using (var rdr = cmd.ExecuteReader())
            {
                Assert.IsTrue(rdr.Read());
                Assert.AreEqual("Fail", rdr.GetString(0));
                Assert.AreEqual(xpCmdShellEnabled ? "The xp_cmdshell proxy account exists and xp_cmdshell is enabled."
                    : "The xp_cmdshell proxy account exists.  xp_cmdshell is disabled, but the proxy is used as soon as it's enabled.", rdr.GetString(1));
            }
            tran.Rollback();
        }

        /// <summary>The dedicated admin connection can be the only way in when SQL Server is out of worker threads, so the check is opt-in.</summary>
        [TestMethod]
        public void RemoteAdminConnectionsCheckIsOffByDefault()
        {
            Assert.AreEqual(false, Result(12)["IsEnabled"]);
        }

        /// <summary>Disabling sa (29, Baseline) is what protects it.  Renaming it (30) and keeping the name free (31) are Enhanced - a rename can break scripts that use the name.</summary>
        [TestMethod]
        public void SaRenameChecksAreOffByDefault()
        {
            Assert.AreEqual(true, Result(29)["IsEnabled"], "sa disabled - Baseline");
            Assert.AreEqual(false, Result(30)["IsEnabled"], "sa renamed - Enhanced");
            Assert.AreEqual(false, Result(31)["IsEnabled"], "No login called sa - Enhanced");
        }

        /// <summary>Without CONTROL SERVER the collection can't read the password hashes.</summary>
        [TestMethod]
        public void CommonPasswordsNeedControlServer()
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            using var tran = cn.BeginTransaction();
            Execute(cn, tran, $@"
UPDATE SecurityCheck.InstanceConfig SET HasControlServer = 0 WHERE InstanceID = {instanceID};
UPDATE SecurityCheck.SQLLogins SET is_password_blank = NULL, is_password_login_name = NULL, is_password_common = NULL, is_password_hash_sha1 = NULL WHERE InstanceID = {instanceID};
DECLARE @IDs dbo.IDs;
INSERT INTO @IDs(ID) VALUES({instanceID});
EXEC SecurityCheck.Results_Upd @InstanceIDs = @IDs, @Force = 1;");
            using var cmd = new SqlCommand($"SELECT Result, ResultDetails FROM SecurityCheck.Results WHERE InstanceID = {instanceID} AND CheckID = 68", cn, tran);
            using (var rdr = cmd.ExecuteReader())
            {
                Assert.IsTrue(rdr.Read());
                Assert.AreEqual("Unknown", rdr.GetString(0));
                Assert.AreEqual("The collection needs CONTROL SERVER to check passwords.", rdr.GetString(1));
            }
            tran.Rollback();
        }

        /// <summary>
        /// A disabled login can't be used, so password expiration isn't checked for it (a disabled sa is common).  The test login is a sysadmin, so it's
        /// enabled in the collected data rather than on the server.
        /// </summary>
        [TestMethod]
        public void ExpirationCheckedForEnabledPrivilegedLogins()
        {
            Assert.IsFalse(Findings(35).Any(r => (string)r["Item"] == AdminLogin), "Disabled");
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            try
            {
                Execute(cn, $"UPDATE SecurityCheck.SQLLogins SET is_disabled = 0 WHERE InstanceID = {instanceID} AND name = N'{AdminLogin}'");
                Execute(cn, "EXEC SecurityCheck.Results_Upd @Force = 1");
                Assert.AreEqual("Fail", Result(35)["Result"]);
                CollectionAssert.Contains(Findings(35).Select(r => (string)r["Item"]).ToList(), AdminLogin);
            }
            finally
            {
                Execute(cn, $"UPDATE SecurityCheck.SQLLogins SET is_disabled = 1 WHERE InstanceID = {instanceID} AND name = N'{AdminLogin}'");
                Execute(cn, "EXEC SecurityCheck.Results_Upd @Force = 1");
            }
        }

        /// <summary>
        /// Without VIEW ANY DEFINITION not every login can be seen - in sys.sql_logins or in the server principals, role members and permissions
        /// collected.  A login that's seen to fail still fails; otherwise the check is unknown.  Orphaned users are unknown either way, as a user
        /// whose login can't be seen looks orphaned.
        /// </summary>
        [TestMethod]
        public void LoginsThatCantAllBeSeen()
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            try
            {
                Execute(cn, $"UPDATE SecurityCheck.InstanceConfig SET CanViewDefinitions = 0 WHERE InstanceID = {instanceID}");
                Execute(cn, "EXEC SecurityCheck.Results_Upd @Force = 1");
                Assert.AreEqual("Fail", Result(34)["Result"], "The blank password login has CHECK_POLICY off");
                Assert.AreEqual("Fail", Result(40)["Result"], "The admin login is seen to be a sysadmin");
                Assert.AreEqual("Fail", Result(21)["Result"], "The test database's owner is seen to be a sysadmin");
                foreach (var checkID in new[] { 32, 33, 35, 38, 41, 42 })
                {
                    var result = Result(checkID);
                    Assert.AreEqual((int)result["FindingCount"] > 0 ? "Fail" : "Unknown", result["Result"], $"Check {checkID}");
                    if ((string)result["Result"] == "Unknown")
                    {
                        Assert.AreEqual("The collection needs VIEW ANY DEFINITION to see every login.", result["ResultDetails"], $"Check {checkID}");
                    }
                }
                var orphaned = Result(25);
                Assert.AreEqual("Unknown", orphaned["Result"], "The test database's orphaned user isn't reported - with logins that can't be seen, it can't be told apart");
                Assert.AreEqual(0, orphaned["FindingCount"]);
            }
            finally
            {
                Execute(cn, $"UPDATE SecurityCheck.InstanceConfig SET CanViewDefinitions = 1 WHERE InstanceID = {instanceID}");
                Execute(cn, "EXEC SecurityCheck.Results_Upd @Force = 1");
            }
        }

        /// <summary>
        /// The msdb role checks don't pass where the members can't be seen: without VIEW ANY DEFINITION, or without access to msdb.  A member
        /// that's seen still fails.  They don't apply to RDS.
        /// </summary>
        [TestMethod]
        [DataRow(44)]
        [DataRow(74)]
        public void MsdbRoleMembersThatCantAllBeSeen(int checkID)
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            using var tran = cn.BeginTransaction();
            var msdb = $"SELECT DatabaseID FROM dbo.Databases WHERE InstanceID = {instanceID} AND name = N'msdb' AND IsActive = 1";

            (string Result, string? Details) Evaluate(string sql)
            {
                Execute(cn, tran, $@"{sql}
DECLARE @IDs dbo.IDs;
INSERT INTO @IDs(ID) VALUES({instanceID});
EXEC SecurityCheck.Results_Upd @InstanceIDs = @IDs, @Force = 1;");
                using var cmd = new SqlCommand($"SELECT Result, ResultDetails FROM SecurityCheck.Results WHERE InstanceID = {instanceID} AND CheckID = {checkID}", cn, tran);
                using var rdr = cmd.ExecuteReader();
                Assert.IsTrue(rdr.Read());
                return (rdr.GetString(0), rdr.IsDBNull(1) ? null : rdr.GetString(1));
            }

            Assert.AreEqual("Fail", Evaluate($"UPDATE SecurityCheck.InstanceConfig SET CanViewDefinitions = 0 WHERE InstanceID = {instanceID};").Result, "A member that's seen");
            Assert.AreEqual(("Unknown", "The collection needs VIEW ANY DEFINITION to see every role member in msdb."),
                Evaluate($"DELETE dbo.DatabaseRoleMembers WHERE DatabaseID IN({msdb});"));
            Assert.AreEqual("Pass", Evaluate($"UPDATE SecurityCheck.InstanceConfig SET CanViewDefinitions = 1 WHERE InstanceID = {instanceID};").Result, "No members, and they could be seen");
            Assert.AreEqual(("Unknown", "The collection couldn't read the users in msdb."), Evaluate($"DELETE dbo.DatabasePrincipals WHERE DatabaseID IN({msdb});"));
            Assert.AreEqual("N/A", Evaluate($"UPDATE dbo.Instances SET IsRDS = 1 WHERE InstanceID = {instanceID};").Result, "RDS");
            tran.Rollback();
        }

        /// <summary>
        /// Without VIEW ANY DEFINITION the catalog views only show the keys, certificates, assemblies and procedures the collection has permission
        /// on, so finding none isn't a pass.  One that's seen to fail still fails.
        /// </summary>
        [TestMethod]
        public void DatabaseObjectsThatCantAllBeSeen()
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            try
            {
                Execute(cn, $"UPDATE SecurityCheck.InstanceConfig SET CanViewDefinitions = 0 WHERE InstanceID = {instanceID}");
                Execute(cn, "EXEC SecurityCheck.Results_Upd @Force = 1");
                Assert.AreEqual("Fail", Result(59)["Result"], "The test database's weak asymmetric key is seen");
                var unknown = 0;
                foreach (var (checkID, objects) in new[] { (19, "startup procedure"), (56, "certificate"), (58, "symmetric key"), (66, "CLR assembly") })
                {
                    var result = Result(checkID);
                    Assert.AreEqual((int)result["FindingCount"] > 0 ? "Fail" : "Unknown", result["Result"], $"Check {checkID}");
                    if ((string)result["Result"] != "Unknown") continue;
                    Assert.AreEqual($"The collection needs VIEW ANY DEFINITION to see every {objects}.", result["ResultDetails"], $"Check {checkID}");
                    unknown++;
                }
                Assert.IsTrue(unknown > 0);
            }
            finally
            {
                Execute(cn, $"UPDATE SecurityCheck.InstanceConfig SET CanViewDefinitions = 1 WHERE InstanceID = {instanceID}");
                Execute(cn, "EXEC SecurityCheck.Results_Upd @Force = 1");
            }
        }

        /// <summary>In a case-sensitive database Key and key are different objects: both are imported (the names are binary) rather than failing the import as a duplicate.</summary>
        [TestMethod]
        public async Task CaseDistinctObjectNames()
        {
            const string variant = "weakasymmetrickey";
            void AddVariant(DataSet data)
            {
                var objects = data.Tables[SecurityConfigTables.DatabaseObjectsTableName]!;
                var copy = objects.NewRow();
                copy.ItemArray = objects.Rows.Cast<DataRow>().First(r => (string)r["name"] == "WeakAsymmetricKey").ItemArray;
                copy["name"] = variant;
                objects.Rows.Add(copy);
            }
            List<string> Names() => Query($"SELECT O.name FROM SecurityCheck.DatabaseObjects O JOIN dbo.Databases D ON D.DatabaseID = O.DatabaseID WHERE D.InstanceID = {instanceID} AND D.name = N'{TestDB}' AND UPPER(O.name) = N'WEAKASYMMETRICKEY'")
                .Rows.Cast<DataRow>().Select(r => (string)r["name"]).OrderBy(n => n, StringComparer.Ordinal).ToList();
            try
            {
                await CollectSecurityConfigAsync(AddVariant);
                CollectionAssert.AreEqual(new[] { "WeakAsymmetricKey", variant }, Names());
            }
            finally
            {
                await CollectSecurityConfigAsync();
            }
            CollectionAssert.AreEqual(new[] { "WeakAsymmetricKey" }, Names());
        }

        /// <summary>
        /// A database the collection can't read (offline here) keeps the keys, certificates and assemblies last collected for it.  It's skipped rather
        /// than making the checks of them Unknown, with a note on the checks.
        /// </summary>
        [TestMethod]
        public async Task UnreadableDatabaseKeepsItsObjects()
        {
            string ObjectsQuery() => $"SELECT O.name FROM SecurityCheck.DatabaseObjects O JOIN dbo.Databases D ON D.DatabaseID = O.DatabaseID WHERE D.InstanceID = {instanceID} AND D.name = N'{TestDB}'";
            var before = Query(ObjectsQuery()).Rows.Cast<DataRow>().Select(r => (string)r["name"]).OrderBy(n => n).ToList();
            CollectionAssert.Contains(before, "WeakAsymmetricKey");
            using var master = new SqlConnection(MasterConnectionString);
            master.Open();
            try
            {
                Execute(master, $"ALTER DATABASE [{TestDB}] SET OFFLINE WITH ROLLBACK IMMEDIATE");
                await CollectSecurityConfigAsync(data =>
                {
                    var objects = data.Tables[SecurityConfigTables.DatabaseObjectsTableName]!.Rows.Cast<DataRow>().ToList();
                    Assert.IsTrue(objects.Any(r => (string)r["object_type"] == "UNREADABLE" && (string)r["name"] == TestDB), "Collected as unreadable");
                });

                using var cn = new SqlConnection(RepositoryConnectionString);
                cn.Open();
                Assert.AreEqual(0, (int)Scalar(cn, $"SELECT COUNT(*) FROM SecurityCheck.DatabaseObjects WHERE InstanceID = {instanceID} AND object_type = 'UNREADABLE'"));
                CollectionAssert.AreEqual(before, Query(ObjectsQuery()).Rows.Cast<DataRow>().Select(r => (string)r["name"]).OrderBy(n => n).ToList());

                Execute(cn, "EXEC SecurityCheck.Results_Upd @Force = 1");
                var weakKey = Result(59);
                Assert.AreEqual("Fail", weakKey["Result"], "The key collected before is checked");
                foreach (var checkID in new[] { 56, 58, 59, 66 })
                {
                    var details = Result(checkID)["ResultDetails"] as string;
                    Assert.IsNotNull(details, $"Check {checkID}");
                    StringAssert.Contains(details, "database(s) skipped - offline, no access or a secondary that isn't readable: ");
                    StringAssert.Contains(details, TestDB);
                }
                Assert.AreEqual(DBNull.Value, Result(19)["ResultDetails"], "Startup procedures are in master");
            }
            finally
            {
                Execute(master, $"ALTER DATABASE [{TestDB}] SET ONLINE");
                await CollectSecurityConfigAsync();
                using var cn = new SqlConnection(RepositoryConnectionString);
                cn.Open();
                Execute(cn, "EXEC SecurityCheck.Results_Upd @Force = 1");
            }
            Assert.IsFalse((Result(59)["ResultDetails"] as string ?? "").Contains(TestDB), "Read again");
        }

        /// <summary>Collects SecurityConfig from the test instance and imports it - after <paramref name="change"/>, to change what was collected</summary>
        private static async Task CollectSecurityConfigAsync(Action<DataSet>? change = null)
        {
            var collector = await DBCollector.CreateAsync(new DBADashSource(MasterConnectionString) { ConnectionID = ConnectionID }, "DBADashTest", disableRetry: true);
            await collector.CollectAsync(new[] { CollectionType.SecurityConfig });
            change?.Invoke(collector.Data);
            await new DBImporter(collector.Data, RepositoryConnectionString, DBADashAgent.GetCurrent()).UpdateAsync();
        }

        /// <summary>Only the latest backup of each type is checked for encryption - an older unencrypted backup doesn't fail once a newer one is encrypted.</summary>
        [TestMethod]
        public void LatestBackupIsEncrypted()
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            var databaseID = (int)Scalar(cn, $"SELECT DatabaseID FROM dbo.Databases WHERE InstanceID = {instanceID} AND name = N'{TestDB}'");
            try
            {
                // Just these backups - not the one collected (see BackupEncryptionCertificate)
                Execute(cn, $@"
DELETE dbo.Backups WHERE DatabaseID = {databaseID};
INSERT INTO dbo.Backups(DatabaseID, type, backup_start_date, backup_finish_date, is_snapshot, is_copy_only, key_algorithm, encryptor_type)
VALUES({databaseID}, 'D', DATEADD(d, -2, SYSUTCDATETIME()), DATEADD(d, -2, SYSUTCDATETIME()), 0, 0, N'NO_Encryption', NULL),
	({databaseID}, 'D', DATEADD(d, -1, SYSUTCDATETIME()), DATEADD(d, -1, SYSUTCDATETIME()), 0, 1, N'aes_256', N'CERTIFICATE')");
                Execute(cn, "EXEC SecurityCheck.Results_Upd @Force = 1");
                Assert.IsFalse(Findings(57).Any(r => (string)r["Item"] == TestDB), "The latest full backup (copy only) is encrypted");

                Execute(cn, $"UPDATE dbo.Backups SET backup_start_date = DATEADD(d, -3, SYSUTCDATETIME()) WHERE DatabaseID = {databaseID} AND is_copy_only = 1");
                Execute(cn, "EXEC SecurityCheck.Results_Upd @Force = 1");
                StringAssert.Contains((string)Findings(57).Single(r => (string)r["Item"] == TestDB)["Details"], "full");
            }
            finally
            {
                Execute(cn, $"DELETE dbo.Backups WHERE DatabaseID = {databaseID}");
                Execute(cn, "EXEC SecurityCheck.Results_Upd @Force = 1");
            }
        }

        /// <summary>
        /// A contained AG (SQL 2022+) monitored through the instance rather than its listener.  Its msdb is a system database, as the instance's is,
        /// and its databases' users aren't checked for logins: logins created through the listener are in the AG's master, which isn't collected.
        /// Monitored through the listener, the logins collected are the AG's and its users are checked.  The AG is added to the collected data.
        /// </summary>
        [TestMethod]
        public void ContainedAvailabilityGroup()
        {
            var systemDBChecks = new[] { 20, 21, 22, 24, 27, 55 };
            bool FindingsFor(int checkID, string item) => Findings(checkID).Any(r => (string)r["Item"] == item || ((string)r["Item"]).StartsWith(item + "."));
            foreach (var checkID in systemDBChecks)
            {
                Assert.IsTrue(FindingsFor(checkID, ContainedAGMsdb), $"Check {checkID} - a user database until it's known to be the AG's msdb");
            }
            Assert.IsFalse(FindingsFor(44, ContainedAGMsdb), "Only msdb's roles are checked");

            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            var groupID = Guid.NewGuid();
            try
            {
                Execute(cn, $@"INSERT INTO dbo.AvailabilityGroups(InstanceID, group_id, name, is_contained) VALUES({instanceID}, '{groupID}', N'{ContainedAG}', 1);
INSERT INTO dbo.DatabasesHADR(InstanceID, DatabaseID, group_database_id, group_id)
SELECT InstanceID, DatabaseID, NEWID(), '{groupID}'
FROM dbo.Databases
WHERE InstanceID = {instanceID}
AND name = N'{TestDB}'
AND IsActive = 1;");
                Execute(cn, "EXEC SecurityCheck.Results_Upd @Force = 1");
                foreach (var checkID in systemDBChecks)
                {
                    Assert.IsFalse(FindingsFor(checkID, ContainedAGMsdb), $"Check {checkID} - the AG's msdb");
                }
                CollectionAssert.Contains(Findings(44).Select(r => (string)r["Item"]).ToList(), $"{ContainedAGMsdb}.{ContainedAGMsdbUser}", "The AG's msdb roles");
                Assert.IsFalse(FindingsFor(25, $"{TestDB}.{OrphanLogin}"), "The AG's logins aren't collected");
                Assert.IsTrue(FindingsFor(22, TestDB), "The AG's user databases are still checked");

                Execute(cn, $"UPDATE dbo.Instances SET contained_availability_group_id = '{groupID}' WHERE InstanceID = {instanceID}");
                Execute(cn, "EXEC SecurityCheck.Results_Upd @Force = 1");
                Assert.IsTrue(FindingsFor(25, $"{TestDB}.{OrphanLogin}"), "Through the listener, the logins collected are the AG's");
            }
            finally
            {
                Execute(cn, $@"UPDATE dbo.Instances SET contained_availability_group_id = NULL WHERE InstanceID = {instanceID};
DELETE dbo.DatabasesHADR WHERE group_id = '{groupID}';
DELETE dbo.AvailabilityGroups WHERE group_id = '{groupID}';");
                Execute(cn, "EXEC SecurityCheck.Results_Upd @Force = 1");
            }
            Assert.IsTrue(FindingsFor(25, $"{TestDB}.{OrphanLogin}"));
        }

        /// <summary>A permission on two columns is two permissions but one finding - and the check's finding count has to match, or excluding it wouldn't clear the check.</summary>
        [TestMethod]
        public void DuplicateFindingsAreCountedOnce()
        {
            var findings = Findings(27);
            Assert.AreEqual(1, findings.Count(r => (string)r["Item"] == $"{TestDB}.UPDATE on dbo.PublicTable"), "Granted on two columns");
            Assert.AreEqual(findings.Count, (int)Result(27)["FindingCount"]);
        }

        /// <summary>
        /// The security data is only for SecurityReports members, and changes are only made by ManageSecurityChecks members - whatever the app roles
        /// allow on dbo.  An App member can't read the SecurityCheck schema at all, and the Summary leaves its security status out.
        /// </summary>
        [TestMethod]
        public void SecurityReportsAndManageSecurityChecksRoles()
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            const string user = "SecurityRolesTest";
            Execute(cn, $"IF USER_ID('{user}') IS NULL BEGIN CREATE USER {user} WITHOUT LOGIN; ALTER ROLE App ADD MEMBER {user}; END");
            string AsUser(string sql) => $"EXECUTE AS USER = '{user}';\nBEGIN TRY\n{sql}\nEND TRY\nBEGIN CATCH\n\tREVERT;\n\tTHROW;\nEND CATCH\nREVERT;";
            var report = $"DECLARE @IDs dbo.IDs; INSERT INTO @IDs(ID) VALUES({instanceID}); EXEC dbo.SecurityCheckReport_Get @InstanceIDs = @IDs;";
            var configUpd = "EXEC dbo.SecurityCheckConfig_Upd @InstanceID = -1, @CheckID = 27, @IsEnabled = NULL, @Severity = NULL, @Threshold = NULL, @CriticalThreshold = NULL, @Notes = N'Roles test';";
            DataSet AsUserQuery(string sql)
            {
                var ds = new DataSet();
                new SqlDataAdapter(new SqlCommand(AsUser(sql), cn)).Fill(ds);
                return ds;
            }
            try
            {
                StringAssert.Contains(Assert.ThrowsExactly<SqlException>(() => Execute(cn, AsUser(report))).Message, "SecurityReports");
                StringAssert.Contains(Assert.ThrowsExactly<SqlException>(() => Execute(cn, AsUser("EXEC dbo.SecurityCheckConfig_Get @InstanceID = -1;"))).Message, "SecurityReports");
                StringAssert.Contains(Assert.ThrowsExactly<SqlException>(() => Execute(cn, AsUser("SELECT COUNT(*) FROM SecurityCheck.SQLLogins;"))).Message, "SELECT permission was denied");
                StringAssert.Contains(Assert.ThrowsExactly<SqlException>(() => Execute(cn, AsUser("SELECT COUNT(*) FROM SecurityCheck.FindingsInfo;"))).Message, "SELECT permission was denied");
                StringAssert.Contains(Assert.ThrowsExactly<SqlException>(() => Execute(cn, AsUser("EXEC SecurityCheck.Results_Upd @Force = 1;"))).Message, "EXECUTE permission was denied");
                StringAssert.Contains(Assert.ThrowsExactly<SqlException>(() => Execute(cn, AsUser($"EXEC SecurityCheck.SecurityConfig_Upd @InstanceID = {instanceID}, @SnapshotDate = '20000101';"))).Message, "EXECUTE permission was denied");
                var summary = AsUserQuery($"EXEC dbo.Summary_Get @InstanceIDs = '{instanceID}';").Tables[0].Rows.Cast<DataRow>().Single(r => r["InstanceID"] is int id && id == instanceID);
                Assert.AreEqual(3, summary["SecurityStatus"], "Not shown without SecurityReports");
                Assert.AreEqual(DBNull.Value, summary["SecurityStatusDescription"]);

                Execute(cn, $"ALTER ROLE SecurityReports ADD MEMBER {user}");
                var ds = AsUserQuery(report);
                Assert.IsTrue(ds.Tables[1].Rows.Count > 0);
                Assert.IsTrue(ds.Tables[1].Rows.Cast<DataRow>().All(r => r["Configure"] == DBNull.Value), "No links to change the checks without ManageSecurityChecks");
                Assert.IsTrue(ds.Tables[3].Rows.Cast<DataRow>().All(r => r["Exclude"] == DBNull.Value));
                summary = AsUserQuery($"EXEC dbo.Summary_Get @InstanceIDs = '{instanceID}';").Tables[0].Rows.Cast<DataRow>().Single(r => r["InstanceID"] is int id && id == instanceID);
                Assert.AreEqual(1, summary["SecurityStatus"]);
                StringAssert.Contains(Assert.ThrowsExactly<SqlException>(() => Execute(cn, AsUser(configUpd))).Message, "ManageSecurityChecks");
                StringAssert.Contains(Assert.ThrowsExactly<SqlException>(() => Execute(cn, AsUser($"EXEC dbo.SecurityCheckExclusion_Add @InstanceID = {instanceID}, @CheckID = 20, @ItemPattern = N'x', @Reason = NULL;"))).Message, "ManageSecurityChecks");

                Execute(cn, $"ALTER ROLE ManageSecurityChecks ADD MEMBER {user}");
                ds = AsUserQuery(report);
                Assert.IsTrue(ds.Tables[1].Rows.Cast<DataRow>().All(r => (string)r["Configure"] == "Configure"));
                Assert.IsTrue(ds.Tables[3].Rows.Cast<DataRow>().All(r => (string)r["Exclude"] == ((bool)r["IsExcluded"] ? "Exclusions" : "Exclude")));
                Execute(cn, AsUser(configUpd));
                Assert.AreEqual("Roles test", Scalar(cn, "SELECT Notes FROM SecurityCheck.Config WHERE InstanceID = -1 AND CheckID = 27"));
            }
            finally
            {
                ConfigUpd(cn, 27, instance: -1);
                Execute(cn, $"DROP USER IF EXISTS {user}");
            }
        }

        /// <summary>A ManageSecurityChecks member with read-only app access (AppReadOnly) can make the changes - the role is granted the procedures.</summary>
        [TestMethod]
        public void ReadOnlyAppUserManagesChecks()
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            const string user = "SecurityManageReadOnlyTest";
            Execute(cn, $"IF USER_ID('{user}') IS NULL BEGIN CREATE USER {user} WITHOUT LOGIN; ALTER ROLE AppReadOnly ADD MEMBER {user}; ALTER ROLE SecurityReports ADD MEMBER {user}; ALTER ROLE ManageSecurityChecks ADD MEMBER {user}; END");
            string AsUser(string sql) => $"EXECUTE AS USER = '{user}';\nBEGIN TRY\n{sql}\nEND TRY\nBEGIN CATCH\n\tREVERT;\n\tTHROW;\nEND CATCH\nREVERT;";
            try
            {
                Execute(cn, AsUser("EXEC dbo.SecurityCheckConfig_Upd @InstanceID = -1, @CheckID = 27, @IsEnabled = NULL, @Severity = NULL, @Threshold = NULL, @CriticalThreshold = NULL, @Notes = N'Read only app';"));
                Assert.AreEqual("Read only app", Scalar(cn, "SELECT Notes FROM SecurityCheck.Config WHERE InstanceID = -1 AND CheckID = 27"));

                Execute(cn, AsUser($"EXEC dbo.SecurityCheckExclusion_Add @InstanceID = {instanceID}, @CheckID = 20, @ItemPattern = N'ReadOnlyAppTest', @Reason = NULL;"));
                var exclusionID = (int)Scalar(cn, $"SELECT ExclusionID FROM SecurityCheck.Exclusions WHERE InstanceID = {instanceID} AND CheckID = 20 AND ItemPattern = N'ReadOnlyAppTest'");
                Execute(cn, AsUser($"EXEC dbo.SecurityCheckExclusion_Del @ExclusionID = {exclusionID};"));
                Assert.AreEqual(0, (int)Scalar(cn, $"SELECT COUNT(*) FROM SecurityCheck.Exclusions WHERE ExclusionID = {exclusionID}"));

                Execute(cn, AsUser(@"DECLARE @References dbo.SecurityCheckReferenceList;
INSERT INTO @References(CheckID, Framework, Reference) VALUES(36, N'Read only app', N'1');
EXEC dbo.SecurityCheckReferences_Add @References = @References;"));
                var referenceID = (int)Scalar(cn, "SELECT ReferenceID FROM SecurityCheck.Refs WHERE CheckID = 36 AND Framework = N'Read only app'");
                Execute(cn, AsUser($"EXEC dbo.SecurityCheckReference_Del @ReferenceID = {referenceID};"));
                Assert.AreEqual(0, (int)Scalar(cn, $"SELECT COUNT(*) FROM SecurityCheck.Refs WHERE ReferenceID = {referenceID}"));
            }
            finally
            {
                ConfigUpd(cn, 27, instance: -1);
                Execute(cn, $"DELETE SecurityCheck.Exclusions WHERE ItemPattern = N'ReadOnlyAppTest'; DELETE SecurityCheck.Refs WHERE Framework = N'Read only app';");
                Execute(cn, $"DROP USER IF EXISTS {user}");
            }
        }

        /// <summary>A read only user evaluates the checks when the report (or the summary) is loaded, through ownership chaining.</summary>
        [TestMethod]
        public void ReadOnlyUserEvaluates()
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            Execute(cn, "IF USER_ID('SecurityReadOnlyTest') IS NULL BEGIN CREATE USER SecurityReadOnlyTest WITHOUT LOGIN; ALTER ROLE AppReadOnly ADD MEMBER SecurityReadOnlyTest; ALTER ROLE SecurityReports ADD MEMBER SecurityReadOnlyTest; END");
            Execute(cn, $"DELETE SecurityCheck.Evaluations WHERE InstanceID = {instanceID}");
            Execute(cn, $@"EXECUTE AS USER = 'SecurityReadOnlyTest';
DECLARE @IDs dbo.IDs;
INSERT INTO @IDs(ID) VALUES({instanceID});
EXEC dbo.SecurityCheckReport_Get @InstanceIDs = @IDs;
REVERT;");
            Assert.AreEqual(1, (int)Scalar(cn, $"SELECT COUNT(*) FROM SecurityCheck.Evaluations WHERE InstanceID = {instanceID}"));
        }

        /// <summary>The authentication mode is from the ServerProperties collection.</summary>
        [TestMethod]
        public void AuthenticationModeChecked()
        {
            CollectionAssert.Contains(new[] { "Pass", "Fail" }, Result(28)["Result"]);
        }

        /// <summary>Every database grants public the Always Encrypted key metadata permissions - they aren't findings.</summary>
        [TestMethod]
        public void DefaultPublicPermissionsIgnored()
        {
            var items = Findings(27).Select(r => (string)r["Item"]).ToList();
            Assert.IsFalse(items.Any(i => i.Contains("COLUMN ENCRYPTION KEY") || i.Contains("COLUMN MASTER KEY")), string.Join(", ", items));
        }

        [TestMethod]
        public void FailedCheckIsAtItsSeverity()
        {
            Assert.AreEqual(1, Result(36)["Status"], "Blank passwords are critical");
            Assert.AreEqual(2, Result(34)["Status"], "CHECK_POLICY is a warning");
        }

        /// <summary>Disabled by default: evaluated, but shown as disabled and left out of the instance's status.</summary>
        [TestMethod]
        public void DisabledByDefault()
        {
            var result = Result(27);
            Assert.AreEqual(false, result["IsEnabled"]);
            Assert.AreEqual("Fail", result["Result"]);
            Assert.AreEqual(8, result["Status"]);
        }

        [TestMethod]
        public void EnableAndDisableForAnInstance()
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            try
            {
                ConfigUpd(cn, 27, isEnabled: true);
                Assert.AreEqual(2, Result(27)["Status"], "Enabled for the instance");
                Assert.AreEqual("Instance", Result(27)["ConfiguredLevel"]);

                ConfigUpd(cn, 34, isEnabled: false, instance: -1);
                Assert.AreEqual(8, Result(34)["Status"], "Disabled at the root");
                ConfigUpd(cn, 34, isEnabled: true);
                Assert.AreEqual(2, Result(34)["Status"], "The instance's configuration overrides the root's");
            }
            finally
            {
                ConfigUpd(cn, 27);
                ConfigUpd(cn, 34);
                ConfigUpd(cn, 34, instance: -1);
            }
            Assert.AreEqual(8, Result(27)["Status"], "Inherits the default again");
            Assert.AreEqual("Default", Result(27)["ConfiguredLevel"]);
        }

        [TestMethod]
        public void SeverityConfigured()
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            try
            {
                ConfigUpd(cn, 36, severity: 2, instance: -1);
                Assert.AreEqual(2, Result(36)["Status"]);
            }
            finally
            {
                ConfigUpd(cn, 36, instance: -1);
            }
            Assert.AreEqual(1, Result(36)["Status"]);
        }

        /// <summary>Thresholds are from 0 to 36,500 - check 38 subtracts them in days from today, and a larger one would stop the evaluation working.</summary>
        [TestMethod]
        public void ThresholdOutOfRange()
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            try
            {
                foreach (var (threshold, critical) in new (int?, int?)[] { (int.MaxValue, null), (36501, null), (-1, null), (null, int.MaxValue) })
                {
                    StringAssert.Contains(Assert.ThrowsExactly<SqlException>(() => ConfigUpd(cn, 38, threshold: threshold, instance: -1, criticalThreshold: critical)).Message,
                        "Thresholds must be from 0 to 36,500", $"{threshold} {critical}");
                }
                ConfigUpd(cn, 38, threshold: 36500, instance: -1, criticalThreshold: 36500);
                Execute(cn, "EXEC SecurityCheck.Results_Upd @Force = 1");
                Assert.AreEqual("Pass", Result(38)["Result"], "No password is 100 years old");
            }
            finally
            {
                ConfigUpd(cn, 38, instance: -1);
                Execute(cn, "EXEC SecurityCheck.Results_Upd @Force = 1");
            }
        }

        /// <summary>Thresholds are applied when the checks are evaluated, so changing one clears the instance's evaluation.</summary>
        [TestMethod]
        public void ThresholdChangeReEvaluates()
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            var registryReadable = Query($"SELECT IsRegistryReadable, NumErrorLogs FROM SecurityCheck.InstanceConfig WHERE InstanceID = {instanceID}").Rows[0];
            try
            {
                ConfigUpd(cn, 64, threshold: 1000);
                Assert.AreEqual(0, (int)Scalar(cn, $"SELECT COUNT(*) FROM SecurityCheck.Evaluations WHERE InstanceID = {instanceID}"), "Evaluation cleared");
                Execute(cn, "EXEC SecurityCheck.Results_Upd");
                var result = Result(64);
                Assert.AreEqual(1000, result["Threshold"]);
                var expected = registryReadable["IsRegistryReadable"] is true || registryReadable["NumErrorLogs"] != DBNull.Value ? "Fail" : "Unknown";
                Assert.AreEqual(expected, result["Result"]);

                ConfigUpd(cn, 64, threshold: 1000, criticalThreshold: 500);
                Assert.AreEqual(0, (int)Scalar(cn, $"SELECT COUNT(*) FROM SecurityCheck.Evaluations WHERE InstanceID = {instanceID}"), "Evaluation cleared for a critical threshold");
                Execute(cn, "EXEC SecurityCheck.Results_Upd");
                if (expected == "Fail")
                {
                    Assert.IsTrue((bool)Findings(64).Single()["IsCritical"], "Fewer than the minimum for critical");
                    Assert.AreEqual(1, Result(64)["Status"]);
                }
            }
            finally
            {
                ConfigUpd(cn, 64);
                Execute(cn, "EXEC SecurityCheck.Results_Upd");
            }
        }

        /// <summary>SQL Server keeps 6 error logs when NumErrorLogs is lower - -1 is written by SSMS when the number isn't limited.</summary>
        [TestMethod]
        public void ErrorLogsBelowTheMinimumAreTheDefault()
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            var numErrorLogs = Scalar(cn, $"SELECT NumErrorLogs FROM SecurityCheck.InstanceConfig WHERE InstanceID = {instanceID}");
            try
            {
                Execute(cn, $"UPDATE SecurityCheck.InstanceConfig SET NumErrorLogs = -1 WHERE InstanceID = {instanceID}");
                Execute(cn, "EXEC SecurityCheck.Results_Upd @Force = 1");
                StringAssert.StartsWith((string)Findings(64).Single()["Details"], "6 error log files are kept (the default)");
            }
            finally
            {
                using var cmd = new SqlCommand($"UPDATE SecurityCheck.InstanceConfig SET NumErrorLogs = @NumErrorLogs WHERE InstanceID = {instanceID}", cn);
                cmd.Parameters.AddWithValue("NumErrorLogs", numErrorLogs);
                cmd.ExecuteNonQuery();
                Execute(cn, "EXEC SecurityCheck.Results_Upd @Force = 1");
            }
        }

        /// <summary>
        /// Login auditing that isn't in the registry is Unknown, saying so - not that the registry couldn't be read, which it could.
        /// Where it couldn't be read, it's Unknown for that reason.
        /// </summary>
        [TestMethod]
        public void LoginAuditingNotInTheRegistry()
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            var original = Query($"SELECT AuditLevel, IsRegistryReadable, IsSysAdmin FROM SecurityCheck.InstanceConfig WHERE InstanceID = {instanceID}").Rows[0];
            try
            {
                Execute(cn, $"UPDATE SecurityCheck.InstanceConfig SET AuditLevel = NULL, IsRegistryReadable = 1 WHERE InstanceID = {instanceID}");
                Execute(cn, "EXEC SecurityCheck.Results_Upd @Force = 1");
                Assert.AreEqual("Unknown", Result(62)["Result"]);
                StringAssert.StartsWith((string)Result(62)["ResultDetails"], "Login auditing (AuditLevel) isn't set in the registry.");

                Execute(cn, $"UPDATE SecurityCheck.InstanceConfig SET IsRegistryReadable = 0, IsSysAdmin = 0 WHERE InstanceID = {instanceID}");
                Execute(cn, "EXEC SecurityCheck.Results_Upd @Force = 1");
                Assert.AreEqual("Unknown", Result(62)["Result"]);
                Assert.AreEqual("Registry settings couldn't be read - the collection needs sysadmin, or WMI access to the server (local administrator, with NoWMI off).", Result(62)["ResultDetails"]);
            }
            finally
            {
                using var cmd = new SqlCommand($"UPDATE SecurityCheck.InstanceConfig SET AuditLevel = @AuditLevel, IsRegistryReadable = @IsRegistryReadable, IsSysAdmin = @IsSysAdmin WHERE InstanceID = {instanceID}", cn);
                cmd.Parameters.AddWithValue("AuditLevel", original["AuditLevel"]);
                cmd.Parameters.AddWithValue("IsRegistryReadable", original["IsRegistryReadable"]);
                cmd.Parameters.AddWithValue("IsSysAdmin", original["IsSysAdmin"]);
                cmd.ExecuteNonQuery();
                Execute(cn, "EXEC SecurityCheck.Results_Upd @Force = 1");
            }
        }

        /// <summary>
        /// SQL Browser is N/A where it may be needed - a named instance, or a default instance with other instances on the server - saying
        /// why, and that it isn't needed if clients connect with the port.  Only the default instance on its own fails while SQL Browser is enabled.
        /// </summary>
        [TestMethod]
        public void SQLBrowserNotApplicable()
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();

            DataRow Evaluate(string instanceName, int installedInstanceCount)
            {
                using var tran = cn.BeginTransaction();
                Execute(cn, tran, $@"
UPDATE dbo.Instances SET InstanceName = {instanceName}, IsClustered = 0 WHERE InstanceID = {instanceID};
UPDATE SecurityCheck.InstanceConfig SET InstalledInstanceCount = {installedInstanceCount}, BrowserStartType = 2, IsRegistryReadable = 1 WHERE InstanceID = {instanceID};
DECLARE @IDs dbo.IDs;
INSERT INTO @IDs(ID) VALUES({instanceID});
EXEC SecurityCheck.Results_Upd @InstanceIDs = @IDs, @Force = 1;");
                var result = new DataTable();
                using (var cmd = new SqlCommand($"SELECT Result, ResultDetails, FindingCount FROM SecurityCheck.Results WHERE InstanceID = {instanceID} AND CheckID = 51", cn, tran))
                {
                    new SqlDataAdapter(cmd).Fill(result);
                }
                tran.Rollback();
                return result.Rows[0];
            }

            var named = Evaluate("N'DBADASHTEST'", 1);
            Assert.AreEqual("N/A", named["Result"]);
            StringAssert.StartsWith((string)named["ResultDetails"], "Named instance - clients need SQL Browser to find it by name.  It isn't needed if they connect with the port");
            var others = Evaluate("NULL", 3);
            Assert.AreEqual("N/A", others["Result"]);
            StringAssert.StartsWith((string)others["ResultDetails"], "There are other instances on the server (3 Database Engine or Analysis Services instances in all)");
            var only = Evaluate("NULL", 1);
            Assert.AreEqual("Fail", only["Result"], "The only instance, with SQL Browser enabled");
            Assert.AreEqual(1, only["FindingCount"]);
        }

        /// <summary>
        /// The strict SQL Browser check fails whenever it's enabled - here on a (simulated) named instance, where the lenient check (51) is N/A.  Unknown where the
        /// registry couldn't be read.  Disabled by default (Enhanced).
        /// </summary>
        [TestMethod]
        public void SQLBrowserDisabled()
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            Assert.AreEqual(false, Result(67)["IsEnabled"], "Enhanced - disabled by default");

            DataRow Evaluate(string browserStartType, bool isRegistryReadable)
            {
                using var tran = cn.BeginTransaction();
                Execute(cn, tran, $@"
UPDATE dbo.Instances SET InstanceName = N'DBADASHTEST' WHERE InstanceID = {instanceID};
UPDATE SecurityCheck.InstanceConfig SET BrowserStartType = {browserStartType}, IsRegistryReadable = {(isRegistryReadable ? 1 : 0)}, IsSysAdmin = {(isRegistryReadable ? 1 : 0)} WHERE InstanceID = {instanceID};
DECLARE @IDs dbo.IDs;
INSERT INTO @IDs(ID) VALUES({instanceID});
EXEC SecurityCheck.Results_Upd @InstanceIDs = @IDs, @Force = 1;");
                var result = new DataTable();
                using (var cmd = new SqlCommand($@"
SELECT R.Result, R.ResultDetails, F.Details, (SELECT Result FROM SecurityCheck.Results WHERE InstanceID = {instanceID} AND CheckID = 51) AS Check51
FROM SecurityCheck.Results R
LEFT JOIN SecurityCheck.Findings F ON F.InstanceID = R.InstanceID AND F.CheckID = R.CheckID
WHERE R.InstanceID = {instanceID} AND R.CheckID = 67", cn, tran))
                {
                    new SqlDataAdapter(cmd).Fill(result);
                }
                tran.Rollback();
                return result.Rows.Cast<DataRow>().Single();
            }

            var manual = Evaluate("3", true);
            Assert.AreEqual("Fail", manual["Result"]);
            Assert.AreEqual("SQL Browser's start mode is Manual.", manual["Details"]);
            Assert.AreEqual("N/A", manual["Check51"], "Named instance - the lenient check doesn't apply");
            Assert.AreEqual("Pass", Evaluate("4", true)["Result"], "Disabled");
            Assert.AreEqual("Pass", Evaluate("NULL", true)["Result"], "Not installed");
            Assert.AreEqual("Unknown", Evaluate("NULL", false)["Result"], "Registry couldn't be read");
        }

        /// <summary>
        /// A collection account that isn't sysadmin (IsRegistryReadable = 0) but has Windows access: the collector reads SQL Browser's start mode and
        /// the instance count over WMI and sets IsBrowserReadFromWMI, which is imported.  Checks 51 and 67 are then evaluated from them as if the
        /// registry had been read - Fail where SQL Browser is enabled, Pass where it's disabled or not installed.  Without them they're Unknown, saying
        /// that sysadmin or WMI access is needed.  The other registry settings stay Unknown either way.
        /// </summary>
        [TestMethod]
        public async Task SQLBrowserReadOverWMI()
        {
            try
            {
                await CollectSecurityConfigAsync(data =>
                {
                    var row = data.Tables[SecurityConfigTables.InstanceTableName]!.Rows[0];
                    Assert.AreEqual(DBNull.Value, row["IsBrowserReadFromWMI"], "Not set by the collection query");
                    /* As DBCollector.CollectSecurityConfigBrowserWMI leaves it: SQL Browser set to Manual, the only instance */
                    row["IsSysAdmin"] = false;
                    row["IsRegistryReadable"] = false;
                    row["HideInstance"] = DBNull.Value;
                    row["BrowserStartType"] = 3;
                    row["InstalledInstanceCount"] = 1;
                    row["IsBrowserReadFromWMI"] = true;
                });
                var imported = Query($"SELECT IsRegistryReadable, BrowserStartType, InstalledInstanceCount, IsBrowserReadFromWMI FROM SecurityCheck.InstanceConfig WHERE InstanceID = {instanceID}").Rows[0];
                Assert.AreEqual(false, imported["IsRegistryReadable"]);
                Assert.AreEqual(3, imported["BrowserStartType"]);
                Assert.AreEqual(1, imported["InstalledInstanceCount"]);
                Assert.AreEqual(true, imported["IsBrowserReadFromWMI"]);

                using var cn = new SqlConnection(RepositoryConnectionString);
                cn.Open();

                /* Results for checks 51, 67 and 50 (Instance hidden - another registry setting) for the default instance, the only one on the server */
                Dictionary<int, DataRow> Evaluate(string browserStartType, string isBrowserReadFromWMI)
                {
                    using var tran = cn.BeginTransaction();
                    Execute(cn, tran, $@"
UPDATE dbo.Instances SET InstanceName = NULL, IsClustered = 0 WHERE InstanceID = {instanceID};
UPDATE SecurityCheck.InstanceConfig SET BrowserStartType = {browserStartType}, IsBrowserReadFromWMI = {isBrowserReadFromWMI} WHERE InstanceID = {instanceID};
DECLARE @IDs dbo.IDs;
INSERT INTO @IDs(ID) VALUES({instanceID});
EXEC SecurityCheck.Results_Upd @InstanceIDs = @IDs, @Force = 1;");
                    var result = new DataTable();
                    using (var cmd = new SqlCommand($@"
SELECT R.CheckID, R.Result, R.ResultDetails, F.Details
FROM SecurityCheck.Results R
LEFT JOIN SecurityCheck.Findings F ON F.InstanceID = R.InstanceID AND F.CheckID = R.CheckID
WHERE R.InstanceID = {instanceID} AND R.CheckID IN(50, 51, 67)", cn, tran))
                    {
                        new SqlDataAdapter(cmd).Fill(result);
                    }
                    tran.Rollback();
                    return result.Rows.Cast<DataRow>().ToDictionary(r => (int)r["CheckID"]);
                }

                var manual = Evaluate("3", "1");
                Assert.AreEqual("Fail", manual[51]["Result"]);
                Assert.AreEqual("SQL Browser's start mode is Manual, but it's not needed - this is the only instance on the server and it's the default instance.", manual[51]["Details"]);
                Assert.AreEqual("Fail", manual[67]["Result"]);
                Assert.AreEqual("SQL Browser's start mode is Manual.", manual[67]["Details"]);
                Assert.AreEqual("Unknown", manual[50]["Result"], "Other registry settings still need sysadmin");

                var disabled = Evaluate("4", "1");
                Assert.AreEqual("Pass", disabled[51]["Result"]);
                Assert.AreEqual("Pass", disabled[67]["Result"]);

                var notInstalled = Evaluate("NULL", "1");
                Assert.AreEqual("Pass", notInstalled[51]["Result"], "SQL Browser isn't installed");
                Assert.AreEqual("Pass", notInstalled[67]["Result"], "SQL Browser isn't installed");

                const string unavailable = "SQL Browser's start mode couldn't be read - the collection needs sysadmin, or WMI access to the server (local administrator, with NoWMI off).";
                var notRead = Evaluate("NULL", "NULL");
                Assert.AreEqual("Unknown", notRead[51]["Result"], "WMI wasn't read (NoWMI, or no Windows access)");
                Assert.AreEqual(unavailable, notRead[51]["ResultDetails"]);
                Assert.AreEqual("Unknown", notRead[67]["Result"], "WMI wasn't read (NoWMI, or no Windows access)");
                Assert.AreEqual(unavailable, notRead[67]["ResultDetails"]);
            }
            finally
            {
                await CollectSecurityConfigAsync();
                using var cn = new SqlConnection(RepositoryConnectionString);
                cn.Open();
                Execute(cn, "EXEC SecurityCheck.Results_Upd @Force = 1");
            }
        }

        /// <summary>
        /// A collection account that isn't sysadmin but has Windows access: the collector reads the instance's registry settings over WMI and sets
        /// IsRegistryReadFromWMI, which is imported.  A setting that's still NULL is then its default, as where the collection read the registry -
        /// error logs (64) and hide instance (50) are evaluated, and login auditing (62) says it isn't set.  Without it they're Unknown, saying that
        /// sysadmin or WMI access is needed.  The collection's ServerInstanceName, which finds the instance's key, isn't imported.
        /// </summary>
        [TestMethod]
        public async Task InstanceRegistryReadOverWMI()
        {
            try
            {
                await CollectSecurityConfigAsync(data =>
                {
                    var table = data.Tables[SecurityConfigTables.InstanceTableName]!;
                    Assert.IsFalse(table.Columns.Contains("ServerInstanceName"), "Removed by the collector");
                    var row = table.Rows[0];
                    Assert.AreEqual(DBNull.Value, row["IsRegistryReadFromWMI"], "Not set by the collection query");
                    /* As DBCollector.CollectSecurityConfigInstanceRegistryWMI leaves it where the values aren't in the registry */
                    row["IsSysAdmin"] = false;
                    row["IsRegistryReadable"] = false;
                    foreach (var column in new[] { "NumErrorLogs", "AuditLevel", "HideInstance", "ForceEncryption", "ForceStrictEncryption" })
                    {
                        row[column] = DBNull.Value;
                    }
                    row["IsRegistryReadFromWMI"] = true;
                });
                Assert.AreEqual(true, Query($"SELECT IsRegistryReadFromWMI FROM SecurityCheck.InstanceConfig WHERE InstanceID = {instanceID}").Rows[0]["IsRegistryReadFromWMI"]);

                using var cn = new SqlConnection(RepositoryConnectionString);
                cn.Open();

                Dictionary<int, DataRow> Evaluate(string isRegistryReadFromWMI)
                {
                    using var tran = cn.BeginTransaction();
                    Execute(cn, tran, $@"
UPDATE SecurityCheck.InstanceConfig SET IsRegistryReadFromWMI = {isRegistryReadFromWMI} WHERE InstanceID = {instanceID};
DECLARE @IDs dbo.IDs;
INSERT INTO @IDs(ID) VALUES({instanceID});
EXEC SecurityCheck.Results_Upd @InstanceIDs = @IDs, @Force = 1;");
                    var result = new DataTable();
                    using (var cmd = new SqlCommand($@"
SELECT R.CheckID, R.Result, R.ResultDetails, F.Details
FROM SecurityCheck.Results R
LEFT JOIN SecurityCheck.Findings F ON F.InstanceID = R.InstanceID AND F.CheckID = R.CheckID
WHERE R.InstanceID = {instanceID} AND R.CheckID IN(50, 62, 64)", cn, tran))
                    {
                        new SqlDataAdapter(cmd).Fill(result);
                    }
                    tran.Rollback();
                    return result.Rows.Cast<DataRow>().ToDictionary(r => (int)r["CheckID"]);
                }

                var read = Evaluate("1");
                Assert.AreEqual("Fail", read[50]["Result"], "HideInstance isn't set - not hidden");
                Assert.AreNotEqual("Unknown", read[64]["Result"], "NumErrorLogs isn't set - SQL Server keeps 6");
                Assert.AreEqual("Unknown", read[62]["Result"]);
                StringAssert.StartsWith((string)read[62]["ResultDetails"], "Login auditing (AuditLevel) isn't set in the registry.");

                const string unavailable = "Registry settings couldn't be read - the collection needs sysadmin, or WMI access to the server (local administrator, with NoWMI off).";
                var notRead = Evaluate("NULL");
                foreach (var checkID in new[] { 50, 62, 64 })
                {
                    Assert.AreEqual("Unknown", notRead[checkID]["Result"], $"Check {checkID}: WMI wasn't read (NoWMI, or no Windows access)");
                    Assert.AreEqual(unavailable, notRead[checkID]["ResultDetails"], $"Check {checkID}");
                }
            }
            finally
            {
                await CollectSecurityConfigAsync();
                using var cn = new SqlConnection(RepositoryConnectionString);
                cn.Open();
                Execute(cn, "EXEC SecurityCheck.Results_Upd @Force = 1");
            }
        }

        /// <summary>
        /// An import evaluates the instance's checks, so they're up to date without waiting for the summary to be refreshed (which can be when someone
        /// opens the Summary tab).
        /// </summary>
        [TestMethod]
        public async Task ImportEvaluatesTheInstance()
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            Execute(cn, $"DELETE SecurityCheck.Evaluations WHERE InstanceID = {instanceID}");
            var collector = await DBCollector.CreateAsync(new DBADashSource(MasterConnectionString) { ConnectionID = ConnectionID }, "DBADashTest", disableRetry: true);
            await collector.CollectAsync(new[] { CollectionType.SysConfig });
            await new DBImporter(collector.Data, RepositoryConnectionString, DBADashAgent.GetCurrent()).UpdateAsync();
            Assert.AreEqual(1, (int)Scalar(cn, $"SELECT COUNT(*) FROM SecurityCheck.Evaluations WHERE InstanceID = {instanceID}"), "Evaluated by the import");
        }

        /// <summary>A check whose findings are all excluded passes.  Exclusions for all instances (-1) apply too.</summary>
        [TestMethod]
        public void Exclusions()
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            Assert.AreEqual(1, Findings(22).Count(r => (string)r["Item"] == TestDB));
            try
            {
                ExclusionAdd(cn, -1, 22, "DBADashSec" + Suffix + "%", "Test");
                var finding = Findings(22).Single(r => (string)r["Item"] == TestDB);
                Assert.AreEqual(true, finding["IsExcluded"]);
                Assert.AreEqual("Test", finding["ExclusionReason"]);
                Assert.AreEqual("Root", finding["ExclusionLevel"]);
                var result = Result(22);
                Assert.IsTrue((int)result["ExcludedCount"] >= 1);
                if ((int)result["FindingCount"] == 1)
                {
                    Assert.AreEqual(4, result["Status"], "All findings excluded");
                }

                ExclusionAdd(cn, instanceID, 22, TestDB, "Instance");
                Assert.AreEqual("Instance", Findings(22).Single(r => (string)r["Item"] == TestDB)["ExclusionLevel"], "The instance's own exclusion is used first");

                string Levels(object instance)
                {
                    using var cmd = new SqlCommand("dbo.SecurityCheckExclusions_Get", cn) { CommandType = CommandType.StoredProcedure };
                    cmd.Parameters.AddWithValue("InstanceID", instance);
                    cmd.Parameters.AddWithValue("CheckID", 22);
                    var dt = new DataTable();
                    new SqlDataAdapter(cmd).Fill(dt);
                    return string.Join(",", dt.Rows.Cast<DataRow>().Select(r => (string)r["ExclusionLevel"]));
                }
                Assert.AreEqual("Root", Levels(-1), "The root's own");
                Assert.AreEqual("Root,Instance", Levels(instanceID), "The instance's and those for all instances");
                Assert.AreEqual("Root,Instance", Levels(DBNull.Value), "Every level");
            }
            finally
            {
                Execute(cn, "DELETE SecurityCheck.Exclusions WHERE CheckID = 22");
            }
            Assert.AreEqual(false, Findings(22).Single(r => (string)r["Item"] == TestDB)["IsExcluded"]);
        }

        /// <summary>The instance's notes are shown with its results, otherwise the root's.  Notes alone don't change where the configuration comes from.</summary>
        [TestMethod]
        public void Notes()
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            try
            {
                ConfigUpd(cn, 36, notes: "  Root notes  ", instance: -1);
                Assert.AreEqual("Root notes", Result(36)["Notes"]);
                Assert.AreEqual("Default", Result(36)["ConfiguredLevel"]);
                Assert.AreEqual(1, Result(36)["Status"], "Notes alone inherit the rest of the configuration");

                ConfigUpd(cn, 36, severity: 2, notes: "Instance notes");
                Assert.AreEqual("Instance notes", Result(36)["Notes"]);
                Assert.AreEqual("Instance", Result(36)["ConfiguredLevel"]);

                var ds = ReportGet();
                Assert.AreEqual("Root notes", ds.Tables[1].Rows.Cast<DataRow>().Single(r => (int)r["CheckID"] == 36)["Notes"], "The check's notes for all instances");
                Assert.AreEqual("Instance notes", ds.Tables[2].Rows.Cast<DataRow>().Single(r => (int)r["CheckID"] == 36)["Notes"]);

                var config = Query($"EXEC dbo.SecurityCheckConfig_Get @InstanceID = {instanceID}").Rows.Cast<DataRow>().Single(r => (int)r["CheckID"] == 36);
                Assert.AreEqual("Instance notes", config["InstanceNotes"]);
                Assert.AreEqual("Root notes", config["RootNotes"]);
                Assert.IsFalse(string.IsNullOrEmpty(config["UpdatedBy"] as string));
                Assert.AreNotEqual(DBNull.Value, config["UpdatedDate"]);

                ConfigUpd(cn, 36, severity: 2, notes: " ");
                Assert.AreEqual("Root notes", Result(36)["Notes"], "Blank notes are removed");
            }
            finally
            {
                ConfigUpd(cn, 36);
                ConfigUpd(cn, 36, instance: -1);
            }
            Assert.AreEqual(0, (int)Scalar(cn, "SELECT COUNT(*) FROM SecurityCheck.Config WHERE CheckID = 36"), "No configuration is kept when everything inherits");
        }

        [TestMethod]
        public void References()
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            try
            {
                Assert.AreEqual((3, 0), ReferencesAdd(cn, false, (36, " Test FW ", " 1.2 "), (36, "Test FW", "1.10"), (36, "", "Local-7")));
                Assert.AreEqual("Local-7; Test FW: 1.2, 1.10", ReferenceList(36));
                Assert.AreEqual((0, 0), ReferencesAdd(cn, false, (36, "Test FW", "1.2"), (36, "Test FW", "1.2")), "Existing references are skipped");

                var ds = ReportGet();
                Assert.IsTrue(ds.Tables[1].Rows.Cast<DataRow>().All(r => r.IsNull("ReferenceList")), "Filled from the references result set by the app");
                SecurityReportReferences.SplitByFramework(ds);
                foreach (var table in new[] { ds.Tables[1], ds.Tables[2] })
                {
                    var check36 = table.Rows.Cast<DataRow>().First(r => (int)r["CheckID"] == 36);
                    Assert.AreEqual("Local-7", check36["ReferenceList"], "Without a framework");
                    Assert.AreEqual("1.2, 1.10", check36["Framework: Test FW"], "In number order");
                }
                Assert.AreEqual(DBNull.Value, ds.Tables[1].Rows.Cast<DataRow>().Single(r => (int)r["CheckID"] == 37)["Framework: Test FW"], "No references");

                Assert.AreEqual((1, 2), ReferencesAdd(cn, true, (37, "Test FW", "2.1")), "Replacing a framework's references leaves the others");
                Assert.AreEqual("Local-7", ReferenceList(36));
                Assert.AreEqual("Test FW: 2.1", ReferenceList(37));

                using var get = new SqlCommand("dbo.SecurityCheckReferences_Get", cn) { CommandType = CommandType.StoredProcedure };
                var refs = new DataSet();
                new SqlDataAdapter(get).Fill(refs);
                CollectionAssert.Contains(refs.Tables[1].Rows.Cast<DataRow>().Select(r => (string)r["Framework"]).ToList(), "Test FW");
                Assert.IsFalse(refs.Tables[1].Rows.Cast<DataRow>().Any(r => (string)r["Framework"] == ""), "Blank isn't a framework");

                var referenceID = refs.Tables[0].Rows.Cast<DataRow>().Single(r => (string)r["Reference"] == "Local-7")["ReferenceID"];
                Execute(cn, $"EXEC dbo.SecurityCheckReference_Del @ReferenceID = {referenceID}");
                Assert.IsNull(ReferenceList(36));

                var unknown = Assert.ThrowsExactly<SqlException>(() => ReferencesAdd(cn, false, (37, "Test FW", "2.2"), (99999, "Test FW", "x")));
                StringAssert.Contains(unknown.Message, "Security check not found: 99999");
                Assert.ThrowsExactly<SqlException>(() => ReferencesAdd(cn, false, (37, "Test FW", "2.2"), (37, "Test FW", " ")), "Blank reference");
                Assert.AreEqual("Test FW: 2.1", ReferenceList(37), "Nothing is added when a reference is rejected");

                var delete = Assert.ThrowsExactly<SqlException>(() => Execute(cn, "DELETE SecurityCheck.Checks WHERE CheckID = 37"), "A check with references can't be deleted - it's made inactive instead");
                StringAssert.Contains(delete.Message, "REFERENCE constraint");
                Assert.AreEqual("Test FW: 2.1", ReferenceList(37));
            }
            finally
            {
                Execute(cn, "DELETE SecurityCheck.Refs WHERE CheckID IN(36, 37)");
            }
        }

        /// <summary>The configuration's references (SecurityCheckConfig_Get's rows) are in number order within each framework - 1.2 before 1.10, AC-2 before AC-10.</summary>
        [TestMethod]
        public void ReferencesNumberOrder()
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            string[] expected = ["1.2", "1.2 (Level 2)", "1.2.1", "1.9", "1.10", "2", "10", "AC-2", "AC-6(1)", "AC-10", "x.1"];
            try
            {
                ReferencesAdd(cn, false, Enumerable.Reverse(expected).Select(r => (36, "Sort FW", r)).Append((36, "A FW", "3")).ToArray());
                Assert.AreEqual("A FW: 3; Sort FW: " + string.Join(", ", expected), ReferenceList(36));
            }
            finally
            {
                Execute(cn, "DELETE SecurityCheck.Refs WHERE CheckID = 36");
            }
        }

        /// <summary>
        /// Choosing a framework limits the report to the checks it maps - the instances' status and counts too - and shows only its references,
        /// without the framework's name.  A blank framework is all checks.
        /// </summary>
        [TestMethod]
        public void ReportFrameworkFilter()
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            var failedCheck = (int)Scalar(cn, $"SELECT MIN(CheckID) FROM SecurityCheck.CheckStatus WHERE InstanceID = {instanceID} AND Status IN(1, 2) AND CheckID NOT IN(36, 37)");
            int[] mapped = [36, failedCheck];
            try
            {
                ReferencesAdd(cn, false, (36, "Filter FW", "1.1"), (failedCheck, "Filter FW", "1.2"), (failedCheck, "Other FW", "9"), (37, "Other FW", "8"));

                var all = ReportGet();
                Assert.AreEqual(all.Tables[1].Rows.Count, ReportGet(" ").Tables[1].Rows.Count, "Blank is all checks");
                var allRefs = all.Tables[4].Rows.Cast<DataRow>().Select(r => ((int)r["CheckID"], (string)r["Framework"], (string)r["Reference"])).ToList();
                CollectionAssert.IsSubsetOf(new[] { (36, "Filter FW", "1.1"), (failedCheck, "Filter FW", "1.2"), (failedCheck, "Other FW", "9"), (37, "Other FW", "8") }, allRefs, "A row per reference");

                SecurityReportReferences.SplitByFramework(all);
                Assert.AreEqual(4, all.Tables.Count);
                var checkRow = all.Tables[1].Rows.Cast<DataRow>().Single(r => (int)r["CheckID"] == failedCheck);
                Assert.AreEqual("1.2", checkRow["Framework: Filter FW"], "All frameworks' references without a filter");
                Assert.AreEqual("9", checkRow["Framework: Other FW"]);
                Assert.AreEqual("Other FW", all.Tables[2].Columns["Framework: Other FW"]!.Caption);

                var ds = ReportGet("Filter FW");
                CollectionAssert.AreEquivalent(mapped, ds.Tables[1].Rows.Cast<DataRow>().Select(r => (int)r["CheckID"]).ToList(), "Checks");
                CollectionAssert.AreEquivalent(mapped, ds.Tables[2].Rows.Cast<DataRow>().Select(r => (int)r["CheckID"]).ToList(), "Results");
                Assert.IsTrue(ds.Tables[3].Rows.Count > 0 && ds.Tables[3].Rows.Cast<DataRow>().All(r => mapped.Contains((int)r["CheckID"])), "Findings");
                CollectionAssert.AreEquivalent(new[] { "Filter FW" }, ds.Tables[4].Rows.Cast<DataRow>().Select(r => (string)r["Framework"]).Distinct().ToList(), "Only the framework's references");
                var split = ReportGet("Filter FW");
                SecurityReportReferences.SplitByFramework(split);
                Assert.AreEqual("1.2", split.Tables[1].Rows.Cast<DataRow>().Single(r => (int)r["CheckID"] == failedCheck)["Framework: Filter FW"]);
                Assert.AreEqual("1.1", split.Tables[2].Rows.Cast<DataRow>().Single(r => (int)r["CheckID"] == 36)["Framework: Filter FW"]);
                Assert.IsFalse(split.Tables[1].Columns.Contains("Framework: Other FW"), "Only the framework's column");

                var instance = ds.Tables[0].Rows.Cast<DataRow>().Single();
                var counts = new[] { "CriticalCount", "WarningCount", "PassedCount", "NotCheckedCount", "DisabledCount" }.Sum(c => (int)instance[c]);
                Assert.AreEqual(2, counts, "The instance's counts are of the framework's checks");
                var failed = ds.Tables[2].Rows.Cast<DataRow>().Single(r => (int)r["CheckID"] == failedCheck);
                Assert.AreEqual(ds.Tables[2].Rows.Cast<DataRow>().Select(r => (int)r["Status"]).Where(s => s is 1 or 2 or 4).Min(), instance["SecurityStatus"], "The worst of the framework's checks");
                StringAssert.Contains((string)instance["Summary"], (string)failed["CheckName"]);
                var otherFailed = all.Tables[2].Rows.Cast<DataRow>().Where(r => (int)r["Status"] is 1 or 2 && !mapped.Contains((int)r["CheckID"])).Select(r => (string)r["CheckName"]);
                Assert.IsFalse(otherFailed.Any(name => ((string)instance["Summary"]).Contains(name)), "The summary names only the framework's failed checks");

                ds = ReportGet("No such framework");
                Assert.AreEqual(0, ds.Tables[1].Rows.Count + ds.Tables[2].Rows.Count + ds.Tables[3].Rows.Count);
                Assert.AreEqual("No checks.", ds.Tables[0].Rows[0]["Summary"], "The instance is still shown");
                Assert.AreEqual(3, ds.Tables[0].Rows[0]["SecurityStatus"]);
            }
            finally
            {
                Execute(cn, "DELETE SecurityCheck.Refs WHERE Framework IN(N'Filter FW', N'Other FW')");
            }
        }

        /// <summary>A check that's no longer used keeps its row (and number) but isn't evaluated, shown or configurable.</summary>
        [TestMethod]
        public void InactiveCheck()
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            try
            {
                Execute(cn, "UPDATE SecurityCheck.Checks SET IsActive = 0 WHERE CheckID = 33");
                Assert.AreEqual(0, Query($"SELECT * FROM SecurityCheck.CheckStatus WHERE InstanceID = {instanceID} AND CheckID = 33").Rows.Count, "Not shown");
                Assert.IsFalse(Query("EXEC dbo.SecurityCheckConfig_Get").Rows.Cast<DataRow>().Any(r => (int)r["CheckID"] == 33), "Not configurable");
                Assert.ThrowsExactly<SqlException>(() => ConfigUpd(cn, 33, isEnabled: false));
                Execute(cn, "EXEC SecurityCheck.Results_Upd @Force = 1");
                Assert.AreEqual(0, (int)Scalar(cn, $"SELECT COUNT(*) FROM SecurityCheck.Results WHERE InstanceID = {instanceID} AND CheckID = 33"), "Not evaluated");
            }
            finally
            {
                Execute(cn, "UPDATE SecurityCheck.Checks SET IsActive = 1 WHERE CheckID = 33");
                Execute(cn, "EXEC SecurityCheck.Results_Upd @Force = 1");
            }
            Assert.AreEqual(1, Query($"SELECT * FROM SecurityCheck.CheckStatus WHERE InstanceID = {instanceID} AND CheckID = 33").Rows.Count);
        }

        /// <summary>
        /// The checks are loaded into a table variable keyed on CheckID before they're merged, so a CheckID used twice (e.g. by two branches that
        /// each added a check) fails the deployment rather than one check replacing the other - as does a category that doesn't exist.
        /// </summary>
        [TestMethod]
        public void SeedRejectsRepeatedCheckIDsAndUnknownCategories()
        {
            var script = File.ReadAllText(Path.Combine(MessageAuthorizationTests.FindRepositoryRoot(), "DBADashDB", "Script.PostDeployment1.sql"));
            var start = script.IndexOf("DECLARE @SecurityChecks TABLE(", StringComparison.Ordinal);
            var end = script.IndexOf("MERGE INTO SecurityCheck.Checks AS T", start, StringComparison.Ordinal);
            Assert.IsTrue(start >= 0 && end > start, "The checks are staged in @SecurityChecks before the MERGE");
            var staging = script[start..end];
            var firstRow = staging.Split('\n').First(l => l.StartsWith("(1,N'"));

            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            Execute(cn, staging + "\nIF (SELECT COUNT(*) FROM @SecurityChecks) = 0 THROW 50000, 'No checks', 1;");

            var repeated = Assert.ThrowsExactly<SqlException>(() => Execute(cn, staging.Replace(firstRow, firstRow.TrimEnd() + "\n" + firstRow)));
            StringAssert.Contains(repeated.Message, "PRIMARY KEY");

            var unknownCategory = firstRow.Replace("(1,N'Server',", "(1,N'Not a category',");
            var unknown = Assert.ThrowsExactly<SqlException>(() => Execute(cn, staging.Replace(firstRow, unknownCategory)));
            StringAssert.Contains(unknown.Message, "CategoryID");
        }

        /// <summary>No server audit (or one that doesn't capture a group) fails - not only an audit that's misconfigured.</summary>
        [TestMethod]
        public void MissingServerAuditFails()
        {
            if (Query($"SELECT 1 FROM SecurityCheck.Audits WHERE InstanceID = {instanceID}").Rows.Count > 0)
            {
                Assert.Inconclusive("The server has a server audit");
            }
            Assert.AreEqual("Fail", Result(60)["Result"]);
            CollectionAssert.Contains(Findings(60).Select(r => (string)r["Item"]).ToList(), "FAILED_LOGIN_GROUP");
        }

        /// <summary>
        /// Against the build reference (downloaded from the SQL Patching tab - not included in a new repository).  Updating it re-evaluates the
        /// instances.  The threshold is the number of cumulative updates behind that's allowed.
        /// </summary>
        [TestMethod]
        public void Patching()
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            StringAssert.Contains((string)Result(2)["ResultDetails"], "isn't in the build reference");
            try
            {
                Execute(cn, $@"
INSERT INTO dbo.BuildReference(BuildReferenceVersion, BuildReferenceUpdated, Version, Name, Major, Minor, Build, Revision, LatestVersion, SPBehind, CUBehind, IsCurrentBuild, SupportedUntil)
SELECT SYSUTCDATETIME(), DATEADD(s, 1, SYSUTCDATETIME()), N'Test', N'Test build', ProductMajorVersion, ProductMinorVersion, ProductBuild, ProductRevision, N'99.0.0.0', 0, 2, 0, '20000101'
FROM dbo.Instances
WHERE InstanceID = {instanceID}");
                System.Threading.Thread.Sleep(1100);
                Execute(cn, "EXEC SecurityCheck.Results_Upd");
                Assert.AreEqual("Fail", Result(2)["Result"], "2 cumulative updates behind");
                StringAssert.Contains((string)Findings(2).Single()["Details"], "2 cumulative update(s) behind");
                Assert.AreEqual(1, Result(1)["Status"], "Out of support is critical");
                Assert.AreEqual(2, Result(2)["Status"], "Within the default critical threshold - at the check's severity");
                Assert.IsFalse((bool)Findings(2).Single()["IsCritical"]);

                ConfigUpd(cn, 2, criticalThreshold: 1);
                Execute(cn, "EXEC SecurityCheck.Results_Upd");
                var result = Result(2);
                Assert.AreEqual(1, result["Status"], "Beyond the critical threshold");
                Assert.AreEqual(1, result["CriticalThreshold"]);
                Assert.AreEqual(1, result["CriticalCount"]);
                Assert.IsTrue((bool)Findings(2).Single()["IsCritical"]);
                Assert.AreEqual(1, ReportGet().Tables[3].Rows.Cast<DataRow>().Single(r => (int)r["CheckID"] == 2)["Status"], "The finding is critical");

                Execute(cn, $"INSERT INTO SecurityCheck.Exclusions(InstanceID, CheckID, ItemPattern) VALUES({instanceID}, 2, N'%')");
                Assert.AreEqual(4, Result(2)["Status"], "An excluded critical finding passes");
                Execute(cn, $"DELETE SecurityCheck.Exclusions WHERE InstanceID = {instanceID} AND CheckID = 2");

                ConfigUpd(cn, 2, threshold: 2, criticalThreshold: 1);
                Execute(cn, "EXEC SecurityCheck.Results_Upd");
                Assert.AreEqual("Pass", Result(2)["Result"], "2 cumulative updates behind are allowed - the critical threshold only applies to findings");
            }
            finally
            {
                ConfigUpd(cn, 2);
                Execute(cn, $"DELETE SecurityCheck.Exclusions WHERE InstanceID = {instanceID} AND CheckID = 2");
                Execute(cn, "DELETE dbo.BuildReference WHERE Version = N'Test'");
                Execute(cn, "EXEC SecurityCheck.Results_Upd @Force = 1");
            }
        }

        /// <summary>An instance is only evaluated again when something it reads has changed (or it's been a day).</summary>
        [TestMethod]
        public void EvaluationIsIncremental()
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            Execute(cn, "EXEC SecurityCheck.Results_Upd");
            var evaluated = (DateTime)Scalar(cn, $"SELECT EvaluatedDate FROM SecurityCheck.Evaluations WHERE InstanceID = {instanceID}");
            System.Threading.Thread.Sleep(50);
            Execute(cn, "EXEC SecurityCheck.Results_Upd");
            Assert.AreEqual(evaluated, (DateTime)Scalar(cn, $"SELECT EvaluatedDate FROM SecurityCheck.Evaluations WHERE InstanceID = {instanceID}"), "Nothing changed");
            Execute(cn, "EXEC SecurityCheck.Results_Upd @Force = 1");
            Assert.AreNotEqual(evaluated, (DateTime)Scalar(cn, $"SELECT EvaluatedDate FROM SecurityCheck.Evaluations WHERE InstanceID = {instanceID}"), "Forced");
        }

        /// <summary>
        /// A collection imported late - newer than its own last import, but older than the latest collection - is evaluated too
        /// (Evaluations.DataChecksum): the latest collection date doesn't change.
        /// </summary>
        [TestMethod]
        public void LateImportIsEvaluated()
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            using var tran = cn.BeginTransaction();
            (DateTime EvaluatedDate, DateTime DataDate) Evaluation()
            {
                using var cmd = new SqlCommand($"SELECT EvaluatedDate, DataDate FROM SecurityCheck.Evaluations WHERE InstanceID = {instanceID}", cn, tran);
                using var rdr = cmd.ExecuteReader();
                rdr.Read();
                return (rdr.GetDateTime(0), rdr.GetDateTime(1));
            }
            // An hour behind the latest of the other collections the checks read, then evaluated
            Execute(cn, tran, $@"UPDATE CD SET SnapshotDate = DATEADD(hh, -1, (SELECT MAX(SnapshotDate) FROM dbo.CollectionDates WHERE InstanceID = {instanceID} AND Reference IN('SecurityConfig', 'ServerPermissions', 'Databases')))
FROM dbo.CollectionDates CD
WHERE CD.InstanceID = {instanceID}
AND CD.Reference = 'ServerPrincipals';
EXEC SecurityCheck.Results_Upd;");
            var before = Evaluation();
            System.Threading.Thread.Sleep(50);
            Execute(cn, tran, "EXEC SecurityCheck.Results_Upd");
            Assert.AreEqual(before, Evaluation(), "Nothing changed");

            Execute(cn, tran, $"UPDATE dbo.CollectionDates SET SnapshotDate = DATEADD(mi, 30, SnapshotDate) WHERE InstanceID = {instanceID} AND Reference = 'ServerPrincipals'");
            Execute(cn, tran, "EXEC SecurityCheck.Results_Upd");
            var after = Evaluation();
            Assert.AreEqual(before.DataDate, after.DataDate, "Still older than the latest collection");
            Assert.AreNotEqual(before.EvaluatedDate, after.EvaluatedDate, "Imported late");
            tran.Rollback();
        }

        /// <summary>Connections are unknown where they couldn't be read (the counts are NULL), unless Force Encryption is on.</summary>
        [TestMethod]
        public void ConnectionsThatCantBeRead()
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            using var tran = cn.BeginTransaction();
            DataRow Check52()
            {
                var dt = new DataTable();
                new SqlDataAdapter(new SqlCommand($"SELECT * FROM SecurityCheck.CheckStatus WHERE InstanceID = {instanceID} AND CheckID = 52", cn, tran)).Fill(dt);
                return dt.Rows.Cast<DataRow>().Single();
            }
            Execute(cn, tran, $@"EXEC dbo.SecurityCheckConfig_Upd @InstanceID = {instanceID}, @CheckID = 52, @IsEnabled = 1, @Severity = NULL, @Threshold = NULL, @CriticalThreshold = NULL, @Notes = NULL;
UPDATE SecurityCheck.InstanceConfig SET CanViewServerState = 1, ForceEncryption = 0, EncryptedConnectionCount = NULL, UnencryptedConnectionCount = NULL, UnencryptedConnectionSample = NULL WHERE InstanceID = {instanceID};
EXEC SecurityCheck.Results_Upd @Force = 1;");
            var result = Check52();
            Assert.AreEqual("Unknown", result["Result"], "Not read, whatever the permission");
            Assert.AreEqual("The collection needs VIEW SERVER STATE (or VIEW SERVER PERFORMANCE STATE from SQL 2022) to see connections.", result["ResultDetails"]);

            Execute(cn, tran, $@"UPDATE SecurityCheck.InstanceConfig SET ForceEncryption = 1 WHERE InstanceID = {instanceID};
EXEC SecurityCheck.Results_Upd @Force = 1;");
            Assert.AreNotEqual("Unknown", Check52()["Result"], "Force Encryption is on");

            Execute(cn, tran, $@"UPDATE SecurityCheck.InstanceConfig SET ForceEncryption = 0, EncryptedConnectionCount = 1, UnencryptedConnectionCount = 0 WHERE InstanceID = {instanceID};
EXEC SecurityCheck.Results_Upd @Force = 1;");
            Assert.AreEqual("Pass", Check52()["Result"], "Read");
            tran.Rollback();
        }

        [TestMethod]
        public void Summary()
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            Execute(cn, "EXEC dbo.Summary_Upd");
            var summary = Query($"SELECT SecurityStatus, SecurityStatusDescription FROM SecurityCheck.Summary WHERE InstanceID = {instanceID}").Rows[0];
            Assert.AreEqual(1, summary["SecurityStatus"], "Blank passwords are critical");
            var description = (string)summary["SecurityStatusDescription"];
            StringAssert.Contains(description, " critical");
            StringAssert.Contains(description, "No blank passwords");
            Assert.IsFalse(description.Contains("permissions granted to public"), "Disabled checks aren't included: " + description);
        }

        [TestMethod]
        public void Report()
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            using var cmd = new SqlCommand("dbo.SecurityCheckReport_Get", cn) { CommandType = CommandType.StoredProcedure };
            var ids = new DataTable();
            ids.Columns.Add("ID", typeof(int));
            ids.Rows.Add(instanceID);
            cmd.Parameters.AddWithValue("InstanceIDs", ids);
            var ds = new DataSet();
            new SqlDataAdapter(cmd).Fill(ds);
            Assert.AreEqual(5, ds.Tables.Count, "Instances, checks, results, findings and references");
            Assert.AreEqual(1, ds.Tables[0].Rows[0]["SecurityStatus"]);
            Assert.AreEqual(ds.Tables[1].Rows.Count, ds.Tables[2].Rows.Count, "One instance - a result per check");
            Assert.IsTrue(ds.Tables[3].Rows.Cast<DataRow>().Any(r => (string)r["Item"] == BlankPasswordLogin && (int)r["Status"] == 1));
            Assert.IsTrue(ds.Tables[3].Rows.Cast<DataRow>().Any(r => (int)r["CheckID"] == 27 && (int)r["Status"] == 8), "Findings of disabled checks are shown as disabled");

            cmd.Parameters.AddWithValue("IncludeNA", false);
            cmd.Parameters.AddWithValue("IncludeOK", false);
            ds = new DataSet();
            new SqlDataAdapter(cmd).Fill(ds);
            Assert.IsTrue(ds.Tables[2].Rows.Cast<DataRow>().All(r => (int)r["Status"] is 1 or 2), "Status filter");
            Assert.IsTrue(ds.Tables[3].Rows.Cast<DataRow>().All(r => (int)r["Status"] is 1 or 2), "Status filter");
        }

        [TestMethod]
        public void InstanceDelete()
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            cn.Open();
            using var tran = cn.BeginTransaction();
            using var cmd = new SqlCommand("dbo.Instance_Del", cn, tran) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("InstanceID", instanceID);
            cmd.Parameters.AddWithValue("HardDelete", true);
            Execute(cn, tran, $"UPDATE dbo.Instances SET IsActive = 0 WHERE InstanceID = {instanceID}");
            Execute(cn, tran, $"UPDATE dbo.CollectionDates SET SnapshotDate = DATEADD(d, -2, SnapshotDate) WHERE InstanceID = {instanceID}");
            Execute(cn, tran, $"INSERT INTO SecurityCheck.Config(InstanceID, CheckID, IsEnabled) VALUES({instanceID}, 27, 1)");
            Execute(cn, tran, $"INSERT INTO SecurityCheck.Exclusions(InstanceID, CheckID, ItemPattern) VALUES({instanceID}, 20, N'x')");
            cmd.ExecuteNonQuery();
            foreach (var table in new[] { "Results", "Findings", "Evaluations", "Config", "Exclusions", "InstanceConfig", "SQLLogins", "DatabaseObjects", "Summary" })
            {
                using var count = new SqlCommand($"SELECT COUNT(*) FROM SecurityCheck.{table} WHERE InstanceID = {instanceID}", cn, tran);
                Assert.AreEqual(0, (int)count.ExecuteScalar()!, table);
            }
            tran.Rollback();
        }

        private static DataRow Result(int checkID) =>
            Query($"SELECT * FROM SecurityCheck.CheckStatus WHERE InstanceID = {instanceID} AND CheckID = {checkID}").Rows.Cast<DataRow>().Single();

        private static List<DataRow> Findings(int checkID) =>
            Query($"SELECT * FROM SecurityCheck.FindingsInfo WHERE InstanceID = {instanceID} AND CheckID = {checkID}").Rows.Cast<DataRow>().ToList();

        private static void ConfigUpd(SqlConnection cn, int checkID, bool? isEnabled = null, int? severity = null, int? threshold = null, int? instance = null, string? notes = null, int? criticalThreshold = null)
        {
            using var cmd = new SqlCommand("dbo.SecurityCheckConfig_Upd", cn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("InstanceID", instance ?? instanceID);
            cmd.Parameters.AddWithValue("CheckID", checkID);
            cmd.Parameters.AddWithValue("IsEnabled", (object?)isEnabled ?? DBNull.Value);
            cmd.Parameters.AddWithValue("Severity", (object?)severity ?? DBNull.Value);
            cmd.Parameters.AddWithValue("Threshold", (object?)threshold ?? DBNull.Value);
            cmd.Parameters.AddWithValue("CriticalThreshold", (object?)criticalThreshold ?? DBNull.Value);
            cmd.Parameters.AddWithValue("Notes", (object?)notes ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }

        private static (int Added, int Deleted) ReferencesAdd(SqlConnection cn, bool replaceFrameworks, params (int CheckID, string Framework, string Reference)[] references)
        {
            var tvp = new DataTable();
            tvp.Columns.Add("CheckID", typeof(int));
            tvp.Columns.Add("Framework", typeof(string));
            tvp.Columns.Add("Reference", typeof(string));
            foreach (var (checkID, framework, reference) in references)
            {
                tvp.Rows.Add(checkID, framework, reference);
            }
            using var cmd = new SqlCommand("dbo.SecurityCheckReferences_Add", cn) { CommandType = CommandType.StoredProcedure };
            var p = cmd.Parameters.AddWithValue("References", tvp);
            p.SqlDbType = SqlDbType.Structured;
            p.TypeName = "dbo.SecurityCheckReferenceList";
            cmd.Parameters.AddWithValue("ReplaceFrameworks", replaceFrameworks);
            using var rdr = cmd.ExecuteReader();
            rdr.Read();
            return (rdr.GetInt32(0), rdr.GetInt32(1));
        }

        /// <summary>The check's references as the configuration shows them - SecurityCheckConfig_Get's rows, combined as the app does</summary>
        private static string? ReferenceList(int checkID)
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            using var cmd = new SqlCommand("dbo.SecurityCheckConfig_Get", cn) { CommandType = CommandType.StoredProcedure };
            var ds = new DataSet();
            new SqlDataAdapter(cmd).Fill(ds);
            SecurityReportReferences.SetReferenceList(ds.Tables[0], ds.Tables[1]);
            return ds.Tables[0].Rows.Cast<DataRow>().Single(r => (int)r["CheckID"] == checkID)["ReferenceList"] as string;
        }

        private static DataSet ReportGet(string? framework = null)
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            using var cmd = new SqlCommand("dbo.SecurityCheckReport_Get", cn) { CommandType = CommandType.StoredProcedure };
            var ids = new DataTable();
            ids.Columns.Add("ID", typeof(int));
            ids.Rows.Add(instanceID);
            cmd.Parameters.AddWithValue("InstanceIDs", ids);
            cmd.Parameters.AddWithValue("Framework", (object?)framework ?? DBNull.Value);
            var ds = new DataSet();
            new SqlDataAdapter(cmd).Fill(ds);
            return ds;
        }

        private static void ExclusionAdd(SqlConnection cn, int instance, int checkID, string pattern, string reason)
        {
            using var cmd = new SqlCommand("dbo.SecurityCheckExclusion_Add", cn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("InstanceID", instance);
            cmd.Parameters.AddWithValue("CheckID", checkID);
            cmd.Parameters.AddWithValue("ItemPattern", pattern);
            cmd.Parameters.AddWithValue("Reason", reason);
            cmd.ExecuteNonQuery();
        }

        private static DataTable Query(string sql)
        {
            using var cn = new SqlConnection(RepositoryConnectionString);
            var dt = new DataTable();
            new SqlDataAdapter(new SqlCommand(sql, cn)).Fill(dt);
            return dt;
        }

        /// <summary>
        /// The end of the SQL Server error log, for a collection that failed: a severe error ("A severe error occurred on the current command") only says
        /// what went wrong there.  Empty where the log can't be read (LocalDB, or no sysadmin).
        /// </summary>
        private static object Scalar(SqlConnection cn, string sql)
        {
            using var cmd = new SqlCommand(sql, cn) { CommandTimeout = 120 };
            return cmd.ExecuteScalar()!;
        }

        private static void Execute(SqlConnection cn, string sql)
        {
            using var cmd = new SqlCommand(sql, cn) { CommandTimeout = 120 };
            cmd.ExecuteNonQuery();
        }

        private static void Execute(SqlConnection cn, SqlTransaction tran, string sql)
        {
            using var cmd = new SqlCommand(sql, cn, tran) { CommandTimeout = 120 };
            cmd.ExecuteNonQuery();
        }
    }
}
