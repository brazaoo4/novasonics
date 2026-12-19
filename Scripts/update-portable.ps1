<#
.SYNOPSIS
    NovaSonics Standalone Portable Updater
.DESCRIPTION
    Checks GitHub for the latest release of NovaSonics, downloads the portable ZIP archive,
    and updates the installation in the current directory.
#>

[CmdletBinding()]
param(
    [string]$TargetDir = $PSScriptRoot,
    [switch]$Force
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($TargetDir)) {
    $TargetDir = Get-Location
}

Write-Host "=====================================================" -ForegroundColor Cyan
Write-Host "          NovaSonics Portable Updater                " -ForegroundColor Cyan
Write-Host "=====================================================" -ForegroundColor Cyan
Write-Host "Target Directory: $TargetDir" -ForegroundColor Gray

# 1. Detect current local version
$exePath = Join-Path $TargetDir "NovaSonics.exe"
$currentVersion = [Version]"0.0.0"

if (Test-Path $exePath) {
    try {
        $fileInfo = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($exePath)
        if ($fileInfo.ProductVersion) {
            $rawVer = $fileInfo.ProductVersion.Split('+')[0].Trim().TrimStart('v', 'V')
            [Version]::TryParse($rawVer, [ref]$currentVersion) | Out-Null
        } elseif ($fileInfo.FileVersion) {
            $rawVer = $fileInfo.FileVersion.Split('+')[0].Trim().TrimStart('v', 'V')
            [Version]::TryParse($rawVer, [ref]$currentVersion) | Out-Null
        }
    } catch {
        Write-Warning "Could not read local version from $exePath. Proceeding with update check..."
    }
} else {
    Write-Host "NovaSonics.exe not found in $TargetDir. Will perform fresh extraction." -ForegroundColor Yellow
}

Write-Host "Local Version:  v$($currentVersion.ToString(3))" -ForegroundColor Cyan

# 2. Query GitHub Releases API
$apiUrl = "https://api.github.com/repos/brazaoo4/novasonics/releases/latest"
Write-Host "Checking GitHub for latest release..." -ForegroundColor Gray

try {
    $headers = @{ "User-Agent" = "NovaSonics-Updater" }
    $release = Invoke-RestMethod -Uri $apiUrl -Headers $headers -Method Get -TimeoutSec 10
} catch {
    Write-Error "Failed to connect to GitHub Releases API: $_"
    exit 1
}

$remoteTag = $release.tag_name
$remoteVerStr = $remoteTag.Trim().TrimStart('v', 'V')
$remoteVersion = [Version]"0.0.0"
if (![Version]::TryParse($remoteVerStr, [ref]$remoteVersion)) {
    Write-Error "Could not parse remote version '$remoteTag'."
    exit 1
}

Write-Host "Latest Release: v$($remoteVersion.ToString(3)) ($($release.html_url))" -ForegroundColor Green

$normRemote = [Version]::new($remoteVersion.Major, $remoteVersion.Minor, [Math]::Max(0, $remoteVersion.Build), [Math]::Max(0, $remoteVersion.Revision))
$normCurrent = [Version]::new($currentVersion.Major, $currentVersion.Minor, [Math]::Max(0, $currentVersion.Build), [Math]::Max(0, $currentVersion.Revision))

if (!$Force -and ($normRemote -le $normCurrent)) {
    Write-Host "`nNovaSonics is already up to date!" -ForegroundColor Green
    exit 0
}

function Test-AllowedDownloadUrl {
    param([string]$Url)
    if ([string]::IsNullOrWhiteSpace($Url)) { return $false }
    try {
        $uri = [Uri]$Url
        if ($uri.Scheme -ne 'https') { return $false }
        return ($uri.Host -ieq 'github.com') -and
               $uri.AbsolutePath.StartsWith('/brazaoo4/novasonics/releases/download/', [StringComparison]::OrdinalIgnoreCase)
    } catch {
        return $false
    }
}

