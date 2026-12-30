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
    Where to publish to.  Defaults to DBADashBuild\Web under the repository.  Emptied first.
.PARAMETER ZipFolder
    Where to put the zip.  Defaults to the repository root.
.PARAMETER Unsigned
    Name the zip DBADash_Web_<version>-unsigned.zip.  The signing script (SignRelease.ps1) picks up assets named
    -unsigned.zip, signs the executables in them, and uploads the result without the suffix.
.PARAMETER NoZip
    Publish and check, but don't create the zip.
.EXAMPLE
    ./Scripts/Publish-Web.ps1 -Unsigned
#>
[CmdletBinding()]
param (
    [string]$Configuration = "Release",
    [string]$OutputFolder,
    [string]$ZipFolder,
    [switch]$Unsigned,
    [switch]$NoZip
)

$ErrorActionPreference = "Stop"

$repo = Split-Path -Parent $PSScriptRoot
if (-not $OutputFolder) { $OutputFolder = Join-Path $repo "DBADashBuild\Web" }
if (-not $ZipFolder) { $ZipFolder = $repo }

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

[pscustomobject]@{ Version = $version; Folder = $OutputFolder; Zip = $zipPath }
