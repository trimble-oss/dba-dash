using DBADashWeb.Data;
using DBADashWeb.Security;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Data;
using System.Security.Claims;

namespace DBADashWeb.Test;

/// <summary>Who gets in, and which calls someone who can only see some instances is allowed to make.</summary>
[TestClass]
public class AccessTests
{
    private static readonly AccessProfile Dbas = new() { Name = "DBAs", Members = [TestAccess.Group("dba")], DatabaseUser = "web_app", AllInstances = true };
    private static readonly AccessProfile Payments = new() { Name = "Payments", Members = [TestAccess.Group("payments")], DatabaseUser = "web_read", Instances = ["SQL1"] };
    private static readonly AccessProfile Web = new() { Name = "Web", Members = [TestAccess.Group("web")], DatabaseUser = "web_read", TagScopes = [["Team:Web"]] };

    private static AccessResolver Resolver(params AccessProfile[] profiles) => TestAccess.Resolver(new TestAccess(profiles));

    private static async Task<UserAccess?> ResolveAsync(AccessResolver resolver, ClaimsPrincipal principal) => AccessResolver.AccessOf(await resolver.TransformAsync(principal));

    private static ClaimsPrincipal Person(string name, params (string Type, string Value)[] claims) =>
        new(new ClaimsIdentity(claims.Select(c => new Claim(c.Type, c.Value)).Append(new Claim("preferred_username", name)), "OpenIdConnect"));

    [TestMethod]
    public async Task NoMatchingProfile_HasNoAccess()
    {
        var resolver = Resolver(Dbas, Payments);

        Assert.IsNull(await ResolveAsync(resolver, Person("a@example.com")));
        Assert.IsNull(await ResolveAsync(resolver, Person("a@example.com", ("groups", "dba-team"))), "Part of a group's name isn't the group");
        Assert.IsNull(await ResolveAsync(resolver, Person("a@example.com", ("department", "dba"))), "Only the group claims have groups");
        Assert.IsNull(await ResolveAsync(resolver, Person(new string('a', 129), ("groups", "dba"))), "Would be cut short in DBADash.Users");
    }

    [TestMethod]
    public async Task ProfilesWithTheSameDatabaseUser_AddUp()
    {
        var access = (await ResolveAsync(Resolver(Dbas, Payments, Web), Person("a@example.com", ("groups", "web"), ("groups", "payments"))))!;

        Assert.AreEqual("web_read", access.DatabaseUser);
        CollectionAssert.AreEqual(new[] { "Payments", "Web" }, access.Profiles.Select(p => p.Name).ToList());
        Assert.IsFalse(access.AllInstances);
    }

    [TestMethod]
    public async Task ProfileWithAnotherDatabaseUser_DoesNotLendItsInstances()
    {
        var limitedApp = new AccessProfile { Name = "Limited", Members = [TestAccess.Group("web")], DatabaseUser = "web_app", Instances = ["SQL1"] };
        var allRead = new AccessProfile { Name = "Read", Members = [TestAccess.Group("everyone")], DatabaseUser = "web_read", AllInstances = true };

        var access = (await ResolveAsync(Resolver(limitedApp, allRead), Person("a@example.com", ("groups", "web"), ("groups", "everyone"))))!;

        Assert.AreEqual("web_app", access.DatabaseUser);
        Assert.IsFalse(access.AllInstances);
    }

    [TestMethod]
    public async Task Actions_ComeFromEveryMatchingProfile()
    {
        var (web, dbas) = (Web.Copy(), Dbas.Copy());
        (web.Actions, dbas.Actions) = (["Read", "Later"], ["Collect"]);
        var access = (await ResolveAsync(Resolver(web, dbas), Person("a@example.com", ("groups", "web"), ("groups", "dba"))))!;

        Assert.AreEqual("web_read", access.DatabaseUser);
        Assert.IsTrue(access.Has(InstanceAction.Read) && access.Has(InstanceAction.Collect));
        CollectionAssert.AreEqual(new[] { "Web", "DBAs" }, access.ActionProfiles.Select(p => p.Name).ToList());
        Assert.IsFalse((await ResolveAsync(Resolver(Web, Dbas), Person("a@example.com", ("groups", "web"))))!.Has(InstanceAction.Read), "They have to be given");
        Assert.IsTrue(InstanceAction.All.All((await ResolveAsync(Resolver(), Person("a@example.com", ("groups", "admins"))))!.Has));
    }

