function Assert-PoeRoles([string]$Root,[string]$AuthorId,[string]$ReviewerId,[string]$OperatorId) {
    if (-not $OperatorId -and [IO.File]::Exists("$Root/state/operator.sid")) {
        $OperatorId=[IO.File]::ReadAllText("$Root/state/operator.sid")
    }
    if (-not $AuthorId -and [IO.File]::Exists("$Root/agent-Author/role.json")) {
        $AuthorId=([IO.File]::ReadAllText("$Root/agent-Author/role.json")|ConvertFrom-Json).Sid
    }
    if (-not $ReviewerId -and [IO.File]::Exists("$Root/agent-Reviewer/role.json")) {
        $ReviewerId=([IO.File]::ReadAllText("$Root/agent-Reviewer/role.json")|ConvertFrom-Json).Sid
    }
    $ids=@($AuthorId,$ReviewerId,$OperatorId,[IO.File]::ReadAllText("$Root/state/worker.sid")) | Where-Object { $_ }
    if (@($ids | Select-Object -Unique).Count -ne @($ids).Count) { throw 'Worker, author, reviewer and operator require distinct accounts.' }
}
