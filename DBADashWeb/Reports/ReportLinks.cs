using DBADash.PerformanceInsights;
using DBADash.Reports;
using DBADashGUI;
using DBADashGUI.CustomReports;
using DBADashWeb.Data;
using DBADashWeb.Tree;
using System.Data;
using System.Globalization;
using System.Text.RegularExpressions;

namespace DBADashWeb.Reports;

/// <summary>Where a link in a report goes</summary>
public abstract record LinkTarget
{
    public sealed record Url(string Address) : LinkTarget;
    public sealed record Text(string Title, string Value) : LinkTarget;
    public sealed record Report(ReportRequest Request) : LinkTarget;

    /// <param name="Instance">An instance's ID, or one of its names</param>
    /// <param name="Tab">Null for the same tab</param>
    public sealed record Node(object Instance, string? Database, string? Tab) : LinkTarget;

    public sealed record Message(string Value) : LinkTarget;

    /// <summary>Somewhere that takes the repository to find</summary>
    public sealed record Lookup(Func<Repository, CancellationToken, Task<LinkTarget?>> Find) : LinkTarget;

    /// <param name="Load">Gets the plan, or null if there isn't one</param>
    /// <param name="Missing">What to say then</param>
    /// <param name="Tab">What to open it on</param>
    /// <param name="Instance">Where its tables are, or null if that isn't known</param>
    /// <param name="IsLive">Whether it is of a query that could still be running, so there can be more to see by loading it again</param>
    public sealed record Plan(string Title, Func<PlanSource, CancellationToken, Task<string?>> Load, string Missing, string? Tab = null, InstanceRow? Instance = null, bool IsLive = false) : LinkTarget;

    /// <summary>Runs collections on an instance</summary>
    public sealed record Collect(int InstanceID, IReadOnlyList<string> Collections) : LinkTarget;

    /// <summary>Changes something on an instance, if the person confirms it</summary>
    public sealed record Change(InstanceChange What) : LinkTarget;

    /// <param name="Load">Gets the graph, or null if there isn't one</param>
    /// <param name="Missing">What to say then</param>
    public sealed record Deadlock(string Title, Func<Repository, CancellationToken, Task<string?>> Load, string Missing) : LinkTarget;
}

/// <summary>Where plans come from</summary>
public sealed record PlanSource(Repository Repository, InstanceMessenger Messenger);

/// <summary>Follows the links of a report's columns.</summary>
public static partial class ReportLinks
{
    /// <summary>Is it a link the web app can follow?  The others are left as text.</summary>
    public static bool CanOpen(LinkColumnInfo link, DataTable table, ReportCatalogue catalogue) => link switch
    {
        UrlLinkColumnInfo url => table.Columns.Contains(url.TargetColumn ?? string.Empty),
        TextLinkColumnInfo text => table.Columns.Contains(text.TargetColumn ?? string.Empty),
        NavigateTreeLinkColumnInfo tree => table.Columns.Contains(tree.InstanceColumn ?? string.Empty) && TabNames.ContainsKey(tree.Tab),
        InstanceLink instance => table.Columns.Contains(instance.InstanceColumn),
        SlowQueriesLink => table.Columns.Contains("Grp"),
        SlowQuerySessionLink => SlowQuerySessionLink.Columns.All(table.Columns.Contains),
        SupportLink support => table.Columns.Contains(support.Column),
        RunningQueriesLinkColumnInfo queries => table.Columns.Contains(queries.SnapshotDateColumn) && table.Columns.Contains(queries.InstanceColumn),
        RunningQueriesSessionDetailLinkColumnInfo session => table.Columns.Contains(session.SnapshotDateColumn) && table.Columns.Contains(session.InstanceColumn) && table.Columns.Contains(session.SessionIdColumn),
        QueryPlanLinkColumnInfo plan => table.Columns.Contains(plan.TargetColumn ?? string.Empty),
        DeadlockGraphLinkColumnInfo graph => table.Columns.Contains(graph.TargetColumn ?? string.Empty),
        DeadlockGraphLookupLinkColumnInfo lookup => table.Columns.Contains(lookup.InstanceIDColumn) && table.Columns.Contains(lookup.EventTimeColumn) && table.Columns.Contains(lookup.DeadlockHashColumn),
        QueryStatsPlanLinkColumnInfo stats => table.Columns.Contains(stats.StatementIDColumn) && table.Columns.Contains(stats.PlanHashColumn),
        RunningQueryPlanLink => RunningQueryPlanLink.Columns.All(table.Columns.Contains),
        InstanceActionLink action => action.Columns.All(table.Columns.Contains),
        QueryStoreLink => table.Columns.Contains("DB"),
        QueryStorePlanLink => table.Columns.Contains("DB") && table.Columns.Contains("plan_id"),
        BlockingLink => BlockingLink.Columns.All(table.Columns.Contains),
        ObjectChartLink => table.Columns.Contains("ObjectID") && table.Columns.Contains("InstanceID"),
        ObjectPointLink => table.Columns.Contains("ObjectID") && table.Columns.Contains("object_name"),
        WaitChartLink or WaitHelpLink => table.Columns.Contains("WaitType"),
        WaitPointLink => table.Columns.Contains("WaitType") && table.Columns.Contains("IsCriticalWait"),
        ObjectQueryStatsLink => table.Columns.Contains("ObjectID") && catalogue.CanSee(QueryStatsReport.Instance),
        ObjectExecutionLinkColumnInfo execution => table.Columns.Contains(execution.TargetColumn ?? string.Empty),
        BaseDrillDownLinkColumnInfo drillDown => Find(drillDown, null, catalogue) != null,
        _ => false
    };

