using Microsoft.Data.SqlClient;
using System;
using System.Data;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

namespace DBADash
{
    /// <summary>
    /// Collects the certificate an instance uses to encrypt connections - see <see cref="TLSCertificateReader"/>.  Always returns a row:
    /// where there's no certificate to read (the instance doesn't accept TCP connections, say) it has the reason instead.
    /// </summary>
    public static class TLSCertificateCollector
    {
        public const string TableName = "TLSCertificate";
        private const int DefaultPort = 1433;
        private const int MaxTextLength = 1000;

        /// <summary>The server's end of a connection.  The address and port are null if it isn't a TCP connection.</summary>
        private sealed record ServerEndpoint(bool IsTcp, IPAddress Address, int? Port);

        public static async Task<DataTable> CollectAsync(string connectionString, int timeoutSeconds, CollectionRunMeter meter)
        {
            var builder = new SqlConnectionStringBuilder(connectionString);
            var endpoint = await GetServerEndpointAsync(connectionString, meter);
            if (!endpoint.IsTcp)
            {
                // Shared memory, when the service is on the same server as the instance.  Other clients could still be using TCP.
                var tcpDataSource = ToTcpDataSource(builder.DataSource);
                if (tcpDataSource == null) return Unavailable("The connection doesn't use TCP");
                builder.DataSource = tcpDataSource;
                builder.Pooling = false;
                try
                {
                    endpoint = await GetServerEndpointAsync(builder.ConnectionString, meter);
                }
                catch (SqlException ex) when (ex.Class >= 20) // Couldn't connect, rather than couldn't log in
                {
                    return Unavailable("The instance doesn't accept TCP connections from the DBA Dash service");
                }
            }

            var (host, port) = ParseDataSource(builder.DataSource);
            // 0 is no limit, as it is for the command timeout
            using var timeout = timeoutSeconds > 0 ? new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds)) : new CancellationTokenSource();
            var hostAddresses = await GetHostAddressesAsync(host, endpoint.Address, timeout.Token);
            var (address, targetPort) = ChooseTarget(hostAddresses, port, endpoint.Address, endpoint.Port, builder.ApplicationIntent == ApplicationIntent.ReadOnly);
            using var certificate = await TLSCertificateReader.ReadAsync(host, address, targetPort,
                builder.Encrypt == SqlConnectionEncryptOption.Strict, timeout.Token);
            return certificate == null ? Unavailable("The instance doesn't support encrypted connections") : ToTable(certificate);
        }

        private static async Task<ServerEndpoint> GetServerEndpointAsync(string connectionString, CollectionRunMeter meter)
        {
            await using var cn = new SqlConnection(connectionString);
            await cn.OpenAsync();
            await using var usage = await SessionUsageMeasurement.StartAsync(cn, meter);
            await using var cmd = new SqlCommand(@"SELECT	CAST(CONNECTIONPROPERTY('physical_net_transport') AS NVARCHAR(40)),
		CAST(CONNECTIONPROPERTY('local_net_address') AS NVARCHAR(48)),
		CAST(CONNECTIONPROPERTY('local_tcp_port') AS INT)", cn);
            await using var rdr = await cmd.ExecuteReaderAsync();
            await rdr.ReadAsync();
            var isTcp = !rdr.IsDBNull(0) && rdr.GetString(0).Equals("TCP", StringComparison.OrdinalIgnoreCase);
            var address = !rdr.IsDBNull(1) && IPAddress.TryParse(rdr.GetString(1), out var ip) ? ip : null;
            return new ServerEndpoint(isTcp, address, rdr.IsDBNull(2) ? null : ToPort(rdr.GetInt32(2)));
        }

        /// <summary>
        /// The port from CONNECTIONPROPERTY('local_tcp_port'), which is 65536 less than the port where that's over 32767: the dynamic ports
        /// named instances listen on.  A port is 16 bits, so the mask gives it back exactly.
        /// </summary>
        internal static int ToPort(int localTcpPort) => localTcpPort & 0xFFFF;

        /// <summary>The host's addresses, or null if it isn't a host name (a SQL client alias).  Not looked up where there's no server address to compare.</summary>
        private static async Task<IPAddress[]> GetHostAddressesAsync(string host, IPAddress serverAddress, CancellationToken cancellationToken)
        {
            if (serverAddress == null) return [];
            try
            {
                return await Dns.GetHostAddressesAsync(host, cancellationToken);
            }
            catch (SocketException)
            {
                return null;
            }
        }

        /// <summary>
        /// Where to read the certificate from: the server the collection's connection reached.
        /// <list type="bullet">
        /// <item>Its address where it's one of the host's: the name of an availability group listener can have addresses that are offline.</item>
        /// <item>Its address and port where a read-only connection was routed to a secondary: the host is the listener, which leads to the primary.</item>
        /// <item>Otherwise the host name (null address), where the server's own address isn't the one clients use (NAT, containers).</item>
        /// <item>Its address where the host isn't a host name (null <paramref name="hostAddresses"/>): a SQL client alias.</item>
        /// </list>
        /// The port is the data source's, where it has one, but for a routed connection.
        /// </summary>
        internal static (IPAddress Address, int Port) ChooseTarget(IPAddress[] hostAddresses, int? dataSourcePort, IPAddress serverAddress, int? serverPort, bool readOnlyIntent)
        {
            var port = dataSourcePort ?? serverPort ?? DefaultPort;
            if (serverAddress == null) return (null, port);
            if (hostAddresses == null || hostAddresses.Contains(serverAddress)) return (serverAddress, port);
            return readOnlyIntent ? (serverAddress, serverPort ?? port) : (null, port);
        }

        /// <summary>The host and port of a data source.  The port is null if it isn't specified, as for a named instance.</summary>
        public static (string Host, int? Port) ParseDataSource(string dataSource)
        {
            var host = RemoveProtocol(dataSource);
            int? port = null;
            var comma = host.IndexOf(',');
            if (comma >= 0)
            {
                if (int.TryParse(host[(comma + 1)..].Trim(), out var specified)) port = specified;
                host = host[..comma];
            }
            var instance = host.IndexOf('\\');
            if (instance >= 0) host = host[..instance];
            host = host.Trim();
            return (host is "" or "." || host.Equals("(local)", StringComparison.OrdinalIgnoreCase) ? "localhost" : host, port);
        }

        /// <summary>The data source for a TCP connection to the same instance, or null if it can't have one (LocalDB, or the path of a pipe)</summary>
        public static string ToTcpDataSource(string dataSource)
        {
            var server = RemoveProtocol(dataSource);
            return server.StartsWith(@"\\", StringComparison.Ordinal) || server.StartsWith("(localdb)", StringComparison.OrdinalIgnoreCase) ? null : "tcp:" + server;
        }

        private static string RemoveProtocol(string dataSource)
        {
            var server = (dataSource ?? string.Empty).Trim();
            foreach (var protocol in new[] { "tcp:", "np:", "lpc:", "admin:" })
            {
                if (server.StartsWith(protocol, StringComparison.OrdinalIgnoreCase)) return server[protocol.Length..].Trim();
            }
            return server;
        }

        /// <summary>Column order is the dbo.TLSCertificate type's</summary>
        private static DataTable CreateTable()
        {
            var dt = new DataTable(TableName);
            dt.Columns.Add("Subject", typeof(string));
            dt.Columns.Add("Issuer", typeof(string));
            dt.Columns.Add("ValidFrom", typeof(DateTime));
            dt.Columns.Add("ValidTo", typeof(DateTime));
            dt.Columns.Add("Thumbprint", typeof(string));
            dt.Columns.Add("IsSelfGenerated", typeof(bool));
            dt.Columns.Add("UnavailableReason", typeof(string));
            return dt;
        }

        private static DataTable Unavailable(string reason)
        {
            var dt = CreateTable();
            dt.Rows.Add(null, null, null, null, null, false, reason);
            return dt;
        }

        public static DataTable ToTable(X509Certificate2 certificate)
        {
            var dt = CreateTable();
            dt.Rows.Add(Truncate(certificate.Subject), Truncate(certificate.Issuer), certificate.NotBefore.ToUniversalTime(), certificate.NotAfter.ToUniversalTime(),
                certificate.Thumbprint, certificate.Subject == TLSCertificateReader.SelfGeneratedSubject, null);
            return dt;
        }

        private static string Truncate(string value) => value.Length > MaxTextLength ? value[..MaxTextLength] : value;
    }
}
