# The Alpha room journey of PackageDrill.ps1, over the routes the dashboard uses. PackageDrill.ps1 runs it against the
# packaged executable on Windows. tests/PackageDrillAlphaChecks.ps1 runs the same functions against the host on Linux.
# Only the built-in synthetic agents take part.

# Windows can hold an executable or a database open for a moment after its process has ended, so the deletion is retried
# until the limit. A folder that is still held then fails the drill.
function Remove-DrillFolder([string]$Path, [double]$LimitSeconds = 30) {
    $until = [DateTime]::UtcNow.AddSeconds($LimitSeconds)
    while (Test-Path -LiteralPath $Path) {
        try { Remove-Item -LiteralPath $Path -Force -Recurse -ErrorAction Stop }
        catch {
            if ([DateTime]::UtcNow -ge $until) { throw }
            Start-Sleep -Milliseconds 250
        }
    }
}

# Sends one request and returns its exact text beside the parsed data, so a later answer can be compared character by character.
function Invoke-AlphaRequest($Http, [string]$Path, [string]$Body, [int[]]$Expect = 200) {
    $method = if ($Body) { 'POST' } else { 'GET' }
    try {
        $response = if ($Body) {
            $Http.PostAsync($Path, [Net.Http.StringContent]::new($Body, [Text.Encoding]::UTF8, 'application/json')).GetAwaiter().GetResult()
        } else { $Http.GetAsync($Path).GetAwaiter().GetResult() }
        $text = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    } catch { throw "Alpha room drill: $method $Path got no answer. $($_.Exception.GetBaseException().Message)" }
    $status = [int]$response.StatusCode
    if ($status -notin $Expect) { throw "Alpha room drill: $method $Path answered HTTP $status instead of $($Expect -join ' or '). $text" }
    return @{ Path = $Path; Body = $Body; Status = $status; Text = $text; Data = ($text | ConvertFrom-Json).data }
}

# Every accepted create and command, in the order the drill sent them. A refusal leaves no receipt.
$alphaReceipts = [Collections.Generic.List[object]]::new()

function Send-AlphaData($Http, [string]$Path, $Data, [int[]]$Expect = 200) {
    $sent = Invoke-AlphaRequest $Http $Path (@{ schemaVersion = 1; data = $Data } | ConvertTo-Json -Depth 5 -Compress) $Expect
    if ($sent.Status -lt 300) { $alphaReceipts.Add($sent) }
    return $sent
}

function Get-AlphaRoster($Agents) {
    $number = 0
    $Agents | ForEach-Object { $number++; @{ agentId = $_.id; role = "Position $number" } }
}

function New-AlphaRoom($Http, $Agents, [string]$Brief) {
    $roster = @(Get-AlphaRoster $Agents)
    return Send-AlphaData $Http 'rooms' @{ idempotencyKey = [guid]::NewGuid(); title = "$($roster.Count) agents"; brief = $Brief
        mode = 'roundtable'; participants = $roster; deadlineMinutes = 10 } 201
}

function Send-AlphaCommand($Http, $Room, [string]$Action, [string]$Text, [int[]]$Expect = 200) {
    $data = @{ idempotencyKey = [guid]::NewGuid(); expectedRevision = $Room.revision }
    if ($Text) { $data.text = $Text }
    return Send-AlphaData $Http "rooms/$($Room.id)/$Action" $data $Expect
}

# Waits for the room to finish, then holds its roster and its turns against the agents the operator asked for. In seat
# order, each assesses once and then replies once. The first seat writes the only synthesis, last.
function Wait-AlphaRoom($Http, $Room, $Agents) {
    $until = [DateTime]::UtcNow.AddSeconds(30)
    while (($now = (Invoke-AlphaRequest $Http "rooms/$($Room.id)").Data).state -cne 'completed') {
        if ($now.state -cne 'running' -or [DateTime]::UtcNow -ge $until) {
            throw "Alpha room drill: room '$($now.title)' is $($now.state) ($($now.reason)) instead of completed."
        }
        Start-Sleep -Milliseconds 50
    }
    $roster = @($now.participants | ForEach-Object { "$($_.role) $($_.agentId)" }) -join ', '
    $requested = @(Get-AlphaRoster $Agents | ForEach-Object { "$($_.role) $($_.agentId)" }) -join ', '
    if ($roster -cne $requested) { throw "Alpha room drill: room '$($now.title)' has the roster $roster instead of the requested $requested." }
    $messages = @((Invoke-AlphaRequest $Http "rooms/$($Room.id)/messages").Data.items)
    $turns = @($messages | Where-Object kind -CIn 'assessment', 'peerReply', 'synthesis' | ForEach-Object { "$($_.kind) $($_.agentId)" }) -join ', '
    $expected = (@($Agents | ForEach-Object { "assessment $($_.id)" }) + @($Agents | ForEach-Object { "peerReply $($_.id)" }) +
        "synthesis $($Agents[0].id)") -join ', '
    if ($turns -cne $expected) { throw "Alpha room drill: room '$($now.title)' recorded the turns $turns instead of $expected." }
    if ($now.synthesis -cne $messages[-1].text -or $now.disagreements.Count -ne $Agents.Count) {
        throw "Alpha room drill: room '$($now.title)' lost its synthesis or a disagreement."
    }
}

