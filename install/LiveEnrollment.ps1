function Get-PoeLiveTargets([string]$State,[string[]]$Repos) {
    $targets=Join-Path $state 'targets'
    try {
        $attributes=[IO.File]::GetAttributes($targets)
        if (-not ($attributes -band [IO.FileAttributes]::Directory) -or
            $attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Invalid active overnight targets directory.' }
        $active=$true
    } catch [IO.FileNotFoundException] { $active=$false }
      catch [IO.DirectoryNotFoundException] { $active=$false }
    $selected=@{}
    foreach ($name in $Repos) {
        if ($name -cnotmatch '\A[a-z0-9][a-z0-9-]{0,40}\z' -or $selected.ContainsKey($name)) { throw 'Invalid or duplicate live target name.' }
        $file=if ($active) { Join-Path $targets "$name.json" } elseif ($name -ceq 'default') { Join-Path $state 'target.json' } else { throw "Unknown live target $name" }
        $repository=([IO.File]::ReadAllText($file)|ConvertFrom-Json).Repository
        if ($repository -cnotmatch '\A[A-Za-z0-9][A-Za-z0-9_-]{0,99}/[A-Za-z0-9][A-Za-z0-9_-]{0,99}\z') { throw "Invalid full repository name for $name" }
        $selected[$name]=$repository
    }
    return $selected
}

function Wait-PoeLiveSetup([datetime]$Before,[int]$TimeoutMinutes) {
    $watch=[Diagnostics.Stopwatch]::StartNew()
    $started=$false
    $task=@{TaskPath='\';TaskName='PoeWin-LiveSetup'}
    $pending=@(0x41300,0x41301,0x41303,0x41325)
    while ($true) {
        Start-Sleep -Milliseconds 500
        $current=(Get-ScheduledTask @task).State
        $info=Get-ScheduledTaskInfo @task
        if ($current -eq 'Running' -or $info.LastRunTime -gt $Before) { $started=$true }
        if ((-not $started -and $watch.Elapsed.TotalSeconds -gt 60) -or $watch.Elapsed.TotalMinutes -gt $TimeoutMinutes) {
            throw "Live setup timed out. Scheduler state=$current, started=$started, result=$($info.LastTaskResult)."
        }
        if ($current -in @('Running','Queued') -or $info.LastRunTime -le $Before -or $info.LastTaskResult -in $pending) { continue }
        # These scheduler properties are separate snapshots. Confirm the final
        # result belongs to this run after observing the candidate completion.
        $info=Get-ScheduledTaskInfo @task
        if ($info.LastRunTime -gt $Before -and $info.LastTaskResult -notin $pending) { return $info }
    }
}

function Assert-PoeLiveStatusDirectory([string]$Record,[string]$Data) {
    if (((Get-Item -Force -LiteralPath $record).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        [IO.File]::ReadAllText($record) -cne 'PoeWin live status v1' -or
        (Get-Item -Force -LiteralPath $data).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Invalid status directory.' }
    $acl=Get-Acl -LiteralPath $data
    $trusted=@('S-1-5-18','S-1-5-32-544')
    if ($acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -notin $trusted -or -not $acl.AreAccessRulesProtected) { throw "Unsafe status directory owner or inheritance: $Data" }
    foreach ($rule in $acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])) {
        if ($rule.AccessControlType -eq 'Allow' -and $rule.IdentityReference.Value -notin $trusted -and
            ($rule.FileSystemRights -band [Security.AccessControl.FileSystemRights]'Write,Delete,DeleteSubdirectoriesAndFiles,ChangePermissions,TakeOwnership')) { throw "Unsafe status directory grant: $Data" }
    }
}

function Remove-PoeOwnedLiveStatus([string]$State,[string]$Data) {
    $record=Join-Path $State 'live-status-owned'
    try { $null=[IO.File]::GetAttributes($record) }
    catch [IO.FileNotFoundException] { return }
    catch [IO.DirectoryNotFoundException] { return }
    if (-not [IO.Directory]::Exists($Data)) { return }
    Assert-PoeLiveStatusDirectory $record $Data
    # Only unlink this name in the verified, administrator-owned directory.
    [IO.File]::Delete((Join-Path $Data 'live-status.json'))
}
