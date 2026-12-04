function Assert-PoeRoles([string]$Root,[string]$AuthorId,[string]$ReviewerId,[string]$OperatorId,[string]$ChatId,[string]$LiveId) {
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
    if (-not $LiveId -and [IO.File]::Exists("$Root/state/live.sid")) { $LiveId=[IO.File]::ReadAllText("$Root/state/live.sid") }
    $ids=@($AuthorId,$ReviewerId,$OperatorId,$ChatId,$LiveId,[IO.File]::ReadAllText("$Root/state/worker.sid")) | Where-Object { $_ }
    if (@($ids | Select-Object -Unique).Count -ne @($ids).Count) { throw 'Worker, author, reviewer, operator, chat and live require distinct accounts.' }
}

# A reviewer on the author's provider is not an independent check. Enroll one only on request.
function Assert-PoeRoleProviders([string]$AuthorProvider,[string]$ReviewerProvider,[bool]$AllowSame) {
    if ($AuthorProvider -ieq $ReviewerProvider -and -not $AllowSame) {
        throw 'The author and reviewer use the same provider. Choose a different provider for one role, or pass -AllowSameProvider to accept reviews that are not independent.'
    }
}
