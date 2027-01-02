using DBADash.PerformanceInsights;
using DBADash.Reports;
using DBADashGUI.Charts;
using DBADashGUI.CustomReports;
using DBADashSharedGUI;
using Microsoft.Data.SqlClient;
using System.Data;
using System.Drawing;

namespace DBADashWeb.Reports;

/// <summary>
/// The Waits tab: a row for each type of wait, under a chart of all of them over time.  Choosing one adds a chart of it, and there is a baseline
/// to compare the rows and the charts to.
/// </summary>
public sealed class WaitsReport : ReportBehaviour
{
    private const string ChartWait = "@ChartWaitType";
    private const string Measures = "@Measures";
    private const string Compare = "@Baseline";
    private const string BaselineLine = "@BaselineLine";
    private const string Average = "Average";

    public static WebReport Report { get; } = new()
    {
        ReportName = "Waits", SchemaName = "dbo", ProcedureName = "WaitsSummary_Get", QualifiedProcedureName = "dbo.WaitsSummary_Get",
        Behaviour = new WaitsReport(),
        HideParametersButton = true,
        PointLinks = [new WaitPointLink()],
        Params = TabReports.Parameters($"@InstanceID INT,@FromDate DATETIME2,@ToDate DATETIME2,{Compare} VARCHAR,{Measures} VARCHAR,{BaselineLine} VARCHAR,{ChartWait} NVARCHAR"),
        Pickers =
        [
            new Picker { ParameterName = Compare, Name = "Baseline", Description = "What to compare the waits and the charts to", MenuBar = true, DefaultValue = BaselinePeriods.None, PickerItems = BaselinePeriods.Options.ToDictionary(o => (object)o.Key, o => o.Text) },
            new Picker { ParameterName = BaselineLine, Name = "Baseline line", MenuBar = true, DefaultValue = "Time", PickerItems = new() { ["Time"] = "Over time", [Average] = "Average" } },
            new Picker
            {
                ParameterName = Measures, Name = "Measures", MenuBar = true, MultiSelect = true, DefaultValue = string.Join(",", WaitsChart.Measures.Where(m => m.IsDefault).Select(m => m.Column)),
                PickerItems = WaitsChart.Measures.ToDictionary(m => (object)m.Column, m => m.Name)
            }
        ],
        CustomReportResults = TabReports.Results("Waits",
            TabReports.Column("WaitType", "Wait Type", new WaitChartLink()),
            TabReports.Column("TotalWaitSec", "Total Wait (sec)", format: "N3"), TabReports.Column("SignalWaitSec", "Signal Wait (sec)", format: "N3"), TabReports.Column("SignalWaitPct", "Signal Wait %", format: "P1"),
            TabReports.Column(WaitsBaseline.WaitTime, "Wait (ms/sec)", format: "N2"), Baseline(WaitsBaseline.WaitTime, "Baseline Wait (ms/sec)", "N2"), Diff(WaitsBaseline.WaitTime, "Diff Wait (%)"),
            TabReports.Column("WaitTimeMsPerCorePerSec", "Wait (ms/sec/core)", format: "N2"), TabReports.Column("WaitingTasksCount", "Waiting Tasks"),
            TabReports.Column(WaitsBaseline.AvgWait, "Avg Wait (ms)", format: "N3"), Baseline(WaitsBaseline.AvgWait, "Baseline Avg Wait (ms)", "N3"), Diff(WaitsBaseline.AvgWait, "Diff Avg Wait (%)"),
            TabReports.Column("Help", "Help", new WaitHelpLink()), TabReports.Column("Description"),
            TabReports.Hidden("SampleDurationSec"), TabReports.Hidden("CriticalWait"), TabReports.Hidden("scheduler_count"))
    };

    private static (string, ColumnMetadata) Baseline(string measure, string alias, string format)
    {
        var name = WaitsBaseline.ComparePrefix + measure;
        return (name, new ColumnMetadata { Alias = alias, FormatString = format, Highlighting = ObjectExecutionReport.BaselineHighlighting(name) });
    }

    private static (string, ColumnMetadata) Diff(string measure, string alias)
    {
        var name = WaitsBaseline.DiffPrefix + measure;
        return (name, new ColumnMetadata { Alias = alias, FormatString = "P2", Highlighting = new CellHighlightingRuleSet(name) { Rules = ObjectExecutionReport.DiffRules() } });
    }

    public override IReadOnlySet<string> Options { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Compare, Measures, BaselineLine, ChartWait };
    public override IReadOnlySet<string> ChartOptions { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Measures, BaselineLine, ChartWait };

    public override IReadOnlySet<string> Remembered => Options;

    public override bool Offers(ReportRequest request, ReportScope scope, string parameter) => parameter switch
    {
        BaselineLine => Key(request) != BaselinePeriods.None,
        Measures => Chosen(request) != null, // The chart of all of them has only the one
        _ => true
    };

    private static string Key(ReportRequest request) => request.Values.GetValueOrDefault(Compare) as string ?? BaselinePeriods.None;

    private static string? Chosen(ReportRequest request) => request.Values.GetValueOrDefault(ChartWait) as string;

    private static List<(DateTime From, DateTime To)> Windows(ReportRequest request, ReportScope scope) => BaselinePeriods.Windows(Key(request), scope.FromUtc, scope.ToUtc, scope.Zone);

