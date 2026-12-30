using System.Text.Json;

namespace DBADashWeb.Security;

/// <summary>The access some groups or users have.  Someone who matches none of these has no access.</summary>
public sealed class AccessProfile
{
    public string Name { get; set; } = string.Empty;

    /// <summary>Who it is for</summary>
    public List<AccessMember> Members { get; set; } = [];

    /// <summary>The user in the repository database that queries run as.  Its database roles are what these people can do: see <see cref="PermissionLevel"/></summary>
    public string DatabaseUser { get; set; } = string.Empty;

    /// <summary>What they can do on this profile's instances, besides seeing what has been collected: the IDs of <see cref="InstanceAction"/>s.  One that this version doesn't have does nothing</summary>
    public List<string> Actions { get; set; } = [];

    /// <summary>Every instance, including ones added later.  Has to be asked for: a profile with no instances at all isn't valid.</summary>
    public bool AllInstances { get; set; }

    /// <summary>Instances by connection name or server name.  Not by display name, which can be changed in the Windows app.</summary>
    public List<string> Instances { get; set; } = [];

    /// <summary>
    /// Instances by tag, each entry a list of Name:Value tags.  Within an entry, tags with different names must all match and tags with the
    /// same name are alternatives, as for alert rules.  An instance has to match one of the entries.
    /// </summary>
    public List<List<string>> TagScopes { get; set; } = [];

    /// <summary>One that can be changed without changing this</summary>
    public AccessProfile Copy() => JsonSerializer.Deserialize<AccessProfile>(JsonSerializer.Serialize(this))!;
}

/// <summary>A group or user in an access profile</summary>
/// <param name="Id">What sign-ins are matched on.  For Windows, the SID, so renaming a group doesn't lose access or give it to a new one with the old name.</param>
/// <param name="Name">What to show people</param>
public sealed record AccessMember(string Id, string Name, bool IsGroup);

/// <summary>Finds what is wrong with access profiles: ones that are incomplete, or could be read two ways.</summary>
public static class AccessRules
{
    public static IReadOnlyList<string> Problems(IReadOnlyCollection<AccessProfile> profiles)
    {
        var errors = profiles.SelectMany(Problems).ToList();
        errors.AddRange(profiles.Where(p => !string.IsNullOrWhiteSpace(p.Name)).GroupBy(p => p.Name.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1).Select(g => $"There is more than one profile called {g.Key}."));
        return errors;
    }

    private static IEnumerable<string> Problems(AccessProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.Name)) yield return "Give the profile a name.";
        else if (profile.Name.Length > 100) yield return "The profile's name is too long.";
        if (profile.Members.Count == 0) yield return "Add the groups or users it is for.";
        if (profile.Members.Any(m => string.IsNullOrWhiteSpace(m.Id))) yield return "A group or user is blank.";
        if (string.IsNullOrWhiteSpace(profile.DatabaseUser)) yield return "Choose a permission level.";
        else if (DatabaseUserProblem(profile.DatabaseUser) is { } problem) yield return $"The permission level's database user {problem}";

        var restricted = profile.Instances.Count > 0 || profile.TagScopes.Count > 0;
        if (profile.AllInstances && restricted) yield return "Choose all instances, or some of them, but not both.";
        if (!profile.AllInstances && !restricted) yield return "Choose all instances, or add instances or tags.";
        if (profile.Instances.Any(string.IsNullOrWhiteSpace)) yield return "An instance is blank.";
        if (profile.TagScopes.Any(s => s.Count == 0)) yield return "Add a tag to each set of tags, or remove it.";
        foreach (var tag in profile.TagScopes.SelectMany(s => s).Where(t => t == null || t.IndexOf(':') < 1)) yield return $"The tag {tag} should be Name:Value.";
    }

    /// <summary>Why this can't be used to run queries as, or null if it can</summary>
    public static string? DatabaseUserProblem(string name) =>
        string.IsNullOrWhiteSpace(name) ? "is needed."
        : name.Length > 128 || name.Any(char.IsControl) ? "isn't a valid name."
        : string.Equals(name.Trim(), "dbo", StringComparison.OrdinalIgnoreCase) ? "can't be dbo."
        : InstanceAction.IsActionUser(name) ? "is only for sending messages."
        : null;
}

/// <summary>
/// What people can do: a database user that has the roles for it.  The ones with names here are created with the repository
/// (Script.PostDeployment1.sql).  Any others were added by whoever looks after the repository, and are shown by their own name.
/// </summary>
public sealed record PermissionLevel(string DatabaseUser, string Name, string Description)
{
    public const string Highest = "WebSecurityReports";
    public const string Lowest = "WebReadOnly";

    private static readonly PermissionLevel[] Standard =
    [
        new(Lowest, "Read only", "All of the tabs and system reports, except the security reports"),
        new("WebCustomReports", "Read only, with custom reports", "The custom reports in the repository too"),
        new(Highest, "Read only, with custom and security reports", "Logins, server roles and the security checks too")
    ];

    public static PermissionLevel For(string databaseUser) =>
        Standard.FirstOrDefault(l => string.Equals(l.DatabaseUser, databaseUser, StringComparison.OrdinalIgnoreCase)) ?? new PermissionLevel(databaseUser, databaseUser, "Added to the repository by whoever looks after it");

    /// <summary>Least access first, then the ones that were added</summary>
    public static IReadOnlyList<PermissionLevel> For(IEnumerable<string> databaseUsers) => databaseUsers.Select(For)
        .OrderBy(l => Array.FindIndex(Standard, s => s == l) is var i and >= 0 ? i : Standard.Length).ThenBy(l => l.Name, StringComparer.OrdinalIgnoreCase).ToList();
}
