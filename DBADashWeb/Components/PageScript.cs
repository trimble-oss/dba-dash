using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace DBADashWeb.Components;

/// <summary>The few things that need the browser: wwwroot/js/app.js.</summary>
public sealed class PageScript(IJSRuntime js) : IAsyncDisposable
{
    /// <summary>In bytes: more than the script keeps</summary>
    private const int MaxLayouts = 2_000_000;

    private readonly HashSet<string> colors = [];
    private Task<IJSObjectReference>? module;

    private Task<IJSObjectReference> Module => module ??= js.InvokeAsync<IJSObjectReference>("import", "./js/app.js").AsTask();

    /// <summary>The browser's time zone, or UTC if it isn't one this server knows</summary>
    public async Task<TimeZoneInfo> TimeZoneAsync() =>
        TimeZoneInfo.TryFindSystemTimeZoneById(await (await Module).InvokeAsync<string?>("timeZone") ?? string.Empty, out var zone) ? zone : TimeZoneInfo.Utc;

    public async Task StartAsync() => await (await Module).InvokeVoidAsync("start");

    public async Task CloseAsync(ElementReference menu) => await (await Module).InvokeVoidAsync("close", menu);

    public async Task ShowAsync(string elementId) => await (await Module).InvokeVoidAsync("show", elementId);

    /// <summary>What there is for the charts of a report now.  It is told when that changes, until it is taken off the page</summary>
    public async Task<ChartSpace> WatchSizeAsync(ElementReference element, DotNetObjectReference<ReportView> report) =>
        await (await Module).InvokeAsync<ChartSpace>("watchSize", element, report);

    /// <summary>Adds the rules for colours the page doesn't have yet</summary>
    public async Task AddColorsAsync(IEnumerable<string> colors)
    {
        var added = colors.Where(this.colors.Add).ToArray();
        if (added.Length > 0) await (await Module).InvokeVoidAsync("addColors", (object)added);
    }

    /// <summary>Tells a grid when a cell is right-clicked.  See watchCells in app.js</summary>
    public async Task WatchCellsAsync(ElementReference element, DotNetObjectReference<ReportGrid> grid) => await (await Module).InvokeVoidAsync("watchCells", element, grid);

    /// <summary>Opens a menu over the page, under something or at a place on it.  The menu is told when the browser closes it</summary>
    public async Task OpenPopupAsync(ElementReference popup, DotNetObjectReference<Popup> menu, string? under, double x, double y) =>
        await (await Module).InvokeVoidAsync("openPopup", popup, menu, under, x, y);

    public async Task ClosePopupAsync(ElementReference popup) => await (await Module).InvokeVoidAsync("closePopup", popup);

    /// <summary>Opens a dialog, so that nothing behind it can be used.  Call close on what it returns when it has been taken off the page</summary>
    public async Task<IJSObjectReference> OpenDialogAsync(ElementReference dialog) => await (await Module).InvokeAsync<IJSObjectReference>("openDialog", dialog);

    /// <summary>Starts a graph: its zooming, scrolling and tooltips.  See graph in app.js</summary>
    public async Task<IJSObjectReference> StartGraphAsync(ElementReference element, DotNetObjectReference<GraphView> view) =>
        await (await Module).InvokeAsync<IJSObjectReference>("graph", element, view);

    /// <summary>Starts a timeline: what is done to it, and its tooltips.  See timeline in app.js</summary>
    public async Task<IJSObjectReference> StartTimelineAsync(ElementReference canvas, DotNetObjectReference<TimelinePicture> picture) =>
        await (await Module).InvokeAsync<IJSObjectReference>("timeline", canvas, picture);

    /// <summary>Keeps a setting in this browser, for next time</summary>
    public async Task RememberAsync(string name, int[] value) => await (await Module).InvokeVoidAsync("remember", name, value);

    /// <summary>A setting kept in this browser, which could be anything, or null</summary>
    public async Task<int[]?> RecallAsync(string name) => await (await Module).InvokeAsync<int[]?>("recall", name);

    /// <summary>Keeps the layout of a grid in this browser</summary>
    /// <param name="layout">As JSON, or null for none</param>
    public async Task RememberLayoutAsync(string name, string? layout) => await (await Module).InvokeVoidAsync("rememberLayout", name, layout);

    /// <summary>The layouts kept in this browser, as JSON by their names</summary>
    public async Task<string> RecallLayoutsAsync()
    {
        // In a stream, as together they could be more than the browser can send in one message
        await using var text = await (await Module).InvokeAsync<IJSStreamReference>("recallLayouts");
        await using var stream = await text.OpenReadStreamAsync(MaxLayouts);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }

    /// <summary>Sets the widths of a grid's columns, and which stay in view.  See layOut in app.js</summary>
    /// <param name="widths">In pixels, with a null for each that is as wide as it needs to be</param>
    public async Task LayOutAsync(ElementReference element, int?[] widths, int frozen) => await (await Module).InvokeVoidAsync("layOut", element, widths, frozen);

    /// <summary>Opens another site in a new tab, which isn't told anything about this one</summary>
    public async Task OpenAsync(string address) => await (await Module).InvokeVoidAsync("openLink", address);

    /// <summary>As the browser's back button</summary>
    public async Task BackAsync(Reports.PageHistory history)
    {
        if (history.GoBack()) await (await Module).InvokeVoidAsync("back");
    }

    /// <returns>False if the browser doesn't allow it</returns>
    public async Task<bool> CopyAsync(string text)
    {
        using var stream = new DotNetStreamReference(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text)));
        return await (await Module).InvokeAsync<bool>("copy", stream);
    }

    public async Task DownloadAsync(string fileName, byte[] content)
    {
        using var stream = new DotNetStreamReference(new MemoryStream(content));
        await (await Module).InvokeVoidAsync("download", fileName, stream);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (module is { IsCompletedSuccessfully: true }) await (await module).DisposeAsync();
        }
        catch (JSDisconnectedException)
        {
            // The page has gone, and the script with it
        }
    }
}
