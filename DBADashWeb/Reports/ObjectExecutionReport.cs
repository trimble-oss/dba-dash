using DBADash;
using DBADash.PerformanceInsights;
using DBADash.Reports;
using DBADashGUI.CustomReports;
using DBADashSharedGUI;
using DBADashWeb.Data;
using Microsoft.Data.SqlClient;
using System.Data;
using System.Drawing;
using System.Globalization;

namespace DBADashWeb.Reports;

/// <summary>
/// The Object Execution tab: how much each procedure, function and trigger ran, with a chart above the list of the one chosen - or of the only one -
/// and a baseline to compare them to.
/// </summary>
public sealed class ObjectExecutionReport : ReportBehaviour
{
    private const string ChartInstance = "@ChartInstanceID";
    private const string ChartObject = "@ChartObjectID";
    private const string Measures = "@Measures";
    private const string Compare = "@Baseline";
    private const string BaselineLine = "@BaselineLine";
    private const string Average = "Average";
    private const string ComparePrefix = "compare_";

    private static readonly (string Name, string Alias, string? Format)[] Figures =
    [
        ("total_duration_sec", "Total Duration (sec)", "#,##0.000"), ("duration_ms_per_sec", "Total Duration (ms/sec)", "#,##0.####"), ("avg_duration_sec", "Avg Duration (sec)", "#,##0.000"),
        ("execution_count", "Executions", "#,##0.##"), ("execs_per_min", "Executions/min", "#,##0.###"), ("max_execs_per_min", "Max Executions/min", "#,##0.###"),
        ("total_cpu_sec", "Total CPU (sec)", "#,##0.###"), ("cpu_ms_per_sec", "Total CPU (ms/sec)", "#,##0.###"), ("avg_cpu_sec", "Avg CPU (sec)", "#,##0.###"),
        ("total_physical_reads", "Total Physical Reads", "#,##0"), ("avg_physical_reads", "Avg Physical Reads", "#,##0"), ("total_logical_reads", "Total Logical Reads", "#,##0"), ("avg_logical_reads", "Avg Logical Reads", "#,##0"),
        ("total_writes", "Total Writes", "#,##0"), ("avg_writes", "Avg Writes", "#,##0"), ("period_time_sec", "Period Time (sec)", "#,##0.###")
    ];

    public static WebReport Report { get; } = new()
    {
        ReportName = "Object Execution", SchemaName = "dbo", ProcedureName = "ObjectExecutionStatsSummary_Get", QualifiedProcedureName = "dbo.ObjectExecutionStatsSummary_Get",
        Behaviour = new ObjectExecutionReport(),
        HideParametersButton = true, // The names are for links, and have to be exact.  The filter finds part of one
        ChartLayoutColumns = 1,
        Params = new Params
        {
            ParamList =
            [
                .. new (string Name, string Type)[]
                {
                    ("@InstanceIDs", "IDS"), ("@DatabaseID", "INT"), ("@ObjectID", "BIGINT"), ("@FromDate", "DATETIME2"), ("@ToDate", "DATETIME2"), ("@ObjectName", "NVARCHAR"), ("@DatabaseName", "NVARCHAR"), ("@Types", "VARCHAR"),
                    (Compare, "VARCHAR"), (Measures, "VARCHAR"), (BaselineLine, "VARCHAR"), (ChartInstance, "INT"), (ChartObject, "BIGINT")
                }.Select(p => new Param { ParamName = p.Name, ParamType = p.Type })
            ]
        },
        Pickers =
        [
            new Picker
            {
                ParameterName = "@Types", Name = "Type", MenuBar = true, MultiSelect = true,
                PickerItems = new() { ["P"] = "Procedure", ["TR"] = "Trigger", ["FN"] = "Scalar Function", ["PC"] = "CLR Procedure", ["TA"] = "CLR Trigger", ["X"] = "Extended Stored Procedure" }
            },
            new Picker { ParameterName = Compare, Name = "Baseline", Description = "What to compare the figures and the chart to", MenuBar = true, DefaultValue = BaselinePeriods.None, PickerItems = BaselinePeriods.Options.ToDictionary(o => (object)o.Key, o => o.Text) },
            new Picker
            {
                ParameterName = Measures, Name = "Measures", MenuBar = true, MultiSelect = true, DefaultValue = string.Join(",", ObjectExecutionChart.Measures.Where(m => m.IsDefault).Select(m => m.Column)),
                PickerItems = ObjectExecutionChart.Measures.ToDictionary(m => (object)m.Column, m => m.Name)
            },
            new Picker { ParameterName = BaselineLine, Name = "Baseline line", MenuBar = true, DefaultValue = "Time", PickerItems = new() { ["Time"] = "Over time", [Average] = "Average" } }
        ],
        CustomReportResults = new() { [0] = new CustomReportResult { ResultName = "Object Execution", Columns = GetColumns() } }
    };

