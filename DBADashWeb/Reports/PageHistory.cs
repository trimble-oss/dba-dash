using Microsoft.AspNetCore.Components;

namespace DBADashWeb.Reports;

/// <param name="Text">What rows have to have in any column</param>
/// <param name="Columns">The filters of the columns of each result, by its index</param>
public sealed record ReportFilters(string? Text, IReadOnlyDictionary<int, IReadOnlyList<ColumnFilter>> Columns)
{
    public static readonly ReportFilters None = new(null, new Dictionary<int, IReadOnlyList<ColumnFilter>>());

    public IReadOnlyList<ColumnFilter> Of(int result) => Columns.GetValueOrDefault(result) ?? [];

    public ReportFilters With(int result, IReadOnlyList<ColumnFilter> filters) => this with { Columns = new Dictionary<int, IReadOnlyList<ColumnFilter>>(Columns) { [result] = filters } };
}

/// <param name="Request">Null for a timeline with no execution open</param>
/// <param name="Viewer">What is open over it: a text, plan or deadlock, or a job execution over a timeline</param>
public sealed record ReportStep(ReportRequest? Request, object? Viewer = null)
{
    /// <summary>The tab chosen, for something with tabs of its own</summary>
    public string? Tab { get; init; }

    /// <summary>What the rows were filtered by</summary>
    public ReportFilters Filters { get; init; } = ReportFilters.None;
}

/// <summary>
/// What the reports of a page show at each entry of the browser's history, so its back and forward buttons go through what was opened from them.
/// The browser only has the key of each entry.  One that isn't known, as after the page is loaded again, shows the tab as it starts.
/// </summary>
public sealed class PageHistory
{
    internal const int MaxEntries = 50;

    /// <param name="Opened">The report that something was opened from, to get here from the entry before</param>
    /// <param name="From">What it showed then</param>
    private sealed record Entry(Dictionary<string, ReportStep> Reports, string? Opened = null, string? From = null);

    private readonly Dictionary<string, Entry> entries = new() { [string.Empty] = new([]) };
    private readonly Queue<string> keys = new([string.Empty]);

    /// <summary>The entry that is shown</summary>
    public string Current { get; private set; } = string.Empty;

    /// <summary>The browser has been asked for another entry, and hasn't answered yet</summary>
    public bool IsMoving { get; private set; }

    public bool Has(string? key) => entries.ContainsKey(key ?? string.Empty);

    /// <summary>The browser is at an entry</summary>
    public void Open(string? key)
    {
        IsMoving = false;
        key ??= string.Empty;
        // A viewer can keep all of a result in memory, so it's only for as long as it's open
        if (key != Current && entries.TryGetValue(Current, out var left))
        {
            foreach (var (report, step) in left.Reports.Where(r => r.Value.Viewer != null).ToList()) left.Reports[report] = step with { Viewer = null };
        }
        Current = key;
        if (!Has(key)) Add(key, new Entry([]));
    }

    /// <summary>What a report shows, or null if nothing has been opened or chosen in it</summary>
    public ReportStep? For(string report) => entries.GetValueOrDefault(Current)?.Reports.GetValueOrDefault(report);

    /// <summary>What the report showed before what it shows now was opened from it, or null if there is nothing to go back to</summary>
    public string? BackTo(string report) => entries.GetValueOrDefault(Current) is { } entry && entry.Opened == report ? entry.From : null;

    /// <summary>Something else was chosen for what the report shows, which isn't a step to go back over</summary>
    public void Replace(string report, ReportStep step)
    {
        if (entries.TryGetValue(Current, out var entry)) entry.Reports[report] = step;
    }

    /// <summary>Something was opened from a report</summary>
    /// <returns>The key of the entry for the browser to add</returns>
    public string Push(string report, string from, ReportStep step)
    {
        var key = NewKey();
        Add(key, new Entry(new Dictionary<string, ReportStep>(entries.GetValueOrDefault(Current)?.Reports ?? []) { [report] = step }, report, from));
        IsMoving = true;
        return key;
    }

    /// <summary>The browser is asked to go back</summary>
    /// <returns>Whether to: not if it is already going somewhere, as with the second click of a double-click</returns>
    public bool GoBack() => !IsMoving && (IsMoving = true);

    /// <summary>A key that no other page has used, as the browser keeps them when the page is loaded again</summary>
    public static string NewKey() => Guid.NewGuid().ToString("N");

    /// <summary>Opens something from a report by adding it to the browser's history.  It is shown once the browser is there, as when it is gone back to</summary>
    public void Open(NavigationManager navigation, string report, string from, ReportStep step)
    {
        if (!IsMoving) navigation.NavigateTo(navigation.Uri, new NavigationOptions { HistoryEntryState = Push(report, from, step) });
    }

    private void Add(string key, Entry entry)
    {
        entries[key] = entry;
        keys.Enqueue(key);
        while (keys.Count > MaxEntries)
        {
            var oldest = keys.Dequeue();
            if (oldest == Current) keys.Enqueue(oldest);
            else entries.Remove(oldest);
        }
    }
}
