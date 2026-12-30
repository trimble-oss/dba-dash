using DBADash.Reports;
using DBADashGUI.CustomReports;
using DBADashWeb.Data;
using DBADashWeb.Tree;
using Newtonsoft.Json;
using System.Data;
using System.Xml;
using System.Xml.Serialization;

namespace DBADashWeb.Reports;

/// <summary>
/// The reports a person can see, and where they go in the tree.  Built-in reports are shared by everyone using the app, so nothing about a
/// person, such as the folders reports are in, is kept on them.
/// </summary>
public sealed class ReportCatalogue(Repository repository, ILogger<ReportCatalogue> logger)
{
    private static readonly SystemReports SystemReports = new();
    private static readonly XmlSerializer ParamsSerializer = new(typeof(Params));
    private static readonly string[] DeadlockReports = ["DeadlockCharts_Get", "DeadlockSummary_Get"];

    /// <summary>These are the Query Stats tab of an instance</summary>
    private static readonly string[] QueryStatsReports = ["QueryStatsCharts_Get", "QueryStats_Get"];

    private IReadOnlySet<string> roles = new HashSet<string>();
    private bool isAdmin;
    private List<CustomReport> customReports = [];
    private Dictionary<(string Schema, string Procedure), string?> folders = [];
    private ILookup<int, ReportTag> tags = Array.Empty<ReportTag>().ToLookup(_ => 0);

    public async Task LoadAsync(UserProfile user, CancellationToken token = default)
    {
        (roles, isAdmin) = (user.Roles, user.IsAdmin);
        customReports = (await repository.GetCustomReportsAsync(token)).Rows.Cast<DataRow>().Select(Read).ToList();
        folders = (await repository.GetReportFoldersAsync(token)).Rows.Cast<DataRow>()
            .ToDictionary(r => (((string)r[0]).ToUpperInvariant(), ((string)r[1]).ToUpperInvariant()), r => (string?)CustomReport.NormalizeFolder(r[2] as string));
        tags = customReports.Concat(SystemReports).Any(r => r.VisibleTags?.Count > 0) ? await repository.GetInstanceTagsAsync(token) : Array.Empty<ReportTag>().ToLookup(_ => 0);
    }

    /// <summary>The report's role is checked here, as the procedure can't: it only knows who can run it</summary>
    public bool CanSee(CustomReport report) => isAdmin || report.ReportVisibilityRole == "public" || (report.ReportVisibilityRole != null && roles.Contains(report.ReportVisibilityRole));

    public CustomReport? FindReport(string? procedureName) =>
        customReports.Concat(SystemReports).FirstOrDefault(r => string.Equals(r.ProcedureName, procedureName, StringComparison.OrdinalIgnoreCase));

    public bool HasDatabaseReports => customReports.Concat(SystemReports).Any(r => r.IsDatabaseLevel && CanSee(r));

    public bool AppliesTo(CustomReport report, InstanceRow instance) => !report.HasVisibilityRules || ReportVisibilityRules.AppliesTo((int)report.AppliesTo, report.VisibleTags,
        report.IncludeConnectionIDs, report.ExcludeConnectionIDs, (Microsoft.SqlServer.Management.Common.DatabaseEngineEdition)instance.EngineEdition, instance.ConnectionID, () => tags[instance.InstanceID].ToList());

