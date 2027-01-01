using Microsoft.Data.SqlClient;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DBADash.Test
{
    /// <summary>
    /// Repository databases for the SQL tests.  Deploying the DACPAC takes most of a minute on a CI runner, so it's deployed once per test run
    /// - the way DBA Dash does it - and backed up.  Each class gets a database of its own, restored from the backup, which it drops when it's done.
    ///
    /// <para>A restored database has the collation, options, permissions and data that were deployed.  The exceptions are Service Broker, which a
    /// restore disables (see <see cref="CreateDatabase"/>), and the logical file names, which are the template's.  Tests of the deployment itself should use
    /// <see cref="DacpacUtility.DacpacService"/>.</para>
    /// </summary>
    internal static class RepositoryTemplate
    {
        private const int CommandTimeout = 300;
        private static readonly object Lock = new();
        private static readonly string Template = "DBADashTemplate_" + Guid.NewGuid().ToString("N");
        private static string? connectionString;
        private static string? folder;
        private static string? backupFile;
        private static List<(string Name, bool IsLog)> files = new();

        /// <summary>Creates a repository database, deploying the DACPAC if this is the first in the test run.</summary>
        /// <param name="masterConnectionString">Connection to master on the server to create the database on - the same for every class</param>
        /// <param name="database">Name of the new database.  The caller drops it.</param>
        public static void CreateDatabase(string masterConnectionString, string database)
        {
            lock (Lock)
            {
                // Not kept if it fails, so the next class tries again
                if (backupFile == null) CreateBackup(masterConnectionString);

                using var master = Open(masterConnectionString);
                var move = string.Join(", ", files.Select((f, i) => $"MOVE {Literal(f.Name)} TO {Literal($"{folder}{database}_{i}.{(f.IsLog ? "ldf" : "mdf")}")}"));
                // NEW_BROKER: Service Broker is enabled, as it is when deployed, with an identifier of its own - copies with the same one can't be enabled together
                Execute(master, $"RESTORE DATABASE [{database}] FROM DISK = {Literal(backupFile!)} WITH {move}, NEW_BROKER");
            }
        }

        /// <summary>Deletes the backup and its history.  Called when the test run ends.</summary>
        public static void Cleanup()
        {
            lock (Lock)
            {
                if (backupFile == null) return;
                try
                {
                    using var master = Open(connectionString!);
                    DeleteBackup(master, backupFile);
                }
                catch (SqlException ex)
                {
                    Console.WriteLine($"Unable to delete {backupFile}: {ex.Message}");
                }
                backupFile = null;
            }
        }

        private static void CreateBackup(string masterConnectionString)
        {
            using var master = Open(masterConnectionString);
            try
            {
                new DacpacUtility.DacpacService().ProcessDacPac(masterConnectionString, Template, MessageAuthorizationSqlTests.FindDacpac(), DBValidations.DBVersionStatusEnum.CreateDB);

                files = new List<(string, bool)>();
                using (var cmd = new SqlCommand($"SELECT name, physical_name, type FROM sys.master_files WHERE database_id = DB_ID('{Template}') ORDER BY file_id", master))
                using (var rdr = cmd.ExecuteReader())
                {
                    while (rdr.Read())
                    {
                        files.Add((rdr.GetString(0), rdr.GetByte(2) == 1));
                        // Next to the data file, where the SQL Server service account can write
                        if (files.Count == 1) folder = rdr.GetString(1)[..(rdr.GetString(1).LastIndexOfAny(new[] { '\\', '/' }) + 1)];
                    }
                }
                var file = $"{folder}{Template}.bak";
                try
                {
                    Execute(master, $"BACKUP DATABASE [{Template}] TO DISK = {Literal(file)} WITH INIT");
                }
                catch
                {
                    DeleteBackup(master, file);
                    throw;
                }
                connectionString = masterConnectionString;
                backupFile = file;
            }
            finally
            {
                // Not needed once it's backed up, and the tests collect from the server so it would be in their data
                SqlConnection.ClearAllPools();
                Execute(master, $"IF DB_ID('{Template}') IS NOT NULL BEGIN ALTER DATABASE [{Template}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Template}]; END");
            }
        }

        private static void DeleteBackup(SqlConnection master, string file)
        {
            try
            {
                Execute(master, $"EXEC msdb.dbo.sp_delete_database_backuphistory @database_name = {Literal(Template)}"); // And of the restores from it
                // By SQL Server, as the file belongs to its service account.  LocalDB says it isn't a backup file, but there it belongs to the user running the tests.
                Execute(master, $"EXEC master.dbo.xp_delete_file 0, {Literal(file)}");
            }
            catch (SqlException ex)
            {
                Console.WriteLine($"Unable to delete {file} with SQL Server: {ex.Message}"); // Only tidying up
            }
            try
            {
                if (File.Exists(file)) File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.WriteLine($"Unable to delete {file}: {ex.Message}");
            }
        }

        private static SqlConnection Open(string connectionString)
        {
            var cn = new SqlConnection(connectionString);
            cn.Open();
            return cn;
        }

        private static void Execute(SqlConnection cn, string sql)
        {
            using var cmd = new SqlCommand(sql, cn) { CommandTimeout = CommandTimeout };
            cmd.ExecuteNonQuery();
        }

        private static string Literal(string value) => $"N'{value.Replace("'", "''")}'";
    }
}
