using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using System.ComponentModel;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;

namespace DBADashWeb.Security;

/// <summary>What a signed-in person can do and see.</summary>
/// <param name="UserName">As the sign-in gives it, for logs and to show</param>
/// <param name="RepositoryUserName">Whose settings to use in DBADash.Users</param>
/// <param name="DatabaseUser">The database user their queries run as</param>
/// <param name="Profiles">The profiles that give them their instances</param>
/// <param name="ExpiresUtc">When they have to sign in again</param>
/// <param name="IsAdministrator">Whether they look after access</param>
public sealed record UserAccess(string UserName, string RepositoryUserName, string DatabaseUser, IReadOnlyList<AccessProfile> Profiles, DateTimeOffset ExpiresUtc, bool IsAdministrator = false)
{
    /// <summary>
    /// The profiles that let them do something on their instances.  All of the ones they match, as one with another permission level can still
    /// say what they do on its instances: <see cref="Profiles"/> only has to leave it out of what they see.
    /// </summary>
    public IReadOnlyList<AccessProfile> ActionProfiles { get; init; } = [];

    /// <summary>Whether they can do it on any instance</summary>
    public bool Has(InstanceAction action) => ActionProfiles.Any(p => p.Actions.Contains(action.Id));

    public bool AllInstances => Profiles.Any(p => p.AllInstances);

    /// <summary>The same for people with the same access, so what they can see is only looked up once</summary>
    public static string ScopeKey(string databaseUser, IEnumerable<AccessProfile> profiles) => databaseUser + "\n" + JsonSerializer.Serialize(profiles.Select(p => new { p.Instances, p.TagScopes }));
}

/// <summary>
/// An identity this app has checked against its access profiles.  A type of its own rather than a claim, because claims come from the identity
/// provider and one could be given the same name.
/// </summary>
/// <param name="access">Null for someone who signed in but has no access</param>
/// <param name="person">Null for a sign-in without a name</param>
/// <param name="isUnknown">The access profiles couldn't be read</param>
/// <param name="isNotKerberos">They signed in with NTLM, which isn't accepted.  Nothing is known about their access.</param>
public sealed class AccessIdentity(string name, UserAccess? access, Person? person, bool isUnknown = false, bool isNotKerberos = false) : ClaimsIdentity([new Claim(ClaimTypes.Name, name)], "DBADashWeb", ClaimTypes.Name, ClaimTypes.Role)
{
    /// <summary>When they signed in.  <see cref="AccessResolver.ResolveAsync"/> has what it is now.</summary>
    public UserAccess? Access => access;

    public Person? Person => person;

    public bool IsUnknown => isUnknown;

    public bool IsNotKerberos => isNotKerberos;

    public override ClaimsIdentity Clone() => this;
}

/// <summary>
/// Matches people to the access profiles.
///
/// <para>Administrators come first, whatever the profiles say.  For anyone else, the first profile that matches says which database user is
/// used.  Other matching profiles with the same database user add their instances to it.  One with a different database user doesn't: its
/// instances would be opened up to permissions that weren't given for them.  What can be done on instances comes from every matching profile,
/// for the instances of that profile that they see.</para>
/// </summary>
public sealed class AccessResolver(AccessList list, IOptions<AccessOptions> options, IOptions<SignInOptions> signIn, TimeProvider time, ILogger<AccessResolver> logger) : IClaimsTransformation
{
    /// <summary>Added when an OpenID Connect sign-in completes, to time the session from.  Any the provider sent is removed.</summary>
    public const string SignedInClaim = "dbadash:signed_in";

    /// <summary>Says which OpenID Connect sign-in this is, to tell when it has been signed out of.  Any the provider sent is removed.</summary>
    public const string SessionClaim = "dbadash:session";

    private static readonly TimeSpan LookUpAgainAfter = TimeSpan.FromMinutes(1);
    private (List<AccessMember> Members, DateTimeOffset LookUpAgain)? administrators;

