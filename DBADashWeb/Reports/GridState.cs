using DBADash.Reports;

namespace DBADashWeb.Reports;

/// <summary>What someone has chosen for a grid: its filters and columns</summary>
public sealed record GridState
{
    public static readonly GridState Default = new();

    public IReadOnlyList<ColumnFilter> Filters { get; init; } = [];

    /// <summary>The names of the columns that are hidden but would be shown, or the other way round</summary>
    public IReadOnlySet<string> Toggled { get; init; } = new HashSet<string>();

    public GridState Toggle(params IEnumerable<string> columns)
    {
        var toggled = Toggled.ToHashSet();
        toggled.SymmetricExceptWith(columns);
        return this with { Toggled = toggled };
    }
}

/// <summary>What someone has chosen for the results of a report</summary>
/// <param name="Text">What rows have to have in any column</param>
/// <param name="Grids">By the index of the result</param>
public sealed record ReportGrids(string? Text, IReadOnlyDictionary<int, GridState> Grids)
{
    public static readonly ReportGrids Default = new(null, new Dictionary<int, GridState>());

    public GridState Of(int result) => Grids.GetValueOrDefault(result) ?? GridState.Default;

    public ReportGrids With(int result, GridState state) => this with { Grids = new Dictionary<int, GridState>(Grids) { [result] = state } };
}
