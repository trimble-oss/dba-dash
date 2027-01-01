using DBADashWeb.Security;
using Microsoft.Extensions.Options;

namespace DBADashWeb.Data;

/// <summary>What the Access page starts from</summary>
/// <param name="ActionUsers">The database users that the web app can send messages as</param>
public sealed record AccessPageData(AccessVersion Version, IReadOnlyList<PermissionLevel> Levels, IReadOnlySet<string> ActionUsers, IReadOnlyList<AccessChange> History, IReadOnlyList<AccessMember> Administrators);

/// <summary>What someone would get, and why</summary>
/// <param name="Note">What to know about the answer, such as that their groups aren't known</param>
public sealed record AccessCheck(string Name, UserAccess? Access, IReadOnlyList<(AccessProfile Profile, string Because, bool IsUsed)> Matches, string? Note);

/// <summary>Something an administrator can put right</summary>
public sealed class AccessChangeException(string message) : Exception(message);

/// <summary>Changes who has access.  Everything here is only for administrators, which is checked each time.</summary>
public sealed class AccessAdmin(UserSession session, IAccessStore store, AccessList list, AccessResolver resolver, InstanceScopes scopes, IOptions<AccessOptions> options, IOptions<SignInOptions> signIn, TimeProvider time, ILogger<AccessAdmin> logger)
{
    public bool IsWindows => signIn.Value.IsWindows;

    /// <summary>Whether to offer the Access page to the person</summary>
    public async Task<bool> IsAvailableAsync() => options.Value.AllowChanges && (await session.GetAccessAsync()).IsAdministrator;

    private async Task<UserAccess> CheckAsync()
    {
        var access = await session.GetAccessAsync();
        if (!access.IsAdministrator)
        {
            logger.LogWarning("{UserName} isn't an administrator, and was refused the Access page", access.UserName);
            throw new AccessChangeException("Only administrators can see or change who has access.");
        }
        if (!options.Value.AllowChanges) throw new AccessChangeException("Access can't be changed here.  It is turned off in the web app's settings.");
        return access;
    }

    public async Task<AccessPageData> LoadAsync(CancellationToken token = default)
    {
        await CheckAsync();
        // Not the ones in use, which can be a little behind
        var users = (await store.GetDatabaseUsersAsync(token)).ToLookup(InstanceAction.IsActionUser);
        return new AccessPageData(await store.GetAsync(token), PermissionLevel.For(users[false]), users[true].ToHashSet(StringComparer.OrdinalIgnoreCase), await store.GetHistoryAsync(token), resolver.Administrators());
    }

    /// <summary>Replaces the profiles.  They are used straight away here, and within a minute on any other web server.</summary>
    public async Task<AccessVersion> SaveAsync(IReadOnlyList<AccessProfile> profiles, string change, int basedOnVersionID, CancellationToken token = default)
    {
        var access = await CheckAsync();
        foreach (var profile in profiles) profile.Name = profile.Name.Trim();
        if (AccessRules.Problems(profiles) is { Count: > 0 } problems) throw new AccessChangeException(string.Join("  ", problems));
        var levels = await store.GetDatabaseUsersAsync(token);
        if (profiles.FirstOrDefault(p => !levels.Contains(p.DatabaseUser, StringComparer.Ordinal)) is { } wrong)
        {
            throw new AccessChangeException($"{wrong.Name} has the permission level {wrong.DatabaseUser}, which the web app can't use.  Choose another.");
        }
        var version = await store.SaveAsync(profiles, change, access.UserName, basedOnVersionID, token);
        list.Use(version);
        logger.LogInformation("{UserName} changed access: {Change} (version {VersionID})", access.UserName, change, version.VersionID);
        return version;
    }

    /// <summary>The group or user with a name.  With Windows it has to exist, and Windows says which of the two it is.</summary>
    public async Task<AccessMember> FindMemberAsync(string name, bool isGroup, string? label = null)
    {
        await CheckAsync();
        return await FindEnteredAsync(IsWindows, name, isGroup, label);
    }

    internal static async Task<AccessMember> FindEnteredAsync(bool isWindows, string name, bool isGroup, string? label)
    {
        name = name.Trim();
        if (name.Length == 0) throw new AccessChangeException("Enter a name.");
        if (name.Length > 256) throw new AccessChangeException("The name is too long.");
        if (isWindows) return await WindowsAccounts.FindEnteredAsync(name);
        return new AccessMember(name, string.IsNullOrWhiteSpace(label) ? name : label.Trim(), isGroup);
    }

    /// <summary>The instances a profile is for</summary>
    public async Task<InstanceScope> PreviewAsync(AccessProfile profile)
    {
        var access = await CheckAsync();
        return profile.AllInstances ? InstanceScope.All : (await scopes.LoadAsync([profile], access.DatabaseUser)).Scope;
    }

    /// <summary>What someone would get from the profiles in use</summary>
    /// <param name="groups">With OpenID Connect, groups to say they are in, as the provider can't be asked</param>
    public async Task<AccessCheck> CheckPersonAsync(string name, IEnumerable<string> groups)
    {
        var now = time.GetUtcNow();
        Person person;
        string? note;
        if (IsWindows)
        {
            var user = await FindMemberAsync(name, false);
            if (user.IsGroup) throw new AccessChangeException($"{user.Name} is a group.  Enter a user.");
            var found = await Task.Run(() => WindowsAccounts.SignInOf(user, now));
            note = found == null ? $"Windows didn't say which groups {user.Name} is in, so this only has profiles that name them." : null;
            person = found ?? new Person(user.Name, Person.Set([user.Name, user.Id]), Person.Set([]), now);
        }
        else
        {
            await CheckAsync();
            if (string.IsNullOrWhiteSpace(name)) throw new AccessChangeException("Enter a user name.");
            person = new Person(name.Trim(), Person.Set([name.Trim()], signIn.Value.IsCaseSensitive), Person.Set(groups.Select(g => g.Trim()).Where(g => g.Length > 0), signIn.Value.IsCaseSensitive), now);
            note = "Groups come from your identity provider when someone signs in, so this only has the ones you enter.";
        }

        var access = await resolver.ResolveAsync(person);
        var matches = (await list.GetAsync()).Profiles.Where(p => p.Members.Any(person.Is))
            .Select(p => (p, string.Join(", ", p.Members.Where(person.Is).Select(m => m.Name)), access is { IsAdministrator: false } && access.Profiles.Contains(p))).ToList();
        return new AccessCheck(person.Name, access, matches, note);
    }
}
