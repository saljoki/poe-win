# Inspect OS process records so the elevated drill reads no worker-controlled files.
function Get-FixtureProcesses([string]$Executable,[string]$RunId) {
    if ($RunId -cnotmatch '\Abuild-fixture-[0-9]{8}-[0-9]{4}-[a-f0-9]{4}\z') { throw 'Invalid fixture run ID.' }
    $processes=@(Get-CimInstance Win32_Process -Filter "Name = 'PoeWin.exe'" |
        Where-Object { $_.ExecutablePath -ieq $Executable })
    $fixture=@($processes | Where-Object { $_.CommandLine -match ("\sfixture " + [regex]::Escape($RunId) + " [0-9]+\s*$") })
    if ($fixture.Count -ne 1) { return }
    $child=@($processes | Where-Object {
        $_.ParentProcessId -eq $fixture[0].ProcessId -and $_.CommandLine -match '\sfixture-child\s*$'
    })
    if ($child.Count -eq 1) { [pscustomobject]@{Parent=$fixture[0].ProcessId; Child=$child[0].ProcessId} }
}

# RunStore appends to the ledger before rendering the dashboard and releasing
# supervisor.lock. Wait for this invocation to finish before reading or starting
# another task. Scheduler timestamps have only second precision.
function Test-FixtureTaskComplete([string]$Name, [datetime]$Since) {
    $task = Get-ScheduledTask -TaskName $Name -TaskPath '\'
    if ($task.State -ne 'Ready') { return $false }
    $info = Get-ScheduledTaskInfo -TaskName $Name -TaskPath '\'
    return $info.LastRunTime -ge $Since.AddSeconds(-1) -and $info.LastTaskResult -eq 0
}
