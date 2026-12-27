using DBADash.EventLogs;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DBADash.Test
{
    /// <summary>
    /// Restarts of SQL Server: recorded by dbo.OSInfo_Upd, and the cause from events imported with dbo.RestartEvents_Upd as DBImporter does.
    /// Same server as <see cref="MessageAuthorizationSqlTests"/>.  The database is dropped afterwards.
    /// </summary>
    [TestClass]
    [TestCategory("SqlServer")]
    public class RestartSqlTests
    {
        private static readonly string? ServerConnectionString = Environment.GetEnvironmentVariable(MessageAuthorizationSqlTests.ServerEnvironmentVariable) is { Length: > 0 } cs ? cs : null;
        private static readonly string Repository = "DBADashRestartTest_" + Guid.NewGuid().ToString("N");

        /// <summary>When SQL Server started after the restart.  Recent, as an old one isn't pending.  Whole seconds</summary>
        private static readonly DateTime Start = new(DateTime.UtcNow.AddHours(-2).Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond);

        private static readonly DateTime LastSeen = Start.AddMinutes(-10);
        private const string System = RestartEventCollector.SystemEventName, Application = RestartEventCollector.ApplicationEventName;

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
                using var cmd = new SqlCommand($"IF DB_ID('{Repository}') IS NOT NULL BEGIN ALTER DATABASE [{Repository}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Repository}]; END", master) { CommandTimeout = 120 };
                cmd.ExecuteNonQuery();
            }
            catch (SqlException)
            {
                // The server wasn't available - nothing to clean up
            }
        }

        private static DataTable Query(string sql)
        {
            using var cn = new SqlConnection(ConnectionStringFor(Repository));
            cn.Open();
            using var da = new SqlDataAdapter(sql, cn);
            var dt = new DataTable();
            da.Fill(dt);
            return dt;
        }

        private static int AddInstance(string? containedAG = null)
        {
            var name = Guid.NewGuid().ToString("N");
            return (int)Query($"INSERT INTO dbo.Instances(Instance,ConnectionID,EngineEdition,IsActive,ShowInSummary,contained_availability_group_name) OUTPUT INSERTED.InstanceID VALUES(N'{name}',N'{name}',3,1,1,{(containedAG == null ? "NULL" : $"N'{containedAG}'")})").Rows[0][0];
        }

        /// <summary>Import an OSInfo collection.  The start time is local to the server, as it's collected</summary>
        private static void OSInfo(int instanceID, DateTime snapshotDate, DateTime startTimeLocal, int utcOffset = 0, DateTime? startTimeUtc = null) =>
            Query($"DECLARE @OS dbo.OSInfo; INSERT INTO @OS(cpu_count,sqlserver_start_time,UTCOffset,sqlserver_start_time_utc) VALUES(4,'{startTimeLocal:yyyy-MM-ddTHH:mm:ss}',{utcOffset},{(startTimeUtc == null ? "NULL" : $"'{startTimeUtc:yyyy-MM-ddTHH:mm:ss}'")}); EXEC dbo.OSInfo_Upd @InstanceID={instanceID},@SnapshotDate='{snapshotDate:yyyy-MM-ddTHH:mm:ss}',@OSInfo=@OS");

        private static DataRow[] Restarts(int instanceID) => Query($"DECLARE @IDs IDs; INSERT INTO @IDs VALUES({instanceID}); EXEC dbo.InstanceRestarts_Get @InstanceIDs=@IDs,@Days=0").Rows.Cast<DataRow>().ToArray();

        private sealed record Event(string Log, int ID, double Seconds, string? Message = null, string Component = "");

        /// <summary>An instance that was last seen 10 minutes before it started again, with events relative to the start in seconds</summary>
        private static int Restarted(params Event[] events)
        {
            var id = AddInstance();
            OSInfo(id, LastSeen.AddDays(-1), Start.AddDays(-10));
            OSInfo(id, LastSeen, Start.AddDays(-10));
            OSInfo(id, Start.AddMinutes(1), Start);
            Import(id, events);
            return id;
        }

        private static void Import(int id, Event[] events, bool isRead = true)
        {
            var dt = RestartEventCollector.CreateTable();
            var hash = 0;
            foreach (var e in events)
            {
                dt.Rows.Add(Start.AddSeconds(e.Seconds), BitConverter.GetBytes(++hash).Concat(new byte[28]).ToArray(), e.Log, e.Component, e.ID, DBNull.Value, (object?)e.Message ?? DBNull.Value);
            }
            if (isRead) RestartEventCollector.AddReadEvent(dt, Start, RestartEventCollector.ReadEventName, "Read", null);
            using var cn = new SqlConnection(ConnectionStringFor(Repository));
            cn.Open();
            for (var i = 0; i < 2; i++) // Read twice, which doesn't change anything
            {
                using var cmd = new SqlCommand("dbo.RestartEvents_Upd", cn) { CommandType = CommandType.StoredProcedure };
                if (dt.Rows.Count > 0)
                {
                    var p = cmd.Parameters.AddWithValue("RestartEvents", dt);
                    p.SqlDbType = SqlDbType.Structured;
                    p.TypeName = "dbo.RestartEvents";
                }
                cmd.Parameters.AddWithValue("InstanceID", id);
                cmd.Parameters.AddWithValue("SnapshotDate", Start.AddMinutes(3 + i));
                cmd.ExecuteNonQuery();
            }
        }

        private static void AssertCause(string? cause, string? reason, params Event[] events)
        {
            var row = Restarts(Restarted(events)).Single();
            Assert.AreEqual((object?)cause ?? DBNull.Value, row["Cause"], row["Reason"].ToString());
            Assert.AreEqual((object?)reason ?? DBNull.Value, row["Reason"]);
        }

        private static readonly Event Boot = new(System, 6005, -60, Component: "EventLog");
        private static readonly Event SystemShutdown = new(Application, 17147, -180);
        private static readonly Event ServiceStopped = new(Application, 17148, -20);

        [TestMethod]
        public void RestartsRecorded()
        {
            var id = AddInstance();
            OSInfo(id, LastSeen, Start.AddDays(-10));
            Assert.AreEqual(0, Restarts(id).Length, "The first collection isn't a restart");
            OSInfo(id, LastSeen.AddMinutes(1), Start.AddDays(-10), utcOffset: -60);
            Assert.AreEqual(0, Restarts(id).Length, "The clocks changed");
            OSInfo(id, Start.AddMinutes(1), Start.AddMinutes(60), utcOffset: -60);
            var row = Restarts(id).Single();
            Assert.AreEqual(Start, row["StartTimeUtc"]);
            Assert.AreEqual(LastSeen.AddMinutes(1), row["ChangedAfter"]);
            Assert.AreEqual(Start.AddMinutes(1), row["ChangedBefore"]);
            Assert.AreEqual(540, row["MaxDowntimeSeconds"]);
            Assert.AreEqual(true, row["IsCurrent"]);
            Assert.AreEqual(DBNull.Value, row["Cause"], "The event logs aren't collected");
            Assert.AreEqual(DBNull.Value, row["Reason"]);

            OSInfo(id, Start.AddMinutes(5), Start.AddMinutes(60), utcOffset: -60);
            OSInfo(id, Start.AddMinutes(11), Start.AddMinutes(70), utcOffset: -60);
            var rows = Restarts(id);
            Assert.AreEqual(2, rows.Length);
            Assert.AreEqual(true, rows[0]["IsCurrent"]);
            Assert.AreEqual(300L, rows[1]["UptimeSeconds"], "Until it was last seen");
        }

        /// <summary>The clocks went forward between SQL Server starting and the first collection, so the offset is different to when it started</summary>
        [TestMethod]
        public void RestartedJustBeforeTheClocksChanged()
        {
            var id = AddInstance();
            var previous = Start.AddDays(-10);
            OSInfo(id, LastSeen, previous, 0, previous);
            OSInfo(id, Start.AddMinutes(5), Start, -60, Start);
            Import(id, [ServiceStopped]);
            var row = Restarts(id).Single();
            Assert.AreEqual(Start, row["StartTimeUtc"]);
            Assert.AreEqual(previous, row["PreviousStartTimeUtc"]);
            Assert.AreEqual("Service stopped", row["Cause"]);
            OSInfo(id, Start.AddMinutes(65), Start.AddMinutes(120), -60, Start.AddMinutes(60));
            Assert.AreEqual(Start, Restarts(id)[0]["PreviousStartTimeUtc"]);
        }

        /// <summary>The clocks went back between two starts, so the local time of the second is earlier</summary>
        [TestMethod]
        [DataRow(true)]
        [DataRow(false, DisplayName = "Older agent")]
        public void RestartedAsTheClocksWentBack(bool isUtcCollected)
        {
            var id = AddInstance();
            var previous = Start.AddMinutes(-10);
            OSInfo(id, Start.AddMinutes(-5), previous.AddMinutes(60), -60, isUtcCollected ? previous : null);
            OSInfo(id, Start.AddMinutes(1), Start, 0, isUtcCollected ? Start : null);
            var row = Restarts(id).Single();
            Assert.AreEqual(Start, row["StartTimeUtc"]);
            Assert.AreEqual(previous, row["PreviousStartTimeUtc"]);
            OSInfo(id, Start.AddMinutes(2), Start, 0, isUtcCollected ? Start : null);
            OSInfo(id, Start.AddMinutes(3), previous.AddMinutes(60), -60, isUtcCollected ? previous : null);
            Assert.AreEqual(1, Restarts(id).Length, "Connected to an instance that started before it");
        }

        /// <summary>Restarts are purged with their events.  The latest restart is kept, as SQL Server could have been running since then</summary>
        [TestMethod]
        [DoNotParallelize]
        public void OldRestartsPurged()
        {
            var (id, latest) = (AddInstance(), AddInstance());
            // days ago: the last time it was seen before the restart, and when it started
            AddRestart(id, 900, 900);
            AddRestart(id, 760, 700); // Offline for a long time.  It stopped before the retention
            AddRestart(id, 1, 1);
            AddRestart(latest, 1000, 1000);
            AddRestart(latest, 950, 950);

            SetRetention("0");
            Query("EXEC dbo.PurgeRestartHistory");
            Assert.AreEqual("900,700,1|900,760,1", Remaining(id), "0 keeps everything");
            SetRetention("NULL");
            Query("EXEC dbo.PurgeRestartHistory");
            Assert.AreEqual("900,700,1|900,760,1", Remaining(id), "NULL keeps everything");

            SetRetention("730");
            Query("EXEC dbo.PurgeRestartHistory @BatchSize=1");
            Assert.AreEqual("700,1|760,1", Remaining(id));
            Assert.AreEqual("950|950", Remaining(latest));
            Assert.AreEqual(730, Query("SELECT RetentionDays FROM dbo.DataRetentionEffective WHERE TableName='RestartEvents'").Rows[0][0], "It follows the restarts");

            void SetRetention(string days) => Query($"UPDATE dbo.DataRetention SET RetentionDays={days} WHERE SchemaName='dbo' AND TableName='InstanceRestarts'");

            void AddRestart(int instanceID, int stopped, int started) => Query($@"
INSERT INTO dbo.InstanceRestarts(InstanceID,ChangedAfter,ChangedBefore,PreviousStartTimeUtc,StartTimeUtc)
VALUES({instanceID},{Ago(stopped, -5)},{Ago(started, 5)},{Ago(stopped + 5, 0)},{Ago(started, 0)});
INSERT INTO dbo.RestartEvents(InstanceID,EventTime,EventHash,EventName,EventID) VALUES({instanceID},{Ago(stopped, -1)},0x01,'Application log',17148)");

            string Ago(int days, int minutes) => $"'{Start.AddDays(-days).AddMinutes(minutes):yyyy-MM-ddTHH:mm:ss}'";

            string Remaining(int instanceID) => Days("InstanceRestarts", "StartTimeUtc", instanceID) + "|" + Days("RestartEvents", "EventTime", instanceID);

            string Days(string table, string column, int instanceID) => string.Join(",", Query($"SELECT {column} FROM dbo.{table} WHERE InstanceID={instanceID} ORDER BY {column}").Rows.Cast<DataRow>()
                .Select(r => Math.Round((Start - (DateTime)r[0]).TotalDays).ToString()));
        }

        /// <summary>The purge is part of the daily one</summary>
        [TestMethod]
        [DoNotParallelize]
        public void PurgedDaily()
        {
            Query("UPDATE dbo.Settings SET SettingValue=CAST('19000101' AS DATETIME) WHERE SettingName='PurgeRestartHistory_CompletedDate'; EXEC dbo.PurgeData @Force=1");
            Assert.AreEqual(1, Query("SELECT 1 FROM dbo.Settings WHERE SettingName='PurgeRestartHistory_CompletedDate' AND CAST(SettingValue AS DATETIME) > DATEADD(mi,-5,GETUTCDATE())").Rows.Count);
        }

        /// <summary>The query that's collected, for the start time to match the events'</summary>
        [TestMethod]
        public void StartTimeCollected()
        {
            var os = Query(DBADash.SqlStrings.OSInfo).Rows[0];
            Assert.AreEqual("sqlserver_start_time_utc", os.Table.Columns[^1].ColumnName);
            CollectionAssert.AreEqual(Query("DECLARE @OS dbo.OSInfo; SELECT * FROM @OS").Columns.Cast<DataColumn>().Select(c => c.ColumnName).ToArray(), os.Table.Columns.Cast<DataColumn>().Select(c => c.ColumnName).ToArray(), "Imported by position");
            Assert.AreEqual(Query(RestartEventCollector.StateSql).Rows[0]["StartTime"], os["sqlserver_start_time_utc"]);
        }

        [TestMethod]
        public void ContainedAvailabilityGroupFailoverIsNotARestart()
        {
            var id = AddInstance("AG1");
            OSInfo(id, LastSeen, Start.AddDays(-10));
            OSInfo(id, Start.AddMinutes(1), Start.AddDays(-5));
            Assert.AreEqual(0, Restarts(id).Length);
        }

        [TestMethod]
        public void WindowsUpdate() => AssertCause("Windows Update", "The server was restarted for Windows Update: KB5070000, KB5071111",
            new Event(System, 19, -10000, "An older update, before Windows last started (KB5000000)"),
            new Event(System, 6005, -7200, Component: "EventLog"),
            new Event(System, 19, -6900, "Finished once Windows was back that time (KB5000001)"),
            new Event(System, 19, -3600, "2026-12 Cumulative Update (KB5070000)"),
            new Event(System, 1074, -200, "restarted by TrustedInstaller.exe", "Windows Update"), SystemShutdown, Boot,
            new Event(System, 19, 300, "Finished once Windows was back (KB5071111)"));

        [TestMethod]
        public void ServerRestartedBySomeone() => AssertCause("Server shutdown", @"The server was restarted by shutdown.exe on behalf of LAB\David: Other (Planned)",
            new Event(System, 1074, -200, @"restarted by shutdown.exe on behalf of LAB\David: Other (Planned)", "User32"), SystemShutdown, Boot);

        [TestMethod]
        public void ServerRestartedAfterServiceStopped() => AssertCause("Server shutdown", @"The server was restarted by shutdown.exe on behalf of LAB\David",
            new Event(Application, 17148, -300), new Event(System, 1074, -200, @"restarted by shutdown.exe on behalf of LAB\David", "User32"), Boot);

        [TestMethod]
        public void ServerRestartedButNotWhoBy() => AssertCause("Server shutdown", "The server was shut down or restarted", SystemShutdown, Boot);

        /// <summary>SQL Server is stopped and started again as an update finishes, soon after Windows starts</summary>
        [TestMethod]
        public void ServiceStoppedSoonAfterWindowsStarted() => AssertCause("Windows Update", "The server was restarted for Windows Update",
            new Event(System, 1074, -200, "restarted by TrustedInstaller.exe", "Windows Update"), SystemShutdown, Boot, ServiceStopped);

        [TestMethod]
        public void ServerCrash() => AssertCause("Server crash", "The server stopped without shutting down: a crash, loss of power or a reset",
            new Event(System, 41, -65, Component: "Kernel-Power"), new Event(System, 6008, -60, Component: "EventLog"), Boot);

        /// <summary>A shut down that was asked for, but Windows didn't finish cleanly</summary>
        [TestMethod]
        public void ShutdownNotCleanIsStillAShutdown() => AssertCause("Server shutdown", @"The server was restarted by shutdown.exe on behalf of LAB\David",
            new Event(System, 1074, -200, @"restarted by shutdown.exe on behalf of LAB\David", "User32"), SystemShutdown, new Event(System, 6008, -60, Component: "EventLog"), Boot);

        /// <summary>As above, but SQL Server had already been stopped by someone</summary>
        [TestMethod]
        public void ShutdownNotCleanAfterServiceStopped() => AssertCause("Server shutdown", @"The server was restarted by shutdown.exe on behalf of LAB\David",
            new Event(Application, 17148, -300), new Event(System, 1074, -200, @"restarted by shutdown.exe on behalf of LAB\David", "User32"), new Event(System, 6008, -60, Component: "EventLog"), Boot);

        /// <summary>A restart was asked for, but SQL Server never stopped for it: it was cancelled, or the server crashed first</summary>
        [TestMethod]
        public void CrashAfterShutdownRequested() => AssertCause("Server crash", "The server stopped without shutting down: a crash, loss of power or a reset",
            new Event(System, 1074, -200, @"restarted by shutdown.exe on behalf of LAB\David", "User32"), new Event(System, 41, -65, Component: "Kernel-Power"), new Event(System, 6008, -60, Component: "EventLog"), Boot);

        /// <summary>Windows restarted again seconds after it started, to finish the updates</summary>
        [TestMethod]
        public void WindowsUpdateRestartedTwice() => AssertCause("Windows Update", "The server was restarted for Windows Update: KB5071111",
            new Event(System, 1074, -180, "restarted by svchost.exe", "User32"),
            new Event(System, 6005, -82, Component: "EventLog"),
            new Event(System, 1074, -68, "restarted by TrustedInstaller.exe", "Windows Update"),
            Boot,
            new Event(System, 19, 60, "Finished once Windows was back (KB5071111)"));

        [TestMethod]
        public void SqlServerCrash() => AssertCause("SQL Server crash", "The SQL Server service terminated unexpectedly: it crashed or was killed",
            new Event(System, 7034, -20, Component: "Service Control Manager"));

        [TestMethod]
        public void ShutdownCommand() => AssertCause("SHUTDOWN command", @"SHUTDOWN command: Server shut down by request from login LAB\David",
            new Event(Application, 6006, -21, @"Server shut down by request from login LAB\David."), ServiceStopped);

        [TestMethod]
        public void ServiceWasStopped() => AssertCause("Service stopped", "The SQL Server service was stopped or restarted", ServiceStopped);

        /// <summary>A restart of the server that was asked for and cancelled</summary>
        [TestMethod]
        public void CancelledServerRestartIgnored() => AssertCause("Service stopped", "The SQL Server service was stopped or restarted",
            new Event(System, 1074, -200, "restarted by shutdown.exe", "User32"), ServiceStopped);

        [TestMethod]
        public void NothingLogged() => AssertCause("Not logged", "Nothing was logged to say why SQL Server stopped");

        /// <summary>Events from before it was last seen, or after it started, are from another restart</summary>
        [TestMethod]
        public void OtherRestartsIgnored() => AssertCause("Not logged", "Nothing was logged to say why SQL Server stopped",
            new Event(Application, 17148, -900), new Event(System, 7034, 60), new Event(System, 41, -86400), new Event(System, 6005, -86400));

        /// <summary>The agent was stopped for longer than SQL Server ran after Windows started, so there's more than one restart to choose from.  The last one is why.</summary>
        [TestMethod]
        public void ServiceStoppedLongAfterWindowsStarted()
        {
            var id = AddInstance();
            OSInfo(id, Start.AddHours(-10), Start.AddDays(-10));
            OSInfo(id, Start.AddMinutes(1), Start);
            Import(id, [new Event(System, 41, -7205), new Event(System, 6005, -7200), new Event(Application, 17148, -20)]);
            Assert.AreEqual("Service stopped", Restarts(id).Single()["Cause"]);
        }

        private static readonly Event EngineUpdated = new(Application, 1022, -41, "Hotfix 4325 for SQL Server Database Services  Core Instance (64-bit) (KB5125472)", "MsiInstaller");

        /// <summary>Setup stops SQL Server, starts it once the update is installed, then restarts it</summary>
        [TestMethod]
        public void PatchedFromUpdateInstalled() => AssertCause("SQL Server patched", "The SQL Server service was stopped to install an update: KB5125472",
            new Event(Application, 17148, -107), EngineUpdated, new Event(Application, 17148, -7));

        /// <summary>It's only known that the update was for another instance once the version has been collected.  Until then, it's the likely cause.</summary>
        [TestMethod]
        public void UpdateInstalledForAnotherInstance()
        {
            var id = Restarted(EngineUpdated, ServiceStopped);
            void VersionCollected(double minutes) => Query($"DELETE dbo.CollectionDates WHERE InstanceID={id} AND Reference='ServerProperties'; INSERT INTO dbo.CollectionDates(InstanceID,Reference,SnapshotDate) VALUES({id},'ServerProperties',{Time(minutes * 60)})");
            VersionCollected(-30);
            Assert.AreEqual("SQL Server patched", Restarts(id).Single()["Cause"], "Not collected since");
            VersionCollected(40);
            Assert.AreEqual("Service stopped", Restarts(id).Single()["Cause"]);
            // It did change, but SQL Server restarted again before it was collected
            OSInfo(id, Start.AddMinutes(20), Start);
            OSInfo(id, Start.AddMinutes(22), Start.AddMinutes(21));
            Query($"INSERT INTO dbo.SQLPatchingHistory(InstanceID,ChangedDate,OldVersion,NewVersion) VALUES({id},{Time(2400)},'16.0.4236.2','16.0.4335.5')");
            Assert.AreEqual("SQL Server patched", Restarts(id).Last()["Cause"]);
        }

        [TestMethod]
        public void UpdateInstalledForAnEarlierRestart() => AssertCause("Service stopped", "The SQL Server service was stopped or restarted",
            EngineUpdated with { Seconds = -7200 }, ServiceStopped);

        [TestMethod]
        public void ServerRestartedAfterPatching() => AssertCause("Server shutdown", @"The server was restarted by shutdown.exe on behalf of LAB\David",
            EngineUpdated with { Seconds = -400 }, new Event(System, 1074, -200, @"restarted by shutdown.exe on behalf of LAB\David", "User32"), SystemShutdown, Boot);

        [TestMethod]
        public void Patched()
        {
            var id = Restarted(ServiceStopped);
            var version = $"INSERT INTO dbo.SQLPatchingHistory(InstanceID,ChangedDate,OldVersion,NewVersion) VALUES({id},'{Start.AddMinutes(40):yyyy-MM-ddTHH:mm:ss}','16.0.4236.2','16.0.4335.5')";
            Query(version);
            var row = Restarts(id).Single();
            Assert.AreEqual("SQL Server patched", row["Cause"]);
            Assert.AreEqual("The SQL Server service was stopped to change its version.  SQL Server version changed from 16.0.4236.2 to 16.0.4335.5", row["Reason"]);

            // Another restart before the version was collected, so it could be either.  The last one is as good a guess as any
            OSInfo(id, Start.AddMinutes(20), Start);
            OSInfo(id, Start.AddMinutes(22), Start.AddMinutes(21));
            Assert.AreEqual("Service stopped", Restarts(id).Last()["Cause"]);
        }

        [TestMethod]
        public void PendingUntilRead()
        {
            var id = AddInstance();
            OSInfo(id, LastSeen, Start.AddDays(-10));
            OSInfo(id, Start.AddMinutes(1), Start);
            Import(id, [], isRead: false);
            Assert.AreEqual("Waiting for the server's event logs", Restarts(id).Single()["Reason"]);
            Assert.AreEqual(DBNull.Value, Restarts(id).Single()["Cause"]);
            Query($"INSERT INTO dbo.RestartEvents(InstanceID,EventTime,EventHash,EventName) VALUES({id},'{Start:yyyy-MM-ddTHH:mm:ss}',0x01,N'Logs not read')");
            Assert.AreEqual("Couldn't read the server's event logs", Restarts(id).Single()["Reason"]);
        }

        /// <summary>A failover cluster instance's cause is from its own history</summary>
        [TestMethod]
        public void FailoverClusterInstance()
        {
            var id = AddInstance();
            OSInfo(id, LastSeen, Start.AddDays(-10));
            OSInfo(id, Start.AddMinutes(1), Start);
            Query($@"INSERT INTO dbo.FailoverClusterHistory(InstanceID,PreviousNode,NewNode,ChangedAfter,ChangedBefore,sqlserver_start_time_utc)
VALUES({id},N'N1',N'N2','{LastSeen:yyyy-MM-ddTHH:mm:ss}','{Start.AddMinutes(1):yyyy-MM-ddTHH:mm:ss}','{Start:yyyy-MM-ddTHH:mm:ss}')
INSERT INTO dbo.FailoverClusterEvents(InstanceID,EventTime,EventHash,EventName,NodeName,Message)
VALUES({id},'{Start.AddMinutes(-1):yyyy-MM-ddTHH:mm:ss}',0x01,N'info_message',N'N1',N'Failure detected, SQL Server is down')");
            var row = Restarts(id).Single();
            Assert.AreEqual("SQL Server failure", row["Cause"]);
            Assert.AreEqual(1, row["CauseStatus"]);
            Assert.AreEqual("SQL Server is down", row["Reason"]);
        }

        private static string Time(double seconds) => $"'{Start.AddSeconds(seconds):yyyy-MM-ddTHH:mm:ss.fff}'";

        /// <summary>Times it was offline, in seconds from the start of SQL Server.  Still offline without the end.</summary>
        private static void Offline(int id, params (double First, double Last, double? Closed)[] outages)
        {
            foreach (var (first, last, closed) in outages)
            {
                Query($"INSERT INTO dbo.OfflineInstances(InstanceID,FirstFail,LastFail,ClosedDate,IsCurrent,FailCount) VALUES({id},{Time(first)},{Time(last)},{(closed == null ? "NULL" : Time(closed.Value))},{(closed == null ? 1 : 0)},1)");
            }
        }

        /// <summary>The latest first</summary>
        private static DataRow[] Outages(int id) => Query($"DECLARE @IDs IDs; INSERT INTO @IDs VALUES({id}); EXEC dbo.OfflineInstanceTimeline_Get @InstanceIDs=@IDs,@FromDate='20000101',@ToDate='99990101'").Rows.Cast<DataRow>().ToArray();

        private static void AssertResults(int id, params string[] expected) =>
            CollectionAssert.AreEqual(expected, Outages(id).Select(r => (string)r["Result"]).ToArray(), string.Join("\n", Outages(id).Select(r => $"{r["Result"]}: {r["Reason"]}")));

        /// <summary>SQL Server starts after the last connection that failed</summary>
        [TestMethod]
        public void OfflineForARestart()
        {
            var id = Restarted(ServiceStopped);
            Offline(id, (-100, -3, 46));
            AssertResults(id, "Service stopped");
            var row = Outages(id).Single();
            Assert.AreEqual("The SQL Server service was stopped or restarted", row["Reason"]);
            Assert.AreEqual(Start, row["StartTimeUtc"]);
            Assert.AreEqual(LastSeen, row["ChangedAfter"]);
            Assert.AreEqual(3, row["ResultStatus"]);
        }

        [TestMethod]
        public void OfflineWithoutARestart()
        {
            var id = Restarted(ServiceStopped);
            Offline(id, (-5000, -4900, -4850), (-1000, -990, -980));
            AssertResults(id, "Didn't restart", "Didn't restart");
            OSInfo(id, Start.AddMinutes(60), Start);
            Offline(id, (3000, 3010, 3020));
            Assert.AreEqual("Didn't restart", Outages(id)[0]["Result"], "After the latest restart");
            Assert.AreEqual(DBNull.Value, Outages(id)[0]["ChangedAfter"]);
        }

        [TestMethod]
        public void OfflineWithoutARestartOnceCollected()
        {
            var id = AddInstance();
            OSInfo(id, LastSeen, Start.AddDays(-10));
            Offline(id, (0, 10, 20));
            AssertResults(id, "Unknown");
            Assert.AreEqual("Waiting for the start time of SQL Server to be collected", Outages(id).Single()["Reason"]);
            OSInfo(id, Start.AddMinutes(1), Start.AddDays(-10));
            AssertResults(id, "Didn't restart");
        }

        /// <summary>A login that timed out as SQL Server was starting up isn't another restart</summary>
        [TestMethod]
        public void OfflineAgainAfterARestart()
        {
            var id = Restarted(ServiceStopped);
            Offline(id, (-96, -23, 43), (104, 106, 155));
            AssertResults(id, "After a restart", "Service stopped");
            Assert.AreEqual("SQL Server had started 104 seconds before: Service stopped.  The SQL Server service was stopped or restarted", Outages(id)[0]["Reason"]);
        }

        /// <summary>The clock of the server is ahead of the agent's</summary>
        [TestMethod]
        public void OfflineWithClocksDifferent()
        {
            var id = Restarted(ServiceStopped);
            Offline(id, (-160, -80, -60));
            AssertResults(id, "Service stopped");
            Offline(id, (-30, -20, 30));
            AssertResults(id, "Service stopped", "Unknown");
        }

        /// <summary>The DBA Dash service restarted while it was offline</summary>
        [TestMethod]
        public void OfflineContinued()
        {
            var id = Restarted(ServiceStopped);
            Offline(id, (-500, -400, -300), (-300, -200, -100), (-100, -3, 46));
            AssertResults(id, "Service stopped", "Continued", "Continued");
        }

        [TestMethod]
        public void StillOffline()
        {
            var id = Restarted(ServiceStopped);
            Offline(id, (3000, 3100, null));
            AssertResults(id, "Still offline");
            Assert.AreEqual(1, Outages(id).Single()["ResultStatus"]);
        }

        /// <summary>From the start time of SQL Server, which was collected before restarts were recorded</summary>
        /// <summary>The last failed connection can be before the period</summary>
        [TestMethod]
        public void OfflineThroughoutThePeriod()
        {
            string[] InPeriod(int id, double from, double to) => Query($"DECLARE @IDs IDs; INSERT INTO @IDs VALUES({id}); EXEC dbo.OfflineInstanceTimeline_Get @InstanceIDs=@IDs,@FromDate={Time(from)},@ToDate={Time(to)}").Rows.Cast<DataRow>().Select(r => (string)r["Result"]).ToArray();

            var stillOffline = AddInstance();
            Offline(stillOffline, (-5000, -4000, null));
            CollectionAssert.AreEqual(new[] { "Still offline" }, InPeriod(stillOffline, 0, 1000));
            Assert.AreEqual(0, InPeriod(stillOffline, -9000, -6000).Length, "Before it was offline");

            // The service was stopped from -4000 to 2000
            var closed = AddInstance();
            Offline(closed, (-5000, -4000, 2000));
            Assert.AreEqual(1, InPeriod(closed, 0, 1000).Length);
            Assert.AreEqual(0, InPeriod(closed, 2100, 3000).Length, "After it was closed");
        }

        private static int AddAgent()
        {
            var name = Guid.NewGuid().ToString("N");
            return (int)Query($"INSERT INTO dbo.DBADashAgent(AgentHostName,AgentServiceName,AgentVersion,AgentPath,AgentIdentifier) OUTPUT INSERTED.DBADashAgentID VALUES('HOST',N'{name}','1.0','C:\\',LEFT('{name}',22))").Rows[0][0];
        }

        /// <summary>Instances an agent reports as offline: none, or the one passed</summary>
        private static void ReportOffline(int agentID, int instanceID, double? first, double last = 0, double? reported = null) =>
            Query($"DECLARE @O dbo.OfflineInstances; {(first == null ? "" : $"INSERT INTO @O(ConnectionID,FirstFail,LastFail,FirstMessage,LastMessage,FailCount) SELECT ConnectionID,{Time(first.Value)},{Time(last)},'A','A',1 FROM dbo.Instances WHERE InstanceID={instanceID};")} DECLARE @Now DATETIME2={(reported == null ? "SYSUTCDATETIME()" : Time(reported.Value))}; EXEC dbo.OfflineInstances_Add @OfflineInstances=@O,@CollectAgentID={agentID},@ImportAgentID={agentID},@SnapshotDate=@Now");

        private static DataRow[] Incidents(int id) => Query($"SELECT * FROM dbo.OfflineInstances WHERE InstanceID={id} ORDER BY FirstFail").Rows.Cast<DataRow>().ToArray();

        /// <summary>The service was moved to another server or renamed while the instance was offline</summary>
        [TestMethod]
        public void OfflineWhenTheAgentChanges()
        {
            var (oldAgent, newAgent, id) = (AddAgent(), AddAgent(), AddInstance());
            Query($"UPDATE dbo.Instances SET CollectAgentID={oldAgent},ImportAgentID={oldAgent} WHERE InstanceID={id}");
            ReportOffline(oldAgent, id, -2000, -1900, -1890);
            ReportOffline(newAgent, id, -500, -400, -390);
            ReportOffline(newAgent, id, -500, -300, -290);

            var rows = Incidents(id);
            Assert.AreEqual(2, rows.Length);
            Assert.AreEqual(Start.AddSeconds(-500), rows[0]["ClosedDate"]);
            Assert.AreEqual(true, rows[1]["IsCurrent"]);
            Assert.AreEqual(Start.AddSeconds(-300), rows[1]["LastFail"]);

            // The old agent is still running: it doesn't re-open the one that was replaced
            ReportOffline(oldAgent, id, -2000, -200, -190);
            Assert.AreEqual(true, Incidents(id)[1]["IsCurrent"]);
            Assert.AreEqual(false, Incidents(id)[0]["IsCurrent"]);

            // Online again, before anything has been collected from it
            ReportOffline(newAgent, id, null, 0, -100);
            Assert.AreEqual(0, Incidents(id).Count(r => (bool)r["IsCurrent"]));
        }

        /// <summary>Two agents monitor the instance, and both can't connect.  The first one keeps it, unless it stops reporting it</summary>
        [TestMethod]
        public void OfflineForTwoAgents()
        {
            var (a, b, id) = (AddAgent(), AddAgent(), AddInstance());
            Query($"UPDATE dbo.Instances SET CollectAgentID={a},ImportAgentID={a} WHERE InstanceID={id}");
            ReportOffline(a, id, -5000, -3010, -3000);
            ReportOffline(b, id, -3100, -2990, -2980);
            Assert.AreEqual(Start.AddSeconds(-5000), Incidents(id).Single()["FirstFail"]);
            Assert.AreEqual(true, Incidents(id).Single()["IsCurrent"]);
            ReportOffline(b, id, -3100, -2010, -2000);
            Assert.AreEqual(2, Incidents(id).Length, "Not reported by the first agent for over 10 minutes");
        }

        /// <summary>
        /// The other agent took over and has connected, but the first one still can't.  Its report used to fail as the incident exists, so none of its instances
        /// were updated.
        /// </summary>
        [TestMethod]
        public void OfflineForOnlyOneOfTwoAgents()
        {
            var (a, b, id, other) = (AddAgent(), AddAgent(), AddInstance(), AddInstance());
            Query($"UPDATE dbo.Instances SET CollectAgentID={a},ImportAgentID={a} WHERE InstanceID IN({id},{other})");
            ReportOffline(a, id, -5000, -4900, -4890);
            ReportOffline(b, id, -4000, -3900, -3890);
            ReportOffline(b, id, null, 0, -3000);
            Query($"INSERT INTO dbo.CollectionDates(InstanceID,Reference,SnapshotDate) VALUES({id},'OSInfo',{Time(-2990)})");
            ReportOffline(a, id, -5000, -2950, -2940);
            Assert.AreEqual(0, Incidents(id).Count(r => (bool)r["IsCurrent"]), "The other agent can connect");
            Assert.AreEqual(2, Incidents(id).Length);
            ReportOffline(a, other, -2930, -2920, -2910);
            Assert.AreEqual(true, Incidents(other).Single()["IsCurrent"]);

            // Nothing has been collected from it for a while, so it's offline
            ReportOffline(a, id, -5000, -1000, -990);
            Assert.AreEqual(true, Incidents(id)[0]["IsCurrent"]);
            Assert.AreEqual(DBNull.Value, Incidents(id)[0]["ClosedDate"]);
        }

        /// <summary>Two agents, where the one that isn't tracking it failed to connect first.  It continues the same incident once the other one stops</summary>
        [TestMethod]
        public void OfflineAgentStopsWhenTheOtherFailedFirst()
        {
            var (a, b, id) = (AddAgent(), AddAgent(), AddInstance());
            Query($"UPDATE dbo.Instances SET CollectAgentID={a},ImportAgentID={a} WHERE InstanceID={id}");
            ReportOffline(b, id, -5001, -4990, -4989);
            ReportOffline(a, id, -5000, -4900, -4890);
            ReportOffline(b, id, -5001, -4880, -4870);
            Assert.AreEqual(Start.AddSeconds(-4900), Current()["LastFail"], "The first agent is still reporting it");
            ReportOffline(b, id, -5001, -1000, -990);
            Assert.AreEqual(Start.AddSeconds(-5000), Current()["FirstFail"]);
            Assert.AreEqual(Start.AddSeconds(-1000), Current()["LastFail"]);
            ReportOffline(b, id, -5001, -940, -930);
            Assert.AreEqual(Start.AddSeconds(-940), Current()["LastFail"]);
            Assert.AreEqual(2, Incidents(id).Length);
            ReportOffline(b, id, null, 0, -500);
            Assert.AreEqual(0, Incidents(id).Count(r => (bool)r["IsCurrent"]));

            DataRow Current() => Incidents(id).Single(r => (bool)r["IsCurrent"]);
        }

        /// <summary>An agent that has nothing to do with the instance doesn't close it</summary>
        [TestMethod]
        public void OfflineIsNotClosedByAnotherAgent()
        {
            var (agent, other, id) = (AddAgent(), AddAgent(), AddInstance());
            Query($"UPDATE dbo.Instances SET CollectAgentID={agent},ImportAgentID={agent} WHERE InstanceID={id}");
            ReportOffline(agent, id, -1000, -900);
            ReportOffline(other, id, null);
            Assert.AreEqual(true, Incidents(id).Single()["IsCurrent"]);
        }

        [TestMethod]
        public void OfflineBeforeRestartsWereRecorded()
        {
            var id = AddInstance();
            OSInfo(id, Start.AddMinutes(10), Start);
            Offline(id, (-5000, -4990, -4980), (-100, -3, 46));
            AssertResults(id, "Restarted", "Unknown");
            StringAssert.StartsWith((string)Outages(id)[1]["Reason"], "SQL Server has started since");
            OSInfo(id, Start.AddMinutes(20), Start.AddMinutes(15));
            AssertResults(id, "Restarted", "Unknown");
        }

        [TestMethod]
        public void OfflineRestartNotReadYet()
        {
            var id = AddInstance();
            Query($"INSERT INTO dbo.CollectionDates(InstanceID,Reference,SnapshotDate) VALUES({id},'RestartEvents',SYSUTCDATETIME())");
            OSInfo(id, LastSeen, Start.AddDays(-10));
            OSInfo(id, Start.AddMinutes(1), Start);
            Offline(id, (-100, -3, 46));
            AssertResults(id, "Restarted");
            StringAssert.StartsWith((string)Outages(id).Single()["Reason"], "Waiting for the server's event logs");
        }

        [TestMethod]
        public void OfflineContainedAvailabilityGroup()
        {
            var id = AddInstance("AG1");
            OSInfo(id, Start.AddMinutes(1), Start.AddDays(-5));
            Offline(id, (-100, -3, 46));
            AssertResults(id, "Unknown");
        }

        [TestMethod]
        public void OfflineReport()
        {
            var id = Restarted(ServiceStopped);
            Offline(id, (-100, -3, 46), (3000, 3100, null));
            using var cn = new SqlConnection(ConnectionStringFor(Repository));
            using var da = new SqlDataAdapter($"DECLARE @IDs IDs; INSERT INTO @IDs VALUES({id}); EXEC dbo.OfflineInstancesReport_Get @InstanceIDs=@IDs,@FromDate='{Start.AddMinutes(-5):yyyy-MM-ddTHH:mm:ss}',@ToDate='{Start.AddMinutes(5):yyyy-MM-ddTHH:mm:ss}'", cn);
            var ds = new DataSet();
            da.Fill(ds);
            Assert.AreEqual(2, ds.Tables.Count);
            Assert.AreEqual(1, ds.Tables[0].Rows.Count, "Offline now, whatever the period");
            Assert.AreEqual("Service stopped", ds.Tables[1].Rows.Cast<DataRow>().Single()["Result"]);
        }

        [TestMethod]
        public void EventsForARestart()
        {
            var id = Restarted(new Event(System, 19, -3600, "KB5070000"), new Event(Application, 17148, -3600), ServiceStopped);
            var events = Query($"DECLARE @IDs IDs; INSERT INTO @IDs VALUES({id}); EXEC dbo.RestartEvents_Get @InstanceIDs=@IDs,@ChangedAfter='{LastSeen:yyyy-MM-ddTHH:mm:ss}',@ChangedBefore='{Start.AddMinutes(1):yyyy-MM-ddTHH:mm:ss}'").Rows.Cast<DataRow>();
            CollectionAssert.AreEqual(new object[] { 19, 17148, DBNull.Value }, events.Select(r => r["EventID"]).ToArray(), "The earlier stop is another restart.  The last row is Logs read");
        }

        [TestMethod]
        public void DeletedWithTheInstance()
        {
            var id = Restarted(ServiceStopped);
            Query($"UPDATE dbo.Instances SET IsActive=0 WHERE InstanceID={id}; UPDATE dbo.CollectionDates SET SnapshotDate=DATEADD(d,-2,SnapshotDate) WHERE InstanceID={id}; EXEC dbo.Instance_Del @InstanceID={id},@HardDelete=1");
            Assert.AreEqual(0, Query($"SELECT 1 FROM dbo.InstanceRestarts WHERE InstanceID={id} UNION ALL SELECT 1 FROM dbo.RestartEvents WHERE InstanceID={id}").Rows.Count);
        }

        /// <summary>The test server's own logs, read as the agent does.  Nothing is read if it started more than a day ago.</summary>
        [TestMethod]
        public async Task CollectsFromServer()
        {
            var computer = (string)Query("SELECT CAST(SERVERPROPERTY('ComputerNamePhysicalNetBIOS') AS NVARCHAR(128))").Rows[0][0];
            var result = await RestartEventCollector.CollectAsync(ConnectionStringFor("master"), Guid.NewGuid().ToString(), computer, 30, CancellationToken.None);
            Assert.AreEqual(result.Completed != null, result.Events.Rows.Count > 0);
        }
    }
}
