using DBADash;
using DBADashWeb.Components;
using DBADashWeb.Components.Setup;
using DBADashWeb.Security;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.AspNetCore.DataProtection;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace DBADashWeb.Setup;

/// <summary>
/// Setup, for an administrator at the web server.  A program of its own that ends when setup does, rather than a page of the web app, so that
/// the web app never has the rights that setup needs, and there is no setup page to find before the app has been set up.
///
/// <para>Its pages are only on this computer's own address, and only for the browser that opened the address with the code in it, which works
/// once.  Other people can be signed in to a server.</para>
/// </summary>
public static class SetupHost
{
    internal const string Cookie = "DBADashWebSetup";
    private const string AntiforgeryCookie = Cookie + "-Antiforgery";
    private static readonly TimeSpan CloseAfter = TimeSpan.FromMinutes(20);

    public static async Task<int> RunAsync()
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("Setup is only for Windows.  See Docs/Web.md for the settings.");
            return 1;
        }
        if (!ServiceTools.IsAdministrator)
        {
            Console.WriteLine("Setup needs an administrator, and continues in a new window.");
            try
            {
                Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--setup") { UseShellExecute = true, Verb = "runas" })?.Dispose();
                return 0;
            }
            catch (Win32Exception)
            {
                Console.Error.WriteLine("Setup wasn't started.  Run it as an administrator.");
                return 1;
            }
        }

        var code = NewCode();
        await using var app = Build(code, new SetupServer(), 0);
        await app.StartAsync();
        var address = $"{app.Urls.Single()}/start/{code}";
        Console.WriteLine("DBA Dash Web setup is in your browser.  If it hasn't opened, open this address on this computer.  It works once:");
        Console.WriteLine();
        Console.WriteLine(address);
        Console.WriteLine();
        Console.WriteLine("Press Ctrl+C to stop setup.");
        try
        {
            // Through Explorer, so that the browser doesn't have setup's administrator rights
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), [address]) { UseShellExecute = false })?.Dispose();
        }
        catch (Win32Exception)
        {
            // Server Core has no Explorer
        }
        await app.WaitForShutdownAsync();
        return 0;
    }

    internal static string NewCode() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24));

    internal static WebApplication Build(string code, ISetupServer server, int port, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(SetupHost).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory
        });
        // Nothing from the web app's settings or the environment can change where it listens
        builder.WebHost.UseKestrelCore().ConfigureKestrel(k => k.Listen(IPAddress.Loopback, port));
        builder.WebHost.UseSetting(WebHostDefaults.ServerUrlsKey, null);
        builder.WebHost.UseStaticWebAssets();
        builder.Logging.ClearProviders().AddSimpleConsole(o => o.SingleLine = true).SetMinimumLevel(LogLevel.Warning);
        var services = builder.Services;
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services.AddRazorComponents().AddInteractiveServerComponents(options => options.DetailedErrors = false);
        services.AddAntiforgery(options => options.Cookie.Name = AntiforgeryCookie);
        services.AddSingleton(server);
        services.AddSingleton<SetupRun>();
        services.AddSingleton(new SetupState(SetupAnswers.From(ReadSettings(server.Folder)), server));
        services.AddSingleton<OpenPages>();
        services.AddSingleton<CircuitHandler>(p => p.GetRequiredService<OpenPages>());
        services.AddHostedService(p => p.GetRequiredService<OpenPages>());
        services.AddScoped<PageErrors>();
        configure?.Invoke(builder);

        var app = builder.Build();
        app.Use(Gate(code));
        app.UseAntiforgery();
        app.MapStaticAssets();
        app.MapRazorComponents<SetupApp>().AddInteractiveServerRenderMode(options => options.ContentSecurityFrameAncestorsPolicy = null);
        return app;
    }

    internal static IConfiguration ReadSettings(string folder)
    {
        var configuration = new ConfigurationBuilder();
        WebHost.AddSettings(configuration, folder);
        return configuration.Build();
    }

    /// <summary>Lets in the browser that has the code</summary>
    private static Func<HttpContext, RequestDelegate, Task> Gate(string code)
    {
        var session = NewCode();
        var used = 0;
        return async (context, next) =>
        {
            RequestProtection.AddHeaders(context);
            var request = context.Request;
            // By address, so that a site can't point its own name at this and read the pages
            if (request.Host.Host != IPAddress.Loopback.ToString() || RequestProtection.IsFromAnotherSite(request))
            {
                await PlainPage.WriteAsync(context, StatusCodes.Status403Forbidden, "Not allowed", "Open setup with the address in its window.");
                return;
            }
            if (request.Path == "/app.css")
            {
                await next(context);
                return;
            }
            if (request.Path.StartsWithSegments("/start", out var given))
            {
                if (HttpMethods.IsGet(request.Method) && Same(given.Value?.TrimStart('/'), code) && Interlocked.Exchange(ref used, 1) == 0)
                {
                    context.Response.Cookies.Append(Cookie, session, new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/" });
                    // One from the last time setup was run, which can't be read any more
                    if (request.Cookies.ContainsKey(AntiforgeryCookie)) context.Response.Cookies.Delete(AntiforgeryCookie);
                    context.Response.Redirect("/");
                    return;
                }
            }
            else if (Same(request.Cookies[Cookie], session))
            {
                await next(context);
                return;
            }
            await PlainPage.WriteAsync(context, StatusCodes.Status403Forbidden, "Start setup again", "The address that setup gives works once, in one browser.  Close setup's window, and run DBADashWeb.exe --setup again.");
        };
    }

    private static bool Same(string? given, string expected) => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given ?? string.Empty), Encoding.UTF8.GetBytes(expected));

    /// <summary>Ends setup when it has been left without a page open for a while</summary>
    private sealed class OpenPages(IHostApplicationLifetime lifetime) : CircuitHandler, IHostedService
    {
        private int count;
        private CancellationTokenSource closing = new();

        public override Task OnConnectionUpAsync(Circuit circuit, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref count);
            return Task.CompletedTask;
        }

        public override Task OnConnectionDownAsync(Circuit circuit, CancellationToken cancellationToken)
        {
            if (Interlocked.Decrement(ref count) == 0) CloseLater();
            return Task.CompletedTask;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            CloseLater();
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => closing.CancelAsync();

        private void CloseLater()
        {
            var timer = new CancellationTokenSource(CloseAfter);
            Interlocked.Exchange(ref closing, timer).Cancel();
            _ = Task.Delay(Timeout.Infinite, timer.Token).ContinueWith(_ =>
            {
                if (ReferenceEquals(closing, timer) && Volatile.Read(ref count) == 0) lifetime.StopApplication();
            }, TaskScheduler.Default);
        }
    }
}

