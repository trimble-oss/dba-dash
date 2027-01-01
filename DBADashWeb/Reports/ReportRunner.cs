using DBADash.PerformanceInsights;
using DBADash.Reports;
using DBADashGUI.CustomReports;
using DBADashWeb.Data;
using DBADashWeb.Security;
using Microsoft.Data.SqlClient;
using System.Data;

namespace DBADashWeb.Reports;

/// <param name="Links">The columns that can be followed, and where to</param>
/// <param name="Actions">The columns that are only links, with nothing from the procedure in them</param>
public sealed record RunResult(int Index, ReportResult Result, IReadOnlyList<DataRow> Rows, IReadOnlyDictionary<string, LinkColumnInfo> Links, IReadOnlyDictionary<string, string> Descriptions, IReadOnlySet<string> Actions)
{
    /// <summary>What a cell says</summary>
    public string Text(ReportColumn column, DataRow row)
    {
        var name = column.Column.ColumnName;
        if (!Actions.Contains(name)) return column.GetText(row);
        return row[column.Column] is DBNull ? string.Empty : (Links.GetValueOrDefault(name) as InstanceActionLink)?.LinkText(row) ?? column.Header;
    }

    /// <summary>When it was in UTC, for the dates that are in the hour that is repeated when the clocks go back.  The rest can be worked out.</summary>
    public IReadOnlyDictionary<(DataRow, DataColumn), DateTime> RepeatedTimes { get; init; } = new Dictionary<(DataRow, DataColumn), DateTime>();

    /// <summary>The columns that the filter looks in, or null for all that are shown</summary>
    public IReadOnlySet<string>? FilterColumns { get; init; }

    /// <summary>The columns to show: the usual ones, less any that were hidden, and then any others that were chosen.  In the order that was chosen, if one was</summary>
    public IReadOnlyList<ReportColumn> Shown(GridState state)
    {
        List<ReportColumn> shown = [.. Result.Columns.Where(c => !state.IsHidden(c.Column.ColumnName)), .. Result.HiddenColumns.Where(c => state.Layout.Added.Contains(c.Column.ColumnName) && !state.IsHidden(c.Column.ColumnName))];
        return state.Layout.Arrange(shown.Count > 0 ? shown : Result.Columns);
    }

    /// <summary>How many of the columns that are shown stay in view.  If the last of them is hidden, the ones before it still do</summary>
    public int Frozen(GridState state)
    {
        if (state.Layout.FrozenTo is not { } last) return 0;
        var shown = Shown(state).Select(c => c.Column.ColumnName).ToList();
        if (shown.IndexOf(last) is >= 0 and var at) return at + 1;
        var all = state.Layout.Arrange([.. Result.Columns, .. Result.HiddenColumns]).Select(c => c.Column.ColumnName).ToList();
        return shown.IndexOf(all.Take(all.IndexOf(last) + 1).LastOrDefault(shown.Contains)!) + 1;
    }

    /// <summary>The columns to copy or save: those that are shown, without the ones that are only links</summary>
    public IReadOnlyList<ReportColumn> Exported(GridState state) => Shown(state).Where(c => !Actions.Contains(c.Column.ColumnName) && !ReportResult.IsButton(c)).ToList();

