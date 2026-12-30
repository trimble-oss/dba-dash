using DBADashWeb.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net;

namespace DBADashWeb.Test;

/// <summary>What the app answers over HTTP.  No repository is needed: pages only read it once they are open.</summary>
[TestClass]
public class RequestTests
{
    private const string Repository = "Server=127.0.0.1,1;Database=None;Connect Timeout=1";
    private static readonly TestAccess Access = new(new AccessProfile { Name = "DBAs", Members = [TestAccess.Group("dba")], DatabaseUser = "web", AllInstances = true });
    private static WebApplication app = null!;
    private static HttpClient client = null!;

    [ClassInitialize]
    public static async Task ClassInitialize(TestContext _)
    {
        app = TestHost.Build(Repository, 0, Access);
        await app.StartAsync();
        client = new HttpClient(TestHost.Handler()) { BaseAddress = new Uri(app.Urls.Single()) };
    }

    [ClassCleanup]
    public static async Task ClassCleanup()
    {
        client.Dispose();
        await app.DisposeAsync();
    }

    private static async Task<HttpResponseMessage> SendAsync(string path, string? user = null, string? group = null, string? origin = null, string? host = null, HttpMethod? method = null)
    {
        var request = new HttpRequestMessage(method ?? HttpMethod.Get, path);
        if (user != null) request.Headers.Add(TestHost.UserHeader, user);
        if (group != null) request.Headers.Add(TestHost.GroupHeader, group);
        if (origin != null) request.Headers.Add("Origin", origin);
        if (host != null) request.Headers.Host = host;
        return await client.SendAsync(request);
    }

