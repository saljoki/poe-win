#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory)][PSCredential]$Operator,
    [Parameter(Mandatory)][string]$Address,
    [Parameter(Mandatory)][string]$DnsName,
    [Parameter(Mandatory)][string]$ServerCertificate,
    [Parameter(Mandatory)][string]$OperatorCertificate,
    [ValidateRange(1024,65535)][int]$Port=8443
)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot TaskOwnership.ps1)
. (Join-Path $PSScriptRoot BatchLogon.ps1)
. (Join-Path $PSScriptRoot OperatorCommon.ps1)
Assert-TailnetEndpoint $Address $Port
if ([Uri]::CheckHostName($DnsName) -ne 'Dns' -or $ServerCertificate -notmatch '^[0-9a-f]{64}$' -or
    $OperatorCertificate -notmatch '^[0-9a-f]{64}$' -or $ServerCertificate -eq $OperatorCertificate) { throw 'Expected DNS name and two different SHA-256 certificate fingerprints.' }
$root=Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'PoeWin'
$state=Join-Path $root state
$guard=[IO.File]::Open("$root\state\supervisor.lock",'OpenOrCreate','ReadWrite','None')
try {
$sid=Get-OperatorSid $Operator.UserName $root
Set-OperatorIdentity $root $sid
$tag=[IO.File]::ReadAllText("$state\task-owner")
$name='PoeWin-Console'
Assert-PoeTask $name $tag
Enable-PoeBatchLogon $state $sid $Operator
Set-OperatorDirectory "$root\operator-view" $sid
Set-OperatorDirectory "$root\operator-controls" $sid -Controls
$cfg=@{Address=$Address;Port=$Port;DnsName=$DnsName.ToLowerInvariant();ServerCertificate=$ServerCertificate;OperatorCertificate=$OperatorCertificate}
[IO.File]::WriteAllText("$root\operator-view\console.json",($cfg|ConvertTo-Json -Compress))
$app=Join-Path $root ([IO.File]::ReadAllText("$state\version"))
& "$app\PoeWin.exe" health
if ($LASTEXITCODE) { throw 'Initial operator view failed' }
Set-PoeFirewall $name $tag $Address $Port
$action=New-ScheduledTaskAction -Execute "$app\PoeWin.exe" -Argument console -WorkingDirectory "$root\operator-view"
$settings=New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
Register-ScheduledTask -TaskName $name -Action $action -User $Operator.UserName -Password $Operator.GetNetworkCredential().Password -RunLevel Limited -Trigger (New-ScheduledTaskTrigger -AtStartup) -Settings $settings -Description $tag -Force|Out-Null
Start-ScheduledTask -TaskName $name
Write-Output "Operator endpoint: https://${DnsName}:$Port/"
} finally {
    try { Remove-PoeBatchGrants $state -UnusedOnly } finally { $guard.Dispose() }
}
