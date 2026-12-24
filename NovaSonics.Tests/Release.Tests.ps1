# Validate a completed build without executing the installer or touching a live installation.
param([string]$Root = (Split-Path -Parent $PSScriptRoot))
$ErrorActionPreference = 'Stop'
$Root = (Resolve-Path -LiteralPath $Root).ProviderPath
$dist = Join-Path $Root 'dist'
$publish = Join-Path $Root 'publish\win-x64'
[xml]$project = Get-Content -LiteralPath (Join-Path $Root 'NovaSonics\NovaSonics.csproj') -Raw
$version = $project.Project.PropertyGroup.Version
if ($env:GITHUB_REF_TYPE -eq 'tag' -and $env:GITHUB_REF_NAME -ne "v$version") {
    throw "Release tag $env:GITHUB_REF_NAME disagrees with project version v$version."
}
$assemblyVersion = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $publish 'NovaSonics.dll')).Version
if ($assemblyVersion.ToString(([Version]$version).ToString().Split('.').Count) -ne $version) {
    throw "Published assembly version $assemblyVersion disagrees with project version $version."
}
$setup = "NovaSonics-Setup-v$version.exe"
$portable = "NovaSonics-v$version-Portable-win-x64.zip"
$checksums = Get-Content -LiteralPath (Join-Path $dist 'SHA256SUMS.txt')
if ($checksums.Count -ne 2) { throw 'Expected exactly two release checksums.' }
foreach ($name in $setup, $portable) {
    $hash = (Get-FileHash -LiteralPath (Join-Path $dist $name) -Algorithm SHA256).Hash
    if ("$hash  $name" -notin $checksums) { throw "Missing or incorrect checksum for $name" }
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::OpenRead((Join-Path $dist $portable))
try {
    $files = @{}
    foreach ($entry in $archive.Entries) {
        if (!$entry.Name) { continue }
        $name = $entry.FullName.Replace('/', '\')
        if ($name -match '\.pdb$|^\\|:|(^|\\)\.\.(\\|$)' -or $files.ContainsKey($name)) { throw "Unexpected ZIP entry: $name" }
        $stream = $entry.Open()
        try { $files[$name] = (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash }
        finally { $stream.Dispose() }
    }
    foreach ($required in 'NovaSonics.exe', 'NovaSonics.dll', 'NovaSonics.deps.json', 'NovaSonics.runtimeconfig.json',
                          'Resources\default_app_categories.json', 'update-portable.ps1', 'NAudio.Wasapi.dll', 'HidSharp.dll') {
        if (!$files.ContainsKey($required)) { throw "Missing ZIP entry: $required" }
    }
    foreach ($retired in 'update.ps1', 'NAudio.dll', 'NAudio.Asio.dll', 'NAudio.Midi.dll', 'NAudio.WinForms.dll', 'NAudio.WinMM.dll',
                         'Microsoft.Windows.SDK.NET.dll', 'WinRT.Runtime.dll', 'Microsoft.Toolkit.Uwp.Notifications.dll') {
        if ($files.ContainsKey($retired)) { throw "Retired file returned to the portable release: $retired" }
    }
    $deps = Get-Content -LiteralPath (Join-Path $publish 'NovaSonics.deps.json') -Raw | ConvertFrom-Json
    $target = $deps.targets.PSObject.Properties[$deps.runtimeTarget.name].Value
    if (!$target -or $deps.runtimeTarget.name -notlike '*/win-x64') { throw 'Expected win-x64 runtime dependencies.' }
    foreach ($library in $target.PSObject.Properties.Value) {
        foreach ($asset in $library.runtime.PSObject.Properties.Name) {
            if (!$files.ContainsKey([IO.Path]::GetFileName($asset))) { throw "Missing runtime library: $asset" }
        }
    }
    $published = @(Get-ChildItem -LiteralPath $publish -File -Recurse)
    if ($published.Count -ne $files.Count) { throw 'Portable file count differs from published build.' }
    foreach ($file in $published) {
        $name = $file.FullName.Substring($publish.Length + 1)
        if ($files[$name] -ne (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash) {
            throw "ZIP differs from published build: $name"
        }
    }
    Write-Host "Release v$version verified: both checksums and $($files.Count) portable files."
} finally { $archive.Dispose() }

# Exercise the exact copy helper that ships in the release, without invoking
# the network, process-management or launch paths of the standalone script.
$temp = Join-Path ([IO.Path]::GetTempPath()) ([IO.Path]::GetRandomFileName())
try {
    $sourceDir = Join-Path $temp 'extracted'
    $installDir = Join-Path $temp "User's audio [portable]"
    [IO.Compression.ZipFile]::ExtractToDirectory((Join-Path $dist $portable), $sourceDir)
    . (Join-Path $sourceDir 'update-portable.ps1')
    Copy-NovaSonicsPayload -Source $sourceDir -Destination $installDir
    Set-Content -LiteralPath "$installDir\notes.txt" -Value 'keep me'
    Set-Content -LiteralPath "$installDir\NovaSonics.dll" -Value 'replace me'
    Copy-NovaSonicsPayload -Source $sourceDir -Destination $installDir
    foreach ($name in $files.Keys) {
        if ((Get-FileHash -LiteralPath (Join-Path $installDir $name) -Algorithm SHA256).Hash -ne $files[$name]) {
            throw "Installed file differs from ZIP: $name"
        }
    }
    if ((Get-Content -LiteralPath "$installDir\notes.txt") -ne 'keep me') { throw 'Portable update changed a user file.' }
    Write-Host 'Shipped updater verified on a fresh directory and an existing copy.'
} finally {
    if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Recurse -Force }
}
