using DBADash.Reports;
using DBADashGUI.Charts;
using DBADashGUI.CustomReports;
using DBADashWeb.Tree;
using Microsoft.Data.SqlClient;
using System.Globalization;

namespace DBADashWeb.Reports;

/// <summary>What each tab shows: the Windows app's own report where the tab is one, or else a <see cref="WebReport"/>.</summary>
public static class TabReports
{
    /// <summary>The tab's reports, one above the other.  Empty if the web app doesn't have the tab yet.</summary>
    public static IReadOnlyList<ReportRequest> For(string tab, TreeNode node, ReportCatalogue catalogue)
    {
        if (node.Kind is NodeKind.Report or NodeKind.Deadlocks) return node.Reports.Where(r => r.ReportName == tab).Take(1).Select(r => new ReportRequest(r)).ToList();

        var one = node.Ancestors().Prepend(node).Any(n => n.Kind is NodeKind.Instance or NodeKind.AzureDatabase);
        var isDatabase = node.Kind == NodeKind.Database;
        var isConfiguration = node.Kind == NodeKind.Configuration;
        var groupName = node.Instances.Count == 0 ? null : node.Instances[0].IsAzure ? node.Instances[0].Instance : node.Instances[0].DisplayName;

        IEnumerable<CustomReport> reports = tab switch
        {
            "Summary" => [Summary],
            "Alerts" => [AlertsReport.ActiveAlertsReport, AlertsReport.ClosedAlertsReport],
            "Performance Summary" => [PerformanceSummary],
            "Azure Summary" => [AzureSummary, AzurePools],
            "Slow Queries" => [SlowQueriesReport.Summary],
            "Running Queries" => one ? [RunningQueriesHistory] : [RunningQueriesNow],
            "Performance" => [Performance],
            "Metrics" => [Metrics],
            "Object Execution" => [ObjectExecutionReport.Report],
            "Query Stats" => [QueryStatsChartsReport.Instance],
            "Waits" => [Waits, WaitsSummary],
            "Latches" => [LatchStatsReport.Instance],
            "Spinlocks" => [SpinlockStatsReport.Instance],
            QueryStoreReports.TopQueriesTab => [QueryStoreReports.TopQueries],
            QueryStoreReports.ForcedPlansTab => [QueryStoreReports.ForcedPlans],
            "Memory" => [MemoryClerks, MemoryUsage, MemoryConfiguration],
            "Resource Governor" => isConfiguration ? [ResourceGovernor] : [WorkloadGroups, ResourcePools],
            "Azure DB" => [AzureDatabase],
            "Pool" => [AzurePools],
            "Files" => [DBFilesReport.ReportInstance],
            "DB Space" => [DBSpaceReport.Instance],
            "Snapshot Summary" => one ? [SchemaSnapshots] : [SchemaSnapshotSummary],
            "DB Configuration" => [DatabaseConfiguration, DatabaseConfigurationHistory],
            "DB Options" => one ? [DatabaseOptionsReport.DetailInstance] : [DatabaseOptionsReport.SummaryInstance],
            "QS" => one ? [QueryStoreOptions] : [QueryStoreSummary],
            "Service Broker" => [ServiceBrokerReport.ReportInstance],
            "Info" => [Info],
            "Instance Metadata" => one ? [InstanceMetadataReport.HistoryInstance] : [InstanceMetadataReport.Instance],
            "Configuration" => [Configuration, ConfigurationHistory],
            "Trace Flags" => [TraceFlags, TraceFlagHistory],
            "Hardware" => [Hardware, HardwareHistory],
            "SQL Patching" => [SQLPatchingReport.Instance],
            "SQL Agent Alerts" => [AgentAlerts],
            "Drivers" => [Drivers],
            "TempDB" => [TempDBConfigReport.Instance],
            "Server Services" => [ServerServicesReport.Instance],
            "Azure Service Objectives" => [AzureServiceObjectives, AzurePoolHistory],
            "Azure Resource Governance" => [AzureResourceGovernance],
            "Tags" => [Tags],
            "Offline Instances" => [OfflineReport.Instance],
            "Last Good CheckDB" => [LastGoodCheckDBReport.ReportInstance],
            "OS Loaded Modules" => [OSLoadedModulesReport.Instance],
            "DBA Dash ErrorLog" => [ErrorLogReport.ReportInstance],
            "Collection Dates" => [CollectionDates],
            "Collection Health" => [CollectionHealthReport.ReportInstance],
            "Custom" => [CustomChecks],
            "Identity Columns" => [IdentityColumnsReport.ReportInstance],
            "Security" => [SecurityCheckReport.ReportInstance],
            "Backups" => [BackupsReport.Instance],
            "Log Shipping" => [LogShippingReport.Instance],
            "Mirroring" => one ? [Mirroring] : [MirroringSummary],
            "Availability Groups" => one ? [AvailabilityGroupsReport.AGDetailReport] : [AvailabilityGroupsReport.AGSummaryReport],
            "Failover Cluster" => [FailoverClusterReport.ReportInstance],
            "Drives" => [DrivesReport.Instance],
            "Table Size" => [TableSizeReport.Instance],
            "Drive Performance" => [DrivePerformance],
            "Job Status" => [WithLink(AgentJobsReport.Instance, "Start", "History", new RunJobLink("name", start: true))],
            "Job Stats" => node.Kind == NodeKind.ElasticJobs ? [ElasticJobStats] : [JobStats],
            "Running Jobs" => [WithLink(RunningJobsReport.Instance, "Stop", "job_name", new RunJobLink("job_name", start: false))],
            "Elastic Jobs" => [ElasticJobsReport.Instance],
            _ => []
        };
        return reports.Where(catalogue.CanSee).Select(report =>
        {
            var request = new ReportRequest(report);
            if (tab == "DBA Dash ErrorLog") request = request.With(ErrorLogReport.GroupByParameter, one ? "Source" : "Instance");
            // Their procedures take the name of the instance, and the database as well for one of them
            if (report == SchemaSnapshots || report == QueryStoreOptions) request = request.With("@InstanceGroupName", groupName).With("@DatabaseID", isDatabase || node.Instances is [{ IsAzure: true }] ? DatabaseID(node) : null);
            return request;
        }).ToList();
    }