    [TestMethod]
    public async Task ClaimsFromTheProvider_CannotGiveAccess()
    {
        var person = Person("a@example.com", (ClaimTypes.Role, "dba"), ("Access", "DBAs"), ("DatabaseUser", "web_app"));

        var transformed = await Resolver(Dbas).TransformAsync(person);

        Assert.IsNull(AccessResolver.AccessOf(transformed));
        Assert.IsNull(AccessResolver.AccessOf(person), "Only an identity this app made has access");
    }

    [TestMethod]
    public async Task SignInWithoutOurTime_IsAlreadyOver()
    {
        var access = (await ResolveAsync(Resolver(Dbas), Person("a@example.com", ("groups", "dba"))))!;

        Assert.IsTrue(access.ExpiresUtc < DateTimeOffset.UtcNow);
    }

    [TestMethod]
    public void IncompleteProfiles_AreNotAccepted()
    {
        static bool Valid(params AccessProfile[] profiles) => AccessRules.Problems(profiles).Count == 0;

        Assert.IsTrue(Valid(Dbas, Payments, Web));
        Assert.IsTrue(Valid(), "Only administrators have access");
        Assert.IsFalse(Valid(Dbas, Dbas), "Same name");
        Assert.IsFalse(Valid(new AccessProfile { Name = "A", Members = [TestAccess.Group("a")], DatabaseUser = "u" }), "No instances has to be a mistake, not every instance");
        Assert.IsFalse(Valid(new AccessProfile { Name = "A", Members = [TestAccess.Group("a")], DatabaseUser = "u", AllInstances = true, Instances = ["SQL1"] }), "Could mean either");
        Assert.IsFalse(Valid(new AccessProfile { Name = "A", DatabaseUser = "u", AllInstances = true }), "Nobody it is for");
        Assert.IsFalse(Valid(new AccessProfile { Name = "A", Members = [TestAccess.Group("")], DatabaseUser = "u", AllInstances = true }));
        Assert.IsFalse(Valid(new AccessProfile { Name = "A", Members = [TestAccess.Group("a")], AllInstances = true }), "No database user");
        Assert.IsFalse(Valid(new AccessProfile { Name = "A", Members = [TestAccess.Group("a")], DatabaseUser = "DBO", AllInstances = true }));
        Assert.IsFalse(Valid(new AccessProfile { Name = "A", Members = [TestAccess.Group("a")], DatabaseUser = "webmessaging", AllInstances = true }), "Only for sending messages");
        Assert.IsTrue(Valid(new AccessProfile { Name = "A", Members = [TestAccess.Group("a")], DatabaseUser = "u", AllInstances = true, Actions = ["Later"] }), "From a newer version");
        Assert.IsFalse(Valid(new AccessProfile { Name = "A", Members = [TestAccess.Group("a")], DatabaseUser = "u", TagScopes = [[]] }));
        Assert.IsFalse(Valid(new AccessProfile { Name = "A", Members = [TestAccess.Group("a")], DatabaseUser = "u", TagScopes = [["Team"]] }));
    }

    [TestMethod]
    public void Settings_NeedAnAdministrator()
    {
        static bool Valid(AccessAdministrators administrators) => new AccessOptionsValidator().Validate(null, new AccessOptions { Administrators = administrators }).Succeeded;

        Assert.IsTrue(Valid(new AccessAdministrators { Groups = ["a"] }));
        Assert.IsTrue(Valid(new AccessAdministrators { Users = ["a"] }));
        Assert.IsFalse(Valid(new AccessAdministrators()), "Nobody could give anyone access");
        Assert.IsFalse(Valid(new AccessAdministrators { Groups = [" "] }));
        Assert.IsFalse(Valid(new AccessAdministrators { Groups = ["a"], DatabaseUser = "dbo" }));
    }

