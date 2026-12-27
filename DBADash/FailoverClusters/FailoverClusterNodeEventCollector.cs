using DBADash.EventLogs;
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

namespace DBADash.FailoverClusters
{
    /// <summary>
    /// Reads what happened to the nodes of a failover cluster instance around its last start, from the Windows event logs of each node: lost network or
    /// quorum, a node removed from the cluster, lost storage, a cluster service or server that crashed, a server restarted (System log), and roles moved (the
    /// cluster's Operational log), and updates installed for SQL Server (Application log).  The diagnostics log (<see cref="FailoverClusterLogCollector"/>) only has what the cluster saw of SQL Server.
    ///
    /// <para>Read with the event log API, as Event Viewer is.  Installing Failover Clustering enables the firewall rule it needs ("Failover Clusters - Remote
    /// Event Log Management").  If it can't connect, the System log is read over WMI instead, which is slower as the node reads every record in the log.</para>
    ///
    /// <para>Read once for each SQL Server start, once it's been running for <see cref="ReadDelay"/>.  The node the instance
    /// was on has the best evidence.  To the others, a node that lost its network is the same as one that lost power.  It can't be read until it's back, so
    /// each node is read once it's up in the cluster - however long that takes.  If Windows had only just started, it's read again after
    /// <see cref="UpdatesLoggedWithin"/> for updates logged as installed since.  What's been read is lost when the service restarts, so then only a start in
    /// the last <see cref="ReadAfterServiceStart"/> is read.</para>
    /// </summary>
    public static class FailoverClusterNodeEventCollector
    {
        /// <summary>EventName in dbo.FailoverClusterEvents</summary>
        public const string EventName = "System log";

        public const string OperationalEventName = "Operational log";

        public const string ApplicationEventName = "Application log";

        /// <summary>A row for each node that's been read, at the time SQL Server started.  Until there's one for the node the instance was on, the cause could change.</summary>
        public const string ReadEventName = "Logs read";

        /// <summary>A row for a node whose event logs couldn't be read for <see cref="GiveUpAfter"/>, at the time SQL Server started, with the error</summary>
        public const string ReadFailedEventName = "Logs not read";

        private const string ClusterSource = "Microsoft-Windows-FailoverClustering";

        private const string OperationalLog = ClusterSource + "/Operational";

        /// <summary>How long to keep trying to read a node that's up but whose event logs can't be read, from the first failure</summary>
        public static readonly TimeSpan GiveUpAfter = EventReadTracker.GiveUpAfter;

        private const int MessageMaxLength = 4000;

        /// <summary>The Operational log has every change to the cluster's resources, so it's limited to the newest around the start</summary>
        private const int MaxOperationalEvents = 200;

        /// <summary>The Operational log is only needed for how the instance was stopped</summary>
        private static readonly TimeSpan OperationalBeforeStart = TimeSpan.FromMinutes(10);

        /// <summary>Windows logs a crash when it next starts, which could be some time after the instance started on another node</summary>
        private static readonly TimeSpan CrashLoggedWithin = TimeSpan.FromDays(7);

        /// <summary>
        /// After the service starts, a SQL Server start older than this is assumed to have been read before the service stopped.  A failover while the service
        /// was stopped is still read, if it was this recent.
        /// </summary>
        public static readonly TimeSpan ReadAfterServiceStart = EventReadTracker.ReadAfterServiceStart;

        /// <summary>How long SQL Server has to be running before the nodes are read.  The events that explain a stop are logged before or soon after the start.</summary>
        public static readonly TimeSpan ReadDelay = TimeSpan.FromMinutes(2);

