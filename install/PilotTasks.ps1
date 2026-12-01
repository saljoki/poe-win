# The native fixture calls the same actions on demand without arming real timers.
function Register-PoePilotTasks([string]$App,[string]$PowerShell,[string]$Tag,[switch]$OnDemand) {
    $exe = Join-Path $App 'PoeWin.exe'
    $actions = [ordered]@{
        'PoeWin-Recover' = New-ScheduledTaskAction -Execute $exe -Argument recover
        'PoeWin-Fixture' = New-ScheduledTaskAction -Execute $PowerShell -Argument ('-NoProfile -NonInteractive -File "{0}\Supervise.ps1"' -f $App)
        'PoeWin-Health' = New-ScheduledTaskAction -Execute $exe -Argument health
        'PoeWin-Triage' = New-ScheduledTaskAction -Execute $exe -Argument triage
    }
    $principal = New-ScheduledTaskPrincipal -UserId SYSTEM -LogonType ServiceAccount -RunLevel Highest
    $settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Minutes 10)
    $triggers = @{}
    if (-not $OnDemand) {
        $triggers['PoeWin-Recover'] = New-ScheduledTaskTrigger -AtStartup
        $triggers['PoeWin-Fixture'] = New-ScheduledTaskTrigger -Daily -At '01:00'
        $triggers['PoeWin-Health'] = New-ScheduledTaskTrigger -Once -At ((Get-Date).AddMinutes(1)) -RepetitionInterval (New-TimeSpan -Minutes 10)
        $triggers['PoeWin-Triage'] = New-ScheduledTaskTrigger -Daily -At '08:00'
    }
    foreach ($name in $actions.Keys) {
        $schedule = @{}
        if ($triggers.ContainsKey($name)) { $schedule.Trigger = $triggers[$name] }
        Register-ScheduledTask -TaskName $name -Action $actions[$name] -Principal $principal -Description $Tag -Settings $settings -Force @schedule | Out-Null
    }
}
