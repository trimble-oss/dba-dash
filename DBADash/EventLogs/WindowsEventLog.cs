using Microsoft.Management.Infrastructure;
using Microsoft.Management.Infrastructure.Options;
using Serilog;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Linq;
using System.Runtime.Versioning;
using System.Text;

namespace DBADash.EventLogs
{
    /// <param name="Message">Null if it's to be formatted by <see cref="Describe"/></param>
    /// <param name="Level">critical, error, warning or null</param>
    /// <param name="Properties">The fields of the event, which don't depend on the language of Windows as the message does</param>
    /// <param name="Data">Binary data, e.g. the key name of a service that terminated</param>
    internal sealed record WindowsEvent(string Source, int EventID, DateTime TimeUtc, long RecordNumber, string Message, string Level, IReadOnlyList<string> Properties, byte[] Data)
    {
        /// <summary>
        /// Formats the message, which can be slow as it uses the server the event is from.  Only for events that are wanted, and only while the event is being
        /// added: it's disposed afterwards.
        /// </summary>
        public Func<string> Describe { get; init; }
    }

    /// <summary>
    /// Reads Windows event logs with the event log API, as Event Viewer does, or over WMI where that can't connect.  Also what's needed to say why a server
    /// restarted.  Used for the nodes of failover cluster instances (<see cref="FailoverClusters.FailoverClusterNodeEventCollector"/>) and the server of other
    /// instances (<see cref="RestartEventCollector"/>).
    /// </summary>
    internal static partial class WindowsEventLog
    {
        public const string WindowsUpdateSource = "Microsoft-Windows-WindowsUpdateClient";

        public const string ServiceControlSource = "Service Control Manager";

        /// <summary>Windows Installer, in the Application log</summary>
        public const string InstallerSource = "MsiInstaller";

        /// <summary>An update to a product was installed.  Fields: product, update</summary>
        public const int ProductUpdatedEventID = 1022;

        /// <summary>The Component stored for a restart for Windows Update</summary>
        public const string WindowsUpdateComponent = "Windows Update";

        /// <summary>Windows started (the Event Log service did)</summary>
        public const int WindowsStartedEventID = 6005;

        /// <summary>A service terminated unexpectedly: 7031 if Windows is set to do something about it, such as restart it, and 7034 if not</summary>
        public static readonly int[] ServiceTerminatedEventIDs = [7031, 7034];

        /// <summary>How long after Windows starts an update can be logged as installed and still be one that needed the restart</summary>
        public static readonly TimeSpan UpdatesLoggedWithin = TimeSpan.FromMinutes(15);

        public static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(60);

        /// <summary>Processes that restart Windows to finish installing updates</summary>
        private static readonly HashSet<string> WindowsUpdateProcesses = new(StringComparer.OrdinalIgnoreCase) { "MoUsoCoreWorker.exe", "usoclient.exe", "TrustedInstaller.exe", "wuauclt.exe" };

        public static string TimeFilter(DateTime from, DateTime to)
        {
            static string Time(DateTime time) => time.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
            return $"TimeCreated[@SystemTime>='{Time(from)}' and @SystemTime<='{Time(to)}']";
        }

        /// <summary>A time in a WQL query</summary>
        public static string WmiTime(DateTime time) => "'" + time.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + ".000000+000'";

        public static string WmiEventIDs(IEnumerable<int> ids) => "(" + string.Join(" OR ", ids.Select(id => $"EventCode={id}")) + ")";

        /// <summary>Reads events, newest first, until there are as many as the limit</summary>
        /// <param name="add">Returns true if the event was wanted, so counts towards the limit</param>
        /// <param name="maxTime">Stop reading after this, keeping the newest events, e.g. if there are a lot that aren't wanted.  Null for no limit.</param>
        [SupportedOSPlatform("windows")]
        public static void Read(EventLogSession session, string log, string query, int maxEvents, Func<WindowsEvent, bool> add, TimeSpan? maxTime = null)
        {
            var elapsed = Stopwatch.StartNew();
            using var reader = new EventLogReader(new EventLogQuery(log, PathType.LogName, query) { Session = session, ReverseDirection = true });
            var count = 0;
            for (var record = reader.ReadEvent(ReadTimeout); record != null && count < maxEvents; record = reader.ReadEvent(ReadTimeout))
            {
                using (record)
                {
                    if (elapsed.Elapsed > maxTime)
                    {
                        Log.Warning("Stopped reading the {Log} event log after {Seconds} seconds.  Events before {Time} haven't been read.  Query: {Query}", log, (int)elapsed.Elapsed.TotalSeconds, record.TimeCreated, query);
                        return;
                    }
                    if (record.TimeCreated == null) continue;
                    var properties = record.Properties;
                    if (add(new WindowsEvent(record.ProviderName, record.Id, record.TimeCreated.Value.ToUniversalTime(), record.RecordId ?? 0, null, Level(record.Level),
                            properties.Select(p => Convert.ToString(p.Value, CultureInfo.InvariantCulture)).ToList(), properties.LastOrDefault()?.Value as byte[])
                        { Describe = () => Describe(record) })) count++;
                }
            }
        }

