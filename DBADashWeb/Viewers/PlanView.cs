using DBADash.QueryPlan;
using DBADash.QueryPlan.Indexes;
using DBADash.QueryPlan.Interaction;
using DBADash.QueryPlan.Layout;
using DBADash.QueryPlan.Model;
using DBADash.QueryPlan.Skia;
using DBADash.Reports;
using DBADashWeb.Reports;
using SkiaSharp;
using System.Data;
using System.Globalization;

namespace DBADashWeb.Viewers;

/// <summary>A list of the plan viewer, on a tab of its own</summary>
/// <param name="Script">T-SQL to show below it</param>
public sealed record PlanList(string Name, int Count, RunResult Grid, bool Wrap = false, string? Script = null, string? Note = null);

/// <summary>A line of the properties of an operator or statement</summary>
/// <param name="FullText">What there is to open, or null if the value says it all</param>
public sealed record PlanPropertyRow(int Depth, string Name, string? Value, string? FullText, bool IsHeading, string? Level = null);

/// <summary>
/// A statement of a plan in the viewer: its drawing, what is selected in it, and its lists.  The drawing, layout, tooltips and findings are the
/// Windows app's; this is what QueryPlanViewerControl does with them there.
/// </summary>
public sealed class PlanView : IGraph, IDisposable
{
    /// <summary>Text longer than this is opened rather than read in the properties</summary>
    private const int LongText = 120;

    private readonly PlanFonts fonts = new();
    private readonly PlanLayoutOptions options = new();
    private readonly PlanViewController controller;
    private readonly PlanIndexAdvice advice;

    /// <param name="withDefinitions">Whether the definitions of its tables can be opened</param>
    public PlanView(PlanStatement statement, PlanNodeWidth width = PlanNodeWidth.Normal, PlanColumnSpacing spacing = PlanColumnSpacing.Normal, bool withDefinitions = false)
    {
        Statement = statement;
        options.SetNodeWidth(width);
        options.SetColumnSpacing(spacing);
        controller = new PlanViewController(new PlanLayoutEngine(new SkiaPlanTextMeasurer(fonts), options).Layout(statement));
        advice = PlanIndexAdvice.For(statement, _ => null); // The tables' definitions would have to come from the instance
        Summary = PlanGrids.Summarise(statement, statement.Operators.Count());
        Metrics = Enum.GetValues<PlanHeatMetric>().Where(controller.Layout.Metrics.Supports).ToList();
        Lists = [.. new[] { Operators(), Insights(), MissingIndexes(), Tables(withDefinitions), Expressions(), Parameters(), Waits() }.Where(l => l.Count > 0)];
        Place();
    }

    public PlanStatement Statement { get; }
    public string Summary { get; }
    public IReadOnlyList<PlanHeatMetric> Metrics { get; }
    public IReadOnlyList<PlanList> Lists { get; }

    /// <summary>Null when it is the statement that is described</summary>
    public PlanOperator? Selected => controller.SelectedNode?.Operator;

    /// <summary>What the bars on the operators measure</summary>
    public PlanHeatMetric Metric { get => controller.HeatMetric; set => controller.HeatMetric = value; }

    public bool HasCollapsed => controller.Layout.HasCollapsedNodes;
    public int Matches => controller.Matches.Count;
    public int Match => controller.MatchIndex + 1;

    public GraphImage Draw(bool dark)
    {
        var palette = dark ? PlanPalette.Dark() : PlanPalette.Light();
        palette.Background = dark ? new SKColor(0x25, 0x2A, 0x2E) : SKColors.White;
        palette.EdgeLabelBackground = palette.Background.WithAlpha(224);
        var bounds = controller.Layout.Bounds;
        using var renderer = new PlanRenderer(fonts, palette) { RecolourIconsFirst = true };
        return GraphImage.Draw(bounds.Width, bounds.Height, CentreOf(controller.Layout.Root)[1], canvas => renderer.Render(canvas, controller));
    }

    public GraphTip? Tip(double x, double y)
    {
        controller.SetHover(new LayoutPoint(x, y));
        try
        {
            if (controller.HoveredTooltip is not { } tip) return null;
            var bounds = controller.HoveredNode is { } node ? controller.ToScreen(node.Bounds) : (LayoutRect?)null;
            return new GraphTip(tip.Title, tip.Subtitle, tip.Rows.Select(r => new GraphTipRow(r.Label, r.Value, Level(r.Severity) ?? (r.IsEmphasised ? "strong" : null))).ToList(), tip.Description,
                bounds is { } b ? [b.Left, b.Top, b.Right, b.Bottom] : null);
        }
        finally
        {
            controller.ClearHover(); // Or it would be drawn too
        }
    }