    private static int? DatabaseID(TreeNode node) => node.Ancestors().Prepend(node).Select(n => n.DatabaseID).FirstOrDefault(id => id != null);

    /// <summary>The queries that were running at a time, or one session's</summary>
    public static ReportRequest RunningQueries(int instanceID, DateTime snapshotUtc, int? sessionID) =>
        new ReportRequest(RunningQueriesSnapshot).With("@InstanceID", instanceID).With("@SnapshotDate", snapshotUtc).With("@SessionID", sessionID) with { Title = sessionID == null ? null : $"Running Queries: session {sessionID}" };

    /// <summary>What a session was seen running from one time to another</summary>
    public static ReportRequest RunningQueries(int instanceID, DateTime fromUtc, DateTime toUtc, int sessionID) =>
        new ReportRequest(RunningQueriesSnapshot).With("@InstanceID", instanceID).With("@SnapshotDateFrom", fromUtc).With("@SnapshotDateTo", toUtc).With("@SessionID", sessionID) with { Title = $"Running Queries: session {sessionID}" };

    #region Definitions

    private const string InstancesCsv = "@InstanceIDs VARCHAR,@ShowHidden BIT";
    private const string StatusFilter = ",@IncludeCritical BIT,@IncludeWarning BIT,@IncludeNA BIT,@IncludeOK BIT";
    private const string InstanceAndDates = "@InstanceID INT,@FromDate DATETIME2,@ToDate DATETIME2";
    private const string InstancesAndDates = InstancesCsv + ",@FromDate DATETIME2,@ToDate DATETIME2";

    /// <summary>The columns named come first, in the order given</summary>
    internal static Dictionary<int, CustomReportResult> Results(string name, params (string Column, ColumnMetadata Metadata)[] columns)
    {
        for (var i = 0; i < columns.Length; i++)
        {
            if (columns[i].Metadata.Visible) columns[i].Metadata.DisplayIndex = i;
        }
        return new Dictionary<int, CustomReportResult> { [0] = new() { ResultName = name, Columns = columns.ToDictionary(c => c.Column, c => c.Metadata) } };
    }

    internal static Params Parameters(string list) => new()
    {
        ParamList = list.Split(',').Select(p => p.Split(' ')).Select(p => new Param { ParamName = p[0], ParamType = p[1] }).ToList()
    };

    private static WebReport Report(string name, string procedure, string parameters, params (string Column, ColumnMetadata Metadata)[] columns) => new()
    {
        ReportName = name, SchemaName = "dbo", ProcedureName = procedure, QualifiedProcedureName = "dbo." + procedure, Params = Parameters(parameters), CustomReportResults = Results(name, columns)
    };

    /// <summary>One of the Windows app's reports with a link that only the web app has</summary>
    /// <param name="after">The column to have it after</param>
    private static SystemReport WithLink(SystemReport report, string name, string after, LinkColumnInfo link)
    {
        var result = report.CustomReportResults[0];
        result.Columns = result.Columns.SelectMany(c => c.Key == after ? new[] { c, new(name, new ColumnMetadata { Alias = name, Link = link }) } : [c]).ToDictionary(c => c.Key, c => c.Value);
        result.SetDisplayIndexBasedOnColumnOrder();
        return report;
    }

    /// <summary>With the collection that its data comes from, to be able to run it</summary>
    private static WebReport Collecting(string collection, WebReport report)
    {
        report.TriggerCollectionTypes = [collection];
        return report;
    }

    private static WebReport With(ReportBehaviour behaviour, WebReport report)
    {
        report.Behaviour = behaviour;
        return report;
    }

    internal static (string, ColumnMetadata) Column(string name, string? alias = null, LinkColumnInfo? link = null, string? format = null) => (name, new ColumnMetadata { Alias = alias, Link = link, FormatString = format });

    internal static (string, ColumnMetadata) Hidden(string name) => (name, new ColumnMetadata { Visible = false });

    /// <summary>A column that opens another tab for the row's instance</summary>
    private static (string, ColumnMetadata) TabLink(string column, string alias, string tab) => Column(column, alias, new InstanceLink { Tab = tab });

    private static CustomReportChart Chart(string title, string x, string[] y, ChartTypes type = ChartTypes.Line, string? label = null) => new()
    {
        Title = title,
        Config = new ChartConfiguration { XColumn = x, MetricColumns = y, ChartType = type, YAxisLabel = label, YAxisMin = 0, GeometrySize = 0, SeriesNames = y.ToDictionary(c => c, WebReport.Words) },
        BindXAxisToDateRange = true
    };

