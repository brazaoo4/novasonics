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

function Assert-NovaSonicsPayload([string]$Source) {
    foreach ($name in 'NovaSonics.exe', 'NovaSonics.dll', 'NovaSonics.deps.json', 'NovaSonics.runtimeconfig.json') {
        if (!(Test-Path -LiteralPath (Join-Path $Source $name) -PathType Leaf)) {
            throw "Missing $name in update payload."
        }
    }
}

# Shared by the standalone CLI, the embedded in-app updater and local release builds.
function Copy-NovaSonicsPayload {
    param([string]$Source, [string]$Destination)
    $ErrorActionPreference = 'Stop'
    Assert-NovaSonicsPayload $Source

    # Portable installations may share a directory with unrelated applications.
    # Only retire legacy files owned by the previous installation.
    $legacy = @('Microsoft.Windows.SDK.NET.dll', 'WinRT.Runtime.dll', 'Microsoft.Toolkit.Uwp.Notifications.dll',
                'NAudio.dll', 'NAudio.Asio.dll', 'NAudio.Midi.dll', 'NAudio.WinForms.dll', 'NAudio.WinMM.dll')
    $retired = @()
    $manifest = Join-Path $Destination 'NovaSonics.deps.json'
    if ((Test-Path -LiteralPath $manifest -PathType Leaf) -and
        (Test-Path -LiteralPath (Join-Path $Destination 'NovaSonics.exe') -PathType Leaf)) {
        try {
            $deps = Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json
            foreach ($target in $deps.targets.PSObject.Properties.Value) {
                foreach ($library in $target.PSObject.Properties.Value) {
                    foreach ($path in $library.runtime.PSObject.Properties.Name) {
                        $name = [IO.Path]::GetFileName($path)
                        if ($name -in $legacy -and !(Test-Path -LiteralPath (Join-Path $Source $name))) {
                            $retired += $name
                        }
                    }
                }
            }
        } catch { $retired = @() }

        # v1.0.3–v1.1.4 shipped update.ps1 as a second copy of update-portable.ps1.
        # Match the original script with LF or CRLF endings. Leave edited files alone.
        $aliasPath = Join-Path $Destination 'update.ps1'
        if ((Test-Path -LiteralPath $aliasPath -PathType Leaf) -and !(Test-Path -LiteralPath (Join-Path $Source 'update.ps1'))) {
            $aliasHash = (Get-FileHash -LiteralPath $aliasPath -Algorithm SHA256 -ErrorAction SilentlyContinue).Hash
            if ($aliasHash -in 'd795e7e212b60dca79b6dba23b11db0fe53a45a83f115de703b3934e170caeba',
                               '4ebbfa58c10fb4238519265375b9bca8dad26864953339a9346005a957acb153') {
                $retired += 'update.ps1'
            }
        }
    }

    # Keep replacements and backups on the destination volume. A locked DLL
    # halfway through the payload must not leave the app with mixed versions.
    $files = Get-ChildItem -LiteralPath $Source -File -Recurse -Force
    $prefix = [IO.Path]::GetFullPath($Source).TrimEnd('\') + '\'
    $scratch = Join-Path $Destination ('.NovaSonics-' + [IO.Path]::GetRandomFileName())
    $ready = Join-Path $scratch 'ready'
    $changed = [Collections.Generic.Stack[object]]::new()
    $keepBackup = $false
    [IO.Directory]::CreateDirectory($scratch) | Out-Null
    try {
        foreach ($file in $files) {
            $path = Join-Path $Destination $file.FullName.Substring($prefix.Length)
            [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path)) | Out-Null
            [IO.File]::Copy($file.FullName, $ready)
            $backup = Join-Path $scratch "$($changed.Count).bak"
            for ($attempt = 1; ; $attempt++) {
                try {
                    if ([IO.File]::Exists($path)) { [IO.File]::Replace($ready, $path, $backup) }
                    else { [IO.File]::Move($ready, $path) }
                    break
                } catch {
                    if ($attempt -ge 3) { throw }
                    Start-Sleep -Milliseconds 500
                }
            }
            $changed.Push(@{ Path = $path; Backup = $backup })
        }
    } catch {
        $failure = $_
        foreach ($change in $changed) {
            try {
                if ([IO.File]::Exists($change.Backup)) {
                    [IO.File]::Copy($change.Backup, $change.Path, $true)
                } else { [IO.File]::Delete($change.Path) }
            } catch { $keepBackup = $true }
        }
        if ($keepBackup) { throw "Update failed and rollback was incomplete. Backups: $scratch. $failure" }
        throw $failure
    } finally {
        if (!$keepBackup) { Remove-Item -LiteralPath $scratch -Recurse -Force -ErrorAction SilentlyContinue }
    }
    foreach ($name in $retired) {
        $file = Join-Path $Destination $name
        if (Test-Path -LiteralPath $file -PathType Leaf) {
            Remove-Item -LiteralPath $file -Force -ErrorAction SilentlyContinue
        }
    }
}

function Stop-NovaSonicsInstallation {
    param([string]$Directory)
    $fullExePath = [IO.Path]::GetFullPath((Join-Path $Directory 'NovaSonics.exe'))
    Get-Process -Name NovaSonics -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $fullExePath } | ForEach-Object {
        $process = $_
        try {
            if ($process.CloseMainWindow()) { $process.WaitForExit(3000) | Out-Null }
        } catch {}
        if (!$process.HasExited) { Stop-Process -InputObject $process -Force -ErrorAction Stop }
    }
}

