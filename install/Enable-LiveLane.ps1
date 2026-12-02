#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory)][PSCredential]$Live,
    [Parameter(Mandatory)][ValidateCount(1,8)][string[]]$Repos,
    [string]$ClaudeExe,
    [string]$GitExe,
    [ValidateRange(1,70)][int]$SetupTimeoutMinutes=70
)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot TaskOwnership.ps1)
. (Join-Path $PSScriptRoot RoleIdentity.ps1)
. (Join-Path $PSScriptRoot BatchLogon.ps1)
. (Join-Path $PSScriptRoot OvernightTargets.ps1)
. (Join-Path $PSScriptRoot OperatorCommon.ps1)
$root=Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'PoeWin'
$state=Join-Path $root state
$dir=Join-Path $root live
$data=Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'PoeWin'
$guard=[IO.File]::Open("$state\supervisor.lock",'OpenOrCreate','ReadWrite','None')
$manageBatch=$false
try {
    Assert-PoeActiveOvernightEnrollment $state
    $sid=([Security.Principal.NTAccount]$Live.UserName).Translate([Security.Principal.SecurityIdentifier])
    $user=Get-LocalUser -SID $sid
    if ($user.Name -ine 'PoeWinLive' -or -not $user.Enabled -or
        $sid.Value -in @((Get-LocalGroupMember -SID 'S-1-5-32-544').SID.Value)) { throw 'Use the dedicated ordinary local PoeWinLive account.' }
    Assert-PoeRoles -Root $root -LiveId $sid.Value
    if ([IO.File]::Exists("$state\live.sid") -and [IO.File]::ReadAllText("$state\live.sid") -cne $sid.Value) { throw 'Existing live SID changed.' }
    foreach ($exe in @($ClaudeExe,$GitExe)) {
        if ($exe -and ($exe -cnotmatch '\A[A-Za-z]:\\(?:[A-Za-z0-9_. ()-]+\\)*[A-Za-z0-9_. ()-]+\.[Ee][Xx][Ee]\z' -or
            [IO.Path]::GetFullPath($exe) -cne $exe)) { throw 'Expected an absolute executable path.' }
    }
    $tag=[IO.File]::ReadAllText("$state\task-owner")
    $task='PoeWin-Live'
    $setupTask='PoeWin-LiveSetup'
    Assert-PoeTask $task $tag -AllowRunningLive
    Assert-PoeTask $setupTask $tag
    $targets="$state\targets"
    if (-not [IO.Directory]::Exists($targets) -and [IO.Directory]::Exists("$targets.previous")) { $targets="$targets.previous" }
    $selected=@{}
    foreach ($name in $Repos) {
        if ($name -cnotmatch '\A[a-z0-9][a-z0-9-]{0,40}\z' -or $selected.ContainsKey($name)) { throw 'Invalid or duplicate live target name.' }
        $file=if ([IO.Directory]::Exists($targets)) { "$targets\$name.json" } elseif ($name -ceq 'default') { "$state\target.json" } else { throw "Unknown live target $name" }
        $repository=([IO.File]::ReadAllText($file)|ConvertFrom-Json).Repository
        if ($repository -cnotmatch '\A[A-Za-z0-9][A-Za-z0-9_-]{0,99}/[A-Za-z0-9][A-Za-z0-9_-]{0,99}\z') { throw "Invalid full repository name for $name" }
        $selected[$name]=$repository
    }
    $payload=Get-PoeVersionedPayload $root ([IO.File]::ReadAllText("$state\version"))
    $manageBatch=$true
    Enable-PoeBatchLogon $state $sid $Live
    Stop-PoeOwnedLive $tag
    Set-OperatorDirectory $dir $sid
    $cfg=@{Sid=$sid.Value;ClaudeExe=$(if($ClaudeExe){$ClaudeExe});GitExe=$(if($GitExe){$GitExe});Repos=$selected}
    $pending="$dir\pending.json"
    [IO.File]::WriteAllText($pending,($cfg|ConvertTo-Json -Depth 4 -Compress))
    $registration=@{User=$Live.UserName;Password=$Live.GetNetworkCredential().Password;RunLevel='Limited';Description=$tag;Force=$true}
    # The batch logon owns the profile, GCM lookup, clone and trust writes.
    # An administrator never opens the account's Git or Claude configuration.
    $action=New-ScheduledTaskAction -Execute "$payload\PoeWin.exe" -Argument live-setup -WorkingDirectory $dir
    $short=New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Minutes $SetupTimeoutMinutes)
    Register-ScheduledTask -TaskName $setupTask -Action $action -Settings $short @registration|Out-Null
    try {
        $before=(Get-ScheduledTaskInfo -TaskName $setupTask).LastRunTime
        # A preexisting schedule may retain its most recent second-rounded timestamp.
        if ($before -gt (Get-Date).AddSeconds(2)) { throw 'Unexpected future scheduler timestamp.' }
        while ((Get-Date) -le $before.AddSeconds(1)) { Start-Sleep -Milliseconds 250 }
        Start-ScheduledTask -TaskName $setupTask
        $watch=[Diagnostics.Stopwatch]::StartNew()
        $started=$false
        do {
            Start-Sleep -Milliseconds 500
            $info=Get-ScheduledTaskInfo -TaskName $setupTask
            $current=(Get-ScheduledTask -TaskName $setupTask).State
            if ($current -eq 'Running' -or $info.LastRunTime -gt $before) { $started=$true }
            if ((-not $started -and $watch.Elapsed.TotalSeconds -gt 60) -or $watch.Elapsed.TotalMinutes -gt $SetupTimeoutMinutes) {
                throw "Live setup timed out. Scheduler state=$current, started=$started, result=$($info.LastTaskResult)."
            }
        } while ($info.LastRunTime -le $before -or $current -in @('Running','Queued'))
        if ($info.LastTaskResult -ne 0) { throw "Live setup exited $($info.LastTaskResult). Check the empty GitHub GCM store, clone origin and Claude executable as PoeWinLive." }
    } finally {
        Stop-ScheduledTask -TaskName $setupTask -ErrorAction SilentlyContinue
        Unregister-ScheduledTask -TaskName $setupTask -Confirm:$false
    }

    $status=Join-Path $data 'live-status.json'
    $record="$state\live-status-owned"
    if (-not [IO.File]::Exists($record)) {
        if (Test-Path -LiteralPath $data) { throw "Existing unowned status directory: $data" }
        $stage="$data.live-$([Guid]::NewGuid().ToString('N'))"
        # Secure an empty directory first; rename fails if a foreign path wins the race.
        $acl=New-Object Security.AccessControl.DirectorySecurity
        $acl.SetAccessRuleProtection($true,$false)
        $acl.SetOwner([Security.Principal.SecurityIdentifier]'S-1-5-32-544')
        foreach ($owner in @('S-1-5-18','S-1-5-32-544')) {
            $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]$owner,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
        }
        # DIRECTORY_TRAVERSE only. No ordinary account can replace files here.
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]'S-1-5-32-545','Traverse','Allow'))
        [IO.DirectoryInfo]::new($stage).Create($acl)
        [IO.Directory]::Move($stage,$data)
        [IO.File]::WriteAllText($record,'PoeWin live status v1')
    }
    if ([IO.File]::ReadAllText($record) -cne 'PoeWin live status v1' -or
        (Get-Item -Force -LiteralPath $data).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Invalid status directory.' }
    $acl=Get-Acl -LiteralPath $data
    $trusted=@('S-1-5-18','S-1-5-32-544')
    if ($acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -notin $trusted -or -not $acl.AreAccessRulesProtected) { throw 'Unsafe status directory owner or inheritance.' }
    foreach ($rule in $acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])) {
        if ($rule.AccessControlType -eq 'Allow' -and $rule.IdentityReference.Value -notin $trusted -and
            ($rule.FileSystemRights -band [Security.AccessControl.FileSystemRights]'Write,Delete,DeleteSubdirectoriesAndFiles,ChangePermissions,TakeOwnership')) { throw 'Unsafe status directory grant.' }
    }
    # Unlink the old entry. Never change ACLs on a live-writable existing inode.
    [IO.File]::Delete($status)
    [IO.File]::Open($status,'CreateNew','Write','None').Dispose()
    $acl=Get-Acl -LiteralPath $status
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'Modify','Allow'))
    Set-Acl -LiteralPath $status -AclObject $acl
    $config="$dir\config.json"
    if ([IO.File]::Exists($config)) {
        # Windows PowerShell binds $null to an empty string for this parameter.
        [IO.File]::Replace($pending,$config,[System.Management.Automation.Language.NullString]::Value)
    } else {
        [IO.File]::Move($pending,$config)
    }
    [IO.File]::WriteAllText("$state\live.sid",$sid.Value)
    $action=New-ScheduledTaskAction -Execute "$payload\PoeWin.exe" -Argument live -WorkingDirectory $dir
    $settings=New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -StartWhenAvailable -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
    Register-ScheduledTask -TaskName $task -Action $action -Settings $settings -Trigger (New-ScheduledTaskTrigger -AtStartup) @registration|Out-Null
    Start-ScheduledTask -TaskName $task
    Write-Output 'Started PoeWin-Live. Complete the one-time Remote Control approval in each clone as PoeWinLive.'
} finally {
    try { if ($manageBatch) { Remove-PoeBatchGrants $state -UnusedOnly } } finally { $guard.Dispose() }
}