    private static CustomReportChart StackedChart(string title, string x, string y, string series, string label) => new()
    {
        Title = title,
        Config = new ChartConfiguration { XColumn = x, MetricColumn = y, SeriesColumn = series, ChartType = ChartTypes.StackedColumn, YAxisLabel = label, MaxSeries = 12 },
        BindXAxisToDateRange = true
    };

    private static readonly Dictionary<string, Func<ReportScope, object?>> DateGrouping = new() { ["@DateGroupingMin"] = scope => scope.DateGroupingMinutes() };

    private static readonly WebReport Summary = new()
    {
        ReportName = "Summary", SchemaName = "dbo", ProcedureName = "Summary_Get", QualifiedProcedureName = "dbo.Summary_Get", Params = Parameters(InstancesCsv),
        CustomReportResults = Results("Summary",
            Column("Instance", "Instance", new InstanceLink { Tab = "Performance" }),
            TabLink("MemoryDumpStatus", "Memory Dump", "Info"),
            Column("CorruptionStatus", "Corruption"), TabLink("LastGoodCheckDBStatus", "Last Good Check DB", "Last Good CheckDB"), TabLink("AlertStatus", "SQL Agent Alerts", "SQL Agent Alerts"),
            TabLink("FullBackupStatus", "Backup FULL", "Backups"), TabLink("DiffBackupStatus", "Backup DIFF", "Backups"), TabLink("LogBackupStatus", "Backup LOG", "Backups"),
            TabLink("DriveStatus", "Drive Space", "Drives"), TabLink("JobStatus", "Agent Jobs", "Job Status"), TabLink("IsAgentRunningStatus", "Is Agent Running", "Job Status"),
            TabLink("LogShippingStatus", "Log Shipping", "Log Shipping"), TabLink("MirroringStatus", "Mirroring", "Mirroring"), TabLink("AGStatus", "Availability Groups", "Availability Groups"),
            TabLink("LogFreeSpaceStatus", "Log Space", "Files"), TabLink("FileFreeSpaceStatus", "File Space", "Files"), TabLink("PctMaxSizeStatus", "% Max Size", "Files"),
            TabLink("ElasticPoolStorageStatus", "Elastic Pool Storage", "Azure Summary"), TabLink("QueryStoreStatus", "QS", "QS"), TabLink("CustomCheckStatus", "Custom Checks", "Custom"),
            TabLink("CollectionErrorStatus", "Collection Health", "DBA Dash ErrorLog"), TabLink("SnapshotAgeStatus", "Snapshot Age", "Collection Dates"), Column("DBMailStatus", "DB Mail"),
            TabLink("IdentityStatus", "Identity Columns", "Identity Columns"), TabLink("DatabaseStateStatus", "Database State", "DB Options"), TabLink("ServiceBrokerStatus", "Service Broker", "Service Broker"),
            Column("TLSCertificateStatus", "TLS Certificate"), TabLink("FailoverClusterStatus", "Failover Cluster", "Failover Cluster"), TabLink("SecurityStatus", "Security", "Security"),
            Column("UptimeStatus", "Instance Uptime")),
        OnlyDescribed = true
    };

    private static readonly WebReport PerformanceSummary = WithPrefixHidden(Report("Performance Summary", "PerformanceSummary_Get", InstancesAndDates,
        Column("InstanceDisplayName", "Instance", new InstanceLink { Tab = "Performance" }), Column("AvgCPU", "Avg CPU %", format: "N1"), Column("MaxCPU", "Max CPU %", format: "N1"),
        Column("CriticalWaitMsPerSec", "Critical Wait (ms/sec)"), Column("LockWaitMsPerSec", "Lock Wait (ms/sec)"), Column("IOWaitMsPerSec", "IO Wait (ms/sec)"), Column("LatchWaitMsPerSec", "Latch Wait (ms/sec)"),
        Column("WaitMsPerSec", "Total Wait (ms/sec)"), Column("SignalWaitPct", "Signal Wait %", format: "P1"), Column("ReadLatency", "Read Latency (ms)"), Column("WriteLatency", "Write Latency (ms)"), Column("Latency", "Latency (ms)"),
        Column("ReadMBsec", "Read MB/sec"), Column("WriteMBsec", "Write MB/sec"), Column("MBsec", "MB/sec"), Column("ReadIOPs", "Read IOPs"), Column("WriteIOPs", "Write IOPs"), Column("IOPs", "IOPs"),
        Column("MaxReadMBsec", "Max Read MB/sec"), Column("MaxWriteMBsec", "Max Write MB/sec"), Column("MaxMBsec", "Max MB/sec"), Column("MaxReadIOPs", "Max Read IOPs"), Column("MaxWriteIOPs", "Max Write IOPs"), Column("MaxIOPs", "Max IOPs")), "CPU");

    private static readonly WebReport Performance = new()
    {
        ReportName = "Performance",
        PointLinks = [new BlockingLink(), new ObjectPointLink()],
        LoadExtras = InsightCards.ForPerformanceAsync,
        LoadCharts = (run, scope) => PerformanceReportCharts.GetAsync(run, scope.InstanceID ?? throw new ReportException("Select an instance."), scope.InstanceDatabaseID, scope.FromUtc, scope.ToUtc, scope.Zone)
    };

