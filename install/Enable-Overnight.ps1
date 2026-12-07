#Requires -RunAsAdministrator
[CmdletBinding(DefaultParameterSetName='Files')]
param(
    [Parameter(Mandatory,ParameterSetName='Files')][string[]]$TargetFile,
    [Parameter(Mandatory,ParameterSetName='Directory')][string]$TargetDir,
    [ValidateRange(1,16)][int]$MaxUnitsPerRun,
    [Parameter(Mandatory)][PSCredential]$Author,
    [Parameter(Mandatory)][PSCredential]$Reviewer,
    [Parameter(Mandatory)][Alias('CodexExe')][string]$AuthorExe,
    [Parameter(Mandatory)][Alias('ClaudeExe')][string]$ReviewerExe,
    [Parameter(Mandatory)][SecureString]$GitHubToken,
    [switch]$OnDemand,
    [ValidateSet('codex','antigravity')][string]$AuthorProvider='codex',
    [ValidateSet('claude','antigravity')][string]$ReviewerProvider='claude',
    [switch]$AllowSameProvider
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'PoeWin'
$state = Join-Path $root state
$tag = [IO.File]::ReadAllText("$state\task-owner")
$version = [IO.File]::ReadAllText("$state\version")
if ($version -cnotmatch '\A[A-Fa-f0-9]{64}\z') { throw 'Invalid installed version' }
$app = Join-Path $root $version
$worker = [Security.Principal.SecurityIdentifier]([IO.File]::ReadAllText("$state\worker.sid"))
$sysSid = [Security.Principal.SecurityIdentifier]'S-1-5-18'
$adminSid = [Security.Principal.SecurityIdentifier]'S-1-5-32-544'
. (Join-Path $PSScriptRoot TaskOwnership.ps1)
. (Join-Path $PSScriptRoot BatchLogon.ps1)

function Account-Sid([PSCredential]$Credential) {
    $sid = ([Security.Principal.NTAccount]$Credential.UserName).Translate([Security.Principal.SecurityIdentifier])
    $local = Get-LocalUser -SID $sid -ErrorAction Stop
    if (-not $local.Enabled -or $sid -eq $worker -or $sid.Value -in @((Get-LocalGroupMember -SID $adminSid).SID.Value)) {
        throw 'Agent roles require dedicated ordinary local accounts, separate from the test worker.'
    }
    return $sid
}
function Set-ReaderDirectory([string]$Name,[Security.Principal.SecurityIdentifier[]]$Reader) {
    $path = Join-Path $root $Name
    [IO.Directory]::CreateDirectory($path) | Out-Null
    if ((Get-Item -Force -LiteralPath $path).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Refused reparse point $path" }
    $acl = New-Object Security.AccessControl.DirectorySecurity
    $acl.SetAccessRuleProtection($true,$false)
    foreach ($sid in @($sysSid,$adminSid)) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
    }
    foreach ($sid in $Reader) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'ReadAndExecute','ContainerInherit,ObjectInherit','None','Allow'))
    }
    Set-Acl -LiteralPath $path -AclObject $acl
}
$authorSid = Account-Sid $Author
$reviewerSid = Account-Sid $Reviewer
if ($authorSid.Value -eq $reviewerSid.Value) { throw 'Use distinct author and reviewer accounts.' }
if ($PSCmdlet.ParameterSetName -eq 'Directory') {
    $folder = Get-Item -Force -LiteralPath $TargetDir
    if ($folder.PSProvider.Name -ne 'FileSystem' -or $folder.FullName -notmatch '\A[A-Za-z]:\\[^<>:"|?*\x00-\x1f]*\z' -or
        -not $folder.PSIsContainer -or $folder.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Expected a plain target directory' }
    $TargetFile = @(Get-ChildItem -LiteralPath $folder.FullName -Filter '*.json' -File | Sort-Object Name | ForEach-Object { $_.FullName })
}
if ($TargetFile.Count -lt 1 -or $TargetFile.Count -gt 8) { throw 'Supply one to eight target files' }
$guard = [IO.File]::Open("$state\supervisor.lock",'OpenOrCreate','ReadWrite','None')
try {
    . (Join-Path $PSScriptRoot RoleIdentity.ps1)
    Assert-PoeRoleProviders $AuthorProvider $ReviewerProvider $AllowSameProvider.IsPresent
    Assert-PoeRoles -Root $root -AuthorId $authorSid.Value -ReviewerId $reviewerSid.Value
    # #72: a Codex author reads %ProgramData%\OpenAI\Codex even with --ignore-user-config, and refuses its turn while
    # anyone other than an administrator could create it. Keep the parent as a folder only administrators can change.
    if ($AuthorProvider -eq 'codex') {
        . (Join-Path $PSScriptRoot RoomSeats.ps1)
        $openAi = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'OpenAI'
        $evidence = Get-PoeFolderEvidence $openAi
        if ($evidence.Exists -and -not (Test-PoeProgramDataGuard $evidence)) {
            throw "$openAi exists and lets an account other than Administrators, SYSTEM or TrustedInstaller create, write, delete or change permissions in it, or is not a plain folder owned by them. Correct its owner and access rules, or remove it, then run this script again."
        }
        if (-not $evidence.Exists) { New-PoeProgramDataGuard $openAi }
    }
    foreach ($name in @('PoeWin-Author','PoeWin-Reviewer','PoeWin-Overnight')) { Assert-PoeTask $name $tag }
    . (Join-Path $PSScriptRoot OvernightTargets.ps1)
    $units = if ($PSBoundParameters.ContainsKey('MaxUnitsPerRun')) { $MaxUnitsPerRun } else { $null }
    function Get-AgentExecutable([string]$Value) {
        $file = Get-Item -LiteralPath $Value -Force
        if ($file.PSProvider.Name -ne 'FileSystem' -or $file.PSIsContainer -or $file.Extension -ine '.exe') {
            throw 'Use the installed native CLI .exe.'
        }
        return $file.FullName
    }
    $authorPath = Get-AgentExecutable $AuthorExe
    $reviewerPath = Get-AgentExecutable $ReviewerExe
    $package=[IO.File]::ReadAllText("$state\worker-package.json") | ConvertFrom-Json
    if ($package.Phase -cne 'active' -or $package.WorkerSid -cne $worker.Value -or
        $package.PackageSid -cnotmatch '\AS-1-15-2-(?:[0-9]{1,10}-){6}[0-9]{1,10}\z') {
        throw 'Refusing an invalid repository worker registration.'
    }
    Add-Type -AssemblyName System.Security
    $secret = (New-Object PSCredential 'publisher',$GitHubToken).GetNetworkCredential().Password
    $bytes = [Text.Encoding]::UTF8.GetBytes($secret)
    try { $cipher = [Security.Cryptography.ProtectedData]::Protect($bytes,$null,'LocalMachine') }
    finally { $secret=$null; [Array]::Clear($bytes,0,$bytes.Length) }
    Set-PoeTargets $state $app $TargetFile $units $cipher {
        Enable-PoeBatchLogon $state $authorSid $Author
        Enable-PoeBatchLogon $state $reviewerSid $Reviewer
        # Windows does not export saved task passwords. If a later registration
        # fails, keep overnight stopped until a full reenrollment succeeds.
        [IO.File]::WriteAllText((Join-Path $state 'overnight-roles-pending'),'')
        $settings = New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Minutes 13)
        foreach ($entry in @(@('Author',$Author,$authorSid,$authorPath,$AuthorProvider),@('Reviewer',$Reviewer,$reviewerSid,$reviewerPath,$ReviewerProvider))) {
            $role,$credential,$sid,$path,$provider = $entry
            Set-ReaderDirectory "agent-$role" $sid
            [IO.File]::WriteAllText("$root\agent-$role\role.json", (@{Sid=$sid.Value;Executable=$path;Provider=$provider.ToLowerInvariant()} | ConvertTo-Json -Compress))
            $action = New-ScheduledTaskAction -Execute "$app\PoeWin.exe" -Argument "agent $role" -WorkingDirectory "$root\agent-$role"
            Register-ScheduledTask -TaskName "PoeWin-$role" -Action $action -User $credential.UserName -Password $credential.GetNetworkCredential().Password -RunLevel Limited -Description $tag -Settings $settings -Force | Out-Null
        }
        Set-ReaderDirectory 'test-input' @($worker,[Security.Principal.SecurityIdentifier]$package.PackageSid)
        $ps = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe'
        $run = New-ScheduledTaskAction -Execute $ps -Argument ('-NoProfile -NonInteractive -File "{0}\Supervise.ps1" -Overnight' -f $app)
        $schedule = @{}
        if (-not $OnDemand) { $schedule.Trigger = New-ScheduledTaskTrigger -Daily -At '02:00' }
        $principal = New-ScheduledTaskPrincipal -UserId SYSTEM -LogonType ServiceAccount -RunLevel Highest
        $settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Hours 2)
        Register-ScheduledTask -TaskName PoeWin-Overnight -Action $run -Principal $principal -Description $tag @schedule -Settings $settings -Force | Out-Null
    }
    [IO.File]::Delete((Join-Path $state 'overnight-roles-pending'))
} finally {
    try { Remove-PoeBatchGrants $state -UnusedOnly } finally { $guard.Dispose() }
}
