$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot '../install/LiveEnrollment.ps1')
& {
    $before=Get-Date
    function Start-Sleep { param($Milliseconds) }
    function Get-ScheduledTask { param($TaskPath,$TaskName)
        if ($TaskName -cne 'PoeWin-LiveSetup' -or $TaskPath -cne '\') { throw 'Unexpected setup task' }
        $trace.Add('state')
        [pscustomobject]@{State='Ready'}
    }
    function Get-ScheduledTaskInfo { param($TaskPath,$TaskName)
        if ($TaskName -cne 'PoeWin-LiveSetup' -or $TaskPath -cne '\') { throw 'Unexpected setup result' }
        $trace.Add('info')
        $value=$results.Dequeue()
        [pscustomobject]@{LastRunTime=$before.AddSeconds(1);LastTaskResult=$value}
    }
    foreach ($terminal in @(0,1)) {
        $trace=[Collections.Generic.List[string]]::new()
        $results=[Collections.Generic.Queue[int]]::new()
        foreach ($value in @(0x41300,0x41301,0x41303,0x41325,0,0x41301,0,$terminal)) { $results.Enqueue($value) }
        $info=Wait-PoeLiveSetup $before 1
        if ($trace[0] -cne 'state' -or $results.Count -ne 0 -or $info.LastTaskResult -ne $terminal) {
            throw 'Did not wait for a terminal, confirmed result from this launch.'
        }
    }
    Write-Output 'PASS setup polls state first, rejects four transitional results and confirms the actual exit'
}
$tmp=Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N'))
try {
    $old=[IO.Directory]::CreateDirectory((Join-Path $tmp 'targets.previous')).FullName
    [IO.File]::WriteAllText((Join-Path $old 'old.json'),'{"Repository":"old/target"}')
    [IO.File]::WriteAllText((Join-Path $tmp 'target.json'),'{"Repository":"legacy/target"}')
    try { Get-PoeLiveTargets $tmp @('old'); throw 'Read the rollback generation.' }
    catch { if ($_.Exception.Message -notlike '*Unknown live target*') { throw } }
    if ((Get-PoeLiveTargets $tmp @('default')).default -cne 'legacy/target') { throw 'Missing legacy target' }
    [IO.File]::WriteAllText((Join-Path $tmp 'targets'),'not a directory')
    try { Get-PoeLiveTargets $tmp @('default'); throw 'Accepted a damaged active generation.' }
    catch { if ($_.Exception.Message -cne 'Invalid active overnight targets directory.') { throw } }
    [IO.File]::Delete((Join-Path $tmp 'targets'))
    $current=[IO.Directory]::CreateDirectory((Join-Path $tmp 'targets')).FullName
    [IO.File]::WriteAllText((Join-Path $current 'old.json'),'{"Repository":"current/target"}')
    if ((Get-PoeLiveTargets $tmp @('old')).old -cne 'current/target') { throw 'Ignored current generation' }
    $status=Join-Path $tmp 'live-status.json'
    [IO.File]::WriteAllText($status,'foreign')
    Remove-PoeOwnedLiveStatus $tmp $tmp
    [IO.File]::WriteAllText((Join-Path $tmp 'live-status-owned'),'foreign marker')
    try { Remove-PoeOwnedLiveStatus $tmp $tmp; throw 'Used a foreign status marker.' }
    catch { if ($_.Exception.Message -cne 'Invalid status directory.') { throw } }
    if ([IO.File]::ReadAllText($status) -cne 'foreign') { throw 'Removed unowned status.' }
    # The Rooms seats record the same folder, so uninstall must also cope when an operator already deleted it.
    Remove-PoeOwnedLiveStatus $tmp (Join-Path $tmp 'deleted')
    # A folder that another account made in its place stops uninstall. The operator must learn which folder it is.
    & {
        [IO.File]::WriteAllText((Join-Path $tmp 'live-status-owned'),'PoeWin live status v1')
        $script:grant='Read'; $script:owner='S-1-5-21-1-2-3-1009'
        function Get-Acl {
            [pscustomobject]@{AreAccessRulesProtected=$true} | Add-Member -PassThru ScriptMethod GetOwner { [pscustomobject]@{Value=$script:owner} } |
                Add-Member -PassThru ScriptMethod GetAccessRules { ,@([pscustomobject]@{AccessControlType='Allow';IdentityReference=[pscustomobject]@{Value='S-1-5-32-545'};FileSystemRights=[Security.AccessControl.FileSystemRights]$script:grant}) }
        }
        foreach ($case in @(@('S-1-5-21-1-2-3-1009','Read','Unsafe status directory owner or inheritance: '),@('S-1-5-32-544','Write','Unsafe status directory grant: '))) {
            $script:owner=$case[0]; $script:grant=$case[1]
            try { Remove-PoeOwnedLiveStatus $tmp $tmp; throw 'Used an unsafe status directory.' }
            catch { if ($_.Exception.Message -cne "$($case[2])$tmp") { throw } }
        }
        if (-not [IO.File]::Exists($status)) { throw 'Removed a status file from an unsafe directory.' }
    }
    Write-Output 'PASS Live selects the active generation, refuses damaged active data and preserves unowned status'
} finally { [IO.Directory]::Delete($tmp,$true) }
