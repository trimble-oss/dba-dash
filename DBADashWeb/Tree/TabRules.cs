using DBADashWeb.Reports;

namespace DBADashWeb.Tree;

/// <summary>
/// The tabs for a node: the same names in the same order as Main.GetAllowedTabs in the Windows app.  Those of
/// Query Store are read from the instance, so they are only there for people who can do that.  The other tabs that send messages (Extended Events,
/// community tools) are left out.
/// </summary>
public static class TabRules
{
    public static IReadOnlyList<string> For(TreeNode node, bool canSeeSecurity)
    {
        var azureOnly = TreeBuilder.IsAzureOnly(node.Root.Instances);
        var hasAzure = node.Instances.Any(i => i.IsAzure);
        var parent = node.Parent?.Kind;
        var parentIsGroup = parent is NodeKind.Root or NodeKind.InstanceFolder;
        var tabs = new List<string>();

        void Add(params string[] names) => tabs.AddRange(names);
        void AddIf(bool condition, params string[] names)
        {
            if (condition) tabs.AddRange(names);
        }

        void AddQueryStore() => AddIf(node.Instances[0].CanRead && QueryStoreReports.IsFor(node.Instances[0]), QueryStoreReports.TopQueriesTab, QueryStoreReports.ForcedPlansTab);

        switch (node.Kind)
        {
            case NodeKind.Root or NodeKind.InstanceFolder:
                Add("Summary", "Alerts", "Performance Summary");
                AddIf(hasAzure, "Azure Summary");
                Add("Slow Queries", "Running Queries");
                break;

            case NodeKind.Instance:
                Add("Performance Summary", "Performance", "Metrics", "Alerts", "Object Execution", "Query Stats", "Slow Queries", "Waits");
                AddIf(node.Instances[0].HasLatchStats, "Latches");
                AddIf(node.Instances[0].HasSpinlockStats, "Spinlocks");
                Add("Running Queries", "Memory");
                AddQueryStore();
                AddIf(node.Instances[0].HasResourceGovernor, "Resource Governor");
                break;

            case NodeKind.AzureDatabase:
                Add("Performance", "Azure Summary", "Azure DB", "Metrics", "Alerts", "Slow Queries", "Object Execution", "Query Stats", "Waits");
                AddIf(node.Instances[0].HasLatchStats, "Latches");
                AddIf(node.Instances[0].HasSpinlockStats, "Spinlocks");
                Add("Running Queries");
                AddIf(!string.Equals(node.Instances[0].DatabaseName, "master", StringComparison.OrdinalIgnoreCase), "Memory");
                Add("Files");
                AddQueryStore();
                break;

            case NodeKind.AzureServer:
                Add("Performance Summary", "Azure Summary", "Alerts", "Slow Queries", "Object Execution", "Running Queries");
                break;

            case NodeKind.ElasticPool:
                Add("Pool", "Performance Summary", "Azure Summary", "Slow Queries", "Object Execution", "Running Queries", "DB Space");
                break;

            case NodeKind.Database:
                Add("Performance", "Object Execution", "Query Stats", "Slow Queries", "Files", "Snapshot Summary", "DB Space", "DB Configuration", "DB Options", "QS");
                AddQueryStore();
                AddIf(node.Instances[0].HasServiceBroker, "Service Broker");
                break;

            case NodeKind.DatabasesFolder:
                Add("DB Space");
                break;

            case NodeKind.Configuration:
                AddIf(parent == NodeKind.Instance, "Info");
                AddIf(node.Instances.Any(i => i.HasMetadata), "Instance Metadata");
                AddIf(parent is not (NodeKind.AzureDatabase or NodeKind.AzureServer) && !azureOnly,
                    "Configuration", "Trace Flags", "Hardware", "SQL Patching", "SQL Agent Alerts", "Drivers", "TempDB", "Resource Governor", "Server Services");
                AddIf(parent != NodeKind.Instance && hasAzure, "Azure Service Objectives", "Azure Resource Governance");
                Add("DB Configuration", "DB Options", "QS", "Tags");
                break;

            case NodeKind.Checks:
                Add("Summary", "Offline Instances");
                AddIf(!azureOnly && parent != NodeKind.AzureServer, "Last Good CheckDB", "OS Loaded Modules");
                Add("DBA Dash ErrorLog", "Collection Dates", "Collection Health", "Custom", "Snapshot Summary", "Identity Columns");
                AddIf(!azureOnly && parent != NodeKind.AzureServer && node.Instances.Any(i => i.HasServiceBroker), "Service Broker");
                AddIf(!azureOnly && parent != NodeKind.AzureServer && canSeeSecurity, "Security");
                break;

            case NodeKind.HADR:
                Add("Backups", "Log Shipping", "Mirroring", "Availability Groups");
                AddIf(node.Instances.Any(i => i.HasFailoverCluster), "Failover Cluster");
                break;

            case NodeKind.Storage:
                AddIf(!azureOnly && parent != NodeKind.AzureServer, "Drives");
                Add("DB Space", "Files");
                AddIf(!azureOnly && parent != NodeKind.AzureServer, "TempDB");
                Add("Table Size");
                AddIf(parent == NodeKind.Instance, "Drive Performance");
                break;

            case NodeKind.Jobs:
                Add("Job Status");
                AddIf(!parentIsGroup, "Job Stats");
                Add("Timeline", "Running Jobs");
                AddIf(parentIsGroup && node.Instances.Any(i => i.HasElasticJobs), "Elastic Jobs");
                break;

            case NodeKind.ElasticJobs:
                Add("Elastic Jobs");
                AddIf(node.Instances.Count == 1, "Timeline", "Job Stats");
                break;

            case NodeKind.Reports:
                Add("Reports");
                break;

            case NodeKind.Report or NodeKind.Deadlocks:
                Add([.. node.Reports.Select(r => r.ReportName)]);
                break;

            case NodeKind.Tags:
                Add("Tags");
                break;
        }
        return tabs.Count == 0 ? ["DBA Dash"] : tabs;
    }
}
