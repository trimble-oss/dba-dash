using DBADash.Deadlock;
using DBADash.Deadlock.Analysis;
using DBADash.Deadlock.Interaction;
using DBADash.Deadlock.Layout;
using DBADash.Deadlock.Model;
using DBADash.Deadlock.Skia;
using DBADash.Reports;
using DBADashWeb.Reports;
using SkiaSharp;
using System.Data;
using System.Globalization;

namespace DBADashWeb.Viewers;

/// <summary>Properties of a process or a resource that belong together</summary>
public sealed record DeadlockSection(string Name, IReadOnlyList<(string Name, string? Value)> Rows, string? Sql = null);

/// <summary>A deadlock in the viewer: its drawing, what is selected in it, and its lists.  All but how it is shown is the Windows app's.</summary>
public sealed class DeadlockView : IGraph, IDisposable
{
    private readonly DeadlockFonts fonts = new();
    private readonly DeadlockViewController controller;

    public DeadlockView(DeadlockGraph graph, DeadlockLayoutStyle style)
    {
        Graph = graph;
        Style = style;
        var layout = new DeadlockLayoutEngine(new SkiaTextMeasurer(fonts), new DeadlockLayoutOptions { Style = style }).Layout(graph);
        controller = new DeadlockViewController(layout, new DeadlockViewOptions { ShowStatementLinkAlways = true });
        controller.SetViewport(new LayoutSize(layout.Bounds.Width, layout.Bounds.Height));
        controller.ResetView();
        Summary = DeadlockGrids.Summarise(graph, layout.Cycle.Count);
        Findings = FindingGrid(DeadlockAnalyser.Analyse(graph));
        Processes = ProcessGrid(graph);
        Resources = ResourceGrid(graph);
    }

    public DeadlockGraph Graph { get; }
    public DeadlockLayoutStyle Style { get; }
    public string Summary { get; }
    public RunResult Findings { get; }
    public RunResult Processes { get; }
    public RunResult Resources { get; }

    public DeadlockProcess? SelectedProcess => (controller.SelectedNode as DeadlockProcessNode)?.Process;
    public DeadlockResource? SelectedResource => (controller.SelectedNode as DeadlockResourceNode)?.Resource;

    public GraphImage Draw(bool dark)
    {
        var palette = dark ? DeadlockPalette.Dark() : DeadlockPalette.Light();
        palette.Background = dark ? new SKColor(0x25, 0x2A, 0x2E) : SKColors.White;
        palette.EdgeLabelBackground = palette.Background.WithAlpha(224);
        var bounds = controller.Layout.Bounds;
        using var renderer = new DeadlockRenderer(fonts, palette);
        return GraphImage.Draw(bounds.Width, bounds.Height, bounds.Height / 2, canvas => renderer.Render(canvas, controller));
    }

    public GraphTip? Tip(double x, double y)
    {
        controller.SetHover(new LayoutPoint(x, y));
        try
        {
            if (controller.HoveredTooltip is not { } tip || controller.HoveredNode is not { } node) return null;
            var bounds = controller.ToScreen(node.Bounds);
            return new GraphTip(tip.Title, tip.Subtitle, tip.Rows.Select(r => new GraphTipRow(r.Label, r.Value, null)).ToList(), null, [bounds.Left, bounds.Top, bounds.Right, bounds.Bottom]);
        }
        finally
        {
            controller.ClearHover(); // Or it would be drawn too
        }
    }

    /// <summary>Selects what is there</summary>
    /// <returns>The statement, if it was that which was clicked</returns>
    public string? Click(double x, double y)
    {
        var point = new LayoutPoint(x, y);
        if (controller.StatementLinkAt(point) is DeadlockProcessNode { Process.PrimaryStatement: { Length: > 0 } statement }) return statement;
        controller.SelectAt(point);
        return null;
    }

    public void ClearSelection() => controller.ClearSelection();

    /// <returns>Where it is</returns>
    public double[]? Select(DeadlockProcess process) => Select(controller.Layout.Nodes.OfType<DeadlockProcessNode>().FirstOrDefault(n => ReferenceEquals(n.Process, process)));

    public double[]? Select(DeadlockResource resource) => Select(controller.Layout.Nodes.OfType<DeadlockResourceNode>().FirstOrDefault(n => ReferenceEquals(n.Resource, resource)));

    private double[]? Select(DeadlockNode? node)
    {
        controller.Select(node);
        if (node == null) return null;
        var bounds = controller.ToScreen(node.Bounds);
        return [bounds.Centre.X, bounds.Centre.Y];
    }

    public void Dispose() => fonts.Dispose();

    #region Lists

    /// <summary>In the findings: the process to go to</summary>
    public const string FindingProcess = "Process";

