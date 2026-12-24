#Requires -Version 5.1
# Called only by PackageUser.ps1 on the disposable GitHub-hosted machine.
param([string]$Sid)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
function Test-LoggedOffRegistration([string]$Detail) {
    $Detail -match '\b0x80073D19\b' -and $Detail -match 'user was logged off' -and
        $Detail -notmatch 'access (was |is )?denied|0x80070005|microsoft\.system\.package\.metadata'
}
# Dot-sourcing from StoreChecks loads just the portable classifier.
if ($MyInvocation.InvocationName -eq '.') { return }
if (!$Sid) { throw 'Missing disposable user SID.' }
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
try {
    if ($identity.User.Value -cne $Sid -or $env:USERNAME -cnotmatch '^poedesk[a-f0-9]{12}$' -or
        [Security.Principal.WindowsPrincipal]::new($identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Expected the standard Desktop drill account.'
    }
} finally { $identity.Dispose() }
$enabled = Get-ItemPropertyValue -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock' `
    -Name AllowDevelopmentWithoutDevLicense -ErrorAction SilentlyContinue
if ($enabled -ne 1) {
    Write-Host 'SKIP registered fixture. The runner does not already allow development registration.'
    return
}
# AppX writes microsoft.system.package.metadata beside the manifest. Keep the
# staged candidate read-only. Only this disposable user's fixture is writable.
$layout = Join-Path $env:USERPROFILE 'PoeRegistration'
if (Test-Path -LiteralPath $layout) { throw 'Expected a fresh registration directory.' }
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Store layout') -Destination $layout -Recurse
Rename-Item -LiteralPath (Join-Path $layout 'Start-PoeDesktop.ps1') -NewName 'Window.ps1'
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'StoreProbe.ps1') -Destination (Join-Path $layout 'Start-PoeDesktop.ps1')
$manifest = Join-Path $layout 'AppxManifest.xml'
$name = 'PoeDesktop.OfflineFixture'
$xml = [xml][IO.File]::ReadAllText($manifest)
$proof = Join-Path $env:USERPROFILE 'PoeFixtureStatus.txt'
if ($xml.Package.Identity.Name -cne $name -or $xml.Package.Identity.Publisher -cne 'CN=PoeDesktopOfflineFixture' -or
    (Get-AppxPackage -Name $name) -or (Test-Path -LiteralPath $proof)) {
    throw 'Expected a fresh fixture package and profile.'
}
try {
    Add-AppxPackage -Register $manifest
} catch {
    # A temporary profile loaded by the runner may have no interactive AppX logon.
    # Never suppress file access, manifest, identity or application failures.
    if ((Test-LoggedOffRegistration $_.Exception.Message) -and !(Get-AppxPackage -Name $name)) {
        Write-Host 'SKIP registered fixture. Windows reports the disposable account as logged off (0x80073D19).'
        return
    }
    throw
}
try {
    $package = Get-AppxPackage -Name $name
    if (!$package -or $package.InstallLocation -ine $layout) { throw 'Incorrect fixture registration.' }
    $family = $package.PackageFamilyName
    $db = Join-Path $env:LOCALAPPDATA "Packages\$family\LocalState\PoeDesktop\Rooms\rooms.sqlite"
    if (Test-Path -LiteralPath $db) { throw 'The fixture already has a database.' }
    # No -PreventBreakaway here. The launcher itself must keep the shell and host in the package.
    Invoke-CommandInDesktopPackage -PackageFamilyName $family -AppId PoeDesktop `
        -Command (Join-Path $layout 'PoeDesktop.exe') -Args '--check-layout'
    $wait = [Diagnostics.Stopwatch]::StartNew()
    while (!(Test-Path -LiteralPath $proof) -and $wait.Elapsed.TotalSeconds -lt 90) { Start-Sleep -Milliseconds 200 }
    if (!(Test-Path -LiteralPath $proof)) { throw 'The registered launcher did not reach the status probe.' }
    $status = [IO.File]::ReadAllText($proof)
    if ($status -cin 'No PowerShell identity','Window layout failed','Production host status failed') { throw $status }
    if ($status -cne $family) { throw 'PowerShell ran with a different package identity.' }
    if (!(Test-Path -LiteralPath $db -PathType Leaf)) { throw 'The registered host did not create a LocalState database.' }
    Write-Host 'PASS registered fixture launcher, PowerShell identity, production status and LocalState database'
} finally {
    $registered = Get-AppxPackage -Name $name
    if ($registered -and $registered.InstallLocation -ieq $layout) {
        Remove-AppxPackage -Package $registered.PackageFullName
    }
}
