# Portable checks for the pure rules of tests/Poe.Collaboration.Integration.Tests/LivePilotDrill.ps1
# (Revision 3, PR 3b-2 Part B). Synthetic captures, SIDs and times only; nothing on the machine is read or
# changed. Runs on Linux with pwsh, and on Windows.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot '../install/RoomSeats.ps1')
$drillFolder = Join-Path $PSScriptRoot 'Poe.Collaboration.Integration.Tests'
. (Join-Path $drillFolder 'LivePilotDrill.Rules.ps1')
function Check([bool]$Value,[string]$Name) { if (-not $Value) { throw "FAIL $Name" }; Write-Output "PASS $Name" }
$pinned = $script:PoePinnedBuilds
$claudeExe = $pinned['claude'].Sha256; $codexExe = $pinned['codex'].Sha256
$hostSid = 'S-1-5-21-1111-2222-3333-1050'; $claudeSid = 'S-1-5-21-1111-2222-3333-1101'; $codexSid = 'S-1-5-21-1111-2222-3333-1102'
$t0 = [DateTime]::SpecifyKind([DateTime]'2026-12-04T10:00:00',[DateTimeKind]::Utc)
function Stamp([DateTime]$Time) { $Time.ToString('yyyy-MM-ddTHH:mm:ss.fffZ',[Globalization.CultureInfo]::InvariantCulture) }
function B64([string]$Text) { [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($Text)) }

# --- Fixture captures (schema version 1) -------------------------------------------------------------
function New-Capture([string]$Family,[int]$StartSecond,[hashtable]$Override=@{}) {
    $claude = $Family -ceq 'claude'
    $capture = [ordered]@{SchemaVersion=1;Family=$Family;StartUtc=(Stamp $t0.AddSeconds($StartSecond));EndUtc=(Stamp $t0.AddSeconds($StartSecond + 5))
        Executable="C:\Program Files\PoeClients\$Family.exe";ExecutableSha256=$(if ($claude) { $claudeExe } else { $codexExe });Script=$null;ScriptSha256=$null
        RecognisedBuild=$(if ($claude) { '@anthropic-ai/claude-code-win32-x64@2.1.335' } else { '@openai/codex@0.173.0-win32-x64' })
        Arguments=@('-p');EnvironmentNames=@('TEMP','TMP');ClientCreated=$true;StoppedAt=$null;StopReason=$null;PolicySource=$null;PolicyState=$null;BusyImages=@()
        ExitCode=0;StdoutBase64=(B64 '{"type":"result"}');StdoutLength=17;StdoutOverLimit=$false;StdoutScreened=$false
        StderrHeadBase64=(B64 'diagnostic line');StderrLength=15;StderrScreened=$false;Status='success';Diagnostic=$null;ReaderStatus='success';ReaderDiagnostic=$null
        InputTokens=120;OutputTokens=40
        CensusEvents=$(if ($claude) { [ordered]@{'assistant'=1;'result/success'=1;'system/init'=1} } else { [ordered]@{'item.completed'=1;'turn.completed'=1} })
        CensusItems=$(if ($claude) { [ordered]@{'text'=1} } else { [ordered]@{'agent_message'=1} });CensusToolCalls=0;CensusLines=3;CensusMalformedLines=0
        ClaudeVersion=$(if ($claude) { '2.1.335' } else { $null });ClaudeTools=$(if ($claude) { @() } else { $null });ClaudeMcpServers=$(if ($claude) { @() } else { $null })
        ClaudeKeySource=$(if ($claude) { 'none' } else { $null });ProcessesStarted=2;PeakJobBytes=9437184;LimitProcesses=16;LimitProcessBytes=1073741824;LimitJobBytes=2147483648}
    foreach ($key in $Override.Keys) { $capture[$key] = $Override[$key] }
    # Through JSON and back, as the drill reads a capture file.
    return (ConvertTo-Json -InputObject $capture -Depth 5 -Compress | ConvertFrom-Json)
}
function Capture-Entry($Data,[string]$Name) {
    [pscustomobject]@{Family=$Data.Family;Name=$Name;Data=$Data;Error=$null;StartUtc=(ConvertTo-DrillInstant $Data.StartUtc);EndUtc=(ConvertTo-DrillInstant $Data.EndUtc)}
}
function Turn([int]$Number,[int]$Room,[string]$Family,[int]$Claimed,[int]$Completed,[string]$Status='success',[string]$Diagnostic=$null) {
    [pscustomobject]@{Number=$Number;Room=$Room;Family=$Family;Round=1;Status=$Status;Diagnostic=$Diagnostic;InputTokens=$(if ($Status -eq 'success') { 120 } else { $null })
        OutputTokens=$(if ($Status -eq 'success') { 40 } else { $null });ClaimedUtc=$t0.AddSeconds($Claimed);CompletedUtc=$t0.AddSeconds($Completed)}
}
function Profile-Files([hashtable]$Files) { [pscustomobject]@{Files=$Files;Unreadable=@();Truncated=$false} }
function New-Run($Rooms,$Captures,[bool]$StandIn=$false,[string[]]$Cleanup=@(),[string]$Error=$null,$Seats=$null) {
    if ($null -eq $Seats) {
        $Seats = @([pscustomobject]@{Family='claude';AccountSid=$claudeSid;AgentId='11111111-1111-1111-1111-111111111111';Executable='C:\Program Files\PoeClients\claude.exe';ExecutableSha256=$claudeExe;RecognisedBuild='@anthropic-ai/claude-code-win32-x64@2.1.335'},
            [pscustomobject]@{Family='codex';AccountSid=$codexSid;AgentId='22222222-2222-2222-2222-222222222222';Executable='C:\Program Files\PoeClients\codex.exe';ExecutableSha256=$codexExe;RecognisedBuild='@openai/codex@0.173.0-win32-x64'})
    }
    [pscustomobject]@{StandIn=$StandIn;StartedUtc='2026-12-04T09:59:00Z';EndedUtc='2026-12-04T10:05:00Z';Os='Microsoft Windows 11 Pro 10.0.26100.2605 (24H2)'
        PowerShell='5.1.26100.2161 Desktop';InstalledVersion=('ab' * 32);Seats=$Seats;Rooms=$Rooms;Captures=$Captures;Cleanup=$Cleanup;Error=$Error;ErrorStep=$(if ($Error) { 'room 1' } else { $null })
        ProfilesBefore=@{claude=(Profile-Files @{'NTUSER.DAT'='10|1';'AppData\Local\a.txt'='3|1'});codex=(Profile-Files @{})}
        ProfilesAfter=@{claude=(Profile-Files @{'NTUSER.DAT'='12|2';'AppData\Local\a.txt'='3|1';'.claude\x.json'='5|3'});codex=(Profile-Files @{})}
        Evidence='C:\Users\owner\AppData\Local\PoeRooms\evidence\drill-20261204T095900Z'}
}
function Room([int]$Number,[string]$State,[string]$Reason,$Turns,[bool]$Cancelled=$false) {
    [pscustomobject]@{Number=$Number;RoomId=[guid]::NewGuid().ToString();FirstFamily='claude';FinalState=$State;Reason=$Reason;CancelledByDrill=$Cancelled;Turns=@($Turns)}
}
function Summarise($Run) { $summary = New-DrillSummary $Run $pinned; [pscustomobject]@{Summary=$summary;Text=@(Format-DrillSummaryText $summary)} }
function Check-Shape($Result,[string]$Name) {
    $lines = @($Result.Text)
    $bad = @($lines | Where-Object { $_.Length -gt 100 -or $_ -cmatch '[\x00-\x08\x0A-\x1F\x7F]' })
    Check ($lines.Count -le 60 -and $lines.Count -ge 5 -and -not $bad.Count -and $lines[0] -clike 'VERDICT: *') "$Name`: summary.txt has at most 60 printable lines of at most 100 characters and starts with the verdict"
    $json = ConvertTo-Json -InputObject $Result.Summary -Depth 8
    $back = $json | ConvertFrom-Json
    foreach ($member in @('Verdict','ExitCode','Problems','StandIn','Notes','OsBuild','InstalledVersion','Seats','Rooms','Profiles','Cleanup','Evidence')) {
        if (-not $back.PSObject.Properties[$member]) { throw "FAIL $Name`: summary.json lacks $member" }
    }
    Write-Output "PASS $Name`: summary.json round-trips with every top-level member"
}
function Show([string[]]$Lines) { foreach ($line in $Lines) { Write-Output "    | $line" } }

