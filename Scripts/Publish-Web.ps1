<#
.SYNOPSIS
    Publishes the DBA Dash web app and zips it for a release.
.DESCRIPTION
    Publishes DBADashWeb (framework dependent, win-x64), removes the debug symbols, checks that everything it needs is there and
    that no settings of this computer are, and zips the result as DBADash_Web_<version>.zip.

    It has a zip of its own, rather than being in the main one, as it goes in a folder of its own: the AI service has an
    appsettings.json too, and nothing but an administrator should be able to change the web app's files.

    Used by the release workflow and by CI, and can be run locally to see what would ship.
.PARAMETER Configuration
    Build configuration.  Defaults to Release.
.PARAMETER OutputFolder
    Where to publish to.  Defaults to DBADashBuild\Web under the repository, or DBADashBuild\WebInstall with Install.  Emptied first,
    so it can't be a folder that the web app has been set up in.
.PARAMETER ZipFolder
    Where to put the zip.  Defaults to the repository root.
.PARAMETER Unsigned
    Name the zip DBADash_Web_<version>-unsigned.zip.  The signing script (SignRelease.ps1) picks up assets named
    -unsigned.zip, signs the executables in them, and uploads the result without the suffix.
.PARAMETER NoZip
    Publish and check, but don't create the zip.
.PARAMETER Install
    Upgrade the web app that is installed as a service on this computer to what was published: stop the service, replace its files and
    start it again.  Its settings, certificate and logs are kept.  For trying out a build of your own.  Asks to run as an administrator
    if you aren't already.
.PARAMETER ServiceName
    The service to install to.  Only needed if this computer has more than one.
.EXAMPLE
    ./Scripts/Publish-Web.ps1 -Unsigned
.EXAMPLE
    ./Scripts/Publish-Web.ps1 -Install
#>
[CmdletBinding()]
param (
    [string]$Configuration = "Release",
    [string]$OutputFolder,
    [string]$ZipFolder,
    [switch]$Unsigned,
    [switch]$NoZip,
    [switch]$Install,
    [string]$ServiceName
)

$ErrorActionPreference = "Stop"

$repo = Split-Path -Parent $PSScriptRoot
if (-not $OutputFolder) { $OutputFolder = Join-Path $repo $(if ($Install) { "DBADashBuild\WebInstall" } else { "DBADashBuild\Web" }) }
if (-not $ZipFolder) { $ZipFolder = if ($Install) { Join-Path $repo "DBADashBuild" } else { $repo } }
$OutputFolder = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputFolder).TrimEnd('\')
$ZipFolder = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ZipFolder)

if ($Install) {
    if ($NoZip -or $Unsigned) { throw "Install can't be used with NoZip or Unsigned." }

    # Found before anything is built, so a mistake doesn't take long to show
    $services = @(Get-CimInstance Win32_Service -Filter "PathName LIKE '%DBADashWeb.exe%'" | Where-Object { -not $ServiceName -or $_.Name -eq $ServiceName })
    if ($services.Count -eq 0) {
        throw "The web app isn't installed as a service on this computer.  Publish it without Install, and run DBADashWeb.exe --setup in the folder it is published to."
    }
    if ($services.Count -gt 1) {
        throw "There is more than one service: $($services.Name -join ', ').  Choose one with ServiceName."
    }
    $service = $services[0]
    $installFolder = Split-Path -Parent ([regex]::Match($service.PathName, '^\s*(?:"([^"]+)"|(.+?\.exe))').Groups[1, 2].Value -join '')
    if ($installFolder -eq $OutputFolder) { throw "OutputFolder is the folder of the service, which has its settings.  Choose another." }
}

# Everything in it is about to be deleted
if (Test-Path (Join-Path $OutputFolder "appsettings.local.json")) {
    throw "$OutputFolder has the settings of a web app that has been set up, and publishing there would delete them.  Use Install to upgrade it, or choose another OutputFolder."
}

$project = Join-Path $repo "DBADashWeb\DBADashWeb.csproj"

# Files that have to be there.  The pages don't work without the ones in wwwroot, which a build doesn't have, only a publish.
$required = @(
    "DBADashWeb.exe",
    "DBADashWeb.dll",
    "DBADashWeb.runtimeconfig.json",
    "DBADashWeb.staticwebassets.endpoints.json",
    "appsettings.json",
    "serilog.DBADashWeb.json",
    "wwwroot\app.css",
    "wwwroot\js\app.js",
    "wwwroot\_framework\blazor.web.js",
    # Draws the charts, plans and deadlock graphs
    "libSkiaSharp.dll",
    "Docs\Web.md",
    "UpgradeDBADash.ps1",
    "LICENSE"
)

# Settings, certificates and logs of the computer it is published on
$forbidden = @("appsettings.local*", "appsettings.Development.json", "*.pfx", "*.password", "Logs")

