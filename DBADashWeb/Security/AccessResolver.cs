using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using System.Globalization;
using System.Security.Claims;
using System.Security.Principal;

namespace DBADashWeb.Security;

/// <summary>What a signed-in person can do and see.</summary>
/// <param name="UserName">As the sign-in gives it, for logs and to show</param>
/// <param name="RepositoryUserName">Whose settings to use in DBADash.Users</param>
/// <param name="DatabaseUser">The database user their queries run as</param>
/// <param name="Profiles">The profiles that give them their instances</param>
/// <param name="ExpiresUtc">When they have to sign in again</param>
public sealed record UserAccess(string UserName, string RepositoryUserName, string DatabaseUser, IReadOnlyList<AccessProfile> Profiles, DateTimeOffset ExpiresUtc)
{
    public bool AllInstances => Profiles.Any(p => p.AllInstances);

    /// <summary>The same for people with the same access, so what they can see is only looked up once</summary>
    public string ScopeKey => DatabaseUser + "\n" + string.Join("\n", Profiles.Select(p => p.Name));
}

/// <summary>
/// An identity this app has checked against its access profiles.  A type of its own rather than a claim, because claims come from the identity
/// provider and one could be given the same name.
/// </summary>
public sealed class AccessIdentity : ClaimsIdentity
{
    public AccessIdentity(string name, UserAccess? access) : base([new Claim(ClaimTypes.Name, name)], "DBADashWeb", ClaimTypes.Name, ClaimTypes.Role) => Access = access;

    /// <summary>Null for someone who signed in but matches no profile</summary>
    public UserAccess? Access { get; }

    public override ClaimsIdentity Clone() => this;
}

/// <summary>
/// Matches a sign-in to the access profiles.
///
/// <para>The first profile that matches says which database user is used.  Other matching profiles with the same database user add their
/// instances to it.  One with a different database user doesn't: its instances would be opened up to permissions that weren't given for them.</para>
/// </summary>
public sealed class AccessResolver(IOptions<AccessOptions> access, IOptions<SignInOptions> signIn, TimeProvider time) : IClaimsTransformation
{
    /// <summary>Added when an OpenID Connect sign-in completes, to time the session from.  Any the provider sent is removed.</summary>
    public const string SignedInClaim = "dbadash:signed_in";

    public Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
    {
        if (principal.Identity is AccessIdentity || principal.Identity?.IsAuthenticated != true) return Task.FromResult(principal);
        return Task.FromResult(new ClaimsPrincipal(new AccessIdentity(UserName(principal) ?? "(no name)", Resolve(principal))));
    }

    public static UserAccess? AccessOf(ClaimsPrincipal? principal) => (principal?.Identity as AccessIdentity)?.Access;

    public UserAccess? Resolve(ClaimsPrincipal principal)
    {
        var name = UserName(principal);
        // DBADash.Users.UserName is this long: a longer name would be cut short, and could then be someone else's
        if (name == null || name.Length > 128) return null;

        var matches = access.Value.Profiles.Where(p => Matches(p, principal, name)).ToList();
        if (matches.Count == 0) return null;

        var databaseUser = matches[0].DatabaseUser;
        return new UserAccess(name,
            signIn.Value.IsWindows ? ShortName(name) : name,
            databaseUser,
            matches.Where(p => string.Equals(p.DatabaseUser, databaseUser, StringComparison.Ordinal)).ToList(),
            SignedIn(principal).AddHours(signIn.Value.SessionHours));
    }

    private bool Matches(AccessProfile profile, ClaimsPrincipal principal, string name) =>
        profile.Users.Contains(name, StringComparer.OrdinalIgnoreCase) || profile.Groups.Any(g => IsInGroup(principal, g));

    /// <summary>Is the person in this group, by the kind of sign-in in use?</summary>
    public bool IsInGroup(ClaimsPrincipal principal, string group)
    {
        if (!signIn.Value.IsWindows)
        {
            return principal.Claims.Any(c => signIn.Value.OpenIdConnect.GroupClaimsOrDefault.Contains(c.Type, StringComparer.Ordinal)
                                             && string.Equals(c.Value, group, StringComparison.OrdinalIgnoreCase));
        }
        if (OperatingSystem.IsWindows() && principal is WindowsPrincipal windows && group.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase))
        {
            return windows.IsInRole(new SecurityIdentifier(group));
        }
        return principal.IsInRole(group);
    }

    private string? UserName(ClaimsPrincipal principal)
    {
        var name = signIn.Value.IsWindows ? principal.Identity?.Name : principal.FindFirst(signIn.Value.OpenIdConnect.UserNameClaim)?.Value;
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    private DateTimeOffset SignedIn(ClaimsPrincipal principal)
    {
        // Windows sign-ins are checked with every new connection, so the session starts now
        if (signIn.Value.IsWindows) return time.GetUtcNow();
        return long.TryParse(principal.FindFirst(SignedInClaim)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : DateTimeOffset.MinValue.AddYears(1); // Not one of our sign-ins: already over
    }

    /// <summary>The Windows app keeps settings by user name without the domain, so the same settings are found here</summary>
    private static string ShortName(string name) => name[(name.LastIndexOf('\\') + 1)..];
}