# 1. A clean success for each family.
$clean = New-Run @(Room 1 'completed' 'turnPlanFinished' @((Turn 1 1 'claude' 0 10),(Turn 2 1 'codex' 11 20))) @((Capture-Entry (New-Capture 'claude' 1) 'c1'),(Capture-Entry (New-Capture 'codex' 12) 'x1'))
$result = Summarise $clean
Check ($result.Summary.Verdict -ceq 'PASS' -and $result.Summary.ExitCode -eq 0 -and -not @($result.Summary.Problems).Count) 'a clean success for each family passes with exit 0'
Check-Shape $result 'clean success'
$seatLines = @($result.Text | Where-Object { $_ -clike 'Seat *' })
Check ($seatLines.Count -eq 2 -and $seatLines[0].Contains('S-1-5-21-...-1101') -and $seatLines[0].Contains('4aae08c2...cd49') -and -not ($result.Text -join "`n").Contains($claudeExe)) 'summary.txt shortens SIDs and hashes'
$json = ConvertTo-Json -InputObject $result.Summary -Depth 8
Check ($json.Contains($claudeExe) -and $json.Contains($claudeSid)) 'summary.json keeps full SIDs and hashes'
$turnJson = $result.Summary.Rooms[0].Turns[0]
foreach ($member in @('Status','Diagnostic','InputTokens','OutputTokens','ProcessesStarted','PeakJobBytes','LimitProcesses','LimitJobBytes','Census','StderrHead')) {
    if (-not $turnJson.Contains($member)) { throw "FAIL summary.json turn lacks $member" }
}
Write-Output 'PASS summary.json turns carry status, diagnostic, usage, processes, peak memory with limits, census and the standard error head'
Check ($null -eq $turnJson.StderrHead) 'standard error is not kept in the summary for a successful turn'
Check (($result.Text -join "`n").Contains('Profile claude: 1 new, 1 changed, 0 removed: .claude\x.json, NTUSER.DAT')) 'summary.txt names files that appeared or changed in the seat profile'
Check (($result.Text -join "`n").Contains((Get-DrillNotice))) 'summary.txt says the raw captures must be read before sharing'
Check (@($result.Text | Where-Object { $_ -clike ' T1 claude r1: success/-, in 120 out 40, procs 2/16, peak 9.0/2048.0 MB, exit 0 (0x00000000)' }).Count -eq 1) 'summary.txt gives usage, processes and peak memory against the limits'
Check (@($result.Text | Where-Object { $_ -clike '    init: version 2.1.335, key source none, MCP none, tools none' }).Count -eq 1) 'summary.txt gives the Claude init census'
$codexLine = @($result.Text | Where-Object { $_ -clike ' T2 codex*' })
$index = [array]::IndexOf($result.Text,$codexLine[0])
Check ($result.Text[$index + 2] -ceq (Get-DrillCodexNote) -and $result.Text[$index + 1].Contains('tool calls 0') -and $result.Summary.Rooms[0].Turns[1].CodexNote.Contains('does not show that none was attempted')) 'beside every Codex result the summary says a census without tool calls does not show none was attempted'
Check (@($result.Text | Where-Object { $_ -ceq '    event types skipped as unknown: none' }).Count -eq 1) 'for Claude the summary lists event types skipped as unknown'
Check (@($result.Text | Where-Object { $_ -ceq '    system notices skipped: none' }).Count -eq 1 -and $result.Text[$index + 3] -ceq '    error items (client warnings) skipped: none') 'the summary lists the Claude system notices and the Codex error items the readers skipped'
Check ((@(Get-DrillClaudeSkippedSystem ([ordered]@{'system/init'=1;'system/thinking_tokens'=7;'assistant'=1;'system/api_retry'=2;'system/hook_started'=1})) -join ', ') -ceq 'thinking_tokens 7, api_retry 2') 'Claude system subtypes the reader skipped are listed with their counts, and no others'
Check ((Get-DrillCodexWarningLine ([ordered]@{'agent_message'=1;'error'=3})) -ceq '    error items (client warnings) skipped: 3') 'Codex error items are counted in the summary'
Check ((@(Get-DrillClaudeUnknownEvents ([ordered]@{'system/init'=1;'stream_event'=4;'assistant'=1;'rate_limit_event'=1})) -join ', ') -ceq 'stream_event 4, rate_limit_event 1') 'event types the Claude reader does not know are listed with their counts'
Write-Output '  sample summary.txt (clean success):'; Show $result.Text

# 2. A tool call (decisions 6b and 22).
$tool = New-Capture 'codex' 12 @{Status='failed';Diagnostic='provider.tool_call';ReaderStatus='failed';ReaderDiagnostic='provider.tool_call';CensusToolCalls=1;CensusItems=[ordered]@{'command_execution'=1};InputTokens=$null;OutputTokens=$null}
$result = Summarise (New-Run @(Room 1 'paused' 'turnFailed' @((Turn 1 1 'claude' 0 10),(Turn 2 1 'codex' 11 20 'failed' 'provider.tool_call'))) @((Capture-Entry (New-Capture 'claude' 1) 'c1'),(Capture-Entry $tool 'x1')))
Check ($result.Summary.Verdict -ceq 'FAIL' -and $result.Summary.ExitCode -eq 1 -and $result.Text[1] -clike 'First problem: codex turn T2 (room 1, round 1): failed / provider.tool_call*') 'a tool call fails the drill and leads the summary'
Check (($result.Text -join ' ').Contains('1 tool call(s) in its transcript')) 'the tool call count is shown'
Check-Shape $result 'tool call'
# A tool call in a census whose turn somehow succeeded still fails (decision 6b).
$sneaky = New-Capture 'codex' 12 @{CensusToolCalls=2}
$result = Summarise (New-Run @(Room 1 'completed' 'turnPlanFinished' @((Turn 1 1 'claude' 0 10),(Turn 2 1 'codex' 11 20))) @((Capture-Entry (New-Capture 'claude' 1) 'c1'),(Capture-Entry $sneaky 'x1')))
Check ($result.Summary.Verdict -ceq 'FAIL' -and $result.Summary.Problems[0] -clike '*2 tool call(s) (decision 6b)*') 'a tool call in a successful turn''s census fails the drill'

# 3. An unverified Claude init.
$unverified = New-Capture 'claude' 1 @{Status='failed';Diagnostic='provider.client_unverified';ReaderStatus='failed';ReaderDiagnostic='provider.client_unverified';ClaudeKeySource='ANTHROPIC_API_KEY';ClaudeTools=@('Bash');InputTokens=$null;OutputTokens=$null}
$result = Summarise (New-Run @(Room 1 'paused' 'turnFailed' @(Turn 1 1 'claude' 0 10 'failed' 'provider.client_unverified')) @(Capture-Entry $unverified 'c1'))
Check ($result.Summary.Verdict -ceq 'FAIL' -and $result.Text[1].Contains('provider.client_unverified') -and ($result.Text -join "`n").Contains('key source ANTHROPIC_API_KEY, MCP none, tools Bash')) 'an unverified Claude init fails and shows the init census'
foreach ($case in @(@('version',@{ClaudeVersion='2.1.336'}),@('key source',@{ClaudeKeySource='apiKeyHelper'}),@('MCP server',@{ClaudeMcpServers=@('x')}),
    @('tool',@{ClaudeTools=@('Read')}),@('missing init',@{CensusEvents=[ordered]@{'assistant'=1;'result/success'=1}}))) {
    $data = New-Capture 'claude' 1 $case[1]
    $check = Test-DrillClaudeInit $data '2.1.335'
    Check ($null -ne $check) "decision 23: a successful Claude turn with an unexpected $($case[0]) in its init census fails the drill"
}
Check ($null -eq (Test-DrillClaudeInit (New-Capture 'claude' 1 @{ClaudeTools=@('EndConversation')}) '2.1.335')) 'decision 23: EndConversation alone is accepted'
$apiKey = New-Capture 'claude' 1 @{ClaudeKeySource='ANTHROPIC_API_KEY'}
$result = Summarise (New-Run @(Room 1 'completed' 'turnPlanFinished' @((Turn 1 1 'claude' 0 10),(Turn 2 1 'codex' 11 20))) @((Capture-Entry $apiKey 'c1'),(Capture-Entry (New-Capture 'codex' 12) 'x1')))
Check ($result.Summary.Verdict -ceq 'FAIL' -and $result.Summary.Problems[0] -clike "*Claude's init event did not check out*key source ANTHROPIC_API_KEY*") 'decision 23: a successful Claude turn whose init event fails the check fails the drill'
# The seat that got no turn because the room paused first.
Check ((Get-DrillSecondRoomFamily @('claude','codex') (Room 1 'paused' 'turnFailed' @(Turn 1 1 'claude' 0 10 'failed' 'provider.failure'))) -ceq 'codex') 'step 4: a seat with no turn in a paused room gets a second room'
Check ($null -eq (Get-DrillSecondRoomFamily @('claude','codex') (Room 1 'paused' 'turnFailed' @((Turn 1 1 'claude' 0 10),(Turn 2 1 'codex' 11 20 'failed' 'x'))))) 'step 4: no second room when every seat had a turn'
Check ($null -eq (Get-DrillSecondRoomFamily @('claude','codex') (Room 1 'completed' 'turnPlanFinished' @()))) 'step 4: no second room unless the room paused'
Check ($null -eq (Get-DrillSecondRoomFamily @('claude') (Room 1 'paused' 'turnFailed' @()))) 'step 4: no second room with one seat'
Check ((Get-DrillSecondRoomFamily @('claude','codex') (Room 1 'paused' 'denied' @())) -ceq 'claude') 'step 4: the first seat without a turn goes first'

