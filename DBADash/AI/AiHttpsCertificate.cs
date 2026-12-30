#nullable enable
using System;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace DBADash
{
    /// <summary>
    /// HTTPS certificate for the shared AI service.
    ///
    /// With no certificate selected, the service creates a self-signed certificate and keeps it next
    /// to the application. GUI clients accept that certificate when its thumbprint matches the value
    /// registered in the repository. A certificate chosen from the Local Computer Personal store is
    /// used instead, and clients also accept it when Windows trusts it and the name matches.
    /// </summary>
    public static class AiHttpsCertificate
    {
        public const string PfxFileName = "ai-https.pfx";
        public const string PasswordFileName = "ai-https.pfx.password";

        /// <summary>
        /// In-memory configuration key set once the process has chosen the certificate it is serving.
        /// Registration writes this thumbprint to the repository.
        /// </summary>
        public const string ActiveThumbprintConfigurationKey = "Security:ActiveCertificateThumbprint";

        /// <summary>
        /// Accepts a certificate Windows already trusts, including a matching host name.
        /// Otherwise accepts only the certificate whose thumbprint was registered for this service.
        /// </summary>
        public static bool IsTrustedOrPinned(SslPolicyErrors errors, string? presentedThumbprint, string? pinnedThumbprint)
        {
            if (errors == SslPolicyErrors.None)
                return true;
            if (string.IsNullOrWhiteSpace(presentedThumbprint) || string.IsNullOrWhiteSpace(pinnedThumbprint))
                return false;
            return string.Equals(
                HttpsCertificate.NormalizeThumbprint(presentedThumbprint),
                HttpsCertificate.NormalizeThumbprint(pinnedThumbprint),
                StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// True when <paramref name="serviceUrl"/> is HTTPS on an explicit port other than the port this
        /// service listens on. Before shared mode defaulted to HTTPS, that meant TLS was terminated by
        /// a reverse proxy in front of an HTTP listener. Used only when HTTPS is not set explicitly.
        /// </summary>
        public static bool IsTlsTerminatedUpstream(string? serviceUrl, int listenPort)
        {
            if (!Uri.TryCreate(serviceUrl?.Trim(), UriKind.Absolute, out var uri)
                || !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                return false;
            // Registration replaces a missing port with the listen port, so only an explicit port can differ.
            var hasExplicitPort = serviceUrl!.Contains($":{uri.Port}", StringComparison.OrdinalIgnoreCase);
            return hasExplicitPort && uri.Port != listenPort;
        }

        /// <summary>
        /// Loads the configured store certificate, or the self-signed certificate for <paramref name="serviceUrl"/>.
        /// A configured thumbprint that cannot be used fails rather than silently substituting another certificate.
        /// </summary>
        public static X509Certificate2 LoadForService(string? configuredThumbprint, string serviceUrl, string storageDirectory)
        {
            if (!string.IsNullOrWhiteSpace(configuredThumbprint))
                return HttpsCertificate.LoadFromLocalMachineStore(configuredThumbprint);
            return HttpsCertificate.LoadOrCreateSelfSigned("DBA Dash AI", PfxFileName, serviceUrl, storageDirectory, DateTimeOffset.UtcNow);
        }
    }
}
