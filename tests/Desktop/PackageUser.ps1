#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Sha256,
    [Parameter(Mandatory)][string]$Revision,
    [Parameter(Mandatory)][string]$Sid
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
try {
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    if ($identity.User.Value -cne $Sid -or $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Expected the disposable standard account for the packaged Desktop checks.'
    }
} finally { $identity.Dispose() }

# Populate the child environment from the profile loaded for the disposable account.
$env:USERPROFILE = [Environment]::GetFolderPath('UserProfile')
$env:APPDATA = [Environment]::GetFolderPath('ApplicationData')
$env:LOCALAPPDATA = [Environment]::GetFolderPath('LocalApplicationData')
if (!$env:USERPROFILE -or !$env:LOCALAPPDATA) { throw 'The standard account profile is unavailable.' }
$env:TEMP = Join-Path $env:LOCALAPPDATA 'Temp'
$env:TMP = $env:TEMP
[void][IO.Directory]::CreateDirectory($env:TEMP)
$pwsh = Join-Path $PSHOME 'pwsh.exe'

& (Join-Path $PSScriptRoot 'PackageChecks.ps1') -ToolsDirectory $PSScriptRoot
$parent = Join-Path $env:LOCALAPPDATA 'Poe Desktop package checks'
[void](New-Item -Path $parent -ItemType Directory)
$destination = Join-Path $parent 'installed preview'
$archive = Join-Path $PSScriptRoot 'candidate.zip'
& (Join-Path $PSScriptRoot 'Install-PoeDesktopPackage.ps1') -Archive $archive -Sha256 $Sha256 -Revision $Revision -Destination $destination | Out-Null
# Start WPF from the installed files with no checkout working directory.
Push-Location -LiteralPath $env:USERPROFILE
try {
    & $pwsh -NoProfile -NonInteractive -STA -File (Join-Path $destination 'Start-PoeDesktop.ps1') -CheckLayout
    if ($LASTEXITCODE -ne 0) { throw 'The installed Desktop layout check failed.' }

    $start = [Diagnostics.ProcessStartInfo]::new((Join-Path $destination 'Poe.Desktop.Host.exe'))
    $start.ArgumentList.Add('--session')
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.WorkingDirectory = $env:USERPROFILE
    $start.RedirectStandardInput = $true
    $start.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $hostProcess = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $hostProcess.StandardOutput.ReadToEndAsync()
        $stderr = $hostProcess.StandardError.ReadToEndAsync()
        $hostProcess.StandardInput.NewLine = "`n"
        $hostProcess.StandardInput.WriteLine('{"op":"status"}')
        $hostProcess.StandardInput.Close()
        if (!$hostProcess.WaitForExit(30000)) { throw 'The disabled Desktop host did not exit after EOF.' }
        if ($hostProcess.ExitCode -ne 0) { throw "The disabled Desktop host exited with code $($hostProcess.ExitCode)." }
        $status = $stdout.GetAwaiter().GetResult() | ConvertFrom-Json -AsHashtable
        if ($status['ok'] -ne $true -or $status['agents'] -isnot [array] -or $status['agents'].Count -ne 0 -or
            $status['history'] -isnot [array] -or $status['history'].Count -ne 0 -or $null -ne $status['room'] -or
            $null -ne $status['preview']) {
            throw 'Unexpected status from the fresh disabled Desktop host.'
        }
        $null = $stderr.GetAwaiter().GetResult()
    } finally {
        if (!$hostProcess.HasExited) { $hostProcess.Kill($true); $hostProcess.WaitForExit() }
        $hostProcess.Dispose()
    }
    Write-Host 'PASS installed WPF layout and disabled production host under a standard Windows account'

    & (Join-Path $PSScriptRoot 'PackagedJourney.ps1') -PackageDirectory $destination `
        -FixtureHost (Join-Path $PSScriptRoot 'Poe.Desktop.Host.Tests.exe')

    Remove-Item -LiteralPath $destination -Recurse
    if (Test-Path -LiteralPath $destination) { throw 'The standard account could not remove the installed Desktop package.' }
    & (Join-Path $PSScriptRoot 'Install-PoeDesktopPackage.ps1') -Archive $archive -Sha256 $Sha256 -Revision $Revision -Destination $destination | Out-Null
    if (!(Test-Path -LiteralPath (Join-Path $destination 'Poe.Desktop.Host.exe') -PathType Leaf)) { throw 'The standard account could not reinstall the verified Desktop package.' }
    Remove-Item -LiteralPath $destination -Recurse
    Write-Host 'PASS per-user package removal and verified reinstall'
} finally { Pop-Location }
