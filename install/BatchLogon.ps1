function Initialize-PoeBatchPolicy {
    if (-not ('PoeInstall.BatchLogon' -as [type])) { Add-Type -Path (Join-Path $PSScriptRoot PoeBatchLogon.cs) }
}
function Get-PoeSidBytes([Security.Principal.SecurityIdentifier]$Sid) {
    $bytes=New-Object byte[] $Sid.BinaryLength
    $Sid.GetBinaryForm($bytes,0)
    return ,$bytes
}
function Get-PoeBatchResult([string]$Name,[SecureString]$Password) { [PoeInstall.BatchLogon]::Probe($Name,$Password) }
function Test-PoeDirectRight([byte[]]$Bytes,[string]$Right) { [PoeInstall.BatchLogon]::Has($Bytes,$Right) }
function Set-PoeDirectBatchRight([byte[]]$Bytes,[bool]$Grant) { [PoeInstall.BatchLogon]::Change($Bytes,$Grant) }
function Remove-PoeOwnedBatchRight([string]$State,[string]$SidValue,[byte[]]$Bytes) {
    $marker=Join-Path $State ("batch-owned-{0}" -f $SidValue)
    if (-not [IO.File]::Exists($marker)) { return }
    if ([IO.File]::ReadAllText($marker) -cne $SidValue) { throw 'Invalid installer-owned batch logon record.' }
    if (Test-PoeDirectRight $Bytes 'SeBatchLogonRight') { Set-PoeDirectBatchRight $Bytes $false }
    [IO.File]::Delete($marker)
}
function Remove-PoeBatchGrant([string]$State,[Security.Principal.SecurityIdentifier]$Sid) {
    Initialize-PoeBatchPolicy
    Remove-PoeOwnedBatchRight $State $Sid.Value (Get-PoeSidBytes $Sid)
}
function Remove-PoeBatchGrants([string]$State) {
    foreach ($file in [IO.Directory]::EnumerateFiles($State,'batch-owned-*')) {
        if ([IO.Path]::GetFileName($file) -cnotmatch '\Abatch-owned-(S-1-5-21-[0-9]+-[0-9]+-[0-9]+-[0-9]+)\z') { throw 'Invalid installer-owned batch logon record.' }
        Remove-PoeBatchGrant $State ([Security.Principal.SecurityIdentifier]$Matches[1])
    }
}
function Enable-PoeBatchLogon([string]$State,[Security.Principal.SecurityIdentifier]$Sid,[PSCredential]$Credential) {
    # The caller holds supervisor.lock and has already enforced local role separation.
    $user=Get-LocalUser -SID $Sid -ErrorAction Stop
    $provided=([Security.Principal.NTAccount]$Credential.UserName).Translate([Security.Principal.SecurityIdentifier])
    if (-not $user.Enabled -or $provided.Value -ne $Sid.Value -or $Sid.Value -notmatch '\AS-1-5-21-[0-9]+-[0-9]+-[0-9]+-[0-9]+\z' -or
        $Sid.Value -in @((Get-LocalGroupMember -SID 'S-1-5-32-544').SID.Value)) { throw 'Batch logon requires the validated ordinary local account.' }
    Initialize-PoeBatchPolicy
    Confirm-PoeBatchAccess $State $Sid.Value (Get-PoeSidBytes $Sid) $user.Name $Credential.Password
}
function Confirm-PoeBatchAccess([string]$State,[string]$SidValue,[byte[]]$Bytes,[string]$Name,[SecureString]$Password) {
    $code=Get-PoeBatchResult $Name $Password
    if ($code -eq 0) { return } # Covers inherited and independently granted effective rights.
    if ($code -ne 1385) { throw "Batch logon preflight failed for $Name (Win32 $code). No right was changed." }
    $denied="Effective policy denies 'Log on as a batch job' for $Name. Inspect 'Deny log on as a batch job' and the governing Group Policy."
    if ((Test-PoeDirectRight $Bytes 'SeDenyBatchLogonRight') -or (Test-PoeDirectRight $Bytes 'SeBatchLogonRight')) { throw $denied }
    $marker=Join-Path $State ("batch-owned-{0}" -f $SidValue)
    # Write the intent before the grant so interrupted setup remains removable.
    if (-not [IO.File]::Exists($marker)) {
        $temp=Join-Path $State ('batch-stage-'+[guid]::NewGuid().ToString('N'))
        try { [IO.File]::WriteAllText($temp,$SidValue); [IO.File]::Move($temp,$marker) }
        finally { [IO.File]::Delete($temp) }
    }
    if ([IO.File]::ReadAllText($marker) -cne $SidValue) { throw 'Invalid installer-owned batch logon record.' }
    try {
        Set-PoeDirectBatchRight $Bytes $true
        $code=Get-PoeBatchResult $Name $Password
        if ($code -eq 1385) { throw $denied }
        if ($code -ne 0) { throw "Batch logon preflight failed for $Name (Win32 $code)." }
    } catch {
        Remove-PoeOwnedBatchRight $State $SidValue $Bytes
        throw
    }
}
