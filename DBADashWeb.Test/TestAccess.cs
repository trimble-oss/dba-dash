using DBADashWeb.Data;
using DBADashWeb.Security;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Security.Claims;

namespace DBADashWeb.Test;

/// <summary>Access profiles that aren't in a repository</summary>
internal sealed class TestAccess(params AccessProfile[] profiles) : IAccessStore
{
    public AccessVersion Version { get; set; } = new(1, profiles);
    public Exception? Error { get; set; }
    public int Reads { get; private set; }

    /// <summary>What a read waits for once it has what is there, as when the repository is slow</summary>
    public Task? Slow { get; set; }

    public async Task<AccessVersion> GetAsync(CancellationToken token)
    {
        Reads++;
        var (version, error) = (Version, Error);
        if (Slow != null) await Slow;
        return error == null ? version : throw error;
    }

    public Task<IReadOnlyList<AccessChange>> GetHistoryAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<AccessChange>>([]);

    public Task<IReadOnlyList<string>> GetDatabaseUsersAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<string>>(["web_read", "web_app", .. CanSend ? InstanceAction.All.Select(a => a.DatabaseUser).Distinct() : []]);

    /// <summary>Whether the web app has been allowed to send messages</summary>
    public bool CanSend { get; init; } = true;

    public Task<AccessVersion> SaveAsync(IReadOnlyList<AccessProfile> profiles, string change, string changedBy, int basedOnVersionID, CancellationToken token) =>
        Task.FromResult(Version = new AccessVersion(basedOnVersionID + 1, profiles));

    /// <summary>For what is drawn without a page</summary>
    public static DrawingQueue Queue() => new(new WorkLimits(), new Nobody());

    private sealed class Nobody : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(new ClaimsPrincipal()));
    }

    public static AccessMember Group(string id) => new(id, id, true);

    public static AccessMember User(string id) => new(id, id, false);

    /// <summary>With an administrators group called admins</summary>
    public static AccessResolver Resolver(IAccessStore store, TimeProvider? time = null, SignInOptions? signIn = null) => Resolver(new AccessList(store, time ?? TimeProvider.System, NullLogger<AccessList>.Instance), time, signIn);

    public static AccessResolver Resolver(AccessList list, TimeProvider? time = null, SignInOptions? signIn = null) =>
        new(list, Options.Create(new AccessOptions { Administrators = { Groups = ["admins"], DatabaseUser = "web_app" } }),
            Options.Create(signIn ?? new SignInOptions { Mode = "OpenIdConnect", OpenIdConnect = { UserNameClaim = "preferred_username" } }), time ?? TimeProvider.System, NullLogger<AccessResolver>.Instance);
}