        /// <summary>Stored in the State column, as the health check states are</summary>
        private static string Level(byte? level) => level switch { 1 => "critical", 2 => "error", 3 => "warning", _ => null };

        [SupportedOSPlatform("windows")]
        private static string Describe(EventRecord record)
        {
            try
            {
                var description = record.FormatDescription();
                if (!string.IsNullOrWhiteSpace(description)) return description;
            }
            catch (EventLogException)
            {
                // The message isn't available, e.g. the provider isn't installed where the description is formatted
            }
            return string.Join(", ", record.Properties.Select(p => Convert.ToString(p.Value, CultureInfo.InvariantCulture)));
        }

        /// <summary>
        /// Reads events with a query of Win32_NTLogEvent, over WSMan, or DCom if that fails.  Not if the query timed out: the server reads the logs to run it, which
        /// would take as long again.
        /// </summary>
        /// <param name="clear">Removes the events added so far, to start again with DCom</param>
        /// <exception cref="TimeoutException">Connected, but the query timed out</exception>
        [SupportedOSPlatform("windows")]
        public static void ReadWMI(string computer, string query, Action<WindowsEvent> add, Action clear)
        {
            try
            {
                ReadWMI(computer, query, add, new WSManSessionOptions());
            }
            catch (CimException wsManEx)
            {
                clear();
                try
                {
                    ReadWMI(computer, query, add, new DComSessionOptions());
                }
                catch (CimException dcomEx)
                {
                    throw new AggregateException($"Error reading the event logs of {computer} with the event log API, and over WMI", wsManEx, dcomEx);
                }
            }
        }

        [SupportedOSPlatform("windows")]
        private static void ReadWMI(string computer, string query, Action<WindowsEvent> add, CimSessionOptions options)
        {
            options.Timeout = ReadTimeout;
            using var session = CimSession.Create(computer, options);
            // Connect first, to tell a server that can't be reached from a query that's slow
            if (!session.TestConnection(out _, out var connectionError)) throw connectionError ?? new CimException($"Error connecting to {computer}");
            var elapsed = Stopwatch.StartNew();
            try
            {
                foreach (var e in session.QueryInstances(@"root\cimv2", "WQL", query))
                {
                    using (e)
                    {
                        if (e.CimInstanceProperties["TimeGenerated"]?.Value is not DateTime time) continue;
                        var properties = e.CimInstanceProperties["InsertionStrings"]?.Value as string[];
                        add(new WindowsEvent(e.CimInstanceProperties["SourceName"]?.Value as string, Convert.ToInt32(e.CimInstanceProperties["EventCode"]?.Value), time.ToUniversalTime(),
                            Convert.ToInt64(e.CimInstanceProperties["RecordNumber"]?.Value),
                            e.CimInstanceProperties["Message"]?.Value as string ?? string.Join(", ", properties ?? []),
                            // 1 Error (which includes Critical), 2 Warning
                            Convert.ToInt32(e.CimInstanceProperties["EventType"]?.Value) switch { 1 => "error", 2 => "warning", _ => null },
                            properties, e.CimInstanceProperties["Data"]?.Value as byte[]));
                    }
                }
            }
            catch (CimException ex) when (IsQueryTimeout(elapsed.Elapsed))
            {
                throw new TimeoutException($"The query of the event logs of {computer} over WMI took too long: {ex.Message}", ex);
            }
        }

        /// <summary>From how long it took, as the error is different for WSMan and DCom, and its message depends on the language of Windows</summary>
        internal static bool IsQueryTimeout(TimeSpan elapsed) => elapsed >= ReadTimeout - TimeSpan.FromSeconds(2);

