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
. (Join-Path $PSScriptRoot '../install/RoleIdentity.ps1')
$tmp=Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N'))
try {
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
