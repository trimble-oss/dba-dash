using DBADash;
using DBADashWeb.Security;

namespace DBADashWeb;

/// <summary>
/// Where the app listens and the certificate it uses, from the Address and Certificate settings.  Endpoints in the Kestrel settings are used
/// instead of Address where there are any, with the same certificate unless the settings have another.
/// </summary>
public static class Hosting
{
    public const string DefaultAddress = "https://localhost:5443";
    private const string Endpoints = "Kestrel:Endpoints";

    public static void Configure(WebApplicationBuilder builder)
    {
        var configuration = builder.Configuration;
        var address = ReadAddress(configuration["Address"]);
        var added = new Dictionary<string, string?>();
        if (!configuration.GetSection(Endpoints).GetChildren().Any()) added[$"{Endpoints}:Https:Url"] = ListenOn(address);
        if (string.IsNullOrWhiteSpace(configuration["AllowedHosts"])) added["AllowedHosts"] = string.Join(';', AllowedHosts(address));
        configuration.AddInMemoryCollection(added);

        var endpoints = WithoutCertificate(configuration);
        if (endpoints.Count == 0) return;
        var certificate = new WebCertificate(address.AbsoluteUri, configuration["Certificate"], CertificateFolder(configuration["CertificateFolder"]), TimeProvider.System);
        builder.Services.AddSingleton(certificate);
        builder.WebHost.ConfigureKestrel(k =>
        {
            foreach (var name in endpoints) k.ConfigurationLoader!.Endpoint(name, e => e.HttpsOptions.ServerCertificateSelector = (_, _) => certificate.Current);
        });
    }

    /// <summary>Says in the log what is used, and what is likely to be a mistake</summary>
    public static void LogUse(WebApplication app)
    {
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(Hosting));
        if (app.Services.GetService<WebCertificate>() is { } certificate)
        {
            certificate.Logger = logger;
            var current = certificate.Current;
            logger.LogInformation("HTTPS certificate {Thumbprint} ({Subject}) expires {Expires:u}", current.Thumbprint, current.Subject, current.NotAfter.ToUniversalTime());
            if (certificate.IsSelfSigned) logger.LogInformation("The HTTPS certificate is self-signed, so browsers warn about it on computers that haven't been set to trust it");
            var host = ReadAddress(app.Configuration["Address"]).IdnHost;
            if (!HttpsCertificate.HostMatches(current, host)) logger.LogWarning("The HTTPS certificate isn't for {Host}, so browsers will warn about it", host);
        }
        if (HasHttpEndpoint(app.Configuration) && !HasProxy(app.Configuration))
        {
            logger.LogWarning("There is an HTTP endpoint in the Kestrel settings.  It is refused, as HTTP is only for a reverse proxy in ReverseProxy:KnownProxies");
        }
    }

    /// <summary>Where a self-signed certificate is kept</summary>
    public static string CertificateFolder(string? setting) =>
        string.IsNullOrWhiteSpace(setting) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "DBADash", "Web") : setting;

    public static bool HasProxy(IConfiguration configuration) => configuration.GetSection("ReverseProxy:KnownProxies").GetChildren().Any();

    public static Uri ReadAddress(string? setting)
    {
        if (string.IsNullOrWhiteSpace(setting)) setting = DefaultAddress;
        // A path wouldn't do anything, so it is refused rather than ignored
        if (!Uri.TryCreate(setting.Trim(), UriKind.Absolute, out var address) || address.Scheme != Uri.UriSchemeHttps || address.PathAndQuery != "/"
            || address.Fragment.Length > 0 || address.UserInfo.Length > 0)
        {
            throw new InvalidOperationException($"Address should be what people open, such as https://dbadash.example.com or https://server1:5443, not '{setting}'.");
        }
        return address;
    }

    /// <summary>Only this computer can connect to a local address.  Otherwise every network address the computer has is used.</summary>
    internal static string ListenOn(Uri address) => address.IsLoopback ? $"https://{address.Host}:{address.Port}" : $"https://*:{address.Port}";

    /// <summary>
    /// The names the app answers to.  A site that points its own name at this server is refused, or its pages could read the app's.
    /// </summary>
    internal static IEnumerable<string> AllowedHosts(Uri address) =>
        address.IsLoopback ? [address.Host] : HttpsCertificate.GetHostNames(address.AbsoluteUri).Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The HTTPS endpoints that need the app's certificate.  Kestrel is left to it where the settings have one, for the endpoint or for all of
    /// them, as the app's would be used instead.
    /// </summary>
    private static List<string> WithoutCertificate(IConfiguration configuration) =>
        configuration.GetSection("Kestrel:Certificates:Default").GetChildren().Any() ? [] : configuration.GetSection(Endpoints).GetChildren()
            .Where(e => e["Url"]?.StartsWith("https://", StringComparison.OrdinalIgnoreCase) == true && !e.GetSection("Certificate").GetChildren().Any() && !e.GetSection("Sni").GetChildren().Any())
            .Select(e => e.Key).ToList();

    private static bool HasHttpEndpoint(IConfiguration configuration) =>
        configuration.GetSection(Endpoints).GetChildren().Any(e => e["Url"]?.StartsWith("http://", StringComparison.OrdinalIgnoreCase) == true);
}