    public override async Task CompleteAsync(PerformanceReportCharts.RunProcedure run, ReportRequest request, ReportScope scope, DataTable table)
    {
        var windows = Windows(request, scope);
        if (windows.Count == 0) return;
        WaitsBaseline.Add(table, await Task.WhenAll(windows.Select(w => run(Report.QualifiedProcedureName, ReportParameters.Get(request, scope with { FromUtc = w.From, ToUtc = w.To })))));
    }

    public override string? Note(ReportRequest request, ReportScope scope, int rows) => ObjectExecutionReport.DescribeBaseline(Key(request), scope);

    public override bool IsCurrent(ReportRequest request, DataRow row) => Chosen(request) is { } chosen && chosen.Equals(row["WaitType"]);

    /// <summary>It can be for a wait that isn't in the list, as there was none of it on this instance or at this time</summary>
    public override ReportRequest? WithoutChart(ReportRun run) => Chosen(run.Request) == null ? null : run.Request.Without(ChartWait);

    /// <summary>What clicking a wait in the list opens: the same list with a chart of it, or without one if it is there already</summary>
    internal static ReportRequest ForRow(ReportRun run, DataRow row) => run.Request.Report is WebReport { Behaviour: { } behaviour } && behaviour.IsCurrent(run.Request, row) ? behaviour.WithoutChart(run)! : run.Request.With(ChartWait, (string)row["WaitType"]);

    /// <summary>What clicking a wait in the chart of all of them opens.  Null if its chart is there already, or for the rest added together</summary>
    internal static ReportRequest? ForPoint(ReportRun run, DataRow row) => WaitsChart.GetWaitType(row["WaitType"] as string) is { } wait && wait != Chosen(run.Request) ? run.Request.With(ChartWait, wait) : null;

    public override async Task<List<ReportChart>> LoadChartsAsync(PerformanceReportCharts.RunProcedure run, ReportRequest request, ReportScope scope, IReadOnlyList<DataRow> rows)
    {
        if (scope.InstanceID is not { } instanceID) return [];
        var group = Math.Max(1, scope.DateGroupingMinutes());
        var windows = Windows(request, scope);
        var average = request.Values.GetValueOrDefault(BaselineLine) as string == Average;
        // The one chosen is first, as in the Windows app: under the other it could be out of view
        return [.. await Task.WhenAll(Chosen(request) is { } wait ? [OneAsync(wait), AllAsync()] : new[] { AllAsync() })];

        async Task<ReportChart> AllAsync()
        {
            var loading = LoadAsync(scope.FromUtc, scope.ToUtc);
            var totals = await Task.WhenAll(windows.Select(w => LoadAsync(w.From, w.To, new SqlParameter("@TotalOnly", true))));
            var table = await loading;
            var config = WaitsChart.GetConfig(First(table), Convert(scope.ToUtc), group);
            return new ReportChart("Waits (ms/sec)", table, config, WaitsChart.GetTotalBaseline(config, totals, average));
        }

        async Task<ReportChart> OneAsync(string wait)
        {
            var periods = await Task.WhenAll(windows.Prepend((From: scope.FromUtc, To: scope.ToUtc)).Select(w => LoadAsync(w.From, w.To, new SqlParameter("@WaitType", wait))));
            var config = WaitsChart.GetWaitConfig(Shown(request), First(periods[0]), Convert(scope.ToUtc), group);
            return new ReportChart(wait, periods[0], config, ChartBaseline.GetOverlays(config, periods[1..], average));
        }

        // A group of dates has the time that it starts, which can be before the period
        DateTime First(DataTable table) => table.Rows.Cast<DataRow>().Select(r => (DateTime)r[WaitsChart.TimeColumn]).Append(Convert(scope.FromUtc)).Min();

        DateTime Convert(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), scope.Zone);

        async Task<DataTable> LoadAsync(DateTime from, DateTime to, params SqlParameter[] what)
        {
            var table = await run("dbo.Waits_Get",
            [
                new SqlParameter("@InstanceID", instanceID), new SqlParameter("@FromDate", SqlDbType.DateTime2) { Value = from }, new SqlParameter("@ToDate", SqlDbType.DateTime2) { Value = to },
                new SqlParameter("@DateGroupingMin", group), .. what
            ]);
            var date = table.Columns[WaitsChart.TimeColumn]!;
            date.ReadOnly = false;
            // At the time of the period viewed that it is compared to
            foreach (DataRow row in table.Rows) row[date] = Convert((DateTime)row[date] + Shift(from));
            return table;
        }

        // The periods can be part of a group apart, which would put the lines between the points of the period viewed
        TimeSpan Shift(DateTime from)
        {
            var size = TimeSpan.FromMinutes(group).Ticks;
            return TimeSpan.FromTicks((long)Math.Round((double)(scope.FromUtc - from).Ticks / size) * size);
        }
    }

    private static IEnumerable<string> Shown(ReportRequest request)
    {
        var chosen = (request.Values.GetValueOrDefault(Measures) as string ?? string.Empty).Split(',').ToHashSet(StringComparer.OrdinalIgnoreCase);
        var shown = WaitsChart.Measures.Where(m => chosen.Contains(m.Column)).ToList();
        return (shown.Count > 0 ? shown : WaitsChart.Measures.Where(m => m.IsDefault)).Select(m => m.Column);
    }
}

/// <summary>Shows a chart of the row's wait above the list, or takes it away if it is there</summary>
public sealed class WaitChartLink : LinkColumnInfo;

/// <summary>Shows a chart of the wait that a point of the chart of all of them is of</summary>
public sealed class WaitPointLink : LinkColumnInfo;

/// <summary>Opens a page about the row's wait</summary>
public sealed class WaitHelpLink : LinkColumnInfo;
