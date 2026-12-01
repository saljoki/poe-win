# Pilot must see a clean machine. Later drills can reuse its retained version and ledger.
function Get-PoeNativeDrillPlan(
    [ValidateSet('Pilot','Overnight','WhatsApp','Live','All')][string]$Drill,
    [string]$Payload,[string]$StubPayload
) {
    [pscustomobject]@{Name='task-ownership';Script='TaskOwnership.ps1';Arguments=@{}}
    foreach ($lane in @('Pilot','Overnight','WhatsApp','Live')) {
        if ($Drill -ne 'All' -and $Drill -ne $lane) { continue }
        $arguments=@{Payload=$Payload}
        if ($lane -ne 'Pilot') { $arguments.StubPayload=$StubPayload }
        [pscustomobject]@{Name=$lane.ToLowerInvariant();Script="Windows$lane.ps1";Arguments=$arguments}
    }
}


# Status and LastTaskResult are read separately; either can still describe
# the preceding transition while the task is starting or completing.
function Test-PoeDrillTaskPending([string]$State,[datetime]$LastRun,[datetime]$Started,[long]$Result) {
    return $State -in @('Running','Queued') -or $LastRun -lt $Started -or
        $Result -in @(0x41300,0x41301,0x41303,0x41325)
}
