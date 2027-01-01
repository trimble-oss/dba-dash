using System.Diagnostics;
using System.IO.Compression;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DBADashWeb.Test;

/// <summary>
/// Runs UpgradeDBADash.ps1 in a folder like the web app's, with a release that has already been downloaded.  Services and the installed
/// runtimes are stand-ins, so nothing on this computer is stopped or started.
/// </summary>
[TestClass]
public class UpgradeScriptTests
{
    private const string AspNetCore = "Microsoft.AspNetCore.App 10.0.1 [C:\\dotnet]";
    private const string Desktop = "Microsoft.WindowsDesktop.App 10.0.1 [C:\\dotnet]";
    private const string Tag = "99.1.0";

    private string _folder = null!;

    [TestInitialize]
    public void CreateFolder()
    {
        _folder = Path.Combine(Path.GetTempPath(), "DBADashWebUpgrade_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(_folder, "Logs"));
        File.Copy(typeof(WebHost).Assembly.Location, Path.Combine(_folder, "DBADashWeb.dll"));
        File.WriteAllText(Path.Combine(_folder, "DBADashWeb.exe"), "old");
        File.WriteAllText(Path.Combine(_folder, "Removed.dll"), "old");
        File.WriteAllText(Path.Combine(_folder, "appsettings.local.json"), "mine");

        using var zip = ZipFile.Open(Path.Combine(_folder, $"DBADash_Web_{Tag}.zip"), ZipArchiveMode.Create);
        foreach (var name in new[] { "DBADashWeb.exe", "wwwroot/app.css" })
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open());
            writer.Write("new");
        }
    }

    [TestCleanup]
    public void DeleteFolder() => Directory.Delete(_folder, true);

    [TestMethod]
    [DataRow("Running", true)]
    [DataRow("Stopped", false)]
    public void WebApp_IsReplaced_AndItsServiceIsLeftAsItWas(string status, bool restarted)
    {
        var (exitCode, output) = Upgrade(status, AspNetCore);

        Assert.AreEqual(0, exitCode, output);
        Assert.AreEqual("new", Read("DBADashWeb.exe"), output);
        Assert.AreEqual("new", Read("wwwroot\\app.css"), output);
        Assert.AreEqual("mine", Read("appsettings.local.json"), "The settings are kept");
        Assert.IsFalse(File.Exists(Path.Combine(_folder, "Removed.dll")), "-Clean removes what isn't in the release");
        Assert.IsTrue(Directory.Exists(Path.Combine(_folder, "Logs")), "The service can't make the folder again");
        // The stand-in for stopping the service reads the file, to show that nothing was replaced before it
        Assert.AreEqual(restarted, output.Contains("STOP WebService old"), output);
        Assert.AreEqual(restarted, output.Contains("START WebService new"), output);
    }

    [TestMethod]
    public void NewVersionsScript_TakesOver()
    {
        // Something the installed script can't know about.  It would have refused, as there is no ASP.NET Core
        AddToRelease("""
            Param([switch]$Clean, [string]$Tag, [switch]$ForceUpgrade, [string]$Repo, [switch]$NonInteractive, [switch]$HandedOver, [string]$New)
            Write-Host "NEW $Tag $Repo $Clean $ForceUpgrade $NonInteractive $HandedOver in $(Get-Location)"
            throw ".NET 11 is needed"
            """);

        var (exitCode, output) = Upgrade("Running", Desktop);

        Assert.AreNotEqual(0, exitCode, output);
        StringAssert.Contains(output, $"NEW {Tag} trimble-oss/dba-dash True False True True in {_folder}");
        StringAssert.Contains(output, "FAILED .NET 11 is needed");
        Assert.IsFalse(output.Contains("STOP"), "The version that is there carries on running");
        Assert.AreEqual("old", Read("DBADashWeb.exe"));
        Assert.IsFalse(File.Exists(Path.Combine(_folder, $"UpgradeDBADash-{Tag}.ps1")), "It isn't left behind");
    }

    [TestMethod]
    public void HandedOverScript_DoesTheUpgradeOnce()
    {
        AddToRelease(File.ReadAllText(ScriptPath));
        File.WriteAllText(Path.Combine(_folder, "UpgradeDBADash.ps1"), "old");

        var (exitCode, output) = Upgrade("Running", AspNetCore);

        Assert.AreEqual(0, exitCode, output);
        output = output.Split("#< CLIXML")[0]; // PowerShell has the messages again in its error output
        Assert.AreEqual(1, output.Split("Continue with the upgrade script").Length - 1, output);
        Assert.AreEqual(1, output.Split("STOP WebService old").Length - 1, output);
        Assert.AreEqual(1, output.Split("START WebService new").Length - 1, output);
        Assert.AreEqual(File.ReadAllText(ScriptPath), Read("UpgradeDBADash.ps1"), "For the next upgrade");
        CollectionAssert.AreEqual(new[] { "UpgradeDBADash.ps1" }, Directory.GetFiles(_folder, "*.ps1").Select(Path.GetFileName).ToArray());
        Assert.IsEmpty(Directory.GetFiles(_folder, "*.zip"));
    }

    [TestMethod]
    public void DownloadThatDidNotFinish_ChangesNothing()
    {
        var zip = Path.Combine(_folder, $"DBADash_Web_{Tag}.zip");
        File.WriteAllBytes(zip, File.ReadAllBytes(zip)[..100]);

        var (exitCode, output) = Upgrade("Running", AspNetCore);

        Assert.AreNotEqual(0, exitCode, output);
        StringAssert.Contains(output, "Delete it and try again");
        Assert.IsFalse(output.Contains("STOP"), output);
        Assert.AreEqual("old", Read("DBADashWeb.exe"));
    }

    [TestMethod]
    public void WebApp_NeedsTheAspNetCoreRuntime()
    {
        var (exitCode, output) = Upgrade("Running", Desktop);

        Assert.AreNotEqual(0, exitCode, output);
        StringAssert.Contains(output, "ASP.NET Core runtime");
        Assert.AreEqual("old", Read("DBADashWeb.exe"), "Nothing is changed");
        Assert.IsFalse(output.Contains("STOP"), output);
    }

    private void AddToRelease(string script)
    {
        using var zip = ZipFile.Open(Path.Combine(_folder, $"DBADash_Web_{Tag}.zip"), ZipArchiveMode.Update);
        using var writer = new StreamWriter(zip.CreateEntry("UpgradeDBADash.ps1").Open());
        writer.Write(script);
    }

    private static string ScriptPath => Path.Combine(FindRepositoryRoot(), "Scripts", "UpgradeDBADash.ps1");

    private string Read(string file) => File.ReadAllText(Path.Combine(_folder, file));

    private (int ExitCode, string Output) Upgrade(string serviceStatus, string runtime)
    {
        var command = $$"""
            $ProgressPreference = 'SilentlyContinue'
            function Get-CimInstance { [pscustomobject]@{ Name = 'WebService'; PathName = '"{{_folder}}\DBADashWeb.exe"' } }
            function Get-Service { [pscustomobject]@{ Status = '{{serviceStatus}}' } }
            function Stop-Service { param($Name) Write-Host "STOP $Name $(Get-Content DBADashWeb.exe)" }
            function Start-Service { param($Name) Write-Host "START $Name $(Get-Content DBADashWeb.exe)" }
            function dotnet { '{{runtime}}' }
            function Invoke-WebRequest { throw 'Nothing should be downloaded' }
            try { & '{{ScriptPath}}' -Tag {{Tag}} -Clean -NonInteractive } catch { Write-Host "FAILED $_"; exit 1 }
            """;
        var start = new ProcessStartInfo("powershell.exe") { WorkingDirectory = _folder, RedirectStandardOutput = true, RedirectStandardError = true };
        // When the tests are run from PowerShell 7 this has its modules, which Windows PowerShell can't use
        start.Environment.Remove("PSModulePath");
        foreach (var argument in new[]
                 {
                     "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand",
                     Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(command))
                 }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output + error.Result);
    }

    private static string FindRepositoryRoot()
    {
        var folder = AppContext.BaseDirectory;
        while (folder != null && !File.Exists(Path.Combine(folder, "DBADash.sln"))) folder = Path.GetDirectoryName(folder);
        return folder ?? throw new DirectoryNotFoundException("The repository's folder wasn't found");
    }
}
