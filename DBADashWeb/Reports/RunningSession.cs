using DBADash.PerformanceInsights;
using DBADash.QueryPlan.Model;
using DBADashGUI.CustomReports;
using DBADashWeb.Data;
using DBADashWeb.Tree;
using DBADashWeb.Viewers;
using Microsoft.Data.SqlClient;
using System.Data;

namespace DBADashWeb.Reports;

/// <summary>What slow query capture has for a query that was running</summary>
/// <param name="Text">With the values of its parameters, where it was called with any</param>
/// <param name="Details">The rest of it, a row for each thing</param>
public sealed record CompletedQuery(string Text, RunResult Details);

/// <summary>The tabs of a session, in the order of the Windows app's session window</summary>
public enum SessionTab { Overview, SlowQueryCapture, BatchText, Text, ObjectExecution, SchemaHistory, QueryStats, SessionHistory, Waits, WaitResource, BlockedSessions, BlockingChain, QueryStore }

/// <summary>A session as it was in a running queries snapshot, and what else the repository has about it.  As the Windows app's session window.</summary>
/// <param name="StartUtc">When its request started, or its last one if it was idle</param>
/// <param name="HistoryFromUtc">When its transaction started if it had one open, or else its request</param>
public sealed record RunningSession(int InstanceID, int SessionID, DateTime SnapshotUtc, DateTime? StartUtc, DateTime HistoryFromUtc, bool IsSleeping, string BatchText, string Text, string Waiting)
{
    /// <summary>How long after a snapshot to look for the end of what was running in it</summary>
    private static readonly TimeSpan LooksFor = TimeSpan.FromDays(2);

    /// <summary>All of its row, in sections</summary>
    public IReadOnlyList<SessionDetailSection> Overview { get; init; } = [];

    /// <summary>The object it was running, or null if it isn't one that is in the repository</summary>
    public (long ObjectID, string Name)? Object { get; init; }

    public string? DatabaseName { get; init; }
    public string? QueryHash { get; init; }
    public bool IsQueryStoreOn { get; init; }
    public bool IsBlocking { get; init; }
    public bool IsBlocked { get; init; }
    public string? BlockingHierarchy { get; init; }
    public string? WaitResource { get; init; }
    public IReadOnlyList<SessionDetail> WaitDetails { get; init; } = [];

    private static readonly PlanGridColumn[] WaitColumns =
    [
        new("WaitType", "Wait Type", typeof(string)), new("waiting_tasks_count", "Waiting Tasks", typeof(long), "N0"), new("wait_time_ms", "Wait Time (ms)", typeof(long), "N0"), new("wait_pct", "Wait Time %", typeof(decimal), "P1"),
        new("max_wait_time_ms", "Max Wait Time (ms)", typeof(long), "N0"), new("signal_wait_time_ms", "Signal Wait Time (ms)", typeof(long), "N0"), new("signal_wait_pct", "Signal Wait %", typeof(decimal), "P1")
    ];

    private static readonly PlanGridColumn[] DetailColumns = [new("Name", "Attribute", typeof(string)), new("Value", "Value", typeof(string))];

    private static readonly (string Column, string Name, string? Format)[] CompletedColumns =
    [
        ("DatabaseName", "Database", null), ("object_name", "Object", null), ("event_type", "Event Type", null), ("result", "Result", null), ("start_time", "Started", "yyyy-MM-dd HH:mm:ss.fff"), ("timestamp", "Completed", "yyyy-MM-dd HH:mm:ss.fff"),
        ("Duration", "Duration", null), ("DurationSec", "Duration (sec)", "N3"), ("CPUTimeSec", "CPU (sec)", "N3"), ("logical_reads", "Logical Reads", "N0"), ("physical_reads", "Physical Reads", "N0"), ("writes", "Writes", "N0"), ("row_count", "Row Count", "N0"),
        ("username", "User Name", null), ("client_hostname", "Client", null), ("client_app_name", "App", null), ("session_id", "Session ID", null), ("context_info", "Context Info", null), ("workload_group", "Workload Group", null), ("resource_pool", "Resource Pool", null)
    ];

