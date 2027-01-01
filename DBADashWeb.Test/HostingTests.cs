using DBADash;
using DBADashWeb.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace DBADashWeb.Test;

/// <summary>The address and certificate the app uses</summary>
[TestClass]
public class HostingTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private string folder = null!;

    [TestInitialize]
    public void Initialize() => folder = Path.Combine(AppContext.BaseDirectory, "Certificate" + Guid.NewGuid().ToString("N"));

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
    }

    [TestMethod]
    [DataRow(null, "https://localhost:5443", "localhost")]
    [DataRow("https://127.0.0.1:81", "https://127.0.0.1:81", "127.0.0.1")]
    [DataRow("https://dbadash.example.com", "https://*:443", "dbadash.example.com")]
    [DataRow(" https://server1:5443/ ", "https://*:5443", "server1")]
    public void Address_IsWhereItListensAndWhatItAnswersTo(string? setting, string listenOn, string host)
    {
        var address = Hosting.ReadAddress(setting);

        Assert.AreEqual(listenOn, Hosting.ListenOn(address));
        Assert.AreEqual(host, Hosting.AllowedHosts(address).First());
        Assert.IsFalse(Hosting.AllowedHosts(address).Any(h => h.Contains('*')));
    }

    [TestMethod]
    [DataRow("http://dbadash.example.com")]
    [DataRow("dbadash.example.com")]
    [DataRow("https://dbadash.example.com/dash")]
    [DataRow("https://*:443")]
    public void Address_HasToBeOneThatCanBeOpened(string setting) => Assert.Throws<InvalidOperationException>(() => Hosting.ReadAddress(setting));

    [TestMethod]
    public void SelfSigned_IsKeptUntilItIsAboutToExpire()
    {
        var clock = new Clock();
        var certificate = new WebCertificate("https://dbadash.example.com", " ", folder, clock);
        var first = certificate.Current.Thumbprint;

        Assert.IsTrue(certificate.IsSelfSigned);
        Assert.IsTrue(HttpsCertificate.HostMatches(certificate.Current, "dbadash.example.com"));
        Assert.AreEqual(first, new WebCertificate("https://dbadash.example.com", null, folder, clock).Current.Thumbprint, "After a restart");
        clock.Now += TimeSpan.FromDays(300);
        Assert.AreEqual(first, certificate.Current.Thumbprint);

        clock.Now += HttpsCertificate.Lifetime - TimeSpan.FromDays(310);

        Assert.AreNotEqual(first, certificate.Current.Thumbprint, "Renewed without a restart");
        using var forOthers = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(folder, WebCertificate.PublicFileName));
        Assert.AreEqual(certificate.Current.Thumbprint, forOthers.Thumbprint);
        Assert.IsFalse(forOthers.HasPrivateKey);
    }

    [TestMethod]
    [DataRow("not-there.invalid", "not-there.invalid")]
    [DataRow("00 11 22 33 44 55 66 77 88 99 00 11 22 33 44 55 66 77 88 99", "0011223344556677889900112233445566778899")]
    public void ACertificateThatIsNotThere_IsNotReplacedWithAnother(string setting, string inMessage)
    {
        var error = Assert.Throws<InvalidOperationException>(() => new WebCertificate("https://localhost", setting, folder, TimeProvider.System));

        StringAssert.Contains(error.Message, inMessage);
        Assert.IsFalse(Directory.Exists(folder));
    }

    /// <summary>The one that expires last, which is the renewed one, and never one that isn't for HTTPS</summary>
    [TestMethod]
    public async Task EndpointsWithoutACertificate_UseTheApps()
    {
        using var key = RSA.Create(2048);
        using var other = new CertificateRequest("CN=other.example", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, "other.pfx"), other.Export(X509ContentType.Pfx));
        await using var app = TestHost.Build("Server=127.0.0.1,1;Database=None;Connect Timeout=1", 0, new TestAccess(), settings: new Dictionary<string, string?>
        {
            ["Kestrel:Endpoints:Own:Url"] = "https://127.0.0.1:0", ["Kestrel:Endpoints:Own:Certificate:Path"] = Path.Combine(folder, "other.pfx"),
            ["Kestrel:Endpoints:Apps:Url"] = "https://127.0.0.1:0"
        });
        await app.StartAsync();

        var used = await Task.WhenAll(app.Urls.Select(CertificateOfAsync));

        CollectionAssert.AreEquivalent(new[] { other.Thumbprint, app.Services.GetRequiredService<WebCertificate>().Current.Thumbprint }, used);

        static async Task<string> CertificateOfAsync(string address)
        {
            var thumbprint = string.Empty;
            using var client = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, certificate, _, _) => { thumbprint = certificate!.Thumbprint; return true; } });
            using var response = await client.GetAsync(address);
            return thumbprint;
        }
    }

    [TestMethod]
    public void AmongStoreCertificates_TheLatestIsUsed()
    {
        using var one = HttpsCertificate.LoadOrCreateSelfSigned("Test", "one.pfx", "https://a.example", folder, DateTimeOffset.UtcNow.AddDays(-5));
        using var two = HttpsCertificate.LoadOrCreateSelfSigned("Test", "two.pfx", "https://a.example", folder, DateTimeOffset.UtcNow);
        using var noKey = X509CertificateLoader.LoadCertificate(two.Export(X509ContentType.Cert));

        Assert.AreSame(two, HttpsCertificate.SelectServerCertificate([one, two, noKey]));
        Assert.IsNull(HttpsCertificate.SelectServerCertificate([noKey]));
    }
}
