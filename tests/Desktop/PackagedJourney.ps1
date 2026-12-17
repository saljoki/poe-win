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
function Send-Room([string]$Operation, $Room, [string]$Text) {
    $cmd = @{op=$Operation;id=$Room.id;version=$Room.version}
    if ($Text) { $cmd.text = $Text }
    (Send-Request $cmd).room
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
        $other.StandardInput.Close()
        Assert-Review ($other.WaitForExit(10000) -and $other.ExitCode -ne 0) 'duplicate host cannot acquire the active room store'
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
    foreach ($mode in 'auth','quota','unknown') {
        $client = Start-SessionFixture $mode $root.CreateSubdirectory($mode).FullName
        if ($mode -eq 'unknown') {
            $preview = (Send-Request $request).preview
            $room = Send-Room step (Send-Request @{op='start';digest=$preview.digest}).room
            Assert-Review ($room.state -eq 'Paused' -and ($room.actions -join ',') -eq 'cancel') 'unknown result cannot resume or dispatch'
            Stop-SessionFixture
            $client = Start-SessionFixture normal $root.CreateSubdirectory($mode).FullName
            $reopened = (Send-Request @{op='get';id=$room.id}).room
            Send-Request @{op='resume';id=$room.id;version=$reopened.version} -Refuse
            Assert-Review (!$reopened.messages.Count) 'unknown remains quarantined after restart'
        } else {
            Send-Request $request -Refuse
            Assert-Review (!(Send-Request @{op='status'}).history.Count) "$mode refusal records no room"
        }
        Stop-SessionFixture
    }
    Assert-Review ((Get-FileHash -LiteralPath $index).Hash -ceq $before -and
        (Get-FileHash -LiteralPath $file).Hash -ceq $worktree) 'review kept index and worktree unchanged'
} finally {
    try { Stop-SessionFixture }
    finally { Remove-Item -LiteralPath $root.FullName -Recurse -Force }
}
