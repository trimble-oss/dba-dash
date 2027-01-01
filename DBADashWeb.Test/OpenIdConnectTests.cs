using DBADashWeb.Data;
using DBADashWeb.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DBADashWeb.Test;

/// <summary>Signing in with OpenID Connect from start to finish, with the identity provider's side of it here.</summary>
[TestClass]
public class OpenIdConnectTests
{
    private const string Authority = "https://signin.invalid";
    private static readonly RsaSecurityKey Key = new(RSA.Create(2048)) { KeyId = "key" };
    private static readonly Provider provider = new();
    private static readonly AccessProfile Dbas = new() { Name = "DBAs", Members = [TestAccess.Group("dba")], DatabaseUser = "web", AllInstances = true };
    private static readonly TestAccess access = new(Dbas);
    private static WebApplication app = null!;
    private static HttpClient client = null!;

    /// <summary>Answers the app's own requests to the identity provider</summary>
    private sealed class Provider : HttpMessageHandler
    {
        public Func<string> Token { get; set; } = () => string.Empty;
        public Dictionary<string, string>? TokenRequest { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            object answer;
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/.well-known/openid-configuration":
                    answer = new { issuer = Authority, authorization_endpoint = Authority + "/authorize", token_endpoint = Authority + "/token", jwks_uri = Authority + "/keys" };
                    break;
                case "/keys":
                    var key = JsonWebKeyConverter.ConvertFromRSASecurityKey(new RsaSecurityKey(Key.Rsa.ExportParameters(false)) { KeyId = Key.KeyId });
                    answer = new { keys = new[] { new { kty = key.Kty, kid = key.Kid, n = key.N, e = key.E, use = "sig" } } };
                    break;
                case "/token":
                    TokenRequest = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(token)).ToDictionary(p => p.Key, p => p.Value.ToString());
                    answer = new { id_token = Token(), access_token = "access", token_type = "Bearer" };
                    break;
                default:
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(answer), Encoding.UTF8, "application/json") };
        }
    }

    [ClassInitialize]
    public static async Task ClassInitialize(TestContext _)
    {
        app = TestHost.Build("Server=127.0.0.1,1;Database=None;Connect Timeout=1", 0, access, provider);
        await app.StartAsync();
        client = new HttpClient(TestHost.Handler()) { BaseAddress = new Uri(app.Urls.Single()) };
    }

    [ClassCleanup]
    public static async Task ClassCleanup()
    {
        client.Dispose();
        await app.DisposeAsync();
    }

    private static Dictionary<string, object> Claims(string nonce, params string[] groups) => new()
        { ["sub"] = "1", ["preferred_username"] = "a@example.com", ["nonce"] = nonce, ["groups"] = groups, ["other"] = new string('x', 500) };

    private static string Sign(Dictionary<string, object> claims, SecurityKey? key = null, string audience = "test", int minutes = 5) => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
    {
        Issuer = Authority,
        Audience = audience,
        Claims = claims,
        NotBefore = DateTime.UtcNow.AddHours(-1),
        IssuedAt = DateTime.UtcNow.AddHours(-1),
        Expires = DateTime.UtcNow.AddMinutes(minutes),
        SigningCredentials = new SigningCredentials(key ?? Key, SecurityAlgorithms.RsaSha256)
    });

    private static async Task<HttpResponseMessage> GetAsync(string address, IEnumerable<string>? cookies = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, address);
        if (cookies != null) request.Headers.Add("Cookie", string.Join("; ", cookies.Select(c => c.Split(';')[0])));
        return await client.SendAsync(request);
    }

    private static List<string> SetCookies(HttpResponseMessage response) => response.Headers.TryGetValues("Set-Cookie", out var cookies) ? cookies.ToList() : [];

    /// <summary>Signs in with the token given for a nonce.  Returns the answer to the provider sending the person back.</summary>
    private static async Task<(HttpResponseMessage Response, Dictionary<string, string> Asked)> SignInAsync(Func<string, string> token, string site = "")
    {
        var challenge = await GetAsync(site + "/?node=i1");
        Assert.AreEqual(HttpStatusCode.Redirect, challenge.StatusCode);
        var asked = QueryHelpers.ParseQuery(challenge.Headers.Location!.Query).ToDictionary(p => p.Key, p => p.Value.ToString());
        provider.Token = () => token(asked["nonce"]);
        return (await GetAsync($"{site}/signin-oidc?code=code&state={Uri.EscapeDataString(asked["state"])}", SetCookies(challenge)), asked);
    }

    [TestMethod]
    public async Task SignIn_GivesAccess()
    {
        var (response, asked) = await SignInAsync(nonce => Sign(Claims(nonce, "dba", "another group")));

        Assert.AreEqual("code", asked["response_type"]);
        Assert.AreEqual("S256", asked["code_challenge_method"]);
        Assert.AreEqual("openid profile", asked["scope"], "Some providers refuse scopes they don't know");
        Assert.IsTrue(provider.TokenRequest!.ContainsKey("code_verifier"));
        Assert.AreEqual(HttpStatusCode.Redirect, response.StatusCode, await response.Content.ReadAsStringAsync());
        StringAssert.EndsWith(response.Headers.Location!.ToString(), "/?node=i1", "Back to the link that was opened");

        var session = SetCookies(response).Single(c => c.StartsWith("__Host-DBADashWeb="));
        foreach (var setting in new[] { "secure", "httponly", "samesite=lax", "path=/" }) StringAssert.Contains(session.ToLowerInvariant(), setting);
        Assert.IsTrue(session.Length < 1200, "Claims that aren't needed are left out");
        Assert.AreEqual(HttpStatusCode.OK, (await GetAsync("/", [session])).StatusCode);

        var changed = session.Replace("__Host-DBADashWeb=CfDJ", "__Host-DBADashWeb=CfDK");
        Assert.AreNotEqual(session, changed);
        Assert.AreEqual(HttpStatusCode.Redirect, (await GetAsync("/", [changed])).StatusCode, "A cookie that was changed is no sign-in");
    }

    /// <summary>Other tabs are still connected, with who was signed in when they opened</summary>
    [TestMethod]
    public async Task SignOut_EndsThePagesThatAreOpen()
    {
        static DefaultHttpContext Request(AsyncServiceScope scope, string cookie)
        {
            var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            context.Request.Headers.Cookie = cookie.Split(';')[0];
            return context;
        }
        async Task<(string Cookie, ClaimsPrincipal Person)> SignInAsPersonAsync()
        {
            var (response, _) = await SignInAsync(nonce => Sign(new Dictionary<string, object>(Claims(nonce, "dba")) { [AccessResolver.SessionClaim] = "theirs" }));
            var cookie = SetCookies(response).Single(c => c.StartsWith("__Host-DBADashWeb="));
            await using var opening = app.Services.CreateAsyncScope();
            var signedIn = (await Request(opening, cookie).AuthenticateAsync()).Principal!;
            Assert.AreNotEqual("theirs", ((AccessIdentity)signedIn.Identity!).Person!.SessionId, "What the provider sent");
            return (cookie, signedIn);
        }
        // The services of a page, as when someone opens it
        async Task<UserAccess> AccessAsync(ClaimsPrincipal person)
        {
            await using var page = app.Services.CreateAsyncScope();
            ((IHostEnvironmentAuthenticationStateProvider)page.ServiceProvider.GetRequiredService<AuthenticationStateProvider>()).SetAuthenticationState(Task.FromResult(new AuthenticationState(person)));
            return await page.ServiceProvider.GetRequiredService<UserSession>().GetAccessAsync();
        }
        var (cookie, person) = await SignInAsPersonAsync();
        var (_, elsewhere) = await SignInAsPersonAsync();
        Assert.IsNotNull(await AccessAsync(person));

        await using var leaving = app.Services.CreateAsyncScope();
        await Request(leaving, cookie).SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);

        await Assert.ThrowsAsync<SessionEndedException>(() => AccessAsync(person));
        Assert.IsNotNull(await AccessAsync(elsewhere), "Signed in on another computer");
    }

    /// <summary>Without signing in again: the group wasn't in any profile when they did</summary>
    [TestMethod]
    public async Task GroupGivenAccessLater_HasIt()
    {
        var store = new TestAccess(Dbas);
        await using var late = TestHost.Build("Server=127.0.0.1,1;Database=None;Connect Timeout=1", 0, store, provider);
        await late.StartAsync();
        var groups = Enumerable.Range(0, 300).Select(i => $"00000000-0000-0000-0000-{i:D12}").Append("dba").Append("new").ToArray();
        var (response, _) = await SignInAsync(nonce => Sign(Claims(nonce, groups)), late.Urls.Single());
        var session = SetCookies(response).Single(c => c.StartsWith("__Host-DBADashWeb="));
        Assert.IsTrue(session.Length < 1200, "However many groups they are in");
        Assert.AreEqual(HttpStatusCode.OK, (await GetAsync(late.Urls.Single() + "/", [session])).StatusCode);

        late.Services.GetRequiredService<AccessList>().Use(new AccessVersion(2, [new AccessProfile { Name = "New", Members = [TestAccess.Group("new")], DatabaseUser = "web", AllInstances = true }]));

        Assert.AreEqual(HttpStatusCode.OK, (await GetAsync(late.Urls.Single() + "/", [session])).StatusCode);
    }

    [TestMethod]
    public async Task ExtraScopes_AreAskedFor()
    {
        await using var okta = TestHost.Build("Server=127.0.0.1,1;Database=None;Connect Timeout=1", 0, access, provider,
            [new("Authentication:OpenIdConnect:ExtraScopes", "groups, openid groups")]);
        await okta.StartAsync();
        using var browser = new HttpClient(TestHost.Handler()) { BaseAddress = new Uri(okta.Urls.Single()) };

        using var challenge = await browser.GetAsync("/");

        Assert.AreEqual("openid profile groups", QueryHelpers.ParseQuery(challenge.Headers.Location!.Query)["scope"].ToString());
    }

    [TestMethod]
    public async Task SignInWithoutAProfile_GetsNoAccess()
    {
        var (response, _) = await SignInAsync(nonce =>
        {
            var claims = Claims(nonce, "other");
            claims[AccessResolver.SignedInClaim] = "99999999999";
            claims["http://schemas.microsoft.com/ws/2008/06/identity/claims/role"] = "dba";
            return Sign(claims);
        });

        var refused = await GetAsync("/", SetCookies(response).Where(c => c.StartsWith("__Host-DBADashWeb=")));

        Assert.AreEqual(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.IsTrue(SetCookies(refused).Any(c => c.StartsWith("__Host-DBADashWeb=;")), "Signed out, so that they get their groups again once they have been given access");
    }

    /// <summary>So that whoever looks after it can tell if the provider sends groups, and what it calls them</summary>
    [TestMethod]
    public async Task NoAccess_LogsTheGroups()
    {
        var log = new LogLines();
        await using var logged = TestHost.Build("Server=127.0.0.1,1;Database=None;Connect Timeout=1", 0, access, provider, log: log);
        await logged.StartAsync();
        var site = logged.Urls.Single();

        async Task<string> RefusedAsync(params string[] groups)
        {
            var before = log.Lines.Count;
            var (response, _) = await SignInAsync(nonce => Sign(Claims(nonce, groups)), site);
            Assert.AreEqual(HttpStatusCode.Forbidden, (await GetAsync(site + "/", SetCookies(response).Where(c => c.StartsWith("__Host-DBADashWeb=")))).StatusCode);
            return log.Lines.Skip(before).Single(l => l.Contains("has no access"));
        }

        StringAssert.EndsWith(await RefusedAsync(), "has no access.  The sign-in had no groups (groups or roles)");
        StringAssert.EndsWith(await RefusedAsync("DBADash-Other", "Another"), "Its groups (groups or roles): Another, DBADash-Other");
        StringAssert.EndsWith(await RefusedAsync(Enumerable.Range(10, 50).Select(i => "g" + i).ToArray()), "g28, g29 and 30 more");
    }

    [TestMethod]
    [DataRow("key")]
    [DataRow("audience")]
    [DataRow("expired")]
    [DataRow("nonce")]
    public async Task TokenThatIsNotForThisSignIn_IsRefused(string wrong)
    {
        var (response, _) = await SignInAsync(nonce => wrong switch
        {
            "key" => Sign(Claims(nonce, "dba"), new RsaSecurityKey(RSA.Create(2048)) { KeyId = Key.KeyId }),
            "audience" => Sign(Claims(nonce, "dba"), audience: "another app"),
            "expired" => Sign(Claims(nonce, "dba"), minutes: -30),
            _ => Sign(Claims("another nonce", "dba"))
        });

        Assert.IsFalse(SetCookies(response).Any(c => c.StartsWith("__Host-DBADashWeb=")));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ProviderRefusesSomeone_SaysSo()
    {
        var challenge = await GetAsync("/");
        var state = QueryHelpers.ParseQuery(challenge.Headers.Location!.Query)["state"].ToString();

        var response = await GetAsync($"/signin-oidc?error=access_denied&error_description=%3Cscript%3E&state={Uri.EscapeDataString(state)}", SetCookies(challenge));

        var html = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode, html);
        StringAssert.Contains(html, "Sign-in refused");
        Assert.IsFalse(html.Contains("script"), "What the provider sent isn't shown");
        Assert.IsTrue(response.Headers.Contains("Content-Security-Policy"));
    }

    /// <summary>As when someone leaves the provider's page open for too long, or comes back to an old one</summary>
    [TestMethod]
    public async Task SignInThatWasNotStarted_OffersToTryAgain()
    {
        var response = await GetAsync("/signin-oidc?code=code&state=old");

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Try again");
        Assert.IsFalse(SetCookies(response).Any(c => c.StartsWith("__Host-DBADashWeb=")));
    }
}
