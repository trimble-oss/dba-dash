using DBADashWeb.Setup;
using System.Security.Cryptography.X509Certificates;

namespace DBADashWeb.Test;

/// <summary>A web server for setup to change, which isn't this computer</summary>
internal sealed class TestServer(string folder) : ISetupServer
{
    public List<string> Done { get; } = [];
    public string? Fails { get; set; }
    public ServiceState? Installed { get; set; }
    public string? Domain { get; set; } = @"DOMAIN\WEB1$";
    public string? Problem { get; set; }
    public List<int> PortsInUse { get; } = [];
    public List<CertificateChoice> Choices { get; } = [];

    public string Folder => folder;
    public string UserName => @"DOMAIN\admin";
    public string? ComputerAccount() => Domain;
    public ServiceState? Service() => Installed;
    public bool IsPortInUse(int port) => PortsInUse.Contains(port);
    public IReadOnlyList<CertificateChoice> Certificates() => Choices;

    public void InstallService(string account)
    {
        Do($"service {account}");
        Installed = new ServiceState(account, false);
    }

    public List<string> Changers { get; } = [];
    public ReplaceableFolder? ReplaceableFolder { get; set; }
    public IReadOnlyList<string> CanChangeFolder() => Changers;
    public ReplaceableFolder? CanReplaceFolder() => ReplaceableFolder;
    public void ProtectFolder() => Do("protect folder");

    public void AllowFolders(string account, string certificateFolder) => Do("folders");
    public void ProtectFile(string path, string account) => Do($"protect {Path.GetFileName(path)} {new FileInfo(path).Length > 0}");

    public bool AllowPrivateKey(X509Certificate2 certificate, string account)
    {
        Do("key");
        return true;
    }

    public void OpenFirewall(int port) => Do($"firewall {port}");

    public void RestartService()
    {
        Do("start");
        Installed = Installed! with { IsRunning = true };
    }

    public Task<string?> WaitForAnswerAsync(int port, CancellationToken token) => Task.FromResult(Problem);

    private void Do(string what)
    {
        if (what == Fails) throw new InvalidOperationException($"Can't do {what}");
        Done.Add(what);
    }
}