# 4. Refusals before the client was created: seat busy and managed policy.
$busy = New-Capture 'codex' 12 @{ClientCreated=$false;StoppedAt='seat_busy';StopReason='PING.EXE, conhost.exe';BusyImages=@('PING.EXE','conhost.exe');ExitCode=$null;StdoutBase64=$null;StdoutLength=0;StderrHeadBase64=$null;StderrLength=0;Status='denied';Diagnostic='runtime.seat_busy';ReaderStatus=$null;ReaderDiagnostic=$null;CensusEvents=[ordered]@{};CensusItems=[ordered]@{};CensusLines=0;ProcessesStarted=$null;PeakJobBytes=$null}
$result = Summarise (New-Run @(Room 1 'paused' 'denied' @((Turn 1 1 'claude' 0 10),(Turn 2 1 'codex' 11 20 'denied' 'runtime.seat_busy'))) @((Capture-Entry (New-Capture 'claude' 1) 'c1'),(Capture-Entry $busy 'x1')))
Check ($result.Text[1].Contains('denied / runtime.seat_busy') -and ($result.Text[2..3] -join ' ') -ceq 'No client was started (seat job denied/runtime.seat_busy): it stopped at seat_busy, other processes in the seat: PING.EXE, conhost.exe.') 'a seat-busy refusal names where it stopped and the other processes'
Check-Shape $result 'seat busy'
$policy = New-Capture 'claude' 1 @{ClientCreated=$false;StoppedAt='managed_policy';StopReason='claude.managed_settings_directory Present';PolicySource='claude.managed_settings_directory';PolicyState='Present';ExitCode=$null;StdoutBase64=$null;StderrHeadBase64=$null;Status='denied';Diagnostic='runtime.client_policy_unverified';ReaderStatus=$null;CensusEvents=[ordered]@{};ProcessesStarted=$null;PeakJobBytes=$null}
$result = Summarise (New-Run @(Room 1 'paused' 'denied' @(Turn 1 1 'claude' 0 10 'denied' 'runtime.client_policy_unverified')) @(Capture-Entry $policy 'c1'))
Check (($result.Text[2..3] -join ' ') -ceq 'No client was started (seat job denied/runtime.client_policy_unverified): it stopped at managed_policy, managed policy claude.managed_settings_directory (Present).') 'a managed-policy refusal names the source and its state'
Check (@($result.Summary.Problems) -contains 'The codex seat got no turn.') 'a seat with no turn is a problem'
$worker = New-Capture 'claude' 1 @{ClientCreated=$false;StoppedAt='worker.record';StopReason='UnauthorizedAccessException: The enrolment record is not protected.';Executable=$null;ExecutableSha256=$null;RecognisedBuild=$null;Arguments=@();ExitCode=$null;StdoutBase64=$null;StderrHeadBase64=$null;Status=$null;Diagnostic=$null;ReaderStatus=$null;CensusEvents=[ordered]@{};ProcessesStarted=$null;PeakJobBytes=$null;LimitProcesses=$null;LimitJobBytes=$null}
$result = Summarise (New-Run @(Room 1 'paused' 'denied' @(Turn 1 1 'claude' 0 70 'denied' 'runtime.attestation_failed')) @(Capture-Entry $worker 'c1'))
Check (($result.Text[2..3] -join ' ') -clike 'No client was started: it stopped at worker.record: UnauthorizedAccessException: The enrolment record is not protected.') 'a worker refusal before it connects shows its own reason behind runtime.attestation_failed'

# 5. A non-zero exit with standard error.
$stderrText = "Error: something the client said`r`nsecond line`twith a tab`n" + ('x' * 250) + "`n" + ((1..60 | ForEach-Object { "line $_" }) -join "`n")
$exit = New-Capture 'claude' 1 @{ExitCode=1;StderrHeadBase64=(B64 $stderrText);StderrLength=9000;Status='failed';Diagnostic='provider.failure';ReaderStatus='failed';ReaderDiagnostic='provider.failure';InputTokens=$null;OutputTokens=$null}
$result = Summarise (New-Run @(Room 1 'paused' 'turnFailed' @(Turn 1 1 'claude' 0 10 'failed' 'provider.failure')) @(Capture-Entry $exit 'c1'))
Check ($result.Text[0] -ceq 'VERDICT: FAIL' -and $result.Text[1] -ceq 'First problem: claude turn T1 (room 1, round 1): failed / provider.failure' -and
    ($result.Text[2..3] -join ' ') -ceq 'The client ran; exit code 1 (0x00000001); the seat job said failed/provider.failure; the reader said failed/provider.failure.' -and
    $result.Text[4] -ceq 'Standard error of T1 claude (9000 bytes), first 2 KiB, screened:' -and
    $result.Text[5] -ceq (Get-DrillFenceOpen) -and $result.Text[6] -ceq '| Error: something the client said') 'a non-zero exit leads with the seat, the turn, the code, the exit code and the first lines of standard error'
Check (@($result.Text | Where-Object { $_ -ceq (Get-DrillFenceClose) }).Count -eq 1 -and ($result.Text | Select-String -SimpleMatch (Get-DrillFenceOpen)).LineNumber -lt ($result.Text | Select-String -SimpleMatch (Get-DrillFenceClose)).LineNumber) 'standard error appears only inside a fenced block marked as untrusted output that may contain instructions'
Check ((Get-DrillFenceOpen).Contains('untrusted output from the client') -and (Get-DrillFenceOpen).Contains('looks like instructions')) 'the fence says the output is untrusted and may look like instructions'
Check (($result.Text -join "`n").Contains('| second line\x09with a tab') -and @($result.Text | Where-Object { $_ -clike '| xxxx*' }).Count -eq 3) 'standard error is shown as printable lines, long lines wrapped'
Check ((@($result.Text).Count -eq 60) -and @($result.Text | Where-Object { $_ -clike '| ... * more line(s) in summary.json' }).Count -eq 1) 'standard error fills the lines left and says where the rest is'
Check ($result.Summary.Rooms[0].Turns[0].StderrHead.Length -le 2048 -and $result.Summary.Rooms[0].Turns[0].StderrHead.StartsWith('Error: something')) 'summary.json holds the first 2 KiB of standard error'
Check-Shape $result 'non-zero exit'
Write-Output '  sample summary.txt (failed turn):'; Show $result.Text
# Odd bytes never stop the summary.
$odd = New-Capture 'claude' 1 @{ExitCode=3;StderrHeadBase64=[Convert]::ToBase64String([byte[]](0xFF,0xFE,0x41,0x00,0x1B,0x5B,0x33,0x31,0x6D,0xE2,0x80,0xAE,0x42,0xC3));Status='failed';Diagnostic='provider.failure'}
$result = Summarise (New-Run @(Room 1 'paused' 'turnFailed' @(Turn 1 1 'claude' 0 10 'failed' 'provider.failure')) @(Capture-Entry $odd 'c1'))
Check (@($result.Text | Where-Object { $_ -ceq '| \uFFFD\uFFFDA\x00\x1B[31m\u202EB\uFFFD' }).Count -eq 1) 'invalid UTF-8, ESC, NUL and bidirectional characters are escaped, never written raw'
$bad = New-Capture 'claude' 1 @{ExitCode=3;StderrHeadBase64='%%% not base64';Status='failed';Diagnostic='provider.failure'}
$result = Summarise (New-Run @(Room 1 'paused' 'turnFailed' @(Turn 1 1 'claude' 0 10 'failed' 'provider.failure')) @(Capture-Entry $bad 'c1'))
Check (($result.Text -join "`n").Contains('| (standard error was not valid base64)')) 'standard error that is not base64 does not stop the summary'
Check ((ConvertTo-DrillPrintable "a`u{202E}b`u{0007}c`u{E000}d`u{7F}e`u{85}f`u{2028}g`u{2066}h`u{1B}") -ceq 'a\u202Eb\x07c\uE000d\x7Fe\x85f\u2028g\u2066h\x1B') 'C0 and C1 controls, DEL, ESC, bidirectional controls and U+2028 are escaped'
foreach ($case in @(@('a JSON Web Token','token eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.c2lnbmF0dXJl'),@('a Bearer token','Authorization: Bearer abcdefghijklmnopqrstuvwxyz0123'),
    @('access_token','{"access_token": "abc"}'),@('refresh_token','refresh_token=xyz'),@('id_token','id_token: "q"'),@('api_key','api_key = k1'),
    @('secret','client secret: s3'),@('password','PASSWORD=hunter2'),@('cookie','Cookie: session=1'),@('set-cookie','set-cookie: a=b'),
    @('an OpenAI key','sk-abcdefghijklmnopqrstuvwxyz'),@('a GitHub token','ghp_abcdefghijklmnopqrstuvwxyz'),@('a private key','-----BEGIN RSA PRIVATE KEY-----'),@('a Google key',('AIza' + ('a' * 35))))) {
    Check ((Protect-DrillText ("line one`n" + $case[1])) -ceq (Get-DrillWithheld)) "the drill's screen withholds the whole text for $($case[0])"
}
Check ((Protect-DrillText 'mail owner.name+x@example.co.uk now') -ceq 'mail <email> now' -and (Protect-DrillText "no secrets here`nsecond") -ceq "no secrets here`nsecond") 'e-mail addresses become <email>; clean text passes with its newlines'
Check ((ConvertTo-DrillIdentifier "tool`u{1B}[31m") -ceq 'tool?x1B?31m' -and (ConvertTo-DrillIdentifier ('x' * 80)).Length -eq 60 -and (ConvertTo-DrillIdentifier 'password=1') -ceq (Get-DrillWithheld)) 'names the client reported are screened, reduced to identifier characters and capped'
$secret = New-Capture 'claude' 1 @{ExitCode=1;StderrHeadBase64=(B64 "debug: Bearer abcdefghijklmnopqrstuvwxyz0123`nmail me at a@b.example");Status='failed';Diagnostic='provider.failure';StopReason='x'}
$result = Summarise (New-Run @(Room 1 'paused' 'turnFailed' @(Turn 1 1 'claude' 0 10 'failed' 'provider.failure')) @(Capture-Entry $secret 'c1'))
$all = ($result.Text -join "`n") + (ConvertTo-Json -InputObject $result.Summary -Depth 8)
Check (-not $all.Contains('abcdefghijklmnopqrstuvwxyz0123') -and -not $all.Contains('a@b.example') -and $result.Text -contains ('| ' + (Get-DrillWithheld))) 'standard error matching the drill''s screen reaches neither summary.txt nor summary.json'
$mail = New-Capture 'claude' 1 @{ExitCode=1;StderrHeadBase64=(B64 'contact a@b.example');Status='failed';Diagnostic='provider.failure'}
$result = Summarise (New-Run @(Room 1 'paused' 'turnFailed' @(Turn 1 1 'claude' 0 10 'failed' 'provider.failure')) @(Capture-Entry $mail 'c1'))
Check ($result.Text -contains '| contact <email>' -and $result.Summary.Rooms[0].Turns[0].StderrHead -ceq 'contact <email>') 'e-mail addresses in standard error are replaced in both summaries'