        private static readonly Dictionary<string, int[]> EventIDs = new(StringComparer.OrdinalIgnoreCase)
        {
            [ClusterSource] =
            [
                1006, // Cluster service halted: incomplete connectivity with the other nodes
                1038, // Ownership of a cluster disk lost
                1069, // Cluster resource failed
                1126, // Network interface unreachable
                1127, // Network interface failed
                1129, // Network partitioned
                1130, // Network down
                1135, // Node removed from the cluster
                1146, // Resource host process (RHS) terminated
                1177, // Quorum lost
                1205, // Role couldn't be brought online or offline
                1230, // Resource didn't respond in time
                1553, // Node has no network connectivity
                1554, // Node lost all network connectivity
                1556, // Cluster service shut down after an unexpected problem
                1562, // File share witness failed a health check
                1564, // File share witness not available
                1592, // Communication lost with a node
                1672 // Node quarantined
            ],
            ["disk"] = [157], // Disk surprise removed
            ["iScsiPrt"] = [20], // Connection to the iSCSI target lost
            ["User32"] = [1074], // Restart or shut down by a user or process
            ["Microsoft-Windows-Kernel-Power"] = [41], // Restarted without shutting down cleanly
            ["EventLog"] = [6008, 6005], // Unexpected shutdown, Windows started (the Event Log service did)
            [WindowsEventLog.ServiceControlSource] = WindowsEventLog.ServiceTerminatedEventIDs, // Service terminated unexpectedly.  Only the cluster service
            [WindowsEventLog.WindowsUpdateSource] = [19] // Update installed
        };

        private static readonly int[] CrashEventIDs = [41, 6008];

        /// <summary>The cluster service's key name.  The events have it as data, as the name in the message depends on the language of Windows.</summary>
        private const string ClusterServiceName = "ClusSvc";

        /// <summary>Windows started (the Event Log service did).  A crash is logged when Windows next starts, so it's read with the crash events.</summary>
        private const int WindowsStartedEventID = WindowsEventLog.WindowsStartedEventID;

        /// <summary>A clustered role moving from one node to another, in the Operational log</summary>
        private const int RoleMovingEventID = 1641;

        /// <summary>Updates installed in this time before SQL Server started (and <see cref="UpdatesAfterStart"/> after) are read, so that the reason for a restart can list them</summary>
        private static readonly TimeSpan UpdatesBeforeStart = TimeSpan.FromHours(24);

        /// <summary>
        /// An update that needs a restart can be logged as installed once the server is back, which can be a long time after SQL Server started on another node.
        /// The same as for a crash.
        /// </summary>
        private static readonly TimeSpan UpdatesAfterStart = CrashLoggedWithin;

        /// <summary>How long after Windows starts an update can be logged as installed and still be one that needed the restart, as dbo.FailoverClusterReason counts them</summary>
        internal static readonly TimeSpan UpdatesLoggedWithin = WindowsEventLog.UpdatesLoggedWithin;

        private const int MaxUpdates = 50;

        /// <summary>The Component of a restart for Windows Update in dbo.FailoverClusterEvents</summary>
        public const string WindowsUpdateComponent = WindowsEventLog.WindowsUpdateComponent;

        /// <summary>The nodes that have been read for each SQL Server start</summary>
        private static readonly EventReadTracker Tracker = new();

        /// <summary>
        /// When SQL Server started, in UTC, from sys.dm_os_sys_info SI.  The same every time, so that the <see cref="ReadEventName"/> row for a start is too, and
        /// the same as sqlserver_start_time_utc in the FailoverCluster collection.  sqlserver_start_time is local time, and the offset now can be different to
        /// the one when it started.  The time from the ticks is only used to see if the clocks have changed by an hour since.  It can't be used for the start, as
        /// it's a second or so out, or a lot more if the server is a VM that has been paused: the ticks stop but the clock doesn't.
        /// </summary>
        internal const string StartTimeUtcSql =
            "CAST(DATEADD(mi,15 * CAST(ROUND(DATEDIFF(s,GETDATE(),GETUTCDATE()) / 900.0,0) AS INT) + CASE WHEN DATEDIFF(s,SI.sqlserver_start_time,DATEADD(s,-(SI.ms_ticks-SI.sqlserver_start_time_ms_ticks)/1000,GETDATE())) BETWEEN 3000 AND 4200 THEN 60 WHEN DATEDIFF(s,SI.sqlserver_start_time,DATEADD(s,-(SI.ms_ticks-SI.sqlserver_start_time_ms_ticks)/1000,GETDATE())) BETWEEN -4200 AND -3000 THEN -60 ELSE 0 END,SI.sqlserver_start_time) AS DATETIME2(0))";

        /// <summary>ProductMajorVersion isn't available on older versions</summary>
        internal const string MajorVersionSql = "CAST(PARSENAME(CAST(SERVERPROPERTY('ProductVersion') AS NVARCHAR(128)),4) AS INT)";