    /// <summary>The session that a report is of, or null if it isn't of one in one snapshot, or the session isn't in it</summary>
    public static RunningSession? Of(ReportRun run)
    {
        if (!RunningQueriesBehaviour.IsOneSession(run.Request) || run.Results is not [{ Rows: [var row, ..] }, ..]) return null;
        var snapshot = (DateTime)run.Request.Values["@SnapshotDate"]!;
        DateTime? Date(string column) => row[column] is DateTime date ? ReportLinks.ToUtc(date, column, row, run) : null;
        string Text(string column) => row[column] as string ?? string.Empty;
        var start = Date("start_time_utc") ?? Date("last_request_start_time_utc");
        var transaction = row["open_transaction_count"] is not DBNull && Convert.ToInt32(row["open_transaction_count"]) > 0 && row["transaction_duration_ms"] is not DBNull ? snapshot.AddMilliseconds(-Convert.ToDouble(row["transaction_duration_ms"])) : (DateTime?)null;
        var waiting = Text("wait_type") is { Length: > 0 } wait ? $"Waiting for {wait}{(row["wait_time"] is DBNull ? null : $" for {Convert.ToInt64(row["wait_time"]):N0} ms")} in this snapshot." : "Not waiting in this snapshot.";
        if (Text("TaskWaits") is { Length: > 0 } tasks) waiting += $"  Tasks: {tasks}";
        int Number(string column) => row[column] is DBNull ? 0 : Convert.ToInt32(row[column]);
        string? Known(string column) => Text(column).Trim() is { Length: > 0 } text ? text : null;
        return new RunningSession((int)run.Request.Values["@InstanceID"]!, Convert.ToInt32(run.Request.Values["@SessionID"]), snapshot, start, transaction ?? start ?? snapshot, Text("status") == "sleeping", Text("batch_text"), Text("text"), waiting)
        {
            Overview = SessionDetails.GetSections(row, run.Results[0].Actions),
            Object = row["DBADashObjectID"] is long objectID && Known("ObjectName") is { } name ? (objectID, name) : null,
            DatabaseName = Known("database_name"), QueryHash = Known("query_hash"), IsQueryStoreOn = row["is_query_store_on"] is true,
            IsBlocking = Number("BlockCountRecursive") > 0,
            IsBlocked = Number("blocking_session_id") > 0, // The others aren't sessions
            BlockingHierarchy = Known("BlockingHierarchy"), WaitResource = Known("wait_resource"), WaitDetails = SessionDetails.Get(row, SessionDetails.WaitResourceColumns)
        };
    }

    /// <summary>The tabs that there is something to show in</summary>
    /// <param name="instance">The session's, or null if it isn't in the tree</param>
    public IEnumerable<SessionTab> Tabs(InstanceRow? instance, ReportCatalogue catalogue) => Enum.GetValues<SessionTab>().Where(tab => tab switch
    {
        SessionTab.ObjectExecution => Object != null && instance != null,
        SessionTab.SchemaHistory => Object != null,
        SessionTab.QueryStats => QueryHash != null && instance != null && catalogue.CanSee(QueryStatsReport.Instance),
        SessionTab.WaitResource => WaitResource != null,
        SessionTab.BlockedSessions => IsBlocking,
        SessionTab.BlockingChain => IsBlocked,
        SessionTab.QueryStore => IsQueryStoreOn && QueryHash != null && DatabaseName != null && instance is { CanRead: true } && QueryStoreReports.IsFor(instance),
        _ => true
    });

    public static string NameOf(SessionTab tab) => tab == SessionTab.SlowQueryCapture ? "Slow Query Capture" : WebReport.Words(tab.ToString());