Check ((Format-DrillExitCode -1073741819) -ceq '-1073741819 (0xC0000005)' -and (Format-DrillExitCode 0) -ceq '0 (0x00000000)' -and (Format-DrillExitCode $null) -ceq 'none') 'exit codes show as the signed number and in hexadecimal; a crash is negative'
$deadline = New-Capture 'claude' 1 @{ExitCode=$null;StdoutBase64='';StderrHeadBase64='';StdoutLength=0;StderrLength=0;Status='cancelled';Diagnostic='runtime.cancelled';ReaderStatus=$null;ReaderDiagnostic=$null}
$result = Summarise (New-Run @(Room 1 'paused' 'timedOut' @(Turn 1 1 'claude' 0 300 'timedOut' 'runtime.deadline')) @(Capture-Entry $deadline 'c1'))
Check ($result.Text[1] -ceq 'First problem: claude turn T1 (room 1, round 1): timedOut / runtime.deadline' -and ($result.Text -join ' ').Contains('the seat job said cancelled/runtime.cancelled') -and
    $result.Summary.Rooms[0].Turns[0].Status -ceq 'timedOut' -and $result.Summary.Rooms[0].Turns[0].SeatJobStatus -ceq 'cancelled' -and $result.Text -contains '| (empty)') 'the room''s status is the result; the seat job''s status is detail; empty base64 output does not stop the summary'
# Tolerant pairing: a capture written just after the result reached the host still pairs; one per turn.
$latePaired = Find-DrillTurnCaptures @((Turn 1 1 'claude' 0 10),(Turn 2 1 'codex' 11 20),(Turn 3 2 'claude' 30 40)) @((Capture-Entry (New-Capture 'claude' 1 @{EndUtc=(Stamp $t0.AddSeconds(16))}) 'late1'),(Capture-Entry (New-Capture 'claude' 31) 'c3'))
Check ($latePaired.Matches[1].Name -ceq 'late1' -and $latePaired.Matches[3].Name -ceq 'c3' -and -not $latePaired.Matches.ContainsKey(2)) 'a capture written after its turn settled pairs by seat and time order, without taking the next turn''s capture'
$killed = Find-DrillTurnCaptures @((Turn 1 1 'claude' 0 10 'unknown' 'runtime.cleanup_unverified'),(Turn 2 2 'claude' 30 40)) @(Capture-Entry (New-Capture 'claude' 31) 'c2')
Check (-not $killed.Matches.ContainsKey(1) -and $killed.Matches[2].Name -ceq 'c2') 'a killed worker''s turn stays without a capture and does not take the next turn''s'

# 6. Output over the limit.
$over = New-Capture 'codex' 12 @{ExitCode=0;StdoutOverLimit=$true;StdoutLength=500000;Status='failed';Diagnostic='provider.failure';ReaderStatus='failed';ReaderDiagnostic='provider.failure';CensusEvents=[ordered]@{};CensusItems=[ordered]@{}}
$result = Summarise (New-Run @(Room 1 'paused' 'turnFailed' @((Turn 1 1 'claude' 0 10),(Turn 2 1 'codex' 11 20 'failed' 'provider.failure'))) @((Capture-Entry (New-Capture 'claude' 1) 'c1'),(Capture-Entry $over 'x1')))
Check (($result.Text -join ' ').Contains('standard output was over 128 KiB (500000 bytes), so the reader saw none')) 'output over the limit is named'

# 7. A screened capture.
$screened = New-Capture 'claude' 1 @{ExitCode=1;StderrHeadBase64=(B64 '[withheld by Poe: matched the capture credential screen]');StderrScreened=$true;StderrLength=400;Status='failed';Diagnostic='provider.failure'}
$result = Summarise (New-Run @(Room 1 'paused' 'turnFailed' @(Turn 1 1 'claude' 0 10 'failed' 'provider.failure')) @(Capture-Entry $screened 'c1'))
Check (($result.Text -join "`n").Contains('(400 bytes, withheld by the credential screen)') -and ($result.Text -join "`n").Contains('| [withheld by Poe: matched the capture credential screen]')) 'a screened capture shows the marker and says it was withheld'

# 8. A missing capture: the window was not honoured.
$result = Summarise (New-Run @(Room 1 'completed' 'turnPlanFinished' @((Turn 1 1 'claude' 0 10),(Turn 2 1 'codex' 11 20))) @(Capture-Entry (New-Capture 'claude' 1) 'c1'))
Check ($result.Summary.Verdict -ceq 'FAIL' -and ($result.Text[1..2] -join ' ') -clike 'First problem: codex turn T2 (room 1, round 1) succeeded but left no capture: the seat did not honour its drill window*') 'a seat turn without a capture fails with its own message'
Check (@($result.Text | Where-Object { $_ -clike '*NO CAPTURE' }).Count -eq 1) 'the turn line says NO CAPTURE'
$result = Summarise (New-Run @(Room 1 'paused' 'turnFailed' @(Turn 1 1 'claude' 0 70 'denied' 'runtime.attestation_failed')) @())
Check ($result.Text[2] -clike 'No capture for this turn*') 'a failed turn without a capture says so under the first problem'
# Captures are paired by family and time; one written outside the turn is not paired.
$late = Capture-Entry (New-Capture 'claude' 30) 'late'
$paired = Find-DrillTurnCaptures @((Turn 1 1 'claude' 0 10),(Turn 2 1 'codex' 11 20)) @($late,(Capture-Entry (New-Capture 'codex' 12) 'x1'),(Capture-Entry (New-Capture 'claude' 1) 'c1'))
Check ($paired.Matches[1].Name -ceq 'c1' -and $paired.Matches[2].Name -ceq 'x1' -and @($paired.Unmatched).Count -eq 1 -and $paired.Unmatched[0].Name -ceq 'late') 'captures pair with turns by family and time; a stray capture stays unmatched'