    private static RunResult FindingGrid(IReadOnlyList<DeadlockFinding> findings)
    {
        var table = new DataTable();
        foreach (var name in new[] { "Severity", "Finding", "Detail", "Involves" }) table.Columns.Add(name, typeof(string));
        table.Columns.Add(FindingProcess, typeof(object));
        foreach (var f in findings)
        {
            table.Rows.Add(f.Severity == DeadlockFindingSeverity.Warning ? "Warning" : f.Severity == DeadlockFindingSeverity.Advice ? "Advice" : "Info", f.Title, f.Detail,
                string.Join(", ", f.Processes.Select(p => p.DisplayName).Concat(f.Resources.Select(r => r.DisplayName))), f.Processes.FirstOrDefault());
        }
        // Warnings are about the capture rather than the deadlock - how much the rest is worth - so they are the one severity worth colouring
        return ViewerGrid.Create(table, ViewerGrid.Columns(table, FindingProcess), ["Involves"], null, row => row["Severity"] is "Warning" ? new() { ["Severity"] = new SystemReportCell(ViewerGrid.Warning) } : []);
    }

    private static RunResult ProcessGrid(DeadlockGraph graph)
    {
        var table = DeadlockGrids.Processes(graph);
        return ViewerGrid.Create(table, ViewerGrid.Columns(table, DeadlockGrids.PlansColumn, DeadlockGrids.SqlHandleColumn, DeadlockGrids.StatementStartColumn, DeadlockGrids.ModuleObjectColumn, DeadlockGrids.PlanDatabaseColumn, DeadlockGrids.ProcessIndexColumn),
            ["SPID", "Statement"], null, row => row["Victim"] is true ? new() { ["Victim"] = new SystemReportCell(ViewerGrid.Critical) } : []);
    }

    private static RunResult ResourceGrid(DeadlockGraph graph)
    {
        var table = DeadlockGrids.Resources(graph);
        return ViewerGrid.Create(table, ViewerGrid.Columns(table, DeadlockGrids.ResourceIndexColumn), ["Type"]);
    }

    #endregion Lists

    #region Properties

    /// <summary>About what is selected.  The same as the Windows app has: DeadlockProcessProperties and DeadlockResourceProperties.</summary>
    public IReadOnlyList<DeadlockSection> Properties()
    {
        if (SelectedProcess is { } p)
        {
            return
            [
                new("Session", [("SPID", Text(p.Spid)), ("ECID", Text(p.Ecid)), ("Status", p.Status), ("Login", p.LoginName), ("Host", p.HostName), ("Host PID", Text(p.HostPid)), ("Application", p.ClientApp), ("Is Victim", p.IsVictim ? "Yes" : "No")]),
                new("Database & Isolation", [("Database", p.CurrentDatabaseName), ("Isolation Level", p.IsolationLevel)]),
                new("Locking", [("Lock Mode", p.LockMode), ("Wait Resource", p.WaitResource), ("Wait (ms)", p.WaitTime is { } w ? Text((long)w.TotalMilliseconds) : null), ("Deadlock Priority", Text(p.Priority))]),
                new("Transaction", [("Tran Count", Text(p.TransactionCount)), ("Log Used (bytes)", Text(p.LogUsed)), ("Transaction Name", p.TransactionName), ("Last Transaction Started", Text(p.LastTransactionStarted)), ("Last Batch Started", Text(p.LastBatchStarted)), ("Last Batch Completed", Text(p.LastBatchCompleted))]),
                new("Input Buffer", [], p.InputBuffer),
                // Innermost first: what was running when it blocked, then what called it
                .. p.ExecutionStack.Select((f, i) => new DeadlockSection($"Execution Stack {i + 1}{(ReferenceEquals(f, p.PrimaryFrame) ? " (primary)" : null)}",
                    [("Procedure", f.ProcedureName), ("Line", Text(f.Line)), ("Statement Start", Text(f.StatementStart)), ("Statement End", Text(f.StatementEnd)), ("SQL Handle", f.SqlHandle)], f.Sql))
            ];
        }
        if (SelectedResource is { } r)
        {
            return
            [
                new("Resource", [("Type", r.TypeName), ("Object", r.ObjectName), ("Index", r.IndexName), ("Database", r.DatabaseName), ("Database ID", Text(r.DatabaseId)), ("Mode", r.Mode), ("Page", r.PageKey), ("HoBt ID", Text(r.HobtId)), ("Associated Object ID", Text(r.AssociatedObjectId))]),
                new("Owners", Participants(r.Owners)),
                new("Waiters", Participants(r.Waiters))
            ];
        }
        return [];
    }

    private static List<(string, string?)> Participants(IReadOnlyList<DeadlockResourceParticipant> participants) =>
        participants.Select(p => (p.Process?.DisplayName ?? p.ProcessId, (string?)string.Join(", ", new[] { p.Mode, p.RequestType }.Where(t => !string.IsNullOrWhiteSpace(t))))).ToList();

    private static string? Text(object? value) => value switch
    {
        null => null,
        DateTime d => d.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture), // The server's time, as it is in the graph
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)
    };

    #endregion Properties
}