    /// <summary>The report that a tab is, or null if it isn't one.  Those of the snapshots are lists of sessions, and the others are as they are on their own tabs</summary>
    public ReportRequest? RequestFor(SessionTab tab) => tab switch
    {
        // From the start of its transaction or request to this snapshot
        SessionTab.SessionHistory => TabReports.RunningQueries(InstanceID, HistoryFromUtc, SnapshotUtc.AddSeconds(1), SessionID),
        SessionTab.BlockedSessions => Snapshot(SessionDetails.BlockedByFilter(SessionID)),
        SessionTab.BlockingChain => Snapshot(SessionDetails.BlockingChainFilter(SessionID, BlockingHierarchy)),
        SessionTab.ObjectExecution => ObjectExecutionReport.ForObject(Object!.Value.ObjectID, Object.Value.Name),
        SessionTab.QueryStats => new ReportRequest(QueryStatsReport.Instance).With("@InstanceIDs", InstanceID).With("@QueryHash", QueryHash) with { Title = $"Query Stats: {QueryHash}" },
        SessionTab.QueryStore => new ReportRequest(QueryStoreReports.TopQueries) { IsAsked = true, Title = $"{QueryStoreReports.TopQueriesTab}: {DatabaseName} | {QueryHash}" }.With(QueryStoreReports.Database, DatabaseName).With(QueryStoreReports.QueryHash, ReportParameters.Bytes(QueryHash)),
        _ => null
    };

    private ReportRequest Snapshot(string filter) => TabReports.RunningQueries(InstanceID, SnapshotUtc, null) with { Filters = new Dictionary<int, string> { [0] = filter } };

    /// <summary>What its reports are for: the whole instance, at the dates of the page unless the snapshot isn't in them</summary>
    /// <param name="isMoved">Whether they are other dates, around the snapshot</param>
    public ReportScope ScopeFor(ReportScope page, InstanceRow instance, out bool isMoved)
    {
        isMoved = SnapshotUtc < page.FromUtc || SnapshotUtc > page.ToUtc;
        var node = new TreeNode($"i{InstanceID}", instance.DisplayName, instance.IsAzure ? NodeKind.AzureDatabase : NodeKind.Instance, [instance]) { DatabaseID = instance.DatabaseID, DatabaseName = instance.DatabaseName };
        // The figures of a query are collected once it completes, so for after it too
        return isMoved ? page with { Node = node, FromUtc = SnapshotUtc.AddHours(-1), ToUtc = SnapshotUtc.AddHours(1) } : page with { Node = node };
    }

    /// <summary>The batch or call that was running, from when it completed, or the last one to if the session was idle.  Null if there isn't one</summary>
    public async Task<CompletedQuery?> GetCompletedAsync(Repository repository, TimeZoneInfo zone, CancellationToken token = default)
    {
        if (IsSleeping && StartUtc == null) return null;
        // The next of the session's to complete, unless it started after the snapshot
        var (from, to) = IsSleeping ? (StartUtc!.Value, SnapshotUtc) : (SnapshotUtc, SnapshotUtc + LooksFor);
        var found = await repository.QueryAsync("dbo.SlowQueriesDetail_Get",
        [
            new SqlParameter("@InstanceIDs", $"{InstanceID}"), new SqlParameter("@SessionID", $"{SessionID}"), new SqlParameter("@FromDate", SqlDbType.DateTime2) { Value = from }, new SqlParameter("@ToDate", SqlDbType.DateTime2) { Value = to },
            new SqlParameter("@Sort", "timestamp"), new SqlParameter("@SortDesc", IsSleeping), new SqlParameter("@Top", 1)
        ], token);
        if (found.Rows is not { Count: 1 } || found.Rows[0] is not { } row || (!IsSleeping && row["start_time"] is DateTime started && started > SnapshotUtc)) return null;

        var details = ViewerGrid.Table(DetailColumns);
        foreach (var (column, name, format) in CompletedColumns)
        {
            var value = row[column] is DateTime utc ? TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone) : row[column];
            var text = format != null && value is IFormattable number ? number.ToString(format, null) : ReportParameters.Text(value);
            if (!string.IsNullOrEmpty(text)) details.Rows.Add(name, text);
        }
        return new CompletedQuery(row["text"] as string ?? string.Empty, ViewerGrid.Create(details, DetailColumns));
    }

    /// <summary>What the session had waited for since it connected</summary>
    public async Task<RunResult> GetWaitsAsync(Repository repository, CancellationToken token = default) => ViewerGrid.Create(await repository.QueryAsync("dbo.SessionWaits_Get",
        [new SqlParameter("@InstanceID", InstanceID), new SqlParameter("@SnapshotDateUTC", SqlDbType.DateTime2) { Value = SnapshotUtc }, new SqlParameter("@SessionID", SessionID)], token), WaitColumns);
}
