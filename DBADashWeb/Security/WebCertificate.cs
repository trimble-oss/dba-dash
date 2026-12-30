using DBADash;
using System.Security.Cryptography.X509Certificates;

namespace DBADashWeb.Security;

/// <summary>
/// The certificate for HTTPS: the one named in the settings, or a self-signed one.  It is checked while the app runs, so a renewed certificate
/// is used without a restart.
/// </summary>
public sealed class WebCertificate
{
    public const string PfxFileName = "web-https.pfx";
    /// <summary>The self-signed certificate without its key, to deploy to the computers that should trust it</summary>
    public const string PublicFileName = "web-https.cer";
    private static readonly TimeSpan CheckEvery = TimeSpan.FromHours(1);

    private readonly string address;
    private readonly string? name;
    private readonly string folder;
    private readonly TimeProvider time;
    private readonly Lock checking = new();
    private X509Certificate2 current;
    private DateTimeOffset nextCheck;

    /// <param name="address">What people open, which a self-signed certificate is made for</param>
    /// <param name="setting">A thumbprint or the name the certificate is for.  Blank for a self-signed certificate.</param>
    /// <param name="folder">Where the self-signed certificate is kept</param>
    public WebCertificate(string address, string? setting, string folder, TimeProvider time)
    {
        this.address = address;
        this.folder = folder;
        this.time = time;
        setting = setting?.Trim();
        IsSelfSigned = string.IsNullOrEmpty(setting);
        if (IsSelfSigned)
        {
            current = SelfSigned();
        }
        else if (HttpsCertificate.NormalizeThumbprint(setting!) is { Length: 40 } thumbprint && thumbprint.All(char.IsAsciiHexDigit))
        {
            current = HttpsCertificate.LoadFromLocalMachineStore(thumbprint);
        }
        else
        {
            name = setting;
            current = FromStore();
        }
        nextCheck = time.GetUtcNow() + CheckEvery;
    }

    public bool IsSelfSigned { get; }

    /// <summary>Set once the app has a log</summary>
    public ILogger? Logger { get; set; }

    public X509Certificate2 Current
    {
        get
        {
            // One connection does the check, while others carry on with the certificate there is
            if (time.GetUtcNow() < nextCheck || !checking.TryEnter()) return current;
            try
            {
                nextCheck = time.GetUtcNow() + CheckEvery;
                Renew();
            }
            catch (Exception ex)
            {
                Logger?.LogError(ex, "The HTTPS certificate can't be checked for a newer one.  {Thumbprint} is still used, which expires {Expires:u}", current.Thumbprint, current.NotAfter.ToUniversalTime());
            }
            finally
            {
                checking.Exit();
            }
            return current;
        }
    }

    private void Renew()
    {
        X509Certificate2 found;
        if (IsSelfSigned)
        {
            if (!HttpsCertificate.ShouldRenew(current, address, time.GetUtcNow(), HttpsCertificate.RenewWithin)) return;
            found = SelfSigned();
        }
        else if (name != null)
        {
            found = FromStore();
        }
        else
        {
            return; // A thumbprint is only ever one certificate
        }
        if (found.Thumbprint == current.Thumbprint)
        {
            found.Dispose();
            return;
        }
        // The old one isn't disposed, as connections could still be starting with it
        current = found;
        Logger?.LogInformation("The HTTPS certificate is now {Thumbprint}, which expires {Expires:u}", found.Thumbprint, found.NotAfter.ToUniversalTime());
    }

    private X509Certificate2 FromStore() => HttpsCertificate.FindInStore(name!, time.GetUtcNow())
        ?? throw new InvalidOperationException($"There is no certificate for '{name}' in the Personal certificate store that can be used for HTTPS.  It has to be in date and have its private key.  Leave Certificate blank for a self-signed certificate.");

    private X509Certificate2 SelfSigned()
    {
        try
        {
            var certificate = HttpsCertificate.LoadOrCreateSelfSigned("DBA Dash Web", PfxFileName, address, folder, time.GetUtcNow());
            File.WriteAllBytes(Path.Combine(folder, PublicFileName), certificate.Export(X509ContentType.Cert));
            return certificate;
        }
        catch (UnauthorizedAccessException ex)
        {
            // The folder is only for the account that made it, so this is what happens when the app is run as a different one
            throw new InvalidOperationException($"{Environment.UserName} can't use {folder}, where the HTTPS certificate is kept.  Give this account full control of the folder, or delete the folder to have a new certificate created.", ex);
        }
    }
}
