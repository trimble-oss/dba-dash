using DBADash.Reports;
using DBADashGUI.CustomReports;
using Microsoft.Data.SqlClient;
using System.Collections.Concurrent;
using System.Data;
using System.Globalization;

namespace DBADashWeb.Reports;

/// <summary>
/// The Slow Queries tab: how many queries there were for each database, app and so on, by how long they took.  A group opens what is in it by
/// something else, and a count opens the queries.
/// </summary>
public sealed class SlowQueriesReport : ReportBehaviour
{
    private const string GroupBy = "@GroupBy";
    private const string Metric = "@Metric";
    private const string InstanceGroup = "InstanceDisplayName";
    private const string DatabaseGroup = "DatabaseName";
    private const string ObjectGroup = "object_name";
    private const string TimeGroup = "timestamp.";

    /// <param name="Parameter">What narrows it to one of the group.  For a time it is the dates</param>
    /// <param name="Column">Its column in the list of queries</param>
    private sealed record Group(string Value, string Text, string? Parameter, string? Column);

    /// <summary>In the order of the Windows app's menu</summary>
    private static readonly Group[] Groups =
    [
        new("client_app_name", "App", "@ClientAppName", "client_app_name"), new("client_hostname", "Client", "@ClientHostName", "client_hostname"), new("context_info", "Context Info", "@ContextInfo", "context_info"),
        new(DatabaseGroup, "Database Name", "@DatabaseName", "DatabaseName"), new("EventType", "Event Type", "@EventType", "event_type"), new(InstanceGroup, "Instance", "@InstanceDisplayName", "InstanceDisplayName"),
        new(ObjectGroup, "Object Name", "@ObjectName", "object_name"), new("resource_pool", "Resource Pool", "@ResourcePool", "resource_pool"), new("Result", "Result", "@Result", "result"), new("session_id", "Session ID", "@SessionID", "session_id"),
        new("text", "Text", "@Text", "text"), new(TimeGroup + "1440", "Time - Day", null, null), new(TimeGroup + "60", "Time - Hour", null, null), new(TimeGroup + "10", "Time - 10 Minutes", null, null),
        new("username", "Username", "@UserName", "username"), new("workload_group", "Workload Group", "@WorkloadGroup", "workload_group")
    ];

    /// <summary>What a group is opened by: the first of these that it hasn't been narrowed to one of</summary>
    private static readonly string[] NextGroups = [InstanceGroup, DatabaseGroup, "client_app_name", "client_hostname", ObjectGroup, "username", "EventType", "Result"];

    /// <summary>The columns that count the queries that took from one time to another, in seconds</summary>
    private static readonly (string Column, int From, int? To)[] Durations =
    [
        ("<5 seconds", 0, 5), ("5-10 seconds", 5, 10), ("10-20 seconds", 10, 20), ("20-30 seconds", 20, 30), ("30-60 seconds", 30, 60),
        ("1-5 minutes", 60, 300), ("5-10 minutes", 300, 600), ("10-30 minutes", 600, 1800), ("30-60 minutes", 1800, 3600), ("1hr+", 3600, null)
    ];

    private static readonly (string Name, string Type)[] Filters =
    [
        ("@InstanceDisplayName", "NVARCHAR"), ("@DatabaseName", "NVARCHAR"), ("@ObjectName", "NVARCHAR"), ("@ClientHostName", "NVARCHAR"), ("@ClientAppName", "NVARCHAR"), ("@UserName", "NVARCHAR"), ("@Text", "NVARCHAR"),
        ("@Result", "NVARCHAR"), ("@SessionID", "VARCHAR"), ("@EventType", "NVARCHAR"), ("@ContextInfo", "VARBINARY"), ("@WorkloadGroup", "NVARCHAR"), ("@ResourcePool", "NVARCHAR"),
        ("@DurationFromMs", "BIGINT"), ("@DurationToMs", "BIGINT"), ("@CPUFromMs", "BIGINT"), ("@CPUToMs", "BIGINT"), ("@LogicalReadsFrom", "BIGINT"), ("@LogicalReadsTo", "BIGINT"),
        ("@PhysicalReadsFrom", "BIGINT"), ("@PhysicalReadsTo", "BIGINT"), ("@WritesFrom", "BIGINT"), ("@WritesTo", "BIGINT"),
        ("@ExcludeInstanceDisplayName", "NVARCHAR"), ("@ExcludeDatabaseName", "NVARCHAR"), ("@ExcludeObjectName", "NVARCHAR"), ("@ExcludeClientHostName", "NVARCHAR"), ("@ExcludeClientAppName", "NVARCHAR"),
        ("@ExcludeUserName", "NVARCHAR"), ("@ExcludeText", "NVARCHAR"), ("@ExcludeResult", "NVARCHAR"), ("@ExcludeSessionID", "VARCHAR"), ("@ExcludeContextInfo", "VARBINARY"), ("@ExcludeWorkloadGroup", "NVARCHAR"), ("@ExcludeResourcePool", "NVARCHAR")
    ];

