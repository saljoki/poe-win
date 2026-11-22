function Assert-PoeTask([string]$Name,[string]$Tag) {
    # Enumerating the root folder also propagates scheduler errors.
    $task = Get-ScheduledTask -ErrorAction Stop | Where-Object { $_.TaskPath -eq '\' -and $_.TaskName -eq $Name }
    if (-not $task) { return }
    if ($Tag -notmatch '^PoeWin:[0-9a-f-]{36}$' -or $task.Description -cne $Tag) {
        throw "Refused to modify unowned scheduled task: $Name"
    }
    if ($task.State -eq 'Running') { throw "Scheduled task is busy: $Name" }
}