    private static readonly WebReport MetricHistory = WithCharts(Report("Metric history", "PerformanceCounter_Get", "@CounterID INT," + InstanceAndDates,
        Column("SnapshotDate", "Date"), Hidden("Value_Total"), Column("Value_Min", "Min"), Column("Value_Avg", "Avg"), Column("Value_Max", "Max"), Column("Value_SampleCount", "Samples")),
        DateGrouping, Chart("", "SnapshotDate", ["Value_Avg", "Value_Max"]));

    private static readonly WebReport Metrics = Report("Metrics", "PerformanceCounterSummary_Get", InstanceAndDates + ",@Search NVARCHAR",
        Column("object_name", "Object"),
        Column("counter_name", "Counter", new SystemDrillDownLinkColumnInfo
        {
            ReportFactory = () => MetricHistory, ColumnToParameterMap = new Dictionary<string, string> { ["@CounterID"] = "CounterID", ["@InstanceID"] = "InstanceID" }, ChildPanelTitle = "{object_name} {counter_name} {instance_name}"
        }),
        Column("instance_name", "Counter Instance"), Column("CurrentValue", "Current"), Column("AvgValue", "Avg"), Column("MinValue", "Min"), Column("MaxValue", "Max"), Column("TotalValue", "Total"), Column("SampleCount", "Samples"),
        Hidden("CriticalFrom"), Hidden("CriticalTo"), Hidden("WarningFrom"), Hidden("WarningTo"), Hidden("GoodFrom"), Hidden("GoodTo"), Hidden("StatusSort"), Hidden("Status"));

    private static readonly (string, ColumnMetadata)[] RunningQueryCounts =
    [
        Column("RunningQueries"), Column("BlockedQueries"), Column("BlockedQueriesWait", "Blocked Wait"), Column("LongestRunningQuery", "Longest Running"), Column("CriticalWaitCount", "Critical Waits"), Column("SumMemoryGrantKB", "Memory Grants (KB)"),
        Column("MaxMemoryGrantKB", "Max Memory Grant (KB)"), Column("TempDBWaitCount", "TempDB Waits"), Column("TempDBWaitTime", "TempDB Wait Time"), Column("TempDBCurrentMB", "TempDB (MB)"), Column("SleepingSessionsCount", "Sleeping Sessions with Transactions"),
        Column("MaxIdleTime", "Max Idle Time"), Column("OldestTransaction", "Oldest Transaction"),
        Hidden("BlockedQueriesWaitMs"), Hidden("LongestRunningQueryMs"), Hidden("CriticalWaitTime"), Hidden("TempDBWaitTimeMs"), Hidden("SleepingSessionsMaxIdleTimeMs"), Hidden("OldestTransactionMs"), Hidden("Instance"),
        Hidden("TempDBAllocationWaitCount"), Hidden("TempDBAllocationWaitTimeMs"), Hidden("TempDBAllocationWaitTime"), Hidden("TempDBMetadataWaitCount"), Hidden("TempDBMetadataWaitTimeMs"), Hidden("TempDBMetadataWaitTime")
    ];

    private static RunningQueriesLinkColumnInfo SnapshotLink => new() { SnapshotDateColumn = "SnapshotDateUTC" };

    private static readonly WebReport RunningQueriesNow = Report("Running Queries", "RunningQueriesServerSummary_Get", InstancesCsv, [Column("InstanceDisplayName", "Instance", new InstanceLink()), Column("SnapshotDateUTC", "Snapshot Date", SnapshotLink), .. RunningQueryCounts.Select(Copy)]);

    private static readonly WebReport RunningQueriesHistory = Collecting("RunningQueries", WithPointLink(SnapshotLink, WithCharts(Report("Running Queries", "RunningQueriesSummary_Get", InstanceAndDates,
        [Column("SnapshotDateUTC", "Snapshot Date", SnapshotLink), .. RunningQueryCounts.Select(Copy), Hidden("InstanceDisplayName")]), null,
        Chart("Running queries", "SnapshotDateUTC", ["RunningQueries", "BlockedQueries"]))));

