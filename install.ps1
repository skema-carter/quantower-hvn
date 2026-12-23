<#
.SYNOPSIS
    Installs or updates the HVN Absorption Detector indicator in Quantower.

.DESCRIPTION
    Downloads the latest release from GitHub (or uses a zip you give it), checks that Quantower is closed,
    backs up any installed copy, and copies the indicator into
    <Quantower>\Settings\Scripts\Indicators\HVNAbsorptionDetector.

    Run it again at any time to update to the newest release.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File install.ps1

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File install.ps1 -QuantowerPath D:\Quantower

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File install.ps1 -Zip C:\Downloads\HVNAbsorptionDetector-v1.0.0.zip
#>
param(
    # Quantower install folder: the one that contains TradingPlatform and Settings.
    [string]$QuantowerPath = "",
    # A release zip already downloaded. Without it the latest release is downloaded from GitHub.
    [string]$Zip = ""
)

$ErrorActionPreference = "Stop"
$Repo = "skema-carter/quantower-hvn"
$IndicatorName = "HVNAbsorptionDetector"

function Stop-Install([string]$message) {
    Write-Host ""
    Write-Host "NOT INSTALLED: $message" -ForegroundColor Red
    exit 1
}

# 1. Find Quantower.
if ($QuantowerPath -eq "") {
    $candidates = @("C:\Quantower", "D:\Quantower", (Join-Path $env:USERPROFILE "Quantower"))
    foreach ($c in $candidates) {
        if (Test-Path (Join-Path $c "TradingPlatform")) { $QuantowerPath = $c; break }
    }
    if ($QuantowerPath -eq "") {
        Stop-Install "Quantower was not found in C:\Quantower, D:\Quantower or $env:USERPROFILE\Quantower. Run again with -QuantowerPath <folder that contains TradingPlatform>."
    }
}
if (-not (Test-Path (Join-Path $QuantowerPath "TradingPlatform"))) {
    Stop-Install "$QuantowerPath does not look like a Quantower folder (no TradingPlatform folder inside)."
}
$versions = @(Get-ChildItem (Join-Path $QuantowerPath "TradingPlatform") -Directory | Where-Object { $_.Name -like "v*" } | ForEach-Object { $_.Name })
Write-Host "Quantower folder: $QuantowerPath (platform versions found: $($versions -join ', '))"

# 2. Quantower must be closed, or it keeps the old indicator loaded and the file locked.
$running = @(Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.ProcessName -match "^(Starter|Quantower|TradingPlatform)" })
if ($running.Count -gt 0) {
    Stop-Install "Quantower is running ($(($running | ForEach-Object { $_.ProcessName }) -join ', ')). Close it and run this again."
}

# 3. Get the release zip.
$work = Join-Path ([System.IO.Path]::GetTempPath()) ("hvn-install-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $work | Out-Null
try {
    if ($Zip -eq "") {
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        Write-Host "Looking up the latest release of $Repo ..."
        $release = Invoke-RestMethod -Uri "https://api.github.com/repos/$Repo/releases/latest" -Headers @{ "User-Agent" = "hvn-installer" }
        $asset = $release.assets | Where-Object { $_.name -like "$IndicatorName-*.zip" } | Select-Object -First 1
        if ($null -eq $asset) { Stop-Install "Release $($release.tag_name) has no $IndicatorName zip attached." }
        $Zip = Join-Path $work $asset.name
        Write-Host "Downloading $($asset.name) ($($release.tag_name)) ..."
        Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $Zip -UseBasicParsing -Headers @{ "User-Agent" = "hvn-installer" }
    }
    elseif (-not (Test-Path $Zip)) {
        Stop-Install "Zip not found: $Zip"
    }

    $extract = Join-Path $work "files"
    Expand-Archive -Path $Zip -DestinationPath $extract -Force
    $dll = Get-ChildItem $extract -Recurse -Filter "$IndicatorName.dll" | Select-Object -First 1
    if ($null -eq $dll) { Stop-Install "The zip does not contain $IndicatorName.dll." }

    # 4. Back up the installed copy outside the Indicators folder (Quantower would load a copy left inside it).
    $target = Join-Path $QuantowerPath "Settings\Scripts\Indicators\$IndicatorName"
    if (Test-Path (Join-Path $target "$IndicatorName.dll")) {
        $backup = Join-Path $env:LOCALAPPDATA ("$IndicatorName\backups\" + (Get-Date -Format "yyyyMMdd-HHmmss"))
        New-Item -ItemType Directory -Path $backup -Force | Out-Null
        Copy-Item (Join-Path $target "*") $backup -Recurse -Force
        Write-Host "Previous version backed up to $backup"
    }

    # 5. Install.
    New-Item -ItemType Directory -Path $target -Force | Out-Null
    Get-ChildItem $dll.DirectoryName -File | Where-Object { $_.Extension -in ".dll", ".pdb" } | ForEach-Object {
        Copy-Item $_.FullName (Join-Path $target $_.Name) -Force
        Unblock-File (Join-Path $target $_.Name)
    }

    $installed = Get-Item (Join-Path $target "$IndicatorName.dll")
    Write-Host ""
    Write-Host "INSTALLED: HVN Absorption Detector $($installed.VersionInfo.ProductVersion)" -ForegroundColor Green
    Write-Host "  $($installed.FullName)"
    Write-Host "Start Quantower, open a chart and add the indicator: Indicators -> search 'HVN Absorption Detector'."
}
finally {
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}
