using DBADash;
using DBADash.Messaging;
using DBADash.Reports;
using DBADashGUI;
using DBADashGUI.CustomReports;
using DBADashWeb.Data;
using DBADashWeb.Tree;
using System.Data;
using System.Globalization;
using static DBADash.Messaging.QueryStoreTopQueriesMessage;

namespace DBADashWeb.Reports;

/// <summary>
/// The Query Store tabs of the Windows app.  They are read from the instance when they are shown, not from
/// the repository.
/// </summary>
public static class QueryStoreReports
{
    public const string TopQueriesTab = "Top Queries (Query Store)", ForcedPlansTab = "Forced Plans (Query Store)";

    internal const string Database = "@DatabaseName", GroupBy = "@GroupBy", SortBy = "@SortBy", Top = "@Top", QueryID = "@QueryID", PlanID = "@PlanID", QueryHash = "@QueryHash", PlanHash = "@QueryPlanHash",
        ObjectName = "@ObjectName", ParallelOnly = "@ParallelPlansOnly", Waits = "@IncludeWaits", MinimumPlans = "@MinimumPlanCount";

    private const int DefaultTop = 25, MaxTop = 1000, TimeoutSeconds = 120;

    /// <summary>All that the query on the instance can be asked for, except by time: that is for a chart in the Windows app</summary>
    private static readonly Dictionary<object, string> Groups = new()
    {
        [nameof(QueryStoreGroupByEnum.query_id)] = "Query", [nameof(QueryStoreGroupByEnum.plan_id)] = "Plan", [nameof(QueryStoreGroupByEnum.query_hash)] = "Query Hash", [nameof(QueryStoreGroupByEnum.query_plan_hash)] = "Plan Hash", [nameof(QueryStoreGroupByEnum.object_id)] = "Object"
    };

    private static readonly Dictionary<object, string> Sorts = new()
    {
        ["total_cpu_time_ms"] = "Total CPU", ["avg_cpu_time_ms"] = "Avg CPU", ["total_duration_ms"] = "Total Duration", ["avg_duration_ms"] = "Avg Duration", ["count_executions"] = "Execution Count", ["max_memory_grant_kb"] = "Max Memory Grant",
        ["total_physical_io_reads_kb"] = "Total Physical Reads", ["avg_physical_io_reads_kb"] = "Avg Physical Reads"
    };

    /// <summary>Whether an instance can have Query Store</summary>
    public static bool IsFor(InstanceRow instance) => instance.IsAzure || instance.MajorVersion >= 13;

    private static bool HasWaits(InstanceRow instance) => instance.IsAzure || instance.MajorVersion >= 14;

    private static readonly CellHighlightingRule OK = Rule(CellHighlightingRule.ConditionTypes.Equals, "0", DBADashStatus.DBADashStatusEnum.OK), Otherwise = Rule(CellHighlightingRule.ConditionTypes.All, null, DBADashStatus.DBADashStatusEnum.Warning);

    public static readonly WebReport TopQueries = new()
    {
        ReportName = TopQueriesTab, ProcedureName = "Query Store Top Queries", QualifiedProcedureName = string.Empty, SchemaName = string.Empty,
        Description = "The queries that used the most in the dates chosen, read from Query Store on the instance",
        Params = TabReports.Parameters($"{Database} NVARCHAR,{ObjectName} NVARCHAR,{QueryID} BIGINT,{PlanID} BIGINT,{QueryHash} BINARY,{PlanHash} BINARY,{ParallelOnly} BIT,{Waits} BIT,{MinimumPlans} INT,{GroupBy} VARCHAR,{SortBy} VARCHAR,{Top} INT"),
        Pickers =
        [
            new Picker { ParameterName = GroupBy, Name = "Group by", MenuBar = true, DefaultValue = nameof(QueryStoreGroupByEnum.query_id), PickerItems = Groups },
            new Picker { ParameterName = SortBy, Name = "Sort by", MenuBar = true, DefaultValue = "total_cpu_time_ms", PickerItems = Sorts },
            new Picker { ParameterName = Top, Name = "Top", MenuBar = true, DefaultValue = "25", PickerItems = new[] { "10", "25", "50", "100", "200", "500", "1000" }.ToDictionary(t => (object)t, t => t) }
        ],
        RunsWhenAsked = true,
        Read = ReadTopQueriesAsync,
        Behaviour = new QueryStoreBehaviour(),
        CustomReportResults = TabReports.Results("Top Queries",
            Column("DB"), Column("query_id", "Query ID", new QueryStoreLink { Parameter = QueryID }, "0"), Column("query_parameterization_type_desc", "Parameterization Type"), TabReports.Hidden("object_id"), Column("plan_id", "Plan ID", new QueryStorePlanLink(), "0"), ForceLink(),
            Column("query_hash", "Query Hash", new QueryStoreLink { Parameter = QueryHash }), Column("query_plan_hash", "Plan Hash", new QueryStoreLink { Parameter = PlanHash }), Column("object_name", "Object Name", new QueryStoreLink { Parameter = ObjectName }),
            Column("query_sql_text", "Text", new TextLinkColumnInfo { TargetColumn = "query_sql_text" }),
            Column("total_cpu_time_ms", "Total CPU (ms)", format: "N0"), Column("avg_cpu_time_ms", "Avg CPU (ms)", format: "N1"), Column("max_cpu_time_ms", "Max CPU (ms)", format: "N1"),
            Column("total_duration_ms", "Total Duration (ms)", format: "N0"), Column("avg_duration_ms", "Avg Duration (ms)", format: "N1"), Column("max_duration_ms", "Max Duration (ms)", format: "N1"), Column("count_executions", "Execs", format: "N0"),
            Highlighted("abort_count", "Abort", OK, Otherwise), Highlighted("exception_count", "Fail", OK, Otherwise), Column("executions_per_min", "Execs/min", format: "N2"),
            Column("avg_memory_grant_kb", "Avg Memory Grant KB", format: "N0"), Column("max_memory_grant_kb", "Max Memory Grant KB", format: "N0"), Column("total_physical_io_reads_kb", "Total Physical Reads KB", format: "N0"), Column("avg_physical_io_reads_kb", "Avg Physical Reads KB", format: "N0"),
            Column("avg_rowcount", "Avg Rows", format: "N0"), Column("max_rowcount", "Max Rows", format: "N0"), Column("max_dop", "Max DOP"), Column("avg_tempdb_space_used_kb", "Avg TempDB KB", format: "N0"), Column("max_tempdb_space_used_kb", "Max TempDB KB", format: "N0"),
            Column("num_plans", "Plan Count", format: "N0"), Column("num_queries", "Query Count", format: "N0"), Column("top_waits", "Top Waits"), Forcing(), FailureCount(), FailureReason(), Column("is_parallel_plan", "Parallel"),
            TabReports.Hidden("interval_start"), TabReports.Hidden("interval_end"),
            Column("has_regressed_plan", "Has Regressed Plan"), Column("has_recommended_plan", "Has Recommended Plan"), Column("is_regressed_plan", "Is Regressed Plan"), Column("is_recommended_plan", "Is Recommended Plan"))
    };