    private static readonly Picker EventType = new()
    {
        ParameterName = "@EventType", Name = "Event Type", PickerItems = new() { [string.Empty] = "(Any)", ["sql_batch_completed"] = "sql_batch_completed", ["rpc_completed"] = "rpc_completed" }
    };

    /// <summary>One for each set of things to group by and default</summary>
    private static readonly ConcurrentDictionary<(string Default, bool IsDatabase, bool HasResourceGovernor), Picker> GroupPickers = new();

    public static WebReport Summary { get; } = new()
    {
        ReportName = "Slow Queries", SchemaName = "dbo", ProcedureName = "SlowQueriesSummary_Get", QualifiedProcedureName = "dbo.SlowQueriesSummary_Get",
        Behaviour = new SlowQueriesReport(isSummary: true),
        Params = Parameters(("@ShowHidden", "BIT"), (GroupBy, "VARCHAR"), (Metric, "VARCHAR")),
        Pickers =
        [
            new Picker { ParameterName = Metric, Name = "Metric", Description = "What the queries are counted by", MenuBar = true, DefaultValue = "duration", PickerItems = new() { ["duration"] = "Duration", ["cpu_time"] = "CPU" } },
            new Picker { ParameterName = "@Top", Name = "Top", MenuBar = true, DefaultValue = "20", PickerItems = new() { ["10"] = "10", ["20"] = "20", ["50"] = "50", ["100"] = "100", ["500"] = "500", ["1000"] = "1000", ["-1"] = "All" } },
            EventType
        ],
        CustomReportResults = Columns("Slow Queries",
        [
            ("Grp", "Group", null, new SlowQueriesLink()),
            .. Durations.Select(d => (d.Column, d.Column, (string?)"#,#", (LinkColumnInfo?)new SlowQueriesLink())),
            ("Total", "Total", "#,#", new SlowQueriesLink()), ("FailedCount", "Failed", "#,#", new SlowQueriesLink()),
            ("TotalDuration", "Total Duration (sec)", "#,##0,,.000", null), ("TotalCPU", "Total CPU (sec)", "#,##0,,.000", null), ("TotalIO", "Total IO", "N0", null), ("TotalPhysicalIO", "Total Physical IO", "N0", null)
        ])
    };

    internal const string WhileRunning = "While Running";

    public static WebReport Detail { get; } = new()
    {
        ReportName = "Slow Queries", SchemaName = "dbo", ProcedureName = "SlowQueriesDetail_Get", QualifiedProcedureName = "dbo.SlowQueriesDetail_Get",
        Behaviour = new SlowQueriesReport(isSummary: false),
        Params = Parameters(("@ResultFailed", "BIT")),
        Pickers = [EventType],
        HideIfEmpty = new HashSet<string> { "context_info", "workload_group", "resource_pool" },
        CustomReportResults = Columns("Slow Queries",
        [
            ("InstanceDisplayName", "Instance", null, null), ("DatabaseName", "Database", null, null), ("event_type", "Event Type", null, null),
            ("object_name", "Object Name", null, new ObjectExecutionLinkColumnInfo { TargetColumn = "object_name", DatabaseNameColumn = "DatabaseName" }),
            ("timestamp", "Time", null, null), ("Duration", "Duration", null, null), (WhileRunning, WhileRunning, null, new SlowQuerySessionLink()), ("DurationSec", "Duration (sec)", "N3", null), ("CPUTimeSec", "CPU (sec)", "N3", null),
            ("logical_reads", "Logical Reads", "N0", null), ("physical_reads", "Physical Reads", "N0", null), ("writes", "Writes", "N0", null), ("row_count", "Row Count", "N0", null),
            ("username", "UserName", null, null), ("client_hostname", "Client", null, null), ("client_app_name", "App", null, null), ("context_info", "Context Info", null, null), ("result", "Result", null, null),
            ("session_id", "Session ID", "0", new SlowQuerySessionLink()), ("text", "Text", null, new TextLinkColumnInfo { TargetColumn = "text" }), ("workload_group", "Workload Group", null, null), ("resource_pool", "Resource Pool", null, null),
            ("start_time", "Started", null, null)
        ], hidden: ["Uniqueifier"], highlight: ("result", new CellHighlightingRuleSet("result")
        {
            Rules =
            [
                new CellHighlightingRule { ConditionType = HighlightingCondition.ConditionTypes.Equals, Value1 = "0 - OK", Status = DBADashGUI.DBADashStatus.DBADashStatusEnum.OK },
                new CellHighlightingRule { ConditionType = HighlightingCondition.ConditionTypes.IsNotNull, Status = DBADashGUI.DBADashStatus.DBADashStatusEnum.Critical }
            ]
        }))
    };