        /// <summary>
        /// Who restarted or shut down the server, from the fields of event 1074, for the reason: e.g. "restarted by shutdown.exe on behalf of LAB\David: Other
        /// (Planned)".  Fields: process (computer), computer, reason, reason code, type, comment, user.  Null if they aren't as expected.
        /// </summary>
        public static (string Description, bool IsWindowsUpdate)? DescribeRestart(IReadOnlyList<string> properties)
        {
            if (properties is not { Count: >= 7 }) return null;
            var process = properties[0]?.Trim() ?? string.Empty;
            var computerSuffix = process.LastIndexOf(" (", StringComparison.Ordinal);
            if (computerSuffix > 0) process = process[..computerSuffix];
            process = process.Length == 0 ? "an unknown process" : System.IO.Path.GetFileName(process);
            var verb = properties[4]?.Contains("restart", StringComparison.OrdinalIgnoreCase) == true ? "restarted" : "shut down";
            var description = $"{verb} by {process} on behalf of {properties[6]}";
            if (!string.IsNullOrWhiteSpace(properties[2]) && !IsUntitledReason(properties[3], properties[2])) description += ": " + properties[2].Trim();
            if (!string.IsNullOrWhiteSpace(properties[5])) description += ".  Comment: " + properties[5].Trim();
            return (description, WindowsUpdateProcesses.Contains(process) || IsUpdateReason(properties[3]));
        }

        /// <summary>
        /// No reason was given, e.g. by Restart-Computer, and Windows has "No title for this reason could be found" in its language.  The code is what that logs.
        /// </summary>
        private static bool IsUntitledReason(string reasonCode, string reason) =>
            string.Equals(reasonCode, "0x80070015", StringComparison.OrdinalIgnoreCase) || reason.StartsWith("No title for this reason", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Reason codes for an operating system upgrade, service pack, hotfix or security fix (SHTDN_REASON_MAJOR_OPERATINGSYSTEM with minor 3, 0x10, 0x11 or
        /// 0x12), which is what Windows Update gives.  Language neutral, unlike the reason.
        /// </summary>
        public static bool IsUpdateReason(string reasonCode)
        {
            if (reasonCode == null || !reasonCode.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ||
                !uint.TryParse(reasonCode[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code)) return false;
            return (code & 0x00FF0000) == 0x00020000 && (code & 0xFFFF) is 0x3 or 0x10 or 0x11 or 0x12;
        }

        /// <summary>The event is about a service, from its key name in the event's data (UTF-16).  The name in the message depends on the language of Windows.</summary>
        public static bool IsService(byte[] data, string serviceName) =>
            data != null && Encoding.Unicode.GetString(data).TrimEnd('\0').Equals(serviceName, StringComparison.OrdinalIgnoreCase);

        /// <summary>Only Windows updates (with a KB number) - not Store apps, or Defender's, which are several a day</summary>
        public static bool IsWindowsUpdate(string title) => title != null && KBNumber().IsMatch(title) && !title.Contains("Defender", StringComparison.OrdinalIgnoreCase);

        public static bool IsProductUpdate(string source, int eventID) => string.Equals(source, InstallerSource, StringComparison.OrdinalIgnoreCase) && eventID == ProductUpdatedEventID;

        /// <summary>A query of the Application log for updates to products</summary>
        public static string BuildProductUpdateQuery(DateTime from, DateTime to) =>
            $"*[System[Provider[@Name='{InstallerSource}'] and EventID={ProductUpdatedEventID} and {TimeFilter(from, to)}]]";

        /// <summary>
        /// The update installed for the SQL Server database engine, with its KB number, or null if it's for something else, such as its shared components or tools.
        /// The product is e.g. "SQL Server 2022 Database Engine Services".  It doesn't say which instance, but null if it's for a different version.
        /// </summary>
        /// <param name="majorVersion">Of the instance, e.g. 16.  Null for any</param>
        public static string GetDatabaseEngineUpdate(IReadOnlyList<string> properties, int? majorVersion = null) =>
            properties is { Count: >= 2 } && properties[0] is { } product && product.Contains("SQL Server", StringComparison.OrdinalIgnoreCase) &&
            product.Contains("Database Engine Services", StringComparison.OrdinalIgnoreCase) && !IsOtherVersion(product, majorVersion) ? properties[1] : null;

        /// <summary>The product has the year of another version.  False if either isn't known.</summary>
        private static bool IsOtherVersion(string product, int? majorVersion)
        {
            var year = majorVersion switch { 10 => "2008", 11 => "2012", 12 => "2014", 13 => "2016", 14 => "2017", 15 => "2019", 16 => "2022", 17 => "2025", _ => null };
            return year != null && ProductYear().Match(product) is { Success: true } match && match.Groups[1].Value != year;
        }

        [System.Text.RegularExpressions.GeneratedRegex(@"SQL Server (20\d\d)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
        private static partial System.Text.RegularExpressions.Regex ProductYear();

        [System.Text.RegularExpressions.GeneratedRegex(@"KB\d{6,8}")]
        private static partial System.Text.RegularExpressions.Regex KBNumber();
    }
}
