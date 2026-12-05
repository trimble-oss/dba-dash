using System;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

namespace DBADash
{
    /// <summary>
    /// Reads the certificate SQL Server presents to encrypt connections, by starting the TLS handshake a client would and stopping
    /// once the certificate arrives.  There's no login, and it's the certificate in use: one that's been renewed but not loaded yet
    /// (it takes a restart) isn't reported as if it was.  T-SQL doesn't expose the certificate's expiry.
    /// </summary>
    public static class TLSCertificateReader
    {
        /// <summary>Subject of the certificate SQL Server generates at startup when it doesn't have one to use</summary>
        public const string SelfGeneratedSubject = "CN=SSL_Self_Signed_Fallback";

        private const byte PreLoginPacketType = 0x12;
        private const byte EndOfMessage = 0x01;
        private const int PacketHeaderLength = 8;
        private const int MaxPacketLength = 4096;

        private const byte EncryptionToken = 0x01;
        private const byte TerminatorToken = 0xFF;
        private const byte EncryptionNotSupported = 0x02;

        /// <summary>PRELOGIN options: token, offset &amp; length (big endian) of each, then their values.  Asks for an encrypted connection.</summary>
        private static readonly byte[] PreLogin =
        {
            0x00, 0, 26, 0, 6, // VERSION
            EncryptionToken, 0, 32, 0, 1,
            0x02, 0, 33, 0, 1, // INSTOPT
            0x03, 0, 34, 0, 4, // THREADID
            0x04, 0, 38, 0, 1, // MARS
            TerminatorToken,
            11, 0, 8, 52, 0, 0,
            1, // ENCRYPT_ON
            0,
            0, 0, 0, 0,
            0
        };

        /// <param name="host">Host name, used as the server name in the handshake</param>
        /// <param name="address">Address to connect to.  Null to connect to the host name.</param>
        /// <param name="port">TCP port of the instance</param>
        /// <param name="strict">
        /// Strict encryption (TDS 8.0), where TLS starts before TDS.  Only for connections that use it: an instance that doesn't have a
        /// certificate it can use for strict connections logs a severity 20 error.
        /// </param>
        /// <param name="cancellationToken">Cancels the read</param>
        /// <returns>The certificate, or null if the instance doesn't support encryption</returns>
        public static async Task<X509Certificate2> ReadAsync(string host, IPAddress address, int port, bool strict, CancellationToken cancellationToken)
        {
            using var client = new TcpClient();
            if (address == null)
            {
                await client.ConnectAsync(host, port, cancellationToken);
            }
            else
            {
                await client.ConnectAsync(address, port, cancellationToken);
            }

            Stream transport = client.GetStream();
            if (!strict)
            {
                await WritePacketsAsync(transport, PreLogin, cancellationToken);
                if (!IsEncryptionSupported(await ReadPacketAsync(transport, cancellationToken))) return null;
                transport = new PreLoginStream(transport); // The handshake is sent inside PRELOGIN packets
            }

            X509Certificate2 certificate = null;
            await using var ssl = new SslStream(transport, leaveInnerStreamOpen: true);
            var options = new SslClientAuthenticationOptions
            {
                TargetHost = host,
                // Not validated: nothing is sent to the server, and an expired or untrusted certificate is what we're here to report.
                // Returning false ends the handshake, the same as a client that doesn't trust the certificate.
                RemoteCertificateValidationCallback = (_, presented, _, _) =>
                {
                    if (presented != null) certificate = X509CertificateLoader.LoadCertificate(presented.GetRawCertData());
                    return false;
                }
            };
            if (strict)
            {
                options.ApplicationProtocols = [new SslApplicationProtocol("tds/8.0")];
            }
            try
            {
                await ssl.AuthenticateAsClientAsync(options, cancellationToken);
            }
            catch (AuthenticationException) when (certificate != null)
            {
                // Expected - see RemoteCertificateValidationCallback
            }
            return certificate ?? throw new IOException($"{host},{port} didn't present a certificate");
        }

        private static bool IsEncryptionSupported(byte[] preLoginResponse)
        {
            for (var i = 0; i + 4 < preLoginResponse.Length && preLoginResponse[i] != TerminatorToken; i += 5)
            {
                if (preLoginResponse[i] != EncryptionToken) continue;
                var offset = BinaryPrimitives.ReadUInt16BigEndian(preLoginResponse.AsSpan(i + 1));
                return offset < preLoginResponse.Length && preLoginResponse[offset] != EncryptionNotSupported;
            }
            throw new InvalidDataException("The server's response to PRELOGIN doesn't have an encryption option");
        }

        internal static async Task WritePacketsAsync(Stream stream, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
        {
            byte packetID = 1;
            while (true)
            {
                var length = Math.Min(payload.Length, MaxPacketLength - PacketHeaderLength);
                var packet = new byte[length + PacketHeaderLength];
                packet[0] = PreLoginPacketType;
                packet[1] = length == payload.Length ? EndOfMessage : (byte)0;
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)packet.Length);
                packet[6] = packetID++;
                payload[..length].CopyTo(packet.AsMemory(PacketHeaderLength));
                await stream.WriteAsync(packet, cancellationToken);
                payload = payload[length..];
                if (payload.IsEmpty) return;
            }
        }

        internal static async Task<byte[]> ReadPacketAsync(Stream stream, CancellationToken cancellationToken)
        {
            var header = new byte[PacketHeaderLength];
            await stream.ReadExactlyAsync(header, cancellationToken);
            var length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2)) - PacketHeaderLength;
            if (length < 0) throw new InvalidDataException("Invalid TDS packet length");
            var payload = new byte[length];
            await stream.ReadExactlyAsync(payload, cancellationToken);
            return payload;
        }

        /// <summary>Carries the TLS handshake in PRELOGIN packets, as TDS 7.x does</summary>
        internal sealed class PreLoginStream(Stream inner) : Stream
        {
            private ReadOnlyMemory<byte> unread;

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (buffer.IsEmpty) return 0; // A zero byte read waits for data, which the next read does anyway
                while (unread.IsEmpty)
                {
                    unread = await ReadPacketAsync(inner, cancellationToken);
                }
                var count = Math.Min(buffer.Length, unread.Length);
                unread[..count].CopyTo(buffer);
                unread = unread[count..];
                return count;
            }

            public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (!buffer.IsEmpty) await WritePacketsAsync(inner, buffer, cancellationToken);
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

            public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

            public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

            public override void Flush() => inner.Flush();

            public override bool CanRead => true;
            public override bool CanWrite => true;
            public override bool CanSeek => false;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }
}
