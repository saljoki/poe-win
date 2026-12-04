$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../install/TaskOwnership.ps1')
$tag = 'PoeWin:' + [guid]::NewGuid()
$fixtureTasks = @()
function Get-ScheduledTask { [CmdletBinding()] param() $fixtureTasks }
Assert-PoeTask 'PoeWin-Fixture' $tag
$fixtureTasks = @([pscustomobject]@{TaskPath='\';TaskName='PoeWin-Fixture';Description='another owner';State='Ready'})
function Expect-Refusal([string]$Message) {
    try { Assert-PoeTask 'PoeWin-Fixture' $tag } catch { if ($_.Exception.Message -like "*$Message*") { return }; throw }
    throw "Missing refusal: $Message"
}
Expect-Refusal 'unowned'
$fixtureTasks[0].Description = $tag
Assert-PoeTask 'PoeWin-Fixture' $tag
$fixtureTasks[0].State = 'Running'
Expect-Refusal 'busy'
Write-Output 'PASS task ownership: empty, foreign, owned and busy'
& {
    $task=[pscustomobject]@{TaskPath='\';TaskName='PoeWin-Live';Description='foreign';State='Running'}
    $calls=@{stops=0;polls=0}
    function Get-ScheduledTask {
        [CmdletBinding()] param()
        if ($calls.stops -and ++$calls.polls -ge 2) { $task.State='Ready' }
        $task
    }
    function Stop-ScheduledTask {
        [CmdletBinding()] param($TaskName,$TaskPath)
        if ($TaskName -cne 'PoeWin-Live' -or $TaskPath -cne '\') { throw 'Stopped an unexpected task.' }
        $calls.stops++
    }
    try { Stop-PoeOwnedLive $tag; throw 'Stopped a foreign Live task.' }
    catch { if ($_.Exception.Message -notlike '*unowned*') {throw} }
    if ($calls.stops) { throw 'Foreign task was stopped.' }
    $task.Description=$tag
    Assert-PoeTask 'PoeWin-Live' $tag -AllowRunningLive
    Stop-PoeOwnedLive $tag
    Stop-PoeOwnedLive $tag
    if ($calls.stops -ne 1 -or $calls.polls -lt 2 -or $task.State -ne 'Ready') { throw 'Did not wait for the running Live task or stopped it twice.' }
    Write-Output 'PASS only owned Live tasks stop, polling until the current run exits'
}
. (Join-Path $PSScriptRoot '../install/RoleIdentity.ps1')
$tmp=Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N'))
try {
    . (Join-Path $PSScriptRoot '../install/OperatorCommon.ps1')
    $hash='A0'*32
    if ((Get-PoeVersionedPayload $tmp $hash) -cne (Join-Path $tmp $hash)) {throw 'Valid installed version refused.'}
    foreach ($bad in @(('../'+$hash),($hash+[Environment]::NewLine),($hash.Substring(1)),('g'*64))) {
        try { Get-PoeVersionedPayload $tmp $bad; throw 'Accepted invalid installed version.' }
        catch { if ($_.Exception.Message -cne 'Invalid installed version') {throw} }
    }
    Write-Output 'PASS Live payload lookup accepts exactly a 64-digit hexadecimal version'
    [IO.Directory]::CreateDirectory("$tmp/state")|Out-Null
    [IO.Directory]::CreateDirectory("$tmp/agent-Author")|Out-Null
    [IO.File]::WriteAllText("$tmp/state/worker.sid",'worker')
    [IO.File]::WriteAllText("$tmp/state/operator.sid",'operator')
    try { Assert-PoeRoles $tmp 'operator' 'reviewer'; throw 'Accepted duplicate owner' } catch { if ($_.Exception.Message -notlike '*distinct accounts*') { throw } }
    [IO.File]::WriteAllText("$tmp/agent-Author/role.json",'{"Sid":"author"}')
    try { Assert-PoeRoles -Root $tmp -OperatorId 'author'; throw 'Accepted duplicate owner' } catch { if ($_.Exception.Message -notlike '*distinct accounts*') { throw } }
    Assert-PoeRoles -Root $tmp -ReviewerId 'reviewer'
    try { Assert-PoeRoles -Root $tmp -LiveId 'author'; throw 'Accepted live author' } catch { if ($_.Exception.Message -notlike '*distinct accounts*') { throw } }
    [IO.File]::WriteAllText("$tmp/state/live.sid",'live')
    foreach ($role in @('AuthorId','ReviewerId','ChatId','OperatorId')) {
        $override=@{$role='live'}
        try { Assert-PoeRoles -Root $tmp @override; throw "Accepted live $role" } catch { if ($_.Exception.Message -notlike '*distinct accounts*') { throw } }
    }
    Write-Output 'PASS role separation in either setup order, including the live SID'
    Assert-PoeRoleProviders 'codex' 'claude' $false
    Assert-PoeRoleProviders 'codex' 'antigravity' $false
    Assert-PoeRoleProviders 'antigravity' 'claude' $false
    Assert-PoeRoleProviders 'antigravity' 'antigravity' $true
    foreach ($author in @('antigravity','Antigravity')) {
        try { Assert-PoeRoleProviders $author 'antigravity' $false; throw 'Accepted one provider for both roles' }
        catch { if ($_.Exception.Message -notlike '*-AllowSameProvider*') { throw } }
    }
    Write-Output 'PASS one provider for both roles is refused unless the operator allows it'
} finally { [IO.Directory]::Delete($tmp,$true) }
$rootFixture=Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N'))
try {
    [IO.Directory]::CreateDirectory("$rootFixture/state") | Out-Null
    [IO.File]::WriteAllText("$rootFixture/state/worker.sid",'worker')
    [IO.File]::WriteAllText("$rootFixture/state/chat.sid",'chat')
    try { Assert-PoeRoles -Root $rootFixture -ReviewerId 'chat'; throw 'Accepted chat as reviewer' } catch { if ($_.Exception.Message -notlike '*distinct accounts*') { throw } }
    try { Assert-PoeRoles -Root $rootFixture -ChatId 'worker'; throw 'Accepted worker as chat' } catch { if ($_.Exception.Message -notlike '*distinct accounts*') { throw } }
    Write-Output 'PASS chat role separation in both setup orders'
} finally { [IO.Directory]::Delete($rootFixture,$true) }

& (Join-Path $PSScriptRoot BatchLogon.ps1)
& (Join-Path $PSScriptRoot LiveEnrollment.ps1)