if (Test-Path $OutputFolder) { Remove-Item $OutputFolder -Recurse -Force }

Write-Host "Publishing $project to $OutputFolder" -ForegroundColor Cyan
dotnet publish $project -c $Configuration -r win-x64 -o $OutputFolder --no-self-contained
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

# Symbols are for debugging, and the native ones are large
Get-ChildItem $OutputFolder -Recurse -Filter *.pdb | Remove-Item -Force

$problems = @()
foreach ($name in $required) {
    if (-not (Test-Path (Join-Path $OutputFolder $name))) { $problems += "Missing: $name" }
}
foreach ($pattern in $forbidden) {
    Get-ChildItem $OutputFolder -Recurse -Filter $pattern | ForEach-Object {
        $problems += "Not to be released: $($_.FullName.Substring($OutputFolder.Length + 1))"
    }
}
if ($problems.Count -gt 0) {
    $problems | ForEach-Object { Write-Host $_ -ForegroundColor Red }
    throw "The published web app is not what was expected."
}

$info = (Get-Item (Join-Path $OutputFolder "DBADashWeb.exe")).VersionInfo
$version = "{0}.{1}.{2}" -f $info.FileMajorPart, $info.FileMinorPart, $info.FileBuildPart

$files = Get-ChildItem $OutputFolder -Recurse -File
Write-Host ("Published version {0}: {1} files, {2:N1} MB" -f $version, $files.Count, (($files | Measure-Object Length -Sum).Sum / 1MB)) -ForegroundColor Green

if ($NoZip) {
    [pscustomobject]@{ Version = $version; Folder = $OutputFolder; Zip = $null }
    return
}

$suffix = if ($Unsigned) { "-unsigned" } else { "" }
$zipPath = Join-Path $ZipFolder "DBADash_Web_$version$suffix.zip"
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }

# The executable has to be at the root of the zip: the signing script signs the .exe files it finds there.
Compress-Archive -Path (Join-Path $OutputFolder "*") -DestinationPath $zipPath
Write-Host ("Created {0} ({1:N1} MB)" -f $zipPath, ((Get-Item $zipPath).Length / 1MB)) -ForegroundColor Green

if ($Install) {
    # The upgrade script of what was published does the rest, as it does for a release.  It uses the zip next to it rather than downloading one.
    # It is given the version again, as it is likely to be the same as the one that is installed.
    $log = [System.IO.Path]::GetTempFileName()
    $quoted = @{ }
    foreach ($item in @{ Log = $log; Zip = $zipPath; Folder = $installFolder; Script = (Join-Path $OutputFolder "UpgradeDBADash.ps1"); Service = $service.Name }.GetEnumerator()) {
        $quoted[$item.Key] = "'" + $item.Value.Replace("'", "''") + "'"
    }
    $upgrade = @"
`$ErrorActionPreference = 'Stop'
try {
    Copy-Item -LiteralPath $($quoted.Zip) -Destination $($quoted.Folder) -Force
    Set-Location -LiteralPath $($quoted.Folder)
    & $($quoted.Script) -Tag $version -ForceUpgrade -NonInteractive -HandedOver *>&1 | Out-File -LiteralPath $($quoted.Log) -Encoding utf8
}
catch {
    `$_ | Out-File -LiteralPath $($quoted.Log) -Append -Encoding utf8
    exit 1
}
"@
    $encoded = [Convert]::ToBase64String([System.Text.Encoding]::Unicode.GetBytes($upgrade))
    $start = @{ FilePath = "powershell.exe"; ArgumentList = "-NoProfile -ExecutionPolicy Bypass -EncodedCommand $encoded"; WindowStyle = "Hidden"; PassThru = $true }
    $isAdministrator = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if (-not $isAdministrator) { $start.Verb = "RunAs" }

    Write-Host "Installing to $installFolder, for the service $($service.Name)" -ForegroundColor Cyan
    try {
        $process = Start-Process @start
        # Without this, the exit code isn't there once it has ended
        $null = $process.Handle
        $process.WaitForExit()
        Get-Content -LiteralPath $log | Write-Host
    }
    finally {
        Remove-Item -LiteralPath $log -ErrorAction Ignore
    }
    if ($process.ExitCode -ne 0) { throw "The upgrade failed.  The web app might be stopped, or have only some of the new files.  Fix what it says above, and run this again." }

    $status = (Get-Service -Name $service.Name).Status
    if ($status -eq "Running") { Write-Host "$($service.Name) is running version $version" -ForegroundColor Green }
    elseif ($service.State -ne "Running") { Write-Host "$($service.Name) wasn't running, so it hasn't been started" -ForegroundColor Yellow }
    else { throw "$($service.Name) is $status.  Its log is in $(Join-Path $installFolder 'Logs')." }
}

[pscustomobject]@{ Version = $version; Folder = $OutputFolder; Zip = $zipPath }