    private static readonly WebReport RunningQueriesSnapshot = Collecting("RunningQueries", With(new RunningQueriesBehaviour(), Report("Running Queries Snapshot", "RunningQueries_Get", "@InstanceID INT,@SnapshotDate DATETIME2,@SnapshotDateFrom DATETIME2,@SnapshotDateTo DATETIME2,@SessionID INT",
        Column("session_id", "Session ID", new RunningQueriesSessionDetailLinkColumnInfo { SnapshotDateColumn = "SnapshotDateUTC" }, "0"), Column("Duration"), Column("status"), Column("text", "Text", Text("text")), Column("batch_text", "Batch Text", Text("batch_text")), Column("Plan", link: new RunningQueryPlanLink()), Column("Live Plan", link: new LivePlanLink()), Column("Kill", link: new KillSessionLink()), Column("object_name", "Object"), Column("command"), Column("wait_type"), Column("wait_time", "Wait Time (ms)"), Column("wait_resource"), Column("TopSessionWaits", "Top Session Waits"),
        Column("blocking_session_id", "Blocking Session ID", format: "0"), Column("BlockingHierarchy"), Column("BlockCountRecursive", "Blocked Sessions"), Column("BlockWaitTimeRecursive", "Blocked Wait Time"), Column("IsRootBlocker"), Column("cpu_time", "CPU Time (ms)"), Column("logical_reads"), Column("reads"), Column("writes"),
        Column("granted_query_memory_kb", "Memory Grant (KB)"), Column("percent_complete", "% Complete"), Column("open_transaction_count", "Open Transactions"), Column("transaction_duration"), Column("transaction_isolation_level", "Isolation Level"), Column("tempdb_current_mb", "TempDB (MB)"), Column("dop", "DOP"),
        Column("login_name", "Login"), Column("host_name", "Host"), Column("database_name", "Database"), Column("program_name", "Program"), Column("job_name", "Job"), Column("start_time_utc", "Started"), Column("last_request_start_time_utc", "Last Request Started"), Column("sleeping_session_idle_time", "Idle Time"),
        Column("workload_group"), Column("resource_pool"), Column("query_hash"), Column("query_plan_hash"), Column("SnapshotDateUTC", "Snapshot Date"),
        Hidden("SchemaName"), Hidden("ObjectName"), Hidden("BlockWaitTimeRecursiveMs"), Hidden("BlockCount"), Hidden("BlockWaitTimeMs"), Hidden("BlockWaitTime"), Hidden("database_names"), Hidden("client_interface_name"), Hidden("last_request_end_time_utc"), Hidden("last_request_duration"),
        Hidden("sleeping_session_idle_time_sec"), Hidden("sql_handle"), Hidden("plan_handle"), Hidden("Duration (ms)"), Hidden("wait_resource_type"), Hidden("wait_hobt"), Hidden("wait_hash"), Hidden("wait_slot"), Hidden("wait_is_compile"), Hidden("page_type"), Hidden("wait_db"), Hidden("wait_object"), Hidden("wait_file"),
        Hidden("login_time_utc"), Hidden("has_plan"), Hidden("has_live_profile"), Hidden("statement_start_offset"), Hidden("statement_end_offset"), Hidden("transaction_duration_ms"), Hidden("is_implicit_transaction"), Hidden("is_query_store_on"), Hidden("tempdb_allocations_mb"), Hidden("total_elapsed_time"), Hidden("TaskWaits"), Hidden("cursor_text"))));

    private static readonly WebReport Waits = WithCharts(Report("Waits", "Waits_Get", InstanceAndDates), DateGrouping, StackedChart("Waits (ms/sec)", "Time", "WaitTimeMsPerSec", "WaitType", "ms/sec"));

    private static readonly WebReport WaitsSummary = Report("Waits Summary", "WaitsSummary_Get", InstanceAndDates,
        Column("WaitType"), Column("TotalWaitSec", "Total Wait (sec)"), Column("SignalWaitSec", "Signal Wait (sec)"), Column("SignalWaitPct", "Signal Wait %"), Column("WaitTimeMsPerSec", "Wait (ms/sec)"), Column("WaitTimeMsPerCorePerSec", "Wait (ms/sec/core)"), Column("WaitingTasksCount", "Waiting Tasks"),
        Column("AvgWaitTimeMs", "Avg Wait (ms)"), Column("Description"), Hidden("SampleDurationSec"), Hidden("CriticalWait"), Hidden("scheduler_count"));

    private static readonly WebReport MemoryClerks = WithCharts(Report("Memory Clerks", "MemoryClerkUsageStacked_Get", InstanceAndDates),
        new() { ["@Mins"] = scope => Math.Max(1, scope.DateGroupingMinutes()), ["@Agg"] = _ => "AVG" }, StackedChart("Memory clerks (KB)", "SnapshotDate", "pages_kb", "MemoryClerkType", "KB"));

    private static readonly WebReport MemoryUsage = Report("Memory Usage", "MemoryUsage_Get", InstanceAndDates,
        Column("MemoryClerkType", "Clerk"), Column("MemoryClerkDescription", "Description"), Column("pages_kb", "Pages (KB)"), Column("Pct", "%", format: "P1"), Column("avg_pages_kb", "Avg Pages (KB)"), Column("max_pages_kb", "Max Pages (KB)"), Column("min_pages_kb", "Min Pages (KB)"));

    private static readonly WebReport MemoryConfiguration = Report("Memory Configuration", "MemoryConfig_Get", "@InstanceID INT", Column("Config"), Column("Value"));

    private static readonly WebReport WorkloadGroups = Report("Workload Groups", "ResourceGovernorWorkloadGroups_Get", InstanceAndDates,
        Column("name", "Workload Group"), Column("pool_name", "Pool"), Column("period_cpu_percent", "CPU %"), Column("period_cpu_share_percent", "CPU Share %"), Column("period_cpu_cores", "CPU Cores"), Column("period_requests_per_min", "Requests/min"));

    private static readonly WebReport ResourcePools = Report("Resource Pools", "ResourceGovernorResourcePools_Get", InstanceAndDates,
        Column("name", "Resource Pool"), Column("period_cpu_percent", "CPU %"), Column("period_cpu_share_percent", "CPU Share %"), Column("period_cpu_cores", "CPU Cores"), Column("used_memory_kb", "Used Memory (KB)"), Column("target_memory_kb", "Target Memory (KB)"), Column("max_memory_kb", "Max Memory (KB)"));

