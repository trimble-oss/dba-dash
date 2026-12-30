namespace DBADashWeb.Tree;

/// <summary>Builds the tree in the same order as the Windows app's.</summary>
public static class TreeBuilder
{
    private static readonly HashSet<string> SystemDatabases = new(StringComparer.OrdinalIgnoreCase) { "master", "model", "msdb", "tempdb" };

    /// <param name="rows">Sorted by the tags they are grouped by, as dbo.Instances_Get returns them.  An instance with more than one value for a tag is there for each.</param>
    /// <param name="addReports">Adds the reports for a node, once it has everything else</param>
    public static TreeNode Build(string rootName, IReadOnlyList<InstanceRow> rows, IReadOnlyList<string> groupByTags, Action<TreeNode>? addReports = null)
    {
        var distinct = rows.DistinctBy(r => r.InstanceID).ToList();
        var root = new TreeNode(string.Empty, rootName, NodeKind.Root, distinct) { IsExpanded = true };
        AddGroupNodes(root);
        addReports?.Invoke(root);
        AddLevel(root, rows, groupByTags, 0, addReports);
        return root;
    }

    public static bool IsAzureOnly(IReadOnlyList<InstanceRow> instances) => instances.Count > 0 && instances.All(i => i.IsAzure);

    private static void AddLevel(TreeNode parent, IReadOnlyList<InstanceRow> rows, IReadOnlyList<string> groupByTags, int level, Action<TreeNode>? addReports)
    {
        if (level == groupByTags.Count)
        {
            AddInstances(parent, rows.DistinctBy(r => r.InstanceID).ToList(), addReports);
            return;
        }
        foreach (var group in rows.GroupBy(r => r.TagGroups.ElementAtOrDefault(level) ?? string.Empty))
        {
            var text = $"{groupByTags[level]}: {group.Key}";
            var folder = parent.Add(new TreeNode("g-" + Uri.EscapeDataString(text), text, NodeKind.InstanceFolder, group.DistinctBy(r => r.InstanceID).ToList()));
            AddGroupNodes(folder);
            addReports?.Invoke(folder);
            AddLevel(folder, group.ToList(), groupByTags, level + 1, addReports);
        }
    }

    private static void AddGroupNodes(TreeNode node)
    {
        AddFixed(node, "configuration", "Configuration", NodeKind.Configuration);
        AddFixed(node, "checks", "Checks", NodeKind.Checks);
        if (!IsAzureOnly(node.Instances)) AddFixed(node, "hadr", "HA/DR", NodeKind.HADR);
        AddFixed(node, "storage", "Storage", NodeKind.Storage);
        AddFixed(node, "jobs", "Jobs", NodeKind.Jobs);
    }

    private static void AddFixed(TreeNode node, string key, string text, NodeKind kind) => node.Add(new TreeNode(key, text, kind, node.Instances));