    /// <summary>The report with the chart of one object above the list</summary>
    private static ReportRequest WithChart(ReportRequest request, int instanceID, long objectID) => request.With(ChartInstance, instanceID).With(ChartObject, objectID);

    /// <summary>What clicking an object in the list opens: the same list, with its chart.  Null if it is there already</summary>
    internal static ReportRequest? ForRow(ReportRun run, DataRow row) =>
        run.Results[0].Rows.Count == 1 || run.Request.Report is WebReport { Behaviour: { } behaviour } && behaviour.IsCurrent(run.Request, row) ? null : WithChart(run.Request, (int)row["InstanceID"], (long)row["ObjectID"]);

    /// <summary>One object on its own, from its ID</summary>
    internal static ReportRequest ForObject(long objectID, string name) => new ReportRequest(Report).With("@ObjectID", objectID) with { Title = $"Object Execution: {name}" };

    /// <summary>An object from its name, which can have a schema and database.  There can be more than one, where there isn't enough of it to tell them apart</summary>
    internal static ReportRequest? ForName(int instanceID, string? databaseName, string name)
    {
        var parts = SqlObjectName.Split(name);
        if (parts.ObjectName == null) return null;
        var request = new ReportRequest(Report).With("@InstanceIDs", instanceID).With("@ObjectName", parts.ObjectName) with { Title = $"Object Execution: {name.Trim()}" };
        if ((parts.DatabaseName ?? databaseName) is { Length: > 0 } database) request = request.With("@DatabaseName", database).With("@DatabaseID", null); // It isn't always the database of the node
        return parts.SchemaName == null ? request : request with { Filters = new Dictionary<int, string> { [0] = $"SchemaName = '{parts.SchemaName.Replace("'", "''")}'" } };
    }

    /// <summary>The statements of an object, on Query Stats</summary>
    internal static async Task<LinkTarget?> QueryStatsAsync(Repository repository, long objectID, CancellationToken token)
    {
        var info = await repository.QueryAsync("dbo.DBObjectInfo_Get", [new SqlParameter("@ObjectID", objectID)], token);
        if (info.Rows.Count == 0) return new LinkTarget.Message("This object is no longer in the repository.");
        var row = info.Rows[0];
        var name = $"{row["SchemaName"]}.{row["ObjectName"]}";
        return new LinkTarget.Report(new ReportRequest(QueryStatsReport.Instance).With("@InstanceIDs", (int)row["InstanceID"]).With("@DatabaseID", (int)row["DatabaseID"]).With("@ObjectName", name).With("@GroupBy", "Statement") with { Title = $"Query Stats: {name}" });
    }

    private static Dictionary<string, ColumnMetadata> GetColumns()
    {
        var columns = new Dictionary<string, ColumnMetadata>();
        void Add(string name, string alias, string? format = null, LinkColumnInfo? link = null, CellHighlightingRuleSet? highlighting = null) =>
            columns[name] = new ColumnMetadata { Alias = alias, FormatString = format, Link = link, Highlighting = highlighting ?? new(), DisplayIndex = columns.Count };

        Add("ConnectionID", "Instance");
        Add("DB", "Database");
        Add("SchemaName", "Schema");
        Add("ObjectName", "Object", link: new ObjectChartLink());
        Add("TypeDescription", "Type");
        foreach (var (name, alias, format) in Figures)
        {
            Add(name, alias, format);
            Add(ComparePrefix + name, "Baseline " + alias, format, highlighting: BaselineHighlighting(ComparePrefix + name));
            if (name is "avg_duration_sec" or "avg_cpu_sec")
            {
                var diff = "diff_" + name.Replace("_sec", "_pct");
                Add(diff, "Diff " + alias.Replace("sec", "%"), "P2", highlighting: new CellHighlightingRuleSet(diff) { Rules = DiffRules() });
            }
        }
        Add("Query Stats", "Query Stats", link: new ObjectQueryStatsLink());
        columns["ObjectType"] = new ColumnMetadata { Visible = false };
        return columns;
    }

    internal static CellHighlightingRuleSet BaselineHighlighting(string column) => new(column)
    {
        Rules = [new CellHighlightingRule { ConditionType = HighlightingCondition.ConditionTypes.All, BackColor = Color.BlanchedAlmond, ForeColor = DashColors.TrimbleBlue }]
    };

    /// <summary>For a change as a fraction, where more is worse</summary>
    internal static List<CellHighlightingRule> DiffRules()
    {
        static CellHighlightingRule Rule(HighlightingCondition.ConditionTypes condition, decimal value, Color color) => new() { ConditionType = condition, Value1 = value.ToString(CultureInfo.CurrentCulture), BackColor = color, ForeColor = Color.White };
        return
        [
            Rule(HighlightingCondition.ConditionTypes.GreaterThan, 0.5m, DashColors.Red), Rule(HighlightingCondition.ConditionTypes.GreaterThan, 0.3m, DashColors.RedLight),
            Rule(HighlightingCondition.ConditionTypes.LessThan, -0.5m, DashColors.Success), Rule(HighlightingCondition.ConditionTypes.LessThan, -0.3m, DashColors.GreenLight),
            new CellHighlightingRule { ConditionType = HighlightingCondition.ConditionTypes.IsNotNull, BackColor = DashColors.BlueLight, ForeColor = Color.White }
        ];
    }

    public override IReadOnlySet<string> Options { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Compare, Measures, BaselineLine, ChartInstance, ChartObject };
    public override IReadOnlySet<string> ChartOptions { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Measures, BaselineLine, ChartInstance, ChartObject };
    public override IReadOnlySet<string> Remembered { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Compare, Measures, BaselineLine };
    public override IReadOnlySet<string> RememberedForNode { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ChartInstance, ChartObject };
    public override bool Offers(ReportRequest request, ReportScope scope, string parameter) => parameter != BaselineLine || Baseline(request) != BaselinePeriods.None;
    public override string SortBy => "total_duration_sec";

    /// <summary>As the search does in the Windows app.  In the type too, "proc" would find every stored procedure</summary>
    public override IReadOnlySet<string> FilterColumns { get; } = new HashSet<string> { "SchemaName", "ObjectName" };

    private static string Baseline(ReportRequest request) => request.Values.GetValueOrDefault(Compare) as string ?? BaselinePeriods.None;

    private static List<(DateTime From, DateTime To)> Windows(ReportRequest request, ReportScope scope) => BaselinePeriods.Windows(Baseline(request), scope.FromUtc, scope.ToUtc, scope.Zone);

    public override void AddParameters(List<SqlParameter> parameters, ReportRequest request, ReportScope scope)
    {
        // The procedure compares to one period, and includes what only ran then
        if (Baseline(request) == BaselinePeriods.Baseline || Windows(request, scope) is not [var window]) return;
        parameters.Add(new SqlParameter("@CompareFrom", SqlDbType.DateTime2) { Value = window.From });
        parameters.Add(new SqlParameter("@CompareTo", SqlDbType.DateTime2) { Value = window.To });
    }

    public override async Task CompleteAsync(PerformanceReportCharts.RunProcedure run, ReportRequest request, ReportScope scope, DataTable table)
    {
        if (Baseline(request) != BaselinePeriods.Baseline) return;
        var weeks = await Task.WhenAll(Windows(request, scope).Select(w => run(Report.QualifiedProcedureName, ReportParameters.Get(request, scope with { FromUtc = w.From, ToUtc = w.To }))));
        ObjectExecutionBaseline.Add(table, weeks);
    }

    public override void Describe(ReportRequest request, ReportScope scope, ReportResultLayout layout)
    {
        layout.Columns["ConnectionID"].Visible = scope.InstanceID == null;
        if (Baseline(request) != BaselinePeriods.None) return;
        foreach (var (name, column) in layout.Columns)
        {
            if (name.StartsWith(ComparePrefix, StringComparison.Ordinal) || name.StartsWith("diff_", StringComparison.Ordinal)) column.Visible = false;
        }
    }

    public override string? Note(ReportRequest request, ReportScope scope, int rows) => DescribeBaseline(Baseline(request), scope);

    /// <summary>What is compared to, from its key in <see cref="BaselinePeriods"/>.  Null for nothing</summary>
    internal static string? DescribeBaseline(string key, ReportScope scope)
    {
        if (key == BaselinePeriods.Baseline) return "Baseline: " + BaselineSource.Default.DescribeBaseline(BaselinePeriods.BaselineWeeks, scope.Zone);
        return BaselinePeriods.Windows(key, scope.FromUtc, scope.ToUtc, scope.Zone) is [var window] ? $"Baseline: {Local(window.From)} - {Local(window.To)}" : null;

        string Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), scope.Zone).ToString("g", CultureInfo.CurrentCulture);
    }