    private static readonly WebReport ResourceGovernor = Report("Resource Governor", "ResourceGovernorConfiguration_Get", InstancesCsv, Column("InstanceDisplayName", "Instance"), Column("is_enabled", "Enabled"), Column("classifier_function"), Column("script", "Script", Text("script")), Hidden("SnapshotAge"));

    private static readonly WebReport AzureDatabase = WithCharts(Report("Azure DB", "AzureDBResourceStats_Get", InstanceAndDates, Column("end_time", "Time")), DateGrouping,
        Chart("Average use (%)", "end_time", ["avg_cpu_percent", "avg_data_io_percent", "avg_log_write_percent", "avg_memory_usage_percent"], label: "%"), Chart("Maximum use (%)", "end_time", ["max_cpu_percent", "max_data_io_percent", "max_log_write_percent", "max_worker_percent", "max_session_percent"], label: "%"));

    private static readonly WebReport AzurePool = WithCharts(Report("Elastic Pool", "AzureDBElasticPoolResourceStats_Get", InstanceAndDates + ",@elastic_pool_name NVARCHAR", Column("end_time", "Time")), DateGrouping,
        Chart("Average use (%)", "end_time", ["avg_cpu_percent", "avg_data_io_percent", "avg_log_write_percent"], label: "%"), Chart("Maximum use (%)", "end_time", ["max_cpu_percent", "max_data_io_percent", "max_log_write_percent", "max_worker_percent", "max_session_percent"], label: "%"));

    private static readonly WebReport AzureSummary = Report("Azure Databases", "AzureDBPerformanceSummary_Get", InstancesAndDates,
        Column("Instance"), Column("DB", "Database", new InstanceLink { Tab = "Azure DB" }), Column("edition"), Column("service_objective"), Column("elastic_pool_name", "Elastic Pool"), Hidden("ConfiguredLevel"), Hidden("PctMaxSizeWarningThreshold"), Hidden("PctMaxSizeCriticalThreshold"),
        Hidden("InstanceID1"));

    private static readonly WebReport AzurePools = new()
    {
        ReportName = "Elastic Pools", SchemaName = "dbo", ProcedureName = "AzureDBPoolSummary_Get", QualifiedProcedureName = "dbo.AzureDBPoolSummary_Get", Params = Parameters(InstancesAndDates),
        Where = (scope, row) => scope.Node.Kind != NodeKind.ElasticPool || string.Equals(row["elastic_pool_name"] as string, scope.Node.Text, StringComparison.OrdinalIgnoreCase),
        CustomReportResults = Results("Elastic Pools", Column("Instance"),
            Column("elastic_pool_name", "Elastic Pool", new SystemDrillDownLinkColumnInfo
            {
                ReportFactory = () => AzurePool, ColumnToParameterMap = new Dictionary<string, string> { ["@InstanceID"] = "InstanceID", ["@elastic_pool_name"] = "elastic_pool_name" }, ChildPanelTitle = "{Instance} | {elastic_pool_name}"
            }))
    };

    private static readonly WebReport AzureServiceObjectives = Report("Service Objective History", "AzureServiceObjectivesHistory_Get", InstancesCsv, Column("Instance"), Column("db", "Database"), Column("ValidFrom"), Column("ValidTo"));
    private static readonly WebReport AzurePoolHistory = Report("Elastic Pool History", "AzureDBElasticPoolHistory_Get", "@InstanceIDs VARCHAR", Column("Instance"), Column("elastic_pool_name", "Elastic Pool"));
    private static readonly WebReport AzureResourceGovernance = Report("Resource Governance", "AzureDBResourceGovernance_Get", "@InstanceIDs VARCHAR", Column("server_name", "Server"), Column("database_name", "Database"), Column("slo_name", "Service Objective"));

    private static readonly WebReport SchemaSnapshots = WithBehaviour(Report("Schema Snapshots", "DDLSnapshots_Get", "@InstanceGroupName NVARCHAR,@DatabaseID INT", Column("DB", "Database"), Column("SnapshotDate"), Column("ValidatedDate"), Column("ValidForDays"), Column("DaysSinceValidation"), Column("Created"), Column("Modified"), Column("Dropped")), new AllDatabases());

    /// <summary>For a procedure that has -1 for all databases, where most have null</summary>
    private sealed class AllDatabases : ReportBehaviour
    {
        public override void AddParameters(List<SqlParameter> parameters, ReportRequest request, ReportScope scope)
        {
            foreach (var database in parameters.Where(p => p.ParameterName == "@DatabaseID" && p.Value is null or DBNull)) database.Value = -1;
        }
    }

    private static WebReport WithBehaviour(WebReport report, ReportBehaviour behaviour)
    {
        report.Behaviour = behaviour;
        return report;
    }

    private static readonly WebReport SchemaSnapshotSummary = Report("Schema Snapshots", "DDLSnapshotInstanceSummary_Get", InstancesCsv,
        Column("InstanceGroupName", "Instance", new SystemDrillDownLinkColumnInfo { ReportFactory = () => SchemaSnapshots, ColumnToParameterMap = new Dictionary<string, string> { ["@InstanceGroupName"] = "InstanceGroupName" }, ChildPanelTitle = "Schema Snapshots: {InstanceGroupName}" }));

    private static readonly Picker ConfiguredOnly = Picker.CreateBooleanPicker("@ConfiguredOnly", "Changed from default only", defaultValue: true, menuBar: true);