    [TestMethod]
    [DataRow("/", "GET")]
    [DataRow("/?node=i1", "GET")]
    [DataRow("/not-found", "GET")]
    [DataRow("/_blazor/negotiate?negotiateVersion=1", "POST")]
    [DataRow("/_blazor", "GET")]
    [DataRow("/signout", "POST")]
    public async Task EverythingNeedsASignIn(string path, string method)
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SendAsync(path, method: new HttpMethod(method))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await SendAsync(path, "someone", "other", method: new HttpMethod(method))).StatusCode, "Signed in, but in no access profile");
    }

    [TestMethod]
    public async Task SomeoneWithAccess_GetsThePage()
    {
        var response = await SendAsync("/", "someone", "dba");
        var html = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, html);
        StringAssert.Contains(html, "blazor.web");
        StringAssert.Contains(response.Headers.CacheControl!.ToString(), "no-store");
        var policy = response.Headers.GetValues("Content-Security-Policy").Single();
        StringAssert.Contains(policy, "frame-ancestors 'none'");
        Assert.IsFalse(policy.Contains("unsafe"), policy);
    }

    [TestMethod]
    public async Task NoAccessPage_EncodesTheName()
    {
        var html = await (await SendAsync("/", "<script>alert(1)</script>")).Content.ReadAsStringAsync();

        StringAssert.Contains(html, "&lt;script&gt;");
        Assert.IsFalse(html.Contains("<script>"), html);
    }

    [TestMethod]
    public async Task OtherSites_AreRefused()
    {
        var here = client.BaseAddress!.GetLeftPart(UriPartial.Authority);

        Assert.AreEqual(HttpStatusCode.OK, (await SendAsync("/", "someone", "dba", here)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await SendAsync("/", "someone", "dba", "https://evil.example")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await SendAsync("/", "someone", "dba", "null")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await SendAsync("/_blazor", "someone", "dba", here + "1")).StatusCode, "Another port");
    }

    /// <summary>Browsers send an Origin of null for a form on a page with no-referrer, so signing out was refused</summary>
    [TestMethod]
    public async Task Forms_CanSayWhichSiteTheyAreFrom() =>
        Assert.AreEqual("same-origin", (await SendAsync("/", "someone", "dba")).Headers.GetValues("Referrer-Policy").Single());

    [TestMethod]
    public async Task SignOutWithoutAToken_IsRefused() =>
        Assert.AreEqual(HttpStatusCode.BadRequest, (await SendAsync("/signout", "someone", "dba", method: HttpMethod.Post)).StatusCode);

    /// <summary>HTTP is only for a reverse proxy that says the person's own connection to it is HTTPS</summary>
    [TestMethod]
    [DataRow("127.0.0.1", "https", HttpStatusCode.OK)]
    [DataRow("127.0.0.1", "http", HttpStatusCode.Forbidden)]
    [DataRow("127.0.0.1", null, HttpStatusCode.Forbidden)]
    [DataRow("10.0.0.1", "https", HttpStatusCode.Forbidden)]
    [DataRow(null, "https", HttpStatusCode.Forbidden)]
    public async Task Http_IsRefusedExceptFromAProxy(string? proxy, string? forwardedProto, HttpStatusCode expected)
    {
        var settings = new Dictionary<string, string?> { ["Kestrel:Endpoints:Http:Url"] = "http://127.0.0.1:0" };
        if (proxy != null) settings["ReverseProxy:KnownProxies:0"] = proxy;
        await using var http = TestHost.Build(Repository, 0, Access, settings: settings);
        await http.StartAsync();
        var request = new HttpRequestMessage(HttpMethod.Get, http.Urls.Single());
        request.Headers.Add(TestHost.UserHeader, "someone");
        request.Headers.Add(TestHost.GroupHeader, "dba");
        if (forwardedProto != null) request.Headers.Add("X-Forwarded-Proto", forwardedProto);

        var response = await client.SendAsync(request);

        Assert.AreEqual(expected, response.StatusCode);
        if (expected == HttpStatusCode.Forbidden) StringAssert.Contains(await response.Content.ReadAsStringAsync(), "HTTPS");
    }

    /// <summary>Administrators don't depend on the profiles, so they can put them right</summary>
    [TestMethod]
    public async Task WhenAccessCannotBeRead_PeopleAreToldToTryLater()
    {
        await using var down = TestHost.Build(Repository, 0, new TestAccess { Error = new InvalidOperationException("Secret") });
        await down.StartAsync();
        async Task<HttpResponseMessage> OpenAsync(string group)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, down.Urls.Single());
            request.Headers.Add(TestHost.UserHeader, "someone");
            request.Headers.Add(TestHost.GroupHeader, group);
            return await client.SendAsync(request);
        }

        var response = await OpenAsync("dba");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("Secret"));
        Assert.AreEqual(HttpStatusCode.OK, (await OpenAsync("admins")).StatusCode);
    }

    /// <summary>Signs in as whoever runs the tests.  Windows uses NTLM for that, as it is on the same computer</summary>
    [TestMethod]
    [DataRow(false, HttpStatusCode.OK)]
    [DataRow(true, HttpStatusCode.Forbidden)]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task WindowsSignIn_CanRefuseNtlm(bool kerberosOnly, HttpStatusCode expected)
    {
        var log = new LogLines();
        await using var windows = TestHost.BuildWindows(Repository, System.Security.Principal.WindowsIdentity.GetCurrent().Name, kerberosOnly, log);
        await windows.StartAsync();
        using var handler = TestHost.Handler();
        handler.UseDefaultCredentials = true;
        using var browser = new HttpClient(handler) { BaseAddress = new Uri(windows.Urls.Single()) };

        var response = await browser.GetAsync("/");

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(kerberosOnly, (await response.Content.ReadAsStringAsync()).Contains("NTLM"));
        var line = log.Lines.Single(l => l.Contains(kerberosOnly ? "was refused from" : "opened DBA Dash from"));
        StringAssert.Contains(line, "127.0.0.1");
        StringAssert.Contains(line, Environment.UserName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>It would apply to every other site on the server</summary>
    [TestMethod]
    public async Task Hsts_IsNotSentUnlessAskedFor() =>
        Assert.IsFalse((await SendAsync("/", "someone", "dba", host: "dbadash.example")).Headers.Contains("Strict-Transport-Security"));

    [TestMethod]
    public async Task SignedOutPage_NeedsNoSignIn() => Assert.AreEqual(HttpStatusCode.OK, (await SendAsync("/signed-out")).StatusCode);

    [TestMethod]
    public void WindowsSignInBehindAProxy_IsRefused() =>
        Assert.Throws<InvalidOperationException>(() => WebHost.Build(["--Authentication:Mode=Windows", "--ReverseProxy:KnownProxies:0=10.0.0.1"]));
}
