using DBADashWeb.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;

namespace DBADashWeb.Test;

/// <summary>
/// The app as it runs, except that who has signed in comes from a header, unless there is an identity provider for it to talk to.  In the test
/// project so that the app has no such sign-in.
/// </summary>
internal static class TestHost
{
    public const string UserHeader = "X-Test-User";
    public const string GroupHeader = "X-Test-Group";

    public static WebApplication Build(string connectionString, int port, IEnumerable<KeyValuePair<string, string?>> access, HttpMessageHandler? provider = null) => WebHost.Build([], builder =>
    {
        builder.Configuration.AddInMemoryCollection(access.Concat(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Repository"] = connectionString,
            ["AllowedHosts"] = "*",
            ["Kestrel:Endpoints:Https:Url"] = $"http://127.0.0.1:{port}",
            ["Authentication:Mode"] = "OpenIdConnect",
            ["Authentication:OpenIdConnect:Authority"] = "https://signin.invalid",
            ["Authentication:OpenIdConnect:ClientId"] = "test",
        }));
        // The tests use HTTP, on this computer only
        builder.Services.PostConfigure<Microsoft.AspNetCore.Antiforgery.AntiforgeryOptions>(o =>
        {
            o.Cookie.Name = "Antiforgery";
            o.Cookie.SecurePolicy = Microsoft.AspNetCore.Http.CookieSecurePolicy.None;
        });
        if (provider != null)
        {
            builder.Services.PostConfigure<Microsoft.AspNetCore.Authentication.OpenIdConnect.OpenIdConnectOptions>("OpenIdConnect", o => o.BackchannelHttpHandler = provider);
            return;
        }
        builder.Services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, HeaderSignIn>("Test", null);
        builder.Services.PostConfigure<AuthenticationOptions>(o => o.DefaultScheme = o.DefaultAuthenticateScheme = o.DefaultChallengeScheme = "Test");
    });

    private sealed class HeaderSignIn(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (Request.Headers[UserHeader].ToString() is not { Length: > 0 } user) return Task.FromResult(AuthenticateResult.NoResult());
            var claims = Request.Headers[GroupHeader].Select(g => new Claim("groups", g!))
                .Append(new Claim("preferred_username", user))
                .Append(new Claim(AccessResolver.SignedInClaim, DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")), "Test")));
        }
    }
}