    public static readonly WebReport ForcedPlans = new()
    {
        ReportName = ForcedPlansTab, ProcedureName = "Query Store Forced Plans", QualifiedProcedureName = string.Empty, SchemaName = string.Empty,
        Description = "The plans that are forced, read from Query Store on the instance",
        Params = new Params { ParamList = [] },
        Read = (messenger, _, scope, token) => messenger.ReadTableAsync(scope.InstanceID!.Value, scope.InstanceDatabaseName, target => new QueryStoreForcedPlansMessage { ConnectionID = target.ConnectionID, DatabaseName = target.DatabaseName, Lifetime = TimeoutSeconds }, token),
        CustomReportResults = TabReports.Results("Forced Plans",
            Column("DB"), Column("query_id", "Query ID", new QueryStoreLink { Parameter = QueryID }, "0"), TabReports.Hidden("object_id"), Column("plan_id", "Plan ID", new QueryStorePlanLink(), "0"), ForceLink(),
            Column("query_hash", "Query Hash", new QueryStoreLink { Parameter = QueryHash }), Column("query_plan_hash", "Plan Hash", new QueryStoreLink { Parameter = PlanHash }), Column("object_name", "Object Name", new QueryStoreLink { Parameter = ObjectName }),
            Column("query_sql_text", "Text", new TextLinkColumnInfo { TargetColumn = "query_sql_text" }), Column("total_cpu_time_ms", "Total CPU (ms)"), Forcing(), FailureCount(), FailureReason(), Column("is_parallel_plan", "Parallel"),
            Column("last_execution_time_plan", "Last Execution Time (Plan)"), Column("last_execution_time_query", "Last Execution Time (Query)"), Column("last_compile_start_time", "Last Compile Time"), Column("num_plans", "Plan Count"), TabReports.Hidden("query_parameterization_type_desc"))
    };

    private static (string, ColumnMetadata) Column(string name, string? alias = null, LinkColumnInfo? link = null, string? format = null)
    {
        var column = TabReports.Column(name, alias, link, format);
        column.Item2.RequiresDataColumn = true;
        return column;
    }

    private static (string, ColumnMetadata) Highlighted(string name, string alias, params CellHighlightingRule[] rules) => (name, new ColumnMetadata { Alias = alias, FormatString = "N0", RequiresDataColumn = true, Highlighting = new CellHighlightingRuleSet(name) { Rules = [.. rules] } });

    private static CellHighlightingRule Rule(CellHighlightingRule.ConditionTypes type, string? value, DBADashStatus.DBADashStatusEnum status) => new() { ConditionType = type, Value1 = value, Status = status };