    private static void AddInstances(TreeNode parent, List<InstanceRow> rows, Action<TreeNode>? addReports)
    {
        var servers = new Dictionary<string, TreeNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            if (!row.IsAzure)
            {
                var instance = parent.Add(new TreeNode("i" + row.InstanceID, row.DisplayName, NodeKind.Instance, [row]));
                AddFixed(instance, "configuration", "Configuration", NodeKind.Configuration);
                AddFixed(instance, "checks", "Checks", NodeKind.Checks);
                AddFixed(instance, "hadr", "HA/DR", NodeKind.HADR);
                AddFixed(instance, "storage", "Storage", NodeKind.Storage);
                instance.Add(new TreeNode("databases", "Databases", NodeKind.DatabasesFolder, [row]) { IsLazy = true });
                AddFixed(instance, "jobs", "Jobs", NodeKind.Jobs);
                addReports?.Invoke(instance);
                continue;
            }

            if (!servers.TryGetValue(row.Instance, out var server))
            {
                var databases = rows.Where(r => r.IsAzure && string.Equals(r.Instance, row.Instance, StringComparison.OrdinalIgnoreCase)).ToList();
                server = parent.Add(new TreeNode("a-" + Uri.EscapeDataString(row.Instance), row.Instance, NodeKind.AzureServer, databases));
                servers.Add(row.Instance, server);
                AddFixed(server, "configuration", "Configuration", NodeKind.Configuration);
                AddFixed(server, "checks", "Checks", NodeKind.Checks);
                AddFixed(server, "tags", "Tags", NodeKind.Tags);
                AddFixed(server, "storage", "Storage", NodeKind.Storage);
                var jobDatabases = databases.Where(d => d.HasElasticJobs).ToList();
                if (jobDatabases.Count > 0)
                {
                    // The job stats are of one database's agent, so there is a node for each if there are more
                    var jobs = server.Add(new TreeNode("elastic-jobs", "Elastic Jobs", NodeKind.ElasticJobs, jobDatabases));
                    foreach (var job in jobDatabases.Where(_ => jobDatabases.Count > 1)) jobs.Add(new TreeNode("i" + job.InstanceID, job.DatabaseName ?? job.DisplayName, NodeKind.ElasticJobs, [job]));
                }
                addReports?.Invoke(server);
                foreach (var pool in databases.Where(d => d.ElasticPool != null).GroupBy(d => d.ElasticPool!, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
                {
                    server.Add(new TreeNode("p-" + Uri.EscapeDataString(pool.Key), pool.Key, NodeKind.ElasticPool, pool.ToList()));
                }
            }

            var name = row.DatabaseName ?? row.DisplayName;
            var database = server.Add(new TreeNode("i" + row.InstanceID, row.IsReadOnlyReplica ? name + " (read-only)" : name, NodeKind.AzureDatabase, [row]) { DatabaseID = row.DatabaseID });
            AddFixed(database, "configuration", "Configuration", NodeKind.Configuration);
            AddFixed(database, "checks", "Checks", NodeKind.Checks);
            if (row.HasElasticJobs) AddFixed(database, "elastic-jobs", "Elastic Jobs", NodeKind.ElasticJobs);
            addReports?.Invoke(database);
        }
    }

    /// <summary>Adds an instance's databases to its Databases folder, with the system databases in a folder of their own.</summary>
    /// <param name="hasReports">There are reports for a database, to add when it is opened</param>
    public static void AddDatabases(TreeNode folder, IEnumerable<(int DatabaseID, string Name, string Status)> databases, bool hasReports = false)
    {
        folder.IsLazy = false;
        var system = folder.Add(new TreeNode("system", "System Databases", NodeKind.SystemDatabases, folder.Instances));
        foreach (var (id, name, status) in databases)
        {
            var parent = SystemDatabases.Contains(name) ? system : folder;
            parent.Add(new TreeNode("db" + id, string.IsNullOrEmpty(status) ? name : $"{name} ({status})", NodeKind.Database, folder.Instances) { DatabaseID = id, DatabaseName = name, IsLazy = hasReports });
        }
    }

    /// <summary>
    /// Finds the node a link is to, loading what it needs on the way.  If the tree is now grouped differently, the group folders are left out.
    /// Null if it isn't there: it has gone, or the person can't see it.
    /// </summary>
    public static async Task<TreeNode?> FindAsync(TreeNode root, string? path, Func<TreeNode, Task> load)
    {
        if (string.IsNullOrEmpty(path)) return root;
        var parts = path.Split('/');
        return await FromAsync(parts) ?? await FromAsync(parts.SkipWhile(p => p.StartsWith("g-", StringComparison.Ordinal)).ToArray());

        async Task<TreeNode?> FromAsync(string[] keys)
        {
            if (keys.Length == 0) return null;
            var node = root;
            foreach (var key in keys)
            {
                if (node.IsLazy) await load(node);
                if (node.Children.FirstOrDefault(c => c.Key == key) is not { } child) return null;
                node = child;
            }
            return node;
        }
    }
}
