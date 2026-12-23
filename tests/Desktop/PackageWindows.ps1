#Requires -Version 7.4
#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Archive,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{64}\z')][string]$Sha256,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{40}\z', Options = 'None')][string]$Revision,
    [Parameter(Mandatory)][string]$FixtureHost,
    [Parameter(Mandatory)][string]$StoreLayout,
    # Output of PackageSigning.ps1: a throwaway-signed candidate, derived refusal archives and signing.json.
    [Parameter(Mandatory)][string]$SigningDirectory
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Set-StrictMode -Version Latest

if (!$IsWindows -or $env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw 'This drill creates a disposable local account on a GitHub-hosted Windows runner.'
}
$repository = Join-Path $PSScriptRoot '../..'
$gitPath = (Get-Command git.exe -CommandType Application | Select-Object -First 1).Source
$id = [guid]::NewGuid().ToString('N').Substring(0, 12)
$stage = Join-Path $env:ProgramFiles "PoeDesktopPackage-$id"
$user = $null
$process = $null
$password = ConvertTo-SecureString ('aA7!' + [guid]::NewGuid().ToString('N')) -AsPlainText -Force
try {
    [void](New-Item -Path $stage -ItemType Directory)
    $user = New-LocalUser -Name "poedesk$id" -Password $password -AccountNeverExpires -Description 'Disposable Desktop package test account'
    & icacls.exe $stage /grant:r "*$($user.SID.Value):(OI)(CI)(RX)" | Out-Null
    Copy-Item -LiteralPath $Archive -Destination (Join-Path $stage 'candidate.zip')
    Copy-Item -LiteralPath $StoreLayout -Destination (Join-Path $stage 'Store layout') -Recurse
    # Only instrument a second, disposable copy. The launcher, manifest, WPF script,
    # transport and production host are from the same unpacked candidate.
    $registered = Join-Path $stage 'Registered'
    Copy-Item -LiteralPath $StoreLayout -Destination $registered -Recurse
    Rename-Item -LiteralPath (Join-Path $registered 'Start-PoeDesktop.ps1') -NewName 'Window.ps1'
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'StoreProbe.ps1') -Destination (Join-Path $registered 'Start-PoeDesktop.ps1')
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'StoreRegistration.ps1') -Destination $stage
    Copy-Item -LiteralPath $FixtureHost -Destination (Join-Path $stage 'Poe.Desktop.Host.Tests.exe')
    foreach ($name in @('Install-PoeDesktopPackage.ps1','New-PoeDesktopPackage.ps1','PackageFiles.ps1','PackageDelivery.ps1','PackageInstallerBuilder.ps1')) {
        Copy-Item -LiteralPath (Join-Path $repository "tools/Desktop/$name") -Destination $stage
    }
    foreach ($name in @('PackageChecks.ps1','PackagePolicy.ps1','PackageUser.ps1','PackagedJourney.ps1','PackagedWindow.ps1')) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $name) -Destination $stage
    }
    Copy-Item -LiteralPath (Join-Path $repository 'docs/collaboration/desktop-package.md') -Destination $stage
    foreach ($name in @('signing.json','signed.zip','tampered.zip','mixed.zip')) {
        Copy-Item -LiteralPath (Join-Path $SigningDirectory $name) -Destination $stage
    }
    $signing = Get-Content -LiteralPath (Join-Path $SigningDirectory 'signing.json') -Raw | ConvertFrom-Json
    Copy-Item -LiteralPath (Join-Path $SigningDirectory $signing.installer.file) -Destination $stage
    $start = [Diagnostics.ProcessStartInfo]::new((Join-Path $PSHOME 'pwsh.exe'))
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.LoadUserProfile = $true
    $start.UserName = $user.Name
    $start.Domain = '.'
    $start.Password = $password
    $start.WorkingDirectory = [Environment]::SystemDirectory
    $start.Environment.Clear()
    foreach ($name in @('SystemRoot','WINDIR','SystemDrive','ProgramData','ProgramFiles','ProgramFiles(x86)','ProgramW6432',
            'ALLUSERSPROFILE','PUBLIC','COMPUTERNAME','NUMBER_OF_PROCESSORS','PROCESSOR_ARCHITECTURE','OS','PATHEXT','ComSpec')) {
        $value = [Environment]::GetEnvironmentVariable($name)
        if ($value) { $start.Environment[$name] = $value }
    }
    $start.Environment['PATH'] = @([Environment]::SystemDirectory, $env:SystemRoot, $PSHOME, (Split-Path $gitPath)) -join ';'
    $start.Environment['USERNAME'] = $user.Name
    $start.Environment['POWERSHELL_TELEMETRY_OPTOUT'] = '1'
    foreach ($arg in @('-NoLogo','-NoProfile','-NonInteractive','-File',(Join-Path $stage 'PackageUser.ps1'),
            '-Sha256',$Sha256,'-Revision',$Revision,'-Sid',$user.SID.Value)) {
        $start.ArgumentList.Add($arg)
    }
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $process = [Diagnostics.Process]::Start($start)
    $output = $process.StandardOutput.ReadToEndAsync()
    $errors = $process.StandardError.ReadToEndAsync()
    if (!$process.WaitForExit(600000)) { throw 'Packaged Desktop checks timed out under the standard account.' }
    Write-Host $output.GetAwaiter().GetResult()
    if ($process.ExitCode -ne 0) { throw "Packaged Desktop checks failed ($($process.ExitCode)).`n$($errors.GetAwaiter().GetResult())" }
} finally {
    try {
        if ($process) {
            if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit() }
            $process.Dispose()
        }
        if ($user) {
            try {
                $profile = Get-CimInstance -ClassName Win32_UserProfile -Filter "SID='$($user.SID.Value)'"
                if ($profile) { $profile | Remove-CimInstance }
            } finally { Remove-LocalUser -SID $user.SID }
        }
    } finally {
        $password.Dispose()
        if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
    }
}
