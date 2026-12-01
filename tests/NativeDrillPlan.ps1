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