/// <summary>Where setup has got to.  Not the page's own, so that reloading it doesn't lose anything.</summary>
public sealed class SetupState
{
    private readonly ISetupServer server;
    private bool isAdministratorSuggested;

    public SetupState(SetupAnswers answers, ISetupServer server)
    {
        this.server = server;
        Answers = answers;
        IsBuild = WebHost.IsBuild(server.Folder);
        if (server.Service() is { } service)
        {
            IsInstalled = true;
            answers.ServiceAccount = service.Account;
        }
        if (answers.Server.Length > 0) return;
        answers.Address = SuggestAddress(server);
    }

    public SetupAnswers Answers { get; }
    public bool IsInstalled { get; }
    /// <summary>The app hasn't been published, so the service would be missing files</summary>
    public bool IsBuild { get; }
    public int Page { get; set; }
    /// <summary>The connection that was tested, or null if it couldn't be and setup was told to carry on</summary>
    public RepositoryInfo? Repository { get; set; }
    /// <summary>Replaced rather than added to, as a page could be showing it</summary>
    public IReadOnlyList<SetupStep> Steps { get; private set; } = [];
    public bool IsRunning { get; set; }
    public bool IsFinished { get; set; }
    /// <summary>A step has started or finished.  For the page that is open now, which might have been reloaded since setup was started.</summary>
    public event Action? Changed;

    /// <summary>
    /// Starts the administrators with whoever is running setup, so that someone can open the web app when it is done.  Once, so that they can
    /// be removed, and not where the settings have administrators already.  With OpenID Connect their user name isn't known.
    /// </summary>
    public void SuggestAdministrator()
    {
        if (isAdministratorSuggested || !Answers.IsWindows) return;
        isAdministratorSuggested = true;
        if (Answers.Administrators.Count == 0) Answers.Administrators.Add(new AccessMember(server.UserName, server.UserName, false));
    }

    /// <summary>People are named in a different way</summary>
    public void SetMode(bool isWindows)
    {
        if (Answers.IsWindows == isWindows) return;
        Answers.IsWindows = isWindows;
        Answers.Administrators.Clear();
        Answers.FirstAccess.Clear();
        isAdministratorSuggested = false;
    }

    /// <summary>Why the service can't be set up yet, or null</summary>
    public string? SetUpProblem() => IsBuild
        ? "The service can't be set up from a build, as it wouldn't start.  Publish the web app with Scripts\\Publish-Web.ps1, and run setup in the folder that makes."
        : Answers.ServiceAccountProblem();

    public void Report(SetupStep step)
    {
        Steps = Steps.Any(s => s.Name == step.Name) ? Steps.Select(s => s.Name == step.Name ? step : s).ToList() : [.. Steps, step];
        Changed?.Invoke();
    }

    public void Start()
    {
        Steps = [];
        IsRunning = true;
        IsFinished = false;
    }

    public void Finish(bool isFinished)
    {
        IsFinished = isFinished;
        IsRunning = false;
        Changed?.Invoke();
    }

    private static string SuggestAddress(ISetupServer server)
    {
        string host;
        try
        {
            host = Dns.GetHostEntry(string.Empty).HostName;
        }
        catch (System.Net.Sockets.SocketException)
        {
            host = Environment.MachineName;
        }
        return $"https://{host.ToLowerInvariant()}{(server.IsPortInUse(443) ? ":5443" : null)}";
    }

    /// <summary>What to do for Windows sign-ins to use Kerberos, or null if they do as it is.  Without it they still work, with NTLM.</summary>
    public string? ServicePrincipalNames(string? computerAccount)
    {
        if (!Answers.IsWindows || computerAccount == null) return null;
        var host = Hosting.ReadAddress(Answers.Address).IdnHost;
        var isOwn = Answers.ServiceAccount.StartsWith("NT ", StringComparison.OrdinalIgnoreCase);
        // Computers have names for services of their own
        if (host == "localhost" || isOwn && string.Equals(host.Split('.')[0], Environment.MachineName, StringComparison.OrdinalIgnoreCase)) return null;
        return $"setspn -S HTTP/{host} {(isOwn ? computerAccount : Answers.ServiceAccount)}";
    }
}