# The synthetic agents answer at once, so a pause can lose the race with the scheduler. It is sent with Start's own
# revision, so the host accepts it only while no turn has begun, and the room can always be resumed. When it comes too
# late the room finishes and a new one takes its place.
function New-AlphaPausedRoom($Http, $Agents) {
    foreach ($attempt in 1..8) {
        $room = (New-AlphaRoom $Http $Agents 'Compare a checklist with a walkthrough.').Data
        $room = (Send-AlphaCommand $Http $room 'start').Data
        $pause = Send-AlphaCommand $Http $room 'pause' -Expect 200, 409
        if ($pause.Status -eq 409) { Wait-AlphaRoom $Http $room $Agents; continue }
        if ($pause.Data.state -cne 'paused' -or $pause.Data.allowedActions -cnotcontains 'resume') {
            throw "Alpha room drill: Pause left the room $($pause.Data.state), allowing $($pause.Data.allowedActions -join ', ')."
        }
        return $pause.Data
    }
    throw 'Alpha room drill: every pause came after the first turn, in 8 rooms.'
}

# Each room with its transcript, as the exact text the dashboard receives. The host must list every room the drill
# created and no other: a comparison over a short list would pass without looking at the missing rooms.
function Get-AlphaHistory($Http) {
    $listed = @((Invoke-AlphaRequest $Http 'rooms').Data | ForEach-Object { [string]$_.id })
    $created = @($alphaReceipts | Where-Object Path -CEQ 'rooms' | ForEach-Object { [string]$_.Data.id })
    if ((($listed | Sort-Object) -join ' ') -cne (($created | Sort-Object) -join ' ')) {
        throw "Alpha room drill: the host lists the rooms ($($listed -join ', ')) instead of the created ($($created -join ', '))."
    }
    $history = [ordered]@{}
    foreach ($id in $listed) {
        $history[$id] = (Invoke-AlphaRequest $Http "rooms/$id").Text + [Environment]::NewLine + (Invoke-AlphaRequest $Http "rooms/$id/messages").Text
    }
    return $history
}

function Assert-AlphaHistory($Http, $Before, [string]$When, [string]$Except) {
    $now = Get-AlphaHistory $Http
    if (($now.Keys -join ' ') -cne ($Before.Keys -join ' ')) { throw "Alpha room drill: the list of rooms changed $When." }
    foreach ($id in $Before.Keys) {
        if ($id -cne $Except -and $now[$id] -cne $Before[$id]) {
            throw "Alpha room drill: room $id changed $When.$([Environment]::NewLine)Before: $($Before[$id])$([Environment]::NewLine)After: $($now[$id])"
        }
    }
}

function Wait-AlphaHost($Http, $Process) {
    $until = [DateTime]::UtcNow.AddSeconds(45)
    $reason = ''
    while ([DateTime]::UtcNow -lt $until) {
        if ($Process.HasExited) { throw "Alpha room drill: the host exited with $($Process.ExitCode) while starting." }
        try { return ($Http.GetStringAsync('availability').GetAwaiter().GetResult() | ConvertFrom-Json).data }
        catch { $reason = $_.Exception.GetBaseException().Message; Start-Sleep -Milliseconds 200 }
    }
    throw "Alpha room drill: the host did not answer within 45 seconds. $reason"
}