    /// <summary>Selects what is there, or shows or hides an operator's inputs</summary>
    public void Click(double x, double y)
    {
        var point = new LayoutPoint(x, y);
        if (controller.CollapseToggleAt(point) is { } node)
        {
            controller.ToggleCollapse(node);
            Place();
        }
        else
        {
            controller.SelectAt(point);
        }
    }

    public void ExpandAll()
    {
        controller.ExpandAll();
        Place();
    }

    /// <summary>Lays it out again</summary>
    /// <returns>Where what is selected is now</returns>
    public double[]? Arrange(PlanNodeWidth width, PlanColumnSpacing spacing)
    {
        options.SetNodeWidth(width);
        options.SetColumnSpacing(spacing);
        controller.Relayout();
        Place();
        return controller.SelectedNode is { } node ? CentreOf(node) : null;
    }

    /// <summary>Moves the selection with the arrow keys</summary>
    public double[]? Move(string key)
    {
        if (key == "Escape") controller.ClearSelection();
        else if (Enum.TryParse<PlanNavigation>(key.Replace("Arrow", string.Empty), out var direction)) controller.MoveSelection(direction);
        Place();
        return controller.SelectedNode is { } node ? CentreOf(node) : null;
    }

    /// <returns>Where it is</returns>
    public double[]? Select(int nodeID)
    {
        controller.RevealOperator(Statement.Operators.FirstOrDefault(o => o.NodeId == nodeID));
        Place();
        return controller.SelectedNode is { } node ? CentreOf(node) : null;
    }

    /// <returns>Where the first is</returns>
    public double[]? Find(string? text)
    {
        controller.Find(text);
        controller.NextMatch(); // To the first
        return ShowMatch();
    }

    public double[]? NextMatch()
    {
        controller.NextMatch();
        return ShowMatch();
    }

    private double[]? ShowMatch()
    {
        Place();
        return Matches > 0 && controller.SelectedNode is { } node ? CentreOf(node) : null;
    }

    /// <summary>All of it at its own size, whatever the controller has moved it to.  The browser does the zooming and scrolling.</summary>
    private void Place()
    {
        controller.SetViewport(new LayoutSize(controller.Layout.Bounds.Width, controller.Layout.Bounds.Height), refit: false);
        controller.ResetView();
    }

    private double[] CentreOf(PlanNode node)
    {
        var bounds = controller.ToScreen(node.Bounds);
        return [bounds.Centre.X, bounds.Centre.Y];
    }

    public void Dispose() => fonts.Dispose();

    public static string? Level(PlanWarningSeverity? severity) => severity switch
    {
        PlanWarningSeverity.Critical => "critical",
        PlanWarningSeverity.Warning => "warning",
        _ => null
    };

    #region Properties

    /// <summary>What is worth knowing about what is selected, worst first</summary>
    public IReadOnlyList<PlanInsight> Findings => Selected is { } op ? PlanInsights.ForOperator(op, Statement) : PlanInsights.ForStatement(Statement);

    public string? Description => Selected is { } op ? PlanOperatorDescriptions.For(op) : null;

    public string AdviceFor(PlanMissingIndex index) => advice.For(index)?.Summary ?? string.Empty;

    public string ScriptFor(PlanMissingIndex index) => PlanScripts.MissingIndex(Statement, index, advice);

    /// <summary>The names in a finding that the plan made up, with what they stand for</summary>
    public string? Expanded(string? text) => PlanExpressions.ExpandedReferencesIn(Statement, text) is { Length: > 0 } expanded ? expanded : null;

    public IReadOnlyList<PlanPropertyRow> Properties()
    {
        var rows = new List<PlanPropertyRow>();
        Add(rows, Selected?.Properties ?? Statement.Properties, 0);
        return rows;
    }

