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
