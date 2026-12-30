using DBADashAI.Configuration;
using DBADashWeb.Components;
using DBADashWeb.Data;
using DBADashWeb.Reports;
using DBADashWeb.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Options;
using Serilog;
using System.Net;

namespace DBADashWeb;

public static class WebHost
{
    public static async Task<int> RunAsync(string[] args)
    {
        Log.Logger = new LoggerConfiguration()
            .ReadFrom.Configuration(new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory).AddJsonFile("serilog.DBADashWeb.json", optional: false).Build())
            .Enrich.WithProperty("ApplicationName", "DBADashWeb")
            .Enrich.WithProperty("MachineName", Environment.MachineName)
            .CreateLogger();
        try
        {
            await using var app = Build(args, builder => builder.Host.UseSerilog());
            await app.RunAsync();
            return 0;
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "DBADashWeb terminated unexpectedly");
            return 1;
        }
        finally
        {
            await Log.CloseAndFlushAsync();
        }
    }

    /// <param name="configure">Settings and services to add</param>
    internal static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ApplicationName = typeof(WebHost).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory
        });
        builder.Configuration.AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.local.json"), optional: true, reloadOnChange: false);
        builder.Configuration.AddEnvironmentVariables("DBADASHWEB_");
        builder.Configuration.AddDpApiSecrets();
        builder.Host.UseWindowsService();
        configure?.Invoke(builder); // First, so that settings it adds are used below
        WebParts.Register();
        AddServices(builder);

        var app = builder.Build();
        UsePipeline(app);
        return app;
    }

    private static void AddServices(WebApplicationBuilder builder)
    {
        var services = builder.Services;
        // Read once.  Changes to who has access take effect with a restart, which also ends open pages.
        services.AddOptions<AccessOptions>().BindConfiguration(AccessOptions.Section).ValidateOnStart();
        services.AddOptions<SignInOptions>().BindConfiguration(SignInOptions.Section).ValidateOnStart();
        services.AddSingleton<IValidateOptions<AccessOptions>, AccessOptionsValidator>();
        services.AddSingleton<IValidateOptions<SignInOptions>, SignInOptionsValidator>();

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<AccessResolver>();
        services.AddSingleton<IClaimsTransformation>(p => p.GetRequiredService<AccessResolver>());
        services.AddSingleton<RepositoryConnections>();
        services.AddSingleton<InstanceScopes>();
        services.AddScoped<UserSession>();
        services.AddScoped<Repository>();
        services.AddScoped<PageScript>();
        services.AddScoped<PageErrors>();
        services.AddScoped<ReportCatalogue>();
        services.AddScoped<ReportRunner>();
        services.AddHostedService<StartupChecks>();

        var signIn = builder.Configuration.GetSection(SignInOptions.Section).Get<SignInOptions>() ?? new SignInOptions();
        AddSignIn(builder, signIn);
        AddReverseProxy(builder, signIn);

        services.AddAuthorizationBuilder().SetFallbackPolicy(new AuthorizationPolicyBuilder()
            .RequireAuthenticatedUser()
            .RequireAssertion(context => AccessResolver.AccessOf(context.User) is { } access && access.ExpiresUtc > DateTimeOffset.UtcNow)
            .Build());
        services.AddSingleton<IAuthorizationMiddlewareResultHandler, NoAccessPage>();

        services.AddHsts(options => options.MaxAge = TimeSpan.FromDays(365));
        services.AddAntiforgery(options =>
        {
            // Windows sign-in can be used without HTTPS on the server itself, where a cookie that needs HTTPS would fail
            options.Cookie.Name = signIn.IsWindows ? "DBADashWeb-Antiforgery" : "__Host-DBADashWeb-Antiforgery";
            options.Cookie.SecurePolicy = signIn.IsWindows ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
            options.Cookie.SameSite = SameSiteMode.Strict;
        });
        services.AddCascadingAuthenticationState();
        services.AddRazorComponents().AddInteractiveServerComponents(options => options.DetailedErrors = false);
    }

    private static void AddSignIn(WebApplicationBuilder builder, SignInOptions signIn)
    {
        if (signIn.IsWindows)
        {
            builder.Services.AddAuthentication(NegotiateDefaults.AuthenticationScheme).AddNegotiate();
            // Windows authentication doesn't work over HTTP/2
            builder.WebHost.ConfigureKestrel(k => k.ConfigureEndpointDefaults(e => e.Protocols = HttpProtocols.Http1));
            return;
        }
        if (!signIn.IsOidc) return; // SignInOptionsValidator stops the app starting

        builder.Services.AddAuthentication(options =>
            {
                options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = SignInOptions.Oidc;
            })
            .AddCookie(options =>
            {
                options.Cookie.Name = "__Host-DBADashWeb";
                options.Cookie.HttpOnly = true;
                options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                options.Cookie.SameSite = SameSiteMode.Lax; // Strict isn't sent on the way back from signing in
                options.ExpireTimeSpan = TimeSpan.FromHours(signIn.SessionHours);
                options.SlidingExpiration = false;
            })
            .AddOpenIdConnect(SignInOptions.Oidc, options =>
            {
                options.Authority = signIn.OpenIdConnect.Authority;
                options.ClientId = signIn.OpenIdConnect.ClientId;
                options.ClientSecret = string.IsNullOrEmpty(signIn.OpenIdConnect.ClientSecret) ? null : signIn.OpenIdConnect.ClientSecret;
                options.ResponseType = "code";
                options.ResponseMode = "query";
                options.UsePkce = true;
                options.SaveTokens = false;
                options.MapInboundClaims = false;
                options.Events.OnTokenValidated = context =>
                {
                    KeepNeededClaims(context, signIn);
                    return Task.CompletedTask;
                };
            });
    }

    /// <summary>
    /// Keeps the user name and the groups that give access.  The rest would only make the cookie larger - someone can be in hundreds of groups.
    /// </summary>
    private static void KeepNeededClaims(Microsoft.AspNetCore.Authentication.OpenIdConnect.TokenValidatedContext context, SignInOptions signIn)
    {
        var services = context.HttpContext.RequestServices;
        var groups = services.GetRequiredService<IOptions<AccessOptions>>().Value.Profiles.SelectMany(p => p.Groups).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var kept = context.Principal!.Claims
            .Where(c => c.Type == signIn.OpenIdConnect.UserNameClaim || (signIn.OpenIdConnect.GroupClaimsOrDefault.Contains(c.Type) && groups.Contains(c.Value)))
            .Where(c => c.Type != AccessResolver.SignedInClaim)
            .Select(c => new System.Security.Claims.Claim(c.Type, c.Value))
            .Append(new System.Security.Claims.Claim(AccessResolver.SignedInClaim, services.GetRequiredService<TimeProvider>().GetUtcNow().ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)));
        context.Principal = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(kept, SignInOptions.Oidc, signIn.OpenIdConnect.UserNameClaim, null));
    }

    private static void AddReverseProxy(WebApplicationBuilder builder, SignInOptions signIn)
    {
        var proxies = builder.Configuration.GetSection("ReverseProxy:KnownProxies").Get<string[]>() ?? [];
        if (proxies.Length == 0) return;
        if (signIn.IsWindows)
        {
            // NTLM signs in the connection, not the request, and a proxy can send different people's requests down the same connection
            throw new InvalidOperationException("Windows sign-in can't be used behind a reverse proxy.  Use OpenIdConnect, or remove ReverseProxy:KnownProxies.");
        }
        builder.Services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto;
            options.KnownIPNetworks.Clear();
            options.KnownProxies.Clear();
            foreach (var proxy in proxies) options.KnownProxies.Add(IPAddress.Parse(proxy));
        });
    }

    private static void UsePipeline(WebApplication app)
    {
        if (app.Configuration.GetSection("ReverseProxy:KnownProxies").GetChildren().Any()) app.UseForwardedHeaders();
        app.UseMiddleware<RequestProtection>();
        app.UseHsts();
        app.UseExceptionHandler(error => error.Run(async context =>
        {
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.WriteAsync($"Something went wrong.  The details are in the web app's log.  Reference: {context.TraceIdentifier}");
        }));
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseAntiforgery();

        app.MapStaticAssets().AllowAnonymous(); // The style sheet, script and icon.  Nothing from the repository.
        app.MapRazorComponents<App>().AddInteractiveServerRenderMode(options => options.ContentSecurityFrameAncestorsPolicy = null); // Set by RequestProtection
        app.MapPost("/signout", async (HttpContext context, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, IOptions<SignInOptions> signIn) =>
        {
            if (!signIn.Value.IsOidc || !await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest();
            await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.LocalRedirect("/signed-out");
        });
        app.MapGet("/signed-out", () => PlainPage.Result("Signed out", "You have signed out of DBA Dash.  You may still be signed in to your organization's account.", "/", "Sign in")).AllowAnonymous();
    }
}
