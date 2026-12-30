<#
.SYNOPSIS
    Upgrade to the latest version of DBA Dash
.DESCRIPTION
    Check the current version against the latest release in github.
    Download the new version if available.  (Detecting if the GUI only, web app or full package is required)
    Stop the service & GUI app if runing.  In the folder of the web app, stop its service.
    Remove the existing installation files (with Clean parameter).
    Extract the new files.
    Start the service.
.PARAMETER Clean
    Remove exisitng files from the folder
.PARAMETER Tag
    Specify a specific version to upgrade to
.PARAMETER ForceUpgrade
    Force the upgrade to run regardless of the outcome of the version check.  Warning: For testing only purposes only.
.PARAMETER StartGUI
    Start GUI once upgrade process is complete.
.PARAMETER StartConfig
    Start Config tool once the upgrade process is complete.
.PARAMETER Repo
    Option to pass in the github owner and repo name.  e.g. trimble-oss/dba-dash.
.PARAMETER NonInteractive
    Run without any interactive prompts. Errors (e.g. failed .NET version check) will throw immediately
    rather than asking the user whether to proceed. Intended for use when the script is invoked
    from the DBA Dash service for automated/scheduled upgrades.
.PARAMETER HandedOver
    For the script's own use.  Set when an installed web app's copy of this script has handed over to the one in the new version's zip.
    Installed copies that can't be changed any more pass Tag, Repo, Clean, ForceUpgrade, NonInteractive and HandedOver, so all of these
    have to be kept, and any new parameter has to be optional.
.EXAMPLE
    ./UpgradeDBADash -Clean
.EXAMPLE
    ./UpgradeDBADash
#>
Param(
    [Parameter(Mandatory=$false)]
    [switch]$Clean,
    [Parameter(Mandatory=$false)]
    [string]$Tag,
    [Parameter(Mandatory=$false)]
    [switch]$ForceUpgrade,
    [Parameter(Mandatory=$false)]
    [switch]$StartGUI,
    [Parameter(Mandatory=$false)]
    [switch]$StartConfig,
    [Parameter(Mandatory=$false)]
    [string]$Repo="trimble-oss/dba-dash",
    [Parameter(Mandatory=$false)]
    [switch]$NonInteractive,
    [Parameter(Mandatory=$false)]
    [switch]$HandedOver
)
####################
# Check .NET Version
# https://github.com/trimble-oss/dba-dash/issues/42
####################

# The web app doesn't use the desktop runtime, but does need the ASP.NET Core one
function CheckDotNetVersion([System.Version]$AppVersion,[string]$Runtime="Microsoft.WindowsDesktop.App"){
    $RuntimeName = if($Runtime -eq "Microsoft.AspNetCore.App") { "ASP.NET Core" } else { "Desktop" }

    $DotNet8AppVersion = [System.Version]::Parse("3.0.0")
    $DotNet10AppVersion = [System.Version]::Parse("4.0.0")

    if($AppVersion.CompareTo($DotNet10AppVersion) -ge 0){
        $MinVersion = [System.Version]::Parse("10.0.0")
    }
    elseif($AppVersion.CompareTo($DotNet8AppVersion) -ge 0){
        $MinVersion = [System.Version]::Parse("8.0.0")
    }
    else{
        $MinVersion = [System.Version]::Parse("6.0.2")
    }

    $RuntimeVersions = dotnet --list-runtimes  | Where-Object { $_ -like "$Runtime *" }

    $VersionCheck = @($RuntimeVersions | Where-Object { $_.Split(" ")[1] -as [System.Version] -ge $MinVersion }).Count -ge 1

    if (!$VersionCheck){
        if($MinVersion.Major -eq 10){
            Write-Warning ("The version of the .NET runtime appears to be out of date (Min Version: $MinVersion).`nDBA Dash $DotNet10AppVersion and later require the .NET 10 runtime. Please download the latest .NET 10 $RuntimeName runtime.`n`nhttps://dotnet.microsoft.com/en-us/download/dotnet/10.0`n`nVersions detected:`n" + $RuntimeVersions)
        }
        elseif($MinVersion.Major -eq 8){
            Write-Warning ("The version of the .NET runtime appears to be out of date (Min Version: $MinVersion).`nDBA Dash $DotNet8AppVersion and later require the .NET 8 runtime. Please download the latest .NET 8 Desktop runtime.`n`nhttps://dotnet.microsoft.com/en-us/download/dotnet/8.0`n`nVersions detected:`n" + $RuntimeVersions)
        }
        else{
            Write-Warning ("The version of the .NET runtime appears to be out of date (Min Version: $MinVersion).  Please download the latest .NET 6 Desktop runtime.`n`nhttps://dotnet.microsoft.com/en-us/download/dotnet/6.0`n`nVersions detected:`n" + $RuntimeVersions)
        }
        return $false
    }
    return $true

}

