# Portable scheduling checks: every Windows command here is a local fixture.
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot NativeDrillPlan.ps1)
. (Join-Path $PSScriptRoot '../install/PilotTasks.ps1')
$all=@(Get-PoeNativeDrillPlan All payload stubs)
if (($all.Name -join ',') -ne 'task-ownership,pilot,overnight,whatsapp,live') { throw 'Unexpected native acceptance order' }
foreach ($lane in @('Pilot','Overnight','WhatsApp','Live')) {
    $plan=@(Get-PoeNativeDrillPlan $lane payload stubs)
    $entry=$plan[-1]
    if ($plan.Count -ne 2 -or $plan[0].Script -ne 'TaskOwnership.ps1' -or
        $entry.Script -cne "Windows$lane.ps1" -or $entry.Arguments.Payload -ne 'payload' -or
        $entry.Arguments.StubPayload -ne 'stubs') { throw "Wrong plan for $lane" }
}
Write-Output 'PASS Sandbox and workflow select the scheduled offline drills in clean-install order'

$started=Get-Date
foreach ($status in @(0x41300,0x41301,0x41303,0x41325)) {
    if (!(Test-PoeDrillTaskPending Ready $started $started $status)) { throw "Transitional task status $status became a failure" }
}
foreach ($result in @(0,1)) {
    if (Test-PoeDrillTaskPending Ready $started $started $result) { throw "Completed task result $result was suppressed" }
}
Write-Output 'PASS sampled scheduler transitions preserve genuine task completion and failure'

# A completed ledger entry may already be visible while recovery still owns the supervisor lock.
& {
    . (Join-Path $PSScriptRoot FixtureProcesses.ps1)
    $since = [datetime]::new(2026,1,1,12,0,0,500)
    $task = @{ State='Running' }
    $info = @{ LastRunTime=$since.Date.AddHours(12); LastTaskResult=0 }
    function Get-ScheduledTask($TaskName,$TaskPath) { $task }
    function Get-ScheduledTaskInfo($TaskName,$TaskPath) { $info }
    foreach ($taskState in 'Running','Queued','Disabled') {
        $task.State = $taskState
        if (Test-FixtureTaskComplete PoeWin-Recover $since) { throw "Accepted $taskState recovery" }
    }
    $task.State = 'Ready'
    if (!(Test-FixtureTaskComplete PoeWin-Recover $since)) { throw 'Did not accept current recovery with a whole-second start time' }
    foreach ($result in 1,0x41301,0x41303) {
        $info.LastTaskResult = $result
        if (Test-FixtureTaskComplete PoeWin-Recover $since) { throw "Accepted unsuccessful recovery result $result" }
    }
    $info.LastTaskResult = 0
    $info.LastRunTime = $since.AddMinutes(-5)
    if (Test-FixtureTaskComplete PoeWin-Recover $since) { throw 'Accepted recovery from a previous boot' }
}
Write-Output 'PASS release proof waits for this boot and a completed successful task'

function New-ScheduledTaskAction($Execute,$Argument) { @{Execute=$Execute;Argument=$Argument} }
function New-ScheduledTaskPrincipal($UserId,$LogonType,$RunLevel) { $UserId }
function New-ScheduledTaskSettingsSet([switch]$StartWhenAvailable,$MultipleInstances,$ExecutionTimeLimit) { $MultipleInstances }
function New-ScheduledTaskTrigger([switch]$AtStartup,[switch]$Daily,[switch]$Once,$At,$RepetitionInterval) {
    if ($AtStartup) { return 'startup' }
    if ($Daily) { return "daily $At" }
    if ($Once -and $RepetitionInterval.TotalMinutes -eq 10 -and $At -gt (Get-Date)) { return 'every ten minutes' }
    throw 'Unknown schedule'
}
function Register-ScheduledTask($TaskName,$Action,$Principal,$Description,$Settings,[switch]$Force,$Trigger) {
    if (-not $Force -or $Principal -ne 'SYSTEM' -or $Description -ne 'owned' -or $Settings -ne 'IgnoreNew') { throw 'Registration properties changed' }
    $registered.Add($TaskName,@{Trigger=$Trigger;Action=$Action.Argument})
}
$registered=@{}
Register-PoePilotTasks $PSScriptRoot 'powershell.exe' 'owned'
$schedule=@{'PoeWin-Fixture'='daily 01:00';'PoeWin-Recover'='startup';'PoeWin-Health'='every ten minutes';'PoeWin-Triage'='daily 08:00'}
if ($registered.Count -ne $schedule.Count) { throw 'Expected four pilot tasks' }
foreach ($name in $schedule.Keys) {
    if ($registered[$name].Trigger -ne $schedule[$name]) { throw "Wrong production schedule for $name" }
}
$production=$registered
$registered=@{}
Register-PoePilotTasks $PSScriptRoot 'powershell.exe' 'owned' -OnDemand
if ($registered.Count -ne $production.Count) { throw 'Expected all pilot actions in fixture mode' }
foreach ($name in $production.Keys) {
    if ($registered[$name].Action -ne $production[$name].Action -or $null -ne $registered[$name].Trigger) {
        throw "Automatic trigger or different action in fixture mode for $name"
    }
}
Write-Output 'PASS production schedules and trigger-free on-demand actions'

# This job routes repository code onto a self-hosted Windows machine. Keep the gate
# in the workflow, where it runs before GitHub assigns a runner.
$workflow=[IO.File]::ReadAllLines((Join-Path $PSScriptRoot '../.github/workflows/native-windows.yml'))
$guard="    if: github.event_name == 'workflow_dispatch' && ((inputs.runner == 'windows-2025' && startsWith(github.ref, 'refs/heads/')) || (inputs.runner == 'poe-win11-disposable' && github.ref == 'refs/heads/main'))"
$job=[Array]::IndexOf($workflow,'  fixture:')
if ($job -lt 0 -or $workflow[$job+1] -cne $guard -or
    $workflow[($job+1)..($workflow.Length-1)] -cnotcontains '    runs-on: ${{ inputs.runner }}') {
    throw 'Native job must require manual branch dispatch and reserve self-hosted execution for main'
}
Write-Output 'PASS hosted branch dispatch and main-only self-hosted execution guard'