    public override bool IsCurrent(ReportRequest request, DataRow row) => Equals(request.Values.GetValueOrDefault(ChartObject), row["ObjectID"]);

    /// <summary>The only object in the list always has its chart</summary>
    public override ReportRequest? WithoutChart(ReportRun run) =>
        run.Request.Values.GetValueOrDefault(ChartObject) is not long || (run.Results[0].Rows is [var only] && IsCurrent(run.Request, only)) ? null : run.Request.Without(ChartInstance).Without(ChartObject);

    public override async Task<List<ReportChart>> LoadChartsAsync(PerformanceReportCharts.RunProcedure run, ReportRequest request, ReportScope scope, IReadOnlyList<DataRow> rows)
    {
        int instanceID;
        long objectID;
        if (request.Values.GetValueOrDefault(ChartInstance) is int chosenInstance && request.Values.GetValueOrDefault(ChartObject) is long chosen) (instanceID, objectID) = (chosenInstance, chosen);
        else if (rows is [var only]) (instanceID, objectID) = ((int)only["InstanceID"], (long)only["ObjectID"]);
        else return [];

        var group = Math.Max(1, scope.DateGroupingMinutes());
        var periods = await Task.WhenAll(Windows(request, scope).Prepend((From: scope.FromUtc, To: scope.ToUtc)).Select(w => LoadAsync(w.From, w.To)));
        var config = ObjectExecutionChart.GetConfig(Shown(request), Convert(scope.FromUtc), Convert(scope.ToUtc), group) with { GeometrySize = 0 };
        var overlays = periods.Length == 1 ? null : ObjectExecutionChart.GetBaseline(config, periods[1..], request.Values.GetValueOrDefault(BaselineLine) as string == Average);
        var named = periods.SelectMany(p => p.Rows.Cast<DataRow>()).FirstOrDefault(r => r["object_name"] is string);
        return [new ReportChart(named == null ? "Object" : $"{named["DatabaseName"]} | {named["object_name"]}", periods[0], config, overlays)];

        DateTime Convert(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), scope.Zone);