# Dot-sourcing loads only the helpers; never check for updates or stop processes.
if ($MyInvocation.InvocationName -eq '.') { return }

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($TargetDir)) {
    $TargetDir = Get-Location
}
$TargetDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($TargetDir)

Write-Host "=====================================================" -ForegroundColor Cyan
Write-Host "          NovaSonics Portable Updater                " -ForegroundColor Cyan
Write-Host "=====================================================" -ForegroundColor Cyan
Write-Host "Target Directory: $TargetDir" -ForegroundColor Gray

# 1. Detect current local version
$exePath = Join-Path $TargetDir "NovaSonics.exe"
$currentVersion = [Version]"0.0.0"

if (Test-Path -LiteralPath $exePath) {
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

if (!$currentVersion) { $currentVersion = [Version]'0.0.0' }
Write-Host "Local Version:  v$currentVersion" -ForegroundColor Cyan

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

Write-Host "Latest Release: v$remoteVersion ($($release.html_url))" -ForegroundColor Green

$normRemote = [Version]::new($remoteVersion.Major, $remoteVersion.Minor, [Math]::Max(0, $remoteVersion.Build), [Math]::Max(0, $remoteVersion.Revision))
$normCurrent = [Version]::new($currentVersion.Major, $currentVersion.Minor, [Math]::Max(0, $currentVersion.Build), [Math]::Max(0, $currentVersion.Revision))

if (!$Force -and ($normRemote -le $normCurrent)) {
    Write-Host "`nNovaSonics is already up to date!" -ForegroundColor Green
    exit 0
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
$zipFileName = "NovaSonics-v$remoteVerStr-Portable-win-x64.zip"
$zipAsset = $release.assets | Where-Object { $_.name -ieq $zipFileName } | Select-Object -First 1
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
$releaseBase = "https://github.com/brazaoo4/novasonics/releases/download/$remoteTag"
if ($downloadUrl -ine "$releaseBase/$zipFileName" -or $sumsUrl -ine "$releaseBase/SHA256SUMS.txt") {
    Write-Error "Untrusted download URL returned by GitHub API."
    exit 1
}

$workDir = Join-Path $env:TEMP ("NovaSonics_CLI_" + [System.IO.Path]::GetRandomFileName())
New-Item -ItemType Directory -Path $workDir -Force | Out-Null
$tempZipPath = Join-Path $workDir $zipFileName
$tempSumsPath = Join-Path $workDir "SHA256SUMS.txt"

try {
    Write-Host "`nFetching SHA256SUMS.txt..." -ForegroundColor Gray
    Invoke-WebRequest -Uri $sumsUrl -OutFile $tempSumsPath -UserAgent "NovaSonics-Updater" -UseBasicParsing -TimeoutSec 15

    $expectedHash = $null
    foreach ($line in (Get-Content -LiteralPath $tempSumsPath)) {
        if ($line -match '^\s*([0-9a-fA-F]{64})\s+\*?(.+?)\s*$') {
            $entryName = [System.IO.Path]::GetFileName($Matches[2])
            if ($entryName -ieq $zipFileName) {
                if ($expectedHash -and $expectedHash -ne $Matches[1]) {
                    throw "Conflicting SHA-256 entries for $zipFileName."
                }
                $expectedHash = $Matches[1].ToLowerInvariant()
            }
        }
    }

    if (-not $expectedHash) {
        throw "No SHA-256 entry found for $zipFileName in SHA256SUMS.txt."
    }

    Write-Host "Downloading: $zipFileName" -ForegroundColor Cyan
    Write-Host "URL: $downloadUrl" -ForegroundColor Gray
    Invoke-WebRequest -Uri $downloadUrl -OutFile $tempZipPath -UserAgent "NovaSonics-Updater" -UseBasicParsing -TimeoutSec 600

    $actualHash = (Get-FileHash -LiteralPath $tempZipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actualHash -ne $expectedHash) {
        throw "SHA-256 mismatch for $zipFileName (expected $expectedHash, got $actualHash)."
    }
    Write-Host "SHA-256 verified: $actualHash" -ForegroundColor Green

    # Remove Zone.Identifier only after SHA-256 verification succeeds
    try {
        Unblock-File -LiteralPath $tempZipPath -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath "${tempZipPath}:Zone.Identifier" -Force -ErrorAction SilentlyContinue
    } catch {}

    # Validate the staged archive before closing a working installation.
    $stagingDir = Join-Path $workDir "staging"
    Expand-Archive -LiteralPath $tempZipPath -DestinationPath $stagingDir -Force
    $payloadExe = @(Get-ChildItem -LiteralPath $stagingDir -File -Filter "NovaSonics.exe" -Recurse)
    if ($payloadExe.Count -ne 1) { throw "Expected a single NovaSonics.exe in the portable package." }
    Assert-NovaSonicsPayload $payloadExe[0].DirectoryName

    Stop-NovaSonicsInstallation $TargetDir

    Write-Host "Applying update to $TargetDir..." -ForegroundColor Green
    Copy-NovaSonicsPayload -Source $payloadExe[0].DirectoryName -Destination $TargetDir
}
finally {
    Remove-Item -LiteralPath $workDir -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host "`nUpdate completed successfully to v$remoteVersion!" -ForegroundColor Green

# 7. Restart NovaSonics
$runExe = Join-Path $TargetDir "NovaSonics.exe"
if (Test-Path -LiteralPath $runExe) {
    Write-Host "Launching NovaSonics..." -ForegroundColor Cyan
    Start-Process -FilePath $runExe -WorkingDirectory $TargetDir
}