function Test-DotNet10DesktopRuntime {
    $regPaths = @(
        "HKLM:\SOFTWARE\WOW6432Node\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.WindowsDesktop.App",
        "HKLM:\SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.WindowsDesktop.App"
    )
    foreach ($regPath in $regPaths) {
        if (Test-Path $regPath) {
            try {
                $props = Get-ItemProperty -Path $regPath -ErrorAction SilentlyContinue
                if ($props) {
                    foreach ($p in $props.PSObject.Properties) {
                        if ($p.Name -like '10.*') { return $true }
                    }
                }
            } catch {}
        }
    }

    $dirs = @()
    try {
        $installLoc = (Get-ItemProperty -Path "HKLM:\SOFTWARE\WOW6432Node\dotnet\Setup\InstalledVersions\x64" -Name "InstallLocation" -ErrorAction SilentlyContinue).InstallLocation
        if (-not [string]::IsNullOrWhiteSpace($installLoc)) {
            $dirs += (Join-Path $installLoc "shared\Microsoft.WindowsDesktop.App")
        }
    } catch {}

    if (-not [string]::IsNullOrWhiteSpace($env:ProgramW6432)) {
        $dirs += "$env:ProgramW6432\dotnet\shared\Microsoft.WindowsDesktop.App"
    }
    if (-not [string]::IsNullOrWhiteSpace($env:ProgramFiles)) {
        $dirs += "$env:ProgramFiles\dotnet\shared\Microsoft.WindowsDesktop.App"
    }
    $dirs += "$env:USERPROFILE\.dotnet\shared\Microsoft.WindowsDesktop.App"
    if (-not [string]::IsNullOrWhiteSpace($env:DOTNET_ROOT)) {
        $dirs += (Join-Path $env:DOTNET_ROOT "shared\Microsoft.WindowsDesktop.App")
    }

    foreach ($dir in ($dirs | Select-Object -Unique)) {
        if ((Test-Path $dir) -and (Get-ChildItem -Path $dir -Directory -Filter "10.*" -ErrorAction SilentlyContinue)) {
            return $true
        }
    }
    return $false
}

if (-not $Force -and -not (Test-DotNet10DesktopRuntime)) {
    Write-Warning ".NET 10.0 Desktop Runtime (x64) was not detected. NovaSonics v1.2+ requires it to run."
    Write-Warning "Download from: https://dotnet.microsoft.com/en-us/download/dotnet/10.0"
    Write-Error "Aborting update to preserve your current installation. Install .NET 10 Desktop Runtime or re-run with -Force."
    exit 1
}

# 3. Locate Portable ZIP & SHA256SUMS.txt Assets
$zipAsset = $release.assets | Where-Object { $_.name -like "*Portable*.zip" } | Select-Object -First 1
if (-not $zipAsset) {
    $zipAsset = $release.assets | Where-Object { $_.name -like "*.zip" } | Select-Object -First 1
}

if (-not $zipAsset) {
    Write-Error "Could not find a portable ZIP release asset in $remoteTag."
    exit 1
}

$sumsAsset = $release.assets | Where-Object { $_.name -ieq "SHA256SUMS.txt" } | Select-Object -First 1
if (-not $sumsAsset) {
    Write-Error "Release $remoteTag is missing SHA256SUMS.txt checksum manifest. Refusing unverified update."
    exit 1
}

$downloadUrl = $zipAsset.browser_download_url
$sumsUrl = $sumsAsset.browser_download_url
if (-not (Test-AllowedDownloadUrl $downloadUrl) -or -not (Test-AllowedDownloadUrl $sumsUrl)) {
    Write-Error "Untrusted download URL returned by GitHub API."
    exit 1
}

$zipFileName = [System.IO.Path]::GetFileName($zipAsset.name)
$workDir = Join-Path $env:TEMP ("NovaSonics_CLI_" + [System.IO.Path]::GetRandomFileName())
New-Item -ItemType Directory -Path $workDir -Force | Out-Null
$tempZipPath = Join-Path $workDir $zipFileName
$tempSumsPath = Join-Path $workDir "SHA256SUMS.txt"