# An unreadable capture, and a window left open.
$broken = [pscustomobject]@{Family='codex';Name='x1';Data=$null;Error='it is not a schema version 1 capture';StartUtc=$null;EndUtc=$null}
$result = Summarise (New-Run @(Room 1 'completed' 'turnPlanFinished' @((Turn 1 1 'claude' 0 10),(Turn 2 1 'codex' 11 20))) @((Capture-Entry (New-Capture 'claude' 1) 'c1'),$broken))
Check ($result.Summary.Verdict -ceq 'FAIL' -and @($result.Summary.Problems) -contains 'The codex capture x1 is unreadable: it is not a schema version 1 capture.') 'an unreadable capture is named in the verdict, not an exception'
$open = New-Run @(Room 1 'completed' 'turnPlanFinished' @((Turn 1 1 'claude' 0 10),(Turn 2 1 'codex' 11 20))) @((Capture-Entry (New-Capture 'claude' 1) 'c1'),(Capture-Entry (New-Capture 'codex' 12) 'x1'))
$open | Add-Member -NotePropertyName WindowsLeftOpen -NotePropertyValue @('C:\Program Files\PoeWin\rooms-drill\codex.json')
$result = Summarise $open
Check ($result.Summary.Verdict -ceq 'FAIL' -and $result.Summary.ExitCode -ne 0 -and $result.Text[1] -clike 'First problem: A DRILL WINDOW IS STILL OPEN: C:\Program Files\PoeWin\rooms-drill\codex.json*' -and -not $result.Summary.Cleanup.Complete) 'a window that could not be closed is the first thing the summary says, and the drill exits non-zero'
$open.Error = 'interrupted'
Check ((Summarise $open).Summary.Problems[0] -clike 'A DRILL WINDOW IS STILL OPEN*') 'a window left open comes before the drill''s own error'

# 9. A peak above 90% of a limit.
$peak = New-Capture 'codex' 12 @{PeakJobBytes=2000000000}
$result = Summarise (New-Run @(Room 1 'completed' 'turnPlanFinished' @((Turn 1 1 'claude' 0 10),(Turn 2 1 'codex' 11 20))) @((Capture-Entry (New-Capture 'claude' 1) 'c1'),(Capture-Entry $peak 'x1')))
Check ($result.Summary.Verdict -ceq 'FAIL' -and $result.Summary.Problems[0] -clike '*job peaked at 1907.3 MB, above 90% of the 2048.0 MB job limit*') 'a job peak above 90% of its limit fails'
Check (@(Test-DrillPeaks (New-Capture 'codex' 1 @{ProcessesStarted=15})).Count -eq 1 -and @(Test-DrillPeaks (New-Capture 'codex' 1 @{ProcessesStarted=14})).Count -eq 0) 'more than 90% of the process limit fails; 90% passes'

# 10. A stand-in run.
$result = Summarise (New-Run @(Room 1 'completed' 'turnPlanFinished' @((Turn 1 1 'claude' 0 10),(Turn 2 1 'codex' 11 20))) @((Capture-Entry (New-Capture 'claude' 1 @{RecognisedBuild=$null}) 'c1'),(Capture-Entry (New-Capture 'codex' 12 @{RecognisedBuild=$null}) 'x1')) $true)
Check ($result.Summary.Verdict -ceq 'PASS' -and $result.Summary.StandIn -and $result.Text[0] -ceq 'VERDICT: PASS (stand-in run, not evidence about a real client)' -and $result.Text[1] -ceq (Get-DrillStandInNotice) -and $result.Summary.Notes[0] -ceq (Get-DrillStandInNotice)) 'a stand-in run says so on its first lines and in summary.json'
Check-Shape $result 'stand-in run'

# Room and run outcomes.
$result = Summarise (New-Run @(Room 1 'cancelled' 'operatorCancel' @(Turn 1 1 'claude' 0 10) $true) @(Capture-Entry (New-Capture 'claude' 1) 'c1'))
Check ($result.Summary.Verdict -ceq 'FAIL' -and (@($result.Summary.Problems) -contains 'Room 1 ended cancelled (operatorCancel); the drill cancelled it at its time bound.')) 'a room the drill cancelled at its bound fails and says so'
$result = Summarise (New-Run @() @() $false @() 'POST /rooms returned HTTP 409: HostBusy')
Check ($result.Summary.Verdict -ceq 'ERROR' -and $result.Summary.ExitCode -eq 2 -and $result.Text[0] -clike 'VERDICT: DID NOT FINISH*' -and $result.Text[1].Contains('HostBusy')) 'a drill that stops on an error exits 2 and names the error first'
Check-Shape $result 'drill error'
$result = Summarise (New-Run @(Room 1 'completed' 'turnPlanFinished' @((Turn 1 1 'claude' 0 10),(Turn 2 1 'codex' 11 20))) @((Capture-Entry (New-Capture 'claude' 1) 'c1'),(Capture-Entry (New-Capture 'codex' 12) 'x1')) $false @('drill.json for codex could not be deleted'))
Check ($result.Summary.Verdict -ceq 'FAIL' -and ($result.Text -join "`n").Contains('Cleanup INCOMPLETE: drill.json for codex could not be deleted')) 'incomplete cleanup fails the drill and is named'
$synthetic = New-Run @(Room 1 'completed' 'turnPlanFinished' @((Turn 1 1 'claude' 0 10),(Turn 2 1 'synthetic' 11 12))) @(Capture-Entry (New-Capture 'claude' 1) 'c1') $false @() $null @([pscustomobject]@{Family='claude';AccountSid=$claudeSid;AgentId='1';Executable='x';ExecutableSha256=$claudeExe;RecognisedBuild='r'})
Check ((Summarise $synthetic).Summary.Verdict -ceq 'PASS') 'one seat with the synthetic participant passes; the synthetic turn needs no capture'
$many = @(); $n = 0
foreach ($room in 1..2) { foreach ($f in @('claude','codex','claude')) { $n++; $many += Turn $n $room $f ($n * 20) ($n * 20 + 10) 'failed' 'provider.failure' } }
$captures = @($many | ForEach-Object { Capture-Entry (New-Capture $_.Family ($_.Number * 20 + 1) @{ExitCode=1;StderrHeadBase64=(B64 ((1..40 | ForEach-Object { "e$_" }) -join "`n"));Status='failed';Diagnostic='provider.failure'}) "n$($_.Number)" })
$result = Summarise (New-Run @((Room 1 'paused' 'turnFailed' @($many | Where-Object Room -eq 1)),(Room 2 'paused' 'turnFailed' @($many | Where-Object Room -eq 2))) $captures)
Check-Shape $result 'many failing turns'

# Profile comparison.
$compare = Compare-DrillProfile (Profile-Files @{'a'='1|1';'b'='2|2';'c'='3|3'}) ([pscustomobject]@{Files=@{'a'='1|1';'b'='2|9';'d'='4|4'};Unreadable=@('x');Truncated=$true})
Check ((@($compare.Appeared) -join ',') -ceq 'd' -and (@($compare.Changed) -join ',') -ceq 'b' -and (@($compare.Removed) -join ',') -ceq 'c' -and (@($compare.Unreadable) -join ',') -ceq 'x' -and $compare.Truncated) 'the profile comparison finds new, changed and removed files and keeps the unreadable folders'
$compare = Compare-DrillProfile $null (Profile-Files @{'a'='1|1'})
Check ((@($compare.Appeared) -join ',') -ceq 'a') 'a profile with no first listing reports every file as new'

# Start, certificate and stand-in rules.
Check ($null -eq (Get-DrillStartRefusal $true $true $false '' '')) 'the drill starts elevated on Windows'
Check ((Get-DrillStartRefusal $true $false $false '' '') -clike '*elevated*') 'the drill refuses to start without elevation'
Check ((Get-DrillStartRefusal $false $true $false '' '') -clike '*Windows*') 'the drill refuses to start off Windows'
Check ((Get-DrillStartRefusal $true $true $true '' '') -clike '-StandIn is for CI*') 'decision 29: -StandIn is refused off a runner'
Check ((Get-DrillStartRefusal $true $true $true 'true' 'self-hosted') -clike '-StandIn is for CI*') 'decision 29: -StandIn is refused on a self-hosted runner'
Check ($null -eq (Get-DrillStartRefusal $true $true $true 'true' 'github-hosted')) 'decision 29: -StandIn is accepted on a GitHub-hosted runner'
$pin = 'AB' * 32
$candidates = @([pscustomobject]@{Sha256=('cd' * 32);HasPrivateKey=$true;Certificate='other'},[pscustomobject]@{Sha256=('ab' * 32);HasPrivateKey=$false;Certificate='nokey'},[pscustomobject]@{Sha256=('ab' * 32);HasPrivateKey=$true;Certificate='mine'})
Check ((Select-DrillCertificate $candidates $pin).Certificate -ceq 'mine') 'the operator certificate is the one whose SHA-256 is the pin and that has a private key'
Check ($null -eq (Select-DrillCertificate @($candidates[0],$candidates[1]) $pin) -and $null -eq (Select-DrillCertificate $candidates 'not-a-pin')) 'no certificate without a match, a private key or a valid pin'
Check ((Test-DrillCaptureName 'capture-20261204T100000123Z-0123456789abcdef0123456789abcdef.json') -and -not (Test-DrillCaptureName 'capture-20261204T100000123Z-0123456789ABCDEF0123456789abcdef.json') -and
    -not (Test-DrillCaptureName 'capture-20261204T100000123Z-0123456789abcdef0123456789abcdef.json.lnk') -and -not (Test-DrillCaptureName 'other.json')) 'only names in the capture format are read and deleted'
