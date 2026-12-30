namespace DBADashWeb.Tree;

public enum NodeKind { Root, InstanceFolder, Instance, AzureServer, AzureDatabase, ElasticPool, Configuration, Checks, HADR, Storage, Jobs, ElasticJobs, Tags, DatabasesFolder, SystemDatabases, Database, Reports, Report, Deadlocks }

/// <summary>A row of dbo.Instances_Get: an instance, or an Azure SQL database.</summary>
public sealed record InstanceRow(int InstanceID, string Instance, string DisplayName, bool IsAzure)
{
    /// <summary>The name reports have for it in their lists of instances to show or hide for</summary>
    public string? ConnectionID { get; init; }

    public int EngineEdition { get; init; }
    public int? DatabaseID { get; init; }
    public string? DatabaseName { get; init; }
    public string? ElasticPool { get; init; }
    public IReadOnlyList<string?> TagGroups { get; init; } = [];
    public bool IsReadOnlyReplica { get; init; }
    public bool HasMetadata { get; init; }
    public bool HasResourceGovernor { get; init; }
    public bool HasLatchStats { get; init; }
    public bool HasSpinlockStats { get; init; }
    public bool HasServiceBroker { get; init; }
    public bool HasFailoverCluster { get; init; }
    public bool HasElasticJobs { get; init; }
    public DateTime? PausedUntilUtc { get; init; }
    public int MajorVersion { get; init; }

    /// <summary>Whether messages can be sent to it</summary>
    public bool HasMessaging { get; init; }

    /// <summary>Whether to offer the person what is read from it, and running its collections.  It is checked again when they do</summary>
    public bool CanRead { get; init; }
    public bool CanCollect { get; init; }

    /// <summary>The same for changes to it.  The service for the instance has to allow them too, though it only says which jobs when it is asked</summary>
    public bool CanRunJobs { get; init; }
    public bool CanKillSessions { get; init; }
    public bool CanForcePlans { get; init; }

    public static InstanceRow From(System.Data.DataRow row)
    {
        bool Flag(string column) => row[column] is true;
        var azure = Flag("IsAzure");
        return new InstanceRow((int)row["InstanceID"], (string)row["Instance"], (string)row["InstanceDisplayName"], azure)
        {
            ConnectionID = row["ConnectionID"] as string,
            EngineEdition = row["EngineEdition"] is DBNull ? 0 : Convert.ToInt32(row["EngineEdition"]),
            DatabaseID = row["AzureDatabaseID"] as int?,
            DatabaseName = row["AzureDBName"] as string,
            ElasticPool = row["elastic_pool_name"] as string,
            TagGroups = [row["TagGroup"] as string, row["TagGroup2"] as string, row["TagGroup3"] as string],
            IsReadOnlyReplica = azure && Flag("IsReadOnlyReplica"),
            HasMetadata = Flag("HasInstanceMetadata"),
            HasResourceGovernor = Flag("HasResourceGovernorWorkloadGroups"),
            HasLatchStats = Flag("HasLatchStats"),
            HasSpinlockStats = Flag("HasSpinlockStats"),
            HasServiceBroker = Flag("HasServiceBroker"),
            HasFailoverCluster = Flag("HasFailoverCluster"),
            HasElasticJobs = Flag("HasElasticJobs"),
            PausedUntilUtc = row["CollectionsPausedUntil"] as DateTime?,
            MajorVersion = Version.TryParse(row["ProductVersion"] as string, out var version) ? version.Major : 0,
            HasMessaging = Flag("MessagingEnabled")
        };
    }
}

/// <summary>A node in the tree, as in the Windows app's.</summary>
public sealed class TreeNode(string key, string text, NodeKind kind, IReadOnlyList<InstanceRow> instances)
{
    private readonly List<TreeNode> children = [];

    /// <summary>Where the node is in the tree, for links.  Built from names and IDs, so it still finds the node after a refresh.</summary>
    public string Path => Parent is { } parent ? parent.Parent == null ? key : parent.Path + "/" + key : string.Empty;

    public string Key => key;
    public string Text => text;
    public NodeKind Kind => kind;

    /// <summary>The instances the node covers</summary>
    public IReadOnlyList<InstanceRow> Instances => instances;

    public TreeNode? Parent { get; private set; }
    public IReadOnlyList<TreeNode> Children => children;

    public int? DatabaseID { get; init; }

    /// <summary>Of a database's node.  Its text can have the database's state after it</summary>
    public string? DatabaseName { get; init; }

    /// <summary>The reports the node opens, each in a tab</summary>
    public IReadOnlyList<DBADashGUI.CustomReports.CustomReport> Reports { get; init; } = [];

    /// <summary>The node's children come from the repository, and haven't been loaded</summary>
    public bool IsLazy { get; set; }

    public bool CanExpand => IsLazy || children.Count > 0;
    public bool IsExpanded { get; set; }
    public int Level => Parent is { } parent ? parent.Level + 1 : 0;

    public TreeNode Add(TreeNode child)
    {
        child.Parent = this;
        children.Add(child);
        return child;
    }

    /// <summary>The node and what is open beneath it, in the order they are shown</summary>
    public IEnumerable<TreeNode> Shown() => IsExpanded ? children.SelectMany(c => c.Shown()).Prepend(this) : [this];

    public IEnumerable<TreeNode> Ancestors()
    {
        for (var node = Parent; node != null; node = node.Parent) yield return node;
    }

    public TreeNode Root => Ancestors().LastOrDefault() ?? this;
}
