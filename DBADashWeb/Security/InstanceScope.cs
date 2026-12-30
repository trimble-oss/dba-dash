namespace DBADashWeb.Security;

/// <summary>An instance someone can see, with the names it can be asked for by.</summary>
public sealed record ScopeInstance(int InstanceID, string Instance, string ConnectionID, string DisplayName, string GroupName);

/// <summary>The instances someone can see.</summary>
public sealed class InstanceScope
{
    public static readonly InstanceScope All = new(null);

    private readonly Dictionary<int, ScopeInstance>? instances;

    private InstanceScope(Dictionary<int, ScopeInstance>? instances) => this.instances = instances;

    /// <summary>Only these.  None is allowed, and means nothing can be seen.</summary>
    public static InstanceScope Only(IEnumerable<ScopeInstance> instances) => new(instances.DistinctBy(i => i.InstanceID).ToDictionary(i => i.InstanceID));

    public bool IsRestricted => instances != null;

    public bool Includes(int instanceID) => instances == null || instances.ContainsKey(instanceID);

    public IReadOnlyCollection<int> InstanceIDs => instances?.Keys ?? throw new InvalidOperationException("There is no list when every instance can be seen.");

    /// <summary>
    /// Is this the name of an instance that can be seen?  The databases of an Azure SQL server share its name.  If only some of them can be seen
    /// the name isn't enough, as it would bring back the others: <paramref name="otherInstances"/> has the names used by any that can't be.
    /// </summary>
    public bool IncludesName(string name, ISet<string> otherInstances) =>
        instances == null || (!otherInstances.Contains(name) && instances.Values.Any(i => Names(i).Contains(name, StringComparer.OrdinalIgnoreCase)));

    public static IEnumerable<string> Names(ScopeInstance instance) => [instance.Instance, instance.ConnectionID, instance.DisplayName, instance.GroupName];
}

/// <summary>A query was refused because it could return something for an instance the person can't see.</summary>
public sealed class InstanceAccessException(string message) : Exception(message);