    private void Add(List<PlanPropertyRow> rows, IReadOnlyList<PlanProperty> properties, int depth)
    {
        foreach (var property in properties)
        {
            var script = string.IsNullOrEmpty(property.Script) ? null : property.Script;
            var isPredicate = property.Name is "Predicate" or "Seek Predicates";
            var full = script ?? (isPredicate ? PlanScripts.Predicate(Statement, property.Value) : property.IsExpression || property.Value?.Length > LongText ? property.ReadableValue : null);
            rows.Add(new PlanPropertyRow(depth, property.Name, script != null ? "View Script" : property.Value, full, property.HasChildren));
            if (property.IsExpression && isPredicate)
            {
                // [Expr1014] IS NOT NULL says nothing until the value is beside it
                rows.AddRange(PlanScripts.ExpressionsIn(Statement, property.Value).Select(e => new PlanPropertyRow(depth + 1, e.Name, e.DefinitionOneLine, PlanScripts.Expression(e), false)));
            }
            Add(rows, property.Children, depth + 1);
        }
    }

    #endregion Properties

    #region Lists

    public const string OperatorsTab = "Operators", InsightsTab = "Insights", MissingIndexesTab = "Missing Indexes", TablesTab = "Tables", ExpressionsTab = "Expressions", ParametersTab = "Parameters", WaitsTab = "Waits";

    /// <summary>In a list: the operator the row is about</summary>
    public const string NodeColumn = "NodeId";

    /// <summary>In a list: the row's place in the plan's own list</summary>
    public const string IndexColumn = "RowIndex";

    /// <summary>In the list of tables: opens the table's definition</summary>
    public const string DefinitionColumn = "Definition";

    private static readonly PlanGridColumn Node = new(NodeColumn, "Node", typeof(int));
    private static readonly PlanGridColumn Index = new(IndexColumn, "Index", typeof(int));

    /// <summary>The statements of a plan</summary>
    public static RunResult StatementGrid(IReadOnlyList<PlanStatementSummary> summaries)
    {
        var empty = PlanStatementGrid.EmptyColumns(summaries);
        return ViewerGrid.Create(PlanStatementGrid.Build(summaries), PlanStatementGrid.Columns.Where(c => !empty.Contains(c.Name)), [PlanStatementGrid.Ordinal, PlanStatementGrid.Statement],
            [PlanStatementGrid.CostPercent, PlanStatementGrid.Elapsed, "EstimatedCost", "Cpu"], row =>
            {
                var cells = new Dictionary<string, SystemReportCell>();
                if (row[PlanStatementGrid.EstimateError] is double error) cells[PlanStatementGrid.EstimateError] = EstimateError(error);
                if (row[PlanStatementGrid.Warnings] is > 0) cells[PlanStatementGrid.Warnings] = new SystemReportCell(row[PlanStatementGrid.Critical] is true ? ViewerGrid.Critical : ViewerGrid.Warning);
                return cells;
            });
    }

    /// <summary>As PlanGrids.EstimateError writes it.  Out by an order of magnitude or more is what makes a bad plan choice.</summary>
    private static SystemReportCell EstimateError(double error) => new(error >= 10 ? ViewerGrid.Warning : null, error >= 10 ? "0'x'" : "0.#'x'");

    private PlanList Operators()
    {
        var table = PlanOperatorGrid.NewTable();
        foreach (var (_, values) in PlanOperatorGrid.Rows(Statement, OperatorTimeMode.Own)) table.Rows.Add(values);
        var empty = PlanOperatorGrid.EmptyColumns(Statement, OperatorTimeMode.Own);
        var grid = ViewerGrid.Create(table, PlanOperatorGrid.Columns.Where(c => !empty.Contains(c.Name)), [PlanOperatorGrid.Operator, PlanOperatorGrid.Insights, PlanOperatorGrid.SeekPredicate, PlanOperatorGrid.Predicate],
            [PlanOperatorGrid.CostPercent, PlanOperatorGrid.Elapsed, PlanOperatorGrid.Cpu, "LogicalReads", "PhysicalReads"], row =>
            {
                var cells = new Dictionary<string, SystemReportCell>();
                if (row[PlanOperatorGrid.EstimateError] is double error) cells[PlanOperatorGrid.EstimateError] = EstimateError(error);
                if (row[PlanOperatorGrid.WorstSeverity] is int severity) cells[PlanOperatorGrid.Insights] = new SystemReportCell(ViewerGrid.StatusOf((PlanWarningSeverity)severity));
                return cells;
            });
        return new PlanList(OperatorsTab, table.Rows.Count, grid);
    }

