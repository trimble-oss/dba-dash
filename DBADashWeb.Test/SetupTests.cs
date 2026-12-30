using DBADash;
using DBADashWeb.Security;
using DBADashWeb.Setup;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text.Json.Nodes;

namespace DBADashWeb.Test;

/// <summary>Setup, apart from what it does to the computer and the repository</summary>
[TestClass]
public class SetupTests
{
    private string folder = null!;

    [TestInitialize]
    public void Initialize() => folder = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "Setup" + Guid.NewGuid().ToString("N"))).FullName;

    [TestCleanup]
    public void Cleanup() => Directory.Delete(folder, true);

    private string SettingsPath => Path.Combine(folder, SettingsFile.Name);

    private static SetupAnswers Answers() => new()
    {
        Server = "REPOSITORY1",
        Address = "https://dbadash.example.com",
        Administrators = [new AccessMember("S-1-5-21-1", @"DOMAIN\DBA Team", true), new AccessMember("S-1-5-21-2", @"DOMAIN\someone", false)]
    };

    private static async Task<(bool IsRunning, List<SetupStep> Steps)> RunAsync(TestServer server, SetupAnswers answers)
    {
        var steps = new Dictionary<string, SetupStep>();
        var running = await new SetupRun(server, NullLogger<SetupRun>.Instance).RunAsync(answers, null, s => steps[s.Name] = s);
        return (running, steps.Values.ToList());
    }

    [TestMethod]
    public void Settings_AreOnesTheAppStartsWith()
    {
        SettingsFile.Save(folder, Answers(), _ => { });

        var settings = SetupHost.ReadSettings(folder);

        Assert.AreEqual("https://dbadash.example.com", settings["Address"]);
        var administrators = settings.GetSection(AccessOptions.Section).Get<AccessOptions>()!;
        Assert.IsTrue(new AccessOptionsValidator().Validate(null, administrators).Succeeded);
        CollectionAssert.AreEqual(new[] { @"DOMAIN\DBA Team" }, administrators.Administrators.Groups);
        CollectionAssert.AreEqual(new[] { @"DOMAIN\someone" }, administrators.Administrators.Users);
        Assert.IsTrue(new SqlConnectionStringBuilder(settings.GetConnectionString("Repository")).IntegratedSecurity);
        var again = SetupAnswers.From(settings);
        Assert.AreEqual("REPOSITORY1", again.Server);
        Assert.HasCount(2, again.Administrators);
    }

    [TestMethod]
    public void OtherSettings_AreLeftAlone()
    {
        File.WriteAllText(SettingsPath, """
            { // A comment
              "address": "https://old",
              "Hsts": true,
              "ConnectionStrings": { "Repository": "Server=OLD;Database=DBADashDB;Integrated Security=true;MultiSubnetFailover=true" },
              "Access": { "AllowChanges": false, "Administrators": { "Groups": [ "OLD" ], "DatabaseUser": "Mine" } },
            }
            """);
        var answers = SetupAnswers.From(SetupHost.ReadSettings(folder));
        answers.Server = "NEW";
        answers.Address = "https://new";
        answers.Administrators = [new AccessMember("x", "NEW", true)];

        SettingsFile.Save(folder, answers, _ => { });

        var settings = SetupHost.ReadSettings(folder);
        Assert.AreEqual("https://new", settings["Address"]);
        Assert.AreEqual("true", settings["Hsts"], ignoreCase: true);
        Assert.AreEqual("false", settings["Access:AllowChanges"], ignoreCase: true);
        Assert.AreEqual("Mine", settings["Access:Administrators:DatabaseUser"]);
        Assert.AreEqual("NEW", settings["Access:Administrators:Groups:0"]);
        Assert.IsNull(settings["Access:Administrators:Groups:1"]);
        var connection = new SqlConnectionStringBuilder(settings.GetConnectionString("Repository"));
        Assert.AreEqual("NEW", connection.DataSource);
        Assert.IsTrue(connection.MultiSubnetFailover);
        StringAssert.Contains(File.ReadAllText(Path.Combine(folder, SettingsFile.BackupName)), "A comment");
    }

    [TestMethod]
    public void Secrets_AreEncryptedAndKept()
    {
        var answers = Answers();
        (answers.IsSqlLogin, answers.SqlUser, answers.SqlPassword) = (true, "web", "made up; for 'this' test");
        (answers.IsWindows, answers.Authority, answers.ClientId, answers.ClientSecret) = (false, "https://signin.example.com", "id", "made up secret");
        answers.ExtraScopes = " groups ";
        SettingsFile.Save(folder, answers, _ => { });
        Assert.IsFalse(File.ReadAllText(SettingsPath).Contains("made up"));

        var again = SetupAnswers.From(SetupHost.ReadSettings(folder));
        Assert.IsTrue(again.HasPassword && again.HasClientSecret);
        Assert.AreEqual("", again.SqlPassword + again.ClientSecret, "Not for the page to have");
        Assert.IsNull(again.RepositoryProblem());
        Assert.AreEqual("groups", again.ExtraScopes);
        SettingsFile.Save(folder, again, _ => { });

        var settings = SetupHost.ReadSettings(folder);
        Assert.AreEqual("made up; for 'this' test", new SqlConnectionStringBuilder(settings.GetConnectionString("Repository")).Password);
        Assert.AreEqual("made up secret", settings["Authentication:OpenIdConnect:ClientSecret"]);
        CollectionAssert.AreEqual(new[] { "S-1-5-21-1" }, settings.GetSection("Access:Administrators:Groups").Get<string[]>(), "The value in the sign-in rather than the name to show");

        again.SqlUser = "other";
        Assert.IsNotNull(again.RepositoryProblem(), "The password was for another login");
        again.IsSqlLogin = false;
        Assert.IsFalse(again.ConnectionString().Contains("Password", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public void SettingsThatCannotBeRead_AreNotReplaced()
    {
        File.WriteAllText(SettingsPath, "{ \"Address\": ");

        Assert.Throws<InvalidOperationException>(() => SettingsFile.Save(folder, Answers(), _ => { }));

        Assert.AreEqual("{ \"Address\": ", File.ReadAllText(SettingsPath));
    }

    [TestMethod]
    public async Task Steps_AreDoneInOrder()
    {
        var server = new TestServer(folder);

        var (running, steps) = await RunAsync(server, Answers());

        Assert.IsTrue(running);
        // The settings are protected before there is anything in them
        CollectionAssert.AreEqual(new[] { $"service {SetupAnswers.OwnAccount}", "folders", $"protect {SettingsFile.Name}.new False", "firewall 443", "start" }, server.Done);
        var access = steps.Single(s => s.Sql != null);
        Assert.AreEqual(StepResult.Warning, access.Result, "Whoever ran setup couldn't connect");
        StringAssert.Contains(access.Sql, @"CREATE LOGIN [DOMAIN\WEB1$] FROM WINDOWS", "The service is the computer's account to another server");
        Assert.IsTrue(steps.All(s => s.Result != StepResult.Working));
    }

    [TestMethod]
    public async Task AStepThatFails_StopsSetup()
    {
        var server = new TestServer(folder) { Fails = "folders" };

        var (running, steps) = await RunAsync(server, Answers());

        Assert.IsFalse(running);
        Assert.AreEqual(StepResult.Failed, steps.Last().Result);
        Assert.IsFalse(File.Exists(SettingsPath));

        (running, steps) = await RunAsync(new TestServer(folder) { Problem = "Address is wrong" }, Answers());
        Assert.IsFalse(running);
        Assert.AreEqual("Address is wrong", steps.Last().Detail);
    }

    [TestMethod]
    public async Task LocalAddress_LeavesTheFirewallAlone()
    {
        var server = new TestServer(folder);
        var answers = Answers();
        answers.Address = Hosting.DefaultAddress;

        await RunAsync(server, answers);

        Assert.IsFalse(server.Done.Any(d => d.StartsWith("firewall")));
    }

    [TestMethod]
    [DataRow("SERVER2", null, @"DOMAIN\WEB1$")]
    [DataRow(".", null, SetupAnswers.OwnAccount)]
    [DataRow(@"tcp:localhost\SQL1,1433", null, SetupAnswers.OwnAccount)]
    [DataRow("ALIAS", "this", SetupAnswers.OwnAccount)]
    [DataRow("localhost", "SERVER2", @"DOMAIN\WEB1$")]
    public void ServicesLogin_DependsOnWhereSqlServerIs(string dataSource, string? machineName, string login)
    {
        if (machineName == "this") machineName = Environment.MachineName;

        Assert.AreEqual(login, SetupRepository.LoginFor(SetupAnswers.OwnAccount, SetupRepository.IsThisComputer(dataSource, machineName), @"DOMAIN\WEB1$"));
        Assert.AreEqual(@"DOMAIN\gmsa$", SetupRepository.LoginFor(@"DOMAIN\gmsa$", SetupRepository.IsThisComputer(dataSource, machineName), @"DOMAIN\WEB1$"));
    }

    [TestMethod]
    public void NamesInSql_CannotEndTheirQuotes()
    {
        var sql = SetupRepository.GrantToWindowsLogin("My]DB", @"D'OH\O'Brien]");

        StringAssert.Contains(sql, "USE [My]]DB];");
        StringAssert.Contains(sql, @"CREATE LOGIN [D'OH\O'Brien]]] FROM WINDOWS");
        StringAssert.Contains(sql, @"SUSER_ID(N'D''OH\O''Brien]')");
    }

    [TestMethod]
    public async Task OnlyTheBrowserWithTheCode_CanUseSetup()
    {
        var code = SetupHost.NewCode();
        await using var app = SetupHost.Build(code, new TestServer(folder), 0);
        await app.StartAsync();
        var url = app.Urls.Single();
        StringAssert.StartsWith(url, "http://127.0.0.1:");
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        async Task<HttpResponseMessage> GetAsync(string path, string? cookie = null, string? host = null, string? origin = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url + path);
            if (cookie != null) request.Headers.Add("Cookie", cookie);
            if (origin != null) request.Headers.Add("Origin", origin);
            request.Headers.Host = host;
            return await client.SendAsync(request);
        }

        foreach (var path in new[] { "/", "/access", "/_blazor/negotiate", "/_framework/blazor.web.js", "/start/", "/start/" + SetupHost.NewCode() })
        {
            Assert.AreEqual(HttpStatusCode.Forbidden, (await GetAsync(path)).StatusCode, path);
        }
        Assert.AreEqual(HttpStatusCode.Forbidden, (await GetAsync("/start/" + code, host: "setup.example.com")).StatusCode, "Another name for this computer");

        var first = await GetAsync("/start/" + code);
        Assert.AreEqual(HttpStatusCode.Redirect, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await GetAsync("/start/" + code)).StatusCode, "It works once");
        var set = first.Headers.GetValues("Set-Cookie").Single();
        StringAssert.Contains(set, "httponly", StringComparison.OrdinalIgnoreCase);
        StringAssert.Contains(set, "samesite=strict", StringComparison.OrdinalIgnoreCase);
        var cookie = set.Split(';')[0];

        var page = await GetAsync("/", cookie);
        Assert.AreEqual(HttpStatusCode.OK, page.StatusCode);
        StringAssert.Contains(await page.Content.ReadAsStringAsync(), "DBA Dash Web setup");
        StringAssert.Contains(page.Headers.GetValues("Content-Security-Policy").Single(), "script-src 'self'");
        // The page is blank without these.  The tests run from a build and not in the Development environment, as setup can be.
        foreach (var file in new[] { "/app.css", "/_framework/blazor.web.js" })
        {
            var response = await GetAsync(file, cookie);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, file);
            Assert.AreNotEqual(0, (await response.Content.ReadAsByteArrayAsync()).Length, file);
        }
        Assert.AreEqual(HttpStatusCode.Forbidden, (await GetAsync("/", cookie, host: "setup.example.com")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await GetAsync("/", cookie, origin: "https://other.example.com")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await GetAsync("/", SetupHost.Cookie + "=" + SetupHost.NewCode())).StatusCode);
    }

    [TestMethod]
    public async Task CookieFromTheLastSetup_IsRemoved()
    {
        var code = SetupHost.NewCode();
        await using var app = SetupHost.Build(code, new TestServer(folder), 0);
        await app.StartAsync();
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        var request = new HttpRequestMessage(HttpMethod.Get, $"{app.Urls.Single()}/start/{code}");
        request.Headers.Add("Cookie", SetupHost.Cookie + "-Antiforgery=old");
        var cookies = (await client.SendAsync(request)).Headers.GetValues("Set-Cookie").ToList();
        Assert.IsTrue(cookies.Any(c => c.StartsWith(SetupHost.Cookie + "-Antiforgery=;")), string.Join('\n', cookies));
    }

    [TestMethod]
    public void Build_CannotBeSetUp()
    {
        Assert.IsNull(new SetupState(Answers(), new TestServer(folder)).SetUpProblem());
        File.WriteAllText(Path.Combine(folder, "DBADashWeb.staticwebassets.runtime.json"), "{}");
        StringAssert.Contains(new SetupState(Answers(), new TestServer(folder)).SetUpProblem(), "Publish-Web.ps1");
    }

    [TestMethod]
    public void Administrators_StartWithWhoeverRunsSetup()
    {
        var server = new TestServer(folder);
        var state = new SetupState(new SetupAnswers(), server);
        var people = state.Answers.Administrators;
        state.SuggestAdministrator();
        Assert.AreEqual((server.UserName, false), (people.Single().Name, people.Single().IsGroup));

        people.Clear();
        state.SuggestAdministrator();
        Assert.AreEqual(0, people.Count, "They were removed, so aren't added again");

        state.SetMode(false);
        state.SuggestAdministrator();
        Assert.AreEqual(0, people.Count, "The name they use with OpenID Connect isn't known");
        state.SetMode(true);
        state.SuggestAdministrator();
        Assert.AreEqual(1, people.Count);

        var existing = new SetupAnswers { Administrators = [new AccessMember(@"DOMAIN\DBA", @"DOMAIN\DBA", true)] };
        new SetupState(existing, server).SuggestAdministrator();
        Assert.AreEqual(@"DOMAIN\DBA", existing.Administrators.Single().Name, "The settings have administrators");
    }

    [TestMethod]
    public void Address_IsSuggestedFromTheComputer()
    {
        var server = new TestServer(folder);
        Assert.IsFalse(new SetupState(new SetupAnswers(), server).Answers.Address.EndsWith(":5443"));
        server.PortsInUse.Add(443);
        StringAssert.EndsWith(new SetupState(new SetupAnswers(), server).Answers.Address, ":5443");
        Assert.AreEqual("https://dbadash.example.com", new SetupState(Answers(), server).Answers.Address, "Setup has been run before");
    }

    [TestMethod]
    [SupportedOSPlatform("windows")]
    public void PrivateKey_IsGivenToTheService()
    {
        // A key of the account running the tests, rather than of the computer
        using var key = CngKey.Create(CngAlgorithm.Rsa, "DBADashWebTest" + Guid.NewGuid().ToString("N"));
        try
        {
            using var rsa = new RSACng(key);
            using var certificate = new CertificateRequest("CN=Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.Now, DateTimeOffset.Now.AddDays(1));
            var keys = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Crypto\Keys");
            var service = new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null);

            Assert.IsFalse(SetupServer.AllowPrivateKey(certificate, service, [folder]), "Not in a file there");
            Assert.IsTrue(SetupServer.AllowPrivateKey(certificate, service, [folder, keys]));

            var rules = new FileInfo(Path.Combine(keys, key.UniqueName!)).GetAccessControl().GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>();
            Assert.AreEqual(FileSystemRights.Read, rules.Single(r => r.IdentityReference == service).FileSystemRights & ~FileSystemRights.Synchronize);
        }
        finally
        {
            key.Delete();
        }
    }

    [TestMethod]
    public async Task ProgramFiles_AreProtectedBeforeAnythingElse()
    {
        var server = new TestServer(folder) { Changers = { "Everyone" }, ReplaceableFolder = new ReplaceableFolder(@"C:\Tools", ["Everyone"]) };

        var (running, steps) = await RunAsync(server, Answers());

        Assert.IsTrue(running);
        Assert.AreEqual("protect folder", server.Done[0]);
        StringAssert.Contains(steps[0].Detail!, "Everyone");
        StringAssert.Contains(steps.Single(s => s.Result == StepResult.Warning && s.Sql == null).Detail!, @"C:\Tools", "It can't put this right");

        server = new TestServer(folder) { Changers = { "Everyone" }, Fails = "protect folder" };
        (running, _) = await RunAsync(server, Answers());
        Assert.IsFalse(running);
        Assert.HasCount(0, server.Done, "No service runs from a folder that anyone can change");
    }

    [TestMethod]
    [SupportedOSPlatform("windows")]
    public void ProtectedFolder_CanOnlyBeRead()
    {
        var me = WindowsIdentity.GetCurrent().User!;
        var program = Directory.CreateDirectory(Path.Combine(folder, "Tools", "Program"));
        static FileSystemAccessRule Rule(SecurityIdentifier who, FileSystemRights rights) => new(who, rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(Rule(me, FileSystemRights.FullControl));
        security.AddAccessRule(Rule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), FileSystemRights.Modify));
        program.Parent!.SetAccessControl(security);
        var file = new FileInfo(Path.Combine(program.CreateSubdirectory("wwwroot").FullName, "app.js"));
        File.WriteAllText(file.FullName, string.Empty);
        // One of the file's own, which stopping the folder's from being inherited doesn't change
        var own = file.GetAccessControl();
        own.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
        file.SetAccessControl(own);
        Assert.HasCount(1, FolderRights.WritableBy(program.FullName));

        FolderRights.Protect(program.FullName, me);

        Assert.IsEmpty(FolderRights.WritableBy(program.FullName));
        var rules = new FileInfo(file.FullName).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
        CollectionAssert.AreEquivalent(new[] { me.Value, new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null).Value }, rules.Select(r => r.IdentityReference.Value).ToList());
        Assert.AreEqual(FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize, rules.Single(r => r.IdentityReference.Value != me.Value).FileSystemRights);
        Assert.AreEqual(program.Parent!.FullName, FolderRights.Replaceable(program.FullName)!.Folder, "The folder it is in could still be renamed");
    }

    [TestMethod]
    [SupportedOSPlatform("windows")]
    public void ProgramFilesFolder_IsNotChangedByEverydayUsers()
    {
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        Assert.IsEmpty(FolderRights.WritableBy(programs));
        Assert.IsNull(FolderRights.Replaceable(programs));
        Assert.Throws<InvalidOperationException>(() => FolderRights.Protect(@"C:\", new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)));
    }

    [TestMethod]
    [SupportedOSPlatform("windows")]
    public void WritableFolder_IsFound()
    {
        var directory = new DirectoryInfo(folder);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        void Allow(WellKnownSidType who, FileSystemRights rights) => security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(who, null), rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        Allow(WellKnownSidType.BuiltinUsersSid, FileSystemRights.ReadAndExecute);
        directory.SetAccessControl(security);
        Assert.IsEmpty(FolderRights.WritableBy(folder));

        Allow(WellKnownSidType.AuthenticatedUserSid, FileSystemRights.Modify);
        directory.SetAccessControl(security);
        Assert.HasCount(1, FolderRights.WritableBy(folder));
    }

    [TestMethod]
    [SupportedOSPlatform("windows")]
    public async Task Checks_SayWhatIsMissing()
    {
        var results = await SetupChecks.CheckAsync(SetupHost.ReadSettings(folder), new TestServer(folder));

        foreach (var name in new[] { "Windows service", "Settings", "Repository" }) Assert.AreEqual(StepResult.Failed, results.Single(r => r.Name == name).Result, name);
        StringAssert.Contains(results[0].Detail, "--setup");
    }

    [TestMethod]
    [SupportedOSPlatform("windows")]
    public async Task RunningApp_IsNoticed()
    {
        await using var app = TestHost.Build("Server=127.0.0.1,1;Database=None;Connect Timeout=1", 0, new TestAccess());
        await app.StartAsync();
        Assert.IsTrue(await SetupServer.AnswersAsync(new Uri(app.Urls.Single()).Port, default));

        using var other = new TcpListener(IPAddress.Loopback, 0);
        other.Start();
        var port = ((IPEndPoint)other.LocalEndpoint).Port;
        other.Stop();
        Assert.IsFalse(await SetupServer.AnswersAsync(port, default));
    }

    [TestMethod]
    [SupportedOSPlatform("windows")]
    public void WhyTheAppStopped_IsReadFromItsLog()
    {
        Assert.IsNull(SetupServer.LastError(folder));
        File.WriteAllLines(Path.Combine(folder, "DBADashWeb-log-2026122913.json"),
        [
            new JsonObject { ["@t"] = DateTime.UtcNow.AddHours(-1).ToString("O"), ["@m"] = "DBADashWeb terminated unexpectedly", ["@l"] = "Fatal", ["@x"] = "System.InvalidOperationException: Put right since" }.ToJsonString(),
            new JsonObject { ["@t"] = DateTime.UtcNow.ToString("O"), ["@m"] = "Starting" }.ToJsonString()
        ]);
        Assert.IsNull(SetupServer.LastError(folder), "The log has the whole day in it");
        File.AppendAllLines(Path.Combine(folder, "DBADashWeb-log-2026122913.json"),
        [
            new JsonObject { ["@t"] = DateTime.UtcNow.ToString("O"), ["@m"] = "DBADashWeb terminated unexpectedly", ["@l"] = "Fatal", ["@x"] = "System.InvalidOperationException: Address should be: what people open\r\n   at Hosting" }.ToJsonString()
        ]);

        Assert.AreEqual("Address should be: what people open", SetupServer.LastError(folder));
    }
}