try {
    Write-Host "`nFetching SHA256SUMS.txt..." -ForegroundColor Gray
    Invoke-WebRequest -Uri $sumsUrl -OutFile $tempSumsPath -UserAgent "NovaSonics-Updater" -UseBasicParsing

    $expectedHash = $null
    foreach ($line in (Get-Content -Path $tempSumsPath)) {
        if ($line -match '^\s*([0-9a-fA-F]{64})\s+\*?(.+?)\s*$') {
            $entryName = [System.IO.Path]::GetFileName($Matches[2])
            if ($entryName -ieq $zipFileName) {
                $expectedHash = $Matches[1].ToLowerInvariant()
                break
            }
        }
    }

    if (-not $expectedHash) {
        throw "No SHA-256 entry found for $zipFileName in SHA256SUMS.txt."
    }

    Write-Host "Downloading: $zipFileName" -ForegroundColor Cyan
    Write-Host "URL: $downloadUrl" -ForegroundColor Gray
    Invoke-WebRequest -Uri $downloadUrl -OutFile $tempZipPath -UserAgent "NovaSonics-Updater" -UseBasicParsing

    $actualHash = (Get-FileHash -Path $tempZipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actualHash -ne $expectedHash) {
        throw "SHA-256 mismatch for $zipFileName (expected $expectedHash, got $actualHash)."
    }
    Write-Host "SHA-256 verified: $actualHash" -ForegroundColor Green

    # Remove Zone.Identifier only after SHA-256 verification succeeds
    try {
        Unblock-File -Path $tempZipPath -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath "${tempZipPath}:Zone.Identifier" -Force -ErrorAction SilentlyContinue
    } catch {}

    # 4. Stop running NovaSonics process (try graceful close first so config/EEPROM can flush)
    Get-Process -Name NovaSonics -ErrorAction SilentlyContinue | ForEach-Object {
        Write-Host "Stopping running NovaSonics process (PID: $($_.Id))..." -ForegroundColor Yellow
        try {
            if ($_.CloseMainWindow()) {
                $_.WaitForExit(2000) | Out-Null
            }
        } catch {}
        if (-not $_.HasExited) {
            Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue
        }
    }
    Start-Sleep -Milliseconds 500

    # 5. Extract to Staging
    $stagingDir = Join-Path $workDir "staging"
    New-Item -ItemType Directory -Path $stagingDir -Force | Out-Null

    Write-Host "Extracting payload..." -ForegroundColor Gray
    Expand-Archive -Path $tempZipPath -DestinationPath $stagingDir -Force

    $payloadExe = Get-ChildItem -Path $stagingDir -Filter "NovaSonics.exe" -Recurse | Select-Object -First 1
    if (-not $payloadExe) {
        throw "NovaSonics.exe was not found inside the downloaded archive."
    }
    $sourcePayloadDir = $payloadExe.DirectoryName

    # 6. Copy to Target Directory & Prune Obsolete Binaries
    Write-Host "Applying update to $TargetDir..." -ForegroundColor Green
    Copy-Item -Path "$sourcePayloadDir\*" -Destination $TargetDir -Recurse -Force

    $newNames = @{}
    Get-ChildItem -Path $sourcePayloadDir -File | ForEach-Object { $newNames[$_.Name.ToLowerInvariant()] = $true }
    Get-ChildItem -Path $TargetDir -File | Where-Object {
        ($_.Extension -eq '.dll' -or $_.Extension -eq '.pdb' -or $_.Name -ieq 'update.ps1') -and
        (-not $newNames.ContainsKey($_.Name.ToLowerInvariant()))
    } | Remove-Item -Force -ErrorAction SilentlyContinue
}
finally {
    try { Remove-Item -Path $workDir -Recurse -Force -ErrorAction SilentlyContinue } catch {}
}

Write-Host "`nUpdate completed successfully to v$($remoteVersion.ToString(3))!" -ForegroundColor Green

# 7. Restart NovaSonics
$runExe = Join-Path $TargetDir "NovaSonics.exe"
if (Test-Path $runExe) {
    Write-Host "Launching NovaSonics..." -ForegroundColor Cyan
    Start-Process -FilePath $runExe -WorkingDirectory $TargetDir
}
