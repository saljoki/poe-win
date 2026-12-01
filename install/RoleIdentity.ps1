function Assert-PoeRoles([string]$Root,[string]$AuthorId,[string]$ReviewerId,[string]$OperatorId,[string]$ChatId) {
    if (-not $OperatorId -and [IO.File]::Exists("$Root/state/operator.sid")) {
        $OperatorId=[IO.File]::ReadAllText("$Root/state/operator.sid")
    }
    if (-not $AuthorId -and [IO.File]::Exists("$Root/agent-Author/role.json")) {
        $AuthorId=([IO.File]::ReadAllText("$Root/agent-Author/role.json")|ConvertFrom-Json).Sid
    }
    if (-not $ReviewerId -and [IO.File]::Exists("$Root/agent-Reviewer/role.json")) {
        $ReviewerId=([IO.File]::ReadAllText("$Root/agent-Reviewer/role.json")|ConvertFrom-Json).Sid
    }
    if (-not $ChatId -and [IO.File]::Exists("$Root/state/chat.sid")) { $ChatId=[IO.File]::ReadAllText("$Root/state/chat.sid") }
    $ids=@($AuthorId,$ReviewerId,$OperatorId,$ChatId,[IO.File]::ReadAllText("$Root/state/worker.sid")) | Where-Object { $_ }
    if (@($ids | Select-Object -Unique).Count -ne @($ids).Count) { throw 'Worker, author, reviewer operator and chat require distinct accounts.' }
}
