# Numeric diagnostics for an ephemeral native runner. Never print task arguments,
# environment, command lines, messages, or arbitrary event fields.
function Write-PoeSchedulerEvidence([datetime]$Since) {
    $logs=@(
        @{LogName='Microsoft-Windows-TaskScheduler/Operational';StartTime=$Since;Id=@(101,103,104,203,311)},
        @{LogName='Security';StartTime=$Since;Id=4625}
    )
    foreach ($filter in $logs) {
        Get-WinEvent -FilterHashtable $filter -ErrorAction SilentlyContinue | Select-Object -First 200 | ForEach-Object {
            $event=$_
            $fields=@{}
            foreach ($field in ([xml]$event.ToXml()).Event.EventData.Data) { $fields[$field.Name]=$field.'#text' }
            $task=$null; $account=$null
            if ($fields.TaskName -match '\A\\PoeWin-[A-Za-z]+\z' ) { $task=$fields.TaskName }
            if ($fields.TargetUserName -match '\APoeWin[A-Za-z]+\z') { $account=$fields.TargetUserName }
            if ($task -or $account) {
                $safe=@()
                foreach ($name in @('ErrorValue','ResultCode','Status','SubStatus','LogonType')) {
                    if ($fields[$name] -match '\A(?:0x[0-9A-Fa-f]+|[0-9]+)\z') { $safe+="$name=$($fields[$name])" }
                }
                Write-Host "Scheduler evidence event $($event.Id) $task $account $safe"
            }
        }
    }
}
