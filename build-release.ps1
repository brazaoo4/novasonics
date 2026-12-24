<#
.SYNOPSIS
    NovaSonics Automated Release Build Script
.DESCRIPTION
    1. Reads application version from NovaSonics.csproj.
    2. Builds and publishes win-x64 Release binaries into publish/win-x64.
    3. Packages a portable archive dist/NovaSonics-v{Version}-Portable-win-x64.zip.
    4. Locates or installs Inno Setup 6 and compiles installer/NovaSonics.iss into dist/NovaSonics-Setup-v{Version}.exe.
#>

[CmdletBinding()]
param(
    [string]$Configuration = "Release",
    [ValidateSet('win-x64')][string]$Runtime = "win-x64",
    [switch]$SkipLocalUpdate
)

$ErrorActionPreference = "Stop"
$ScriptRoot = $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($ScriptRoot)) {
    $ScriptRoot = Get-Location
}

Write-Host "=====================================================" -ForegroundColor Cyan
Write-Host "         NovaSonics Release Build Pipeline           " -ForegroundColor Cyan
Write-Host "=====================================================" -ForegroundColor Cyan

# 1. Environment & SDK Discovery
$dotnetCmd = "dotnet"
$hasDotnet10 = $false
try {
    $sdks = & $dotnetCmd --list-sdks 2>$null
    if ($sdks -match '^10\.') { $hasDotnet10 = $true }
} catch {}

if (-not $hasDotnet10 -and (Test-Path "$env:USERPROFILE\.dotnet\dotnet.exe")) {
    $env:DOTNET_ROOT = "$env:USERPROFILE\.dotnet"
    $env:PATH = "$env:DOTNET_ROOT;$env:PATH"
    $dotnetCmd = "$env:USERPROFILE\.dotnet\dotnet.exe"
}

try {
    if (!(& $dotnetCmd --list-sdks | Where-Object { $_ -match '^10\.' })) { throw 'SDK missing' }
} catch {
    throw "Could not locate .NET 10 SDK. Please install .NET 10 SDK or ensure it is in PATH."
}

# 2. Read Version Metadata
$csprojPath = Join-Path $ScriptRoot "NovaSonics\NovaSonics.csproj"
if (-not (Test-Path -LiteralPath $csprojPath)) {
    throw "NovaSonics.csproj not found at: $csprojPath"
}

[xml]$csprojXml = Get-Content -LiteralPath $csprojPath -Raw
$version = $csprojXml.Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+(\.\d+)?$') {
    throw "Expected a numeric release version in $csprojPath."
}

Write-Host "[1/5] Target Version: v$version ($Configuration, $Runtime)" -ForegroundColor Green

# Clean & Prepare Directories
$publishDir = Join-Path $ScriptRoot "publish\win-x64"
$distDir = Join-Path $ScriptRoot "dist"

if (Test-Path -LiteralPath $publishDir) {
    Remove-Item -LiteralPath $publishDir -Recurse -Force
}
New-Item -ItemType Directory -Path $publishDir -Force | Out-Null
New-Item -ItemType Directory -Path $distDir -Force | Out-Null

# 5. Dotnet Publish
Write-Host "[2/5] Publishing application binaries..." -ForegroundColor Green
$publishArgs = @(
    "publish",
    $csprojPath,
    "-c", $Configuration,
    "-r", $Runtime,
    "--self-contained", "false",
    "-o", $publishDir,
    "/p:Version=$version",
    "/p:PublishSingleFile=false"
)

& $dotnetCmd @publishArgs
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}

# Clean any stray temp files
Get-ChildItem -LiteralPath $publishDir -Filter "*.pdb" -Recurse | Remove-Item -Force

# Copy standalone portable update script into publish directory
$cliUpdateScript = Join-Path $ScriptRoot "Scripts\update-portable.ps1"
Copy-Item -LiteralPath $cliUpdateScript -Destination (Join-Path $publishDir "update-portable.ps1") -Force

# 6. Package Portable ZIP Archive
Write-Host "[3/5] Creating portable ZIP archive..." -ForegroundColor Green
$zipFilename = "NovaSonics-v$version-Portable-$Runtime.zip"
$zipPath = Join-Path $distDir $zipFilename

