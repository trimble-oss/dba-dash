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

    /// <summary>In the test output, so nothing is left on the computer that isn't with the tests</summary>
    private static readonly string CertificateFolder = Path.Combine(AppContext.BaseDirectory, "TestCertificate");

    /// <summary>For the self-signed certificate that the app makes</summary>
    public static HttpClientHandler Handler() => new() { AllowAutoRedirect = false, UseCookies = false, ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator };

    /// <param name="access">The access profiles.  A group called admins has the administrators.</param>
    public static WebApplication Build(string connectionString, int port, IAccessStore access, HttpMessageHandler? provider = null, IEnumerable<KeyValuePair<string, string?>>? settings = null, ILoggerProvider? log = null) => WebHost.Build([], builder =>
    {
        if (log != null) builder.Logging.AddProvider(log);
        builder.Services.AddSingleton(access);
        builder.Configuration.AddInMemoryCollection((settings ?? []).Concat(new Dictionary<string, string?>
        {
            ["Access:Administrators:Groups:0"] = "admins",
            ["Access:Administrators:DatabaseUser"] = "web",
            ["ConnectionStrings:Repository"] = connectionString,
            ["AllowedHosts"] = "*",
            ["Address"] = $"https://127.0.0.1:{port}",
            ["CertificateFolder"] = CertificateFolder,
            ["Authentication:Mode"] = "OpenIdConnect",
            ["Authentication:OpenIdConnect:Authority"] = "https://signin.invalid",
            ["Authentication:OpenIdConnect:ClientId"] = "test",
        }));
        if (provider != null)
        {
            builder.Services.PostConfigure<Microsoft.AspNetCore.Authentication.OpenIdConnect.OpenIdConnectOptions>("OpenIdConnect", o => o.BackchannelHttpHandler = provider);
            return;
        }
        builder.Services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, HeaderSignIn>("Test", null);
        builder.Services.PostConfigure<AuthenticationOptions>(o => o.DefaultScheme = o.DefaultAuthenticateScheme = o.DefaultChallengeScheme = "Test");
    });

    /// <summary>With Windows sign-in, and one administrator</summary>
    public static WebApplication BuildWindows(string connectionString, string administrator, bool kerberosOnly, ILoggerProvider log) => WebHost.Build([], builder =>
    {
        builder.Services.AddSingleton<IAccessStore>(new TestAccess());
        builder.Logging.AddProvider(log);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Access:Administrators:Users:0"] = administrator,
            ["ConnectionStrings:Repository"] = connectionString,
            ["AllowedHosts"] = "*",
            ["Address"] = "https://127.0.0.1:0",
            ["CertificateFolder"] = CertificateFolder,
            ["Authentication:Mode"] = "Windows",
            ["Authentication:KerberosOnly"] = kerberosOnly.ToString()
        });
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

/// <summary>What the app logs</summary>
internal sealed class LogLines : ILoggerProvider, ILogger
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> lines = new();

    public IReadOnlyCollection<string> Lines => lines;

    public ILogger CreateLogger(string categoryName) => this;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => lines.Enqueue(formatter(state, exception));
    public void Dispose() { }
}
