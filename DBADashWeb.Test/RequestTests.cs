using Microsoft.AspNetCore.Builder;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net;

namespace DBADashWeb.Test;

/// <summary>What the app answers over HTTP.  No repository is needed: pages only read it once they are open.</summary>
[TestClass]
public class RequestTests
{
    private static WebApplication app = null!;
    private static HttpClient client = null!;

    [ClassInitialize]
    public static async Task ClassInitialize(TestContext _)
    {
        var access = new Dictionary<string, string?>
        {
            ["Access:Profiles:0:Name"] = "DBAs",
            ["Access:Profiles:0:Groups:0"] = "dba",
            ["Access:Profiles:0:DatabaseUser"] = "web",
            ["Access:Profiles:0:AllInstances"] = "true"
        };
        app = TestHost.Build("Server=127.0.0.1,1;Database=None;Connect Timeout=1", 0, access);
        await app.StartAsync();
        client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(app.Urls.Single()) };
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

    [TestMethod]
    public async Task WithoutHttps_OnlyThisComputerIsAnswered()
    {
        var response = await SendAsync("/", "someone", "dba", host: "dbadash.example");

        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "HTTPS");
    }

    [TestMethod]
    public async Task SignedOutPage_NeedsNoSignIn() => Assert.AreEqual(HttpStatusCode.OK, (await SendAsync("/signed-out")).StatusCode);

    [TestMethod]
    public void WindowsSignInBehindAProxy_IsRefused() =>
        Assert.Throws<InvalidOperationException>(() => WebHost.Build(["--Authentication:Mode=Windows", "--ReverseProxy:KnownProxies:0=10.0.0.1"]));
}