    private static readonly WebReport DatabaseConfiguration = WithPicker(Report("Database Configuration", "DBConfiguration_Get", InstancesCsv + ",@ConfiguredOnly BIT,@DatabaseID INT", Column("InstanceGroupName", "Instance"), Column("DB", "Database"), Column("name")), ConfiguredOnly);
    private static readonly WebReport DatabaseConfigurationHistory = Report("Database Configuration History", "DBConfigurationHistory_Get", InstancesCsv + ",@DatabaseID INT", Column("InstanceGroupName", "Instance"), Column("DB", "Database"), Column("name"));

    private static readonly WebReport QueryStoreOptions = Report("Query Store", "DatabaseQueryStoreOptions_Get", "@InstanceGroupName NVARCHAR,@DatabaseID INT", Column("name", "Database"), Column("desired_state_desc", "Desired State"), Column("actual_state_desc", "Actual State"), Hidden("SnapshotAge"));

    private static readonly WebReport QueryStoreSummary = Report("Query Store", "DatabaseQueryStoreOptionsSummary_Get", InstancesCsv,
        Column("InstanceGroupName", "Instance", new SystemDrillDownLinkColumnInfo { ReportFactory = () => QueryStoreOptions, ColumnToParameterMap = new Dictionary<string, string> { ["@InstanceGroupName"] = "InstanceGroupName" }, ChildPanelTitle = "Query Store: {InstanceGroupName}" }),
        Column("QS_OFF", "Off"), Column("QS_READ_ONLY", "Read Only"), Column("QS_READ_ONLY_ATT", "Read Only (needs attention)"), Column("QS_READ_WRITE", "Read Write"), Column("QS_ERROR", "Error"), Hidden("SnapshotAge"));

    private static readonly WebReport Info = Report("Info", "InstanceInfo_Get", "@InstanceID INT", Column("Name"), Column("Value"));

    private static readonly WebReport Configuration = WithPicker(Report("Configuration", "Configuration_Get", InstancesCsv + ",@ConfiguredOnly BIT,@AdviceOnly BIT",
        Column("InstanceDisplayName", "Instance"), Column("name", "Setting"), Column("value", "Value"), Column("default_value", "Default"), Column("ConfigurationNotice", "Notice"), Column("IsDefault", "Is Default")), ConfiguredOnly,
        Picker.CreateBooleanPicker("@AdviceOnly", "With advice only", defaultValue: false, menuBar: true));

    private static readonly WebReport ConfigurationHistory = Report("Configuration History", "SysConfigHistory_Get", InstancesCsv, Column("InstanceDisplayName", "Instance"), Column("name", "Setting"), Column("value", "Value"), Column("new_value", "New Value"), Column("ValidFrom"), Column("ValidTo", "Changed"));
    private static readonly WebReport TraceFlags = Report("Trace Flags", "TraceFlags_Get", InstancesCsv, Column("InstanceDisplayName", "Instance"), Column("TraceFlag", "Trace Flag", format: "0"), Column("ValidFrom", "Since"));
    private static readonly WebReport TraceFlagHistory = Report("Trace Flag History", "TraceFlagHistory_Get", InstancesCsv, Column("InstanceDisplayName", "Instance"), Column("TraceFlag", "Trace Flag", format: "0"), Column("Change"), Column("ChangeDate", "Date"));

    private static readonly WebReport Hardware = Report("Hardware", "Hardware_Get", InstancesCsv, Column("InstanceDisplayName", "Instance"), Column("SystemManufacturer", "Manufacturer"), Column("SystemProductName", "Model"), Column("ProcessorNameString", "Processor"), Column("SQLVersion", "SQL Version"),
        Column("cpu_count", "CPU Count"), Column("PhysicalMemoryGB", "Physical Memory (GB)"), Column("BufferPoolMB", "Buffer Pool (MB)"), Hidden("os_priority_class1"), Hidden("os_priority_class"));

    private static readonly WebReport HardwareHistory = Report("Hardware Changes", "HostUpgradeHistory_Get", InstancesCsv, Column("InstanceDisplayName", "Instance"), Column("ChangeDate", "Date"));

    private static readonly WebReport AgentAlerts = Report("SQL Agent Alerts", "Alerts_Get", InstancesCsv, Column("Instance"), Column("Alert Name"), Column("Message ID", format: "0"), Column("Severity"), Column("Enabled"), Column("Occurrence Count"), Column("Last Occurrence"), Column("Days since Last Occurrence"),
        Hidden("AlertLevel"), Hidden("DefaultAlertLevel"), Hidden("ActualAlertLevel"), Hidden("NotificationPeriodHrs"), Hidden("DefaultNotificationPeriodHrs"), Hidden("ActualNotificationPeriodHrs"), Hidden("id"));

    private static readonly WebReport Drivers = Report("Drivers", "Drivers_Get", InstancesCsv + ",@DriverSearch NVARCHAR,@Provider NVARCHAR", Column("InstanceDisplayName", "Instance"), Column("DeviceName", "Device"), Column("DriverProviderName", "Provider"), Column("DriverVersion", "Version"));
    private static readonly WebReport Tags = Report("Tags", "TagReport_Get", "@InstanceIDs IDS,@ShowHidden BIT");

