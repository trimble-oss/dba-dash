using DBADash.Reports;
using System.Text.Json;

namespace DBADashWeb.Reports;

/// <summary>How someone has set out the columns of a grid, by their names.  Columns that have since gone are ignored, and new ones are where they would be anyway</summary>
public sealed record GridLayout
{
    public const int MinWidth = 30;
    public const int MaxWidth = 2000;
    private const int MaxColumns = 1000;

    public static readonly GridLayout Default = new();

    /// <summary>Columns that are usually shown, and were hidden</summary>
    public IReadOnlySet<string> Hidden { get; init; } = new HashSet<string>();

    /// <summary>Columns that aren't usually shown, and were added</summary>
    public IReadOnlySet<string> Added { get; init; } = new HashSet<string>();

    /// <summary>Empty until a column is moved</summary>
    public IReadOnlyList<string> Order { get; init; } = [];

    /// <summary>In pixels, for the columns that were given one</summary>
    public IReadOnlyDictionary<string, int> Widths { get; init; } = new Dictionary<string, int>();

    /// <summary>The last of the columns that stay in view when the grid is scrolled sideways</summary>
    public string? FrozenTo { get; init; }

    public bool IsDefault => Hidden.Count == 0 && Added.Count == 0 && Order.Count == 0 && Widths.Count == 0 && FrozenTo == null;

    /// <param name="width">Null for as wide as it needs to be</param>
    public GridLayout Resize(string column, int? width)
    {
        var widths = new Dictionary<string, int>(Widths);
        widths.Remove(column);
        if (width is { } set) widths[column] = Math.Clamp(set, MinWidth, MaxWidth);
        return this with { Widths = widths };
    }

    /// <summary>Moves a column to where another one is</summary>
    /// <param name="shown">The names of the columns as they are</param>
    public GridLayout Move(IReadOnlyList<string> shown, int from, int to)
    {
        if (from == to || from < 0 || to < 0 || from >= shown.Count || to >= shown.Count) return this;
        var order = shown.ToList();
        order.RemoveAt(from);
        order.Insert(to, shown[from]);
        // As many are frozen as there were, whichever they are now
        var frozen = FrozenTo == null ? -1 : shown.ToList().IndexOf(FrozenTo);
        return this with { Order = order, FrozenTo = frozen < 0 ? FrozenTo : order[frozen] };
    }

    /// <summary>Puts columns in the order that was chosen.  One that isn't in it goes after the one it usually follows</summary>
    public IReadOnlyList<ReportColumn> Arrange(IReadOnlyList<ReportColumn> columns)
    {
        if (Order.Count == 0) return columns;
        var byName = columns.ToDictionary(c => c.Column.ColumnName);
        var arranged = Order.Distinct().Select(byName.GetValueOrDefault).OfType<ReportColumn>().ToList();
        for (var i = 0; i < columns.Count; i++)
        {
            if (!arranged.Contains(columns[i])) arranged.Insert(i == 0 ? 0 : arranged.IndexOf(columns[i - 1]) + 1, columns[i]);
        }
        return arranged;
    }

    /// <summary>What is kept in the browser</summary>
    private sealed record Saved(string[]? Hidden, string[]? Added, string[]? Order, Dictionary<string, int>? Widths, string? FrozenTo);

    public string ToJson() => JsonSerializer.Serialize(new Saved([.. Hidden], [.. Added], [.. Order], new Dictionary<string, int>(Widths), FrozenTo));

    /// <summary>A layout from the browser, which could be anything</summary>
    public static GridLayout? FromJson(string json)
    {
        try
        {
            if (JsonSerializer.Deserialize<Saved>(json) is not { } saved) return null;
            var layout = new GridLayout
            {
                Hidden = Names(saved.Hidden).ToHashSet(),
                Added = Names(saved.Added).ToHashSet(),
                Order = Names(saved.Order).Distinct().ToList(),
                Widths = (saved.Widths ?? []).Take(MaxColumns).ToDictionary(w => w.Key, w => Math.Clamp(w.Value, MinWidth, MaxWidth)),
                FrozenTo = saved.FrozenTo
            };
            return layout.IsDefault ? null : layout;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IEnumerable<string> Names(string?[]? names) => (names ?? []).OfType<string>().Take(MaxColumns);
}