        internal const string StateSql =
            "SELECT " + StartTimeUtcSql + " AS StartTime, SI.sqlserver_start_time_ms_ticks, GETUTCDATE() AS CurrentTime, N.NodeName, " + MajorVersionSql + " AS MajorVersion " +
            "FROM sys.dm_os_sys_info SI " +
            "CROSS JOIN sys.dm_os_cluster_nodes N " +
            "WHERE N.NodeName IS NOT NULL " +
            "AND N.status IN(0,2)"; // Up or paused

        public sealed class Result
        {
            public DataTable Events { get; } = CreateTable();

            /// <summary>Nodes that don't need to be read again for this start once the events have been stored, or not until ReadAgain</summary>
            public List<(string Node, long StartTicks, DateTime? ReadAgain)> Completed { get; } = new();

            public List<(string Node, Exception Error)> Errors { get; } = new();

            /// <summary>Nodes where the event log API couldn't connect, so the System log was read over WMI</summary>
            public List<(string Node, Exception Error)> ReadWithWMI { get; } = new();
        }

        /// <summary>Columns are in the order of the dbo.FailoverClusterEvents table type</summary>
        public static DataTable CreateTable()
        {
            var dt = FailoverClusterLogCollector.CreateTable();
            dt.TableName = FailoverClusterTables.NodeEventsTableName;
            return dt;
        }

        /// <param name="readAgain">When to read it again, or null if it doesn't need to be</param>
        public static void MarkComplete(string key, string node, long startTicks, DateTime? readAgain = null) =>
            Tracker.MarkComplete(key, node, startTicks, readAgain);

        /// <summary>
        /// When to read a node again: if Windows had only just started, updates could still be logged as installed.  Null if it had been running long enough.
        /// </summary>
        internal static DateTime? GetReadAgain(DataTable events, DateTime now)
        {
            var windowsStarts = events.Rows.Cast<DataRow>().Where(r => r["EventID"] is WindowsStartedEventID && r["EventName"] is EventName).Select(r => (DateTime)r["EventTime"]).ToList();
            return windowsStarts.Count > 0 && windowsStarts.Max() + UpdatesLoggedWithin is var readAgain && readAgain > now ? readAgain : null;
        }

        internal static bool IsAlreadyRead(string key, string node, long startTicks) => Tracker.IsAlreadyRead(key, node, startTicks);

        internal static bool IsReadRequired(string key, string node, long startTicks, DateTime now) => Tracker.IsReadRequired(key, node, startTicks, now);

        internal static TimeSpan RetryDelay(int failures) => EventReadTracker.RetryDelay(failures);

        /// <inheritdoc cref="EventReadTracker.RecordFailure"/>
        internal static bool RecordFailure(string key, string node, long startTicks, DateTime now, bool isTimeout = false) => Tracker.RecordFailure(key, node, startTicks, now, isTimeout);

        /// <inheritdoc cref="EventReadTracker.GetFrom"/>
        internal static DateTime? GetFrom(string key, long startTicks, DateTime startTime, DateTime now) => Tracker.GetFrom(key, startTicks, startTime, now);

