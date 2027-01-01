using DBADash.Reports;

namespace DBADashWeb.Reports;

/// <summary>What someone has chosen for a grid: its filters, columns and groups</summary>
public sealed record GridState
{
    public static readonly GridState Default = new();

    public IReadOnlyList<ColumnFilter> Filters { get; init; } = [];

    public GridLayout Layout { get; init; } = GridLayout.Default;

    /// <summary>The columns that were hidden for having nothing in them.  That isn't kept with the layout, as there could be something in them next time</summary>
    public IReadOnlySet<string> Empty { get; init; } = new HashSet<string>();

    /// <summary>What the rows are grouped by, or null if they aren't</summary>
    public GridGrouping? Grouping { get; init; }

    /// <summary>What was chosen for the grid of the groups</summary>
    public GridState? Groups { get; init; }

    /// <summary>The filters for the rows of the group that was opened.  Empty when it is the groups that are shown</summary>
    public IReadOnlyList<ColumnFilter> Within { get; init; } = [];

    /// <summary>Does it have the same rows in the same order?  The columns can be different</summary>
    public bool HasSameRows(GridState other) => ReferenceEquals(Filters, other.Filters) && ReferenceEquals(Within, other.Within) && ReferenceEquals(Grouping, other.Grouping);

    public GridState Hide(params IEnumerable<string> columns)
    {
        var names = columns.ToList();
        return this with { Layout = Layout with { Hidden = Layout.Hidden.Union(names.Except(Layout.Added)).ToHashSet(), Added = Layout.Added.Except(names).ToHashSet() } };
    }

    public GridState Show(params IEnumerable<string> columns)
    {
        var names = columns.ToList();
        return this with
        {
            Layout = Layout with { Added = Layout.Added.Union(names.Except(Layout.Hidden).Except(Empty)).ToHashSet(), Hidden = Layout.Hidden.Except(names).ToHashSet() },
            Empty = Empty.Except(names).ToHashSet()
        };
    }

    public bool IsHidden(string column) => Layout.Hidden.Contains(column) || Empty.Contains(column);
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
