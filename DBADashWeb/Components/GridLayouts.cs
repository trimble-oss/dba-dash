using DBADashWeb.Reports;
using Microsoft.JSInterop;
using System.Text.Json;

namespace DBADashWeb.Components;

/// <summary>The layouts of grids, which are kept in the browser.  They are all read when the page opens, so that a grid is right when it is first shown.</summary>
public sealed class GridLayouts(PageScript script)
{
    private readonly Dictionary<string, GridLayout> layouts = [];

    /// <summary>What to keep the layout of a report's result under</summary>
    public static string NameOf(ReportRequest request, RunResult result) => $"{request.Report.SchemaName}.{request.Report.ProcedureName}/{request.Report.ReportName}#{result.Index}";

    public async Task LoadAsync()
    {
        try
        {
            var saved = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(await script.RecallLayoutsAsync());
            foreach (var (name, layout) in saved ?? [])
            {
                if (GridLayout.FromJson(layout.GetRawText()) is { } valid) layouts[name] = valid;
            }
        }
        catch (Exception ex) when (ex is JsonException or JSException or IOException or ArgumentOutOfRangeException)
        {
            // They are as they would be for someone new
        }
    }

    public GridLayout Of(string name) => layouts.GetValueOrDefault(name) ?? GridLayout.Default;

    public async Task SetAsync(string name, GridLayout layout)
    {
        if (layout.IsDefault) layouts.Remove(name);
        else layouts[name] = layout;
        try
        {
            await script.RememberLayoutAsync(name, layout.IsDefault ? null : layout.ToJson());
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or OperationCanceledException)
        {
            // Only for now, then
        }
    }
}