    private readonly bool isSummary;

    private SlowQueriesReport(bool isSummary)
    {
        this.isSummary = isSummary;
        Options = isSummary ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) { GroupBy } : [];
    }

    private static Params Parameters(params (string Name, string Type)[] own) => new()
    {
        ParamList = [.. new[] { ("@InstanceIDs", "VARCHAR"), ("@FromDate", "DATETIME2"), ("@ToDate", "DATETIME2"), ("@Top", "INT") }.Concat(own).Concat(Filters).Select(p => new Param { ParamName = p.Item1, ParamType = p.Item2 })]
    };

    private static Dictionary<int, CustomReportResult> Columns(string name, (string Name, string Alias, string? Format, LinkColumnInfo? Link)[] columns, string[]? hidden = null, (string Column, CellHighlightingRuleSet Rules)? highlight = null)
    {
        var all = columns.Select((c, i) => (c.Name, Column: new ColumnMetadata { Alias = c.Alias, FormatString = c.Format, Link = c.Link, DisplayIndex = i })).ToDictionary(c => c.Name, c => c.Column);
        foreach (var column in hidden ?? []) all[column] = new ColumnMetadata { Visible = false };
        if (all.TryGetValue(WhileRunning, out var seen)) seen.Description = "The running queries snapshots that the session is in from when the query started to when it finished: its waits, plan and progress each time";
        if (highlight is { } h) all[h.Column].Highlighting = h.Rules;
        return new() { [0] = new CustomReportResult { ResultName = name, Columns = all } };
    }

    private static bool IsDatabase(ReportScope scope) => scope.InstanceDatabaseID != null;

    private static bool HasResourceGovernor(ReportScope scope) => scope.Instances.Any(i => i.HasResourceGovernor);

    private static string DefaultGroup(ReportScope scope) => IsDatabase(scope) ? ObjectGroup : scope.Instances.Count == 1 ? DatabaseGroup : InstanceGroup;

    private static Group GroupOf(ReportRequest request, ReportScope scope)
    {
        var value = request.Values.GetValueOrDefault(GroupBy) as string ?? DefaultGroup(scope);
        return Groups.First(g => g.Value == value);
    }

    public override IReadOnlySet<string> Options { get; }

    /// <summary>A database's queries are only of it, and most instances have no workload groups</summary>
    public override bool Offers(ReportRequest request, ReportScope scope, string parameter) => parameter switch
    {
        "@InstanceDisplayName" or "@DatabaseName" or "@ExcludeInstanceDisplayName" or "@ExcludeDatabaseName" => !IsDatabase(scope),
        "@WorkloadGroup" or "@ResourcePool" or "@ExcludeWorkloadGroup" or "@ExcludeResourcePool" => HasResourceGovernor(scope),
        _ => true
    };

    public override IEnumerable<Picker> Pickers(CustomReport report, ReportScope scope) => isSummary
        ? (report.Pickers ?? []).Prepend(GroupPickers.GetOrAdd((DefaultGroup(scope), IsDatabase(scope), HasResourceGovernor(scope)), key => new Picker
        {
            ParameterName = GroupBy, Name = "Group by", MenuBar = true, DefaultValue = key.Default,
            PickerItems = Groups.Where(g => (!key.IsDatabase || g.Value is not (InstanceGroup or DatabaseGroup)) && (key.HasResourceGovernor || g.Value is not ("workload_group" or "resource_pool"))).ToDictionary(g => (object)g.Value, g => g.Text)
        }))
        : report.Pickers ?? [];

    public override void AddParameters(List<SqlParameter> parameters, ReportRequest request, ReportScope scope)
    {
        if (IsDatabase(scope))
        {
            parameters.RemoveAll(p => p.ParameterName == "@DatabaseName");
            parameters.Add(new SqlParameter("@DatabaseName", SqlDbType.NVarChar, 128) { Value = scope.InstanceDatabaseName });
        }
        if (!isSummary) return;
        var group = GroupOf(request, scope).Value;
        parameters.Add(new SqlParameter(GroupBy, SqlDbType.VarChar, 50) { Value = group.StartsWith(TimeGroup, StringComparison.Ordinal) ? string.Create(CultureInfo.InvariantCulture, $"{group}.{scope.UtcOffsetMinutes}") : group });
    }

    public override void Describe(ReportRequest request, ReportScope scope, ReportResultLayout layout)
    {
        if (!isSummary) return;
        var group = GroupOf(request, scope);
        var column = layout.Columns["Grp"];
        column.Alias = group.Text;
        column.FormatString = group.Value == "session_id" ? "0" : null;
        column.ConvertToLocalTimeZone = false; // It is already: the offset was given to the procedure
    }

    public override string? Note(ReportRequest request, ReportScope scope, int rows)
    {
        if (request.Filters != null || ReportParameters.Value(request, request.Parameter("@Top")!, scope).Value is not { } top || Convert.ToInt32(top, CultureInfo.InvariantCulture) != rows) return null;
        return isSummary ? $"These are the top {rows:N0}.  There can be more: use Top to see them." : $"These are the {rows:N0} that took longest.  There can be more: use Top, under Parameters, to see them.";
    }

    /// <summary>What a column of the summary opens</summary>
    internal static ReportRequest? Open(ReportRun run, string column, DataRow row)
    {
        var (request, scope) = (run.Request, run.Scope);
        var group = GroupOf(request, scope);
        var value = row["Grp"];
        var narrowed = Narrow(request, scope, group, value);
        if (column == "Grp")
        {
            if (value is DBNull) return null;
            var groups = NextGroups.Skip(IsDatabase(scope) ? 2 : scope.Instances.Count == 1 ? 1 : 0); // There is only one instance, or database
            if (groups.FirstOrDefault(g => IsOpen(narrowed, g)) is { } next) return narrowed.With(GroupBy, next);
        }

        var detail = new ReportRequest(Detail) { Title = narrowed.Title };
        detail = narrowed.Values.Where(v => v.Key != "@Top" && detail.Parameter(v.Key) != null).Aggregate(detail, (r, v) => r.With(v.Key, v.Value));
        if (value is DBNull && group.Column != null)
        {
            // The procedure can't be asked for the ones without a value
            detail = detail.With("@Top", ReportRunner.MaxRows + 1) with { Filters = new Dictionary<int, string> { [0] = $"[{group.Column}] IS NULL" } };
        }
        if (column == "FailedCount") detail = detail.With("@ResultFailed", true) with { Title = detail.Title + " | Failed" };
        if (Durations.FirstOrDefault(d => d.Column == column) is not { Column: not null } duration) return detail;
        var measure = string.Equals(request.Values.GetValueOrDefault(Metric) as string, "cpu_time", StringComparison.OrdinalIgnoreCase) ? "CPU" : "Duration";
        // Within the range that was asked for, if one was
        var from = Math.Max(duration.From * 1000L, detail.Values.GetValueOrDefault($"@{measure}FromMs") as long? ?? 0);
        if (from > 0) detail = detail.With($"@{measure}FromMs", from);
        if (duration.To is { } to) detail = detail.With($"@{measure}ToMs", Math.Min(to * 1000L, detail.Values.GetValueOrDefault($"@{measure}ToMs") as long? ?? long.MaxValue));
        return detail with { Title = $"{detail.Title} | {(measure == "CPU" ? "CPU " : null)}{column}" };

        static bool IsOpen(ReportRequest request, string group) => request.Values.GetValueOrDefault(Groups.First(g => g.Value == group).Parameter!) is null or DBNull;
    }

    /// <summary>The same for one of what it is grouped by</summary>
    private static ReportRequest Narrow(ReportRequest request, ReportScope scope, Group group, object value)
    {
        var text = value is DateTime date ? date.ToString("g", CultureInfo.CurrentCulture) : Convert.ToString(value, CultureInfo.InvariantCulture)!;
        var title = text.Length switch { 0 => $"(No {group.Text})", > 60 => text[..60] + "…", _ => text };
        request = request with { Title = $"{request.Name}{(request.Title == null ? ": " : " | ")}{title}" };
        if (value is DBNull) return request;
        if (group.Parameter != null) return request.With(group.Parameter, text);

        var from = ((DateTime)value).AddMinutes(-scope.UtcOffsetMinutes);
        var to = from.AddMinutes(int.Parse(group.Value.AsSpan(TimeGroup.Length), CultureInfo.InvariantCulture));
        var (first, last) = (request.Values.GetValueOrDefault("@FromDate") as DateTime? ?? scope.FromUtc, request.Values.GetValueOrDefault("@ToDate") as DateTime? ?? scope.ToUtc);
        return request.With("@FromDate", from > first ? from : first).With("@ToDate", to < last ? to : last);
    }
}

/// <summary>From a group of slow queries to what is in it, or from a count to the queries</summary>
public sealed class SlowQueriesLink : LinkColumnInfo;

/// <summary>Opens what the session was seen running while the query ran</summary>
public sealed class SlowQuerySessionLink : LinkColumnInfo
{
    public static readonly string[] Columns = ["InstanceID", "session_id", "start_time", "timestamp"];
}
