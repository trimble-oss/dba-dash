using Microsoft.Extensions.Options;

namespace DBADashWeb.Security;

/// <summary>
/// Who can use the web app, what they can do and which instances they see.  Read from the web server's own settings rather than the
/// repository, where anyone in the App role could give themselves more.
/// </summary>
public sealed class AccessOptions
{
    public const string Section = "Access";

    /// <summary>Someone who matches none of these has no access.  Order matters: see <see cref="AccessResolver"/>.</summary>
    public List<AccessProfile> Profiles { get; set; } = [];
}

/// <summary>The access some groups or users have.</summary>
public sealed class AccessProfile
{
    public string Name { get; set; } = string.Empty;

    /// <summary>Windows groups (DOMAIN\Group or a SID), or values of the group claims of an OpenID Connect sign-in</summary>
    public List<string> Groups { get; set; } = [];

    /// <summary>User names, as the sign-in gives them.  Groups are easier to keep up to date.</summary>
    public List<string> Users { get; set; } = [];

    /// <summary>The user in the repository database that queries run as.  Its database roles are what these people can do.</summary>
    public string DatabaseUser { get; set; } = string.Empty;

    /// <summary>Every instance, including ones added later.  Has to be asked for: a profile with no instances at all isn't valid.</summary>
    public bool AllInstances { get; set; }

    /// <summary>Instances by connection name or server name.  Not by display name, which can be changed in the Windows app.</summary>
    public List<string> Instances { get; set; } = [];

    /// <summary>
    /// Instances by tag, each entry a list of Name:Value tags.  Within an entry, tags with different names must all match and tags with the
    /// same name are alternatives, as for alert rules.  An instance has to match one of the entries.
    /// </summary>
    public List<List<string>> TagScopes { get; set; } = [];
}

/// <summary>Stops the app starting with access settings that are incomplete or could be read two ways.</summary>
public sealed class AccessOptionsValidator : IValidateOptions<AccessOptions>
{
    public ValidateOptionsResult Validate(string? name, AccessOptions options)
    {
        var errors = new List<string>();
        if (options.Profiles.Count == 0) errors.Add("Access:Profiles is empty, so nobody could sign in.");

        foreach (var (profile, index) in options.Profiles.Select((p, i) => (p, i)))
        {
            var title = string.IsNullOrWhiteSpace(profile.Name) ? $"Access profile {index + 1}" : $"Access profile '{profile.Name}'";
            if (string.IsNullOrWhiteSpace(profile.Name)) errors.Add($"{title} needs a Name.");
            if (string.IsNullOrWhiteSpace(profile.DatabaseUser)) errors.Add($"{title} needs a DatabaseUser.");
            else if (profile.DatabaseUser.Length > 128 || profile.DatabaseUser.Any(char.IsControl)) errors.Add($"{title}: DatabaseUser isn't a valid name.");
            else if (string.Equals(profile.DatabaseUser.Trim(), "dbo", StringComparison.OrdinalIgnoreCase)) errors.Add($"{title}: DatabaseUser can't be dbo.");
            if (profile.Groups.Count == 0 && profile.Users.Count == 0) errors.Add($"{title} needs Groups or Users.");
            if (profile.Groups.Concat(profile.Users).Any(string.IsNullOrWhiteSpace)) errors.Add($"{title} has a blank group or user.");

            var restricted = profile.Instances.Count > 0 || profile.TagScopes.Count > 0;
            if (profile.AllInstances && restricted) errors.Add($"{title} has AllInstances as well as Instances or TagScopes.  Use one or the other.");
            if (!profile.AllInstances && !restricted) errors.Add($"{title} needs Instances or TagScopes, or AllInstances set to true.");
            if (profile.Instances.Any(string.IsNullOrWhiteSpace)) errors.Add($"{title} has a blank instance.");
            if (profile.TagScopes.Any(s => s.Count == 0)) errors.Add($"{title} has an empty entry in TagScopes.");
            errors.AddRange(profile.TagScopes.SelectMany(s => s).Where(t => t == null || t.IndexOf(':') < 1).Select(t => $"{title}: tag '{t}' should be Name:Value."));
        }

        errors.AddRange(options.Profiles.Where(p => !string.IsNullOrWhiteSpace(p.Name)).GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1).Select(g => $"There is more than one access profile called '{g.Key}'."));

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