<#
    Expand a zip file with multiple retry
    Retry might be beneficial if there is a locked file.
#>
function ExpandWithRetry([string]$ZipFile,[int]$RetryCount,[int]$WaitBetweenRetry){
    $Error.Clear()
    $cnt=1
    do {
        if($Error.Count -gt 0){
            "Waiting $WaitBetweenRetry seconds between retries"
            Start-Sleep -Seconds $WaitBetweenRetry
        }
        "Expanding $zip" + (&{If($cnt -gt 1) {" (Attempt $cnt of $RetryCount)"} Else {""}})
        $Error.Clear()
        Expand-Archive -Path $zip -DestinationPath (Get-Location) -Force -ErrorAction Continue
        $cnt+=1
    }
    while ($cnt -le $RetryCount -and $Error.Count -gt 0)

    if($Error.Count -gt 0){
        throw "Failed to extract files"
    }
}

<#
    Download the zip for the new version, unless it has been already
#>
function DownloadRelease{
    $download = "https://github.com/$Repo/releases/download/$Tag/$zip"
    if(!(Test-Path -Path $zip)){
        Write-Host "Download latest release:$download"
        Invoke-WebRequest $download -OutFile $zip
    }
    else{
        Write-Host "Latest version already downloaded: $zip"
    }
    if(!(Test-Path -Path $zip)){
        throw "File not downloaded: $zip"
    }
}

<#
    Get this script as it is in the new version's zip.  Returns nothing if the zip doesn't have it.
    It is put in the installation folder, next to the zip, as only administrators should be able to change either.
#>
function GetNewScript{
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zipPath = [System.IO.Path]::Combine($installDir, $zip)
    try{
        $archive = [System.IO.Compression.ZipFile]::OpenRead($zipPath)
    }
    catch{
        throw "$zipPath can't be opened.  The download might not have finished.  Delete it and try again.  $_"
    }
    try{
        $entry = $archive.GetEntry("UpgradeDBADash.ps1")
        if($null -eq $entry){ return }
        $newScript = [System.IO.Path]::Combine($installDir, "UpgradeDBADash-$Tag.ps1")
        [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $newScript, $true)
        return $newScript
    }
    finally{
        $archive.Dispose()
    }
}

$ErrorActionPreference = "Stop"
$ProgressPreference = 'SilentlyContinue' # Improves performance of Invoke-WebRequest. #1233
$upgradeFile = "DBADash.Upgrade"

# Set security protocol to avoid 'Could not create SSL/TLS secure channel' error.
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

# Check if current folder looks like the DBA Dash installation directoy.
# The web app has a folder of its own, without the GUI.
$isWeb = !(Test-Path -Path "DBADash.dll") -and (Test-Path -Path "DBADashWeb.dll")
if (!$isWeb -and !(Test-Path -Path "DBADash.dll")){
    throw "Invalid Folder"
    return
 }

# Capture the install directory once so path comparisons are consistent and boundary-safe.
$installDir = (Get-Location).Path

# If $Tag parameter isn't passed in, get the latest release tag.  Otherwise check that the tag exists
if($Tag.Length -eq 0){
    Write-Host "Get the latest release"
    $Tag = (Invoke-WebRequest "https://api.github.com/repos/$Repo/releases/latest" -UseBasicParsing | ConvertFrom-Json).tag_name
}
else{
    Write-Host "Checking specified tag exists"
}

# Convert tag string to Sytem.Version.  Pad out to 0.0.0.0 format
$newVersion = [System.Version]::Parse($Tag + ".0" * (4-($Tag.Split(".")).Count))

# Get existing version
$path = [System.IO.Path]::Combine((Get-Location),$(if($isWeb) { "DBADashWeb.dll" } else { "DBADash.dll" }))
$existingVersion=[System.Version](Get-Item $path).VersionInfo.ProductVersion

