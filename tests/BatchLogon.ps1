# Runs in a child scope. Fake policy calls never load Windows security APIs.
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot '../install/BatchLogon.ps1')
$dir=Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N'))
$sid='S-1-5-21-1-2-3-1000'
$marker=Join-Path $dir "batch-owned-$sid"
$bytes=[byte[]]@(0,1,2)
$password=ConvertTo-SecureString 'offline-fixture' -AsPlainText -Force
$rights=@{}
$events=New-Object 'System.Collections.Generic.List[string]'
$results=New-Object 'System.Collections.Generic.Queue[int]'
function Get-PoeBatchResult([string]$Name,[SecureString]$Password) { return $results.Dequeue() }
function Test-PoeDirectRight([byte[]]$Bytes,[string]$Right) { return $rights.Contains($Right) }
function Set-PoeDirectBatchRight([byte[]]$Bytes,[bool]$Grant) {
    if ($Grant) {
        if (-not [IO.File]::Exists($marker)) { throw 'Missing write-ahead grant ownership' }
        $rights['SeBatchLogonRight']=$true; $events.Add('grant')
    } else {
        $rights.Remove('SeBatchLogonRight'); $events.Add('remove')
    }
}
function Run-Probe([int[]]$Codes,[string]$ErrorMatch) {
    foreach ($code in $Codes) { $results.Enqueue($code) }
    try { Confirm-PoeBatchAccess $dir $sid $bytes 'fixture' $password }
    catch { if ($ErrorMatch -and $_.Exception.Message -match $ErrorMatch) { return }; throw }
    if ($ErrorMatch) { throw "Expected refusal for $ErrorMatch" }
}
try {
    [void][IO.Directory]::CreateDirectory($dir)
    Run-Probe @(0) ''
    Run-Probe @(1326) 'Win32 1326'
    if ((Test-Path $marker) -or $events.Count) { throw 'Changed rights for already allowed account or invalid credential' }
    $rights['SeDenyBatchLogonRight']=$true
    Run-Probe @(1385) 'governing Group Policy'
    if ($events.Count) { throw 'Overrode explicit deny' }
    $rights.Clear()
    Run-Probe @(1385,1385) 'governing Group Policy'
    if (($events -join ',') -ne 'grant,remove' -or (Test-Path $marker) -or $rights.Count) { throw 'Effective deny did not roll back only the new grant' }
    $events.Clear()
    Run-Probe @(1385,0) ''
    Run-Probe @(0) ''
    if ([IO.File]::ReadAllText($marker) -cne $sid -or ($events -join ',') -ne 'grant') { throw 'New direct grant must remain owned across rerun' }
    Remove-PoeOwnedBatchRight $dir $sid $bytes
    Remove-PoeOwnedBatchRight $dir $sid $bytes
    if (($events -join ',') -ne 'grant,remove' -or (Test-Path $marker)) { throw 'Owned cleanup was not idempotent' }
    $rights['SeBatchLogonRight']=$true
    Run-Probe @(1385) 'governing Group Policy'
    Remove-PoeOwnedBatchRight $dir $sid $bytes
    if (-not $rights.Contains('SeBatchLogonRight') -or (Test-Path $marker)) { throw 'Removed independently granted direct right' }
    $rights.Clear()
    & {
        $tasks=@()
        function Get-PoeBatchTaskSids([string]$State) { $tasks }
        function Remove-PoeBatchGrant([string]$State,[string]$SidValue) { Remove-PoeOwnedBatchRight $State $SidValue $bytes }
        try { Run-Probe @(1385,0) ''; throw 'fixture rejects reviewer password after author grant' }
        catch { if ($_.Exception.Message -notlike 'fixture rejects*') { throw } }
        finally { Remove-PoeBatchGrants $dir -UnusedOnly }
        if ($rights.Count -or (Test-Path $marker)) { throw 'Late enrollment failure left an unregistered grant' }
        # Simulate power loss after grant, before chat.sid, then a later disable/retry.
        Run-Probe @(1385,0) ''
        Remove-PoeBatchGrants $dir -UnusedOnly
        if ($rights.Count -or (Test-Path $marker)) { throw 'Interrupted chat enrollment survived disable/retry' }
        Run-Probe @(1385,0) ''
        $tasks=@($sid)
        Remove-PoeBatchGrants $dir -UnusedOnly
        if (-not $rights.Contains('SeBatchLogonRight') -or -not (Test-Path $marker)) { throw 'Removed grant used by a registered task' }
        $tasks=@()
        Remove-PoeBatchGrants $dir -UnusedOnly
    }
    Write-Output 'PASS failed and interrupted enrollments release unused grants and preserve registered task SIDs'
    Write-Output 'PASS per-SID batch preflight, inherited rights, explicit/effective deny, rollback, durable ownership and uninstall'
} finally { [IO.Directory]::Delete($dir,$true) }
