using DBADashAI.Configuration;
using DBADashWeb.Components;
using DBADashWeb.Data;
using DBADashWeb.Reports;
using DBADashWeb.Security;
using DBADashWeb.Setup;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection.Extensions;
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
        AddSettings(builder.Configuration, AppContext.BaseDirectory);
        if (!builder.Environment.IsDevelopment()) builder.WebHost.UseStaticWebAssets(); // Development has them already
        builder.Host.UseWindowsService();
        configure?.Invoke(builder); // First, so that settings it adds are used below
        WebParts.Register();
        Hosting.Configure(builder);
        AddServices(builder);

        var app = builder.Build();
        Hosting.LogUse(app);
        UsePipeline(app);
        return app;
    }

    /// <summary>
    /// If the app is in the folder it was built to, rather than published.  The style sheet and scripts are then still in the source and the
    /// package cache of whoever built it, which UseStaticWebAssets finds.  It does nothing in a published app.
    /// </summary>
    internal static bool IsBuild(string folder) => File.Exists(Path.Combine(folder, "DBADashWeb.staticwebassets.runtime.json"));

    /// <summary>This server's own settings, over the ones in appsettings.json</summary>
    internal static void AddSettings(IConfigurationBuilder configuration, string folder)
    {
        configuration.AddJsonFile(Path.Combine(folder, SettingsFile.Name), optional: true, reloadOnChange: false);
        configuration.AddEnvironmentVariables("DBADASHWEB_");
        configuration.AddDpApiSecrets();
    }

    private static void AddServices(WebApplicationBuilder builder)
    {
        var services = builder.Services;
        services.AddOptions<AccessOptions>().BindConfiguration(AccessOptions.Section).ValidateOnStart();
        services.AddOptions<SignInOptions>().BindConfiguration(SignInOptions.Section).ValidateOnStart();
        services.AddSingleton<IValidateOptions<AccessOptions>, AccessOptionsValidator>();
        services.AddSingleton<IValidateOptions<SignInOptions>, SignInOptionsValidator>();

        services.AddSingleton(TimeProvider.System);
        services.TryAddSingleton<IAccessStore, AccessStore>();
        services.AddSingleton<AccessList>();
        services.AddSingleton<AccessResolver>();
        services.AddSingleton<IClaimsTransformation>(p => p.GetRequiredService<AccessResolver>());
        services.AddSingleton<RepositoryConnections>();
        services.AddSingleton<InstanceScopes>();
        services.AddSingleton<VersionCheck>();
        services.AddSingleton<WorkLimits>();
        services.AddSingleton<AvailableActions>();
        services.AddSingleton<RecentCollections>();
        services.AddSingleton<ServiceMessages>();
        services.AddSingleton<ChangeLog>();
        services.AddScoped<DrawingQueue>();
        services.AddScoped<UserSession>();
        services.AddScoped<Repository>();
        services.AddScoped<InstanceMessenger>();
        services.AddScoped<AccessAdmin>();
        services.AddScoped<PageScript>();
        services.AddScoped<GridLayouts>();
        services.AddScoped<PageErrors>();
        services.AddScoped<CollectionRuns>();
        services.AddScoped<ChangeRuns>();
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
            options.Cookie.Name = "__Host-DBADashWeb-Antiforgery";
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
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
                foreach (var scope in signIn.OpenIdConnect.ExtraScopeList.Except(options.Scope).ToList()) options.Scope.Add(scope);
                options.Events.OnTokenValidated = context => KeepNeededClaims(context, signIn);
                options.Events.OnRemoteFailure = NoAccessPage.SignInFailedAsync;
            });
        builder.Services.AddSingleton<SignInSessions>();
        builder.Services.AddOptions<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme).Configure<SignInSessions>((options, sessions) => options.SessionStore = sessions);
    }

    /// <summary>
    /// Keeps the user name and all of their groups, so that a profile that is added or changed later applies to them without signing in again.
    /// </summary>
    private static Task KeepNeededClaims(Microsoft.AspNetCore.Authentication.OpenIdConnect.TokenValidatedContext context, SignInOptions signIn)
    {
        var kept = context.Principal!.Claims
            .Where(c => c.Type == signIn.OpenIdConnect.UserNameClaim || signIn.OpenIdConnect.GroupClaimsOrDefault.Contains(c.Type))
            .Where(c => c.Type is not (AccessResolver.SignedInClaim or AccessResolver.SessionClaim))
            .Select(c => new System.Security.Claims.Claim(c.Type, c.Value))
            .Append(new System.Security.Claims.Claim(AccessResolver.SignedInClaim, context.HttpContext.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow().ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)))
            .Append(new System.Security.Claims.Claim(AccessResolver.SessionClaim, Guid.NewGuid().ToString()));
        context.Principal = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(kept, SignInOptions.Oidc, signIn.OpenIdConnect.UserNameClaim, null));
        return Task.CompletedTask;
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
        if (Hosting.HasProxy(app.Configuration)) app.UseForwardedHeaders();
        app.UseMiddleware<RequestProtection>();
        // Not unless it is asked for: it applies to every site with this host name, whatever the port, so others on the server that use HTTP would stop working
        if (app.Configuration.GetValue<bool>("Hsts")) app.UseHsts();
        app.UseExceptionHandler(error => error.Run(async context =>
        {
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.WriteAsync($"Something went wrong.  The details are in the web app's log.  Reference: {context.TraceIdentifier}");
        }));
        app.UseAuthentication();
        app.UseAuthorization();
        app.Use((context, next) =>
        {
            // When a page is opened or reloaded, after it was decided that they can
            if (context.GetEndpoint()?.Metadata.GetMetadata<Microsoft.AspNetCore.Components.Endpoints.ComponentTypeMetadata>() != null && AccessResolver.AccessOf(context.User) is { } access)
            {
                app.Logger.LogInformation("{UserName} opened DBA Dash from {Address}, with the access profiles {Profiles} as {DatabaseUser}", access.UserName, context.Connection.RemoteIpAddress, access.Profiles.Select(p => p.Name), access.DatabaseUser);
            }
            return next(context);
        });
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
