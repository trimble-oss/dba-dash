using Microsoft.Extensions.Options;

namespace DBADashWeb.Security;

/// <summary>
/// Who looks after access.  In the web server's own settings, so that nobody can give themselves this in the app, or take it from everybody.
/// What everyone else can do is in the access profiles, which these people change in the app: see <see cref="AccessProfile"/>.
/// </summary>
public sealed class AccessOptions
{
    public const string Section = "Access";

    public AccessAdministrators Administrators { get; set; } = new();

    /// <summary>Whether access can be changed in the app.  Without it, someone who gets hold of an administrator's session can't give access to others.</summary>
    public bool AllowChanges { get; set; } = true;
}

/// <summary>The people who can change access.  They see every instance, as they could give themselves that.</summary>
public sealed class AccessAdministrators
{
    /// <summary>Windows groups (DOMAIN\Group or a SID), or values of the group claims of an OpenID Connect sign-in</summary>
    public List<string> Groups { get; set; } = [];

    /// <summary>User names, as the sign-in gives them</summary>
    public List<string> Users { get; set; } = [];

    /// <summary>The permission level they have: see <see cref="PermissionLevel"/></summary>
    public string DatabaseUser { get; set; } = PermissionLevel.Highest;
}

public sealed class AccessOptionsValidator : IValidateOptions<AccessOptions>
{
    public ValidateOptionsResult Validate(string? name, AccessOptions options)
    {
        var errors = new List<string>();
        var administrators = options.Administrators;
        if (administrators.Groups.Count == 0 && administrators.Users.Count == 0) errors.Add("Access:Administrators needs Groups or Users.  They give everyone else access, in the app.");
        if (administrators.Groups.Concat(administrators.Users).Any(string.IsNullOrWhiteSpace)) errors.Add("Access:Administrators has a blank group or user.");
        if (AccessRules.DatabaseUserProblem(administrators.DatabaseUser) is { } problem) errors.Add($"Access:Administrators:DatabaseUser {problem}");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