# StartHost starts the host with AlphaRoom enabled and returns its process. The drill kills that process hard, starts it
# again on the same data and checks what the operator sees.
function Invoke-AlphaRoomDrill([Net.Http.HttpMessageHandler]$Handler, [int]$Port, [scriptblock]$StartHost) {
    $http = [Net.Http.HttpClient]::new($Handler, $false)
    $http.BaseAddress = "https://127.0.0.1:$Port/api/v2/collaboration/"
    $http.Timeout = [TimeSpan]::FromSeconds(20)
    $http.DefaultRequestHeaders.Add('Origin', "https://127.0.0.1:$Port")
    $http.DefaultRequestHeaders.Add('X-Poe-Operator', '1')
    $alphaReceipts.Clear()
    $running = $null
    try {
        $running = & $StartHost
        $mode = Wait-AlphaHost $http $running
        $agents = (Invoke-AlphaRequest $http 'agents').Data
        if ($mode.mode -cne 'synthetic' -or $mode.native.state -cne 'disabled' -or $agents.Count -ne 3 -or $agents.selectable -contains $false) {
            throw "Alpha room drill: expected three selectable synthetic agents and no native dispatch, found $($agents.Count) in mode $($mode.mode)."
        }
        if ((Invoke-AlphaRequest $http 'rooms').Data.Count) { throw 'Alpha room drill: the host started with a room that no operator created.' }

        $create = New-AlphaRoom $http $agents[0..1] ''
        if ($create.Data.state -cne 'draft' -or $create.Data.allowedActions -ccontains 'start') { throw 'Alpha room drill: a room without a brief must stay a draft.' }
        $edited = Send-AlphaCommand $http $create.Data 'edit-brief' 'Compare two onboarding plans.'
        $start = Send-AlphaCommand $http $edited.Data 'start'
        Wait-AlphaRoom $http $start.Data $agents[0..1]
        Write-Host 'PASS operator creates, briefs and starts a two-agent room: one assessment and one reply from each requested agent, then the first agent''s synthesis'

        $room = New-AlphaPausedRoom $http $agents
        $room = (Send-AlphaCommand $http $room 'steer' 'Focus on the first week.').Data
        $room = (Send-AlphaCommand $http $room 'resume').Data
        Wait-AlphaRoom $http $room $agents
        $steer = @((Invoke-AlphaRequest $http "rooms/$($room.id)/messages").Data.items | Where-Object kind -CEQ 'steer')
        if ($steer.Count -ne 1 -or $steer[0].text -cne 'Focus on the first week.') { throw 'Alpha room drill: the transcript lost the operator note.' }
        Write-Host 'PASS operator pauses, steers and resumes a three-agent room through the same turns'

        $cancelled = (Send-AlphaCommand $http (New-AlphaPausedRoom $http $agents[0..1]) 'cancel').Data
        if ($cancelled.state -cne 'cancelled' -or $cancelled.allowedActions.Count) { throw "Alpha room drill: Cancel left the room $($cancelled.state)." }
        if ((Invoke-AlphaRequest $http 'account-holds').Data.accounts.Count) { throw 'Alpha room drill: a synthetic agent is listed with an account hold.' }
        $null = Send-AlphaData $http 'account-holds/release' @{ idempotencyKey = [guid]::NewGuid(); accountKey = 'codex-S-1-5-21-1-2-3-1001'
            roomId = $room.id; sequence = 1; reason = 'authRequired'; signInConfirmed = $true } 404
        Write-Host 'PASS operator cancels a paused room, and the host lists and releases no account hold for synthetic agents'

        $open = New-AlphaPausedRoom $http $agents[0..1]
        $before = Get-AlphaHistory $http
        $running.Kill()
        $running.WaitForExit()
        $running.Dispose()
        $running = $null
        $running = & $StartHost
        $null = Wait-AlphaHost $http $running

        Assert-AlphaHistory $http $before 'across the hard kill'
        foreach ($sent in $alphaReceipts) {
            # A draft offers Start only while no room holds the host slot. The paused room holds it now, so a draft's
            # receipt must come back without that one action. Every other receipt must be the exact text.
            $original = if ($sent.Data.state -ceq 'draft') { $sent.Text.Replace(',"start"]', ']') } else { $sent.Text }
            $again = Invoke-AlphaRequest $http $sent.Path $sent.Body $sent.Status
            if ($again.Text -cne $original) {
                throw "Alpha room drill: a retry of POST $($sent.Path) did not return its original receipt after the restart.$([Environment]::NewLine)Before: $original$([Environment]::NewLine)After: $($again.Text)"
            }
        }
        Assert-AlphaHistory $http $before 'when requests from before the kill were retried'
        Write-Host "PASS after a hard kill and restart all $($before.Count) created rooms are listed, every room and transcript is identical, and all $($alphaReceipts.Count) accepted requests return their original status and body, less Start on a draft while a room is paused"

        # Finishing this room takes the scheduler past every other room again. None of them may move.
        Wait-AlphaRoom $http (Send-AlphaCommand $http $open 'resume').Data $agents[0..1]
        Assert-AlphaHistory $http $before 'while the last room was resumed' $open.id
        Write-Host 'PASS the room paused across the kill resumes and runs each turn once, and no finished turn runs again'
    } finally {
        if ($running) {
            if (!$running.HasExited) { $running.Kill(); $running.WaitForExit() }
            $running.Dispose()
        }
        $http.Dispose()
    }
}