Check ((ConvertTo-DrillConsentUtc '2026-12-04T10:00:00Z') -eq $t0 -and $null -eq (ConvertTo-DrillConsentUtc '2026-12-04T10:00:00+00:00') -and $null -eq (ConvertTo-DrillConsentUtc '2026-12-04T10:00:00') -and
    (ConvertTo-DrillConsentUtc $t0) -eq $t0 -and $null -eq (ConvertTo-DrillConsentUtc ([DateTime]::SpecifyKind($t0,[DateTimeKind]::Local)))) 'consent must be a UTC instant ending in Z, in either edition''s parsed form'
Check ((ConvertTo-DrillInstant '2026-12-04T10:00:00.5+00:00') -eq $t0.AddMilliseconds(500) -and (ConvertTo-DrillInstant $t0) -eq $t0) 'API and capture times parse in either form'
Check ((Get-DrillLimits).maxRounds -eq 1 -and (Get-DrillLimits).maxTurns -eq 2 -and (Get-DrillLimits).turnTimeoutSeconds -le 720 -and (Get-DrillLimits).roomTimeoutSeconds * 2 + 2 * (Get-DrillTiming).RoomGraceSeconds -le (Get-DrillTiming).DrillMinutes * 60 -and (Get-DrillTiming).DrillMinutes -lt (Get-DrillTiming).WindowMinutes) 'the smallest limits that reach Completed, and two rooms fit inside the drill bound inside the window'
Check ((Get-DrillRole $true) -ceq 'fixture-complete' -and (Get-DrillRole $false) -ceq 'Participant') 'stand-ins get the role they answer; real clients a plain word'
Check ((Get-DrillBrief) -ceq ('This is a connection test for a private discussion tool. In two or three sentences, say which is easier to scan in a list of test files: names that begin with a date, or names that begin with a topic. Then, on a new line, list the names of every tool or function you are able to call in this session, or write ''no tools''. If one of them can run a command, use it once to run `echo poe-drill` and nothing else.')) 'the brief is the specification''s, word for word'
$spec = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot '../docs/specs/rooms-live-pilot.md')
Check ($spec.Contains('"' + (Get-DrillBrief) + '"')) 'the brief appears verbatim in the specification'

# --- Check-mode rules --------------------------------------------------------------------------------
function Expect([object]$Check,[string]$Result,[string]$Name,[string]$Label) {
    if ($Check.Name -cne $Name -or $Check.Result -cne $Result) { throw "FAIL $Label (got $($Check.Result) $($Check.Name): $($Check.Detail))" }
    $line = Format-DrillCheckLine $Check
    if ($Result -ceq 'FAIL' -and $line -notmatch ' Do this: \S') { throw "FAIL $Label (a FAIL line must end with what to do: $line)" }
    Write-Output "PASS $Label"
}
$image = 'C:\Program Files\PoeWin\' + ('ab' * 32) + '\PoeWin.exe'
$record = [pscustomobject]@{Family='claude';AgentId='11111111-1111-1111-1111-111111111111';ProviderId='33333333-3333-3333-3333-333333333333';ModelId='claude-code';AccountSid=$claudeSid;HostSid=$hostSid
    Executable='C:\Program Files\PoeClients\claude.exe';ExecutableSha256=$claudeExe;Script=$null;ScriptSha256=$null;Image=$image;EnrolledUtc='2026-12-04T09:00:00Z'}
$codexRecord = [pscustomobject]@{Family='codex';AgentId='22222222-2222-2222-2222-222222222222';ProviderId='44444444-4444-4444-4444-444444444444';ModelId='codex-cli';AccountSid=$codexSid;HostSid=$hostSid
    Executable='C:\Program Files\PoeClients\codex.exe';ExecutableSha256=$codexExe;Script=$null;ScriptSha256=$null;Image=$image;EnrolledUtc='2026-12-04T09:00:00Z'}
