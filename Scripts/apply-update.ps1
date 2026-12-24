# The app stages this script and a verified package in its own temporary directory.
param(
    [Parameter(Mandatory)][int]$ParentId,
    [Parameter(Mandatory)][string]$AppDir,
    [Parameter(Mandatory)][string]$Payload,
    [Parameter(Mandatory)][ValidateSet('Installed', 'Portable')][string]$Mode,
    [switch]$ShowErrors
)

$ErrorActionPreference = 'Stop'
$temp = [IO.Path]::GetTempPath().TrimEnd('\')
if ((Split-Path -Parent $PSScriptRoot) -ne $temp -or (Split-Path -Leaf $PSScriptRoot) -notlike 'NovaSonics_Update_*') {
    throw 'The updater must run from a NovaSonics staging directory.'
}

try {
    $parent = Get-Process -Id $ParentId -ErrorAction SilentlyContinue
    if ($parent -and !$parent.WaitForExit(15000)) {
        throw 'NovaSonics is still running. Exit it from the tray and retry the update.'
    }

    if ($Mode -eq 'Portable') {
        . (Join-Path $PSScriptRoot 'update-portable.ps1')
        Copy-NovaSonicsPayload -Source $Payload -Destination $AppDir
    } else {
        $options = @{
            FilePath = $Payload
            ArgumentList = "/SILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /DIR=`"$AppDir`""
            Wait = $true
            PassThru = $true
        }
        foreach ($base in $env:ProgramFiles, ${env:ProgramFiles(x86)}) {
            if ($base -and $AppDir.StartsWith("$base\", [StringComparison]::OrdinalIgnoreCase)) {
                $options.Verb = 'RunAs'
            }
        }
        $setup = Start-Process @options
        if ($setup.ExitCode -ne 0) { throw "Setup failed (exit code $($setup.ExitCode))." }
    }

    Start-Process -FilePath (Join-Path $AppDir 'NovaSonics.exe') -WorkingDirectory $AppDir
} catch {
    if (!$ShowErrors) { throw }
    Add-Type -AssemblyName System.Windows.Forms
    [System.Windows.Forms.MessageBox]::Show($_.Exception.Message, 'NovaSonics update failed') | Out-Null
    exit 1
} finally {
    Remove-Item -LiteralPath $PSScriptRoot -Recurse -Force -ErrorAction SilentlyContinue
}
