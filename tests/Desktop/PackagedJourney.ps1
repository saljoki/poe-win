#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackageDirectory,
    [Parameter(Mandatory)][string]$FixtureHost
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$package = (Resolve-Path -LiteralPath $PackageDirectory).Path
$fixture = Get-Item -LiteralPath $FixtureHost
$root = [IO.Directory]::CreateTempSubdirectory('Poe desktop journey ')
$stage = $root.CreateSubdirectory('harness').FullName
$repo = $root.CreateSubdirectory('project with spaces').FullName
$client = $null

function Assert-Review([bool]$Condition, [string]$Label) {
    if (!$Condition) { throw "Desktop journey failed at $Label." }
    "PASS $Label"
}
function Invoke-RepoGit {
    & git -C $repo -c commit.gpgsign=false -c user.name=Fixture -c user.email=fixture@example.invalid @args
    if ($LASTEXITCODE) { throw 'Disposable Git setup failed.' }
}
function Start-SessionFixture([string]$Mode, [string]$Parent = $root.FullName) {
    $info = [Diagnostics.ProcessStartInfo]::new((Join-Path $stage $fixture.Name))
    $info.WorkingDirectory = $stage
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $info.RedirectStandardOutput = $true
    $info.StandardInputEncoding = $info.StandardOutputEncoding = [Text.UTF8Encoding]::new($false, $true)
    $info.Environment['POE_DESKTOP_PWSH'] = (Get-Process -Id $PID).Path
    foreach ($arg in '--fixture-session', $Parent, $Mode) { $info.ArgumentList.Add($arg) }
    [Diagnostics.Process]::Start($info)
}
function Stop-SessionFixture {
    if ($null -eq $script:client) { return }
    $p = $script:client
    $script:client = $null
    try {
        $p.StandardInput.Close()
        if (!$p.WaitForExit(10000) -or $p.ExitCode -ne 0) { throw 'The fixture failed to shut down.' }
    } finally {
        if (!$p.HasExited) { $p.Kill($true) }
        $p.Dispose()
    }
}
function Send-Request([hashtable]$Request, [switch]$Refuse) {
    $client.StandardInput.WriteLine((ConvertTo-Json -Compress -Depth 6 -InputObject $Request))
    $read = $client.StandardOutput.ReadLineAsync()
    if (!$read.Wait(60000)) { throw 'Timed out waiting for a desktop response.' }
    if (!$read.Result) { throw "Missing desktop response to $($Request.op)." }
    $reply = ConvertFrom-Json -InputObject $read.Result
    if ($reply.ok -eq [bool]$Refuse) { throw "Unexpected outcome for $($Request.op)." }
    if ($Refuse) {
        if ($read.Result -match 'UNSTAGED|UNTRACKED|fixture-secret|return x|\.git') {
            throw 'Refusal leaked source content.'
        }
        return
    }
    $reply
}
function Get-Launches([string]$Parent = $root.FullName) {
    $log = Join-Path $Parent 'launches.txt'
    if (![IO.File]::Exists($log)) { return 0 }
    # Share writes so polling never blocks a stand-in that is appending its launch.
    $reader = [IO.StreamReader]::new([IO.FileStream]::new($log, 'Open', 'Read', 'ReadWrite'))
    try { @($reader.ReadToEnd().Split("`n", [StringSplitOptions]::RemoveEmptyEntries)).Count }
    finally { $reader.Dispose() }
}
function Wait-Launches([string]$Parent, [int]$Count) {
    for ($i = 0; $i -lt 600 -and (Get-Launches $Parent) -lt $Count; $i++) { Start-Sleep -Milliseconds 50 }
    if ((Get-Launches $Parent) -ne $Count) { throw "Expected $Count stand-in launches." }
}
function Send-Step($Room) {
    # Leave the turn in flight so the journey can close or kill the host before it settles.
    $client.StandardInput.WriteLine((ConvertTo-Json -Compress -InputObject @{op='step';id=$Room.id;version=$Room.version}))
    $client.StandardOutput.ReadLineAsync()
}
function Assert-Plain($Room) {
    $Room.reason -cnotmatch '\b(peer|engine|desktop|provider)\.[A-Za-z]'
}
function Send-Room([string]$Operation, $Room, [string]$Text) {
    $cmd = @{op=$Operation;id=$Room.id;version=$Room.version}
    if ($Text) { $cmd.text = $Text }
    (Send-Request $cmd).room
}
function Get-Claude {
    @((Send-Request @{op='status'}).agents | Where-Object provider -EQ 'Claude')[0]
}
function Wait-Release {
    # A process list can show a program for a moment after it was ended.
    for ($i = 0; $i -lt 100; $i++) {
        $agent = Get-Claude
        if ($agent.release) { return $agent }
        Start-Sleep -Milliseconds 100
    }
    throw "No release was offered: $($agent.note)"
}
function Invoke-Release($Agent, [string]$Parent) {
    # The window sends these four fields. One that names another hold, reviewer or kind, or that is left out, releases nothing.
    $release = @{op=$Agent.release.op;agents=@($Agent.id);id=$Agent.release.id;version=$Agent.release.version}
    $launches = Get-Launches $Parent
    $changes = @(
        @{version=$release.version + 1}, @{id=[guid]::NewGuid()}, @{agents=@([guid]::NewGuid())}, @{agents=@()}
        @{version=$null}, @{id=$null}, @{agents=$null}
        'confirmSignIn','releaseUsage','releaseUnknown' | Where-Object { $_ -cne $release.op } | ForEach-Object { @{op=$_} }
    )
    foreach ($change in $changes) {
        $bad = $release.Clone()
        foreach ($name in $change.Keys) { if ($null -eq $change[$name]) { $bad.Remove($name) } else { $bad[$name] = $change[$name] } }
        Send-Request $bad -Refuse
    }
    $same = Get-Claude
    Assert-Review ($changes.Count -eq 9 -and $same.held -and $same.release.op -ceq $release.op) "$($release.op): a request for another hold or without a field releases nothing"
    $freed = @((Send-Request $release).agents | Where-Object provider -EQ 'Claude')[0]
    Assert-Review ($freed.ready -and !$freed.held -and !$freed.note -and $null -eq $freed.release -and
        (Get-Launches $Parent) -eq $launches) "$($release.op): the release frees the reviewer and starts nothing"
    Send-Request $release -Refuse
}
try {
    # Only the separately built test executable is allowed to supply stand-ins. Never modify the install.
    if ($fixture.Name -cnotin 'Poe.Desktop.Host.Tests','Poe.Desktop.Host.Tests.exe') { throw 'Expected the test host.' }
    Copy-Item -LiteralPath $fixture.FullName -Destination $stage
    if (Test-Path -LiteralPath (Join-Path $fixture.DirectoryName 'Poe.Desktop.Host.Tests.deps.json')) {
        # The portable matrix uses a framework-dependent test build. The package drill uses a single-file test executable.
        Get-ChildItem -LiteralPath $fixture.DirectoryName -File -Include '*.dll','*.json' | Copy-Item -Destination $stage
        if (!$IsWindows) {
            Copy-Item -LiteralPath (Join-Path $fixture.DirectoryName 'runtimes') -Destination $stage -Recurse
        }
    }
    foreach ($file in 'ReviewSource.ps1','ReviewBrief.ps1','Capture.ps1') {
        Copy-Item -LiteralPath (Join-Path $package $file) -Destination $stage
    }
    . (Join-Path $package 'ReviewSource.ps1')
    . (Join-Path $package 'ReviewBrief.ps1')
    . (Join-Path $package 'RoundtableTransport.ps1')
    $roundtable = [pscustomobject]@{ Process = $null; Pending = $null }
    Invoke-RepoGit init -q
    Invoke-RepoGit config core.autocrlf false
    $file = Join-Path $repo 'limit.cs'
    [IO.File]::WriteAllText($file, "return x < 16;`n")
    Invoke-RepoGit add -- limit.cs
    Invoke-RepoGit commit -qm 'Baseline'
    [IO.File]::WriteAllText($file, "return x <= 16;`n")
    Invoke-RepoGit add -- limit.cs
    [IO.File]::AppendAllText($file, "// UNSTAGED`n")
    [IO.File]::WriteAllText((Join-Path $repo 'private.txt'), 'UNTRACKED fixture-secret')
    $focus = 'Check the boundary at 16 — café'
    $source = Get-PoeReviewSource -Repository $repo -Scope Staged
    $context = (New-PoeReviewBrief -Source $source -Focus $focus).Text
    $client = Start-SessionFixture 'normal'
    $status = Send-Request @{op='status'}
    Assert-Review ($status.agents.Count -eq 2 -and $status.history.Count -eq 0) 'empty private history and two test reviewers'
    $other = Start-SessionFixture 'normal'
    try {
        # Stdin stays open: a busy host exits before reading any request.
        Assert-Review ($other.WaitForExit(10000) -and $other.ExitCode -eq 5 -and
            !$other.StandardOutput.ReadToEnd()) 'duplicate host reports busy without reading or answering'
    } finally {
        if (!$other.HasExited) { $other.Kill($true) }
        $other.Dispose()
    }
    $request = @{op='preview';repository=$repo;scope='Staged';agents=@($status.agents.id);context=$context;focus=$focus}
    $dated = $request.Clone()
    $dated.focus = '2026-12-25T00:00:00Z'
    $dated.context = (New-PoeReviewBrief -Source $source -Focus $dated.focus).Text
    Assert-Review ((Send-Request $dated).preview.context -ceq $dated.context) 'timestamp focus preserved verbatim'
    $wrong = $request.Clone()
    $wrong.context += 'UNSTAGED'
    Send-Request $wrong -Refuse
    $wrong = $request.Clone()
    $wrong.agents = @($status.agents[0].id, $status.agents[0].id)
    Send-Request $wrong -Refuse
    $preview = (Send-Request $request).preview
    Assert-Review ($preview.context -ceq $context -and $preview.recipients.Count -eq 2 -and
        $preview.context.Contains($focus) -and $preview.turns -eq 5 -and $preview.turnSeconds -eq 45) 'exact Unicode brief and bounded sharing'
    Send-Request @{op='start';digest=('a'*64)} -Refuse
    Send-Request @{op='start';digest=$preview.digest} -Refuse
    $preview = (Send-Request $request).preview
    Invoke-RepoGit add -- limit.cs
    Send-Request @{op='start';digest=$preview.digest} -Refuse
    Assert-Review ((Send-Request @{op='status'}).history.Count -eq 0) 'stale Git selection and wrong or reused consent refused before creation'
    [IO.File]::WriteAllText($file, "return x <= 16;`n")
    Invoke-RepoGit add -- limit.cs
    [IO.File]::AppendAllText($file, "// UNSTAGED`n")
    $index = Join-Path $repo '.git/index'
    $worktree = (Get-FileHash -LiteralPath $file).Hash
    $preview = (Send-Request $request).preview
    $room = (Send-Request @{op='start';digest=$preview.digest}).room
    Send-Request @{op='start';digest=$preview.digest} -Refuse
    $room = Send-Room step $room
    Assert-Review ($room.messages.Count -eq 1 -and $room.messages[0].author -eq 'Claude') 'first assessment attributed to the selected reviewer'
    $launches = Get-Launches
    Assert-Review ($room.state -eq 'Running' -and ($room.actions -join ',') -eq 'step,pause,cancel' -and
        $launches -eq 1) 'running review offers no follow-up focus'
    Send-Request @{op='steer';id=$room.id;version=$room.version;text='Explain the precise boundary.'} -Refuse
    $same = (Send-Request @{op='get';id=$room.id}).room
    Assert-Review ($same.state -eq 'Running' -and $same.version -eq $room.version -and
        (ConvertTo-Json -Compress -Depth 6 -InputObject $same.messages) -ceq (ConvertTo-Json -Compress -Depth 6 -InputObject $room.messages) -and
        (Get-Launches) -eq $launches) 'direct follow-up refused while running with version, transcript and launches unchanged'
    Invoke-RepoGit add -- limit.cs
    $room = Send-Room step $room
    Assert-Review ($room.state -eq 'Paused' -and $room.messages.Count -eq 1 -and $room.reason -match 'Restore') 'changed index pauses before the next reviewer'
    Send-Request @{op='resume';id=$room.id;version=$room.version} -Refuse
    [IO.File]::WriteAllText($file, "return x <= 16;`n")
    Invoke-RepoGit add -- limit.cs
    [IO.File]::AppendAllText($file, "// UNSTAGED`n")
    $before = (Get-FileHash -LiteralPath $index).Hash
    $room = Send-Room resume $room
    $paused = Send-Room pause $room
    Send-Request @{op='step';id=$room.id;version=$room.version} -Refuse
    $blocked = (Send-Request $request).preview
    Send-Request @{op='start';digest=$blocked.digest} -Refuse
    Assert-Review ((Send-Request @{op='status'}).history.Count -eq 1) 'paused review blocks a second start without leaving a draft'
    foreach ($bad in 'password=fixture-secret', "invisible$([char]0x200b)text", ('x'*4097)) {
        Send-Request @{op='steer';id=$room.id;version=$paused.version;text=$bad} -Refuse
    }
    Assert-Review ((Send-Request @{op='get';id=$room.id}).room.version -eq $paused.version) 'unsafe follow-ups refused before persistence'
    $paused = Send-Room steer $paused 'Explain the precise boundary.'
    $room = Send-Room resume $paused
    for ($i = 0; $i -lt 6 -and $room.state -eq 'Running'; $i++) { $room = Send-Room step $room }
    Assert-Review ($room.state -eq 'Completed' -and $room.messages.Count -eq 6 -and
        ($room.messages.kind -join ',') -eq 'Assessment,Follow-up,Assessment,Peer reply,Peer reply,Synthesis' -and
        $room.messages[2].author -eq 'Codex' -and $room.messages[0].disagreements.Count -eq 1) 'two independent assessments, operator note, peer replies, synthesis and disagreement'
    $done = $room
    $preview = (Send-Request $request).preview
    $cancelled = Send-Room cancel (Send-Request @{op='start';digest=$preview.digest}).room
    Send-Request @{op='step';id=$cancelled.id;version=$cancelled.version} -Refuse
    Assert-Review ($cancelled.state -eq 'Cancelled' -and !$cancelled.messages.Count) 'cancellation prevents dispatch'
    Stop-SessionFixture
    $client = Start-SessionFixture 'history'
    $history = Send-Request @{op='get';id=$done.id}
    Assert-Review (!$history.agents.Count -and $history.history.Count -eq 2 -and
        $history.room.messages[-1].text -ceq $done.messages[-1].text -and
        $history.room.messages[0].text.Contains('limit.cs:1')) 'outcome reopens after restart without providers'
    Stop-SessionFixture
    $lostNote = "Held: Poe could not confirm how this reviewer's last turn ended, and will not send it again."
    $nextNote = 'Cancel any paused review that uses this reviewer. Local Git review stays available.'
    foreach ($mode in 'auth','quota','unknown') {
        $client = Start-SessionFixture $mode $root.CreateSubdirectory($mode).FullName
        if ($mode -eq 'unknown') {
            $preview = (Send-Request $request).preview
            $room = Send-Room step (Send-Request @{op='start';digest=$preview.digest}).room
            Assert-Review ($room.state -eq 'Paused' -and ($room.actions -join ',') -eq 'cancel' -and (Assert-Plain $room) -and
                $room.reason -ceq "Claude's turn ended without a confirmed result, so this review stopped and that reviewer was held. Nothing in this review will be sent again. Only cancel is available.") 'unknown result cannot resume or dispatch and says so plainly'
            $agent = Get-Claude
            Assert-Review ($agent.held -and !$agent.ready -and $null -eq $agent.release -and
                $agent.note -clike "$lostNote Poe has not confirmed yet that this reviewer's program has stopped. Close and reopen Poe to check again. *") 'a turn lost in this run is not offered for release before Poe is reopened'
            Stop-SessionFixture
            $client = Start-SessionFixture normal $root.CreateSubdirectory($mode).FullName
            $reopened = (Send-Request @{op='get';id=$room.id}).room
            Send-Request @{op='resume';id=$room.id;version=$reopened.version} -Refuse
            $agent = Get-Claude
            Assert-Review (!$reopened.messages.Count -and $agent.held -and $agent.release.op -ceq 'releaseUnknown') 'unknown remains quarantined after restart until the owner releases it'
        } else {
            Send-Request $request -Refuse
            Assert-Review (!(Send-Request @{op='status'}).history.Count) "$mode refusal records no room"
        }
        Stop-SessionFixture
    }
    # A failed turn stops the review, says who failed and why, and keeps the finished turns. It holds no reviewer, so once the
    # review is cancelled another one can start.
    foreach ($case in @(
        @{ Mode = 'failed'; Reason = "Codex's turn failed, so this review stopped. Its client gave an error, or no answer that Poe can keep. That can mean a usage limit, or an answer that is too long. Finished turns are saved. Only cancel is available." }
        @{ Mode = 'tool'; Reason = "Codex's turn failed, so this review stopped. It tried to use a tool, which a review does not allow. Finished turns are saved. Only cancel is available." }
        @{ Mode = 'unverified'; Reason = "Codex's turn failed, so this review stopped. Poe could not verify its client, its sign-in or its output. Finished turns are saved. Only cancel is available." }
        @{ Mode = 'timeout'; Reason = 'Codex did not finish in time, so this review stopped. Finished turns are saved. Only cancel is available.' }
    )) {
        $client = Start-SessionFixture $case.Mode $root.CreateSubdirectory($case.Mode).FullName
        $room = Send-Room step (Send-Room step (Send-Request @{op='start';digest=(Send-Request $request).preview.digest}).room)
        Assert-Review ($room.state -eq 'Paused' -and ($room.actions -join ',') -eq 'cancel' -and $room.messages.Count -eq 1 -and
            $room.reason -ceq $case.Reason -and !@((Send-Request @{op='status'}).agents | Where-Object held).Count) "a turn that ended $($case.Mode) stops the review and says who and why"
        foreach ($op in 'resume','step') { Send-Request @{op=$op;id=$room.id;version=$room.version} -Refuse }
        $null = Send-Room cancel $room
        $again = (Send-Request @{op='start';digest=(Send-Request $request).preview.digest}).room
        Assert-Review ($again.state -eq 'Running') "another review can start after a turn that ended $($case.Mode)"
        Stop-SessionFixture
    }
    # A failed sign-in stops the review and holds only that reviewer. After signing in and reopening Poe, the owner
    # confirms it and the reviewer can take a new review. Nothing sends the stopped turn again.
    $signin = $root.CreateSubdirectory('signin').FullName
    $client = Start-SessionFixture 'signedout' $signin
    $one = $request.Clone()
    $one.agents = @((Get-Claude).id)
    $room = Send-Room step (Send-Request @{op='start';digest=(Send-Request $one).preview.digest}).room
    $agent = Get-Claude
    Assert-Review ($room.state -eq 'Paused' -and ($room.actions -join ',') -eq 'cancel' -and
        $room.reason -ceq 'Claude needs a new sign-in, so this review stopped. Sign in outside Poe, then close and reopen Poe. Only cancel is available.' -and
        $agent.held -and !$agent.ready -and $null -eq $agent.release -and
        $agent.note -clike 'Held: a turn stopped because sign-in was needed. Sign in outside Poe, then reopen Poe. *') 'failed sign-in stops the review and asks for a new sign-in and a restart'
    Stop-SessionFixture
    $client = Start-SessionFixture 'expired' $signin
    $agent = Get-Claude
    Assert-Review ($agent.held -and $null -eq $agent.release -and
        $agent.note -clike "Held: *once this is resolved: The owner's provider authorization has expired or needs verification. *") 'a held reviewer that is not ready says what to resolve first'
    Stop-SessionFixture
    $client = Start-SessionFixture 'unended' $signin
    $agent = Get-Claude
    Assert-Review ($agent.held -and $null -eq $agent.release -and $agent.note -cnotlike '*sign*' -and
        $agent.note -clike "$lostNote Poe has not confirmed yet that this reviewer's program has stopped. Close and reopen Poe to check again. *") 'a launch whose program still runs keeps the reviewer held, and a sign-in cannot be confirmed'
    Stop-SessionFixture
    $client = Start-SessionFixture 'normal' $signin
    $agent = Wait-Release
    Assert-Review ($agent.held -and !$agent.ready -and ($agent.release.PSObject.Properties.Name -join ',') -ceq 'op,id,version' -and
        $agent.release.op -ceq 'confirmSignIn' -and $agent.release.id -eq $room.id -and
        $agent.note -ceq "Held: a turn stopped because sign-in was needed. Sign in outside Poe, then confirm it below. $nextNote") 'reopening offers the sign-in confirmation for that hold once the leftover program has ended'
    Send-Request $one -Refuse
    Invoke-Release $agent $signin
    $stopped = (Send-Request @{op='get';id=$room.id}).room
    Send-Request @{op='resume';id=$room.id;version=$stopped.version} -Refuse
    $null = Send-Room cancel $stopped
    Stop-SessionFixture
    $client = Start-SessionFixture 'normal' $signin
    $room = (Send-Request @{op='start';digest=(Send-Request $one).preview.digest}).room
    for ($i = 0; $i -lt 3 -and $room.state -eq 'Running'; $i++) { $room = Send-Room step $room }
    Assert-Review ($room.state -eq 'Completed' -and (Get-Launches $signin) -eq 2) 'the reviewer completes a new review after the confirmed sign-in'
    Stop-SessionFixture
    # A usage limit holds the reviewer until the owner says that it has reset. That needs no restart.
    $limit = $root.CreateSubdirectory('limit').FullName
    $client = Start-SessionFixture 'limited' $limit
    $room = Send-Room step (Send-Request @{op='start';digest=(Send-Request $one).preview.digest}).room
    $agent = Get-Claude
    $limitNote = "Held: a turn stopped at a usage limit. When your plan's page shows that the limit has reset, release it below. $nextNote"
    Assert-Review ($room.state -eq 'Paused' -and ($room.actions -join ',') -eq 'cancel' -and
        $room.reason -ceq 'Claude reached a usage limit, so this review stopped and that reviewer was held. Nothing in this review will be sent again. Only cancel is available.' -and
        $agent.held -and !$agent.ready -and $agent.release.op -ceq 'releaseUsage' -and $agent.release.id -eq $room.id -and
        $agent.note -ceq $limitNote) 'a usage limit stops the review and offers the release for that hold in the same run'
    Send-Request $one -Refuse
    Invoke-Release $agent $limit
    Send-Request @{op='resume';id=$room.id;version=$room.version} -Refuse
    $null = Send-Room cancel $room
    Stop-SessionFixture
    # A turn that met the limit too late left it in the seat's own record only, so that release names no review.
    $client = Start-SessionFixture 'limited-late' $limit
    $agent = Get-Claude
    Assert-Review ($agent.held -and !$agent.ready -and $agent.release.op -ceq 'releaseUsage' -and $agent.release.id -ceq [guid]::Empty.ToString() -and
        $agent.release.version -eq 0 -and $agent.note -ceq $limitNote) 'a limit that no review recorded is offered for release too'
    Invoke-Release $agent $limit
    $room = (Send-Request @{op='start';digest=(Send-Request $one).preview.digest}).room
    for ($i = 0; $i -lt 3 -and $room.state -eq 'Running'; $i++) { $room = Send-Room step $room }
    Assert-Review ($room.state -eq 'Completed' -and (Get-Launches $limit) -eq 2) 'the reviewer completes a new review after the released limit'
    Stop-SessionFixture
    # One reviewer: an assessment, then a check of its own findings. The second reviewer gets nothing.
    $alone = $root.CreateSubdirectory('single').FullName
    $client = Start-SessionFixture 'normal' $alone
    $claude = @((Send-Request @{op='status'}).agents | Where-Object provider -EQ 'Claude')[0].id
    $one = $request.Clone()
    foreach ($bad in @(), @($claude, [guid]::NewGuid()), @([guid]::NewGuid())) {
        $one.agents = $bad
        Send-Request $one -Refuse
    }
    $one.agents = @($claude)
    $preview = (Send-Request $one).preview
    Assert-Review (@($preview.recipients).Count -eq 1 -and $preview.recipients[0] -clike 'Claude*' -and $preview.turns -eq 2 -and
        $preview.maxAttempts -eq 5 -and $preview.sharing -clike '*no independent second opinion*' -and $preview.context -ceq $context) 'single review preview says there is no second opinion'
    $room = Send-Room pause (Send-Room step (Send-Request @{op='start';digest=$preview.digest}).room)
    $room = Send-Room resume (Send-Room steer $room 'Explain the precise boundary.')
    for ($i = 0; $i -lt 6 -and $room.state -eq 'Running'; $i++) { $room = Send-Room step $room }
    Assert-Review ($room.state -eq 'Completed' -and ($room.messages.kind -join ',') -eq 'Assessment,Follow-up,Final review' -and
        ($room.messages.author -join ',') -eq 'Claude,You,Claude' -and
        [IO.File]::ReadAllText((Join-Path $alone 'launches.txt')) -ceq "Claude InitialAssessment`nClaude Synthesis`n") 'one reviewer assesses, then gives a final review in two launches'
    Stop-SessionFixture
    # Window closed during a turn: the host finishes the turn headless, a relaunch is told it is busy, then reconnects.
    $closing = $root.CreateSubdirectory('closing').FullName
    $client = Start-SessionFixture 'gated' $closing
    $preview = (Send-Request $request).preview
    $room = (Send-Request @{op='start';digest=$preview.digest}).room
    $reply = Send-Step $room
    Wait-Launches $closing 1
    $client.StandardInput.Close()
    $busy = Start-SessionFixture 'normal' $closing
    try {
        Assert-Review ($busy.WaitForExit(10000) -and $busy.ExitCode -eq 5 -and !$busy.StandardOutput.ReadToEnd()) 'relaunch during a closed window''s turn is busy and reads nothing'
    } finally {
        if (!$busy.HasExited) { $busy.Kill($true) }
        $busy.Dispose()
    }
    # The window's own transport tells the busy exit apart from a broken host.
    foreach ($case in @(@{ Parent = $closing; Busy = $true }, @{ Parent = (Join-Path $closing 'missing'); Busy = $false })) {
        $roundtable.Process = Start-SessionFixture 'normal' $case.Parent
        $roundtable.Pending = [pscustomobject]@{
            Write = $roundtable.Process.StandardInput.WriteLineAsync('{"op":"status"}')
            Read = $roundtable.Process.StandardOutput.ReadLineAsync()
            Deadline = [Environment]::TickCount64 + 20000
        }
        $outcome = $null
        try {
            while ($null -eq $outcome) {
                $outcome = Receive-PoeRoundtableExchange
                Start-Sleep -Milliseconds 50
            }
        }
        catch { $outcome = 'failed' }
        finally {
            if (!$roundtable.Process.HasExited) { $roundtable.Process.Kill($true) }
            Reset-PoeRoundtableHost
        }
        Assert-Review ($outcome -ceq $(if ($case.Busy) { 'busy' } else { 'failed' })) "window transport reports $(if ($case.Busy) { 'a busy host for retry' } else { 'a broken host as a failure' })"
    }
    [IO.File]::WriteAllText((Join-Path $closing 'release'), '')
    Assert-Review ($reply.Wait(60000) -and (ConvertFrom-Json -InputObject $reply.Result).room.messages.Count -eq 1 -and
        $client.WaitForExit(30000) -and $client.ExitCode -eq 0) 'the closed window''s turn settles once and its host exits'
    $client.Dispose()
    $client = Start-SessionFixture 'normal' $closing
    $reopened = (Send-Request @{op='get';id=$room.id}).room
    Assert-Review ($reopened.state -eq 'Paused' -and (Assert-Plain $reopened) -and
        $reopened.reason -ceq 'Paused when Poe closed. Finished turns are saved. Resume to continue, add a follow-up, or cancel.' -and
        ($reopened.actions -join ',') -eq 'resume,steer,cancel' -and $reopened.messages.Count -eq 1 -and
        (Get-Launches $closing) -eq 1) 'retry after the host exits reopens the paused review without replay'
    $room = Send-Room step (Send-Room resume $reopened)
    Assert-Review ($room.messages.Count -eq 2 -and $room.messages[1].author -eq 'Codex' -and
        (Get-Launches $closing) -eq 2) 'resume sends only the next turn'
    # Graceful close: the window waits for the answer, then ends stdin. The host exits and a relaunch connects at once.
    Stop-SessionFixture
    $client = Start-SessionFixture 'normal' $closing
    $reopened = (Send-Request @{op='get';id=$room.id}).room
    Assert-Review ($reopened.state -eq 'Paused' -and $reopened.messages.Count -eq 2 -and
        (Get-Launches $closing) -eq 2) 'graceful close pauses between turns and reopens at once'
    $null = Send-Room cancel $reopened
    Stop-SessionFixture

    # Forced termination during a turn: the claim is Unknown, the reviewer is held until the owner releases it and nothing is sent again.
    $killed = $root.CreateSubdirectory('killed').FullName
    $client = Start-SessionFixture 'gated' $killed
    $preview = (Send-Request $request).preview
    $room = (Send-Request @{op='start';digest=$preview.digest}).room
    $null = Send-Step $room
    Wait-Launches $killed 1
    $client.Kill($true)
    if (!$client.WaitForExit(10000)) { throw 'The fixture host did not stop.' }
    $client.Dispose()
    $client = Start-SessionFixture 'normal' $killed
    $reopened = (Send-Request @{op='get';id=$room.id}).room
    Assert-Review ($reopened.state -eq 'Paused' -and ($reopened.actions -join ',') -eq 'cancel' -and !$reopened.messages.Count -and
        (Assert-Plain $reopened) -and
        $reopened.reason -ceq "Claude's turn ended without a confirmed result, so this review stopped and that reviewer was held. Nothing in this review will be sent again. Only cancel is available.") 'forced termination leaves the review held and cancel-only'
    # The stand-in was ended with its host, and its launch had recorded it.
    $held = Wait-Release
    $free = @((Send-Request @{op='status'}).agents | Where-Object provider -EQ 'Codex')
    Assert-Review (!$held.ready -and $held.held -and $held.release.op -ceq 'releaseUnknown' -and $held.release.id -eq $room.id -and
        $held.note -ceq "$lostNote Poe has checked that this reviewer's program is no longer running. You can release it below. $nextNote" -and
        $free.Count -eq 1 -and $free[0].ready -and !$free[0].held -and !$free[0].note) 'held reviewer is listed with a plain explanation, the next safe step and its release'
    foreach ($op in 'resume','step','steer') {
        $cmd = @{op=$op;id=$room.id;version=$reopened.version}
        if ($op -eq 'steer') { $cmd.text = 'Try the turn again.' }
        Send-Request $cmd -Refuse
    }
    Send-Request $request -Refuse
    $one = $request.Clone()
    $one.agents = @($held.id)
    Send-Request $one -Refuse
    $one.agents = @($free[0].id)
    Send-Request @{op='start';digest=(Send-Request $one).preview.digest} -Refuse
    $cancelled = Send-Room cancel $reopened
    Stop-SessionFixture
    $client = Start-SessionFixture 'normal' $killed
    $after = (Send-Request @{op='get';id=$room.id}).room
    Send-Request $request -Refuse
    Assert-Review ($cancelled.state -eq 'Cancelled' -and $after.state -eq 'Cancelled' -and !$after.messages.Count -and
        (Get-Launches $killed) -eq 1) 'restart after forced termination replays nothing and keeps the hold'
    $room = Send-Room step (Send-Request @{op='start';digest=(Send-Request $one).preview.digest}).room
    Assert-Review ($room.messages.Count -eq 1 -and $room.messages[0].author -eq 'Codex' -and (Get-Launches $killed) -eq 2) 'the other reviewer can still work alone once the held review is cancelled'
    $null = Send-Room cancel $room
    Invoke-Release (Get-Claude) $killed
    $room = (Send-Request @{op='start';digest=(Send-Request $request).preview.digest}).room
    for ($i = 0; $i -lt 6 -and $room.state -eq 'Running'; $i++) { $room = Send-Room step $room }
    $lost = (Send-Request @{op='get';id=$after.id}).room
    Assert-Review ($room.state -eq 'Completed' -and $room.messages.Count -eq 5 -and (Get-Launches $killed) -eq 7 -and
        $lost.state -eq 'Cancelled' -and !$lost.messages.Count) 'after the release both reviewers complete a new review, and the lost turn is never sent again'
    Stop-SessionFixture
    Assert-Review ((Get-FileHash -LiteralPath $index).Hash -ceq $before -and
        (Get-FileHash -LiteralPath $file).Hash -ceq $worktree) 'review kept index and worktree unchanged'
} finally {
    try { Stop-SessionFixture }
    finally { Remove-Item -LiteralPath $root.FullName -Recurse -Force }
}