    [TestMethod]
    [DataRow("https://login.microsoftonline.com/common/v2.0", false)]
    [DataRow("https://login.microsoftonline.com/organizations/v2.0", false)]
    [DataRow("https://login.microsoftonline.us/Common/v2.0", false)]
    [DataRow("http://login.example.com", false)]
    [DataRow("https://sso.example.com/realms/common", true)]
    [DataRow("https://login.microsoftonline.com/7b1c4f7e-0000-0000-0000-000000000000/v2.0", true)]
    public void Authority_IsYourOwn(string authority, bool valid) =>
        Assert.AreEqual(valid, new SignInOptionsValidator().Validate(null, new SignInOptions { Mode = "OpenIdConnect", OpenIdConnect = { Authority = authority, ClientId = "id", UserNameClaim = "name" } }).Succeeded);

    /// <summary>Case only matters if it is asked for, and never with Windows</summary>
    [TestMethod]
    [DataRow("OpenIdConnect", false, true)]
    [DataRow("OpenIdConnect", true, false)]
    [DataRow("Windows", true, true)]
    public void Names_IgnoreCaseUnlessToldNotTo(string mode, bool caseSensitive, bool matches)
    {
        var signIn = new SignInOptions { Mode = mode, OpenIdConnect = { UserNameClaim = "name", GroupClaims = ["groups"], CaseSensitive = caseSensitive } };
        var groupClaim = mode == "Windows" ? ClaimTypes.Role : "groups";
        var person = DBADashWeb.Security.Person.From(new ClaimsPrincipal(new ClaimsIdentity([new Claim("name", "Dave@example.com"), new Claim(groupClaim, "DBAs")], "Test", "name", null)), signIn, TimeProvider.System)!;

        Assert.AreEqual(matches, person.Is(TestAccess.Group("dbas")));
        Assert.AreEqual(matches, person.Is(TestAccess.User("dave@example.com")));
        Assert.IsTrue(person.Is(TestAccess.Group("DBAs")) && person.Is(TestAccess.User("Dave@example.com")));
    }

    [TestMethod]
    [DataRow("", true)]
    [DataRow("groups", true)]
    [DataRow(" groups,  api://dbadash/read ", true)]
    [DataRow("gro\"ups", false)]
    [DataRow("groups\nother", false)]
    public void ExtraScopes_AreScopeNames(string scopes, bool valid) =>
        Assert.AreEqual(valid, new SignInOptionsValidator().Validate(null, new SignInOptions { Mode = "OpenIdConnect", OpenIdConnect = { Authority = "https://login.example.com", ClientId = "id", UserNameClaim = "name", ExtraScopes = scopes } }).Succeeded);