    /// <summary>Adds the reports for a node, as the Windows app has them: a Reports folder, and one for deadlocks</summary>
    public void AddTo(TreeNode node)
    {
        var all = customReports.Concat(SystemReports).Where(CanSee).ToList();
        IEnumerable<CustomReport> reports;
        switch (node.Kind)
        {
            case NodeKind.Root:
                AddReports(node, all.Where(r => r.IsRootLevel || (r.IsContextFree && r is not SystemReport)));
                return;
            case NodeKind.InstanceFolder:
                AddReports(node, all.Where(r => r.IsRootLevel));
                return;
            case NodeKind.Instance or NodeKind.AzureServer or NodeKind.AzureDatabase:
                reports = all.Where(r => r.IsInstanceLevel || (node.Kind == NodeKind.AzureDatabase && r.IsDatabaseLevel));
                break;
            case NodeKind.Database:
                reports = all.Where(r => r.IsDatabaseLevel);
                break;
            default:
                return;
        }
        var shown = reports.Where(r => node.Instances.Any(i => AppliesTo(r, i))).ToList();
        if (node.Kind != NodeKind.Database)
        {
            var deadlocks = DeadlockReports.Select(name => shown.FirstOrDefault(r => r.ProcedureName == name)).OfType<CustomReport>().ToList();
            shown.RemoveAll(r => DeadlockReports.Contains(r.ProcedureName));
            // Azure SQL's master has no deadlocks of its own
            if (deadlocks.Count > 0 && !(node.Kind == NodeKind.AzureDatabase && string.Equals(node.Instances[0].DatabaseName, "master", StringComparison.OrdinalIgnoreCase)))
            {
                node.Add(new TreeNode("deadlocks", "Deadlocks", NodeKind.Deadlocks, node.Instances) { Reports = deadlocks });
            }
            if (node.Kind == NodeKind.Instance) shown.RemoveAll(r => QueryStatsReports.Contains(r.ProcedureName));
        }
        AddReports(node, shown);
    }

    /// <summary>Folders first, in order, then the reports</summary>
    private void AddReports(TreeNode node, IEnumerable<CustomReport> reports)
    {
        var placed = reports.Select(r => (Report: r, Folder: Folder(r)?.Split(CustomReport.FolderSeparator) ?? [])).ToList();
        if (placed.Count > 0) AddLevel(node.Add(new TreeNode("reports", "Reports", NodeKind.Reports, node.Instances)), placed, 0);

        void AddLevel(TreeNode folder, IReadOnlyList<(CustomReport Report, string[] Folder)> items, int level)
        {
            foreach (var group in items.Where(i => i.Folder.Length > level).GroupBy(i => i.Folder[level], StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            {
                AddLevel(folder.Add(new TreeNode("f-" + Uri.EscapeDataString(group.Key), group.Key, NodeKind.Reports, node.Instances)), group.ToList(), level + 1);
            }
            foreach (var (report, _) in items.Where(i => i.Folder.Length == level))
            {
                folder.Add(new TreeNode("r-" + Uri.EscapeDataString($"{report.SchemaName}.{report.ProcedureName}"), report.ReportName, NodeKind.Report, node.Instances) { Reports = [report] });
            }
        }
    }

    private string? Folder(CustomReport report)
    {
        var saved = folders.TryGetValue((report.SchemaName.ToUpperInvariant(), report.ProcedureName.ToUpperInvariant()), out var folder);
        return CustomReport.ResolveFolder(saved, folder, report.DefaultFolder);
    }

    private CustomReport Read(DataRow row)
    {
        CustomReport? report = null;
        var procedure = (string)row["ProcedureName"];
        if (row["MetaData"] is string { Length: > 0 } saved)
        {
            try
            {
                report = JsonConvert.DeserializeObject<CustomReport>(saved, new JsonSerializerSettings { SerializationBinder = new SimpleBinder(), TypeNameHandling = TypeNameHandling.Auto, MaxDepth = 64 });
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
            {
                // Still a procedure that can be run, without what was set up for it.  Who it is for is part of that, so only an administrator can.
                report = new CustomReport { ReportVisibilityRole = "db_owner" };
                logger.LogWarning(ex, "Unable to read the layout of report {ProcedureName}", procedure);
            }
        }
        report ??= new CustomReport();
        report.ReportName ??= procedure;
        report.ProcedureName = procedure;
        report.SchemaName = (string)row["SchemaName"];
        report.QualifiedProcedureName = (string)row["QualifiedName"];
        report.CanEditReport = false;
        report.Params = new Params { ParamList = [] };
        if (row["Params"] is string { Length: > 0 } parameters)
        {
            using var reader = XmlReader.Create(new StringReader(parameters), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            report.Params = (Params)ParamsSerializer.Deserialize(reader)!;
            report.Params.ParamList ??= [];
        }
        return report;
    }
}
