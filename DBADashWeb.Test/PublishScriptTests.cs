using System.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DBADashWeb.Test;

/// <summary>
/// Runs a copy of Publish-Web.ps1 in a folder like the repository.  The build and the service are stand-ins and everything is in a temporary
/// folder, so nothing on this computer is built, stopped or replaced.
/// </summary>
[TestClass]
public class PublishScriptTests
{
    // A quote, as the folders are given to another PowerShell
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "DBADash'Publish_" + Guid.NewGuid().ToString("N"));

    private string Installed => Path.Combine(_folder, "Installed");
    private string Default => Path.Combine(_folder, "DBADashBuild", "Web");

    [TestInitialize]
    public void CreateFolder()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "Scripts"));
        Directory.CreateDirectory(Path.Combine(_folder, "DBADashBuild"));
        Directory.CreateDirectory(Path.Combine(Installed, "Logs"));
        File.Copy(Path.Combine(Scripts, "Publish-Web.ps1"), Path.Combine(_folder, "Scripts", "Publish-Web.ps1"));
        File.Copy(typeof(WebHost).Assembly.Location, Path.Combine(Installed, "DBADashWeb.dll"));
        File.WriteAllText(Path.Combine(Installed, "DBADashWeb.exe"), "old");
        File.WriteAllText(Path.Combine(Installed, "appsettings.local.json"), "mine");
    }

    [TestCleanup]
    public void DeleteFolder() => Directory.Delete(_folder, true);

    [TestMethod]
    public void Install_ReplacesTheFilesOfTheService()
    {
        var (exitCode, output) = Publish("-Install");

        Assert.AreEqual(0, exitCode, output);
        Assert.AreEqual("new", File.ReadAllText(Path.Combine(Installed, "wwwroot", "app.css")), output);
        Assert.AreNotEqual(3, new FileInfo(Path.Combine(Installed, "DBADashWeb.exe")).Length, output);
        Assert.AreEqual("mine", File.ReadAllText(Path.Combine(Installed, "appsettings.local.json")), "The settings are kept");
        Assert.IsTrue(Directory.Exists(Path.Combine(Installed, "Logs")));
        Assert.AreEqual(0, Directory.GetFiles(Installed, "*.zip").Length);
        StringAssert.Contains(output, "Upgrade Completed");
        StringAssert.Contains(output, "WebService is running version");
        Assert.IsFalse(Directory.Exists(Default), "It is published somewhere else");
    }

    [TestMethod]
    public void Install_SaysWhyItFailed()
    {
        var (exitCode, output) = Publish("-Install", upgradeScript: "throw 'The disk is full'");

        Assert.AreNotEqual(0, exitCode, output);
        StringAssert.Contains(output, "The disk is full");
        StringAssert.Contains(output, "FAILED The upgrade failed");
    }

    [TestMethod]
    [DataRow("-Install -NoZip", 1, "can't be used with")]
    [DataRow("-Install", 0, "isn't installed as a service")]
    [DataRow("-Install", 2, "Choose one with ServiceName")]
    [DataRow("-Install -ServiceName Other", 1, "isn't installed as a service")]
    [DataRow("-Install -OutputFolder Installed", 1, "is the folder of the service")]
    [DataRow("-OutputFolder Installed", 1, "publishing there would delete them")]
    public void Mistake_ChangesNothing(string arguments, int services, string expected)
    {
        var (exitCode, output) = Publish(arguments, services);

        Assert.AreNotEqual(0, exitCode, output);
        StringAssert.Contains(output, expected);
        Assert.IsFalse(output.Contains("BUILD"), output);
        Assert.AreEqual("old", File.ReadAllText(Path.Combine(Installed, "DBADashWeb.exe")));
        Assert.AreEqual("mine", File.ReadAllText(Path.Combine(Installed, "appsettings.local.json")));
    }

    [TestMethod]
    public void FolderThatWasSetUp_IsNotEmptied()
    {
        Directory.CreateDirectory(Default);
        File.WriteAllText(Path.Combine(Default, "appsettings.local.json"), "mine");

        var (exitCode, output) = Publish("-NoZip");

        Assert.AreNotEqual(0, exitCode, output);
        Assert.AreEqual("mine", File.ReadAllText(Path.Combine(Default, "appsettings.local.json")));
    }

    private (int ExitCode, string Output) Publish(string arguments, int services = 1, string? upgradeScript = null)
    {
        static string Quote(string text) => "'" + text.Replace("'", "''") + "'";
        var command = $$"""
            $ProgressPreference = 'SilentlyContinue'
            function Get-CimInstance { for ($i = 0; $i -lt {{services}}; $i++) { [pscustomobject]@{ Name = 'WebService' + $(if ($i) { $i }); State = 'Running'; PathName = '"' + {{Quote(Installed)}} + '\DBADashWeb.exe" --service' } } }
            function Get-Service { [pscustomobject]@{ Status = 'Running' } }
            # Starts it through the shell, as asking for an administrator does, but without asking
            function Start-Process { param($FilePath, $ArgumentList, $WindowStyle, [switch]$PassThru, $Verb)
                Microsoft.PowerShell.Management\Start-Process -FilePath $FilePath -ArgumentList $ArgumentList -WindowStyle $WindowStyle -PassThru -Verb Open }
            function dotnet {
                Write-Host BUILD
                $folder = $args[[array]::IndexOf($args, '-o') + 1]
                foreach ($name in 'DBADashWeb.runtimeconfig.json', 'DBADashWeb.staticwebassets.endpoints.json', 'appsettings.json', 'serilog.DBADashWeb.json', 'wwwroot\app.css', 'wwwroot\js\app.js', 'wwwroot\_framework\blazor.web.js', 'libSkiaSharp.dll', 'Docs\Web.md', 'LICENSE') {
                    New-Item (Join-Path $folder $name) -Value new -Force | Out-Null
                }
                foreach ($name in 'DBADashWeb.dll', 'DBADashWeb.exe') { Copy-Item -LiteralPath {{Quote(typeof(WebHost).Assembly.Location)}} (Join-Path $folder $name) }
                {{(upgradeScript == null ? $"Copy-Item -LiteralPath {Quote(Path.Combine(Scripts, "UpgradeDBADash.ps1"))} $folder" : $"Set-Content (Join-Path $folder UpgradeDBADash.ps1) {Quote(upgradeScript)}")}}
                $global:LASTEXITCODE = 0
            }
            try { & .\Scripts\Publish-Web.ps1 {{arguments}} } catch { Write-Host "FAILED $_"; exit 1 }
            """;
        var start = new ProcessStartInfo("powershell.exe") { WorkingDirectory = _folder, RedirectStandardOutput = true, RedirectStandardError = true };
        // When the tests are run from PowerShell 7 this has its modules, which Windows PowerShell can't use
        start.Environment.Remove("PSModulePath");
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(command)) }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output + error.Result);
    }

    private static string Scripts
    {
        get
        {
            var folder = AppContext.BaseDirectory;
            while (folder != null && !File.Exists(Path.Combine(folder, "DBADash.sln"))) folder = Path.GetDirectoryName(folder);
            return Path.Combine(folder ?? throw new DirectoryNotFoundException("The repository's folder wasn't found"), "Scripts");
        }
    }
}