    /// <summary>What clicking a point of a chart opens, and which rows of its data it is for.  Null if the points aren't links</summary>
    public static (LinkColumnInfo Link, Func<DataRow, bool> IsFor)? ForPoints(ReportChart chart, ReportRun run, ReportCatalogue catalogue)
    {
        LinkColumnInfo? link;
        CustomReportChart? definition = null;
        if (run.Request.Report is WebReport { PointLinks: { Count: > 0 } points })
        {
            var data = (chart.Overlays ?? []).Select(o => o.Table).Prepend(chart.Table).ToList();
            link = points.FirstOrDefault(p => data.Any(d => CanOpen(p, d, catalogue)));
        }
        else
        {
            // The layout has only the charts with a configuration
            definition = chart.LayoutIndex is { } index ? run.Request.Report.Charts?.Where(c => c.Config != null).ElementAtOrDefault(index) : null;
            link = definition?.DrillDown;
        }
        if (link == null) return null;
        var tables = new Dictionary<DataTable, bool>();
        return (link, row =>
        {
            if (!tables.TryGetValue(row.Table, out var canOpen))
            {
                // A report's drill-down is of the chart's own rows, not of what is drawn over them
                tables[row.Table] = canOpen = (definition == null || row.Table == chart.Table) && CanOpen(link, row.Table, catalogue);
            }
            // {Other} isn't an object, or a wait
            return canOpen && definition?.IsExcludedFromDrillDown(row) != true && (link is not ObjectPointLink || row["ObjectID"] is long and > 0) && (link is not WaitPointLink || WaitsReport.ForPoint(run, row) != null);
        });
    }