        async Task<DataTable> LoadAsync(DateTime from, DateTime to)
        {
            // With the time between the periods in the offset, an earlier one is grouped into the same times as the one viewed, and lines up with it
            var offset = scope.UtcOffsetMinutes + (int)Math.Round((scope.FromUtc - from).TotalMinutes);
            var table = await run("dbo.ObjectExecutionStats_Get",
            [
                new SqlParameter("@InstanceID", instanceID), new SqlParameter("@ObjectID", objectID), new SqlParameter("@FromDateUTC", SqlDbType.DateTime2) { Value = from }, new SqlParameter("@ToDateUTC", SqlDbType.DateTime2) { Value = to },
                new SqlParameter("@DateGroupingMin", group), new SqlParameter("@UTCOffset", offset), new SqlParameter("@Measure", "AvgDuration")
            ]);
            var date = table.Columns["SnapshotDate"]!;
            date.ReadOnly = false;
            // Returned with the offset added.  Each is changed to the time zone with the offset at that time instead
            foreach (DataRow row in table.Rows) row[date] = Convert(((DateTime)row[date]).AddMinutes(-scope.UtcOffsetMinutes));
            return table;
        }
    }

    private static List<string> Shown(ReportRequest request)
    {
        var chosen = (request.Values.GetValueOrDefault(Measures) as string ?? string.Empty).Split(',').ToHashSet(StringComparer.OrdinalIgnoreCase);
        var shown = ObjectExecutionChart.Measures.Where(m => chosen.Contains(m.Column)).ToList();
        return (shown.Count > 0 ? shown : ObjectExecutionChart.Measures.Where(m => m.IsDefault)).Select(m => m.Column).ToList();
    }
}

/// <summary>Shows the chart of the row's object above the list</summary>
public sealed class ObjectChartLink : LinkColumnInfo;

/// <summary>Opens the statements of the row's object on Query Stats</summary>
public sealed class ObjectQueryStatsLink : LinkColumnInfo;

/// <summary>Opens the object that a point of the Object Execution chart on Performance is of</summary>
public sealed class ObjectPointLink : LinkColumnInfo;
