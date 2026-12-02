function Get-PoeOwnedTask([string]$Name,[string]$Tag) {
    # Enumerating the root folder also propagates scheduler errors.
    $task = Get-ScheduledTask -ErrorAction Stop | Where-Object { $_.TaskPath -eq '\' -and $_.TaskName -eq $Name }
    if (-not $task) { return }
    if ($Tag -notmatch '^PoeWin:[0-9a-f-]{36}$' -or $task.Description -cne $Tag) {
        throw "Refused to modify unowned scheduled task: $Name"
    }
    return $task
}
function Assert-PoeTask([string]$Name,[string]$Tag,[switch]$AllowRunningLive) {
    $task=Get-PoeOwnedTask $Name $Tag
    if ($task -and $task.State -eq 'Running' -and -not ($Name -ceq 'PoeWin-Live' -and $AllowRunningLive)) { throw "Scheduled task is busy: $Name" }
}


function Stop-PoeOwnedLive([string]$Tag) {
    $task=Get-PoeOwnedTask 'PoeWin-Live' $Tag
    if (-not $task -or $task.State -notin @('Running','Queued')) { return }
    Stop-ScheduledTask -TaskName 'PoeWin-Live' -TaskPath '\' -ErrorAction Stop
    $watch=[Diagnostics.Stopwatch]::StartNew()
    do {
        $task=Get-PoeOwnedTask 'PoeWin-Live' $Tag
        if (-not $task -or $task.State -notin @('Running','Queued')) { return }
        if ($watch.Elapsed.TotalSeconds -ge 30) { throw 'Owned PoeWin-Live did not stop within 30 seconds.' }
        Start-Sleep -Milliseconds 200
    } while ($true)
}