    public static LinkTarget? Open(LinkColumnInfo link, string column, DataRow row, ReportRun run, ReportCatalogue catalogue)
    {
        var values = new DataRowDrillDownSource(row);
        InstanceRow? Instance() => (Value("InstanceID") as int? ?? run.Scope.InstanceID) is { } id ? run.Scope.Find(id) : null;
        object? Value(string? name) => name != null && values.TryGetValue(name, out var value, out _) ? value : null;
        switch (link)
        {
            case UrlLinkColumnInfo url:
                return WebAddress(Value(url.TargetColumn) as string) is { } address ? new LinkTarget.Url(address) : null;
            case SupportLink support:
                return Value(support.Column) is string article && ArticleNumber().Match(article) is { Success: true } match ? new LinkTarget.Url("https://support.microsoft.com/help/" + match.Groups[1].Value) : null;
            case TextLinkColumnInfo text:
                return Value(text.TargetColumn)?.ToString() is { Length: > 0 } content ? new LinkTarget.Text(column, content) : null;
            case NavigateTreeLinkColumnInfo tree:
                return Value(tree.InstanceColumn) is { } treeInstance ? new LinkTarget.Node(treeInstance, Value(tree.DatabaseColumn) as string, TabNames[tree.Tab]) : null;
            case SlowQueriesLink:
                return SlowQueriesReport.Open(run, column, row) is { } slow ? new LinkTarget.Report(slow) : null;
            case SlowQuerySessionLink when Value("InstanceID") is int ranOn && Value("session_id") is { } ranAs && Value("start_time") is DateTime started && Value("timestamp") is DateTime finished:
                return new LinkTarget.Report(TabReports.RunningQueries(ranOn, ToUtc(started, "start_time", row, run), ToUtc(finished, "timestamp", row, run), Convert.ToInt32(ranAs, CultureInfo.InvariantCulture)));
            case InstanceLink instance:
                return Value(instance.InstanceColumn) is { } id ? new LinkTarget.Node(id, null, instance.Tab) : null;
            case RunningQueriesLinkColumnInfo queries when Value(queries.SnapshotDateColumn) is DateTime snapshot && Value(queries.InstanceColumn) is int instanceID:
                return new LinkTarget.Report(TabReports.RunningQueries(instanceID, ToUtc(snapshot, queries.SnapshotDateColumn, row, run), null));
            case RunningQueriesSessionDetailLinkColumnInfo session when Value(session.SnapshotDateColumn) is DateTime snapshot && Value(session.InstanceColumn) is int instanceID && Value(session.SessionIdColumn) is { } sessionID:
                return new LinkTarget.Report(TabReports.RunningQueries(instanceID, ToUtc(snapshot, session.SnapshotDateColumn, row, run), Convert.ToInt32(sessionID, CultureInfo.InvariantCulture)));
            case QueryPlanLinkColumnInfo plan:
                return Value(plan.TargetColumn) is string { Length: > 0 } planXml ? new LinkTarget.Plan("Query Plan", (_, _) => Task.FromResult<string?>(planXml), string.Empty, Instance: Instance()) : null;
            case DeadlockGraphLinkColumnInfo graph:
                return Value(graph.TargetColumn) is string { Length: > 0 } graphXml ? new LinkTarget.Deadlock("Deadlock", (_, _) => Task.FromResult<string?>(graphXml), string.Empty) : null;
            case DeadlockGraphLookupLinkColumnInfo lookup when Value(lookup.InstanceIDColumn) is int instanceID && Value(lookup.EventTimeColumn) is DateTime eventTime && Value(lookup.DeadlockHashColumn) is byte[] hash:
                var eventTimeUtc = ToUtc(eventTime, lookup.EventTimeColumn, row, run);
                return new LinkTarget.Deadlock(string.Create(CultureInfo.InvariantCulture, $"Deadlock {eventTime:yyyy-MM-dd HH:mm:ss}"), (repository, token) => repository.GetDeadlockGraphAsync(instanceID, eventTimeUtc, hash, token),
                    "The graph isn't available for this deadlock.  It has been removed since, or the collection isn't set to keep graphs.");
            case QueryStatsPlanLinkColumnInfo stats:
                if (Value(stats.StatementIDColumn) is not { } statement || ReportParameters.Bytes(Value(stats.PlanHashColumn)) is not { } planHash) return stats.NoPlanMessage == null ? null : new LinkTarget.Message(stats.NoPlanMessage);
                var statementID = Convert.ToInt64(statement, CultureInfo.InvariantCulture);
                return new LinkTarget.Plan(string.Equals(Value(column) as string, "Example", StringComparison.Ordinal) ? "Query Plan (example)" : "Query Plan", (from, token) => from.Repository.GetQueryStatsPlanAsync(statementID, planHash, token),
                    "This plan wasn't captured with the statistics.  The Windows app can get it from the instance, if it is still in the plan cache.", stats.OpenMissingIndexes ? Viewers.PlanView.MissingIndexesTab : null, Instance());
            case RunningQueryPlanLink when Value("has_plan") is true && Value("InstanceID") is int instanceID && Value("SnapshotDateUTC") is DateTime snapshot && ReportParameters.Bytes(Value("plan_handle")) is { } handle && ReportParameters.Bytes(Value("query_plan_hash")) is { } hash && Value("statement_start_offset") is int start && Value("statement_end_offset") is int end:
                var query = new RunningQueryPlan(instanceID, ToUtc(snapshot, "SnapshotDateUTC", row, run), handle, hash, start, end);
                return new LinkTarget.Plan($"Query Plan - session {Value("session_id")}", (from, token) => from.Repository.GetRunningQueryPlanAsync(query, token), "This plan is no longer available.", Instance: Instance());
            case LivePlanLink when Value("InstanceID") is int instanceID && Value("session_id") is { } running && Value("start_time_utc") is DateTime startedAt:
                var (session_id, startedUtc) = (Convert.ToInt32(running, CultureInfo.InvariantCulture), ToUtc(startedAt, "start_time_utc", row, run));
                return new LinkTarget.Plan($"Live Query Plan - session {session_id}", (from, token) => from.Messenger.GetLivePlanAsync(instanceID, session_id, startedUtc, token), "The live query plan was not found.  The query may have completed.", Instance: Instance(), IsLive: true);
            case CollectLink when Value("InstanceID") is int collectOn && Value("Reference") is string collection:
                return new LinkTarget.Collect(collectOn, [collection]);
            case ChangeLink change:
                return Instance() is { } changed ? new LinkTarget.Change(change.Create(row, changed, name => Value(name) is DateTime date ? ToUtc(date, name, row, run) : null)) : null;
            case QueryStoreLink store:
                return QueryStoreReports.Open(run, store.Parameter, row, Value(column)) is { } narrowed ? new LinkTarget.Report(narrowed) : null;
            case QueryStorePlanLink when run.Scope.InstanceID is { } storeOn && Value("plan_id") is long planID && Value("DB") is string storeOf:
                return new LinkTarget.Plan($"Query Plan - plan {planID}", (from, token) => from.Messenger.GetQueryStorePlanAsync(storeOn, storeOf, planID, token), "This plan isn't in Query Store any more.", Instance: Instance());
            case BlockingLink when run.Scope.InstanceID is { } blockedInstance && Value("Time") is DateTime time:
                if (Value("Deadlocks") == null) return new LinkTarget.Report(TabReports.RunningQueries(blockedInstance, ToUtc(time, "Time", row, run), null));
                if (!catalogue.CanSee(DeadlocksReport.Instance)) return null;
                if (Value("FromDate") is not DateTime first || Value("ToDate") is not DateTime last) return new LinkTarget.Message("These deadlocks were counted from a performance counter.  To see what they were, enable the Deadlocks collection for the instance in the service config tool.");
                var deadlocks = new ReportRequest(DeadlocksReport.Instance).With("@FromDate", ToUtc(first, "FromDate", row, run)).With("@ToDate", ToUtc(last, "ToDate", row, run));
                // As the chart counts only those of the database
                return new LinkTarget.Report(run.Scope.InstanceDatabaseName is { } database ? deadlocks.With("@DatabaseName", database) : deadlocks);
            case ObjectChartLink:
                return ObjectExecutionReport.ForRow(run, row) is { } withChart ? new LinkTarget.Report(withChart) : null;
            case ObjectPointLink when Value("ObjectID") is long pointObject:
                return new LinkTarget.Report(ObjectExecutionReport.ForObject(pointObject, Value("object_name") as string ?? string.Empty));
            case WaitChartLink:
                return new LinkTarget.Report(WaitsReport.ForRow(run, row));
            case WaitPointLink:
                return WaitsReport.ForPoint(run, row) is { } withWait ? new LinkTarget.Report(withWait) : null;
            case WaitHelpLink:
                return Viewers.PlanView.WaitHelp(Value("WaitType") as string) is { } help ? new LinkTarget.Url(help) : null;
            case ObjectQueryStatsLink when Value("ObjectID") is long statementsOf:
                return new LinkTarget.Lookup((repository, token) => ObjectExecutionReport.QueryStatsAsync(repository, statementsOf, token));
            case ObjectExecutionLinkColumnInfo execution when Value(execution.TargetColumn) is string objectName && (Value(execution.InstanceIDColumn) as int? ?? run.Scope.InstanceID) is { } objectInstance:
                return ObjectExecutionReport.ForName(objectInstance, Value(execution.DatabaseNameColumn) as string, objectName) is { } named ? new LinkTarget.Report(named) : null;
            case BaseDrillDownLinkColumnInfo drillDown:
                return DrillDown(drillDown, values, row, run, catalogue);
            default:
                return null;
        }
    }

