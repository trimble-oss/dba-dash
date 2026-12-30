using DBADashWeb.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net;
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
        app = TestHost.Build("Server=127.0.0.1,1;Database=None;Connect Timeout=1", 0, new Dictionary<string, string?>
        {
            ["Access:Profiles:0:Name"] = "DBAs",
            ["Access:Profiles:0:Groups:0"] = "dba",
            ["Access:Profiles:0:DatabaseUser"] = "web",
            ["Access:Profiles:0:AllInstances"] = "true"
        }, provider);
        await app.StartAsync();
        client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = new Uri(app.Urls.Single()) };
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
    private static async Task<(HttpResponseMessage Response, Dictionary<string, string> Asked)> SignInAsync(Func<string, string> token)
    {
        var challenge = await GetAsync("/?node=i1");
        Assert.AreEqual(HttpStatusCode.Redirect, challenge.StatusCode);
        var asked = QueryHelpers.ParseQuery(challenge.Headers.Location!.Query).ToDictionary(p => p.Key, p => p.Value.ToString());
        provider.Token = () => token(asked["nonce"]);
        return (await GetAsync($"/signin-oidc?code=code&state={Uri.EscapeDataString(asked["state"])}", SetCookies(challenge)), asked);
    }

    [TestMethod]
    public async Task SignIn_GivesAccess()
    {
        var (response, asked) = await SignInAsync(nonce => Sign(Claims(nonce, "dba", "another group")));

        Assert.AreEqual("code", asked["response_type"]);
        Assert.AreEqual("S256", asked["code_challenge_method"]);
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

        Assert.AreEqual(HttpStatusCode.Forbidden, (await GetAsync("/", SetCookies(response).Where(c => c.StartsWith("__Host-DBADashWeb=")))).StatusCode);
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
        Assert.AreEqual(HttpStatusCode.InternalServerError, response.StatusCode);
    }
}