$servicePath = [System.IO.Path]::Combine((Get-Location),"DBADashService.exe")
$aiServicePath = [System.IO.Path]::Combine((Get-Location),"DBADashAI.dll")
$webServicePath = [System.IO.Path]::Combine((Get-Location),"DBADashWeb.exe")

$serviceName = (Get-CimInstance -ClassName Win32_Service | Where-Object { $_.PathName -ilike "*$servicePath*" } | Select-Object -First 1 -ExpandProperty Name)
$aiServiceName = (Get-CimInstance -ClassName Win32_Service | Where-Object { $_.PathName -ilike "*$aiServicePath*" } | Select-Object -First 1 -ExpandProperty Name)
$webServiceName = (Get-CimInstance -ClassName Win32_Service | Where-Object { $_.PathName -ilike "*$webServicePath*" } | Select-Object -First 1 -ExpandProperty Name)

$versionCompare = $existingVersion.CompareTo($newVersion)

$statusColour = "Cyan" # Default (ahead of release)
if($versionCompare -eq -1){
    $statusColour = "Magenta" # A new version is available
}
elseif($versionCompare -eq 0){
    $statusColour="DarkGreen" # We are up-to-date
}

# Display info
Write-Host "Existing Version: $($existingVersion.ToString(3))" -ForegroundColor $statusColour
Write-Host "New Version: $($newVersion.ToString(3))" -ForegroundColor $statusColour


if(Test-Path $upgradeFile){
    Write-Host "Warning - a previous upgrade operation didn't complete successfully.  Upgrade will be attempted" -ForegroundColor DarkYellow
    $ForceUpgrade=$true
}

# Check to see if this is a deployment of GUI only to see which binary we need
if ($isWeb){
    Write-Host "Installation Type: Web"
    Write-Host "ServiceName: $webServiceName"
    $zip = "DBADash_Web_$Tag.zip"
}
elseif (Test-Path $servicePath){
    Write-Host "Installation Type: Agent"
    Write-Host "ServiceName: $serviceName"
    if($Tag -eq "2.11"){
        $zip =  "DBADash_20220113.zip" # 2.11 was a manual release and doesn't conform to naming format
    }
    else{
        $zip = "DBADash_$Tag.zip"
    }
}
else{
    Write-Host "Installation Type: GUI"
    if($Tag -eq "2.11"){
        $zip = "DBADashGUI_20220113.zip"  # 2.11 was a manual release and doesn't conform to naming format
    }
    else{
        $zip = "DBADash_GUI_Only_$Tag.zip"
    }
}