    /// <summary>What a link in one of a report's cards opens.  Null for one that is for the page: different dates</summary>
    public static LinkTarget? Open(InsightLink link, ReportRun run)
    {
        if (link.Tooltip != null) return new LinkTarget.Message(link.Tooltip);
        if (link.SessionID is { } session)
        {
            return run.Request.Values.GetValueOrDefault("@InstanceID") is int instance && run.Request.Values.GetValueOrDefault("@SnapshotDate") is DateTime snapshot ? new LinkTarget.Report(TabReports.RunningQueries(instance, snapshot, session)) : null;
        }
        if (link.Filter != null) return new LinkTarget.Report(run.Request with { Filters = new Dictionary<int, string> { [0] = link.Filter }, Title = $"Running Queries: {link.FilterDescription}" });
        return Enum.TryParse<Tabs>(link.Tab, out var tab) && TabNames.TryGetValue(tab, out var name) && run.Scope.InstanceID is { } of ? new LinkTarget.Node(of, null, name) : null;
    }

    /// <summary>The address if it is one of a web page.  Reports can be given any text for one, and a script would run as the person who clicks it.</summary>
    public static string? WebAddress(string? text) =>
        Uri.TryCreate(text?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri.AbsoluteUri : null;

    private static CustomReport? Find(BaseDrillDownLinkColumnInfo link, CustomReport? from, ReportCatalogue catalogue) => link switch
    {
        SystemDrillDownLinkColumnInfo { ReportFactory: { } create } => create(),
        TableIndexesLinkColumnInfo => TableIndexesReport.Instance,
        DrillDownLinkColumnInfo named => from != null && string.Equals(from.ProcedureName, named.ReportProcedureName, StringComparison.OrdinalIgnoreCase) ? from : catalogue.FindReport(named.ReportProcedureName),
        _ => null
    } is { } report && catalogue.CanSee(report) ? report : null;

    private static LinkTarget? DrillDown(BaseDrillDownLinkColumnInfo link, DataRowDrillDownSource values, DataRow row, ReportRun run, ReportCatalogue catalogue)
    {
        if (link.RequiredColumns?.Any(c => !values.TryGetValue(c, out _, out _)) == true) return new LinkTarget.Message(link.RequiredColumnsMessage ?? "This row has nothing to open.");
        if (Find(link, run.Request.Report, catalogue) is not { } report) return null;
        var request = new ReportRequest(report) { Filters = link.GridFilterFactory?.Invoke(values) ?? link.GridFilters };
        // In the Windows app's order, so a value from the row wins
        if (link.CarryUserParameters)
        {
            foreach (var (name, value) in run.Request.Values)
            {
                var isDate = name.ToUpperInvariant() is "@FROMDATE" or "@TODATE";
                if (CustomReport.SystemParamNames.Contains(name.ToUpperInvariant()) && !(isDate && link.CarryDrillDownDates)) continue;
                if (request.Parameter(name) != null) request = request.With(name, value);
            }
        }
        foreach (var (name, value) in link.ParameterValues ?? [])
        {
            if (request.Parameter(name) != null) request = request.With(name, value);
        }
        foreach (var (name, columnName) in link.ColumnToParameterMap)
        {
            if (request.Parameter(name) == null || !values.TryGetValue(columnName, out var value, out _)) continue;
            request = request.With(name, value is DateTime date ? ToUtc(date, columnName, row, run) : value);
        }
        if (!string.IsNullOrEmpty(link.ChildPanelTitle))
        {
            request = request with { Title = Placeholder().Replace(link.ChildPanelTitle, m => values.TryGetValue(m.Groups[1].Value, out var value, out _) ? Convert.ToString(value, CultureInfo.InvariantCulture)! : string.Empty) };
        }
        return new LinkTarget.Report(request);
    }

    /// <summary>A date as it came from the procedure, before it was changed to the person's time zone</summary>
    internal static DateTime ToUtc(DateTime date, string column, DataRow row, ReportRun run)
    {
        var result = run.Results.FirstOrDefault(r => r.Result.Table == row.Table);
        if (run.Layout.Results.GetValueOrDefault(result?.Index ?? 0)?.Columns.GetValueOrDefault(column)?.ConvertToLocalTimeZone == false) return date;
        if (result != null && row.Table.Columns[column] is { } from && Equals(row[from], date) && result.RepeatedTimes.TryGetValue((row, from), out var utc)) return DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        date = DateTime.SpecifyKind(date, DateTimeKind.Unspecified);
        return TimeZoneInfo.ConvertTimeToUtc(run.Scope.Zone.IsInvalidTime(date) ? date.AddHours(1) : date, run.Scope.Zone);
    }

    /// <summary>The Windows app's tabs that the web app has, by the name they have here</summary>
    internal static readonly IReadOnlyDictionary<Tabs, string> TabNames = new Dictionary<Tabs, string>
    {
        [Tabs.Performance] = "Performance", [Tabs.PerformanceSummary] = "Performance Summary", [Tabs.ObjectExecutionSummary] = "Object Execution", [Tabs.RunningQueries] = "Running Queries",
        [Tabs.Metrics] = "Metrics", [Tabs.SlowQueries] = "Slow Queries", [Tabs.Waits] = "Waits", [Tabs.Memory] = "Memory", [Tabs.Backups] = "Backups", [Tabs.LogShipping] = "Log Shipping",
        [Tabs.Drives] = "Drives", [Tabs.Jobs] = "Job Status", [Tabs.JobTimeline] = "Timeline", [Tabs.DBADashErrorLog] = "DBA Dash ErrorLog", [Tabs.AG] = "Availability Groups", [Tabs.LastGood] = "Last Good CheckDB",
        [Tabs.CollectionDates] = "Collection Dates", [Tabs.SQLAgentAlerts] = "SQL Agent Alerts", [Tabs.Files] = "Files", [Tabs.CustomChecks] = "Custom", [Tabs.Mirroring] = "Mirroring",
        [Tabs.AzureSummary] = "Azure Summary", [Tabs.QS] = "QS", [Tabs.IdentityColumns] = "Identity Columns", [Tabs.DBOptions] = "DB Options", [Tabs.OfflineInstances] = "Offline Instances",
        [Tabs.DBSpace] = "DB Space", [Tabs.SnapshotSummary] = "Snapshot Summary", [Tabs.DBConfiguration] = "DB Configuration", [Tabs.InstanceMetadata] = "Instance Metadata", [Tabs.Alerts] = "Alerts",
        [Tabs.RunningJobs] = "Running Jobs", [Tabs.JobStats] = "Job Stats", [Tabs.Configuration] = "Configuration", [Tabs.TraceFlags] = "Trace Flags", [Tabs.Hardware] = "Hardware",
        [Tabs.SQLPatching] = "SQL Patching", [Tabs.Drivers] = "Drivers", [Tabs.TempDB] = "TempDB", [Tabs.ResourceGovernor] = "Resource Governor", [Tabs.PoolsAndGroups] = "Resource Governor",
        [Tabs.ServerServices] = "Server Services", [Tabs.AzureServiceObjectives] = "Azure Service Objectives", [Tabs.AzureDBResourceGovernance] = "Azure Resource Governance", [Tabs.Tags] = "Tags",
        [Tabs.TableSize] = "Table Size", [Tabs.QueryStats] = "Query Stats", [Tabs.Latches] = "Latches", [Tabs.Spinlocks] = "Spinlocks", [Tabs.ServiceBroker] = "Service Broker",
        [Tabs.CollectionHealth] = "Collection Health", [Tabs.ElasticJobs] = "Elastic Jobs", [Tabs.ElasticJobStats] = "Job Stats", [Tabs.Security] = "Security", [Tabs.FailoverCluster] = "Failover Cluster"
    };

    [GeneratedRegex(@"\{(\w+)\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"^\s*(?:KB)?(\d{4,9})\b", RegexOptions.IgnoreCase)]
    private static partial Regex ArticleNumber();
}

/// <summary>Opens the Microsoft support article whose number is in a column</summary>
public sealed class SupportLink : LinkColumnInfo
{
    public required string Column { get; init; }
}

/// <summary>Opens the plan of a query in a running queries snapshot</summary>
public sealed class RunningQueryPlanLink : LinkColumnInfo
{
    public static readonly string[] Columns = ["InstanceID", "SnapshotDateUTC", "has_plan", "plan_handle", "query_plan_hash", "statement_start_offset", "statement_end_offset"];
}
