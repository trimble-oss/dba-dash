using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace DBADashWeb.Components;

/// <summary>The few things that need the browser: wwwroot/js/app.js.</summary>
public sealed class PageScript(IJSRuntime js) : IAsyncDisposable
{
    private Task<IJSObjectReference>? module;

    private Task<IJSObjectReference> Module => module ??= js.InvokeAsync<IJSObjectReference>("import", "./js/app.js").AsTask();

    /// <summary>The browser's time zone, or UTC if it isn't one this server knows</summary>
    public async Task<TimeZoneInfo> TimeZoneAsync() =>
        TimeZoneInfo.TryFindSystemTimeZoneById(await (await Module).InvokeAsync<string?>("timeZone") ?? string.Empty, out var zone) ? zone : TimeZoneInfo.Utc;

    public async Task StartAsync() => await (await Module).InvokeVoidAsync("start");

    public async Task CloseAsync(ElementReference menu) => await (await Module).InvokeVoidAsync("close", menu);

    public async Task ShowAsync(string elementId) => await (await Module).InvokeVoidAsync("show", elementId);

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
