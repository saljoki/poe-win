#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Payload,
    [switch]$OnDemand,
    [ValidatePattern('\A[0-9A-Fa-f]{64}\z')][string]$ExpectedSha256
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (-not [Environment]::Is64BitProcess -or $env:PROCESSOR_ARCHITECTURE -ne 'AMD64') { throw 'Use x64 Windows PowerShell.' }
$root = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'PoeWin'
$state = Join-Path $root 'state'
$payloadPath = (Resolve-Path -LiteralPath $Payload).ProviderPath
$files = @('PoeWin.exe')
foreach ($file in $files) {
    if (-not [IO.File]::Exists((Join-Path $payloadPath $file))) { throw "Missing published file $file" }
}
foreach ($file in @('PoeWin.dll', 'PoeWin.runtimeconfig.json')) {
    if ([IO.File]::Exists((Join-Path $payloadPath $file))) {
        throw "Framework-dependent payload refused ($file present). Publish with -r win-x64."
    }
}
$pinned = $PSBoundParameters.ContainsKey('ExpectedSha256')
function Assert-PoePayloadHash([string]$Path) {
    if ((Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ine $ExpectedSha256) {
        throw 'Installed PoeWin.exe does not match the expected SHA-256.'
    }
}
if ($pinned) { Assert-PoePayloadHash (Join-Path $payloadPath 'PoeWin.exe') }
$tasks = @('PoeWin-Fixture', 'PoeWin-Recover', 'PoeWin-Health', 'PoeWin-Triage')
$existing = Test-Path -LiteralPath $root
$identityFile=Join-Path $state 'installation.id'
if ($existing -and (-not [IO.File]::Exists($identityFile) -or [IO.File]::ReadAllText($identityFile) -cne 'PoeWin-v1')) {
    throw "Unrecognized installation at $root. Inspect from the console."
}
function Assert-PlainDirectory([string]$Path) {
    [IO.Directory]::CreateDirectory($Path) | Out-Null
    if ((Get-Item -Force -LiteralPath $Path).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "Reparse directory refused: $Path"
    }
}
Assert-PlainDirectory $root
Assert-PlainDirectory $state
$systemSid = [Security.Principal.SecurityIdentifier]'S-1-5-18'
$adminSid = [Security.Principal.SecurityIdentifier]'S-1-5-32-544'
function New-PrivateAcl {
    $acl = New-Object Security.AccessControl.DirectorySecurity
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($sid in @($systemSid, $adminSid)) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
    }
    return $acl
}
Set-Acl -LiteralPath $state -AclObject (New-PrivateAcl)
$guard = [IO.File]::Open((Join-Path $state 'supervisor.lock'),'OpenOrCreate','ReadWrite','None')
try {
    if (-not $existing) {
        # Publish ownership before creating the account or registering the
        # package. A later failure can then use the normal retry or uninstall.
        $id=[IO.File]::Open($identityFile,'CreateNew','Write','None')
        try {
            $bytes=[Text.Encoding]::ASCII.GetBytes('PoeWin-v1')
            $id.Write($bytes,0,$bytes.Length); $id.Flush($true)
        } finally { $id.Dispose() }
    }
    . (Join-Path $PSScriptRoot 'TaskOwnership.ps1')
    $ownerFile = Join-Path $state 'task-owner'
    $taskTag = if ([IO.File]::Exists($ownerFile)) { [IO.File]::ReadAllText($ownerFile) } else { 'PoeWin:' + [guid]::NewGuid() }
    foreach ($name in $tasks) { Assert-PoeTask $name $taskTag }
    [IO.File]::WriteAllText($ownerFile,$taskTag)
    $account = 'PoeWinWorker'
    $sidFile = Join-Path $state 'worker.sid'
    $keyFile = Join-Path $state 'worker.dpapi'
    $user = Get-LocalUser -Name $account -ErrorAction SilentlyContinue
    if ($user) {
        if (-not (Test-Path -LiteralPath $sidFile) -or
            $user.SID.Value -ne [IO.File]::ReadAllText($sidFile) -or -not [IO.File]::Exists($keyFile)) {
            throw 'Worker identity is unrecognized. Refusing to adopt or reset the account.'
        }
    } else {
        if (Test-Path -LiteralPath $sidFile) { throw 'Recorded worker account is missing.' }
        Add-Type -AssemblyName System.Security
        $random = New-Object byte[] 36
        $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
        try { $rng.GetBytes($random) } finally { $rng.Dispose() }
        $password = [Convert]::ToBase64String($random) + 'aA1!'
        $bytes = [Text.Encoding]::UTF8.GetBytes($password)
        try {
            $cipher = [Security.Cryptography.ProtectedData]::Protect($bytes,$null,'LocalMachine')
            [IO.File]::WriteAllBytes($keyFile, $cipher)
            $user = New-LocalUser -Name $account -Password (ConvertTo-SecureString $password -AsPlainText -Force) -PasswordNeverExpires -UserMayNotChangePassword
            [IO.File]::WriteAllText($sidFile,$user.SID.Value)
        } finally { [Array]::Clear($bytes,0,$bytes.Length); $password = $null }
    }
    if ((Get-LocalGroupMember -SID $adminSid).SID.Value -contains $user.SID.Value) {
        throw 'Refusing an administrator worker.'
    }
    # Older work-<SID> directories are retained for inspection. The LPAC
    # receives no ACL there. Its sole workspace is the registered package store.
    $probe = Join-Path $root ('write-probe-' + $user.SID.Value + '.dat')
    if (-not [IO.File]::Exists($probe)) {
        [IO.File]::Open($probe, 'CreateNew', 'Write', 'None').Dispose()
        $probeAcl = Get-Acl -LiteralPath $probe
        $probeAcl.SetAccessRule([Security.AccessControl.FileSystemAccessRule]::new($user.SID,'Write','Allow'))
        Set-Acl -LiteralPath $probe -AclObject $probeAcl
    }
    $exeHash = if ($pinned) { $ExpectedSha256.ToUpperInvariant() } else {
        (Get-FileHash -LiteralPath (Join-Path $payloadPath 'PoeWin.exe')).Hash
    }
    $version = $exeHash + (Get-FileHash -LiteralPath (Join-Path $PSScriptRoot 'Supervise.ps1')).Hash
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $key = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::ASCII.GetBytes($version))).Replace('-','') }
    finally { $sha.Dispose() }
    $app = Join-Path $root $key
    $image = Join-Path $app 'PoeWin.exe'
    if ($pinned) {
        # Check the copied bytes in the protected installation tree before replacing
        # an existing version. A failed reinstall must leave the last good image intact.
        $stage = Join-Path $root ([guid]::NewGuid().ToString('N') + '.pending')
        try {
            [IO.File]::Copy((Join-Path $payloadPath 'PoeWin.exe'), $stage)
            Assert-PoePayloadHash $stage
            Assert-PlainDirectory $app
            Move-Item -LiteralPath $stage -Destination $image -Force
            Assert-PoePayloadHash $image
        } finally {
            if ([IO.File]::Exists($stage)) { [IO.File]::Delete($stage) }
        }
    } else {
        Assert-PlainDirectory $app
        Copy-Item -LiteralPath (Join-Path $payloadPath 'PoeWin.exe') -Destination $image -Force
    }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Supervise.ps1') -Destination $app -Force
    . (Join-Path $PSScriptRoot WorkerPackage.ps1)
    [IO.File]::WriteAllText((Join-Path $state 'worker-package-version'),$key)
    $package=Invoke-PoeWorkerPackage $state $key provision
    [IO.File]::WriteAllText((Join-Path $state ("worker-package-grant-"+$key)),$package.Value)
    Grant-PoeWorkerRead $root $package Traverse
    Grant-PoeWorkerRead $app $package Traverse
    Grant-PoeWorkerRead (Join-Path $app 'PoeWin.exe') $package ReadAndExecute
    foreach ($entry in @(@('ledger.jsonl',''), @('duration','3'))) {
        $path = Join-Path $state $entry[0]
        if (-not [IO.File]::Exists($path)) { [IO.File]::WriteAllText($path,$entry[1]) }
    }
    $sysPS = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe'
    . (Join-Path $PSScriptRoot 'PilotTasks.ps1')
    Register-PoePilotTasks -App $app -PowerShell $sysPS -Tag $taskTag -OnDemand:$OnDemand
    [IO.File]::WriteAllText((Join-Path $state 'version'),$key)
} finally { $guard.Dispose() }
& (Join-Path $app 'PoeWin.exe') recover
if ($LASTEXITCODE) { throw 'Installed state recovery failed.' }
Write-Output "Installed scheduled fixture. Dashboard: $state\dashboard.html"