    private PlanList Insights()
    {
        PlanGridColumn[] columns =
        [
            new("Severity", "Severity", typeof(string)),
            new("Source", "Source", typeof(string), null, "SQL Server: a warning SQL Server put in the plan, as SSMS shows it.  DBA Dash: DBA Dash's own reading of the plan - something it records but SQL Server doesn't raise as a warning."),
            new("Operator", "Operator", typeof(string)), new("Insight", "Insight", typeof(string)), new("Detail", "Detail", typeof(string)), new("Expanded", "In Full", typeof(string)), Node
        ];
        var table = ViewerGrid.Table(columns);
        foreach (var line in PlanGrids.Insights(Statement))
        {
            table.Rows.Add(line.Severity.ToString(), line.IsAnalysis ? "DBA Dash" : "SQL Server", line.Operator, line.Title, line.Detail, Expanded(line.Detail), (object?)line.NodeId ?? DBNull.Value);
        }
        var hasExpanded = table.Rows.Cast<DataRow>().Any(r => r["Expanded"] is not DBNull);
        var grid = ViewerGrid.Create(table, columns.Where(c => c != Node && (hasExpanded || c.Name != "Expanded")), ["Operator"], null,
            row => new() { ["Severity"] = new SystemReportCell(ViewerGrid.StatusOf(Enum.Parse<PlanWarningSeverity>((string)row["Severity"]))) });
        return new PlanList(InsightsTab, table.Rows.Count, grid, Wrap: true);
    }

    private PlanList MissingIndexes()
    {
        PlanGridColumn[] columns =
        [
            new("Impact", "Impact %", typeof(double), "0.#"), new("Table", "Table", typeof(string)), new("Equality", "Equality", typeof(string)), new("Inequality", "Inequality", typeof(string)), new("Include", "Include", typeof(string)),
            new("Advice", "Advice", typeof(string), null, "What checking the suggestion against the plan's figures found.  It is in the T-SQL too."), new("Script", "T-SQL", typeof(string)), Index
        ];
        var table = ViewerGrid.Table(columns);
        foreach (var (index, missing) in Statement.MissingIndexes.Index())
        {
            table.Rows.Add(missing.Impact, missing.QualifiedTableName, string.Join(", ", missing.EqualityColumns), string.Join(", ", missing.InequalityColumns), string.Join(", ", missing.IncludedColumns), AdviceFor(missing), missing.CreateStatementOneLine, index);
        }
        return new PlanList(MissingIndexesTab, table.Rows.Count, ViewerGrid.Create(table, columns.Where(c => c != Index), ["Script"]), Script: PlanScripts.MissingIndexes(Statement, advice));
    }

    private PlanList Tables(bool withDefinitions)
    {
        PlanGridColumn[] columns =
        [
            new("Table", "Table", typeof(string)), new(DefinitionColumn, "Definition", typeof(string)), new("Database", "Database", typeof(string)), new("Indexes", "Indexes Used", typeof(string)),
            new("EstimatedRows", "Est. Rows", typeof(double), "N0", "The rows the optimizer believed the table had when it compiled the plan - in an estimated plan too.  As at compile time, so it can be out of date."),
            new("Seeks", "Seeks", typeof(int), "N0", "Index seeks - lookups not included."), new("Scans", "Scans", typeof(int), "N0", "Scans of the table or one of its indexes."),
            new("Lookups", "Lookups", typeof(int), "N0", "Key and RID lookups - columns the index read didn't cover."), new("Writes", "Writes", typeof(int), "N0", "Operators that insert, update, delete or merge rows."),
            new("Cost", "Cost %", typeof(double), "0.0", "The table's share of the plan's estimated cost - its operators' own cost, not their subtrees."),
            new("Executions", "Executions", typeof(long), "N0", "How many times the table's operators ran, added up."), new("RowsRead", "Rows Read", typeof(long), "N0", "Rows its seeks, scans and lookups read, before a residual predicate threw any away."),
            new("LogicalReads", "Logical Reads", typeof(long), "N0", "Pages read, as STATISTICS IO reports them."), new("MissingIndexes", "Missing Indexes", typeof(int), "N0", "Indexes the optimizer suggested for the table."), new("Operators", "Operators", typeof(int), "N0"), Node, Index
        ];
        var table = ViewerGrid.Table(columns);
        var tables = PlanTables.In(Statement);
        foreach (var (index, t) in tables.Index())
        {
            table.Rows.Add(t.SchemaQualifiedName, HasDefinition(t) ? "View" : null, t.Database, string.Join(", ", t.Indexes), t.EstimatedRows, t.Seeks, t.Scans, t.Lookups, t.Writes, t.CostPercent * 100, t.Executions, t.RowsRead, t.LogicalReads,
                t.MissingIndexes.Count == 0 ? null : t.MissingIndexes.Count, t.Operators.Count, t.Operators.Count == 0 ? null : t.Operators[0].NodeId, index);
        }
        var hasRuntime = tables.Any(t => t.HasRuntime);
        var grid = ViewerGrid.Create(table, columns.Where(c => c != Node && c != Index && (withDefinitions || c.Name != DefinitionColumn) && (hasRuntime || c.Name is not ("Executions" or "RowsRead" or "LogicalReads"))), ["Table", DefinitionColumn], ["Cost", "LogicalReads"]);
        return new PlanList(TablesTab, table.Rows.Count, grid);

        // Temporary tables and table variables are gone when the query is
        static bool HasDefinition(PlanTable table) => table is { Database.Length: > 0, Schema.Length: > 0 } && table.Name is { Length: > 0 } name && name[0] is not ('#' or '@');
    }

