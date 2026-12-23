using Microsoft.Data.SqlClient;
using Serilog;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace DBADash.FailoverClusters
{
    /// <summary>
    /// Reads why a failover cluster instance last stopped from its diagnostics log (*_SQLDIAG_*.xel): what the cluster's SQL Server resource DLL
    /// did around the failover or restart, and any health check that returned a warning or error.
    ///
    /// <para>Read-only, and only read when SQL Server has started since the last read.  The log also has every healthy check, so following it all
    /// the time would cost far more than it's worth.  The log is on the shared disk, so the instance can read what the previous node wrote.</para>
    ///
    /// <para>Each time SQL Server is brought online a new file is started, with the time in its name.  That gives the files either side
    /// of a restart without reading the rest - there can be 1GB of them for each node.</para>
    ///
    /// <para>It only has what the cluster saw of SQL Server.  See <see cref="FailoverClusterNodeEventCollector"/> for network, quorum and server failures.</para>
    /// </summary>
    public static class FailoverClusterLogCollector
    {
        public const string InfoMessageEvent = "info_message";

        /// <summary>A sp_server_diagnostics component.  Only those with a state of warning or error are collected.</summary>
        public const string ComponentHealthEvent = "component_health_result";

        private const string MessagePrefix = "[sqsrvres] ";

        private const int MessageMaxLength = 4000;

        /// <summary>The newest events kept from each file</summary>
        private const int MaxEventsPerFile = 500;

        private const int MaxFiles = 10;

        /// <summary>Seconds.  Subfolders are searched too, so it could take a long time if the log folder has been set to the root of a drive.  The files are all read if it takes longer.</summary>
        private const int ListFilesTimeout = 10;

        /// <summary>How much of the end of each file is kept</summary>
        private static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

        /// <summary>Other files started this long before SQL Server did are read too - the instance could have restarted more than once</summary>
        private static readonly TimeSpan PreviousStarts = TimeSpan.FromHours(1);

        /// <summary>
        /// Events are written to the log with a delay, so it's read again until SQL Server has been running this long.  The repository discards events it
        /// already holds.  Events after this time aren't part of the start either.
        /// </summary>
        public static readonly TimeSpan SettleTime = TimeSpan.FromMinutes(5);

        /// <summary>Messages repeated each time the resource is brought online: its settings, and the health state before the first check</summary>
        private static readonly string[] IgnoredMessages =
            ["The private property ", "The property ", "Dependency expression for resource ", "Server name is ", "Service name is "];

        /// <summary>Per connection: the SQL Server process (its start ticks) the log has been read for.  Lost on a service restart, which costs a repeat of the read.</summary>
        private static readonly ConcurrentDictionary<string, long> Completed = new(StringComparer.OrdinalIgnoreCase);

        public static bool IsReadRequired(string key, long startTicks) => !(Completed.TryGetValue(key, out var ticks) && ticks == startTicks);

        public static void MarkComplete(string key, long startTicks) => Completed[key] = startTicks;

        internal const string ConfigurationSql =
            "SELECT C.is_enabled, C.path, ISNULL(CAST(SERVERPROPERTY('InstanceName') AS NVARCHAR(128)),N'MSSQLSERVER') AS InstanceName, " +
            "CAST(CASE WHEN OBJECT_ID('sys.dm_os_enumerate_filesystem') IS NULL THEN 0 ELSE 1 END AS BIT) AS CanListFiles " +
            "FROM sys.dm_os_server_diagnostics_log_configurations C";

        private const string ListFilesSql =
            "SELECT full_filesystem_path FROM sys.dm_os_enumerate_filesystem(@dir,@pattern) WHERE is_directory = 0";

        /// <summary>
        /// The time is compared as text, as the timestamp_utc column was added in SQL 2017.  It's ISO 8601 so it sorts as a date.  A health check's state is
        /// matched in the text to avoid returning the healthy ones, which are large.
        /// </summary>
        internal const string ReadSql =
            "SELECT TOP(@max) X.event_data " +
            "FROM sys.fn_xe_file_target_read_file(@path,NULL,NULL,NULL) X " +
            "CROSS APPLY(SELECT SUBSTRING(X.event_data,CHARINDEX(N'timestamp=\"',X.event_data)+11,19) AS event_time) T " +
            "WHERE (X.object_name = N'" + InfoMessageEvent + "' " +
            "OR (X.object_name = N'" + ComponentHealthEvent + "' AND X.event_data LIKE N'%<data name=\"state\"><value>[23]</value>%')) " +
            "AND T.event_time >= @from AND T.event_time <= @to " +
            "ORDER BY T.event_time DESC";

        /// <summary>The events around the last start of SQL Server.  Empty if the log is disabled.</summary>
        public static async Task<DataTable> CollectAsync(string connectionString, DateTime sqlServerStartUtc, int commandTimeout, CancellationToken cancellationToken)
        {
            var dt = CreateTable();
            await using var cn = new SqlConnection(connectionString);
            await cn.OpenAsync(cancellationToken);

            string directory, pattern;
            bool canListFiles;
            await using (var cmd = new SqlCommand(ConfigurationSql, cn) { CommandTimeout = commandTimeout })
            await using (var rdr = await cmd.ExecuteReaderAsync(cancellationToken))
            {
                if (!await rdr.ReadAsync(cancellationToken) || rdr.IsDBNull(1) || string.IsNullOrWhiteSpace(rdr.GetString(1)) || !Convert.ToBoolean(rdr.GetValue(0))) return dt;
                directory = rdr.GetString(1).TrimEnd('\\') + '\\';
                pattern = $"*_{rdr.GetString(2)}_SQLDIAG_*.xel";
                canListFiles = rdr.GetBoolean(3);
            }

            await ReadFilesAsync(dt, cn, directory, pattern, canListFiles, sqlServerStartUtc, commandTimeout, cancellationToken);
            return dt;
        }

        internal static async Task ReadFilesAsync(DataTable dt, SqlConnection cn, string directory, string pattern, bool canListFiles, DateTime sqlServerStartUtc, int commandTimeout, CancellationToken cancellationToken)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var files = canListFiles ? await ListFilesAsync(cn, directory, pattern, cancellationToken) : null;
            if (files == null)
            {
                // Can't tell which files to read.  Read them all, for the last day
                AddEvents(dt, await ReadAsync(cn, directory + pattern, sqlServerStartUtc.AddDays(-1), sqlServerStartUtc + SettleTime, MaxEventsPerFile * MaxFiles, commandTimeout, cancellationToken), null, seen);
                return;
            }
            foreach (var file in SelectFiles(files, sqlServerStartUtc))
            {
                var events = await ReadAsync(cn, file, DateTime.UnixEpoch, sqlServerStartUtc + SettleTime, MaxEventsPerFile, commandTimeout, cancellationToken);
                AddEvents(dt, events, Window, seen);
            }
        }

        private static async Task<List<string>> ListFilesAsync(SqlConnection cn, string directory, string pattern, CancellationToken cancellationToken)
        {
            try
            {
                var files = new List<string>();
                await using var cmd = new SqlCommand(ListFilesSql, cn) { CommandTimeout = ListFilesTimeout };
                cmd.Parameters.Add("@dir", SqlDbType.NVarChar, 260).Value = directory;
                cmd.Parameters.Add("@pattern", SqlDbType.NVarChar, 260).Value = pattern;
                await using var rdr = await cmd.ExecuteReaderAsync(cancellationToken);
                while (await rdr.ReadAsync(cancellationToken))
                {
                    if (!rdr.IsDBNull(0)) files.Add(rdr.GetString(0));
                }
                return files;
            }
            catch (SqlException ex) when (cn.State == ConnectionState.Open)
            {
                Log.Debug(ex, "Could not list the failover cluster diagnostics log files in {Directory}.  Reading all of them", directory);
                return null;
            }
        }

        /// <summary>
        /// The files to read: the one for this start, the one before it - how the previous run ended, however long ago that was - and any others started
        /// shortly before.  Files from all nodes are considered together.
        /// </summary>
        internal static List<string> SelectFiles(IEnumerable<string> files, DateTime sqlServerStartUtc)
        {
            return files
                .Select(f => (Path: f, Started: FileStartTime(f)))
                .Where(f => f.Started != null && f.Started <= sqlServerStartUtc + SettleTime)
                .OrderByDescending(f => f.Started)
                .Where((f, i) => i < 2 || f.Started >= sqlServerStartUtc - PreviousStarts)
                .Take(MaxFiles)
                .Select(f => f.Path)
                .ToList();
        }

        /// <summary>When a file was started, from the end of its name: SQLN1_MSSQLSERVER_SQLDIAG_0_134422609024230000.xel</summary>
        internal static DateTime? FileStartTime(string path)
        {
            var name = Path.GetFileNameWithoutExtension(path.Replace('\\', '/'));
            return long.TryParse(name[(name.LastIndexOf('_') + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var fileTime)
                   && fileTime > 0 && fileTime <= DateTime.MaxValue.ToFileTimeUtc()
                ? DateTime.FromFileTimeUtc(fileTime)
                : null;
        }

        private static async Task<List<string>> ReadAsync(SqlConnection cn, string path, DateTime from, DateTime to, int max, int commandTimeout, CancellationToken cancellationToken)
        {
            var events = new List<string>();
            await using var cmd = new SqlCommand(ReadSql, cn) { CommandTimeout = commandTimeout };
            cmd.Parameters.Add("@max", SqlDbType.Int).Value = max;
            cmd.Parameters.Add("@path", SqlDbType.NVarChar, 260).Value = path;
            cmd.Parameters.Add("@from", SqlDbType.NVarChar, 19).Value = from.ToString("s", CultureInfo.InvariantCulture);
            cmd.Parameters.Add("@to", SqlDbType.NVarChar, 19).Value = to.ToString("s", CultureInfo.InvariantCulture);
            await using var rdr = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await rdr.ReadAsync(cancellationToken))
            {
                if (!rdr.IsDBNull(0)) events.Add(rdr.GetString(0));
            }
            return events;
        }

        /// <summary>Columns are in the order of the dbo.FailoverClusterEvents table type</summary>
        public static DataTable CreateTable()
        {
            var dt = new DataTable(FailoverClusterTables.EventsTableName);
            dt.Columns.Add("EventTime", typeof(DateTime));
            dt.Columns.Add("EventHash", typeof(byte[]));
            dt.Columns.Add("EventName", typeof(string));
            dt.Columns.Add("NodeName", typeof(string));
            dt.Columns.Add("Component", typeof(string));
            dt.Columns.Add("State", typeof(string));
            dt.Columns.Add("Message", typeof(string));
            dt.Columns.Add("EventID", typeof(int));
            return dt;
        }

        /// <summary>Adds the events of one file.  <paramref name="window"/> keeps those up to this long before the last one, if it's set.</summary>
        internal static void AddEvents(DataTable dt, IEnumerable<string> events, TimeSpan? window, HashSet<string> seen)
        {
            var parsed = new List<(DateTime Time, XElement Event, string Xml)>();
            foreach (var xml in events)
            {
                try
                {
                    var ev = XElement.Parse(xml);
                    if (DateTime.TryParse(ev.Attribute("timestamp")?.Value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var time))
                    {
                        // Stored as DATETIME2(3) - truncate so the key matched on is the key stored
                        parsed.Add((new DateTime(time.Ticks - time.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Unspecified), ev, xml));
                    }
                }
                catch (System.Xml.XmlException ex)
                {
                    Log.Warning(ex, "Could not parse an event from the failover cluster diagnostics log");
                }
            }
            if (parsed.Count == 0) return;
            var from = window == null ? DateTime.MinValue : parsed.Max(e => e.Time) - window.Value;
            foreach (var (time, ev, xml) in parsed.Where(e => e.Time >= from))
            {
                AddEvent(dt, time, ev, xml, seen);
            }
        }

        private static void AddEvent(DataTable dt, DateTime time, XElement ev, string xml, HashSet<string> seen)
        {
            var name = ev.Attribute("name")?.Value;
            string component = null, state = null, message;
            switch (name)
            {
                case InfoMessageEvent:
                    message = Field(ev, "data")?.Trim();
                    if (message?.StartsWith(MessagePrefix, StringComparison.Ordinal) == true) message = message[MessagePrefix.Length..].Trim();
                    if (string.IsNullOrEmpty(message) || IsIgnored(message)) return;
                    break;

                case ComponentHealthEvent:
                    if (Field(ev, "state") is not ("2" or "3")) return;
                    component = Field(ev, "component");
                    state = Field(ev, "state_desc");
                    message = SummarizeHealth(ev);
                    break;

                default:
                    return;
            }

            // The table type is keyed on the time and hash, so a duplicate would fail the import
            var hash = SHA256.HashData(Encoding.Unicode.GetBytes(xml));
            if (!seen.Add($"{time:O}|{Convert.ToHexString(hash)}")) return;

            dt.Rows.Add(time, hash, name, Value(Field(ev, "node_name"), 128), Value(component, 60), Value(state, 60), Value(message, MessageMaxLength), DBNull.Value);
        }

        private static bool IsIgnored(string message) =>
            IgnoredMessages.Any(m => message.StartsWith(m, StringComparison.Ordinal)) || message.Contains("has been changed from '' to", StringComparison.Ordinal);

        private static XElement FieldElement(XElement ev, string name) =>
            ev.Elements("data").FirstOrDefault(d => d.Attribute("name")?.Value == name)?.Element("value");

        private static string Field(XElement ev, string name) => FieldElement(ev, name)?.Value;

        /// <summary>
        /// The counters the component's state was judged on, from the attributes of the root element.  The rest - waits, blocked process reports and
        /// the like - can be large, and includes query text.
        /// </summary>
        private static string SummarizeHealth(XElement ev)
        {
            var root = FieldElement(ev, "data")?.Elements().FirstOrDefault();
            return root == null ? null : string.Join(", ", root.Attributes().Select(a => $"{a.Name.LocalName}={a.Value}"));
        }

        private static object Value(string value, int maxLength) =>
            string.IsNullOrEmpty(value) ? DBNull.Value : value.Length > maxLength ? value[..maxLength] : value;
    }
}
