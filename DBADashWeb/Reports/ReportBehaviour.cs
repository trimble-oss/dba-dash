using DBADash.PerformanceInsights;
using DBADash.Reports;
using DBADashGUI.CustomReports;
using DBADashWeb.Data;
using Microsoft.Data.SqlClient;
using System.Data;

namespace DBADashWeb.Reports;

/// <param name="Request">For the other snapshot, or null if there isn't one</param>
/// <param name="Note">Something to say about it</param>
public sealed record SnapshotMove(ReportRequest? Request, string? Note = null);

/// <summary>What a tab does besides running its procedure and showing the result: a chart of a row that is chosen, or something to compare the rows to.</summary>
public abstract class ReportBehaviour
{
    /// <summary>Parameters of the report that are for the app rather than the procedure</summary>
    public virtual IReadOnlySet<string> Options { get; } = new HashSet<string>();

    /// <summary>Those of them that only change the charts, so the rows aren't loaded again.  Their pickers are there while there is a chart</summary>
    public virtual IReadOnlySet<string> ChartOptions { get; } = new HashSet<string>();

    /// <summary>Those to keep when someone leaves the tab and comes back, and for other nodes: they mean the same for all of them</summary>
    public virtual IReadOnlySet<string> Remembered { get; } = new HashSet<string>();

    /// <summary>Those to keep only for the node they were chosen for</summary>
    public virtual IReadOnlySet<string> RememberedForNode { get; } = new HashSet<string>();

    /// <summary>The report's pickers, where what there is to choose or the default depends on what it is for</summary>
    public virtual IEnumerable<Picker> Pickers(CustomReport report, ReportScope scope) => report.Pickers ?? [];

    /// <summary>Is there something to choose for a parameter, with what it is for and what else was chosen?</summary>
    public virtual bool Offers(ReportRequest request, ReportScope scope, string parameter) => true;

    /// <summary>The column that the rows are in the order of, largest first.  Null for the procedure's own order</summary>
    public virtual string? SortBy => null;

    /// <summary>The columns that the filter looks in, or null for all that are shown</summary>
    public virtual IReadOnlySet<string>? FilterColumns => null;

    public virtual void AddParameters(List<SqlParameter> parameters, ReportRequest request, ReportScope scope)
    {
    }

    /// <summary>Adds what the procedure doesn't return to its rows</summary>
    public virtual Task CompleteAsync(PerformanceReportCharts.RunProcedure run, ReportRequest request, ReportScope scope, DataTable table) => Task.CompletedTask;

    /// <summary>Changes how the columns are shown, for what was chosen</summary>
    public virtual void Describe(ReportRequest request, ReportScope scope, ReportResultLayout layout)
    {
    }

    public virtual Task<List<ReportChart>> LoadChartsAsync(PerformanceReportCharts.RunProcedure run, ReportRequest request, ReportScope scope, IReadOnlyList<DataRow> rows) => Task.FromResult(new List<ReportChart>());

    /// <summary>Something to say above the rows</summary>
    /// <param name="rows">How many there are</param>
    public virtual string? Note(ReportRequest request, ReportScope scope, int rows) => null;

    /// <summary>What is worth knowing about the rows, for cards above them</summary>
    /// <param name="table">As the procedure returned them, before any filter</param>
    public virtual Task<IReadOnlyList<PerformanceInsightItem>> GetInsightsAsync(Repository repository, ReportRequest request, DataTable table, CancellationToken token) => Task.FromResult<IReadOnlyList<PerformanceInsightItem>>([]);

    /// <summary>Is a column's link any use with what was chosen?</summary>
    public virtual bool HasLink(ReportRequest request, string column) => true;

    /// <summary>Is it the row that the chart is of?</summary>
    public virtual bool IsCurrent(ReportRequest request, DataRow row) => false;

    /// <summary>The same without the chart of what was chosen, which is the first.  Null if there isn't one that can be closed</summary>
    public virtual ReportRequest? WithoutChart(ReportRun run) => null;

    /// <summary>When what is shown was collected, in UTC, for a report of one snapshot that there are others to move to</summary>
    public virtual DateTime? SnapshotOf(ReportRequest request) => null;

    /// <summary>Is there a snapshot before and after it, or only the latest to go to?</summary>
    public virtual bool HasNeighbours(ReportRequest request) => false;

    /// <summary>The same for another snapshot</summary>
    public virtual Task<SnapshotMove> MoveAsync(Repository repository, ReportRequest request, SnapshotTo to, Func<DateTime, string> format, CancellationToken token) => throw new NotSupportedException();

    /// <summary>Is the report's collection any use with what was chosen?</summary>
    public virtual bool CanCollect(ReportRequest request) => true;

    /// <summary>Would the requests give the same rows?</summary>
    public bool HasSameRows(ReportRequest a, ReportRequest b)
    {
        if (!ReferenceEquals(a.Report, b.Report) || !ReferenceEquals(a.Filters, b.Filters)) return false;
        var (x, y) = (Rest(a), Rest(b));
        return x.Count == y.Count && x.All(v => y.TryGetValue(v.Key, out var other) && Equals(v.Value, other));

        Dictionary<string, object?> Rest(ReportRequest request) => request.Values.Where(v => !ChartOptions.Contains(v.Key)).ToDictionary(StringComparer.OrdinalIgnoreCase);
    }
}