        public static async Task<Result> CollectAsync(string connectionString, string key, int commandTimeout, CancellationToken cancellationToken)
        {
            var result = new Result();
            if (!OperatingSystem.IsWindows()) return result;
            var nodes = new List<string>();
            DateTime startTime = default, now = default;
            long startTicks = 0;
            int? majorVersion = null;
            await using (var cn = new SqlConnection(connectionString))
            await using (var cmd = new SqlCommand(StateSql, cn) { CommandTimeout = commandTimeout })
            {
                await cn.OpenAsync(cancellationToken);
                await using var rdr = await cmd.ExecuteReaderAsync(cancellationToken);
                while (await rdr.ReadAsync(cancellationToken))
                {
                    startTime = rdr.GetDateTime(0);
                    startTicks = rdr.GetInt64(1);
                    now = rdr.GetDateTime(2);
                    nodes.Add(rdr.GetString(3));
                    majorVersion = rdr.IsDBNull(4) ? null : rdr.GetInt32(4);
                }
            }
            if (nodes.Count == 0) return result;

            var from = GetFrom(key, startTicks, startTime, now);
            if (from == null) return result;
            // Wait for events logged soon after the start
            if (now - startTime < ReadDelay) return result;

            // In parallel, so that a node that's slow to answer doesn't hold up the others
            var reads = nodes.Where(n => IsReadRequired(key, n, startTicks, now)).Select(node => Task.Run(() =>
            {
                var events = CreateTable();
                try
                {
                    var wmiReason = OperatingSystem.IsWindows() ? ReadNode(events, node, from.Value, startTime, majorVersion) : null;
                    return (Node: node, Events: events, WmiReason: wmiReason, Error: (Exception)null);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    return (Node: node, Events: (DataTable)null, WmiReason: (Exception)null, Error: ex);
                }
            }, cancellationToken)).ToList();

            foreach (var read in await Task.WhenAll(reads))
            {
                if (read.Error == null)
                {
                    result.Events.Merge(read.Events);
                    if (read.WmiReason != null) result.ReadWithWMI.Add((read.Node, read.WmiReason));
                    AddReadEvent(result.Events, read.Node, startTime, read.WmiReason != null);
                    result.Completed.Add((read.Node, startTicks, GetReadAgain(read.Events, now)));
                    continue;
                }
                result.Errors.Add((read.Node, read.Error));
                if (RecordFailure(key, read.Node, startTicks, now, read.Error is TimeoutException))
                {
                    // Say so, rather than the cause waiting for it for ever.  Not if it was only being read again.
                    if (!IsAlreadyRead(key, read.Node, startTicks)) AddReadFailedEvent(result.Events, read.Node, startTime, read.Error);
                    result.Completed.Add((read.Node, startTicks, null));
                }
            }
            return result;
        }

        /// <summary>Returns why WMI was used, or null if it wasn't</summary>
        [SupportedOSPlatform("windows")]
        private static Exception ReadNode(DataTable dt, string node, DateTime from, DateTime startTime, int? majorVersion)
        {
            var events = CreateTable();
            try
            {
                ReadEventLog(events, node, from, startTime, majorVersion);
            }
            catch (EventLogException apiEx) when (apiEx is not EventLogNotFoundException)
            {
                // Couldn't connect (or read), which WMI might be able to.  Access denied would fail with WMI too.
                events.Clear();
                WindowsEventLog.ReadWMI(node, BuildWmiQuery(from, startTime), e => AddEvent(events, node, e, WindowsEventLog.IsProductUpdate(e.Source, e.EventID) ? ApplicationEventName : EventName, majorVersion), events.Clear);
                dt.Merge(events);
                return apiEx;
            }
            dt.Merge(events);
            return null;
        }

        [SupportedOSPlatform("windows")]
        internal static void ReadEventLog(DataTable dt, string node, DateTime from, DateTime startTime, int? majorVersion = null)
        {
            using var session = new EventLogSession(node);
            var to = startTime + FailoverClusterLogCollector.SettleTime;
            // The IDs are checked by AddEvent, as a long list of them makes the query too complex
            var providers = string.Join(" or ", EventIDs.Keys.Where(p => p is not (WindowsEventLog.WindowsUpdateSource or WindowsEventLog.ServiceControlSource)).Select(p => $"@Name='{p}'"));
            ReadEventLog(session, dt, node, "System", $"*[System[Provider[{providers}] and {WindowsEventLog.TimeFilter(from, to)}]]", EventName, int.MaxValue);
            // With the IDs, as it logs every service that starts and stops
            ReadEventLog(session, dt, node, "System",
                $"*[System[Provider[@Name='{WindowsEventLog.ServiceControlSource}'] and ({string.Join(" or ", WindowsEventLog.ServiceTerminatedEventIDs.Select(id => $"EventID={id}"))}) and {WindowsEventLog.TimeFilter(from, to)}]]",
                EventName, int.MaxValue);
            // Windows starts too, to tell which outage a crash is from
            ReadEventLog(session, dt, node, "System",
                $"*[System[Provider[@Name='Microsoft-Windows-Kernel-Power' or @Name='EventLog'] and ({string.Join(" or ", CrashEventIDs.Append(WindowsStartedEventID).Select(id => $"EventID={id}"))}) and {WindowsEventLog.TimeFilter(to, startTime + CrashLoggedWithin)}]]",
                EventName, int.MaxValue);
            ReadEventLog(session, dt, node, "System",
                // Windows starts too, as the updates that needed a restart are those since Windows last started
                $"*[System[((Provider[@Name='{WindowsEventLog.WindowsUpdateSource}'] and EventID=19) or (Provider[@Name='EventLog'] and EventID=6005)) and {WindowsEventLog.TimeFilter(startTime - UpdatesBeforeStart, startTime + UpdatesAfterStart)}]]",
                EventName, MaxUpdates);
            // SQL Server updates.  They're installed on a node before the instance starts there
            ReadEventLog(session, dt, node, "Application", WindowsEventLog.BuildProductUpdateQuery(startTime - UpdatesBeforeStart, to), ApplicationEventName, MaxUpdates, majorVersion);
            try
            {
                var operationalTimes = WindowsEventLog.TimeFilter(new DateTime(Math.Max(from.Ticks, (startTime - OperationalBeforeStart).Ticks)), startTime + TimeSpan.FromMinutes(1));
                // The role moves the cause is based on, however busy the log is.  Then the rest, newest first, for the drill-down.
                ReadEventLog(session, dt, node, OperationalLog, $"*[System[EventID={RoleMovingEventID} and {operationalTimes}]]", OperationalEventName, int.MaxValue);
                ReadEventLog(session, dt, node, OperationalLog, $"*[System[{operationalTimes}]]", OperationalEventName, MaxOperationalEvents);
            }
            catch (EventLogNotFoundException)
            {
                // Not a cluster node, or an older version of Windows
            }
        }