# Check if we need to upgrade
if ($versionCompare -eq -1 -or $ForceUpgrade){
    # The new version knows best what it needs, such as a later .NET, so the web app is upgraded by the script that comes with it.  This is
    # done before anything is checked or changed, and is all that the installed copy of the script can be relied on to do.
    # The GUI and service get the current script from GitHub each time instead.
    if($isWeb -and !$HandedOver){
        DownloadRelease
        $newScript = GetNewScript
        if($newScript){
            Write-Host "Continue with the upgrade script of version $Tag"
            try{
                & $newScript -Tag $Tag -Repo $Repo -Clean:$Clean -ForceUpgrade:$ForceUpgrade -NonInteractive:$NonInteractive -HandedOver
            }
            finally{
                Remove-Item $newScript -ErrorAction Ignore
            }
            return
        }
    }

    ## Check .NET version
    try {
        if (!(CheckDotNetVersion -AppVersion $newVersion -Runtime $(if($isWeb) { "Microsoft.AspNetCore.App" } else { "Microsoft.WindowsDesktop.App" }))){
            if($NonInteractive){
                throw ".NET version check failed. Required .NET version is not installed. Aborting non-interactive upgrade."
            }
            return
        }
    }
    catch{
        Write-Warning ".NET version check failed."
        if($NonInteractive){
            throw ".NET version check failed. Aborting non-interactive upgrade."
        }
        $proceed = Read-Host "Are you sure you want to proceed (Y/N)"
        if($proceed -ne "Y"){
            return $false
        }

    }

    DownloadRelease

    # Take service offline for install if it exists
    if($serviceName -ne $null){
        Write-Host "Stopping Service: $serviceName"
        Stop-Service -Name $serviceName -ErrorAction Stop
    }
    # Stop DBADashAI service if running
    $aiServiceWasRunning = $false
    if($aiServiceName -ne $null){
        $aiServiceStatus = (Get-Service -Name $aiServiceName -ErrorAction Ignore).Status
        if($aiServiceStatus -eq 'Running'){
            $aiServiceWasRunning = $true
            Write-Host "Stopping DBADashAI Service: $aiServiceName"
            Stop-Service -Name $aiServiceName -ErrorAction Stop
        }
    }
    # Stop the web app's service if running
    $webServiceWasRunning = $false
    if($webServiceName -ne $null){
        if((Get-Service -Name $webServiceName -ErrorAction Ignore).Status -eq 'Running'){
            $webServiceWasRunning = $true
            Write-Host "Stopping DBADashWeb Service: $webServiceName"
            Stop-Service -Name $webServiceName -ErrorAction Stop
        }
    }
    # Stop the GUI if running - we don't want locks on any files
    # Append a separator before the wildcard so paths like C:\DBA\ don't match C:\DBA2\...
    Write-Host "Stop processes"
    $installDirPrefix = $installDir.TrimEnd([System.IO.Path]::DirectorySeparatorChar) + [System.IO.Path]::DirectorySeparatorChar + "*"
    Get-Process -Name DBADash -ErrorAction Ignore | Where-Object { $_.Path -like $installDirPrefix } | Stop-Process -Force
    Get-Process -Name DBADashServiceConfigTool -ErrorAction Ignore | Where-Object { $_.Path -like $installDirPrefix } | Stop-Process -Force
    Get-Process -Name DBADashConfig -ErrorAction Ignore | Where-Object { $_.Path -like $installDirPrefix } | Stop-Process -Force
    # The MCP server AI tools (Claude Code, Cursor, VS Code...) start from this folder.  They start it again when next used.
    Get-Process -Name DBADashMCP -ErrorAction Ignore | Where-Object { $_.Path -like $installDirPrefix } | Stop-Process -Force
    # Service should already be stopped but this will ensure the process isn't running.
    Get-Process -Name DBADashService -ErrorAction Ignore | Where-Object { $_.Path -like $installDirPrefix } | Stop-Process -Force

    # The web app when it isn't run by its service, and its setup
    Get-Process -Name DBADashWeb -ErrorAction Ignore | Where-Object { $_.Path -like $installDirPrefix } | Stop-Process -Force

    # Wait for file locks to be released
    Start-Sleep -Seconds 2

    # If clean option is used, remove existing files from the installation folder.
    if($Clean){
        Write-Host "Clean folder"
        Get-ChildItem (Get-Location) -Recurse -Exclude "ServiceConfig.json","Log","Logs","*.ps1","*.json","*.xml",".json.*","WeakPasswords.txt",$zip | Remove-Item -Recurse
    }
    Write-Host "Extract Files from: $zip"
    "Upgrade Started " + (Get-Date).ToString() | Out-File $upgradeFile
    ExpandWithRetry -ZipFile $zip -RetryCount 3 -WaitBetweenRetry 5
    Remove-Item $upgradeFile # Item is removed on successful file extract

    # If service exists, start it back up
    if($serviceName -ne $null){
        Write-Host "Starting Service. This can take some time while the repository database is upgraded..."
        Start-Service $serviceName
    }
    # Start DBADashAI service if it was running before upgrade
    if($aiServiceWasRunning){
        Write-Host "Starting DBADashAI Service: $aiServiceName"
        Start-Service $aiServiceName
    }
    # Start the web app's service if it was running before upgrade
    if($webServiceWasRunning){
        Write-Host "Starting DBADashWeb Service: $webServiceName"
        Start-Service $webServiceName
    }
    if($isWeb){
        Write-Host "The web app needs a repository that is the same version or later.  Upgrade the DBA Dash service first if you haven't."
    }
    # Option to start GUI after upgrade
    if($StartGUI){
        Write-Host "Start GUI"
        Start-Process .\DBADash.exe
    }
    # Option to start config tool after upgrade
    if($StartConfig){
        Write-Host "Start Service Config Tool"
        Start-Process .\DBADashServiceConfigTool.exe
    }

    Write-Host "Remove installation files"
    Get-ChildItem -Path "." -Filter "DBADash*.zip" | Remove-Item -Force
    Write-Host "Upgrade Completed" -ForegroundColor DarkGreen
}
else{
    Write-Host "DBA Dash version is up to date." -ForegroundColor DarkGreen
}
