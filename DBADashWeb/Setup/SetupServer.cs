using DBADash;
using DBADashWeb.Security;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Authentication;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.ServiceProcess;

namespace DBADashWeb.Setup;

/// <summary>A certificate that could be used for HTTPS</summary>
/// <param name="Names">What it is for</param>
public sealed record CertificateChoice(string Thumbprint, string Names, DateTime Expires, X509Certificate2 Certificate)
{
    /// <summary>What to have in the settings.  By name where possible, so that a renewed certificate takes over from this one.</summary>
    public string Setting(string host) => HttpsCertificate.HostMatches(Certificate, host) ? host : Thumbprint;
}

public sealed record ServiceState(string Account, bool IsRunning);

/// <param name="By">Who can</param>
public sealed record ReplaceableFolder(string Folder, IReadOnlyList<string> By);

/// <summary>What setup does to the computer.  Apart from the rest of it, so that can be tried without changing a computer.</summary>
public interface ISetupServer
{
    /// <summary>Where the app is, with its settings</summary>
    string Folder { get; }
    /// <summary>Who is running setup</summary>
    string UserName { get; }
    /// <summary>DOMAIN\COMPUTER$, or null when the computer isn't in a domain</summary>
    string? ComputerAccount();
    ServiceState? Service();
    bool IsPortInUse(int port);
    IReadOnlyList<CertificateChoice> Certificates();
    /// <summary>Installs the service, or changes the one there is</summary>
    void InstallService(string account);
    /// <summary>The everyday users who can change the program's files</summary>
    IReadOnlyList<string> CanChangeFolder();
    /// <summary>A folder that the program is in, or its own, that everyday users can rename or delete, so they could put another in its place.  Null if there isn't one</summary>
    ReplaceableFolder? CanReplaceFolder();
    /// <summary>Stops everyday users from changing the program's files.  They can still read them.</summary>
    void ProtectFolder();
    void AllowFolders(string account, string certificateFolder);
    /// <summary>Only administrators can read or change a file, and the service can read it</summary>
    void ProtectFile(string path, string account);
    /// <summary>Lets the service use a certificate's private key</summary>
    /// <returns>False if that has to be done in the Certificates console</returns>
    bool AllowPrivateKey(X509Certificate2 certificate, string account);
    void OpenFirewall(int port);
    void RestartService();
    /// <summary>Waits for the app to answer</summary>
    /// <returns>What went wrong, or null</returns>
    Task<string?> WaitForAnswerAsync(int port, CancellationToken token);
}

[SupportedOSPlatform("windows")]
public sealed class SetupServer : ISetupServer
{
    private const string FirewallRule = "DBA Dash Web";
    private static readonly SecurityIdentifier System = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static string Program => Path.Combine(AppContext.BaseDirectory, "DBADashWeb.exe");

    public string Folder => AppContext.BaseDirectory;

    public string UserName => WindowsIdentity.GetCurrent().Name;

    public string? ComputerAccount()
    {
        try
        {
            return WindowsAccounts.Find(Environment.MachineName + "$")?.Name;
        }
        catch (Win32Exception)
        {
            return null;
        }
    }

    public ServiceState? Service() => ServiceTools.GetServiceInfoFromName(SetupAnswers.ServiceName) is { } service
        ? new ServiceState(service.AccountName, ServiceTools.IsServiceRunning(SetupAnswers.ServiceName)) : null;

    public bool IsPortInUse(int port) => IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(l => l.Port == port);

    public IReadOnlyList<CertificateChoice> Certificates()
    {
        using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        var now = DateTime.UtcNow;
        return store.Certificates.Where(c => c.NotBefore.ToUniversalTime() <= now && c.NotAfter.ToUniversalTime() > now && HttpsCertificate.SelectServerCertificate([c]) != null)
            .Select(c => new CertificateChoice(c.Thumbprint, Names(c), c.NotAfter, c)).OrderBy(c => c.Names, StringComparer.OrdinalIgnoreCase).ThenByDescending(c => c.Expires).ToList();
    }