        [SupportedOSPlatform("windows")]
        private static void ReadEventLog(EventLogSession session, DataTable dt, string node, string log, string query, string eventName, int maxEvents, int? majorVersion = null) =>
            WindowsEventLog.Read(session, log, query, maxEvents, e => AddEvent(dt, node, e, eventName, majorVersion));

        private static bool AddEvent(DataTable dt, string node, WindowsEvent e, string eventName, int? majorVersion) =>
            AddEvent(dt, node, e.Source, e.EventID, e.TimeUtc, e.RecordNumber, e.Message, eventName, e.Level, e.Properties, e.Data, e.Describe, majorVersion);

        /// <summary>WMI only has the classic logs, so not the Operational log</summary>
        internal static string BuildWmiQuery(DateTime from, DateTime startTime)
        {
            static string IDs(IEnumerable<int> ids) => WindowsEventLog.WmiEventIDs(ids);
            static string Time(DateTime time) => WindowsEventLog.WmiTime(time);
            return "SELECT SourceName,EventCode,EventType,TimeGenerated,RecordNumber,Message,InsertionStrings,Data FROM Win32_NTLogEvent WHERE (Logfile='System' " +
                   $"AND ((TimeGenerated>={Time(from)} AND TimeGenerated<={Time(startTime + FailoverClusterLogCollector.SettleTime)} AND {IDs(EventIDs.Values.SelectMany(ids => ids).Except(CrashEventIDs).Except([19, 6005]))}) " +
                   $"OR (TimeGenerated>={Time(from)} AND TimeGenerated<={Time(startTime + CrashLoggedWithin)} AND {IDs(CrashEventIDs.Append(WindowsStartedEventID))}) " +
                   $"OR (TimeGenerated>={Time(startTime - UpdatesBeforeStart)} AND TimeGenerated<={Time(startTime + UpdatesAfterStart)} AND (EventCode=19 OR EventCode=6005)))) " +
                   $"OR (Logfile='Application' AND SourceName='{WindowsEventLog.InstallerSource}' AND EventCode={WindowsEventLog.ProductUpdatedEventID} " +
                   $"AND TimeGenerated>={Time(startTime - UpdatesBeforeStart)} AND TimeGenerated<={Time(startTime + FailoverClusterLogCollector.SettleTime)})";
        }

        internal static void AddReadEvent(DataTable dt, string node, DateTime startTime, bool isWMI)
        {
            var time = new DateTime(startTime.Ticks - startTime.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Unspecified);
            var hash = SHA256.HashData(Encoding.Unicode.GetBytes($"{node}|{ReadEventName}|{time:O}"));
            dt.Rows.Add(time, hash, ReadEventName, node, DBNull.Value, DBNull.Value,
                isWMI ? "System and Application logs read over WMI, as the event log API couldn't connect.  The Operational log can't be read over WMI." : "System, Application and Operational logs read", DBNull.Value);
        }

