using Microsoft.Data.SqlClient;
using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics.Eventing.Reader;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DBADash.EventLogs
{
    /// <summary>
    /// Reads why SQL Server last restarted from the Windows event logs of its server: Windows being restarted, crashing or installing updates, and the SQL Server
    /// service crashing (System log), and how SQL Server was stopped, and updates installed for it (Application log).  dbo.RestartReason gives the cause from them.  Not for failover cluster
    /// instances, which have <see cref="FailoverClusters.FailoverClusterNodeEventCollector"/>.
    ///
    /// <para>Read with the event log API.  The firewall rules it needs (Remote Event Log Management) are off by default, so it falls back to WMI, which other
    /// collections need too.  That's slower, as the server reads every record in the logs.</para>
    ///
    /// <para>Read once for each SQL Server start, once it's been running for <see cref="ReadDelay"/>.  If Windows had only just started, it's read again after
    /// <see cref="WindowsEventLog.UpdatesLoggedWithin"/> for updates logged as installed since.</para>
    /// </summary>
    public static class RestartEventCollector
    {
        /// <summary>Of the table, which is also the collection</summary>
        public const string TableName = "RestartEvents";

        /// <summary>EventName in dbo.RestartEvents</summary>
        public const string SystemEventName = "System log";

        public const string ApplicationEventName = "Application log";

        /// <summary>A row at the time SQL Server started, once the event logs have been read for it.  Until there's one, the cause isn't known.</summary>
        public const string ReadEventName = "Logs read";

        /// <summary>A row at the time SQL Server started, when the event logs couldn't be read for <see cref="EventReadTracker.GiveUpAfter"/>, with the error</summary>
        public const string ReadFailedEventName = "Logs not read";

        /// <summary>How long SQL Server has to be running before the logs are read, for the server to be less busy.  The events are logged before it starts.</summary>
        public static readonly TimeSpan ReadDelay = TimeSpan.FromMinutes(2);

        /// <summary>
        /// How far back to look from the start.  The server could have been shut down for days, and what was logged before that is why.  The events are rare, so
        /// there are few to read, and dbo.RestartReason only uses those since SQL Server was last seen running.
        /// </summary>
        private static readonly TimeSpan BeforeStart = TimeSpan.FromDays(7);

        /// <summary>
        /// WMI reads less of the logs for a shorter period, so it's from this long before SQL Server was last seen, if that's known.  Updates installed in the day
        /// before a restart are listed in the reason.
        /// </summary>
        private static readonly TimeSpan BeforeLastSeen = TimeSpan.FromHours(25);

        /// <summary>For each query.  The newest are kept.</summary>
        private const int MaxEvents = 50;

        /// <summary>For each query, as there could be a lot of events that aren't wanted, such as another service that keeps crashing.  The newest are read first.</summary>
        private static readonly TimeSpan MaxReadTime = TimeSpan.FromSeconds(60);

        /// <summary>
        /// Servers that can be read at the same time.  Many could restart together, when they're patched.  The others wait, for up to <see cref="MaxWait"/>, then are
        /// left for the next collection.
        /// </summary>
        private static readonly SemaphoreSlim Throttle = new(5);

        private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(30);

        private const int MessageMaxLength = 4000;

        private const string RestartSource = "User32";

        /// <summary>Restarted or shut down by a user or process</summary>
        private const int RestartEventID = 1074;

        private const int UpdateInstalledEventID = 19;

        /// <summary>Sources and IDs in the System log, other than the SQL Server service terminating</summary>
        private static readonly Dictionary<string, int[]> SystemEventIDs = new(StringComparer.OrdinalIgnoreCase)
        {
            [RestartSource] = [RestartEventID],
            ["Microsoft-Windows-Kernel-Power"] = [41], // Restarted without shutting down cleanly
            ["EventLog"] = [6008, WindowsEventLog.WindowsStartedEventID], // Unexpected shutdown, Windows started
            [WindowsEventLog.WindowsUpdateSource] = [UpdateInstalledEventID]
        };

        /// <summary>SQL Server's messages, in the Application log: SHUTDOWN command, server shutting down, service stopped</summary>
        private static readonly int[] SqlServerEventIDs = [6006, 17147, 17148];

        private static readonly EventReadTracker Tracker = new();

        /// <summary>The service name is also the source of SQL Server's events in the Application log</summary>
        internal const string StateSql =
            "SELECT " + FailoverClusters.FailoverClusterNodeEventCollector.StartTimeUtcSql + " AS StartTime, SI.sqlserver_start_time_ms_ticks, GETUTCDATE() AS CurrentTime, " +
            "ISNULL(N'MSSQL$' + CAST(SERVERPROPERTY('InstanceName') AS NVARCHAR(128)),N'MSSQLSERVER') AS ServiceName, " +
            FailoverClusters.FailoverClusterNodeEventCollector.MajorVersionSql + " AS MajorVersion " +
            "FROM sys.dm_os_sys_info SI";

        public sealed class Result
        {
            public DataTable Events { get; } = CreateTable();

            /// <summary>The logs don't need to be read again for this start once the events have been stored, or not until ReadAgain</summary>
            public (string Computer, long StartTicks, DateTime? ReadAgain)? Completed { get; set; }

            public Exception Error { get; set; }

            /// <summary>The first failure since SQL Server started, so it's only reported once</summary>
            public bool IsFirstError { get; set; }

            /// <summary>Why WMI was used, or null if it wasn't</summary>
            public Exception WmiReason { get; set; }
        }

        /// <summary>Columns are in the order of the dbo.RestartEvents table type</summary>
        public static DataTable CreateTable()
        {
            var dt = new DataTable(TableName);
            dt.Columns.Add("EventTime", typeof(DateTime));
            dt.Columns.Add("EventHash", typeof(byte[]));
            dt.Columns.Add("EventName", typeof(string));
            dt.Columns.Add("Component", typeof(string));
            dt.Columns.Add("EventID", typeof(int));
            dt.Columns.Add("State", typeof(string));
            dt.Columns.Add("Message", typeof(string));
            return dt;
        }

        /// <param name="readAgain">When to read it again, or null if it doesn't need to be</param>
        public static void MarkComplete(string key, string computer, long startTicks, DateTime? readAgain = null) => Tracker.MarkComplete(key, computer, startTicks, readAgain);

        /// <param name="computer">The server SQL Server is running on</param>
        public static async Task<Result> CollectAsync(string connectionString, string key, string computer, int commandTimeout, CancellationToken cancellationToken)
        {
            var result = new Result();
            if (!OperatingSystem.IsWindows()) return result;
            DateTime startTime, now;
            long startTicks;
            string serviceName;
            int? majorVersion;
            await using (var cn = new SqlConnection(connectionString))
            await using (var cmd = new SqlCommand(StateSql, cn) { CommandTimeout = commandTimeout })
            {
                await cn.OpenAsync(cancellationToken);
                await using var rdr = await cmd.ExecuteReaderAsync(cancellationToken);
                if (!await rdr.ReadAsync(cancellationToken)) return result;
                startTime = rdr.GetDateTime(0);
                startTicks = rdr.GetInt64(1);
                now = rdr.GetDateTime(2);
                serviceName = rdr.GetString(3);
                majorVersion = rdr.IsDBNull(4) ? null : rdr.GetInt32(4);
            }

            var from = Tracker.GetFrom(key, startTicks, startTime, now);
            if (from == null) return result; // Too old to have happened since this service started
            var wmiFrom = GetWmiFrom(startTime, Tracker.IsLastSeenKnown(key) ? from : null);
            if (now - startTime < ReadDelay || !Tracker.IsReadRequired(key, computer, startTicks, now)) return result;
            if (!await Throttle.WaitAsync(MaxWait, cancellationToken)) return result;
            try
            {
                var events = CreateTable();
                result.WmiReason = await Task.Run(() => OperatingSystem.IsWindows() ? Read(events, computer, serviceName, startTime, wmiFrom, majorVersion) : null, cancellationToken);
                result.Events.Merge(events);
                AddReadEvent(result.Events, startTime, ReadEventName, result.WmiReason == null ? "System and Application logs read" : "System and Application logs read over WMI, as the event log API couldn't connect", null);
                result.Completed = (computer, startTicks, GetReadAgain(events, now));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result.Error = ex;
                var isAlreadyRead = Tracker.IsAlreadyRead(key, computer, startTicks);
                var isGivenUp = Tracker.RecordFailure(key, computer, startTicks, now, ex is TimeoutException);
                result.IsFirstError = Tracker.GetFailures(key, computer, startTicks) == 1;
                if (isGivenUp)
                {
                    // Say so, rather than the cause waiting for it.  Not if it was only being read again.
                    if (!isAlreadyRead) AddReadEvent(result.Events, startTime, ReadFailedEventName, EventReadTracker.DescribeFailure(ex), "error");
                    result.Completed = (computer, startTicks, null);
                }
            }
            finally
            {
                Throttle.Release();
            }
            return result;
        }

        /// <summary>When to read the logs again: if Windows had only just started, updates could still be logged as installed.  Null if it had been running long enough.</summary>
        internal static DateTime? GetReadAgain(DataTable events, DateTime now)
        {
            var windowsStarts = events.Rows.Cast<DataRow>().Where(r => r["EventID"] is WindowsEventLog.WindowsStartedEventID).Select(r => (DateTime)r["EventTime"]).ToList();
            return windowsStarts.Count > 0 && windowsStarts.Max() + WindowsEventLog.UpdatesLoggedWithin is var readAgain && readAgain > now ? readAgain : null;
        }

        /// <param name="lastSeen">About when SQL Server was last seen before it started, or null if that isn't known</param>
        internal static DateTime GetWmiFrom(DateTime startTime, DateTime? lastSeen) =>
            lastSeen - BeforeLastSeen is { } from && from > startTime - BeforeStart ? from : startTime - BeforeStart;

        /// <summary>Returns why WMI was used, or null if it wasn't</summary>
        [SupportedOSPlatform("windows")]
        internal static Exception Read(DataTable dt, string computer, string serviceName, DateTime startTime, DateTime wmiFrom, int? majorVersion)
        {
            try
            {
                ReadEventLog(dt, computer, serviceName, startTime, majorVersion);
                return null;
            }
            catch (EventLogException ex) when (ex is not EventLogNotFoundException)
            {
                // Couldn't connect (or read), which WMI might be able to.  Access denied would fail with WMI too.
                dt.Clear();
                ReadWMI(dt, computer, serviceName, startTime, wmiFrom, majorVersion);
                return ex;
            }
        }

        [SupportedOSPlatform("windows")]
        internal static void ReadEventLog(DataTable dt, string computer, string serviceName, DateTime startTime, int? majorVersion = null)
        {
            using var session = new EventLogSession(computer);
            foreach (var query in BuildSystemQueries(startTime))
            {
                WindowsEventLog.Read(session, "System", query, MaxEvents, e => AddEvent(dt, serviceName, SystemEventName, e, majorVersion), MaxReadTime);
            }
            foreach (var query in BuildApplicationQueries(serviceName, startTime))
            {
                WindowsEventLog.Read(session, "Application", query, MaxEvents, e => AddEvent(dt, serviceName, ApplicationEventName, e, majorVersion), MaxReadTime);
            }
        }

        [SupportedOSPlatform("windows")]
        internal static void ReadWMI(DataTable dt, string computer, string serviceName, DateTime startTime, DateTime from, int? majorVersion = null) =>
            WindowsEventLog.ReadWMI(computer, BuildWmiQuery(serviceName, startTime, from), e => AddEvent(dt, serviceName, IsSqlServerEvent(e, serviceName) || IsProductUpdate(e) ? ApplicationEventName : SystemEventName, e, majorVersion), dt.Clear);

        /// <summary>Updates can be logged as installed for a while after Windows starts, and SQL Server starts after that</summary>
        private static DateTime To(DateTime startTime) => startTime + WindowsEventLog.UpdatesLoggedWithin;

        /// <summary>A query for each kind of event, so that the limit for one doesn't leave out the others</summary>
        internal static IEnumerable<string> BuildSystemQueries(DateTime startTime)
        {
            var time = WindowsEventLog.TimeFilter(startTime - BeforeStart, To(startTime));
            foreach (var (source, ids) in SystemEventIDs.Append(new KeyValuePair<string, int[]>(WindowsEventLog.ServiceControlSource, WindowsEventLog.ServiceTerminatedEventIDs)))
            {
                yield return $"*[System[Provider[@Name='{source}'] and ({string.Join(" or ", ids.Select(id => $"EventID={id}"))}) and {time}]]";
            }
        }

        internal static IEnumerable<string> BuildApplicationQueries(string serviceName, DateTime startTime)
        {
            yield return $"*[System[Provider[@Name='{serviceName}'] and ({string.Join(" or ", SqlServerEventIDs.Select(id => $"EventID={id}"))}) and {WindowsEventLog.TimeFilter(startTime - BeforeStart, To(startTime))}]]";
            yield return WindowsEventLog.BuildProductUpdateQuery(startTime - BeforeStart, To(startTime));
        }

        internal static string BuildWmiQuery(string serviceName, DateTime startTime, DateTime from) =>
            "SELECT SourceName,EventCode,EventType,TimeGenerated,RecordNumber,Message,InsertionStrings,Data FROM Win32_NTLogEvent " +
            $"WHERE TimeGenerated>={WindowsEventLog.WmiTime(from)} AND TimeGenerated<={WindowsEventLog.WmiTime(To(startTime))} " +
            $"AND ((Logfile='System' AND {WindowsEventLog.WmiEventIDs(SystemEventIDs.Values.SelectMany(ids => ids).Concat(WindowsEventLog.ServiceTerminatedEventIDs))}) " +
            $"OR (Logfile='Application' AND SourceName='{serviceName}' AND {WindowsEventLog.WmiEventIDs(SqlServerEventIDs)}) " +
            $"OR (Logfile='Application' AND SourceName='{WindowsEventLog.InstallerSource}' AND EventCode={WindowsEventLog.ProductUpdatedEventID}))";

        private static bool IsSqlServerEvent(WindowsEvent e, string serviceName) => string.Equals(e.Source, serviceName, StringComparison.OrdinalIgnoreCase) && SqlServerEventIDs.Contains(e.EventID);

        private static bool IsProductUpdate(WindowsEvent e) => WindowsEventLog.IsProductUpdate(e.Source, e.EventID);

        /// <summary>Adds an event if it's one that's used for the cause.  Returns true if it was added.</summary>
        internal static bool AddEvent(DataTable dt, string serviceName, string eventName, WindowsEvent e, int? majorVersion = null)
        {
            if (e.Source == null) return false;
            var component = e.Source.Replace("Microsoft-Windows-", "");
            var message = e.Message;
            if (eventName == ApplicationEventName)
            {
                if (IsProductUpdate(e))
                {
                    message = WindowsEventLog.GetDatabaseEngineUpdate(e.Properties, majorVersion);
                    if (message == null) return false;
                }
                else if (!IsSqlServerEvent(e, serviceName)) return false;
            }
            else if (e.Source.Equals(WindowsEventLog.ServiceControlSource, StringComparison.OrdinalIgnoreCase))
            {
                // Any service that terminates is logged with the same IDs
                if (!WindowsEventLog.ServiceTerminatedEventIDs.Contains(e.EventID) || !WindowsEventLog.IsService(e.Data, serviceName)) return false;
            }
            else if (!SystemEventIDs.TryGetValue(e.Source, out var ids) || !ids.Contains(e.EventID))
            {
                return false; // Other sources can use the same IDs
            }
            else if (e.EventID == UpdateInstalledEventID)
            {
                message = e.Properties?.Count > 0 ? e.Properties[0] : message ?? e.Describe?.Invoke(); // The update's title
                if (!WindowsEventLog.IsWindowsUpdate(message)) return false;
            }
            else if (e.EventID == RestartEventID && WindowsEventLog.DescribeRestart(e.Properties) is { } restart)
            {
                message = restart.Description;
                if (restart.IsWindowsUpdate) component = WindowsEventLog.WindowsUpdateComponent;
            }
            // WMI only has whole seconds, so the same event could be stored again if it's read both ways.  That doesn't change the cause.
            var time = new DateTime(e.TimeUtc.Ticks - e.TimeUtc.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Unspecified);
            // The message isn't included, as it could be missing on one read and not the next
            var hash = SHA256.HashData(Encoding.Unicode.GetBytes($"{eventName}|{e.Source}|{e.EventID}|{e.RecordNumber}|{time:O}"));
            message = Truncate((message ?? e.Describe?.Invoke())?.Trim());
            dt.Rows.Add(time, hash, eventName, component, e.EventID, e.Level ?? (object)DBNull.Value, string.IsNullOrEmpty(message) ? DBNull.Value : message);
            return true;
        }

        private static string Truncate(string message) => message?.Length > MessageMaxLength ? message[..MessageMaxLength] : message;

        internal static void AddReadEvent(DataTable dt, DateTime startTime, string eventName, string message, string state)
        {
            var time = new DateTime(startTime.Ticks - startTime.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Unspecified);
            var hash = SHA256.HashData(Encoding.Unicode.GetBytes($"{eventName}|{time:O}"));
            dt.Rows.Add(time, hash, eventName, DBNull.Value, DBNull.Value, state ?? (object)DBNull.Value, Truncate(message));
        }
    }
}
