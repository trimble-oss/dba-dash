using System.Security.Claims;
using System.Security.Principal;

namespace DBADashWeb.Security;

/// <summary>
/// Someone who has signed in, with what access is matched on.  Kept while their page is open, so that access can be worked out again when the
/// access profiles change.
/// </summary>
/// <param name="Name">As the sign-in gives it, for logs and to show</param>
/// <param name="UserIds">What they can be named by: their user name, and with Windows their SID</param>
/// <param name="GroupIds">With Windows the SIDs of all of their groups, including the ones those groups are in.  Otherwise the values of the group claims.</param>
/// <param name="SignedInUtc">When their session is timed from</param>
public sealed record Person(string Name, IReadOnlySet<string> UserIds, IReadOnlySet<string> GroupIds, DateTimeOffset SignedInUtc)
{
    /// <summary>Which OpenID Connect sign-in it is</summary>
    public string? SessionId { get; init; }

    public bool Is(AccessMember member) => (member.IsGroup ? GroupIds : UserIds).Contains(member.Id);

    public static Person? From(ClaimsPrincipal principal, SignInOptions signIn, TimeProvider time)
    {
        var name = signIn.IsWindows ? principal.Identity?.Name : principal.FindFirst(signIn.OpenIdConnect.UserNameClaim)?.Value;
        if (string.IsNullOrWhiteSpace(name)) return null;

        if (OperatingSystem.IsWindows() && signIn.IsWindows && principal.Identity is WindowsIdentity windows) return FromWindows(windows, time.GetUtcNow());

        var types = signIn.IsWindows ? [ClaimTypes.Role, ClaimTypes.GroupSid] : signIn.OpenIdConnect.GroupClaimsOrDefault;
        return new Person(name, Set([name], signIn.IsCaseSensitive), Set(principal.Claims.Where(c => types.Contains(c.Type, StringComparer.Ordinal)).Select(c => c.Value), signIn.IsCaseSensitive),
            // Windows sign-ins are checked with every new connection, so the session starts now
            signIn.IsWindows ? time.GetUtcNow() : AccessResolver.SignedIn(principal)) { SessionId = signIn.IsWindows ? null : principal.FindFirst(AccessResolver.SessionClaim)?.Value };
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static Person FromWindows(WindowsIdentity identity, DateTimeOffset signedInUtc) =>
        // Groups leaves out ones that are only there to deny access
        new(identity.Name, Set(identity.User is { } sid ? [identity.Name, sid.Value] : [identity.Name]), Set(identity.Groups?.Select(g => g.Value) ?? []), signedInUtc);

    /// <summary>What access is matched on</summary>
    public static IReadOnlySet<string> Set(IEnumerable<string> values, bool isCaseSensitive = false) => values.ToHashSet(isCaseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
}