    private PlanList Expressions()
    {
        PlanGridColumn[] columns =
        [
            new("Name", "Expression", typeof(string)), new("Definition", "Definition", typeof(string)), new("Expanded", "In Full", typeof(string), null, "With the expressions it is built from written out.  Blank for one that isn't built from others."),
            new("DefinedBy", "Worked Out By", typeof(string)), new("UsedBy", "Used By", typeof(string)), Node, Index
        ];
        var table = ViewerGrid.Table(columns);
        foreach (var (index, e) in Statement.Expressions.Index())
        {
            table.Rows.Add(e.DisplayName, e.DefinitionOneLine, e.ExpandedOneLine, e.DefinedByDescription, e.UsedByDescription, (object?)e.DefinedBy?.NodeId ?? DBNull.Value, index);
        }
        return new PlanList(ExpressionsTab, table.Rows.Count, ViewerGrid.Create(table, columns.Where(c => c != Node && c != Index), ["Name", "DefinedBy"]));
    }

    private PlanList Parameters()
    {
        PlanGridColumn[] columns =
        [
            new("Parameter", "Parameter", typeof(string)), new("DataType", "Data Type", typeof(string)), new("CompiledValue", "Compiled Value", typeof(string), null, "The value the plan was built for."),
            new("RuntimeValue", "Runtime Value", typeof(string), null, "The value it ran with, which only an actual plan has."), new("Differs", "Runtime Differs", typeof(string))
        ];
        var table = ViewerGrid.Table(columns);
        foreach (var p in Statement.Parameters) table.Rows.Add(p.Name, p.DataType, p.CompiledValue, p.RuntimeValue, p.CompiledValueDiffers ? "Yes" : string.Empty);
        var grid = ViewerGrid.Create(table, columns, null, null, row => row["Differs"] is "Yes" ? new() { ["RuntimeValue"] = new SystemReportCell(ViewerGrid.Warning) } : []);
        return new PlanList(ParametersTab, table.Rows.Count, grid, Script: PlanScripts.DeclareParameters(Statement));
    }

    /// <summary>Waits are counted per thread, so on a parallel plan they can add up to more than the query took: the share is of the waiting</summary>
    private PlanList Waits()
    {
        PlanGridColumn[] columns =
        [
            new("WaitType", "Wait Type", typeof(string), null, "Click for what it means (SQLskills)"), new("WaitTimeMs", "Wait Time (ms)", typeof(long), "N0"), new("WaitCount", "Wait Count", typeof(long), "N0"),
            new("AverageWaitMs", "Avg Wait (ms)", typeof(double), "N1"), new("Share", "% of Wait Time", typeof(double), "P1")
        ];
        var table = ViewerGrid.Table(columns);
        var total = Statement.WaitStats.Sum(w => w.WaitTimeMs);
        foreach (var w in Statement.WaitStats) table.Rows.Add(w.WaitType, w.WaitTimeMs, w.WaitCount, w.AverageWaitMs, total > 0 ? w.WaitTimeMs / (double)total : null);
        return new PlanList(WaitsTab, table.Rows.Count, ViewerGrid.Create(table, columns, ["WaitType"], ["WaitTimeMs"]));
    }

    /// <summary>Where a wait is explained.  The type is from the plan, so only a name can be part of the address.</summary>
    public static string? WaitHelp(string? waitType) =>
        !string.IsNullOrEmpty(waitType) && waitType.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ? "https://www.sqlskills.com/help/waits/" + waitType.ToLower(CultureInfo.InvariantCulture) + "/" : null;

    #endregion Lists
}