    /// <summary>The rows that match the filters of the columns, and have some text in one of the columns that the filter looks in</summary>
    public IEnumerable<DataRow> Matching(string? filter, GridState state)
    {
        IEnumerable<DataRow> rows = Rows;
        foreach (var (column, columnFilter) in Applied([.. state.Filters, .. state.Within])) rows = rows.Where(r => columnFilter.Matches(r[column.Column], Text(column, r)));
        if (string.IsNullOrWhiteSpace(filter)) return rows;
        var columns = FilterColumns == null ? Shown(state) : Result.Columns.Where(c => FilterColumns.Contains(c.Column.ColumnName)).ToList();
        return rows.Where(r => columns.Any(c => c.GetText(r).Contains(filter.Trim(), StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>The filters that are for columns the result has, with the column of each.  It doesn't have to be shown, as the filter is</summary>
    public IReadOnlyList<(ReportColumn Column, ColumnFilter Filter)> Applied(IReadOnlyList<ColumnFilter> filters) =>
        filters.Select(f => (Column: Result.Columns.Concat(Result.HiddenColumns).FirstOrDefault(c => c.Column.ColumnName == f.Column)!, Filter: f)).Where(f => f.Column != null).ToList();

    /// <summary>What is shown, without the columns that are only links</summary>
    public ReportResult ForExcel(ReportResultLayout? layout, string? filter, GridState state)
    {
        if (state.Within.Count == 0 && GridGroups.Create(this, filter, state) is { } groups) return groups.Result.ForExcel(groups.Layout, null, state.Groups ?? GridState.Default);
        var rows = Matching(filter, state).ToList();
        var table = Result.Table;
        if (rows.Count != table.Rows.Count) table = rows.Count == 0 ? table.Clone() : rows.CopyToDataTable();
        var result = new ReportResult(table, layout, Result.Name);
        var columns = result.Columns.Concat(result.HiddenColumns).ToDictionary(c => c.Column.ColumnName);
        var shown = Shown(state).Select(c => columns.GetValueOrDefault(c.Column.ColumnName)).OfType<ReportColumn>().ToList();
        result.Columns.Clear();
        result.Columns.AddRange(shown);
        return result;
    }
}

/// <param name="Note">Something about how it is shown: charts that aren't on the web, or that it isn't for the instances selected</param>
public sealed record ReportRun(ReportRequest Request, ReportScope Scope, ReportLayout Layout, IReadOnlyList<RunResult> Results, IReadOnlyList<ReportChart> Charts,
    IReadOnlyList<string> Messages, IReadOnlyList<PerformanceInsightItem> Insights, string? Note);

/// <summary>Runs reports as the person looking at them.</summary>
public sealed class ReportRunner(Repository repository, ReportCatalogue catalogue, InstanceMessenger messenger, ILogger<ReportRunner> logger)
{
    /// <summary>The most rows of each result to read.  More than anyone would look through, and few enough to hold for everyone using the app.</summary>
    public const int MaxRows = 10_000;

    /// <summary>The most to read where only the largest are kept, as the procedure returns them in any order</summary>
    private const int MaxRowsToSort = 100_000;

    private const string InsightSeverity = "InsightSeverity";
    private const string Insight = "Insight";

    /// <param name="shown">What is there now.  Its rows are kept if it is only the chart of one that changes</param>
    public async Task<ReportRun> RunAsync(ReportRequest request, ReportScope scope, CancellationToken token, ReportRun? shown = null)
    {
        var report = request.Report;
        if (!catalogue.CanSee(report)) throw new ReportException("You don't have permission to see this report.");
        var layout = ReportLayouts.GetLayout(report);

        Task<DataTable> Run(string procedure, IReadOnlyList<SqlParameter> values) => repository.QueryAsync(procedure, values, token);
        if (report is WebReport { Read: { } read })
        {
            if (request.IsWaiting) return new ReportRun(request, scope, layout, [], [], [], [], "This is read from the instance, which can take a while on a busy one.  Choose what you want to see, and then Run.");
            if (scope.InstanceID == null) throw new ReportException("This is for one instance.");
            var table = await read(messenger, request, scope, token);
            return new ReportRun(request, scope, layout, [await Task.Run(() => Prepare(request, scope, layout, table, 0, null), token)], [], [], [], null);
        }
        var behaviour = (report as WebReport)?.Behaviour;
        if (behaviour != null && shown?.Scope == scope && behaviour.HasSameRows(request, shown.Request))
        {
            return shown with { Request = request, Charts = await behaviour.LoadChartsAsync(Run, request, scope, shown.Results[0].Rows) };
        }
        if (report is WebReport { LoadCharts: { } load })
        {
            var loaded = await load(Run, scope);
            return new ReportRun(request, scope, layout, [], loaded, [], [], null);
        }
        if (report.HasVisibilityRules && request.Parameter("@InstanceIDs") != null && !request.Values.ContainsKey("@InstanceIDs") && ReportParameters.InstanceIDs(request, scope).Count == 0)
        {
            return new ReportRun(request, scope, layout, [], [], [], [], "This report isn't for " + (scope.Instances.Count == 1 ? "this instance." : "any of these instances."));
        }

        var parameters = ReportParameters.Get(request, scope);
        behaviour?.AddParameters(parameters, request, scope);
        var data = await repository.RunReportAsync(report.QualifiedProcedureName, parameters, behaviour?.SortBy == null ? MaxRows : MaxRowsToSort, token);
        var tables = data.Results.Tables.Cast<DataTable>().ToList();
        var insights = new List<PerformanceInsightItem>();
        if (behaviour != null)
        {
            if (behaviour.SortBy is { } sortBy) tables[0] = await Task.Run(() => Largest(tables[0], sortBy), token);
            await behaviour.CompleteAsync(Run, request, scope, tables[0]);
            insights.AddRange(await TryAsync(() => behaviour.GetInsightsAsync(repository, request, tables[0], token), token));
            behaviour.Describe(request, scope, layout.Results[0]);
        }
        if (report.ShowInsights)
        {
            foreach (var table in tables.Where(IsInsights).ToList())
            {
                insights.AddRange(table.Rows.Cast<DataRow>().Where(r => r[Insight] is string { Length: > 0 }).Select(r => new PerformanceInsightItem { Level = Enum.TryParse<InsightLevel>(r[InsightSeverity] as string, true, out var level) ? level : InsightLevel.Info, Text = (string)r[Insight] }));
                tables.Remove(table);
            }
        }
        var patching = report.ProcedureName == "SQLPatchingReport_Get" ? await repository.GetPatchingThresholdsAsync(token) : null;

        var run = await Task.Run(() =>
        {
            var results = tables.Select((table, index) => Prepare(request, scope, layout, table, index, patching)).ToList();
            var charts = ReportChart.FromLayout(layout, tables, ReportParameters.Options(request, scope), Local(scope.FromUtc, scope), Local(scope.ToUtc, scope));
            return new ReportRun(request, scope, layout, results, charts, report.ShowInfoMessages ? data.Messages : [], insights,
                report.Charts?.Any(c => c.Metric != null) == true ? "This report also has charts of performance metrics, which the web app doesn't have yet." : null);
        }, token);
        return behaviour == null ? run : run with { Charts = await behaviour.LoadChartsAsync(Run, request, scope, run.Results[0].Rows), Note = behaviour.Note(request, scope, run.Results[0].Rows.Count) };
    }

    /// <summary>Loads the cards and baselines of a report that has ones to load apart from it</summary>
    public async Task<ReportExtras> GetExtrasAsync(ReportRequest request, ReportScope scope, CancellationToken token)
    {
        if (request.Report is not WebReport { LoadExtras: { } load } || !catalogue.CanSee(request.Report)) return ReportExtras.None;
        var loaded = ReportExtras.None;
        var insights = await TryAsync(async () => (loaded = await load(repository, scope, logger, token)).Insights, token);
        return loaded with { Insights = insights };
    }

    /// <summary>The report is worth having without its cards, so there is one to say what happened to them</summary>
    private async Task<IReadOnlyList<PerformanceInsightItem>> TryAsync(Func<Task<IReadOnlyList<PerformanceInsightItem>>> load, CancellationToken token)
    {
        try
        {
            return await load();
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is not (SessionEndedException or InstanceAccessException))
        {
            logger.LogError(ex, "Couldn't load insights");
            return [new PerformanceInsightItem { Level = InsightLevel.Warning, Text = "The insights couldn't be loaded.  The details are in the web app's log." }];
        }
    }

    /// <summary>The rows in order, the largest first, up to the most to show</summary>
    private static DataTable Largest(DataTable table, string column)
    {
        var sorted = table.Clone();
        foreach (var row in table.Select(null, column + " DESC").Take(MaxRows)) sorted.ImportRow(row);
        if (table.Rows.Count > MaxRows) sorted.ExtendedProperties[ReportResult.TruncatedProperty] = true;
        return sorted;
    }

    private RunResult Prepare(ReportRequest request, ReportScope scope, ReportLayout layout, DataTable table, int index, PatchingThresholds? patching)
    {
        var definition = request.Report.CustomReportResults?.GetValueOrDefault(index);
        if (!layout.Results.TryGetValue(index, out var resultLayout)) layout.Results[index] = resultLayout = new ReportResultLayout();
        resultLayout.Columns ??= [];
        var links = (definition?.Columns ?? []).Where(c => c.Value.Link != null && (request.Report as WebReport)?.Behaviour?.HasLink(request, c.Key) != false && ReportLinks.CanOpen(c.Value.Link, table, catalogue)).ToDictionary(c => c.Key, c => c.Value.Link);

        var actionLinks = links.Where(l => l.Value is InstanceActionLink).ToDictionary(l => l.Key, l => RowsFor((InstanceActionLink)l.Value, table, scope));
        var repeatedTimes = RepeatedTimes(table, scope.Zone);
        ReportResult.ConvertDates(table, resultLayout, scope.Zone);
        foreach (var (name, _) in actionLinks.Where(l => l.Value.Count == 0)) links.Remove(name);
        (request.Report as WebReport)?.Describe(table, resultLayout, links, scope);

        // Links that the procedure doesn't return a column for
        var actions = new HashSet<string>();
        foreach (var name in links.Keys.Where(name => !table.Columns.Contains(name)).ToList())
        {
            if (definition!.Columns[name].RequiresDataColumn || table.Columns.Count == 0)
            {
                links.Remove(name);
                continue;
            }
            table.Columns.Add(new DataColumn(name, typeof(string)) { DefaultValue = name });
            actions.Add(name);
            if (actionLinks.TryGetValue(name, out var rowsFor))
            {
                foreach (var row in table.Rows.Cast<DataRow>().Where(r => !rowsFor.Contains(r))) row[name] = DBNull.Value;
            }
            Func<DataRow, bool>? has = definition.Columns[name].Link switch
            {
                RunningQueryPlanLink => row => row["has_plan"] is true,
                SlowQuerySessionLink => row => row["session_id"] is not DBNull,
                _ => null
            };
            if (has == null) continue;
            foreach (var row in table.Rows.Cast<DataRow>().Where(r => !has(r))) row[name] = DBNull.Value;
        }
        var cells = request.Report.SchemaName == "dbo" ? SystemReportCells.Find(request.Report.ProcedureName, table, () => patching, Local(DateTime.UtcNow, scope)) : null;
        var result = new ReportResult(table, resultLayout, $"Result{index + 1}", cells, keepButtons: true);
        // A link the Windows app has and the web app doesn't: a button with nothing behind it
        result.Columns.RemoveAll(c => c.Layout.IsLink && !links.ContainsKey(c.Column.ColumnName) && table.Rows.Count > 0
            && table.Rows.Cast<DataRow>().All(r => Equals(r[c.Column], c.Column.ColumnName)));

        IReadOnlyList<DataRow> rows = request.Filters?.GetValueOrDefault(index) is { Length: > 0 } filter ? table.Select(filter) : [.. table.Rows.Cast<DataRow>()];
        var descriptions = (definition?.Columns ?? []).Where(c => !string.IsNullOrEmpty(c.Value.Description)).ToDictionary(c => c.Key, c => c.Value.Description);
        return new RunResult(index, result, rows, links, descriptions, actions) { RepeatedTimes = repeatedTimes, FilterColumns = (request.Report as WebReport)?.Behaviour?.FilterColumns };
    }

    /// <summary>The UTC dates that are the same as another one in a time zone, as they can't be told apart once they are changed to it</summary>
    internal static Dictionary<(DataRow, DataColumn), DateTime> RepeatedTimes(DataTable table, TimeZoneInfo zone)
    {
        var found = new Dictionary<(DataRow, DataColumn), DateTime>();
        if (!zone.SupportsDaylightSavingTime) return found;
        foreach (var column in table.Columns.Cast<DataColumn>().Where(c => c.DataType == typeof(DateTime)))
        {
            foreach (DataRow row in table.Rows)
            {
                if (row[column] is DateTime utc && zone.IsAmbiguousTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone))) found[(row, column)] = utc;
            }
        }
        return found;
    }

    /// <summary>The rows that something can be done on the instance of</summary>
    private static HashSet<DataRow> RowsFor(InstanceActionLink link, DataTable table, ReportScope scope)
    {
        var instances = scope.Node.Root.Instances.ToDictionary(i => i.InstanceID);
        // What is read from an instance doesn't say which
        var hasInstance = table.Columns.Contains("InstanceID");
        return table.Rows.Cast<DataRow>().Where(r => (hasInstance ? r["InstanceID"] as int? : scope.InstanceID) is { } id && instances.TryGetValue(id, out var instance) && link.IsFor(r, instance)).ToHashSet();
    }

    private static bool IsInsights(DataTable table) => table.Columns.Count == 2 && table.Columns.Contains(InsightSeverity) && table.Columns.Contains(Insight);

    private static DateTime Local(DateTime utc, ReportScope scope) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), scope.Zone);
}