    private static (string, ColumnMetadata) ForceLink() => TabReports.Column("ForceUnforce", "Force/Unforce", new ForcePlanLink());
    private static (string, ColumnMetadata) Forcing() => Highlighted("plan_forcing_type_desc", "Plan Forcing", Rule(CellHighlightingRule.ConditionTypes.Equals, "NONE", DBADashStatus.DBADashStatusEnum.NA), Rule(CellHighlightingRule.ConditionTypes.Equals, "MANUAL", DBADashStatus.DBADashStatusEnum.Information), Rule(CellHighlightingRule.ConditionTypes.Equals, "AUTO", DBADashStatus.DBADashStatusEnum.Information));
    private static (string, ColumnMetadata) FailureCount() => Highlighted("force_failure_count", "Force Failure Count", OK, Otherwise);
    private static (string, ColumnMetadata) FailureReason() => Highlighted("last_force_failure_reason_desc", "Last Forced Failure", Rule(CellHighlightingRule.ConditionTypes.Equals, "NONE", DBADashStatus.DBADashStatusEnum.OK), Otherwise);

    private static async Task<DataTable> ReadTopQueriesAsync(InstanceMessenger messenger, ReportRequest request, ReportScope scope, CancellationToken token)
    {
        object? Value(string name) => request.Values.GetValueOrDefault(name) is { } value and not DBNull ? value : null;
        T? Number<T>(string name) where T : struct => Value(name) is { } value ? (T)Convert.ChangeType(value, typeof(T), CultureInfo.InvariantCulture) : null;
        byte[]? Hash(string name) => Value(name) is not { } value ? null : ReportParameters.Bytes(value) is { Length: 8 } hash ? hash : throw new ReportException("A hash is 0x and 16 more characters.");

        var group = Value(GroupBy) as string is { } chosen && Groups.ContainsKey(chosen) ? Enum.Parse<QueryStoreGroupByEnum>(chosen) : QueryStoreGroupByEnum.query_id;
        var sort = Value(SortBy) as string is { } column && Sorts.ContainsKey(column) ? column : "total_cpu_time_ms";
        var (queryHash, planHash) = (Hash(QueryHash), Hash(PlanHash));
        var table = await messenger.ReadTableAsync(scope.InstanceID!.Value, scope.InstanceDatabaseName ?? Value(Database) as string, target => new QueryStoreTopQueriesMessage
        {
            ConnectionID = target.ConnectionID, DatabaseName = target.DatabaseName, Lifetime = TimeoutSeconds,
            From = new DateTimeOffset(DateTime.SpecifyKind(scope.FromUtc, DateTimeKind.Utc)), To = new DateTimeOffset(DateTime.SpecifyKind(scope.ToUtc, DateTimeKind.Utc)),
            GroupBy = group, SortColumn = sort, Top = Math.Clamp(Number<int>(Top) ?? DefaultTop, 1, MaxTop),
            ObjectName = Value(ObjectName) as string, QueryID = Number<long>(QueryID), PlanID = Number<long>(PlanID), QueryHash = queryHash, QueryPlanHash = planHash,
            ParallelPlans = Value(ParallelOnly) is true, IncludeWaits = HasWaits(scope.Instances[0]) && Value(Waits) is not false, MinimumPlanCount = group == QueryStoreGroupByEnum.plan_id ? 1 : Math.Max(1, Number<int>(MinimumPlans) ?? 1)
        }, token);
        if (!table.Columns.Contains(sort)) return table;
        // Each database's are in order, but not all of them together
        table.DefaultView.Sort = sort + " DESC";
        return table.DefaultView.ToTable();
    }

    /// <summary>The same dates and measures, for what a cell has in it</summary>
    internal static ReportRequest? Open(ReportRun run, string parameter, DataRow row, object? value)
    {
        if (value is null or "" || row["DB"] is not string { Length: > 0 } database) return null;
        var request = new ReportRequest(TopQueries) { IsAsked = true, Title = $"{TopQueriesTab}: {(run.Scope.DatabaseID == null ? database + " | " : null)}{value}" }.With(Database, database).With(parameter, parameter is QueryHash or PlanHash ? ReportParameters.Bytes(value) : value);
        // A query's plans, or the queries that have what they were narrowed to
        if (parameter == QueryID) request = request.With(GroupBy, nameof(QueryStoreGroupByEnum.plan_id));
        return run.Request.Report != TopQueries ? request : new[] { SortBy, Waits, ParallelOnly }.Where(run.Request.Values.ContainsKey).Aggregate(request, (r, name) => r.With(name, run.Request.Values[name]));
    }

    private sealed class QueryStoreBehaviour : ReportBehaviour
    {
        public override bool Offers(ReportRequest request, ReportScope scope, string parameter) => parameter switch
        {
            Database => scope.DatabaseID == null, // Any of the instance's
            Waits => HasWaits(scope.Instances[0]),
            MinimumPlans => request.Values.GetValueOrDefault(GroupBy) as string != nameof(QueryStoreGroupByEnum.plan_id),
            _ => true
        };

        /// <summary>One query's plans are what its ID opens</summary>
        public override bool HasLink(ReportRequest request, string column) => column != "query_id" || request.Values.GetValueOrDefault(QueryID) is null or DBNull;
    }
}

/// <summary>Opens the top queries for what is in the column: a query's plans, or the queries with the same hash or object</summary>
public sealed class QueryStoreLink : LinkColumnInfo
{
    public required string Parameter { get; init; }
}

/// <summary>Opens a plan in Query Store, from the instance</summary>
public sealed class QueryStorePlanLink : LinkColumnInfo;