    private static string Names(X509Certificate2 certificate)
    {
        var names = certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>().SelectMany(e => e.EnumerateDnsNames()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return names.Count > 0 ? string.Join(", ", names) : certificate.GetNameInfo(X509NameType.SimpleName, false);
    }

    public void InstallService(string account)
    {
        var program = $"\"{Program}\"";
        if (Service() is { } service)
        {
            // The program too, as this can be a newer version in another folder
            Run("sc.exe", "config", SetupAnswers.ServiceName, "binPath=", program);
            if (string.Equals(service.Account, account, StringComparison.OrdinalIgnoreCase)) return;
            AllowSignIn(account);
            Run("sc.exe", "config", SetupAnswers.ServiceName, "obj=", account);
            return;
        }
        AllowSignIn(account);
        Run("sc.exe", "create", SetupAnswers.ServiceName, "binPath=", program, "start=", "delayed-auto", "obj=", account, "DisplayName=", "DBA Dash Web");
        Run("sc.exe", "description", SetupAnswers.ServiceName, "The web version of DBA Dash.  https://dbadash.com");
        Run("sc.exe", "failure", SetupAnswers.ServiceName, "reset=", "86400", "actions=", "restart/60000/restart/60000//60000");
    }

    /// <summary>The service's own account has this already</summary>
    private static void AllowSignIn(string account)
    {
        if (!account.StartsWith("NT ", StringComparison.OrdinalIgnoreCase)) LsaUtility.GrantLogOnAsService(account);
    }

    public IReadOnlyList<string> CanChangeFolder() => FolderRights.WritableBy(Folder);

    public ReplaceableFolder? CanReplaceFolder() => FolderRights.Replaceable(Folder);

    public void ProtectFolder() => FolderRights.Protect(Folder, Administrators);

    public void AllowFolders(string account, string certificateFolder)
    {
        var service = Sid(account);
        Allow(new DirectoryInfo(Folder), service, FileSystemRights.ReadAndExecute);
        Allow(Directory.CreateDirectory(Path.Combine(Folder, "Logs")), service, FileSystemRights.Modify);

        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        security.SetOwner(Administrators);
        foreach (var identity in new[] { System, Administrators, service }) security.AddAccessRule(Rule(identity, FileSystemRights.FullControl));
        Directory.CreateDirectory(certificateFolder).SetAccessControl(security);
        // Ones made when the app ran as another account
        foreach (var file in new DirectoryInfo(certificateFolder).GetFiles("web-https.*"))
        {
            var own = new FileSecurity();
            own.SetOwner(Administrators);
            own.SetAccessRuleProtection(false, false);
            file.SetAccessControl(own);
        }
    }

    private static void Allow(DirectoryInfo folder, SecurityIdentifier identity, FileSystemRights rights)
    {
        var security = folder.GetAccessControl(AccessControlSections.Access);
        security.AddAccessRule(Rule(identity, rights));
        folder.SetAccessControl(security);
    }

    private static FileSystemAccessRule Rule(SecurityIdentifier identity, FileSystemRights rights) =>
        new(identity, rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow);

    public void ProtectFile(string path, string account)
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new FileSystemAccessRule(System, FileSystemRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(Administrators, FileSystemRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(Sid(account), FileSystemRights.Read, AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(security);
    }

    public bool AllowPrivateKey(X509Certificate2 certificate, string account)
    {
        var data = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        return AllowPrivateKey(certificate, Sid(account), [Path.Combine(data, @"Microsoft\Crypto\Keys"), Path.Combine(data, @"Microsoft\Crypto\RSA\MachineKeys")]);
    }

    /// <summary>A key that Windows keeps in a file can be read by whoever can read the file.  Others, such as in a TPM, aren't in the folders.</summary>
    internal static bool AllowPrivateKey(X509Certificate2 certificate, SecurityIdentifier account, IEnumerable<string> folders)
    {
        using AsymmetricAlgorithm? key = (AsymmetricAlgorithm?)certificate.GetRSAPrivateKey() ?? certificate.GetECDsaPrivateKey();
        var name = key switch
        {
            RSACng rsa => rsa.Key.UniqueName,
            ECDsaCng ecdsa => ecdsa.Key.UniqueName,
            RSACryptoServiceProvider rsa => rsa.CspKeyContainerInfo.UniqueKeyContainerName,
            _ => null
        };
        if (string.IsNullOrEmpty(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        if (folders.Select(f => new FileInfo(Path.Combine(f, name))).FirstOrDefault(f => f.Exists) is not { } file) return false;
        var security = file.GetAccessControl(AccessControlSections.Access);
        security.AddAccessRule(new FileSystemAccessRule(account, FileSystemRights.Read, AccessControlType.Allow));
        file.SetAccessControl(security);
        return true;
    }

    public void OpenFirewall(int port)
    {
        // Rather than have one more for each time setup is run
        Run("netsh.exe", [1], "advfirewall", "firewall", "delete", "rule", $"name={FirewallRule}");
        Run("netsh.exe", "advfirewall", "firewall", "add", "rule", $"name={FirewallRule}", "dir=in", "action=allow", "protocol=TCP", $"localport={port}", $"program={Program}", "profile=domain,private");
    }

    public void RestartService()
    {
        using var service = new ServiceController(SetupAnswers.ServiceName);
        if (service.Status is not (ServiceControllerStatus.Stopped or ServiceControllerStatus.StopPending)) service.Stop();
        service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(60));
        try
        {
            service.Start();
        }
        catch (InvalidOperationException ex) when (ex.InnerException is Win32Exception { NativeErrorCode: 1053 } && LastError(Path.Combine(Folder, "Logs")) is { } problem)
        {
            // Windows only says that the service didn't respond in time, even when it stopped straight away
            throw new InvalidOperationException("It stopped as it started: " + problem);
        }
    }

    public async Task<string?> WaitForAnswerAsync(int port, CancellationToken token)
    {
        for (var tries = 0; tries < 45; tries++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), token);
            if (await AnswersAsync(port, token)) return null;
            if (tries > 5 && Service() is { IsRunning: false }) break;
        }
        return LastError(Path.Combine(Folder, "Logs")) ?? "The service didn't answer.  The Logs folder and the Windows event log might say why.";
    }

    /// <summary>Whether something there speaks HTTPS.  Nothing is sent to it, and the certificate it has is for people's browsers to check.</summary>
    internal static async Task<bool> AnswersAsync(int port, CancellationToken token)
    {
        try
        {
            using var client = new TcpClient();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(5));
            await client.ConnectAsync("localhost", port, limit.Token);
            await using var stream = new SslStream(client.GetStream());
            await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost", RemoteCertificateValidationCallback = (_, _, _, _) => true }, limit.Token);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or IOException or AuthenticationException || ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>Why the app stopped, from its newest log</summary>
    internal static string? LastError(string logs)
    {
        try
        {
            if (new DirectoryInfo(logs).GetFiles("DBADashWeb-log-*.json").MaxBy(f => f.LastWriteTimeUtc) is not { } log || log.LastWriteTimeUtc < DateTime.UtcNow.AddMinutes(-2)) return null;
            using var reader = new StreamReader(new FileStream(log.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            string? found = null;
            while (reader.ReadLine() is { } line)
            {
                if (!line.Contains("\"Fatal\"", StringComparison.Ordinal)) continue; // There can be a lot of others
                using var entry = global::System.Text.Json.JsonDocument.Parse(line);
                if (entry.RootElement.TryGetProperty("@l", out var level) && level.GetString() == "Fatal"
                    // The log has the whole day in it
                    && entry.RootElement.TryGetProperty("@t", out var at) && at.TryGetDateTimeOffset(out var time) && time > DateTimeOffset.UtcNow.AddMinutes(-2)) found = entry.RootElement.TryGetProperty("@x", out var error) ? error.GetString() : entry.RootElement.GetProperty("@m").GetString();
            }
            if (found?.Split('\n')[0].Trim() is not { Length: > 0 } first) return null;
            return first.Split(": ", 2) is [var type, var message] && type.EndsWith("Exception", StringComparison.Ordinal) ? message : first;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or global::System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static SecurityIdentifier Sid(string account) => (SecurityIdentifier)new NTAccount(account).Translate(typeof(SecurityIdentifier));

    private static void Run(string program, params string[] arguments) => Run(program, [], arguments);

    /// <param name="alsoFine">Exit codes other than 0 that aren't a failure</param>
    private static void Run(string program, int[] alsoFine, params string[] arguments)
    {
        // From the system folder, so that nothing with the same name is run instead
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, program), arguments) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0 && !alsoFine.Contains(process.ExitCode)) throw new InvalidOperationException($"{program} {arguments[0]} failed: {output.Trim()}");
    }
}
