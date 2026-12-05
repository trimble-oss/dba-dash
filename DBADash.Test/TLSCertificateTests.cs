using DBADash;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

namespace DBADash.Test
{
    /// <summary>Reading the certificate from a server that speaks enough TDS to start the TLS handshake</summary>
    [TestClass]
    public class TLSCertificateTests
    {
        private const byte EncryptionOn = 1;
        private const byte EncryptionNotSupported = 2;

        [TestMethod]
        [DataRow("server", "server", null)]
        [DataRow("server.domain.com,1435", "server.domain.com", 1435)]
        [DataRow(@"server\instance", "server", null)]
        [DataRow(@"tcp:server\instance, 1435", "server", 1435)]
        [DataRow(".", "localhost", null)]
        [DataRow(@"(local)\instance", "localhost", null)]
        [DataRow("lpc:.", "localhost", null)]
        [DataRow("fe80::1,1433", "fe80::1", 1433)]
        public void ParseDataSource(string dataSource, string host, int? port)
        {
            Assert.AreEqual((host, port), TLSCertificateCollector.ParseDataSource(dataSource));
        }

        [TestMethod]
        [DataRow(".", "tcp:.")]
        [DataRow(@"lpc:server\instance", @"tcp:server\instance")]
        [DataRow("tcp:server,1435", "tcp:server,1435")]
        [DataRow(@"np:\\server\pipe\sql\query", null)]
        [DataRow(@"(localdb)\MSSQLLocalDB", null)]
        public void ToTcpDataSource(string dataSource, string? expected)
        {
            Assert.AreEqual(expected, TLSCertificateCollector.ToTcpDataSource(dataSource));
        }

        [TestMethod]
        [DataRow(1433, 1433)]
        [DataRow(32767, 32767)]
        [DataRow(-15413, 50123)] // A named instance's dynamic port
        [DataRow(-1, 65535)]
        [DataRow(50123, 50123)] // If CONNECTIONPROPERTY is fixed
        public void ToPort(int localTcpPort, int expected)
        {
            Assert.AreEqual(expected, TLSCertificateCollector.ToPort(localTcpPort));
        }

        private static readonly IPAddress Listener =IPAddress.Parse("10.0.0.10");
        private static readonly IPAddress Secondary = IPAddress.Parse("10.0.0.12");
        private static readonly IPAddress Internal = IPAddress.Parse("172.17.0.2");

        [TestMethod]
        public void ChooseTarget_ServerAddressIsTheHosts()
        {
            Assert.AreEqual((Listener, 1435), TLSCertificateCollector.ChooseTarget([Listener, IPAddress.Parse("10.1.0.10")], 1435, Listener, 1433, false));
            Assert.AreEqual((Listener, 1433), TLSCertificateCollector.ChooseTarget([Listener], null, Listener, 1433, true));
        }

        [TestMethod]
        public void ChooseTarget_ReadOnlyRoutedToASecondary()
        {
            // The listener's port is in the data source, but the secondary's routing URL can be on another
            Assert.AreEqual((Secondary, 1450), TLSCertificateCollector.ChooseTarget([Listener], 1433, Secondary, 1450, true));
        }

        [TestMethod]
        public void ChooseTarget_ServerAddressIsntTheOneClientsUse()
        {
            // NAT or a container: the host name and its published port
            Assert.AreEqual(((IPAddress?)null, 14330), TLSCertificateCollector.ChooseTarget([Listener], 14330, Internal, 1433, false));
        }

        [TestMethod]
        public void ChooseTarget_Alias()
        {
            Assert.AreEqual((Internal, 1433), TLSCertificateCollector.ChooseTarget(null, null, Internal, 1433, false));
        }

        [TestMethod]
        public void ChooseTarget_NotTcpEndpoint()
        {
            Assert.AreEqual(((IPAddress?)null, 1433), TLSCertificateCollector.ChooseTarget([], null, null, null, false));
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task ReadsTheConfiguredCertificate(bool strict)
        {
            // Expired, as one that's been missed is still reported
            using var certificate = CreateCertificate("CN=sql01.example.com", DateTimeOffset.UtcNow.AddDays(-400), DateTimeOffset.UtcNow.AddDays(-5));
            using var read = await ReadFromServerAsync(certificate, strict, EncryptionOn);

            Assert.IsNotNull(read);
            Assert.AreEqual(certificate.Thumbprint, read.Thumbprint);
            var row = TLSCertificateCollector.ToTable(read).Rows[0];
            Assert.AreEqual("CN=sql01.example.com", row["Subject"]);
            Assert.AreEqual(certificate.NotAfter.ToUniversalTime(), row["ValidTo"]);
            Assert.AreEqual(false, row["IsSelfGenerated"]);
            Assert.AreEqual(DBNull.Value, row["UnavailableReason"]);
        }

        [TestMethod]
        public void CertificateGeneratedBySQLServerIsRecognised()
        {
            using var certificate = CreateCertificate(TLSCertificateReader.SelfGeneratedSubject, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddYears(30));
            Assert.AreEqual(true, TLSCertificateCollector.ToTable(certificate).Rows[0]["IsSelfGenerated"]);
        }

        [TestMethod]
        public async Task EncryptionNotSupportedHasNoCertificate()
        {
            Assert.IsNull(await ReadFromServerAsync(null, strict: false, EncryptionNotSupported));
        }

        private static async Task<X509Certificate2?> ReadFromServerAsync(X509Certificate2? certificate, bool strict, byte encryption)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var server = ServeAsync(listener, certificate, strict, encryption, timeout.Token);
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                var read = await TLSCertificateReader.ReadAsync("localhost", IPAddress.Loopback, port, strict, timeout.Token);
                await server;
                return read;
            }
            finally
            {
                listener.Stop();
            }
        }

        private static async Task ServeAsync(TcpListener listener, X509Certificate2? certificate, bool strict, byte encryption, CancellationToken cancellationToken)
        {
            using var client = await listener.AcceptTcpClientAsync(cancellationToken);
            Stream stream = client.GetStream();
            if (!strict)
            {
                await TLSCertificateReader.ReadPacketAsync(stream, cancellationToken);
                // VERSION then ENCRYPTION, as SQL Server replies
                await TLSCertificateReader.WritePacketsAsync(stream, new byte[] { 0, 0, 11, 0, 6, 1, 0, 17, 0, 1, 0xFF, 16, 0, 0, 0, 0, 0, encryption }, cancellationToken);
                if (certificate == null) return;
                stream = new TLSCertificateReader.PreLoginStream(stream);
            }
            await using var ssl = new SslStream(stream);
            try
            {
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    ApplicationProtocols = strict ? [new SslApplicationProtocol("tds/8.0")] : null
                }, cancellationToken);
                // TLS 1.3 completes on the server before the client has checked the certificate
                await ssl.ReadExactlyAsync(new byte[1], cancellationToken);
            }
            catch (Exception ex) when (ex is AuthenticationException or IOException)
            {
                // The client ends the handshake once it has the certificate
            }
        }

        private static X509Certificate2 CreateCertificate(string subject, DateTimeOffset notBefore, DateTimeOffset notAfter)
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var created = request.CreateSelfSigned(notBefore, notAfter);
            // Windows can't use an ephemeral key as a server
            return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null);
        }
    }
}