    public async Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
    {
        if (principal.Identity is AccessIdentity || principal.Identity?.IsAuthenticated != true) return principal;
        var person = Person.From(principal, signIn.Value, time);
        if (person == null) return new ClaimsPrincipal(new AccessIdentity("(no name)", null, null));
        // Anything but Kerberos, rather than NTLM, so that a name that isn't expected doesn't let it through
        if (signIn.Value is { IsWindows: true, KerberosOnly: true } && !string.Equals(principal.Identity.AuthenticationType, "Kerberos", StringComparison.OrdinalIgnoreCase))
        {
            return new ClaimsPrincipal(new AccessIdentity(person.Name, null, null, isNotKerberos: true));
        }
        try
        {
            return new ClaimsPrincipal(new AccessIdentity(person.Name, await ResolveAsync(person), person));
        }
        catch (AccessUnavailableException)
        {
            return new ClaimsPrincipal(new AccessIdentity(person.Name, null, person, isUnknown: true));
        }
    }

    public static UserAccess? AccessOf(ClaimsPrincipal? principal) => (principal?.Identity as AccessIdentity)?.Access;

    /// <summary>The access someone has now, or null for none</summary>
    /// <exception cref="AccessUnavailableException">The access profiles couldn't be read</exception>
    public async Task<UserAccess?> ResolveAsync(Person person)
    {
        // DBADash.Users.UserName is this long: a longer name would be cut short, and could then be someone else's
        if (person.Name.Length > 128) return null;
        if (Administrators().Any(person.Is))
        {
            // They could give themselves any of the actions, so they have them
            List<AccessProfile> all = [new() { Name = "Administrators", DatabaseUser = options.Value.Administrators.DatabaseUser, AllInstances = true, Actions = [.. InstanceAction.All.Select(a => a.Id)] }];
            return Access(person, options.Value.Administrators.DatabaseUser, all, all, true);
        }
        return Match(person, (await list.GetAsync()).Profiles);
    }

    /// <summary>The access that some profiles give someone who isn't an administrator</summary>
    public UserAccess? Match(Person person, IReadOnlyList<AccessProfile> profiles)
    {
        var matches = profiles.Where(p => p.Members.Any(person.Is)).ToList();
        return matches.Count == 0 ? null : Access(person, matches[0].DatabaseUser, matches.Where(p => string.Equals(p.DatabaseUser, matches[0].DatabaseUser, StringComparison.Ordinal)).ToList(), matches, false);
    }

    private UserAccess Access(Person person, string databaseUser, IReadOnlyList<AccessProfile> profiles, IEnumerable<AccessProfile> matches, bool isAdministrator) =>
        new(person.Name, signIn.Value.IsWindows ? ShortName(person.Name) : person.Name, databaseUser, profiles, person.SignedInUtc.AddHours(signIn.Value.SessionHours), isAdministrator)
        {
            ActionProfiles = matches.Where(p => p.Actions.Count > 0).ToList()
        };

    /// <summary>The administrators, by what sign-ins are matched on</summary>
    public IReadOnlyList<AccessMember> Administrators()
    {
        if (administrators is { } known && (known.LookUpAgain > time.GetUtcNow())) return known.Members;
        var settings = options.Value.Administrators;
        var members = settings.Users.Select(u => new AccessMember(u.Trim(), u.Trim(), false)).ToList();
        var allFound = true;
        foreach (var name in settings.Groups.Select(g => g.Trim()))
        {
            var member = signIn.Value.IsWindows && OperatingSystem.IsWindows() && !name.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase) ? Find(name) : new AccessMember(name, name, true);
            if (member != null) members.Add(member);
            else allFound = false;
        }
        // One that isn't found could be because no domain controller can be reached for now
        administrators = (members, allFound ? DateTimeOffset.MaxValue : time.GetUtcNow() + LookUpAgainAfter);
        return members;
    }

    private AccessMember? Find(string group)
    {
        try
        {
            if (WindowsAccounts.Find(group) is { IsGroup: true } found) return found;
            logger.LogError("There is no Windows group called {Group}, which is in Access:Administrators:Groups", group);
        }
        catch (Win32Exception ex)
        {
            logger.LogError(ex, "The Windows group {Group}, in Access:Administrators:Groups, can't be looked up", group);
        }
        return null;
    }

    internal static DateTimeOffset SignedIn(ClaimsPrincipal principal) =>
        long.TryParse(principal.FindFirst(SignedInClaim)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : DateTimeOffset.MinValue.AddYears(1); // Not one of our sign-ins: already over

    /// <summary>The Windows app keeps settings by user name without the domain, so the same settings are found here</summary>
    private static string ShortName(string name) => name[(name.LastIndexOf('\\') + 1)..];
}
