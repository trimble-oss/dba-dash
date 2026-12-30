using DBADashGUI.CustomReports;
using DBADashWeb.Tree;

namespace DBADashWeb.Reports;

/// <summary>What a report is for: the node selected in the tree, and the dates and time zone chosen at the top of the page.</summary>
public sealed record ReportScope(TreeNode Node, DateTime FromUtc, DateTime ToUtc, TimeZoneInfo Zone)
{
    private TreeNode? Owner => Node.Ancestors().Prepend(Node).FirstOrDefault(n => n.Kind is NodeKind.Instance or NodeKind.AzureDatabase || (n.Kind == NodeKind.ElasticJobs && n.Instances.Count == 1));

    private TreeNode? DatabaseNode => Node.Ancestors().Prepend(Node).FirstOrDefault(n => n.Kind is NodeKind.Database or NodeKind.AzureDatabase);

    public IReadOnlyList<InstanceRow> Instances => Node.Instances;

    /// <summary>The instance, or Azure SQL database, the node is or is part of.  Null for a group, even one with a single instance in it.</summary>
    public int? InstanceID => Owner?.Instances[0].InstanceID;

    public int? DatabaseID => DatabaseNode?.DatabaseID;

    /// <summary>A database of an instance.  An Azure SQL database is an instance itself.</summary>
    public int? InstanceDatabaseID => DatabaseNode is { Kind: NodeKind.Database } node ? node.DatabaseID : null;

    public string? InstanceDatabaseName => InstanceDatabaseID == null ? null : DatabaseNode!.DatabaseName;

    public string? InstanceGroupName => InstanceID == null ? null : Instances[0].IsAzure ? Instances[0].Instance : Instances[0].DisplayName;

    /// <summary>One of the instances in the tree.  Reports can have links to ones that aren't in the node</summary>
    public InstanceRow? Find(int instanceID) => Node.Root.Instances.FirstOrDefault(i => i.InstanceID == instanceID);

    /// <summary>The report's rules for which instances it is shown for</summary>
    public required Func<CustomReport, InstanceRow, bool> AppliesTo { get; init; }

    public int UtcOffsetMinutes => (int)Zone.GetUtcOffset(ToUtc).TotalMinutes;

    /// <summary>How much time each point of a chart covers</summary>
    public int DateGroupingMinutes(int maxPoints = 200) => DBADashGUI.Charts.ChartDateGroups.GetGrouping((int)(ToUtc - FromUtc).TotalMinutes, maxPoints);
}

/// <summary>A report to run, with the parameters chosen for it.  The rest come from the scope, or are left to the procedure.</summary>
public sealed record ReportRequest(CustomReport Report)
{
    /// <summary>By name, as they are in the procedure.  Null is NULL.</summary>
    public IReadOnlyDictionary<string, object?> Values { get; init; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Filters for each result, as DataView.RowFilter</summary>
    public IReadOnlyDictionary<int, string>? Filters { get; init; }

    /// <summary>What was followed to get to it</summary>
    public string? Title { get; init; }

    /// <summary>Someone chose to run it, for a report that waits for that</summary>
    public bool IsAsked { get; init; }

    /// <summary>Is it waiting to be run?</summary>
    public bool IsWaiting => !IsAsked && Report is WebReport { RunsWhenAsked: true };

    public string Name => string.IsNullOrEmpty(Title) ? Report.ReportName : Title;

    public ReportRequest With(string parameter, object? value) => this with { Values = new Dictionary<string, object?>(Values, StringComparer.OrdinalIgnoreCase) { [parameter] = value } };

    public ReportRequest Without(string parameter)
    {
        var values = new Dictionary<string, object?>(Values, StringComparer.OrdinalIgnoreCase);
        values.Remove(parameter);
        return this with { Values = values };
    }

    public Param? Parameter(string name) => Report.Params?.ParamList?.FirstOrDefault(p => p.ParamName.Equals(name, StringComparison.OrdinalIgnoreCase));
}
