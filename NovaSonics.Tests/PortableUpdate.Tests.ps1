# Exercise the CLI and in-app scripts with no network, process stops or launches.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$root = Join-Path ([IO.Path]::GetTempPath()) ([IO.Path]::GetRandomFileName())
$payload = Join-Path $root 'payload'
$target = Join-Path $root "User's `$audio [test]"
$scripts = Join-Path $PSScriptRoot '..\Scripts'
$zipName = 'NovaSonics-v99.0.0-Portable-win-x64.zip'
$zip = Join-Path $root $zipName
$url = 'https://github.com/brazaoo4/novasonics/releases/download/v99.0.0'
$asset = $zipName
$assetUrl = $url
function Invoke-RestMethod {
    @{ tag_name = 'v99.0.0'; assets = @(
        @{ name = $asset; browser_download_url = "$assetUrl/$asset" }
        @{ name = 'SHA256SUMS.txt'; browser_download_url = "$url/SHA256SUMS.txt" }
    ) }
}
function Invoke-WebRequest {
    param($Uri, $OutFile)
    if ($Uri -eq "$url/$zipName") { Copy-Item -LiteralPath $zip -Destination $OutFile }
    elseif ($Uri -eq "$url/SHA256SUMS.txt") { Set-Content -LiteralPath $OutFile -Value $manifest }
    else { throw "Unexpected URL: $Uri" }
}
function Get-Process {
    param($Name, $Id)
    if ($Name) { [pscustomobject]@{ Path = "$root\unrelated\NovaSonics.exe"; HasExited = $false } }
}
function Stop-Process { throw 'Unexpected process stop' }
$launches = [Collections.Generic.List[string]]::new()
$setupThrow = $null
function Start-Process {
    param($FilePath, $ArgumentList, [switch]$PassThru)
    $launches.Add($FilePath)
    if ($PassThru) {
        if ($setupThrow) { throw $setupThrow }
        if (!$ArgumentList.Contains("/DIR=`"$target`"")) { throw 'Incorrect installation directory' }
        return [pscustomobject]@{ ExitCode = $setupExitCode }
    }
}

function Assert-Failure([scriptblock]$Action, [string]$Expected) {
    try { & $Action }
    catch {
        if ($_.Exception.Message -like "*$Expected*") { return }
        throw
    }
    throw "Expected an error containing '$Expected'."
}

function Test-Apply([string]$Mode) {
    $stage = Join-Path ([IO.Path]::GetTempPath()) ("NovaSonics_Update_" + [IO.Path]::GetRandomFileName())
    [IO.Directory]::CreateDirectory($stage) | Out-Null
    try {
        Copy-Item -LiteralPath "$scripts\apply-update.ps1", "$scripts\update-portable.ps1" -Destination $stage
        $package = if ($Mode -eq 'Installed') { "$stage\Setup.exe" } else { $payload }
        & "$stage\apply-update.ps1" -ParentId 123 -AppDir $target -Payload $package -Mode $Mode
    } finally {
        if (Test-Path -LiteralPath $stage) {
            Remove-Item -LiteralPath $stage -Recurse -Force
            throw 'The updater left its staging directory behind.'
        }
    }
}

try {
    [IO.Directory]::CreateDirectory("$target\Resources") | Out-Null
    [IO.Directory]::CreateDirectory("$payload\Resources") | Out-Null
    Set-Content "$payload\NovaSonics.exe" 'new'
    Set-Content "$payload\NovaSonics.dll" 'new'
    Set-Content "$payload\NovaSonics.deps.json" '{}'
    Set-Content "$payload\NovaSonics.runtimeconfig.json" '{}'
    Set-Content "$payload\Resources\categories.json" 'new'
    Set-Content -LiteralPath "$target\NovaSonics.exe" -Value 'old'
    Set-Content -LiteralPath "$target\NovaSonics.dll" -Value 'old'
    Set-Content -LiteralPath "$target\NovaSonics.deps.json" -Value '{"targets":{"win-x64":{"NAudio/1.0":{"runtime":{"lib/NAudio.dll":{}}}}}}'
    Set-Content -LiteralPath "$target\NAudio.dll" -Value 'legacy'
    $others = 'other.dll', 'other.pdb', 'update.ps1', 'NAudio.Midi.dll', 'Resources\custom.json'
    foreach ($file in $others) { Set-Content -LiteralPath "$target\$file" -Value 'unrelated' }
    Compress-Archive "$payload\*" -DestinationPath $zip
    $hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash
    $manifest = "$hash  $zipName"
    & "$scripts\update-portable.ps1" -TargetDir $target -Force
    if (!$launches.Contains("$target\NovaSonics.exe") -or (Get-Content -LiteralPath "$target\NovaSonics.dll") -ne 'new') {
        throw 'Payload was not installed'
    }
    if (Test-Path -LiteralPath "$target\NAudio.dll") { throw 'Legacy dependency was not retired' }
    if ((Get-Content -LiteralPath "$target\Resources\categories.json") -ne 'new') { throw 'Missing nested resource' }
    foreach ($file in $others) {
        if ((Get-Content -LiteralPath "$target\$file") -ne 'unrelated') { throw "Changed unrelated $file" }
    }

    # Test the actual shipped alias without keeping a second updater in this tree.
    # A source archive or shallow checkout might omit the historical tag.
    $repo = Split-Path -Parent $PSScriptRoot
    if ((Test-Path -LiteralPath "$repo\.git") -and (Get-Command git -ErrorAction SilentlyContinue) -and
        (git -C $repo tag --list v1.1.4)) {
        $original = git -C $repo show v1.1.4:Scripts/update-portable.ps1
        foreach ($newline in "`n", "`r`n") {
            [IO.File]::WriteAllText("$target\update.ps1", ($original -join $newline) + $newline)
            Test-Apply Portable
            if (Test-Path -LiteralPath "$target\update.ps1") { throw 'Legacy update.ps1 was not retired' }
        }
        [IO.File]::WriteAllText("$target\update.ps1", ($original -join "`n") + "`n# local edit`n")
        Test-Apply Portable
        if (!(Test-Path -LiteralPath "$target\update.ps1")) { throw 'Deleted an edited update.ps1' }
        Write-Host 'Verified v1.1.4 updater cleanup with LF, CRLF and a local edit.'
    } else {
        Write-Warning 'Legacy script fixture unavailable: v1.1.4 is missing from this checkout.'
    }

    $launches.Clear()
    $manifest = "$('0' * 64) *dist/$zipName"
    Assert-Failure { & "$scripts\update-portable.ps1" -TargetDir $target -Force } 'SHA-256 mismatch'
    $manifest = "$hash  $zipName`n$manifest"
    Assert-Failure { & "$scripts\update-portable.ps1" -TargetDir $target -Force } 'Conflicting SHA-256'
    $manifest = "$hash  another.zip"
    Assert-Failure { & "$scripts\update-portable.ps1" -TargetDir $target -Force } 'No SHA-256 entry'
    $asset = 'NovaSonics-v99.0.0-Portable-win-arm64.zip'
    Assert-Failure { & "$scripts\update-portable.ps1" -TargetDir $target -Force } 'portable ZIP release asset'
    $asset = $zipName
    $assetUrl = $url.Replace('v99.0.0', 'v98.0.0')
    Assert-Failure { & "$scripts\update-portable.ps1" -TargetDir $target -Force } 'Untrusted download URL'
    $assetUrl = $url
    Compress-Archive "$payload\NovaSonics.exe" -DestinationPath $zip -Force
    $manifest = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash + "  $zipName"
    Assert-Failure { & "$scripts\update-portable.ps1" -TargetDir $target -Force } 'Missing NovaSonics.dll'
    Copy-Item "$payload\NovaSonics.exe" -Destination "$payload\Resources"
    Compress-Archive "$payload\*" -DestinationPath $zip -Force
    $manifest = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash + "  $zipName"
    Assert-Failure { & "$scripts\update-portable.ps1" -TargetDir $target -Force } 'single NovaSonics.exe'
    Remove-Item -LiteralPath "$payload\Resources\NovaSonics.exe"
    if ($launches.Count) { throw 'Launched an unverified update' }

    Set-Content -LiteralPath "$target\NovaSonics.deps.json" -Value '{invalid'
    Set-Content -LiteralPath "$target\NAudio.dll" -Value 'preserve'
    Test-Apply Portable
    if ((Get-Content -LiteralPath "$target\NAudio.dll") -ne 'preserve') { throw 'Pruned with an invalid manifest' }
    if ($launches.Count -ne 1 -or $launches[0] -ne "$target\NovaSonics.exe") { throw 'Failed portable restart' }
    Remove-Item -LiteralPath "$target\NovaSonics.deps.json"
    Test-Apply Portable
    if ((Get-Content -LiteralPath "$target\NAudio.dll") -ne 'preserve') { throw 'Pruned with no prior manifest' }
    $launches.Clear()
    $setupExitCode = 7
    Assert-Failure { Test-Apply Installed } 'exit code 7'
    if ($launches.Count -ne 1 -or $launches[0] -notlike '*\Setup.exe') { throw 'Restarted after a failed installation' }
    $launches.Clear()
    $setupExitCode = 0
    Test-Apply Installed
    if ($launches.Count -ne 2 -or $launches[1] -ne "$target\NovaSonics.exe") { throw 'Failed installed restart' }
    $launches.Clear()
    $setupThrow = [System.ComponentModel.Win32Exception]::new(1223)
    try { Test-Apply Installed } finally { $setupThrow = $null }
    if ($launches.Count -ne 2 -or $launches[1] -ne "$target\NovaSonics.exe") { throw 'Cancelled UAC did not relaunch NovaSonics' }
    $launches.Clear()
    Set-Content -LiteralPath "$target\NovaSonics.dll" -Value 'working version'
    Set-Content -LiteralPath "$payload\a-new.dll" -Value 'new'
    Set-Content -LiteralPath "$payload\z-locked.dll" -Value 'new'
    Set-Content -LiteralPath "$target\z-locked.dll" -Value 'locked'
    if ($original) {
        [IO.File]::WriteAllText("$target\update.ps1", ($original -join "`n") + "`n")
    }
    $lock = [IO.File]::Open("$target\z-locked.dll", 'Open', 'Read', 'None')
    try {
        $failed = $false
        try { Test-Apply Portable } catch { $failed = $true }
        if (!$failed -or $launches.Count) { throw 'Expected a failed update with no restart' }
        if ((Get-Content -LiteralPath "$target\NovaSonics.dll") -ne 'working version') { throw 'Partial update left mixed binaries' }
        if (Test-Path -LiteralPath "$target\a-new.dll") { throw 'Partial update left newly added files' }
        if ($original -and !(Test-Path -LiteralPath "$target\update.ps1")) { throw 'Failed update removed the previous updater' }
    } finally { $lock.Dispose() }
    Write-Host 'Updater tests passed.'
}
finally {
    Remove-Item -LiteralPath $root -Recurse -Force
}
