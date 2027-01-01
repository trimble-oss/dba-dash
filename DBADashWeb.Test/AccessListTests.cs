using DBADashWeb.Data;
using DBADashWeb.Security;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Security.Claims;
using System.Security.Principal;

namespace DBADashWeb.Test;

/// <summary>Access as it changes, and who can change it</summary>
[TestClass]
public class AccessListTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class SignedIn(Person? person) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new AccessIdentity("someone", null, person))));
    }

    private readonly Clock clock = new();
    private readonly TestAccess store = new(Profile("Web", "web"));

    private static AccessProfile Profile(string name, params string[] groups) => new() { Name = name, Members = groups.Select(TestAccess.Group).ToList(), DatabaseUser = "web_read", AllInstances = true };

    private Person InGroups(params string[] groups) => new("a@example.com", Person.Set(["a@example.com"]), Person.Set(groups), clock.Now);

    private AccessAdmin Admin(Person person, bool allowChanges = true, bool isWindows = false, bool isCaseSensitive = false)
    {
        var signIn = new SignInOptions { Mode = isWindows ? "Windows" : "OpenIdConnect", OpenIdConnect = { UserNameClaim = "preferred_username", CaseSensitive = isCaseSensitive } };
        var list = new AccessList(store, clock, NullLogger<AccessList>.Instance);
        var resolver = TestAccess.Resolver(list, clock, signIn);
        var connections = new RepositoryConnections(new ConfigurationBuilder().AddInMemoryCollection([new("ConnectionStrings:Repository", "Server=127.0.0.1,1;Database=None;Connect Timeout=1")]).Build(), NullLogger<RepositoryConnections>.Instance);
        return new AccessAdmin(new UserSession(new SignedIn(person), resolver, clock), store, list, resolver, new InstanceScopes(connections, clock, NullLogger<InstanceScopes>.Instance),
            Options.Create(new AccessOptions { AllowChanges = allowChanges }), Options.Create(signIn), clock, NullLogger<AccessAdmin>.Instance);
    }

    [TestMethod]
    public async Task Changes_ApplyToPagesThatAreOpen()
    {
        var session = new UserSession(new SignedIn(InGroups("web")), TestAccess.Resolver(store, clock), clock);
        Assert.AreEqual("web_read", (await session.GetAccessAsync()).DatabaseUser);

        store.Version = new AccessVersion(2, [Profile("Web", "other")]);
        Assert.IsNotNull(await session.GetAccessAsync(), "Not read every time");
        clock.Now += AccessList.KeepFor;

        await Assert.ThrowsAsync<SessionEndedException>(() => session.GetAccessAsync());
        store.Version = new AccessVersion(3, [Profile("Web", "other", "WEB")]);
        clock.Now += AccessList.KeepFor;
        Assert.IsNotNull(await session.GetAccessAsync());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AChangeWhileTheProfilesAreRead_IsKept(bool readFails)
    {
        var list = new AccessList(store, clock, NullLogger<AccessList>.Instance);
        await list.GetAsync();
        clock.Now += AccessList.KeepFor;
        var slow = new TaskCompletionSource();
        (store.Slow, store.Error) = (slow.Task, readFails ? new InvalidOperationException() : null);
        var reading = list.GetAsync();

        list.Use(new AccessVersion(3, []));
        list.Use(new AccessVersion(2, [Profile("Web", "web")])); // Saved before it, but slower to say so
        slow.SetResult();

        Assert.AreEqual(3, (await reading).VersionID);
        Assert.AreEqual(3, (await list.GetAsync()).VersionID);
    }

    [TestMethod]
    public async Task ARepositoryRestoredFromABackup_HasTheProfilesOfTheBackup()
    {
        var list = new AccessList(store, clock, NullLogger<AccessList>.Instance);
        list.Use(new AccessVersion(5, []));
        clock.Now += AccessList.KeepFor;

        Assert.AreEqual(1, (await list.GetAsync()).VersionID);
    }

    [TestMethod]
    public async Task WhenAccessCannotBeRead_TheLastIsUsed()
    {
        var resolver = TestAccess.Resolver(store, clock);
        Assert.IsNotNull(await resolver.ResolveAsync(InGroups("web")));
        store.Error = new InvalidOperationException();
        clock.Now += TimeSpan.FromHours(1);

        Assert.IsNotNull(await resolver.ResolveAsync(InGroups("web")));
        var reads = store.Reads;
        await resolver.ResolveAsync(InGroups("web"));
        Assert.AreEqual(reads, store.Reads, "Not tried again for everything someone does");

        await Assert.ThrowsAsync<AccessUnavailableException>(() => TestAccess.Resolver(new TestAccess { Error = new InvalidOperationException() }).ResolveAsync(InGroups("web")));
    }

    [TestMethod]
    public async Task ProfilesThatAreNotValid_GiveNobodyAccess()
    {
        var resolver = TestAccess.Resolver(new TestAccess(Profile("Web", "web"), new AccessProfile { Name = "Typed in", Members = [TestAccess.Group("web")], DatabaseUser = "web_read" }), clock);

        Assert.IsNull(await resolver.ResolveAsync(InGroups("web")));
        Assert.IsNotNull(await resolver.ResolveAsync(InGroups("admins")));
    }

    [TestMethod]
    public async Task Administrators_SeeEverythingWhateverTheProfilesSay()
    {
        var access = (await TestAccess.Resolver(store, clock).ResolveAsync(InGroups("web", "admins")))!;

        Assert.IsTrue(access.IsAdministrator);
        Assert.IsTrue(access.AllInstances);
        Assert.AreEqual("web_app", access.DatabaseUser);
        Assert.IsNull(await TestAccess.Resolver(store, clock).ResolveAsync(new Person("admins", Person.Set(["admins"]), Person.Set([]), clock.Now)), "A user with the name of the group");
    }

    [TestMethod]
    public async Task OnlyAdministrators_CanChangeAccess()
    {
        foreach (var admin in new[] { Admin(InGroups("web")), Admin(InGroups("admins"), allowChanges: false) })
        {
            Assert.IsFalse(await admin.IsAvailableAsync());
            await Assert.ThrowsAsync<AccessChangeException>(() => admin.LoadAsync());
            await Assert.ThrowsAsync<AccessChangeException>(() => admin.SaveAsync([Profile("Mine", "web")], "Added", 1));
            await Assert.ThrowsAsync<AccessChangeException>(() => admin.FindMemberAsync("a", true));
            await Assert.ThrowsAsync<AccessChangeException>(() => admin.CheckPersonAsync("a", []));
            await Assert.ThrowsAsync<AccessChangeException>(() => admin.PreviewAsync(Profile("Mine", "web")));
        }
        Assert.AreEqual(1, store.Version.VersionID);

        await Admin(InGroups("admins")).SaveAsync([Profile(" Mine ", "web")], "Added", 1);

        Assert.AreEqual("Mine", store.Version.Profiles.Single().Name);
    }

    [TestMethod]
    public async Task OnlyLevelsTheAppHas_CanBeGiven()
    {
        var profile = Profile("Mine", "web");
        profile.DatabaseUser = "someone_else";

        await Assert.ThrowsAsync<AccessChangeException>(() => Admin(InGroups("admins")).SaveAsync([profile], "Added", 1));
        await Assert.ThrowsAsync<AccessChangeException>(() => Admin(InGroups("admins")).SaveAsync([Profile("Mine")], "Added", 1), "Nobody it is for");
    }

    [TestMethod]
    public async Task UsersForMessages_AreNotLevels()
    {
        var data = await Admin(InGroups("admins")).LoadAsync();
        Assert.IsFalse(data.Levels.Any(l => InstanceAction.IsActionUser(l.DatabaseUser)));
        CollectionAssert.AreEquivalent(new[] { InstanceAction.MessagingUser, "WebJobs", "WebKillSession", "WebPlanForcing" }, data.ActionUsers.ToList());

        var profile = Profile("Mine", "web");
        profile.DatabaseUser = InstanceAction.MessagingUser;
        await Assert.ThrowsAsync<AccessChangeException>(() => Admin(InGroups("admins")).SaveAsync([profile], "Added", 1));
    }

    [TestMethod]
    public async Task CheckingAPerson_SaysWhy()
    {
        var other = Profile("App", "dba");
        other.DatabaseUser = "web_app";
        store.Version = new AccessVersion(1, [Profile("Web", "web"), other, Profile("Named", "x")]);
        store.Version.Profiles[2].Members.Add(TestAccess.User("b@example.com"));

        var check = await Admin(InGroups("admins")).CheckPersonAsync("B@example.com", ["web", " dba "]);

        Assert.AreEqual("web_read", check.Access!.DatabaseUser);
        CollectionAssert.AreEqual(new[] { ("Web", true), ("App", false), ("Named", true) }, check.Matches.Select(m => (m.Profile.Name, m.IsUsed)).ToList());
        Assert.AreEqual("b@example.com", check.Matches[2].Because);
        Assert.IsNull((await Admin(InGroups("admins")).CheckPersonAsync("c@example.com", [])).Access);

        var exact = Admin(InGroups("admins"), isCaseSensitive: true);
        Assert.IsNull((await exact.CheckPersonAsync("B@example.com", ["WEB", "ADMINS"])).Access, "As when they sign in");
        Assert.IsNotNull((await exact.CheckPersonAsync("b@example.com", [])).Access);
    }

    [TestMethod]
    public async Task WindowsAccounts_AreMatchedOnTheirSid()
    {
        if (!OperatingSystem.IsWindows()) return;
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var name = users.Translate(typeof(NTAccount)).Value;

        var group = WindowsAccounts.Find(name[(name.IndexOf('\\') + 1)..])!;

        Assert.AreEqual(new AccessMember(users.Value, name, true), group);
        Assert.AreEqual(group, WindowsAccounts.Find(users.Value));
        Assert.IsNull(WindowsAccounts.Find("no-such-account-" + Guid.NewGuid().ToString("N")[..8]));
        Assert.IsNull(WindowsAccounts.Find("S-1-not"));

        using var me = WindowsIdentity.GetCurrent();
        var signIn = new SignInOptions { Mode = "Windows" };
        var found = WindowsAccounts.Find(me.Name)!;
        Assert.AreEqual(new AccessMember(me.User!.Value, found.Name, false), found);
        foreach (var member in new[] { group, found })
        {
            var profile = Profile("Me");
            profile.Members = [member];
            var principal = await TestAccess.Resolver(new TestAccess(profile), signIn: signIn).TransformAsync(new WindowsPrincipal(me));
            Assert.AreEqual("web_read", AccessResolver.AccessOf(principal)?.DatabaseUser, member.Name);
        }
    }
}