    private static readonly WebReport CollectionDates = WithStatusFilter(Report("Collection Dates", "CollectionDates_Get", InstancesCsv + StatusFilter, Column("InstanceDisplayName", "Instance"), Column("Reference", "Collection"), Column("Status"), Column("Collect", link: new CollectLink()), Column("HumanSnapshotAge", "Snapshot Age"), Column("SnapshotDate"),
        Column("WarningThreshold", "Warning (mins)"), Column("CriticalThreshold", "Critical (mins)"), Column("ConfiguredLevel"), Column("Schedule"), Hidden("SnapshotAge"), Hidden("HeartbeatAge"), Hidden("MessagingEnabled"), Hidden("ScheduleChangesEnabled"), Hidden("IsScheduleThreshold")));

    private static readonly WebReport CustomChecks = Collecting("CustomChecks", WithStatusFilter(Report("Custom Checks", "CustomCheck_Get", InstancesCsv + StatusFilter + ",@Context NVARCHAR,@Test NVARCHAR", Column("InstanceDisplayName", "Instance"), Column("Test"), Column("Context"), Column("Status"), Column("Info"))));

    private static readonly WebReport Mirroring = Report("Mirroring", "DatabaseMirroring_Get", InstancesCsv, Column("Instance"), Column("DB", "Database"), Hidden("mirroring_state"), Hidden("partner_mirroring_state"), Hidden("mirroring_witness_state"), Hidden("SnapshotAge"));
    private static readonly WebReport MirroringSummary = Report("Mirroring", "DatabaseMirroringSummary_Get", InstancesCsv, Column("Instance"), Column("MirroringStatus", "Status"), Hidden("SnapshotAge"));

    private static readonly WebReport DrivePerformance = WithCharts(Report("Drive Performance", "IOStats_Get", InstanceAndDates + ",@Drive VARCHAR", Column("SnapshotDate", "Date")), DateGrouping,
        Chart("Latency (ms)", "SnapshotDate", ["ReadLatency", "WriteLatency"], label: "ms"), Chart("MB/sec", "SnapshotDate", ["ReadMBsec", "WriteMBsec"], label: "MB/sec"), Chart("IOPs", "SnapshotDate", ["ReadIOPs", "WriteIOPs"], label: "IOPs"));

    private static readonly (string, ColumnMetadata)[] JobStatColumns =
    [
        Column("JobName", "Job"), Column("JobStep", "Step"), Column("SucceededCount", "Succeeded"), Column("FailedCount", "Failed"), Column("CancelledCount", "Cancelled"), Column("RetryCount", "Retries"), Column("AvgDuration"), Column("MaxDuration"), Column("MinDuration"), Column("TotalDuration"),
        Hidden("AvgDurationSec"), Hidden("MaxDurationSec"), Hidden("MinDurationSec"), Hidden("TotalDurationSec")
    ];

    private static readonly WebReport JobStats = Report("Job Stats", "JobStatsSummary_Get", InstanceAndDates, [.. JobStatColumns.Select(Copy)]);
    private static readonly WebReport ElasticJobStats = Report("Job Stats", "ElasticJobStatsSummary_Get", InstanceAndDates, [.. JobStatColumns.Select(Copy)]);

    internal static readonly WebReport FileHistory = WithCharts(Report("File History", "DBFileSnapshot_Get", InstanceAndDates + ",@DatabaseID INT,@DataSpaceID INT,@FileName NVARCHAR", Column("SnapshotDate", "Date"), Column("SizeMB", "Size (MB)"), Column("UsedMB", "Used (MB)")), null,
        Chart("Size (MB)", "SnapshotDate", ["SizeMB", "UsedMB"], label: "MB"));

    internal static readonly WebReport DriveHistory = WithCharts(Report("Drive History", "DriveSnapshot_Get", "@DriveID INT,@FromDate DATETIME2,@ToDate DATETIME2", Column("SnapshotDate", "Date"), Column("SizeGB", "Size (GB)"), Column("UsedGB", "Used (GB)"), Column("FreeGB", "Free (GB)"), Column("FreePct", "Free %")), null,
        Chart("Size (GB)", "SnapshotDate", ["SizeGB", "UsedGB"], label: "GB"));

    private static TextLinkColumnInfo Text(string column) => new() { TargetColumn = column };

    private static (string, ColumnMetadata) Copy((string Name, ColumnMetadata Metadata) column) => (column.Name, new ColumnMetadata { Alias = column.Metadata.Alias, FormatString = column.Metadata.FormatString, Visible = column.Metadata.Visible });

    private static WebReport WithCharts(WebReport report, Dictionary<string, Func<ReportScope, object?>>? extra, params CustomReportChart[] charts)
    {
        report.Charts = [.. charts];
        report.ChartLayoutColumns = 1;
        report.Extra = extra ?? report.Extra;
        return report;
    }

    private static WebReport WithPointLink(LinkColumnInfo link, WebReport report)
    {
        report.PointLinks = [link];
        return report;
    }

    private static WebReport WithPicker(WebReport report, params Picker[] pickers)
    {
        report.Pickers = [.. pickers];
        return report;
    }

    private static WebReport WithStatusFilter(WebReport report)
    {
        report.ShowStatusFilter = true;
        return report;
    }

    private static WebReport WithPrefixHidden(WebReport report, params string[] prefixes)
    {
        report.HideStartingWith = prefixes;
        return report;
    }

    #endregion Definitions
}
