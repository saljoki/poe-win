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
        $entry.Arguments.ContainsKey('StubPayload') -ne ($lane -ne 'Pilot') -or
        ($lane -ne 'Pilot' -and $entry.Arguments.StubPayload -ne 'stubs')) { throw "Wrong plan for $lane" }
}
Write-Output 'PASS Sandbox and workflow select the scheduled offline drills in clean-install order'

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
