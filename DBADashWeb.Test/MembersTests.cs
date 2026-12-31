using DBADashWeb.Components;
using DBADashWeb.Components.Setup;
using DBADashWeb.Data;
using DBADashWeb.Security;
using DBADashWeb.Setup;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DBADashWeb.Test;

/// <summary>Entering groups and users in setup</summary>
[TestClass]
public class MembersTests
{
    private sealed class Lifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => default;
        public CancellationToken ApplicationStopping => default;
        public CancellationToken ApplicationStopped => default;
        public void StopApplication() { }
    }

    private static async Task<(TestPage Page, SetupState State)> OpenAsync()
    {
        var server = new TestServer(AppContext.BaseDirectory);
        var state = new SetupState(SetupAnswers.From(new ConfigurationBuilder().Build()), server) { Page = 3 };
        state.SetMode(false);
        return (await TestPage.OpenAsync<SetupPage>(services => services.AddSingleton(state).AddSingleton<ISetupServer>(server).AddSingleton<SetupRun>()
            .AddSingleton<PageErrors>().AddSingleton<IHostApplicationLifetime>(new Lifetime())), state);
    }

    private static Task NextAsync(TestPage page) => page.SendAsync(page.Elements().Single(e => e.Attributes.GetValueOrDefault("id") as string == "setup"), "onsubmit", EventArgs.Empty);

    [TestMethod]
    public async Task EnteredButNotAdded_IsIncluded()
    {
        var (page, state) = await OpenAsync();
        await page.TypeAsync("Group's value", " DBADash-Admins ");
        await page.TypeAsync("Kind", "user", 1);
        await page.TypeAsync("User name", "a@example.com");

        await NextAsync(page);

        Assert.AreEqual(4, state.Page, page.Elements().FirstOrDefault(e => e.Attributes.GetValueOrDefault("role") as string == "alert")?.Text);
        Assert.AreEqual(new AccessMember("DBADash-Admins", "DBADash-Admins", true), state.Answers.Administrators.Single());
        Assert.AreEqual(new AccessMember("a@example.com", "a@example.com", false), state.Answers.FirstAccess.Single());
    }

    [TestMethod]
    public async Task NothingEntered_IsAskedFor()
    {
        var (page, state) = await OpenAsync();

        await NextAsync(page);

        Assert.AreEqual(3, state.Page);
        Assert.AreEqual(0, state.Answers.Administrators.Count);
    }

    /// <summary>A list that is bound to a value that is true or false is blank</summary>
    [TestMethod]
    public async Task Kind_StartsWithGroup()
    {
        var (page, _) = await OpenAsync();

        foreach (var kind in page.Elements().Where(e => e.Name == "select")) Assert.AreEqual("group", kind.Attributes["value"]);
    }
}

public partial class RepositorySqlTests
{
    private sealed class Browser : IJSRuntime, IJSObjectReference
    {
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => ValueTask.FromResult((T)(object)(identifier switch { "import" => this, "timeZone" => "UTC", _ => null! }));
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken token, object?[]? args) => InvokeAsync<T>(identifier, args);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Address : NavigationManager
    {
        public Address() => Initialize("https://localhost/", "https://localhost/access");
    }

    [TestMethod]
    public async Task AccessPage_SavesWhatWasEnteredButNotAdded()
    {
        var store = new TestAccess();
        var signIn = new SignInOptions { Mode = "OpenIdConnect", OpenIdConnect = { UserNameClaim = "preferred_username" } };
        var list = new AccessList(store, TimeProvider.System, NullLogger<AccessList>.Instance);
        var resolver = TestAccess.Resolver(list);
        var session = SessionFor(new Person("admin", Person.Set(["admin"]), Person.Set(["admins"]), DateTimeOffset.UtcNow), resolver);
        var admin = new AccessAdmin(session, store, list, resolver, Scopes(), Options.Create(new AccessOptions()), Options.Create(signIn), TimeProvider.System, NullLogger<AccessAdmin>.Instance);
        var page = await TestPage.OpenAsync<AccessPage>(services => services.AddSingleton(admin).AddSingleton<PageErrors>().AddSingleton<PageScript>()
            .AddSingleton(new Repository(session, connections, Scopes(), new WorkLimits(), NullLogger<Repository>.Instance)).AddSingleton<IJSRuntime>(new Browser()).AddSingleton<NavigationManager>(new Address()));
        for (var i = 0; i < 100 && page.Elements().All(e => e.Text != "Add a profile"); i++) await Task.Delay(100);
        await page.ClickAsync("Add a profile");
        await page.TypeAsync("Name", "Developers");
        await page.TypeAsync("Group's value", "DBADash-Developers");

        await page.ClickAsync("Save");

        var saved = store.Version.Profiles.Single();
        Assert.AreEqual("Developers", saved.Name);
        Assert.AreEqual(TestAccess.Group("DBADash-Developers"), saved.Members.Single());
    }
}