    [TestMethod]
    [DataRow("Kerberos", true, true)]
    [DataRow("NTLM", true, false)]
    [DataRow("Negotiate", true, false)]
    [DataRow("NTLM", false, true)]
    public async Task KerberosOnly_RefusesAnythingElse(string type, bool kerberosOnly, bool accepted)
    {
        var store = new TestAccess(new AccessProfile { Name = "Test", Members = [TestAccess.User(@"DOMAIN\someone")], DatabaseUser = "web", AllInstances = true });
        var resolver = TestAccess.Resolver(store, signIn: new SignInOptions { Mode = "Windows", KerberosOnly = kerberosOnly });

        var identity = (AccessIdentity)(await resolver.TransformAsync(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, @"DOMAIN\someone")], type)))).Identity!;

        Assert.AreEqual(accepted, identity.Access != null);
        Assert.AreEqual(!accepted, identity.IsNotKerberos);
    }

    [TestMethod]
    public void SignInMode_HasToBeChosen() => Assert.IsFalse(new SignInOptionsValidator().Validate(null, new SignInOptions()).Succeeded);

    // Instances 1 and 2 can be seen.  Database 10 is on instance 1 and database 30 is on instance 3.
    private static readonly InstanceScope Scope = InstanceScope.Only(
        [new ScopeInstance(1, "SQL1", "SQL1.example", "Payments", "Payments"), new ScopeInstance(2, "azure.server", "azure.server|DB1", "azure.server|DB1", "azure.server")]);

    private static readonly HashSet<string> OtherNames = new(StringComparer.OrdinalIgnoreCase) { "SQL3", "azure.server", "azure.server|DB2" };

    private static async Task<bool> AllowedAsync(InstanceScope scope, string procedure, params (string Name, object? Value)[] parameters)
    {
        try
        {
            await InstanceGuard.CheckAsync(scope, procedure, parameters.Select(p => new SqlParameter(p.Name, p.Value ?? DBNull.Value)),
                (kind, id) => Task.FromResult<int?>((kind, id) switch { ("DatabaseID", 10) or ("FileID", 100) => 1, ("DatabaseID", 30) or ("FileID", 300) => 3, _ => null }), () => Task.FromResult<ISet<string>>(OtherNames));
            return true;
        }
        catch (InstanceAccessException)
        {
            return false;
        }
    }

    private static DataTable Table(params int[] ids)
    {
        var table = new DataTable();
        table.Columns.Add("ID", typeof(int));
        foreach (var id in ids) table.Rows.Add(id);
        return table;
    }

    [TestMethod]
    public async Task Calls_ForInstancesThatCanBeSeen_AreAllowed()
    {
        Assert.IsTrue(await AllowedAsync(Scope, "dbo.P", ("@InstanceID", 1)));
        Assert.IsTrue(await AllowedAsync(Scope, "dbo.P", ("@InstanceIDs", Table(1, 2)), ("@Top", 5)));
        Assert.IsTrue(await AllowedAsync(Scope, "dbo.P", ("@InstanceIDs", "1, 2")));
        Assert.IsTrue(await AllowedAsync(Scope, "dbo.P", ("@InstanceID", 1), ("@DatabaseID", 10)));
        Assert.IsTrue(await AllowedAsync(Scope, "dbo.P", ("@InstanceID", 1), ("@DatabaseID", -1)));
        Assert.IsTrue(await AllowedAsync(Scope, "dbo.P", ("@DatabaseID", 10)));
        Assert.IsTrue(await AllowedAsync(Scope, "dbo.P", ("@InstanceDisplayName", "payments")));
        Assert.IsTrue(await AllowedAsync(Scope, "DBADash.User_Get", ("@UserName", "a")));
        Assert.IsTrue(await AllowedAsync(Scope, "dbo.P", ("@InstanceID", null), ("@InstanceIDs", Table(1, 2))), "The list is what it is limited by");
        Assert.IsTrue(await AllowedAsync(Scope, "dbo.P", ("@FileID", 100)));
        Assert.IsTrue(await AllowedAsync(Scope, "[dbo].[JobHistory_Get]", ("@InstanceID", 1), ("@JobID", Guid.NewGuid()), ("@instance_id", 3)), "SQL Server Agent's instance_id is a run of the job");
        Assert.IsTrue(await AllowedAsync(InstanceScope.All, "dbo.P"));
    }

    [TestMethod]
    public async Task Calls_ThatCouldReturnOtherInstances_AreRefused()
    {
        Assert.IsFalse(await AllowedAsync(Scope, "dbo.P"), "Not limited to any instance");
        Assert.IsFalse(await AllowedAsync(Scope, "dbo.P", ("@InstanceID", 3)));
        Assert.IsFalse(await AllowedAsync(Scope, "dbo.P", ("@InstanceID", null)), "Null is every instance");
        Assert.IsFalse(await AllowedAsync(Scope, "dbo.P", ("@InstanceIDs", Table())), "Empty is every instance");
        Assert.IsFalse(await AllowedAsync(Scope, "dbo.P", ("@InstanceID", null), ("@InstanceIDs", Table())));
        Assert.IsFalse(await AllowedAsync(Scope, "dbo.P", ("@InstanceID", null), ("@InstanceIDs", Table(1, 3))));
        Assert.IsFalse(await AllowedAsync(Scope, "dbo.DBOptionsDetail_Get", ("@InstanceGroupName", "azure.server")), "Doesn't say which of the server's databases");
        Assert.IsFalse(await AllowedAsync(Scope, "dbo.P", ("@InstanceIDs", "")));
        Assert.IsFalse(await AllowedAsync(Scope, "dbo.P", ("@InstanceIDs", Table(1, 3))), "One of them can't be seen");
        Assert.IsFalse(await AllowedAsync(Scope, "dbo.P", ("@InstanceIDs", "1,3")));
        Assert.IsFalse(await AllowedAsync(Scope, "dbo.P", ("@InstanceIDs", "1,x")));
        Assert.IsFalse(await AllowedAsync(Scope, "dbo.P", ("@InstanceID", 1), ("@BaselineInstanceID", 3)));
        Assert.IsFalse(await AllowedAsync(Scope, "dbo.P", ("@InstanceID", 1), ("@DatabaseID", 30)), "A database on another instance");
        Assert.IsFalse(await AllowedAsync(Scope, "dbo.P", ("@InstanceID", 1), ("@DatabaseID", 99)), "No such database");
        Assert.IsFalse(await AllowedAsync(Scope, "dbo.P", ("@DatabaseID", -1)));
        Assert.IsFalse(await AllowedAsync(Scope, "dbo.P", ("@InstanceID", 1), ("@JobID", Guid.NewGuid())), "Could be a job on any instance");
        Assert.IsFalse(await AllowedAsync(Scope, "dbo.P", ("@InstanceID", 1), ("@object_id", 5)));
        Assert.IsFalse(await AllowedAsync(Scope, "dbo.P", ("@FileID", 300)));
        Assert.IsFalse(await AllowedAsync(Scope, "dbo.P", ("@FileID", 10)), "An ID of a database, not a file");
        Assert.IsFalse(await AllowedAsync(Scope, "dbo.P", ("@InstanceID", 1), ("@instance_id", 1)), "Only known to be a run of a job in the procedures that were checked");
        Assert.IsFalse(await AllowedAsync(Scope, "dbo.JobHistory_Get", ("@JobID", Guid.NewGuid())), "Doesn't say which instance");
        Assert.IsFalse(await AllowedAsync(Scope, "dbo.P", ("@Instance", "SQL3")));
        Assert.IsFalse(await AllowedAsync(Scope, "dbo.P", ("@Instance", "%")));
        Assert.IsFalse(await AllowedAsync(Scope, "dbo.P", ("@InstanceGroupName", "azure.server")), "Has databases that can't be seen");
        Assert.IsFalse(await AllowedAsync(InstanceScope.Only([]), "dbo.P", ("@InstanceID", 1)));
    }

    [TestMethod]
    public void TagThatDoesNotExist_MatchesNothing()
    {
        (int, string, string)[] tags = [(1, "Team", "Team:Web"), (2, "Team", "Team:Payments"), (3, "Env", "Env:Prod")];

        CollectionAssert.AreEquivalent(new[] { 1, 3 }, InstanceScopes.TagIDs(["team:web", "Env:Prod"], tags));
        CollectionAssert.AreEquivalent(new[] { 1 }, InstanceScopes.TagIDs(["Team:Web", "Team:Gone"], tags), "One of the alternatives is enough");
        Assert.IsNull(InstanceScopes.TagIDs(["Team:Web", "Region:EU"], tags), "Leaving it out would match every region");
        Assert.IsNull(InstanceScopes.TagIDs(["Team:Gone"], tags), "No tags would be every instance");
    }
}