if (Test-Path -LiteralPath $zipPath) {
    Remove-Item -LiteralPath $zipPath -Force
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($publishDir, $zipPath)
$zipItem = Get-Item -LiteralPath $zipPath
$zipSizeMb = [math]::Round($zipItem.Length / 1MB, 2)
Write-Host "  -> Portable ZIP created: $zipFilename ($zipSizeMb MB)" -ForegroundColor Cyan

# 7. Locate or Install Inno Setup (ISCC.exe)
Write-Host "[4/5] Locating Inno Setup 6 compiler (ISCC.exe)..." -ForegroundColor Green

function Find-Iscc {
    $candidates = @(
        "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
        "C:\Program Files\Inno Setup 6\ISCC.exe",
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
    )

    $cmd = Get-Command iscc -ErrorAction SilentlyContinue
    if ($cmd) {
        return $cmd.Source
    }

    foreach ($path in $candidates) {
        if (Test-Path $path) {
            return $path
        }
    }

    # Search Program Files
    $searched = Get-ChildItem -Path "C:\Program Files*", "$env:LOCALAPPDATA\Programs" -Filter "ISCC.exe" -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($searched) {
        return $searched.FullName
    }

    return $null
}

$isccPath = Find-Iscc
if (-not $isccPath) {
    Write-Host "Inno Setup compiler not found. Attempting installation via winget..." -ForegroundColor Yellow
    try {
        & winget install --id JrSoftware.InnoSetup --exact --accept-source-agreements --accept-package-agreements --silent
        Start-Sleep -Seconds 3
        $isccPath = Find-Iscc
    } catch {
        Write-Warning "Winget installation failed: $_"
    }
}

if (-not $isccPath) {
    throw "ISCC.exe (Inno Setup 6) could not be located. Please install Inno Setup 6 from https://jrsoftware.org/isinfo.php"
}

Write-Host "  Found Inno Setup at: $isccPath" -ForegroundColor Gray

# 8. Compile Inno Setup Script
$issScriptPath = Join-Path $ScriptRoot "installer\NovaSonics.iss"
if (-not (Test-Path -LiteralPath $issScriptPath)) {
    throw "Installer script not found at: $issScriptPath"
}

Write-Host "Compiling installer script with ISCC..." -ForegroundColor Green
$setupFilename = "NovaSonics-Setup-v$version.exe"
$setupPath = Join-Path $distDir $setupFilename

& $isccPath "/DMyAppVersion=$version" $issScriptPath
if ($LASTEXITCODE -ne 0) {
    throw "Inno Setup compilation failed with exit code $LASTEXITCODE."
}

if (Test-Path -LiteralPath $setupPath) {
    $setupItem = Get-Item -LiteralPath $setupPath
    $setupSizeMb = [math]::Round($setupItem.Length / 1MB, 2)
    Write-Host "  -> Installer created: $setupFilename ($setupSizeMb MB)" -ForegroundColor Cyan
} else {
    throw "Expected setup artifact $setupPath was not created."
}

# 8b. Generate SHA256SUMS.txt manifest for verified in-app & CLI updates
$checksumsPath = Join-Path $distDir "SHA256SUMS.txt"
$checksumLines = @(
    "$((Get-FileHash -LiteralPath $setupPath -Algorithm SHA256).Hash.ToLowerInvariant())  $setupFilename",
    "$((Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant())  $zipFilename"
)
[System.IO.File]::WriteAllLines($checksumsPath, $checksumLines, (New-Object System.Text.UTF8Encoding($false)))
Write-Host "  -> Checksums created: SHA256SUMS.txt" -ForegroundColor Cyan

# 9. Local Installation Sync
if ($SkipLocalUpdate) {
    Write-Host "`n[5/5] Skipping local installation update (-SkipLocalUpdate is set)." -ForegroundColor Yellow
} else {
    Write-Host "`n[5/5] Updating local installed version..." -ForegroundColor Green
    . $cliUpdateScript
    $targetDirs = @(
        "C:\Program Files\NovaSonics",
        "$env:LOCALAPPDATA\Programs\NovaSonics"
    )

    $updatedExePath = $null
    foreach ($targetDir in $targetDirs) {
        if (Test-Path -LiteralPath (Join-Path $targetDir 'NovaSonics.exe') -PathType Leaf) {
            try {
                Write-Host "  Attempting direct update to: $targetDir" -ForegroundColor Cyan
                Stop-NovaSonicsInstallation $targetDir
                Copy-NovaSonicsPayload -Source $publishDir -Destination $targetDir
                Write-Host "  -> Successfully updated local binaries in: $targetDir" -ForegroundColor Green
                $candidateExe = Join-Path $targetDir "NovaSonics.exe"
                if (Test-Path $candidateExe) {
                    $updatedExePath = $candidateExe
                }
            } catch {
                Write-Warning "  Direct update failed for ${targetDir}: $_"
            }
        }
    }

    if ($updatedExePath) {
        Write-Host "  Starting updated NovaSonics from: $updatedExePath" -ForegroundColor Cyan
        Start-Process -FilePath $updatedExePath -WorkingDirectory (Split-Path $updatedExePath -Parent)
    } else {
        Write-Host "  Launching setup installer to apply updates locally..." -ForegroundColor Cyan
        Start-Process -FilePath $setupPath
    }
}

Write-Host "`n=====================================================" -ForegroundColor Green
Write-Host "             BUILD COMPLETED SUCCESSFULLY!           " -ForegroundColor Green
Write-Host "=====================================================" -ForegroundColor Green
Write-Host "Artifacts in dist/:" -ForegroundColor Green
Get-ChildItem -LiteralPath $distDir | ForEach-Object {
    $size = [math]::Round($_.Length / 1MB, 2)
    Write-Host "  $($_.Name) ($size MB)" -ForegroundColor White
}