        /// <summary>The node's event logs couldn't be read for <see cref="GiveUpAfter"/>, so the cause won't wait for them</summary>
        internal static void AddReadFailedEvent(DataTable dt, string node, DateTime startTime, Exception error)
        {
            var time = new DateTime(startTime.Ticks - startTime.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Unspecified);
            var hash = SHA256.HashData(Encoding.Unicode.GetBytes($"{node}|{ReadFailedEventName}|{time:O}"));
            var message = EventReadTracker.DescribeFailure(error);
            dt.Rows.Add(time, hash, ReadFailedEventName, node, DBNull.Value, "error", message.Length > MessageMaxLength ? message[..MessageMaxLength] : message, DBNull.Value);
        }

        internal static (string Description, bool IsWindowsUpdate)? DescribeRestart(IReadOnlyList<string> properties) => WindowsEventLog.DescribeRestart(properties);

        internal static bool IsUpdateReason(string reasonCode) => WindowsEventLog.IsUpdateReason(reasonCode);

        /// <summary>
        /// Adds an event from the System log if it's one of <see cref="EventIDs"/>, from the Application log if it's an update to the database engine, or any from the
        /// Operational log.  Returns true if it was added.
        /// </summary>
        /// <param name="data">The event's binary data, which is the key name of the service (UTF-16) for one that terminated</param>
        /// <param name="describe">Formats the message, if it isn't passed.  It can be slow, so it's only for events that are added.</param>
        /// <param name="majorVersion">Of the instance, to leave out updates for other versions</param>
        internal static bool AddEvent(DataTable dt, string node, string source, int eventID, DateTime time, long recordNumber, string message, string eventName = EventName, string level = null,
            IReadOnlyList<string> properties = null, byte[] data = null, Func<string> describe = null, int? majorVersion = null)
        {
            // Other sources can use the same IDs
            if (eventName == EventName && (source == null || !EventIDs.TryGetValue(source, out var ids) || !ids.Contains(eventID))) return false;
            if (eventName == EventName && source.Equals(WindowsEventLog.ServiceControlSource, StringComparison.OrdinalIgnoreCase) && !WindowsEventLog.IsService(data, ClusterServiceName)) return false;
            source ??= string.Empty;
            var component = source.Replace("Microsoft-Windows-", "");
            if (eventName == EventName && eventID == 19 && source == WindowsEventLog.WindowsUpdateSource)
            {
                // The update's title.  Only Windows updates (with a KB number) - not Store apps, or Defender's, which are several a day
                message = properties?.Count > 0 ? properties[0] : message ?? describe?.Invoke();
                if (!WindowsEventLog.IsWindowsUpdate(message)) return false;
            }
            else if (eventName == EventName && eventID == 1074 && DescribeRestart(properties) is { } restart)
            {
                (message, var isWindowsUpdate) = restart;
                if (isWindowsUpdate) component = WindowsUpdateComponent;
            }
            else if (eventName == ApplicationEventName)
            {
                message = WindowsEventLog.IsProductUpdate(source, eventID) ? WindowsEventLog.GetDatabaseEngineUpdate(properties, majorVersion) : null;
                if (message == null) return false;
            }
            time = new DateTime(time.Ticks - time.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Unspecified);
            // The message isn't included, as it could be missing on one read and not the next
            var hash = SHA256.HashData(Encoding.Unicode.GetBytes($"{node}|{eventName}|{source}|{eventID}|{recordNumber}|{time:O}"));
            // An event can be read by more than one query - the time ranges meet
            if (dt.Rows.Cast<DataRow>().Any(r => ((byte[])r["EventHash"]).AsSpan().SequenceEqual(hash))) return false;
            message = (message ?? describe?.Invoke())?.Trim();
            if (message?.Length > MessageMaxLength) message = message[..MessageMaxLength];
            dt.Rows.Add(time, hash, eventName, node, component, level ?? (object)DBNull.Value, string.IsNullOrEmpty(message) ? DBNull.Value : message, eventID);
            return true;
        }
    }
}