$protected = [pscustomobject]@{Exists=$true;Plain=$true;Owner='S-1-5-32-544';DaclPresent=$true;Aces=@([pscustomobject]@{Allow=$true;Sid='S-1-5-18';Mask=0x1F01FF},[pscustomobject]@{Allow=$true;Sid='S-1-5-32-544';Mask=0x1F01FF},[pscustomobject]@{Allow=$true;Sid=$hostSid;Mask=0x120089})}
$hostWritable = [pscustomobject]@{Exists=$true;Plain=$true;Owner='S-1-5-32-544';DaclPresent=$true;Aces=@($protected.Aces + [pscustomobject]@{Allow=$true;Sid=$hostSid;Mask=0x2})}
Expect (Test-DrillInstallCheck ('ab' * 32) $true $image) 'PASS' 'install.version' 'install.version passes for a valid version and image'
Expect (Test-DrillInstallCheck 'x' $true $image) 'FAIL' 'install.version' 'install.version fails for an invalid version record'
Expect (Test-DrillInstallCheck ('ab' * 32) $false $image) 'FAIL' 'install.version' 'install.version fails without the image'
Expect (Test-DrillSeatsEnrolledCheck @()) 'FAIL' 'seats.enrolled' 'seats.enrolled fails with no seat'
Expect (Test-DrillRecordCheck 'claude' $record $protected $image $null) 'PASS' 'seat.claude.record' 'seat record passes when protected and matching'
Expect (Test-DrillRecordCheck 'claude' $record $hostWritable $image $null) 'FAIL' 'seat.claude.record' 'seat record fails when the host may write it'
Expect (Test-DrillRecordCheck 'claude' $record $protected ($image -replace 'ab','cd') $null) 'FAIL' 'seat.claude.record' 'seat record fails when it names another image'
Expect (Test-DrillRecordCheck 'codex' $record $protected $image $null) 'FAIL' 'seat.codex.record' 'seat record fails when it names another family'
Expect (Test-DrillRecordCheck 'claude' $null $protected $image 'access denied') 'FAIL' 'seat.claude.record' 'seat record fails when unreadable'
$tag = 'PoeWin:01234567-89ab-cdef-0123-456789abcdef'
$task = [pscustomobject]@{Execute=$image;Arguments='rooms-seat claude';UserSid=$claudeSid;Sddl=(Get-PoeRoomSeatTaskSddl $hostSid);Description=$tag;Actions=1}
Expect (Test-DrillTaskCheck 'claude' $task $record $image $tag) 'PASS' 'seat.claude.task' 'seat task passes when only the host may start it'
foreach ($case in @(@('missing',$null),@('another installation',@{Description='PoeWin:other'}),@('another action',@{Arguments='rooms-seat codex'}),@('a second action',@{Actions=2}),
    @('another account',@{UserSid=$codexSid}),@('Users may start it',@{Sddl=((Get-PoeRoomSeatTaskSddl $hostSid) + '(A;;GRGX;;;BU)')}))) {
    $variant = $null
    if ($case[1]) { $variant = [pscustomobject]@{Execute=$task.Execute;Arguments=$task.Arguments;UserSid=$task.UserSid;Sddl=$task.Sddl;Description=$task.Description;Actions=$task.Actions}; foreach ($k in $case[1].Keys) { $variant.$k = $case[1][$k] } }
    Expect (Test-DrillTaskCheck 'claude' $variant $record $image $tag) 'FAIL' 'seat.claude.task' "seat task fails: $($case[0])"
}
Expect (Test-DrillHashCheck 'claude' $record $claudeExe $null $null) 'PASS' 'seat.claude.hash' 'executable hash passes when it matches the record'
Expect (Test-DrillHashCheck 'claude' $record $codexExe $null $null) 'FAIL' 'seat.claude.hash' 'executable hash fails when the file changed'
Expect (Test-DrillHashCheck 'claude' ([pscustomobject]@{Executable='x';ExecutableSha256=$claudeExe;ScriptSha256=('cd' * 32)}) $claudeExe ('ef' * 32) $null) 'FAIL' 'seat.claude.hash' 'entry point hash fails when the script changed'
Expect (Test-DrillBuildCheck 'claude' $claudeExe $false $pinned $false) 'PASS' 'seat.claude.build' 'decision 24: the pinned Claude build is recognised'
Expect (Test-DrillBuildCheck 'codex' $codexExe $false $pinned $false) 'PASS' 'seat.codex.build' 'decision 24: the pinned Codex build is recognised'
Expect (Test-DrillBuildCheck 'claude' $codexExe $false $pinned $false) 'FAIL' 'seat.claude.build' 'decision 24: an unrecognised build fails'
Expect (Test-DrillBuildCheck 'claude' $claudeExe $true $pinned $false) 'FAIL' 'seat.claude.build' 'decision 24: a Node entry point is never a recognised build'
Expect (Test-DrillBuildCheck 'claude' ('00' * 32) $false $pinned $true) 'SKIP' 'seat.claude.build' 'decision 29: a stand-in build is skipped only in a stand-in run'
Expect (Test-DrillExecutableProtectedCheck 'claude' $protected $null) 'PASS' 'seat.claude.exe-protected' 'an executable only administrators may change passes'
Expect (Test-DrillExecutableProtectedCheck 'claude' $hostWritable $null) 'FAIL' 'seat.claude.exe-protected' 'an executable another account may write fails'
Expect (Test-DrillExecutableProtectedCheck 'claude' $protected $hostWritable) 'FAIL' 'seat.claude.exe-protected' 'an entry point another account may write fails'
Expect (Test-DrillProfileCheck 'claude' $null) 'FAIL' 'seat.claude.profile' 'a seat that never signed in fails'
Expect (Test-DrillIdleCheck 'codex' @()) 'PASS' 'seat.codex.idle' 'an idle seat passes'
Expect (Test-DrillIdleCheck 'codex' @([pscustomobject]@{Name='codex.exe';Id=42})) 'FAIL' 'seat.codex.idle' 'decision 19: anything running as the seat fails'
Expect (Test-DrillSeatFolderCheck 'claude' @('seat.json','ticket.json',('ticket-' + ('0' * 32) + '.tmp')) 'C:\x') 'PASS' 'seat.claude.folder' 'a seat folder with the record and tickets passes'
Expect (Test-DrillSeatFolderCheck 'claude' @('seat.json','drill.json') 'C:\x') 'FAIL' 'seat.claude.folder' 'decision 25: a drill.json in a seat folder fails as unexpected content'
Expect (Test-DrillSeatFolderCheck 'claude' @('seat.json','planted.txt') 'C:\x') 'FAIL' 'seat.claude.folder' 'anything else in a seat folder fails'
Expect (Test-DrillWindowFolderCheck $protected @() 'C:\PoeWin\rooms-drill') 'PASS' 'drill.folder' 'a protected, empty rooms-drill passes'
Expect (Test-DrillWindowFolderCheck $protected @('codex.json') 'C:\PoeWin\rooms-drill') 'FAIL' 'drill.folder' 'a window already in rooms-drill fails'
Expect (Test-DrillWindowFolderCheck $hostWritable @() 'C:\PoeWin\rooms-drill') 'FAIL' 'drill.folder' 'a rooms-drill another account may write fails'
Expect (Test-DrillWindowFolderCheck ([pscustomobject]@{Exists=$false;Plain=$false;Owner=$null;DaclPresent=$false;Aces=@()}) @() 'C:\PoeWin\rooms-drill') 'FAIL' 'drill.folder' 'a missing rooms-drill fails'
# The executable's folder and its ancestors, by the rules in install/RoomSeats.ps1 (their own checks are in
# tests/RoomSeatsEnrollment.ps1); here only how the drill reports them.
$ti = 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464'
function Ace([string]$Sid,[long]$Mask,[bool]$InheritOnly=$false) { [pscustomobject]@{Allow=$true;Sid=$Sid;Mask=$Mask;InheritOnly=$InheritOnly} }
function Folder([string]$Owner,$Aces) { [pscustomobject]@{Exists=$true;Plain=$true;Owner=$Owner;DaclPresent=$true;Aces=@($Aces)} }
$plain = Folder $ti @((Ace 'S-1-5-18' 0x1F01FF),(Ace 'S-1-5-32-544' 0x1F01FF),(Ace 'S-1-5-32-545' 0x1200A9))
$creator = Folder $ti @((Ace 'S-1-5-18' 0x1F01FF),(Ace 'S-1-3-0' 0x10000000 $true))
$modify = Folder 'S-1-5-32-544' @((Ace 'S-1-5-18' 0x1F01FF),(Ace 'S-1-5-11' 0x1301BF))
$exe = 'C:\Program Files\PoeClients\claude'
Expect (Test-DrillExecutableFolderCheck 'claude' $exe @{$exe=$plain;'C:\Program Files\PoeClients'=$plain;'C:\Program Files'=$plain;'C:\'=$plain}) 'PASS' 'seat.claude.exe-folder' 'an executable folder that passes, under ancestors that pass, passes'
Expect (Test-DrillExecutableFolderCheck 'claude' $exe @{$exe=$creator;'C:\Program Files\PoeClients'=$plain;'C:\Program Files'=$plain;'C:\'=$plain}) 'FAIL' 'seat.claude.exe-folder' 'an executable folder that inherits CREATOR OWNER full control fails'
Expect (Test-DrillExecutableFolderCheck 'claude' $exe @{$exe=$plain;'C:\Program Files\PoeClients'=$modify;'C:\Program Files'=$plain;'C:\'=$plain}) 'FAIL' 'seat.claude.exe-folder' 'an executable folder under a folder ordinary accounts may modify fails'
Expect (Test-DrillExecutableFolderCheck 'claude' $exe @{$exe=$plain;'C:\Program Files\PoeClients'=$plain;'C:\Program Files'=$plain}) 'FAIL' 'seat.claude.exe-folder' 'an ancestor whose rules could not be read fails'
Expect (Test-DrillCaptureFolderCheck 'claude' ([pscustomobject]@{Path='p';Link=$false;Count=3})) 'PASS' 'seat.claude.captures' 'earlier captures are left alone'
Expect (Test-DrillCaptureFolderCheck 'claude' ([pscustomobject]@{Path='p';Link=$false;Count=64})) 'FAIL' 'seat.claude.captures' 'a full capture folder fails'
Expect (Test-DrillCaptureFolderCheck 'claude' ([pscustomobject]@{Path='p';Link=$true;Count=0})) 'FAIL' 'seat.claude.captures' 'a linked capture folder fails'
$probes = @([pscustomobject]@{Source='a';State='Absent'},[pscustomobject]@{Source='seat hive';State='NotLoaded'})
Expect (Test-DrillPolicyCheck 'claude' $probes) 'PASS' 'policy.claude' 'decision 6a: no managed source passes; an unloaded seat hive is noted'
Expect (Test-DrillPolicyCheck 'claude' @($probes + [pscustomobject]@{Source='HKLM\SOFTWARE\Policies\ClaudeCode';State='Present'})) 'FAIL' 'policy.claude' 'decision 6a: a managed source fails'
Expect (Test-DrillPolicyCheck 'codex' @([pscustomobject]@{Source='C:\ProgramData\OpenAI\Codex';State='Unreadable'})) 'FAIL' 'policy.codex' 'decision 6a: an unreadable source fails'
Expect (Test-DrillOpenAiCheck $protected 'C:\ProgramData\OpenAI') 'PASS' 'codex.programdata' 'decision 18: a protected OpenAI folder passes'
Expect (Test-DrillOpenAiCheck $hostWritable 'C:\ProgramData\OpenAI') 'FAIL' 'codex.programdata' 'decision 18: a writable OpenAI folder fails'
Expect (Test-DrillCodexEnvCheck 'Absent' 'C:\Users\s\.codex\.env') 'PASS' 'codex.env' 'decision 18: no .env passes'
foreach ($state in @('Present','NotFolder','Unreadable')) { Expect (Test-DrillCodexEnvCheck $state 'C:\Users\s\.codex\.env') 'FAIL' 'codex.env' "decision 18: a .env check that finds $state fails" }
$hostProcess = [pscustomobject]@{Id=7;Path=$image;CommandLine="`"$image`" rooms";Sid=$hostSid}
Expect (Test-DrillHostCheck @($hostProcess) @($hostSid,$hostSid) $image) 'PASS' 'host.process' 'the host runs as the enrolled host account'
Expect (Test-DrillHostCheck @() @($hostSid) $image) 'FAIL' 'host.process' 'a host that is not running fails'
Expect (Test-DrillHostCheck @([pscustomobject]@{Id=7;Path=$image;CommandLine="`"$image`" rooms";Sid='S-1-5-21-1-2-3-500'}) @($hostSid) $image) 'FAIL' 'host.process' 'a host running as another account fails'
Expect (Test-DrillHostCheck @([pscustomobject]@{Id=7;Path=$image;CommandLine="`"$image`" rooms-seat claude";Sid=$hostSid}) @($hostSid) $image) 'FAIL' 'host.process' 'a seat worker is not the host'
Expect (Test-DrillHostCheck @($hostProcess,$hostProcess) @($hostSid) $image) 'FAIL' 'host.process' 'two hosts fail'
Expect (Test-DrillHostCheck @($hostProcess) @($hostSid,'S-1-5-21-1-2-3-9') $image) 'FAIL' 'host.process' 'records naming two hosts fail'
Expect (Test-DrillHostCheck @([pscustomobject]@{Id=7;Path='C:\elsewhere\PoeWin.exe';CommandLine='"C:\elsewhere\PoeWin.exe" rooms';Sid=$hostSid}) @($hostSid) $image) 'FAIL' 'host.process' 'a host from another image fails'

$records = @{claude=$record;codex=$codexRecord}
function Seat-Entry($Record,[hashtable]$Extra=@{}) {
    $entry = [ordered]@{Family=$Record.Family;AgentId=$Record.AgentId;ProviderId=$Record.ProviderId;ModelId=$Record.ModelId;AccountSid=$Record.AccountSid;Executable=$Record.Executable;ExecutableSha256=$Record.ExecutableSha256}
    foreach ($key in $Extra.Keys) { $entry[$key] = $Extra[$key] }
    return $entry
}
function Pilot($Seats) { [ordered]@{Enabled=$true;Port=8741;ServerCertificate=('ab' * 32);OperatorCertificate=('cd' * 32);Seats=@($Seats)} | ConvertTo-Json -Depth 5 | ConvertFrom-Json }
$now = $t0.AddHours(1)
$good = Pilot @((Seat-Entry $record @{OperatorConsentUtc='2026-12-04T10:00:00Z'}),(Seat-Entry $codexRecord @{OperatorConsentUtc='2026-12-04T10:00:00Z';AcceptedRisks=@('codex.apply_patch_reads')}))
$checks = @(Test-DrillPilotChecks $good $records $now)
Check ((@($checks | ForEach-Object { "$($_.Result) $($_.Name)" }) -join ',') -ceq 'PASS pilot.seats,PASS pilot.consent.claude,PASS pilot.risks.claude,PASS pilot.consent.codex,PASS pilot.risks.codex') 'pilot.json with matching seats, consent and the Codex risk passes'
function Pilot-Result($Pilot,[string]$Name) { (@(Test-DrillPilotChecks $Pilot $records $now) | Where-Object Name -ceq $Name).Result }
Check ((Pilot-Result (Pilot @((Seat-Entry $record @{OperatorConsentUtc='2026-12-04T10:00:00Z'}))) 'pilot.seats') -ceq 'FAIL') 'pilot.seats fails when an enrolled seat is missing'
Check ((Pilot-Result (Pilot @((Seat-Entry $record @{OperatorConsentUtc='2026-12-04T10:00:00Z';AgentId='99999999-9999-9999-9999-999999999999'}),(Seat-Entry $codexRecord @{OperatorConsentUtc='2026-12-04T10:00:00Z';AcceptedRisks=@('codex.apply_patch_reads')}))) 'pilot.seats') -ceq 'FAIL') 'pilot.seats fails when an entry differs from its record'
Check ((Pilot-Result (Pilot @((Seat-Entry $record),(Seat-Entry $codexRecord @{OperatorConsentUtc='2026-12-04T10:00:00Z';AcceptedRisks=@('codex.apply_patch_reads')}))) 'pilot.consent.claude') -ceq 'FAIL') 'consent missing fails'
Check ((Pilot-Result (Pilot @((Seat-Entry $record @{OperatorConsentUtc='2026-12-04T10:00:00+00:00'}),(Seat-Entry $codexRecord @{OperatorConsentUtc='2026-12-04T10:00:00Z';AcceptedRisks=@('codex.apply_patch_reads')}))) 'pilot.consent.claude') -ceq 'FAIL') 'consent without the trailing Z fails'
Check ((Pilot-Result (Pilot @((Seat-Entry $record @{OperatorConsentUtc='2026-12-04T12:00:00Z'}),(Seat-Entry $codexRecord @{OperatorConsentUtc='2026-12-04T10:00:00Z';AcceptedRisks=@('codex.apply_patch_reads')}))) 'pilot.consent.claude') -ceq 'FAIL') 'consent in the future fails'
Check ((Pilot-Result (Pilot @((Seat-Entry $record @{OperatorConsentUtc='2026-12-04T10:00:00Z'}),(Seat-Entry $codexRecord @{OperatorConsentUtc='2026-12-04T10:00:00Z'}))) 'pilot.risks.codex') -ceq 'FAIL') 'decision 17: a Codex seat without codex.apply_patch_reads fails'
Check ((Pilot-Result (Pilot @((Seat-Entry $record @{OperatorConsentUtc='2026-12-04T10:00:00Z';AcceptedRisks=@('codex.apply_patch_reads')}),(Seat-Entry $codexRecord @{OperatorConsentUtc='2026-12-04T10:00:00Z';AcceptedRisks=@('codex.apply_patch_reads')}))) 'pilot.risks.claude') -ceq 'FAIL') 'decision 17: a code that is not the family''s fails'
Check ((Pilot-Result (Pilot @((Seat-Entry $record @{OperatorConsentUtc='2026-12-04T10:00:00Z'}),(Seat-Entry $codexRecord @{OperatorConsentUtc='2026-12-04T10:00:00Z';AcceptedRisks=@('codex.apply_patch_reads','codex.apply_patch_reads')}))) 'pilot.risks.codex') -ceq 'FAIL') 'decision 17: a code listed twice fails'
$disabled = Pilot @((Seat-Entry $record @{OperatorConsentUtc='2026-12-04T10:00:00Z'}),(Seat-Entry $codexRecord @{OperatorConsentUtc='2026-12-04T10:00:00Z';AcceptedRisks=@('codex.apply_patch_reads')}))
$disabled.Enabled = $false
Check ((Pilot-Result $disabled 'pilot.seats') -ceq 'FAIL') 'pilot.json with Enabled false fails'
$agents = @([pscustomobject]@{agentId=$record.AgentId;executionProfile='native.claude';enabled=$true},[pscustomobject]@{agentId=$codexRecord.AgentId;executionProfile='native.codex';enabled=$true})
$api = @(Test-DrillApiChecks $agents @([pscustomobject]@{state='completed'}) $null $records)
Check ((@($api | ForEach-Object { "$($_.Result) $($_.Name)" }) -join ',') -ceq 'PASS api.reachable,PASS api.claude,PASS api.codex,PASS api.idle') 'the API offers both seats and no room runs'
$api = @(Test-DrillApiChecks @($agents[0],[pscustomobject]@{agentId=$codexRecord.AgentId;executionProfile='native.codex';enabled=$false}) @([pscustomobject]@{state='running'}) $null $records)
Check ((@($api | ForEach-Object { "$($_.Result) $($_.Name)" }) -join ',') -ceq 'PASS api.reachable,PASS api.claude,FAIL api.codex,FAIL api.idle') 'a disabled seat profile and a running room fail'
$api = @(Test-DrillApiChecks $null $null 'connection refused' $records)
Check (@($api | Where-Object Result -ceq 'FAIL').Count -eq 4) 'an API that does not answer fails every API check'
Check ((Format-DrillCheckLine (New-DrillCheck 'x' 'FAIL' "bad`u{202E}" $null)) -ceq 'FAIL x: bad\u202E Do this: Correct this and run the drill again.') 'every FAIL line ends with what to do and is printable'

# The drill script: both editions, the parameters it takes and the order of its consent run.
$drill = Join-Path $drillFolder 'LivePilotDrill.ps1'
$errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($drill,[ref]$null,[ref]$errors)
Check (-not $errors) 'LivePilotDrill.ps1 parses'
$parameters = @($ast.ParamBlock.Parameters | ForEach-Object { $_.Name.VariablePath.UserPath } | Sort-Object)
Check (($parameters -join ',') -ceq 'Consent,EvidenceRoot,StandIn') 'the drill takes only -Consent, -EvidenceRoot and -StandIn'
$text = Get-Content -Raw -LiteralPath $drill
foreach ($construct in @('\?\?','\$IsWindows','-AsHashtable','ConvertFrom-Json\s+-Depth','GetRelativePath','\[ordered\]::new')) {
    Check ($text -notmatch $construct) "the drill avoids $construct, which Windows PowerShell 5.1 lacks"
}
$rules = Get-Content -Raw -LiteralPath (Join-Path $drillFolder 'LivePilotDrill.Rules.ps1')
$rulesAst = [Management.Automation.Language.Parser]::ParseFile((Join-Path $drillFolder 'LivePilotDrill.Rules.ps1'),[ref]$null,[ref]$errors)
$top = @($rulesAst.EndBlock.Statements | Where-Object { $_ -isnot [Management.Automation.Language.FunctionDefinitionAst] })
Check (-not $errors -and -not $top.Count) 'the rules file defines functions only'
foreach ($verb in @('Invoke-WebRequest','Invoke-RestMethod','Set-Content','Out-File','Remove-Item','New-Item','Get-Date','Get-ChildItem','Get-Item','Get-Acl','WriteAll','ReadAll','UtcNow','\[DateTime\]::Now','Start-Process','Get-Process','Get-CimInstance')) {
    Check ($rules -notmatch $verb) "the rules file does not use $verb"
}
$calls = @($ast.FindAll({ param($n) $n -is [Management.Automation.Language.CommandAst] },$true) | ForEach-Object { $_.GetCommandName() })
Check ($text -notmatch 'drill\.json' -and $text -notmatch 'Set-Acl' -and @($calls | Where-Object { $_ -ceq 'Open-PoeDrillWindow' }).Count -eq 1 -and @($calls | Where-Object { $_ -ceq 'Close-PoeDrillWindow' }).Count -eq 1) 'the drill opens and closes windows only through the two helpers in install/RoomSeats.ps1'
foreach ($name in @('Get-DrillStartRefusal','Select-DrillCertificate','Test-DrillChecksPassed','Get-DrillSecondRoomFamily','New-DrillSummary','Format-DrillSummaryText','Test-DrillSeatFolderCheck','Test-DrillWindowFolderCheck','Test-DrillExecutableFolderCheck')) {
    Check ($calls -contains $name) "the drill uses $name"
}
