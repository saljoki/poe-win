#Requires -RunAsAdministrator
# Revision 2, PR 3b-1: a Rooms host running as an ordinary account with two enrolled stand-in seats,
# through the installed payload and the HTTPS API. Disposable GitHub-hosted windows-2025 runner only.
# Revision 3, PR 3b-2 Part A adds tool-call turns, drill windows and captures, and the installer against
# entries the host account planted in a seat folder. The review and audit of Part B move captures into
# rooms-drill\<family>, run the operator drill from a copy only administrators can change, and add its
# failure paths under both PowerShell editions.
# It creates its own accounts, certificates and folders and removes them on every path it controls.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Payload,[Parameter(Mandatory)][string]$StandIn)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (!$IsWindows -or $PSVersionTable.PSEdition -ne 'Core') { throw 'Run with PowerShell 7 on Windows.' }
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') { throw 'This drill requires a disposable GitHub-hosted Windows runner.' }
$repo = Split-Path $PSScriptRoot
$root = Join-Path $env:ProgramFiles 'PoeWin'
$programData = [Environment]::GetFolderPath('CommonApplicationData')
$openAi = Join-Path $programData 'OpenAI'
$windowsPowerShell = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe'
. (Join-Path $repo 'install/RoomSeats.ps1')

$script:step = 'precondition'
function Step([string]$Name) { $script:step = $Name; Write-Host "== $Name" }
function Pass([string]$Name) { Write-Host "PASS $Name" }
function Fail([string]$Message) { throw "[$script:step] $Message" }

if (Test-Path -LiteralPath $root) { Fail "a PoeWin installation already exists at $root" }
$managed = @("$env:ProgramFiles\ClaudeCode\managed-settings.json","$env:ProgramFiles\ClaudeCode\managed-settings.d","$env:ProgramFiles\ClaudeCode\managed-mcp.json",
    "$openAi\Codex",'HKLM:\SOFTWARE\Policies\ClaudeCode','HKLM:\SOFTWARE\WOW6432Node\Policies\ClaudeCode',
    'HKLM:\SOFTWARE\Policies\OpenAI\Codex','HKLM:\SOFTWARE\WOW6432Node\Policies\OpenAI\Codex')
foreach ($source in $managed) { if (Test-Path -LiteralPath $source) { Fail "managed client policy source present: $source" } }
$openAiExisted = Test-Path -LiteralPath $openAi
if ($openAiExisted -and -not (Test-PoeProgramDataGuard (Get-PoeFolderEvidence $openAi))) { Fail "$openAi exists and is writable by others" }
$poeData = Join-Path $programData 'PoeWin'
$holds = Join-Path $poeData 'seat-holds'
if (Test-Path -LiteralPath $poeData) { Fail "$poeData already exists" }

$id = [guid]::NewGuid().ToString('N').Substring(0,8)
$accounts = @()
$serverCert = $null; $clientCert = $null; $standInDir = $null; $installed = $false
$hostProcess = $null; $hostLogs = $null; $http = $null; $port = 0; $drillCopy = $null
$script:drillEvidence = @(); $script:drillDefaultEvidence = $null; $script:drillDefaultExisted = $true
$script:deferred = @()
$work = Join-Path $env:RUNNER_TEMP "rooms-$id"
[void](New-Item -ItemType Directory -Path $work)

function New-DrillAccount([string]$Prefix) {
    $name = $Prefix + $id
    $plain = 'aA7!' + [guid]::NewGuid().ToString('N')
    $secure = ConvertTo-SecureString $plain -AsPlainText -Force
    $user = New-LocalUser -Name $name -Password $secure -PasswordNeverExpires -AccountNeverExpires -Description 'Poe Rooms disposable drill account'
    $account = [pscustomobject]@{Name=$name;Sid=$user.SID.Value;Secure=$secure;Plain=$plain}
    $script:accounts += $account
    return $account
}

function Get-ProfilePath([string]$Sid) {
    $key = "HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\$Sid"
    if (-not (Test-Path $key)) { return $null }
    return (Get-ItemProperty -LiteralPath $key).ProfileImagePath
}

function Start-AsUser($Account,[string]$File,[string[]]$Arguments,[hashtable]$Extra=@{},[switch]$Capture) {
    $start = [Diagnostics.ProcessStartInfo]::new($File)
    $start.UseShellExecute = $false; $start.LoadUserProfile = $true; $start.CreateNoWindow = $true
    $start.UserName = $Account.Name; $start.Domain = '.'; $start.Password = $Account.Secure
    $start.WorkingDirectory = [Environment]::SystemDirectory
    $start.Environment.Clear()
    foreach ($name in @('SystemRoot','WINDIR','SystemDrive','ProgramData','ProgramFiles','ProgramFiles(x86)','ProgramW6432','ALLUSERSPROFILE',
        'PUBLIC','COMPUTERNAME','NUMBER_OF_PROCESSORS','PROCESSOR_ARCHITECTURE','OS','PATHEXT','ComSpec','CommonProgramFiles')) {
        $value = [Environment]::GetEnvironmentVariable($name)
        if ($value) { $start.Environment[$name] = $value }
    }
    $start.Environment['PATH'] = [Environment]::SystemDirectory + ';' + $env:SystemRoot
    $start.Environment['USERNAME'] = $Account.Name
    $profilePath = Get-ProfilePath $Account.Sid
    if ($profilePath) {
        $start.Environment['USERPROFILE'] = $profilePath
        $start.Environment['APPDATA'] = Join-Path $profilePath 'AppData\Roaming'
        $start.Environment['LOCALAPPDATA'] = Join-Path $profilePath 'AppData\Local'
        $start.Environment['TEMP'] = Join-Path $profilePath 'AppData\Local\Temp'
        $start.Environment['TMP'] = $start.Environment['TEMP']
    }
    foreach ($key in $Extra.Keys) { $start.Environment[$key] = $Extra[$key] }
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    if ($Capture) { $start.RedirectStandardOutput = $true; $start.RedirectStandardError = $true }
    $process = [Diagnostics.Process]::Start($start)
    if ($Capture) {
        $process | Add-Member -NotePropertyName Out -NotePropertyValue $process.StandardOutput.ReadToEndAsync()
        $process | Add-Member -NotePropertyName Err -NotePropertyValue $process.StandardError.ReadToEndAsync()
    }
    return $process
}

function Invoke-AsUser($Account,[string]$File,[string[]]$Arguments,[hashtable]$Extra=@{},[int]$Seconds=60) {
    $process = Start-AsUser $Account $File $Arguments $Extra -Capture
    if (-not $process.WaitForExit($Seconds * 1000)) { $process.Kill($true); Fail "$File as $($Account.Name) timed out" }
    $process.WaitForExit()
    return [pscustomobject]@{Code=$process.ExitCode;Out=$process.Out.Result;Err=$process.Err.Result}
}

function Get-AccountProcesses($Account) {
    $owned = @(Get-Process -IncludeUserName -ErrorAction SilentlyContinue | Where-Object { $_.UserName -and $_.UserName.Split('\')[-1] -ieq $Account.Name })
    $parents = @{}
    foreach ($item in @(Get-CimInstance Win32_Process -ErrorAction SilentlyContinue)) { $parents[[int]$item.ProcessId] = [int]$item.ParentProcessId }
    foreach ($process in $owned) {
        $parent = if ($parents.ContainsKey($process.Id)) { $parents[$process.Id] } else { 0 }
        [pscustomobject]@{Name=$process.ProcessName;Id=$process.Id;Parent=$parent;Session=$process.SessionId;Path=$(try { $process.Path } catch { '' })}
    }
}

function Show-AccountProcesses($Account,[string]$Label) {
    $list = @(Get-AccountProcesses $Account)
    Write-Host "Processes of $Label ($($Account.Name)): $($list.Count)"
    foreach ($item in $list) { Write-Host ("  {0} pid={1} parent={2} session={3} {4}" -f $item.Name,$item.Id,$item.Parent,$item.Session,$item.Path) }
    return $list
}

function Wait-AccountIdle($Account,[int]$Seconds=30) {
    $until = [DateTime]::UtcNow.AddSeconds($Seconds)
    while ([DateTime]::UtcNow -lt $until) {
        if (-not @(Get-AccountProcesses $Account).Count) { return $true }
        Start-Sleep -Milliseconds 500
    }
    return $false
}

function Invoke-Enrolment([string]$Mode,[string]$Fragment) {
    $environment = @{POE_DRILL_MODE=$Mode;POE_DRILL_REPO=$repo;POE_DRILL_HOST=$hostAccount.Name;POE_DRILL_STRANGER=$stranger.Name;POE_DRILL_FRAGMENT=$Fragment;
        POE_DRILL_CLAUDE=$claudeAccount.Name;POE_DRILL_CLAUDE_PW=$claudeAccount.Plain;POE_DRILL_CODEX=$codexAccount.Name;POE_DRILL_CODEX_PW=$codexAccount.Plain;
        POE_DRILL_CLAUDE_EXE=(Join-Path $standInDir 'claude.exe');POE_DRILL_CODEX_EXE=(Join-Path $standInDir 'codex.exe')
        POE_DRILL_WRITABLE_EXE=(Join-Path $standInDir 'writable\claude.exe')}
    foreach ($key in $environment.Keys) { [Environment]::SetEnvironmentVariable($key,$environment[$key]) }
    try {
        $output = & $windowsPowerShell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $work 'enrol.ps1') 2>&1
        return [pscustomobject]@{Code=$LASTEXITCODE;Output=($output | Out-String)}
    } finally {
        foreach ($key in $environment.Keys) { [Environment]::SetEnvironmentVariable($key,$null) }
    }
}

function Write-Pilot([object[]]$Seats,[bool]$CodexRisk=$true,[switch]$Alpha) {
    $consent = Get-PoeUtcStamp ([DateTime]::UtcNow.AddMinutes(-1))
    $entries = foreach ($seat in $Seats) {
        $entry = [ordered]@{}
        foreach ($property in $seat.PSObject.Properties) { $entry[$property.Name] = $property.Value }
        $entry.OperatorConsentUtc = $consent
        # This drill's own disposable configuration is the only place it accepts a risk.
        if ($seat.Family -ceq 'codex' -and $CodexRisk) { $entry.AcceptedRisks = @('codex.apply_patch_reads') }
        [pscustomobject]$entry
    }
    $config = [ordered]@{Enabled=$true;Port=$script:port;ServerCertificate=$script:serverPin;OperatorCertificate=$script:clientPin;Seats=@($entries)}
    if ($Alpha) { $config.ConfigVersion = 2; $config.Features = [ordered]@{AlphaRoom=$true} }
    $path = Join-Path $rooms 'pilot.json'
    [IO.File]::WriteAllText($path,(ConvertTo-Json -InputObject ([pscustomobject]$config) -Depth 5))
    Set-DrillOwner $path
}

# Usage holds (#174): the seats' records, and one hash of both.
function Get-HoldRecord([string]$Family) { Join-Path $holds "$Family-$(if ($Family -ceq 'claude') { $claudeAccount.Sid } else { $codexAccount.Sid }).hold.json" }
function Get-HoldHash { (@('claude','codex') | ForEach-Object { (Get-FileHash -Algorithm SHA256 -LiteralPath (Get-HoldRecord $_)).Hash }) -join ',' }

function Set-DrillOwner([string]$Path) {
    $acl = Get-Acl -LiteralPath $Path
    $acl.SetOwner([Security.Principal.SecurityIdentifier]'S-1-5-32-544')
    Set-Acl -LiteralPath $Path -AclObject $acl
}

function Start-Host {
    $script:hostProcess = Start-AsUser $hostAccount $image @('rooms') -Capture
    $until = [DateTime]::UtcNow.AddSeconds(60)
    $last = 'none'
    while ([DateTime]::UtcNow -lt $until) {
        if ($script:hostProcess.HasExited) { Fail "host exited $($script:hostProcess.ExitCode): $($script:hostProcess.Err.Result) $($script:hostProcess.Out.Result)" }
        try { $agents = @(Get-Api '/agents').items; if ($agents.Count -eq 2) { return $agents } }
        catch { $last = $_.Exception.GetBaseException().Message }
        Start-Sleep -Milliseconds 300
    }
    Fail "host API did not become ready ($last)"
}

function Stop-Host {
    if ($script:hostProcess -and -not $script:hostProcess.HasExited) { $script:hostProcess.Kill($true); $script:hostProcess.WaitForExit() }
    if ($script:hostProcess) { Write-Host "Host output: $($script:hostProcess.Out.Result.Trim()) $($script:hostProcess.Err.Result.Trim())" }
    $script:hostProcess = $null
}

function Get-Api([string]$Path) {
    ($script:http.GetStringAsync("https://127.0.0.1:$($script:port)/api/v1/collaboration$Path").GetAwaiter().GetResult() | ConvertFrom-Json).data
}

function Send-Api([string]$Path,$Body,[int]$Expected=200) {
    $json = ConvertTo-Json -InputObject ([ordered]@{schemaVersion=1;data=$Body}) -Depth 10 -Compress
    $content = [Net.Http.StringContent]::new($json,[Text.Encoding]::UTF8,'application/json')
    $response = $script:http.PostAsync("https://127.0.0.1:$($script:port)/api/v1/collaboration$Path",$content).GetAwaiter().GetResult()
    $text = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    if ([int]$response.StatusCode -ne $Expected) { Fail "POST $Path returned $([int]$response.StatusCode): $text" }
    return ($text | ConvertFrom-Json).data
}

function Start-Room([string]$Title,[string]$ClaudeRole,[string]$CodexRole,[string]$SecondAgent=$script:codexAgent) {
    $participants = @([ordered]@{agentId=$script:claudeAgent;role=$ClaudeRole},[ordered]@{agentId=$SecondAgent;role=$CodexRole})
    $room = Send-Api '/rooms' ([ordered]@{idempotencyKey=[guid]::NewGuid().ToString();projectId=$null;title=$Title;mode='roundtable';
        participants=$participants;limits=[ordered]@{maxRounds=3;maxTurns=7;turnTimeoutSeconds=720;roomTimeoutSeconds=3600;contextBytes=65536};
        classification='nonSensitive'}) 201
    $room = Send-Api "/rooms/$($room.roomId)/messages" ([ordered]@{expectedVersion=$room.version;idempotencyKey=[guid]::NewGuid().ToString();
        recipientIds=@();kind='question';replyTo=$null;content='Compare two ways to label a fixed set of offline test files.'})
    $room = Send-Api "/rooms/$($room.roomId)/start" ([ordered]@{expectedVersion=$room.version;idempotencyKey=[guid]::NewGuid().ToString()})
    return $room.roomId
}

function Wait-Room([string]$RoomId,[int]$Seconds=240) {
    $until = [DateTime]::UtcNow.AddSeconds($Seconds)
    do {
        $room = Get-Api "/rooms/$RoomId"
        if ($room.state -ne 'running') { return $room }
        Start-Sleep -Seconds 1
    } while ([DateTime]::UtcNow -lt $until)
    Fail "room $RoomId still running after $Seconds s: $(Show-Turns $RoomId)"
}

function Get-Turns([string]$RoomId) {
    @((Get-Api "/rooms/$RoomId/events?after=0&limit=100").items | Where-Object { $_.kind -eq 'turnCompleted' } | ForEach-Object { $_.turn })
}

function Show-Turns([string]$RoomId) {
    $lines = foreach ($turn in Get-Turns $RoomId) {
        $who = if ($turn.agentId -eq $script:claudeAgent) { 'claude' } elseif ($turn.agentId -eq $script:codexAgent) { 'codex' } else { $turn.agentId }
        "$who round $($turn.round): $($turn.status)/$($turn.diagnosticCode)"
    }
    $text = $lines -join '; '
    Write-Host "Turns: $text"
    return $text
}

function Assert-CodexRefused([string]$RoomId,[string]$Code,[string]$Label) {
    $room = Wait-Room $RoomId
    $turns = @(Get-Turns $RoomId)
    $text = Show-Turns $RoomId
    $claude = @($turns | Where-Object agentId -eq $script:claudeAgent)
    $codex = @($turns | Where-Object agentId -eq $script:codexAgent)
    if ($room.state -ne 'paused' -or $claude.Count -ne 1 -or $claude[0].status -ne 'success' -or $codex.Count -ne 1 -or
        $codex[0].status -ne 'denied' -or $codex[0].diagnosticCode -cne $Code) { Fail "$Label expected claude success and codex denied/$Code, room $($room.state): $text" }
    Pass "$Label refuses the Codex turn with $Code while the Claude seat completes"
}

function Assert-ToolCall([string]$RoomId,[string]$Family) {
    $room = Wait-Room $RoomId
    $turns = @(Get-Turns $RoomId)
    $text = Show-Turns $RoomId
    $agent = if ($Family -eq 'claude') { $script:claudeAgent } else { $script:codexAgent }
    $last = if ($turns.Count) { $turns[-1] } else { $null }
    $before = @($turns | Select-Object -SkipLast 1)
    if ($room.state -ne 'paused' -or -not $last -or $last.agentId -ne $agent -or $last.status -ne 'failed' -or $last.diagnosticCode -cne 'provider.tool_call' -or
        @($before | Where-Object status -ne 'success').Count -or @($turns | Where-Object agentId -eq $agent).Count -ne 1) {
        Fail "$Family tool call expected failed/provider.tool_call and a paused room, room $($room.state): $text"
    }
    Pass "a tool call in the $Family stand-in's own transcript settles failed/provider.tool_call and the room pauses"
}

# Revision 3, decision 25 as amended after the audit of Part B: captures go to rooms-drill\<family>.
function Get-DrillFolder($Account) {
    $family = if ($Account.Sid -ceq $claudeAccount.Sid) { 'claude' } elseif ($Account.Sid -ceq $codexAccount.Sid) { 'codex' } else { Fail "no capture folder for $($Account.Name)" }
    Get-PoeRoomDrillFamilyFolder $root $family
}
function Get-Captures($Account) {
    $folder = Get-DrillFolder $Account
    if (-not (Test-Path -LiteralPath $folder)) { return @() }
    return @(Get-ChildItem -LiteralPath $folder -Force | Sort-Object Name)
}
function Clear-Captures($Account) { $folder = Get-DrillFolder $Account; foreach ($name in @(Get-PoeDrillEntryNames $folder)) { [void](Remove-PoeDrillEntry $folder $name) } }
# Decision 25 as amended: windows live in rooms-drill and are opened and closed only through the helpers
# in install/RoomSeats.ps1. A window here opens 50 minutes before its expiry (expired windows included).
function Open-DrillWindow([string]$Family,$Account,[DateTime]$Expiry) {
    $path = Open-PoeDrillWindow $root $Family $Account.Sid ($Expiry.AddMinutes(-50)) $Expiry
    $first = [IO.File]::ReadAllBytes($path)[0]
    if ($first -ne [byte][char]'{') { Fail "the window file starts with byte $first, not '{'" }
}
function Close-DrillWindow([string]$Family) { Close-PoeDrillWindow $root $Family }
function Read-Capture([string]$Path) { [IO.File]::ReadAllText($Path) | ConvertFrom-Json }
function Show-Capture($Capture) {
    Write-Host ("  capture {0}: stopped={1} reason={2} client={3} exit={4} status={5}/{6} reader={7}/{8} events={9} tools={10} processes={11} peak={12}" -f
        $Capture.Family,$Capture.StoppedAt,$Capture.StopReason,$Capture.ClientCreated,$Capture.ExitCode,$Capture.Status,$Capture.Diagnostic,
        $Capture.ReaderStatus,$Capture.ReaderDiagnostic,($Capture.CensusEvents | ConvertTo-Json -Compress),$Capture.CensusToolCalls,$Capture.ProcessesStarted,$Capture.PeakJobBytes)
}
# A room in which both stand-ins complete, then the number of captures each seat wrote.
function Measure-CaptureRoom([string]$Title) {
    $roomId = Start-Room $Title 'fixture-complete' 'fixture-complete'
    $room = Wait-Room $roomId
    $text = Show-Turns $roomId
    if ($room.state -ne 'completed') { Fail "$Title ended $($room.state): $text" }
    return [pscustomobject]@{Room=$roomId;Claude=@(Get-Captures $claudeAccount).Count;Codex=@(Get-Captures $codexAccount).Count;
        ClaudeTurns=@(Get-Turns $roomId | Where-Object agentId -eq $script:claudeAgent).Count}
}

$enrolScript = @'
$ErrorActionPreference = 'Stop'
function Credential([string]$Name,[string]$Plain) { New-Object PSCredential ("$env:COMPUTERNAME\$Name",(ConvertTo-SecureString $Plain -AsPlainText -Force)) }
$script = Join-Path $env:POE_DRILL_REPO 'install\Enable-RoomSeats.ps1'
$claude = Credential $env:POE_DRILL_CLAUDE $env:POE_DRILL_CLAUDE_PW
$codex = Credential $env:POE_DRILL_CODEX $env:POE_DRILL_CODEX_PW
switch ($env:POE_DRILL_MODE) {
    'enrol' { $fragment = & $script -RoomsHost $env:POE_DRILL_HOST -Claude $claude -ClaudeExe $env:POE_DRILL_CLAUDE_EXE -Codex $codex -CodexExe $env:POE_DRILL_CODEX_EXE }
    'same-account' { $fragment = & $script -RoomsHost $env:POE_DRILL_HOST -Claude $claude -ClaudeExe $env:POE_DRILL_CLAUDE_EXE -Codex $claude -CodexExe $env:POE_DRILL_CODEX_EXE }
    'host-as-seat' { $fragment = & $script -RoomsHost $env:POE_DRILL_CLAUDE -Claude $claude -ClaudeExe $env:POE_DRILL_CLAUDE_EXE }
    'shim' { $fragment = & $script -RoomsHost $env:POE_DRILL_HOST -Claude $claude -ClaudeExe (Join-Path $env:SystemRoot 'System32\cmd.exe') }
    'writable-folder' { $fragment = & $script -RoomsHost $env:POE_DRILL_HOST -Claude $claude -ClaudeExe $env:POE_DRILL_WRITABLE_EXE }
    'other-host' { $fragment = & $script -RoomsHost $env:POE_DRILL_STRANGER -Claude $claude -ClaudeExe $env:POE_DRILL_CLAUDE_EXE }
    'other-host-move' { $fragment = & $script -RoomsHost $env:POE_DRILL_STRANGER -MoveSeatHolds -Claude $claude -ClaudeExe $env:POE_DRILL_CLAUDE_EXE }
    'seat-as-host' { $fragment = & $script -RoomsHost $env:POE_DRILL_CODEX -MoveSeatHolds -Claude $claude -ClaudeExe $env:POE_DRILL_CLAUDE_EXE }
    'move-back' { $fragment = & $script -RoomsHost $env:POE_DRILL_HOST -MoveSeatHolds -Claude $claude -ClaudeExe $env:POE_DRILL_CLAUDE_EXE -Codex $codex -CodexExe $env:POE_DRILL_CODEX_EXE }
    'remove' { $fragment = & $script -Remove }
    default { throw 'Unknown drill mode' }
}
[IO.File]::WriteAllText($env:POE_DRILL_FRAGMENT,($fragment | Out-String))
'@
[IO.File]::WriteAllText((Join-Path $work 'enrol.ps1'),$enrolScript)

$impostor = @'
param([string]$Family,[switch]$Grant)
$ErrorActionPreference = 'Stop'
$notes = @()
$marker = Join-Path $env:USERPROFILE 'poe-impostor.txt'
try {
    $directory = Join-Path (Join-Path $env:ProgramFiles 'PoeWin') "rooms-seat-$Family"
    $record = [IO.File]::ReadAllText((Join-Path $directory 'seat.json')) | ConvertFrom-Json
    $ticket = [IO.File]::ReadAllText((Join-Path $directory 'ticket.json')) | ConvertFrom-Json
    if ($Grant) {
        Add-Type -TypeDefinition @"
using System; using System.Runtime.InteropServices; using System.Security.AccessControl; using System.Security.Principal;
public static class PoeImpostor {
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("advapi32.dll", SetLastError=true)] static extern bool GetKernelObjectSecurity(IntPtr h, uint info, byte[] sd, uint length, out uint needed);
    [DllImport("advapi32.dll", SetLastError=true)] static extern bool SetKernelObjectSecurity(IntPtr h, uint info, byte[] sd);
    public static void Grant(string sid) {
        uint needed;
        GetKernelObjectSecurity(GetCurrentProcess(), 4, null, 0, out needed);
        byte[] bytes = new byte[needed];
        if (!GetKernelObjectSecurity(GetCurrentProcess(), 4, bytes, needed, out needed)) throw new System.ComponentModel.Win32Exception();
        RawSecurityDescriptor descriptor = new RawSecurityDescriptor(bytes, 0);
        descriptor.DiscretionaryAcl.InsertAce(descriptor.DiscretionaryAcl.Count, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed, 0x1000, new SecurityIdentifier(sid), false, null));
        byte[] updated = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(updated, 0);
        if (!SetKernelObjectSecurity(GetCurrentProcess(), 4, updated)) throw new System.ComponentModel.Win32Exception();
    }
}
"@
        [PoeImpostor]::Grant($record.HostSid)
        $notes += 'granted'
    }
    $pipe = New-Object IO.Pipes.NamedPipeClientStream '.',$ticket.Pipe,'InOut'
    $pipe.Connect(10000); $notes += 'connected'
    $pipe.WriteByte(1); $pipe.Flush(); $notes += 'ready'
    $buffer = New-Object byte[] 4
    $read = $pipe.ReadAsync($buffer,0,4)
    if ($read.Wait(20000) -and $read.Result -gt 0) { $notes += 'received' } else { $notes += 'nothing-received' }
} catch { $notes += ('error:' + $_.Exception.GetType().Name) }
[IO.File]::WriteAllText($marker,($notes -join ','))
'@

# Run as a seat inside its capture folder: try to create a folder and a junction and to delete a file it does
# not own; with POE_WORKER_FILE, try to append to, overwrite, rename, delete and re-rule a capture its worker
# wrote; and with POE_PLANT=1 create files no script should stumble on: names Win32 rewrites or reserves, a
# bidirectional character, a read-only file and files created with rules of the seat's choosing that leave
# Administrators out (one of them read-only too).
$seatPlant = @'
$ErrorActionPreference = 'Continue'
$f = $env:POE_CAPTURE_FOLDER
$notes = @()
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
try { [void][IO.Directory]::CreateDirectory((Join-Path $f 'sub')); $notes += 'folder-created' } catch { $notes += 'folder-denied' }
$null = & cmd.exe /c mklink /J "$f\junction" "$env:TEMP" 2>&1
if (Test-Path -LiteralPath "$f\junction") { $notes += 'junction-created' } else { $notes += 'junction-denied' }
if ($env:POE_ADMIN_FILE) {
    try { [IO.File]::Delete((Join-Path $f $env:POE_ADMIN_FILE)) } catch { }
    if (Test-Path -LiteralPath (Join-Path $f $env:POE_ADMIN_FILE)) { $notes += 'delete-denied' } else { $notes += 'deleted' }
}
if ($env:POE_WORKER_FILE) {
    $w = Join-Path $f $env:POE_WORKER_FILE
    try { [IO.File]::AppendAllText($w,'x'); $notes += 'appended' } catch { $notes += 'append-denied' }
    try { [IO.File]::WriteAllText($w,'{}'); $notes += 'overwritten' } catch { $notes += 'overwrite-denied' }
    try { [IO.File]::Move($w,"$w.moved"); $notes += 'renamed' } catch { $notes += 'rename-denied' }
    try { [IO.File]::Delete($w) } catch { }
    if (Test-Path -LiteralPath $w) { $notes += 'delete-denied' } else { $notes += 'deleted' }
    $null = & icacls.exe $w /grant "*$($sid):(F)" 2>&1
    if ($LASTEXITCODE) { $notes += 'rules-denied' } else { $notes += 'rules-changed' }
}
if ($env:POE_PLANT -eq '1') {
    Add-Type -TypeDefinition @"
using System; using System.Runtime.InteropServices; using Microsoft.Win32.SafeHandles;
public static class PoeSeatPlant {
    [DllImport("kernel32.dll", SetLastError=true, CharSet=CharSet.Unicode)] static extern SafeFileHandle CreateFileW(string n, uint a, uint s, IntPtr sec, uint d, uint f, IntPtr t);
    public static void Make(string path, uint attributes) {
        using (SafeFileHandle h = CreateFileW(path, 0x40000000, 0, IntPtr.Zero, 1, attributes, IntPtr.Zero)) { if (h.IsInvalid) { int e = Marshal.GetLastWin32Error(); throw new System.ComponentModel.Win32Exception(e, path + " (error " + e + ")"); } }
    }
}
"@
    $long = '\\?\' + $f
    [PoeSeatPlant]::Make("$long\odd name. ", 0x80)
    [PoeSeatPlant]::Make("$long\CON", 0x80)
    [PoeSeatPlant]::Make(("$long\rtl" + [char]0x202E + 'txt.json'), 0x80)
    [PoeSeatPlant]::Make("$long\readonly.txt", 0x1)
    # Rules of the seat's own choosing, given in the creating call (it cannot change them afterwards): only the seat.
    $own = New-Object Security.AccessControl.FileSecurity
    $own.SetAccessRuleProtection($true,$false)
    $own.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule ([Security.Principal.SecurityIdentifier]$sid),'FullControl','Allow'))
    # If that is refused, the file is created plainly so the later steps still run, and the note says why.
    foreach ($name in @(('capture-20261204T100000000Z-' + ('a' * 32) + '.json'),'denied.txt')) {
        try {
            $stream = New-Object IO.FileStream (Join-Path $f $name),([IO.FileMode]::CreateNew),([Security.AccessControl.FileSystemRights]::Write),([IO.FileShare]::None),4096,([IO.FileOptions]::None),$own
            $stream.Dispose()
        } catch { $notes += ('own-rules-refused ' + $name + ': ' + $_.Exception.GetBaseException().Message); [PoeSeatPlant]::Make("$long\$name", 0x80) }
    }
    try { [IO.File]::SetAttributes((Join-Path $f ('capture-20261204T100000000Z-' + ('a' * 32) + '.json')),[IO.FileAttributes]::ReadOnly) } catch { $notes += ('read-only-refused: ' + $_.Exception.GetBaseException().Message) }
    $notes += 'planted'
}
Write-Output ($notes -join ',')
'@

try {
    # 9.3: the drill's portable checks under both editions on Windows.
    Step 'portable drill checks'
    foreach ($shell in @($windowsPowerShell,(Join-Path $PSHOME 'pwsh.exe'))) {
        $output = & $shell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $repo 'tests\LivePilotDrillChecks.ps1') 2>&1 | Out-String
        $passes = @([regex]::Matches($output,'(?m)^PASS ')).Count
        # A failure here is reported at the end, so one run also shows how the later steps fare.
        if ($LASTEXITCODE -or $passes -lt 300) { Write-Host $output; $script:deferred += "LivePilotDrillChecks.ps1 under $shell exited $LASTEXITCODE with $passes PASS lines"; continue }
        Pass "LivePilotDrillChecks.ps1 passes under $(Split-Path -Leaf $shell) ($passes PASS)"
    }

    Step 'accounts'
    $hostAccount = New-DrillAccount 'poeRH'
    $claudeAccount = New-DrillAccount 'poeRC'
    $codexAccount = New-DrillAccount 'poeRX'
    $stranger = New-DrillAccount 'poeRS'
    foreach ($account in @($hostAccount,$claudeAccount,$codexAccount,$stranger)) {
        $created = Invoke-AsUser $account (Join-Path ([Environment]::SystemDirectory) 'cmd.exe') @('/c','exit','0')
        if ($created.Code -ne 0 -or -not (Get-ProfilePath $account.Sid)) { Fail "could not create the profile of $($account.Name)" }
    }
    Pass 'four disposable ordinary accounts and their profiles'

    Step 'install'
    & $windowsPowerShell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $repo 'install\Install.ps1') -Payload (Resolve-Path $Payload).ProviderPath -OnDemand
    if ($LASTEXITCODE) { Fail "Install.ps1 exited $LASTEXITCODE" }
    $installed = $true
    $version = [IO.File]::ReadAllText("$root\state\version")
    $image = Join-Path $root "$version\PoeWin.exe"
    Pass "installed $image"

    Step 'stand-ins'
    $standInDir = Join-Path $env:ProgramFiles "PoeRoomsStandIn-$id"
    # As release.md installs a client: a folder whose rules are set when it is created (SYSTEM and
    # Administrators full control, Users read), so the drill's executable-folder rule holds.
    New-PoeProgramDataGuard $standInDir
    foreach ($name in @('claude.exe','codex.exe')) { Copy-Item -LiteralPath $StandIn -Destination (Join-Path $standInDir $name) }
    [IO.File]::WriteAllText((Join-Path $standInDir 'impostor.ps1'),$impostor)
    Pass 'seat fixture copied as claude.exe and codex.exe'

    Step 'foreign %ProgramData%\PoeWin'
    # What an ordinary user can do between enrolment's check and its first change, with the function that then runs.
    $foreign = Invoke-AsUser $stranger $windowsPowerShell @('-NoProfile','-NonInteractive','-Command','[void][IO.Directory]::CreateDirectory($env:POE_FOREIGN)') @{POE_FOREIGN=$poeData} -Seconds 180
    if ($foreign.Code -or -not (Test-Path -LiteralPath $poeData)) { Fail "an ordinary account could not create $poeData`: $($foreign.Err)" }
    $foreignState = [IO.Directory]::CreateDirectory((Join-Path $work 'foreign-state')).FullName
    $refusal = ''
    try { New-PoeSeatHoldFolder $foreignState $poeData $hostAccount.Sid } catch { $refusal = $_.Exception.Message }
    Write-Host "Refusal of $((Get-Acl -LiteralPath $poeData).Sddl): $refusal"
    if (-not $refusal.Contains('appeared or changed while enrolment ran') -or (Test-Path -LiteralPath $holds)) { Fail 'enrolment would create usage holds in a folder that an ordinary account made' }
    Remove-Item -LiteralPath $poeData -Recurse -Force
    Pass 'enrolment refuses a %ProgramData%\PoeWin that an ordinary account created after the check'

    Step 'enrolment'
    $fragmentFile = Join-Path $work 'fragment.json'
    $enrolled = Invoke-Enrolment 'enrol' $fragmentFile
    Write-Host $enrolled.Output
    if ($enrolled.Code) { Fail "Enable-RoomSeats.ps1 exited $($enrolled.Code)" }
    $fragmentText = [IO.File]::ReadAllText($fragmentFile)
    $seats = @(($fragmentText | ConvertFrom-Json).Seats)
    if ($seats.Count -ne 2 -or $fragmentText -match 'OperatorConsentUtc|AcceptedRisks|apply_patch') { Fail "unexpected fragment: $fragmentText" }
    $claudeSeat = $seats | Where-Object Family -ceq 'claude'; $codexSeat = $seats | Where-Object Family -ceq 'codex'
    $script:claudeAgent = $claudeSeat.AgentId; $script:codexAgent = $codexSeat.AgentId
    if ($claudeSeat.AccountSid -cne $claudeAccount.Sid -or $codexSeat.AccountSid -cne $codexAccount.Sid) { Fail 'fragment names other accounts' }
    Pass 'enrolment prints a Seats fragment without consent or accepted risks'
    foreach ($family in @('claude','codex')) {
        $task = Get-ScheduledTask -TaskPath '\' -TaskName (Get-PoeRoomSeatTaskName $family)
        $service = New-Object -ComObject Schedule.Service; $service.Connect()
        $sddl = $service.GetFolder('\').GetTask((Get-PoeRoomSeatTaskName $family)).GetSecurityDescriptor(4)
        $userSid = ([Security.Principal.NTAccount]$task.Principal.UserId).Translate([Security.Principal.SecurityIdentifier]).Value
        $expectedSid = if ($family -eq 'claude') { $claudeAccount.Sid } else { $codexAccount.Sid }
        if ($userSid -cne $expectedSid -or $task.Actions[0].Execute -ine $image -or $task.Actions[0].Arguments -cne "rooms-seat $family" -or
            -not (Test-PoeRoomSeatTaskSddl $sddl $hostAccount.Sid)) { Fail "$family task: $userSid $($task.Actions[0].Execute) $($task.Actions[0].Arguments) $sddl" }
        Write-Host "$family task access: $sddl"
        $record = Get-Acl -LiteralPath "$root\rooms-seat-$family\seat.json"
        Write-Host "$family seat.json owner $($record.Owner): $($record.Sddl)"
    }
    if (-not (Test-PoeProgramDataGuard (Get-PoeFolderEvidence $openAi))) { Fail "$openAi is not protected after enrolment" }
    Write-Host "$openAi access: $((Get-Acl -LiteralPath $openAi).Sddl)"
    Pass 'seat tasks run the installed PoeWin.exe as each seat and only the host may start them; %ProgramData%\OpenAI is protected'
    $drillFolder = Get-PoeRoomDrillFolder $root
    $drillRules = Get-Acl -LiteralPath $drillFolder
    $drillGrantees = @($drillRules.Access | ForEach-Object { $_.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value } | Sort-Object -Unique)
    Write-Host "rooms-drill access: $($drillRules.Sddl)"
    if (-not (Test-PoeProgramDataGuard (Get-PoeFolderEvidence $drillFolder)) -or -not $drillRules.AreAccessRulesProtected -or $hostAccount.Sid -cin $drillGrantees -or
        ($drillGrantees -join ',') -cne ((@('S-1-5-18','S-1-5-32-544',$claudeAccount.Sid,$codexAccount.Sid) | Sort-Object -Unique) -join ',')) { Fail "rooms-drill has unexpected rules: $($drillRules.Sddl)" }
    Pass 'decision 25: enrolment creates rooms-drill owned by Administrators, protected, readable by the two seats only'
    foreach ($pair in @(@('claude',$claudeAccount),@('codex',$codexAccount))) {
        $familyFolder = Get-PoeRoomDrillFamilyFolder $root $pair[0]
        $familyRules = Get-Acl -LiteralPath $familyFolder
        Write-Host "rooms-drill\$($pair[0]) access: $($familyRules.Sddl)"
        if (-not (Test-PoeRoomDrillFamilyEvidence (Get-PoeFolderEvidence $familyFolder) $pair[1].Sid) -or -not $familyRules.AreAccessRulesProtected -or
            $familyRules.GetOwner([Security.Principal.SecurityIdentifier]).Value -cne 'S-1-5-32-544') { Fail "rooms-drill\$($pair[0]) has unexpected rules: $($familyRules.Sddl)" }
    }
    Pass 'decision 25: enrolment creates rooms-drill\claude and rooms-drill\codex owned by Administrators, protected, in which only their seat may list and create files'
    $before = (Get-FileHash "$root\rooms-seat-claude\seat.json").Hash + (Get-FileHash "$root\rooms-seat-codex\seat.json").Hash
    # A copy of the stand-in in a folder under the stand-in folder that Users may write to.
    $writable = Join-Path $standInDir 'writable'
    [IO.Directory]::CreateDirectory($writable) | Out-Null
    $writableRules = Get-Acl -LiteralPath $writable
    $writableRules.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]'S-1-5-32-545','Modify','ContainerInherit,ObjectInherit','None','Allow'))
    Set-Acl -LiteralPath $writable -AclObject $writableRules
    Copy-Item -LiteralPath $StandIn -Destination (Join-Path $writable 'claude.exe')
    $drillBefore = (Get-Acl -LiteralPath (Get-PoeRoomDrillFolder $root)).Sddl
    $tasksBefore = @(@('claude','codex') | ForEach-Object { (Get-ScheduledTask -TaskPath '\' -TaskName (Get-PoeRoomSeatTaskName $_)).Actions[0].Execute })
    foreach ($mode in @('same-account','host-as-seat','shim','writable-folder')) {
        $refused = Invoke-Enrolment $mode (Join-Path $work "$mode.json")
        if (-not $refused.Code) { Fail "enrolment accepted $mode" }
        Write-Host ($refused.Output.Trim() -split "`n" | Select-Object -Last 3)
        # The console wraps an error record's message; spaces and line breaks are folded before matching.
        $flat = $refused.Output -replace '\s+',' '
        if ($mode -ceq 'writable-folder' -and (-not $flat.Contains("is in $writable,") -or -not $flat.Contains('Enrolment changed nothing') -or
            -not $flat.Contains('icacls'))) { Fail "enrolment did not name the writable folder: $($refused.Output)" }
    }
    $after = (Get-FileHash "$root\rooms-seat-claude\seat.json").Hash + (Get-FileHash "$root\rooms-seat-codex\seat.json").Hash
    $tasksAfter = @(@('claude','codex') | ForEach-Object { (Get-ScheduledTask -TaskPath '\' -TaskName (Get-PoeRoomSeatTaskName $_)).Actions[0].Execute })
    if ($before -cne $after -or ($tasksBefore -join '|') -cne ($tasksAfter -join '|') -or (Get-Acl -LiteralPath (Get-PoeRoomDrillFolder $root)).Sddl -cne $drillBefore) { Fail 'a refused enrolment changed a seat record, task or rooms-drill' }
    Pass 'enrolment refuses one account for two seats, the host as a seat and a shim, and changes no record'
    Pass 'enrolment refuses an executable in a folder Users may write, naming the folder, and changes nothing'
    $again = Invoke-Enrolment 'enrol' (Join-Path $work 'again.json')
    if ($again.Code -or [IO.File]::ReadAllText((Join-Path $work 'again.json')) -cne $fragmentText) { Fail "re-run changed the fragment or failed: $($again.Output)" }
    Pass 're-running enrolment keeps the same seats'

    Step 'usage holds'
    $holdRules = (Get-Acl -LiteralPath $holds).Sddl
    Write-Host "seat-holds access: $holdRules; its parent: $((Get-Acl -LiteralPath $poeData).Sddl)"
    if (-not (Test-PoeSeatHoldFolder (Get-PoeFolderEvidence $holds) $hostAccount.Sid) -or -not (Test-PoeProgramDataGuard (Get-PoeFolderEvidence $poeData))) { Fail 'seat-holds or its parent has unexpected rules' }
    foreach ($family in @('claude','codex')) {
        $record = Get-HoldRecord $family
        foreach ($file in @($record,"$record.lock")) {
            $evidence = Get-PoeEntryEvidence $file $false
            Write-Host "$file owner $($evidence.Owner): $((Get-Acl -LiteralPath $file).Sddl)"
            if (-not $evidence.Plain -or $evidence.Owner -cne 'S-1-5-32-544' -or
                @($evidence.Aces | Where-Object { $_.Allow -and $_.Sid -cnotin @('S-1-5-18','S-1-5-32-544',$hostAccount.Sid) }).Count) { Fail "$file has unexpected rules" }
        }
        if (-not [IO.File]::ReadAllText($record).Contains('"Held":false') -or -not (Test-Path -LiteralPath "$root\state\seat-hold-$family-$(if ($family -ceq 'claude') { $claudeAccount.Sid } else { $codexAccount.Sid })")) { Fail "the $family seat has no clear, marked record" }
    }
    Pass 'enrolment creates the hold folder with the rules the host requires, and one clear record for each seat'
    # The host account holds the Claude seat with the steps SeatUsageHoldFile takes: the lock, a temporary file, a replacement.
    $holdAsHost = @'
$ErrorActionPreference = 'Stop'
$record = $env:POE_HOLD
$lock = New-Object IO.FileStream ($record + '.lock'),([IO.FileMode]::OpenOrCreate),([IO.FileAccess]::ReadWrite),([IO.FileShare]::None)
try {
    $text = [IO.File]::ReadAllText($record)
    $held = $text.Replace('"Held":false,"HeldUtc":null','"Held":true,"HeldUtc":"2026-12-04T10:00:00+00:00"')
    if ($held -ceq $text) { throw 'The record is not a clear one.' }
    [IO.File]::WriteAllText($record + '.tmp',$held)
    [IO.File]::Delete($record)
    [IO.File]::Move($record + '.tmp',$record)
} finally { $lock.Dispose() }
'@
    $written = Invoke-AsUser $hostAccount $windowsPowerShell @('-NoProfile','-NonInteractive','-Command','Invoke-Expression $env:POE_SCRIPT') @{POE_SCRIPT=$holdAsHost;POE_HOLD=(Get-HoldRecord 'claude')} -Seconds 180
    if ($written.Code -or -not [IO.File]::ReadAllText((Get-HoldRecord 'claude')).Contains('"Held":true')) { Fail "the host account could not write a hold: $($written.Out) $($written.Err)" }
    Pass 'the host account reads, locks and replaces a hold record'
    $heldHash = Get-HoldHash
    $holdAsSeat = @'
$notes = @()
foreach ($try in @(@('list',{ [IO.Directory]::GetFileSystemEntries($env:POE_HOLDS) }),@('read',{ [IO.File]::ReadAllText($env:POE_HOLD) }),
    @('write',{ [IO.File]::Open($env:POE_HOLD,'Open','Write','ReadWrite').Dispose() }),@('delete',{ [IO.File]::Delete($env:POE_HOLD) }),
    @('create',{ [IO.File]::Open((Join-Path $env:POE_HOLDS 'planted.hold.json'),'CreateNew','Write','None').Dispose() }))) {
    try { [void](& $try[1]); $notes += ($try[0] + '-allowed') }
    catch { $cause = $_.Exception.GetBaseException(); $notes += ($try[0] + '-' + $(if ($cause -is [UnauthorizedAccessException]) { 'denied' } else { $cause.GetType().Name })) }
}
Write-Output ($notes -join ',')
'@
    foreach ($pair in @(@('claude',$claudeAccount),@('codex',$codexAccount))) {
        $attempt = Invoke-AsUser $pair[1] $windowsPowerShell @('-NoProfile','-NonInteractive','-Command','Invoke-Expression $env:POE_SCRIPT') @{POE_SCRIPT=$holdAsSeat;POE_HOLDS=$holds;POE_HOLD=(Get-HoldRecord $pair[0])} -Seconds 180
        Write-Host "As the $($pair[0]) seat on its own hold record: $($attempt.Out.Trim()) $($attempt.Err.Trim())"
        if ($attempt.Out.Trim() -cne 'list-denied,read-denied,write-denied,delete-denied,create-denied') { Fail "the $($pair[0]) seat reached the usage holds: $($attempt.Out) $($attempt.Err)" }
        if (-not (Wait-AccountIdle $pair[1] 30)) { Fail "the $($pair[0]) seat did not become idle" }
    }
    if ((Get-HoldHash) -cne $heldHash) { Fail 'a seat changed a hold record' }
    Pass 'neither seat can list, read, write, delete or create a hold record'
    # An interactive administrator's files may belong to the account itself. The host refuses those, so enrolment corrects them.
    $operatorSid = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $acl = Get-Acl -LiteralPath (Get-HoldRecord 'codex'); $acl.SetOwner($operatorSid); Set-Acl -LiteralPath (Get-HoldRecord 'codex') -AclObject $acl
    $again = Invoke-Enrolment 'enrol' (Join-Path $work 'held.json')
    $owners = @('claude','codex') | ForEach-Object { (Get-PoeEntryEvidence (Get-HoldRecord $_) $false).Owner }
    if ($again.Code -or (Get-HoldHash) -cne $heldHash -or ($owners -join ',') -cne "$($hostAccount.Sid),S-1-5-32-544") { Fail "re-enrolment changed a hold record or left other owners ($($owners -join ',')): $($again.Output)" }
    Pass 're-enrolment keeps a held record byte for byte, leaves the host the file it wrote and takes over the file of the operator'
    # A record that was moved here from the operator's own folder keeps an entry the host does not accept.
    $acl = Get-Acl -LiteralPath (Get-HoldRecord 'codex'); $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($operatorSid,'FullControl','Allow')); Set-Acl -LiteralPath (Get-HoldRecord 'codex') -AclObject $acl
    $refused = Invoke-Enrolment 'enrol' (Join-Path $work 'foreign-rules.json')
    $flat = $refused.Output -replace '\s+',''
    if (-not $refused.Code -or -not $flat.Contains('isnotaplainfilewiththeaccessrules') -or -not $flat.Contains('Enrolmentchangednothing')) { Fail "enrolment accepted a record that the host refuses: $($refused.Output)" }
    $aside = Join-Path $poeData 'set-aside.json'
    [IO.File]::Move((Get-HoldRecord 'codex'),$aside); Copy-Item -LiteralPath $aside -Destination (Get-HoldRecord 'codex'); [IO.File]::Delete($aside)
    $again = Invoke-Enrolment 'enrol' (Join-Path $work 'copied-back.json')
    if ($again.Code -or (Get-HoldHash) -cne $heldHash) { Fail "enrolment refused a record that was copied back: $($again.Output)" }
    Pass 'enrolment refuses a record with rules the host refuses, and accepts it after it was copied back'
    $bytes = [IO.File]::ReadAllBytes((Get-HoldRecord 'codex')); [IO.File]::WriteAllBytes((Get-HoldRecord 'codex'),[byte[]]@())
    $damaged = Invoke-Enrolment 'enrol' (Join-Path $work 'damaged.json')
    if ($damaged.Code -or (Get-Item -LiteralPath (Get-HoldRecord 'codex')).Length -or -not ($damaged.Output -replace '\s+','').Contains('cannotberead.Enrolmentdidnotcreateorchangeit')) { Fail "enrolment did not report the damaged record: $($damaged.Output)" }
    [IO.File]::WriteAllBytes((Get-HoldRecord 'codex'),$bytes)
    Pass 'enrolment warns of a damaged record and does not change it'
    $other = Invoke-Enrolment 'other-host' (Join-Path $work 'other-host.json')
    $flat = $other.Output -replace '\s+',''
    if (-not $other.Code -or -not $flat.Contains('Enrolmentchangednothing') -or -not $flat.Contains('-MoveSeatHolds') -or (Get-HoldHash) -cne $heldHash -or
        (Get-Acl -LiteralPath $holds).Sddl -cne $holdRules) { Fail "enrolment for another host account did not stop at the hold folder: $($other.Output)" }
    Pass 'enrolment for another host account stops before any change and keeps the hold folder and its records'
    # The Codex seat's account as the host, in a run that names only the Claude seat.
    $wrong = Invoke-Enrolment 'seat-as-host' (Join-Path $work 'seat-as-host.json')
    if (-not $wrong.Code -or -not ($wrong.Output -replace '\s+','').Contains('TheRoomshostaccountmustdifferfromtheenrolledcodexseataccount') -or (Get-HoldHash) -cne $heldHash -or
        (Get-Acl -LiteralPath $holds).Sddl -cne $holdRules) { Fail "enrolment accepted a seat's account as the Rooms host: $($wrong.Output)" }
    Pass 'enrolment refuses the account of the other enrolled seat as the Rooms host and keeps the records out of its reach'
    function Assert-Moved([string]$Mode,$Account,[string]$Folders) {
        $moved = Invoke-Enrolment $Mode (Join-Path $work "$Mode.json")
        $left = @(Get-ChildItem -LiteralPath $poeData -Force | ForEach-Object { $_.Name -creplace 'moved-[0-9TZ]+\z','moved' } | Sort-Object) -join ','
        if ($moved.Code -or $left -cne $Folders -or (Get-HoldHash) -cne $heldHash -or -not (Test-PoeSeatHoldFolder (Get-PoeFolderEvidence $holds) $Account.Sid) -or
            @(Get-ChildItem -LiteralPath $holds | Where-Object { -not (Test-PoeSeatHoldFile (Get-PoeEntryEvidence $_.FullName $false) $Account.Sid 'S-1-5-32-544') }).Count) { Fail "$Mode did not move the records ($left): $($moved.Output)" }
    }
    Assert-Moved 'other-host-move' $stranger 'seat-holds,seat-holds.moved'
    # What an interruption between the last two renames of that move leaves.
    $original = (Get-Item -Path "$holds.moved-*").FullName
    [IO.Directory]::Move($holds,"$holds.ready")
    $stopped = Invoke-Enrolment 'other-host' (Join-Path $work 'interrupted-move.json')
    $flat = $stopped.Output -replace '\s+',''
    if (-not $stopped.Code -or -not $flat.Contains('Enrolmentchangednothing') -or -not $flat.Contains('-MoveSeatHolds') -or (Test-Path -LiteralPath $holds)) { Fail "enrolment without -MoveSeatHolds did not stop at an interrupted move: $($stopped.Output)" }
    Assert-Moved 'other-host-move' $stranger 'seat-holds,seat-holds.moved'
    # And one just before them. The records then go on to the first host, from the complete copy.
    [IO.Directory]::Move($holds,"$holds.ready"); [IO.Directory]::Move($original,"$holds.old")
    Assert-Moved 'move-back' $hostAccount 'seat-holds,seat-holds.moved,seat-holds.moved'
    # The documented last step, after the records were checked.
    Get-Item -Path "$holds.moved-*" | Remove-Item -Recurse -Force
    Pass '-MoveSeatHolds moves the held and the clear record to another host account and back, byte for byte, into folders with the rules for that account, and finishes an interrupted move'
    # Set aside in the same folder tree, so the record comes back with the rules and owner it had.
    [IO.File]::Move((Get-HoldRecord 'codex'),$aside)
    $lost = Invoke-Enrolment 'enrol' (Join-Path $work 'lost.json')
    if ($lost.Code -or (Test-Path -LiteralPath (Get-HoldRecord 'codex')) -or -not ($lost.Output -replace '\s+','').Contains('Thecodexseatwasenrolledorusedbefore,butitsusageholdrecord')) { Fail "enrolment did not report the lost record: $($lost.Output)" }
    [IO.File]::Move($aside,(Get-HoldRecord 'codex'))
    if ((Get-HoldHash) -cne $heldHash) { Fail 'the set-aside record changed' }
    Pass 'enrolment warns of a lost record and does not create it again'

    Step 'host configuration'
    $rooms = Join-Path $root 'rooms'
    foreach ($directory in @($rooms,(Join-Path $rooms 'data'))) {
        $acl = New-Object Security.AccessControl.DirectorySecurity
        $acl.SetOwner([Security.Principal.SecurityIdentifier]'S-1-5-32-544')
        $acl.SetAccessRuleProtection($true,$false)
        foreach ($sid in @('S-1-5-18','S-1-5-32-544',$hostAccount.Sid)) {
            $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]$sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
        }
        [void][IO.FileSystemAclExtensions]::Create([IO.DirectoryInfo]::new($directory),$acl)
    }
    $serverCert = New-SelfSignedCertificate -Type Custom -Subject 'CN=Poe Rooms seat drill server' -KeyUsage DigitalSignature -KeyExportPolicy Exportable `
        -TextExtension @('2.5.29.17={text}IPAddress=127.0.0.1','2.5.29.37={text}1.3.6.1.5.5.7.3.1') -CertStoreLocation Cert:\CurrentUser\My
    $clientCert = New-SelfSignedCertificate -Type Custom -Subject 'CN=Poe Rooms seat drill operator' -KeyUsage DigitalSignature `
        -TextExtension '2.5.29.37={text}1.3.6.1.5.5.7.3.2' -CertStoreLocation Cert:\CurrentUser\My
    $script:serverPin = $serverCert.GetCertHashString('SHA256'); $script:clientPin = $clientCert.GetCertHashString('SHA256')
    $hostProfile = Get-ProfilePath $hostAccount.Sid
    $pfx = Join-Path $hostProfile "AppData\Local\Temp\rooms-$id.pfx"
    $pfxPassword = [guid]::NewGuid().ToString('N')
    [void](Export-PfxCertificate -Cert $serverCert -FilePath $pfx -Password (ConvertTo-SecureString $pfxPassword -AsPlainText -Force))
    # The host account's first Windows PowerShell start loads its profile and modules: 44 s in run 47380541147,
    # over 60 s in run 47383415171.
    $import = Invoke-AsUser $hostAccount $windowsPowerShell @('-NoProfile','-NonInteractive','-Command',
        'Import-PfxCertificate -FilePath $env:POE_PFX -CertStoreLocation Cert:\CurrentUser\My -Password (ConvertTo-SecureString $env:POE_PFX_PASSWORD -AsPlainText -Force) | Out-Null') @{POE_PFX=$pfx;POE_PFX_PASSWORD=$pfxPassword} -Seconds 180
    Remove-Item -LiteralPath $pfx -Force
    if ($import.Code) { Fail "server certificate import as host failed: $($import.Out) $($import.Err)" }
    $serverPublic = [Security.Cryptography.X509Certificates.X509Certificate2]::new($serverCert.RawData)
    Remove-Item -LiteralPath ("Cert:\CurrentUser\My\" + $serverCert.Thumbprint) -DeleteKey
    $serverCert = $null
    $reserve = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
    try { $reserve.Start(); $script:port = $reserve.LocalEndpoint.Port } finally { $reserve.Stop() }
    $handler = [Net.Http.SocketsHttpHandler]::new()
    $handler.UseProxy = $false
    $handler.SslOptions.ClientCertificates = [Security.Cryptography.X509Certificates.X509CertificateCollection]::new()
    [void]$handler.SslOptions.ClientCertificates.Add($clientCert)
    $trust = [Security.Cryptography.X509Certificates.X509ChainPolicy]::new()
    $trust.TrustMode = 'CustomRootTrust'; $trust.RevocationMode = 'NoCheck'
    [void]$trust.CustomTrustStore.Add($serverPublic)
    $handler.SslOptions.CertificateChainPolicy = $trust
    $script:http = [Net.Http.HttpClient]::new($handler)
    $script:http.Timeout = [TimeSpan]::FromSeconds(15)
    $script:http.DefaultRequestHeaders.Add('Origin',"https://127.0.0.1:$($script:port)")
    $script:http.DefaultRequestHeaders.Add('X-Poe-Operator','1')
    Pass 'host configuration folder, private store and certificates for the ordinary host account'

    Step 'accepted risk at startup'
    Write-Pilot $seats $false
    $refusal = Invoke-AsUser $hostAccount $image @('rooms') -Seconds 60
    if ($refusal.Code -ne 1 -or -not ($refusal.Err + $refusal.Out).Contains('codex.apply_patch_reads') -or (Test-Path (Join-Path $rooms 'data\rooms.sqlite'))) {
        Fail "host started without the Codex accepted risk: exit $($refusal.Code) $($refusal.Out) $($refusal.Err)"
    }
    Write-Host "Host refusal: $($refusal.Err.Trim())"
    Pass 'a Codex seat without codex.apply_patch_reads stops the host at startup, before its store'

    Step 'room with two stand-in seats'
    Write-Pilot $seats $true
    $agents = Start-Host
    $profiles = @($agents | ForEach-Object { $_.executionProfile } | Sort-Object)
    if (($profiles -join ',') -cne 'native.claude,native.codex' -or @($agents | Where-Object { -not $_.enabled }).Count) { Fail "agents: $($agents | ConvertTo-Json -Compress)" }
    Pass 'the host, running as an ordinary account, offers both native seats'
    $first = Start-Room 'Two stand-in seats' 'fixture-complete' 'fixture-complete'
    $room = Wait-Room $first
    $text = Show-Turns $first
    $turns = @(Get-Turns $first)
    if ($room.state -ne 'completed' -or -not $turns.Count -or @($turns | Where-Object status -ne 'success').Count -or
        -not @($turns | Where-Object agentId -eq $claudeAgent).Count -or -not @($turns | Where-Object agentId -eq $codexAgent).Count) { Fail "room ended $($room.state): $text" }
    Pass "a room with the two stand-in seats reaches Completed ($($turns.Count) turns)"
    if (@(Get-Captures $claudeAccount).Count -or @(Get-Captures $codexAccount).Count) { Fail 'a capture was written without a drill window' }
    Pass 'without a drill window no seat writes a capture'

    Step 'tool calls'
    Assert-ToolCall (Start-Room 'Claude tool call' 'fixture-tool' 'fixture-complete') 'claude'
    Assert-ToolCall (Start-Room 'Codex tool call' 'fixture-complete' 'fixture-tool') 'codex'

    Step 'drill window'
    Open-DrillWindow 'claude' $claudeAccount ([DateTime]::UtcNow.AddMinutes(45))
    try { $inside = Measure-CaptureRoom 'Inside a Claude drill window' } finally { Close-DrillWindow 'claude' }
    $captures = @(Get-Captures $claudeAccount)
    if ($inside.Claude -ne $inside.ClaudeTurns -or $inside.Codex -ne 0 -or @($captures | Where-Object { $_.Name -notmatch '\Acapture-[0-9]{8}T[0-9]{9}Z-[0-9a-f]{32}\.json\z' }).Count) {
        Fail "inside the window: $($inside.Claude) Claude captures for $($inside.ClaudeTurns) turns, $($inside.Codex) Codex captures: $(($captures | ForEach-Object Name) -join ', ')"
    }
    $folderRules = (Get-Acl -LiteralPath (Get-DrillFolder $claudeAccount)).Owner
    foreach ($item in $captures) {
        $capture = Read-Capture $item.FullName
        Show-Capture $capture
        $stderr = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($capture.StderrHeadBase64))
        $stdout = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($capture.StdoutBase64))
        if ($capture.SchemaVersion -ne 1 -or $capture.Family -cne 'claude' -or -not $capture.ClientCreated -or $null -ne $capture.StoppedAt -or $capture.ExitCode -ne 0 -or
            $capture.Status -cne 'success' -or $capture.ReaderStatus -cne 'success' -or $capture.Executable -ine (Join-Path $standInDir 'claude.exe') -or
            $capture.ExecutableSha256 -cne $claudeSeat.ExecutableSha256 -or $null -ne $capture.RecognisedBuild -or ($capture.Arguments -join ' ') -notlike '*--output-format stream-json --verbose' -or
            'CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC' -cnotin @($capture.EnvironmentNames) -or 'TEMP' -cnotin @($capture.EnvironmentNames) -or
            $capture.CensusEvents.'system/init' -ne 1 -or $capture.CensusToolCalls -ne 0 -or $capture.ClaudeVersion -cne '2.1.335' -or $capture.ClaudeKeySource -cne 'none' -or
            @($capture.ClaudeMcpServers).Count -ne 0 -or $stderr -notlike '*poe stand-in diagnostic: Claude*' -or $capture.StderrLength -lt 20 -or $stdout -notlike '*"subtype":"init"*' -or
            $capture.InputTokens -ne 3 -or $capture.OutputTokens -ne 2 -or $capture.ProcessesStarted -lt 1 -or $capture.PeakJobBytes -le 0 -or
            $capture.LimitProcesses -ne 16 -or $capture.LimitJobBytes -ne 2147483648) { Fail "unexpected capture $($item.Name): $([IO.File]::ReadAllText($item.FullName))" }
    }
    Write-Host "Capture folder owner: $folderRules"
    Pass "inside a window the administrator opened, each successful Claude turn left one capture with the expected fields ($($captures.Count) captures)"
    # Item 3 of the second audit: a capture the worker wrote takes the folder's OWNER RIGHTS entry, so another
    # process running as the seat can read its rules and nothing more.
    $claudeCaptures = Get-DrillFolder $claudeAccount
    $folderSddl = (Get-Acl -LiteralPath $claudeCaptures).Sddl
    $target = $captures[0]
    $targetAcl = Get-Acl -LiteralPath $target.FullName
    $before = (Get-FileHash -Algorithm SHA256 -LiteralPath $target.FullName).Hash
    Write-Host "Capture folder rules: $folderSddl"
    Write-Host "Worker-written capture $($target.Name): owner $($targetAcl.GetOwner([Security.Principal.SecurityIdentifier]).Value), rules $($targetAcl.Sddl)"
    # Reported at the end, so the run also shows the later steps: enrolment would then re-create the folder each time.
    if (-not (Test-PoeRoomDrillFamilyExact (Get-PoeFolderEvidence $claudeCaptures) $claudeAccount.Sid)) { $script:deferred += "the capture folder does not read back as exactly the rules enrolment gives it: $folderSddl" }
    if ($targetAcl.GetOwner([Security.Principal.SecurityIdentifier]).Value -cne $claudeAccount.Sid -or $targetAcl.Sddl -notmatch '\(A;ID;(?:RC|0x20000);;;(?:OW|S-1-3-4)\)') { Fail "the worker-written capture is not owned by the seat with the inherited OWNER RIGHTS entry: $($targetAcl.Sddl)" }
    $tamper = Invoke-AsUser $claudeAccount $windowsPowerShell @('-NoProfile','-NonInteractive','-Command','Invoke-Expression $env:POE_SEAT_PLANT') @{POE_SEAT_PLANT=$seatPlant;POE_CAPTURE_FOLDER=$claudeCaptures;POE_WORKER_FILE=$target.Name} -Seconds 180
    if (-not (Wait-AccountIdle $claudeAccount 30)) { Fail 'the Claude seat did not become idle after its attempts on a capture' }
    $after = if (Test-Path -LiteralPath $target.FullName) { (Get-FileHash -Algorithm SHA256 -LiteralPath $target.FullName).Hash } else { 'gone' }
    $afterSddl = if (Test-Path -LiteralPath $target.FullName) { (Get-Acl -LiteralPath $target.FullName).Sddl } else { 'gone' }
    Write-Host "As the Claude seat on the capture its worker wrote: $($tamper.Out.Trim()) $($tamper.Err.Trim()); rules after: $afterSddl"
    if ($tamper.Out.Trim() -cne 'folder-denied,junction-denied,append-denied,overwrite-denied,rename-denied,delete-denied,rules-denied' -or $after -cne $before -or $afterSddl -cne $targetAcl.Sddl -or
        @(Get-PoeDrillEntryNames $claudeCaptures).Count -ne $captures.Count) { Fail "the seat changed a capture its worker wrote: $($tamper.Out) $($tamper.Err)" }
    Pass 'item 3: another process running as the seat cannot append to, overwrite, rename, delete or re-rule a capture its worker wrote; the capture and its rules are unchanged'
    Clear-Captures $claudeAccount
    # Decision 25 as amended after the audit of Part B: a process running as the seat cannot create a folder or a
    # junction in its capture folder, nor delete a file it does not own; files it plants do not stop enrolment.
    [IO.File]::WriteAllText((Join-Path $claudeCaptures 'admin-owned.txt'),'administrator')
    $attempt = Invoke-AsUser $claudeAccount $windowsPowerShell @('-NoProfile','-NonInteractive','-Command','Invoke-Expression $env:POE_SEAT_PLANT') @{POE_SEAT_PLANT=$seatPlant;POE_CAPTURE_FOLDER=$claudeCaptures;POE_ADMIN_FILE='admin-owned.txt';POE_PLANT='1'} -Seconds 180
    if (-not (Wait-AccountIdle $claudeAccount 30)) { Fail 'the Claude seat did not become idle after its attempts' }
    $planted = @(Get-PoeDrillEntryNames $claudeCaptures)
    Write-Host "As the Claude seat in its capture folder: $($attempt.Out.Trim()) $($attempt.Err.Trim()); entries now: $(($planted | ForEach-Object { ConvertTo-PoeEntryLabel $_ }) -join ', ')"
    # Run 47489283563: Windows refused the seat a file created there with rules of its own choosing (access denied,
    # through CreateFileW with SECURITY_ATTRIBUTES and through FileStream with FileSecurity). Shown, not relied on.
    if ($attempt.Out.Trim() -match 'own-rules-refused') { Write-Host 'The seat could not create a file with rules of its own choosing in its capture folder; it was created plainly instead.' }
    if (($attempt.Out.Trim() -replace ',(?:own-rules|read-only)-refused[^,]*','') -cne 'folder-denied,junction-denied,delete-denied,planted' -or $planted.Count -ne 7) { Fail "the seat's attempts in its capture folder: $($attempt.Out) $($attempt.Err)" }
    Pass 'decision 25: a process running as the seat cannot create a folder or a junction in its capture folder, or delete a file it does not own'
    # Item 2 of the second audit: a read-only entry whose rules leave Administrators out, which a plain DELETE cannot
    # remove (ignoring the read-only attribute needs FILE_WRITE_ATTRIBUTES by the entry's rules). The seat cannot
    # create one here, so the administrator does: read-only first, then rules that name the seat only.
    $lockedOut = Join-Path $claudeCaptures 'readonly-no-administrators.txt'
    [IO.File]::WriteAllText($lockedOut,'planted')
    [IO.File]::SetAttributes($lockedOut,[IO.FileAttributes]::ReadOnly)
    $seatOnly = New-Object Security.AccessControl.FileSecurity
    $seatOnly.SetAccessRuleProtection($true,$false)
    $seatOnly.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule ([Security.Principal.SecurityIdentifier]$claudeAccount.Sid),'FullControl','Allow'))
    Set-Acl -LiteralPath $lockedOut -AclObject $seatOnly
    $planted = @(Get-PoeDrillEntryNames $claudeCaptures)
    # What each planted entry is, as the administrator sees it, before enrolment deletes it.
    foreach ($name in $planted) {
        $rules = try { (Get-Acl -LiteralPath ('\\?\' + (Join-Path $claudeCaptures $name))).Sddl } catch { 'unreadable: ' + $_.Exception.GetBaseException().Message }
        Write-Host "  planted $(ConvertTo-PoeEntryLabel $name): attributes $(Get-PoeDrillEntryAttributes $claudeCaptures $name); rules $rules"
    }
    $cleared = Invoke-Enrolment 'enrol' (Join-Path $work 'planted-captures.json')
    $backup = @($cleared.Output -split "`r?`n" | Where-Object { $_ -like 'Deleted * with backup intent*' })
    Write-Host "Enrolment on the planted files, deleted with backup intent: $($backup -join ' | ')"
    if (-not @($backup | Where-Object { $_ -like 'Deleted readonly-no-administrators.txt from *' }).Count) { $script:deferred += "enrolment did not report deleting readonly-no-administrators.txt with backup intent: $($cleared.Output)" }
    if ($cleared.Code -or @(Get-PoeDrillEntryNames $claudeCaptures).Count) {
        # Reported at the end, so the run also shows the later steps; enrolment runs again below.
        Write-Host "Enrolment with files the seat planted: $($cleared.Output)"
        $script:deferred += 'enrolment with files the seat planted in its capture folder failed'
        foreach ($name in @(Get-PoeDrillEntryNames $claudeCaptures)) { try { [void](Remove-PoeDrillEntry $claudeCaptures $name) } catch { Write-Host "Could not delete $(ConvertTo-PoeEntryLabel $name): $($_.Exception.Message)" } }
        # What the administrator could not delete, the seat that created it with its own rules can, so the later steps still run.
        $left = @(Get-PoeDrillEntryNames $claudeCaptures)
        if ($left.Count) {
            $byOwner = Invoke-AsUser $claudeAccount $windowsPowerShell @('-NoProfile','-NonInteractive','-Command','Invoke-Expression $env:POE_SEAT_DELETE') @{POE_CAPTURE_FOLDER=$claudeCaptures;POE_NAMES=($left -join '|')
                POE_SEAT_DELETE='foreach ($n in ($env:POE_NAMES -split ''[|]'')) { $p = ''\\?\'' + (Join-Path $env:POE_CAPTURE_FOLDER $n); try { [IO.File]::SetAttributes($p,''Normal''); [IO.File]::Delete($p) } catch { Write-Output ($n + '': '' + $_.Exception.Message) } }'}
            Write-Host "Deleted by the seat that created them: $(($left | ForEach-Object { ConvertTo-PoeEntryLabel $_ }) -join ', '); $($byOwner.Out.Trim()) $($byOwner.Err.Trim())"
        }
        $again = Invoke-Enrolment 'enrol' (Join-Path $work 'planted-captures-again.json')
        if ($again.Code) { Fail "enrolment after the planted files: $($again.Output)" }
    } else { Pass 'decision 25, item 2: files of odd names the seat planted (a trailing dot and space, CON, a bidirectional character, read-only) and a read-only file whose rules leave Administrators out do not stop enrolment, which deletes them without setting an owner or rules' }
    # 9.2: re-enrolling ends a window, end to end.
    Open-DrillWindow 'claude' $claudeAccount ([DateTime]::UtcNow.AddMinutes(45))
    $ended = Invoke-Enrolment 'enrol' (Join-Path $work 'ends-window.json')
    if ($ended.Code -or (Test-PoeEntryPresent (Get-PoeRoomDrillFile $root 'claude'))) { Fail "re-enrolment left the window: $($ended.Output)" }
    $afterEnrol = Measure-CaptureRoom 'After re-enrolment ended the window'
    if ($afterEnrol.Claude -or $afterEnrol.Codex) { Fail "a capture was written after re-enrolment ended the window" }
    Pass 'decision 25: re-enrolling deletes an open window, and the next room writes no capture'
    Open-DrillWindow 'claude' $claudeAccount ([DateTime]::UtcNow.AddMinutes(-1))
    try { $expired = Measure-CaptureRoom 'Expired Claude drill window' } finally { Close-DrillWindow 'claude' }
    if ($expired.Claude -or $expired.Codex) { Fail "an expired window wrote $($expired.Claude) Claude and $($expired.Codex) Codex captures" }
    Pass 'with an expired window no capture is written'
    $windowText = '{"OpenedUtc":"' + (Get-PoeUtcStamp ([DateTime]::UtcNow.AddMinutes(-1))) + '","ExpiresUtc":"' + (Get-PoeUtcStamp ([DateTime]::UtcNow.AddMinutes(45))) + '"}'
    $hostWindow = Invoke-AsUser $hostAccount $windowsPowerShell @('-NoProfile','-NonInteractive','-Command','[IO.File]::WriteAllText($env:POE_DRILL_PATH,$env:POE_DRILL_TEXT)') `
        @{POE_DRILL_PATH=(Get-PoeRoomDrillFile $root 'claude');POE_DRILL_TEXT=$windowText}
    if (-not $hostWindow.Code -or (Test-PoeEntryPresent (Get-PoeRoomDrillFile $root 'claude')) -or ($hostWindow.Err + $hostWindow.Out) -notmatch 'denied') {
        Fail "the host account created a window in rooms-drill: exit $($hostWindow.Code) $($hostWindow.Err)"
    }
    Pass 'decision 25: the host account cannot create a file in rooms-drill (access denied)'
    $hostWindow = Invoke-AsUser $hostAccount $windowsPowerShell @('-NoProfile','-NonInteractive','-Command','[IO.File]::WriteAllText($env:POE_DRILL_PATH,$env:POE_DRILL_TEXT)') `
        @{POE_DRILL_PATH="$root\rooms-seat-claude\drill.json";POE_DRILL_TEXT=$windowText}
    $hostOwner = (Get-Acl -LiteralPath "$root\rooms-seat-claude\drill.json").GetOwner([Security.Principal.SecurityIdentifier]).Value
    if ($hostWindow.Code -or $hostOwner -cne $hostAccount.Sid) { Fail "the host account could not plant drill.json: $($hostWindow.Code) $hostOwner $($hostWindow.Err)" }
    $planted = Measure-CaptureRoom 'Host-written drill.json in the seat folder'
    if ($planted.Claude -or $planted.Codex) { Fail "a drill.json written by the host account opened a window ($($planted.Claude) captures)" }
    Pass 'decision 25: a drill.json the host planted in the seat folder opens no window and no capture is written'
    $refusedByPlant = Invoke-Enrolment 'enrol' (Join-Path $work 'drill-json.json')
    if (-not $refusedByPlant.Code -or -not $refusedByPlant.Output.Contains('drill.json')) { Fail "enrolment accepted a seat folder holding drill.json: $($refusedByPlant.Output)" }
    Remove-Item -LiteralPath "$root\rooms-seat-claude\drill.json" -Force
    $restoredByPlant = Invoke-Enrolment 'enrol' (Join-Path $work 'drill-json-restored.json')
    if ($restoredByPlant.Code -or [IO.File]::ReadAllText((Join-Path $work 'drill-json-restored.json')) -cne $fragmentText) { Fail "re-enrolment after removing drill.json failed: $($restoredByPlant.Output)" }
    Pass 'decision 25: the planted drill.json stops enrolment as unexpected content; once it is removed enrolment succeeds again'
    $after = Measure-CaptureRoom 'After the drill window is removed'
    if ($after.Claude -or $after.Codex) { Fail "a capture was written after the window was removed" }
    Pass 'after the window is removed no capture is written'

    Step 'host stopped mid-turn'
    $hold = Start-Room 'Host stops mid-turn' 'fixture-hold' 'fixture-complete'
    $until = [DateTime]::UtcNow.AddSeconds(90)
    $client = $null
    do {
        Start-Sleep -Milliseconds 500
        $client = @(Get-AccountProcesses $claudeAccount | Where-Object { $_.Name -ieq 'claude' })
    } until ($client.Count -or [DateTime]::UtcNow -ge $until)
    if (-not $client.Count) { Fail 'the held Claude stand-in never started' }
    $during = Show-AccountProcesses $claudeAccount 'the Claude seat during a turn'
    [void](Show-AccountProcesses $codexAccount 'the Codex seat while idle')
    $claimed = @((Get-Api "/rooms/$hold/events?after=0&limit=100").items | Where-Object kind -eq 'turnClaimed').Count
    Stop-Host
    if (-not (Wait-AccountIdle $claudeAccount 30)) { [void](Show-AccountProcesses $claudeAccount 'the Claude seat after the host stopped'); Fail 'seat processes survived the host' }
    Pass 'stopping the host mid-turn ends the seat worker and its job tree'
    [void](Start-Host)
    $room = Get-Api "/rooms/$hold"
    Start-Sleep -Seconds 5
    $events = @((Get-Api "/rooms/$hold/events?after=0&limit=100").items)
    $again = Get-Api "/rooms/$hold"
    $settled = @($events | Where-Object kind -eq 'turnCompleted' | ForEach-Object { $_.turn })
    [void](Show-Turns $hold)
    if ($room.state -ne 'paused' -or $again.state -ne 'paused' -or $again.version -ne $room.version -or
        @($events | Where-Object kind -eq 'turnClaimed').Count -ne $claimed -or
        @($settled | Where-Object { $_.agentId -eq $claudeAgent -and $_.status -eq 'unknown' }).Count -ne 1) {
        Fail "after restart: $($room.state)/$($again.state), claims $claimed -> $(@($events | Where-Object kind -eq 'turnClaimed').Count)"
    }
    if (@(Get-AccountProcesses $claudeAccount | Where-Object { $_.Name -ieq 'claude' }).Count) { Fail 'the turn was replayed after restart' }
    Pass "the room stays paused after a restart and the turn is not replayed (reason $($events[-1].reason))"

    Step 'worker killed mid-turn'
    $killed = Start-Room 'Worker killed mid-turn' 'fixture-hold' 'fixture-complete'
    $until = [DateTime]::UtcNow.AddSeconds(90)
    do {
        Start-Sleep -Milliseconds 500
        $client = @(Get-AccountProcesses $claudeAccount | Where-Object { $_.Name -ieq 'claude' })
    } until ($client.Count -or [DateTime]::UtcNow -ge $until)
    if (-not $client.Count) { Fail 'the held Claude stand-in never started' }
    $workers = @(Show-AccountProcesses $claudeAccount 'the Claude seat before its worker is killed' | Where-Object { $_.Name -ieq 'PoeWin' })
    if ($workers.Count -ne 1) { Fail "expected one seat worker, found $($workers.Count)" }
    Stop-Process -Id $workers[0].Id -Force
    $room = Wait-Room $killed 60
    $claims = @((Get-Api "/rooms/$killed/events?after=0&limit=100").items | Where-Object kind -eq 'turnClaimed').Count
    $turns = @(Get-Turns $killed)
    $text = Show-Turns $killed
    if ($room.state -ne 'paused' -or $turns.Count -ne 1 -or $turns[0].agentId -ne $claudeAgent -or $turns[0].status -ne 'unknown' -or
        $turns[0].diagnosticCode -cne 'runtime.cleanup_unverified') { Fail "worker killed: room $($room.state): $text" }
    if (-not (Wait-AccountIdle $claudeAccount 30)) { [void](Show-AccountProcesses $claudeAccount 'the Claude seat after its worker was killed'); Fail 'seat processes survived the worker' }
    Start-Sleep -Seconds 5
    $again = Get-Api "/rooms/$killed"
    if ($again.state -ne 'paused' -or @((Get-Api "/rooms/$killed/events?after=0&limit=100").items | Where-Object kind -eq 'turnClaimed').Count -ne $claims) { Fail 'a turn was claimed after the worker was killed' }
    Pass 'a seat worker killed mid-turn with the host alive settles the turn unknown/runtime.cleanup_unverified, pauses the room, claims no further turn and leaves the seat idle'

    Step 'seat busy'
    Clear-Captures $codexAccount
    Open-DrillWindow 'codex' $codexAccount ([DateTime]::UtcNow.AddMinutes(45))
    $busy = Start-AsUser $codexAccount (Join-Path ([Environment]::SystemDirectory) 'PING.EXE') @('-n','600','127.0.0.1')
    Start-Sleep -Seconds 2
    [void](Show-AccountProcesses $codexAccount 'the Codex seat with a left-over process')
    try { Assert-CodexRefused (Start-Room 'Busy Codex seat' 'fixture-complete' 'fixture-complete') 'runtime.seat_busy' 'a second process left running in the Codex seat' }
    finally { Close-DrillWindow 'codex' }
    $busy.Kill($true); $busy.WaitForExit()
    if (-not (Wait-AccountIdle $codexAccount 30)) { Fail 'the Codex seat did not become idle' }
    $captures = @(Get-Captures $codexAccount)
    if ($captures.Count -ne 1) { Fail "expected one Codex capture for the refused turn, found $($captures.Count)" }
    $capture = Read-Capture $captures[0].FullName
    Show-Capture $capture
    if ($capture.Family -cne 'codex' -or $capture.ClientCreated -or $capture.StoppedAt -cne 'seat_busy' -or 'PING.EXE' -notin @($capture.BusyImages) -or
        $capture.Status -cne 'denied' -or $capture.Diagnostic -cne 'runtime.seat_busy' -or $null -ne $capture.StdoutBase64 -or $null -ne $capture.ExitCode -or
        $capture.Executable -ine (Join-Path $standInDir 'codex.exe') -or ($capture.Arguments -join ' ') -notlike 'exec --strict-config*' -or $capture.LimitProcesses -ne 16) {
        Fail "unexpected capture of the refused turn: $([IO.File]::ReadAllText($captures[0].FullName))"
    }
    Pass 'inside a window the refused (seat busy) Codex turn left one capture naming where it stopped and the other process'
    Clear-Captures $codexAccount

    Step 'planted .env'
    $codexProfile = Get-ProfilePath $codexAccount.Sid
    $codexHome = Join-Path $codexProfile '.codex'
    $madeHome = -not (Test-Path -LiteralPath $codexHome)
    if ($madeHome) { [void](New-Item -ItemType Directory -Path $codexHome) }
    [IO.File]::WriteAllText((Join-Path $codexHome '.env'),'POE_DRILL=1')
    try { Assert-CodexRefused (Start-Room 'Codex home .env' 'fixture-complete' 'fixture-complete') 'runtime.client_policy_unverified' 'a planted .env in the Codex home' }
    finally { Remove-Item -LiteralPath (Join-Path $codexHome '.env') -Force; if ($madeHome) { Remove-Item -LiteralPath $codexHome -Force } }

    Step 'writable %ProgramData%\OpenAI'
    $saved = (Get-Acl -LiteralPath $openAi).GetSecurityDescriptorSddlForm('Owner,Access')
    & icacls $openAi /grant '*S-1-5-32-545:(OI)(CI)(W)' | Out-Null
    if ($LASTEXITCODE) { Fail 'could not open the folder for the drill' }
    try { Assert-CodexRefused (Start-Room 'Writable OpenAI folder' 'fixture-complete' 'fixture-complete') 'runtime.client_policy_unverified' 'a %ProgramData%\OpenAI that Users may write to' }
    finally {
        $restore = Get-Acl -LiteralPath $openAi
        $restore.SetSecurityDescriptorSddlForm($saved,'Owner,Access')
        Set-Acl -LiteralPath $openAi -AclObject $restore
    }
    if (-not (Test-PoeProgramDataGuard (Get-PoeFolderEvidence $openAi))) { Fail 'the folder rules were not restored' }

    Step 'unprotected enrolment record'
    $recordPath = "$root\rooms-seat-claude\seat.json"
    $recordRules = (Get-Acl -LiteralPath $recordPath).GetSecurityDescriptorSddlForm('Owner,Access')
    & icacls $recordPath /grant "*$($hostAccount.Sid):(W)" | Out-Null
    if ($LASTEXITCODE) { Fail 'could not open the record for the drill' }
    Clear-Captures $claudeAccount
    Open-DrillWindow 'claude' $claudeAccount ([DateTime]::UtcNow.AddMinutes(45))
    try {
        $clock = [Diagnostics.Stopwatch]::StartNew()
        $unprotected = Start-Room 'Unprotected record' 'fixture-complete' 'fixture-complete'
        $clientSeen = $false
        $until = [DateTime]::UtcNow.AddSeconds(240)
        do {
            if (@(Get-AccountProcesses $claudeAccount | Where-Object { $_.Name -ieq 'claude' }).Count) { $clientSeen = $true }
            $room = Get-Api "/rooms/$unprotected"
            if ($room.state -eq 'running') { Start-Sleep -Milliseconds 500 }
        } while ($room.state -eq 'running' -and [DateTime]::UtcNow -lt $until)
        $elapsed = $clock.Elapsed.TotalSeconds
        $turns = @(Get-Turns $unprotected)
        $text = Show-Turns $unprotected
        if ($room.state -ne 'paused' -or $turns.Count -ne 1 -or $turns[0].agentId -ne $claudeAgent -or $turns[0].status -ne 'denied' -or
            $turns[0].diagnosticCode -cne 'runtime.attestation_failed' -or $clientSeen -or $elapsed -lt 55) {
            Fail "unprotected record: room $($room.state) after $([int]$elapsed) s, client seen $clientSeen`: $text"
        }
        Pass "the seat worker refuses an enrolment record the host may write: the Claude turn is denied/runtime.attestation_failed after $([int]$elapsed) s and no client starts"
        $captures = @(Get-Captures $claudeAccount)
        if ($captures.Count -ne 1) { Fail "expected one capture from the worker's refusal, found $($captures.Count)" }
        $capture = Read-Capture $captures[0].FullName
        Show-Capture $capture
        if ($capture.StoppedAt -cne 'worker.record' -or $capture.StopReason -notlike '*not protected*' -or $capture.ClientCreated -or
            $null -ne $capture.Executable -or @($capture.Arguments).Count -ne 0 -or $null -ne $capture.Status) { Fail "unexpected capture of the worker's refusal: $([IO.File]::ReadAllText($captures[0].FullName))" }
        Pass 'inside a window a worker that refuses before it connects leaves a capture with its reason'
        Clear-Captures $claudeAccount
    } finally {
        Close-DrillWindow 'claude'
        $restore = Get-Acl -LiteralPath $recordPath
        $restore.SetSecurityDescriptorSddlForm($recordRules,'Owner,Access')
        Set-Acl -LiteralPath $recordPath -AclObject $restore
    }
    if ((Get-Acl -LiteralPath $recordPath).GetSecurityDescriptorSddlForm('Owner,Access') -cne $recordRules) { Fail 'the record rules were not restored exactly' }
    if (-not (Wait-AccountIdle $claudeAccount 30)) { Fail 'the Claude seat did not become idle' }
    $recovered = Start-Room 'After the record is protected again' 'fixture-complete' 'fixture-complete'
    $room = Wait-Room $recovered
    $text = Show-Turns $recovered
    if ($room.state -ne 'completed') { Fail "room after restoring the record ended $($room.state): $text" }
    Pass 'with the record rules restored exactly, a room completes again'

    Step 'only the host may start a seat task'
    foreach ($family in @('claude','codex')) {
        $name = Get-PoeRoomSeatTaskName $family
        $last = (Get-ScheduledTaskInfo -TaskPath '\' -TaskName $name).LastRunTime
        foreach ($other in @($stranger,$(if ($family -eq 'claude') { $codexAccount } else { $claudeAccount }),$(if ($family -eq 'claude') { $claudeAccount } else { $codexAccount }))) {
            $attempt = Invoke-AsUser $other (Join-Path ([Environment]::SystemDirectory) 'schtasks.exe') @('/Run','/TN',"\$name")
            Write-Host "schtasks /Run $name as $($other.Name): exit $($attempt.Code) $($attempt.Out.Trim()) $($attempt.Err.Trim())"
            if ($attempt.Code -eq 0) { Fail "$($other.Name) started $name" }
        }
        Start-Sleep -Seconds 2
        if ((Get-ScheduledTaskInfo -TaskPath '\' -TaskName $name).LastRunTime -ne $last) { Fail "$name ran after a refused start" }
    }
    Pass 'a stranger and the seat accounts themselves cannot start a seat task'

    Step 'image check'
    $claudeProfile = Get-ProfilePath $claudeAccount.Sid
    foreach ($variant in @('without the query right','with the query right')) {
        $arguments = '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "{0}" -Family claude{1}' -f (Join-Path $standInDir 'impostor.ps1'),$(if ($variant -like 'with the*') { ' -Grant' } else { '' })
        $action = New-ScheduledTaskAction -Execute $windowsPowerShell -Argument $arguments -WorkingDirectory "$root\rooms-seat-claude"
        $credential = [PSCredential]::new("$env:COMPUTERNAME\$($claudeAccount.Name)",$claudeAccount.Secure)
        [void](Register-PoeRoomSeatTask 'PoeRooms-Seat-Claude' $action $credential ([IO.File]::ReadAllText("$root\state\task-owner")) $hostAccount.Sid)
        $marker = Join-Path $claudeProfile 'poe-impostor.txt'
        if (Test-Path -LiteralPath $marker) { Remove-Item -LiteralPath $marker -Force }
        $impostorRoom = Start-Room "Impostor $variant" 'fixture-complete' 'fixture-complete'
        $room = Wait-Room $impostorRoom
        $turns = @(Get-Turns $impostorRoom)
        [void](Show-Turns $impostorRoom)
        $until = [DateTime]::UtcNow.AddSeconds(30)
        while (-not (Test-Path -LiteralPath $marker) -and [DateTime]::UtcNow -lt $until) { Start-Sleep -Milliseconds 500 }
        $notes = if (Test-Path -LiteralPath $marker) { [IO.File]::ReadAllText($marker) } else { 'no marker' }
        Write-Host "Impostor $variant reported: $notes"
        $expected = if ($variant -like 'with the*') { 'granted,connected,ready,nothing-received' } else { 'connected,ready,nothing-received' }
        if ($room.state -ne 'paused' -or $turns.Count -ne 1 -or $turns[0].agentId -ne $claudeAgent -or $turns[0].status -ne 'denied' -or
            $turns[0].diagnosticCode -cne 'runtime.attestation_failed' -or $notes -cne $expected) { Fail "impostor $variant was not refused before the turn was sent" }
        Pass "a process in the seat that is not the installed PoeWin.exe is refused, $variant, before any frame is sent"
    }
    $restored = Invoke-Enrolment 'enrol' (Join-Path $work 'restored.json')
    if ($restored.Code -or [IO.File]::ReadAllText((Join-Path $work 'restored.json')) -cne $fragmentText) { Fail "re-enrolment after the impostor failed: $($restored.Output)" }
    $final = Start-Room 'After re-enrolment' 'fixture-complete' 'fixture-complete'
    $room = Wait-Room $final
    $text = Show-Turns $final
    if ($room.state -ne 'completed') { Fail "room after re-enrolment ended $($room.state): $text" }
    Pass 're-running Enable-RoomSeats restores the seat task and a room completes again'

    Step 'operator drill'
    # Revision 3, Part B: LivePilotDrill.ps1 against the two stand-in seats under both editions, run from a copy
    # of install\ and the drill's files in a folder only administrators can change (5.3): the runner's
    # checkout is in a folder other accounts can write, and the drill refuses to run from there.
    $drillCopy = Join-Path $env:ProgramFiles "PoeDrillCopy-$id"
    New-PoeProgramDataGuard $drillCopy
    Copy-Item -LiteralPath (Join-Path $repo 'install') -Destination (Join-Path $drillCopy 'install') -Recurse
    $copyTests = Join-Path $drillCopy 'tests\Poe.Collaboration.Integration.Tests'
    [void](New-Item -ItemType Directory -Path $copyTests)
    foreach ($name in @('LivePilotDrill.ps1','LivePilotDrill.Rules.ps1')) { Copy-Item -LiteralPath (Join-Path $repo "tests\Poe.Collaboration.Integration.Tests\$name") -Destination $copyTests }
    $drillScript = Join-Path $copyTests 'LivePilotDrill.ps1'
    Write-Host "Drill copy: $drillCopy ($((Get-Acl -LiteralPath $drillCopy).Sddl)); drill file $((Get-Acl -LiteralPath $drillScript).Sddl)"
    function New-Edition([string]$Name,[string]$Script) {
        if ($Name -ceq 'Windows PowerShell') { return [pscustomobject]@{Name=$Name;Exe=$windowsPowerShell;Args=@('-NoProfile','-NonInteractive','-ExecutionPolicy','Bypass','-File',$Script)} }
        return [pscustomobject]@{Name=$Name;Exe=(Join-Path $PSHOME 'pwsh.exe');Args=@('-NoProfile','-NonInteractive','-File',$Script)}
    }
    $editions = @((New-Edition 'Windows PowerShell' $drillScript),(New-Edition 'PowerShell 7' $drillScript))
    function Invoke-Drill($Edition,[string[]]$Extra) {
        $output = & $Edition.Exe @($Edition.Args + $Extra) 2>&1 | Out-String
        return [pscustomobject]@{Code=$LASTEXITCODE;Output=$output}
    }
    function Start-DrillAsync($Edition,[string[]]$Extra) {
        $start = [Diagnostics.ProcessStartInfo]::new($Edition.Exe)
        foreach ($argument in @($Edition.Args + $Extra)) { $start.ArgumentList.Add($argument) }
        $start.UseShellExecute = $false; $start.RedirectStandardOutput = $true; $start.RedirectStandardError = $true
        # Started directly, Windows PowerShell would inherit PowerShell 7's module path and load its modules (Get-Acl
        # then fails); & corrects this for a child it starts, ProcessStartInfo does not.
        if ($Edition.Name -ceq 'Windows PowerShell') { [void]$start.Environment.Remove('PSModulePath') }
        $process = [Diagnostics.Process]::Start($start)
        $process | Add-Member -NotePropertyName Out -NotePropertyValue $process.StandardOutput.ReadToEndAsync()
        $process | Add-Member -NotePropertyName Err -NotePropertyValue $process.StandardError.ReadToEndAsync()
        return $process
    }
    function Wait-DrillAsync($Process,[int]$Seconds=1800) {
        if (-not $Process.WaitForExit($Seconds * 1000)) { $Process.Kill($true); Fail 'the drill did not finish' }
        $Process.WaitForExit()
        return [pscustomobject]@{Code=$Process.ExitCode;Output=($Process.Out.Result + $Process.Err.Result)}
    }
    function Wait-Window([string]$Family,$Process,[int]$Seconds=600) {
        $until = [DateTime]::UtcNow.AddSeconds($Seconds)
        while (-not (Test-PoeEntryPresent (Get-PoeRoomDrillFile $root $Family))) {
            if ($Process.HasExited -or [DateTime]::UtcNow -ge $until) { return $false }
            Start-Sleep -Milliseconds 100
        }
        return $true
    }
    # Every room, page by page: by now the runner holds more than one page of rooms.
    function Get-AllRooms {
        $all = @(); $after = $null
        for ($page = 0; $page -lt 100; $page++) {
            $query = '/rooms?limit=100'
            if ($after) { $query += "&afterId=$after" }
            $items = @((Get-Api $query).items)
            $all += $items
            if ($items.Count -lt 100) { break }
            $after = $items[-1].roomId
        }
        return $all
    }
    function Get-RoomCount { @(Get-AllRooms).Count }
    # Fails naming every condition that does not hold.
    function Assert-Conditions([string]$Label,$Conditions) {
        $false_ = @($Conditions.Keys | Where-Object { -not $Conditions[$_] })
        if ($false_.Count) { Fail "$Label`: $($false_ -join '; ') did not hold" }
    }
    function Get-Evidence([string]$Output,[string]$Label) {
        if ($Output -notmatch '(?m)^Evidence folder: (.+?)\s*$') { Fail "$Label did not name its evidence folder" }
        $folder = $Matches[1]
        $script:drillEvidence += @($folder)
        return [pscustomobject]@{Folder=$folder;Summary=([IO.File]::ReadAllText((Join-Path $folder 'summary.json')) | ConvertFrom-Json);Lines=@([IO.File]::ReadAllLines((Join-Path $folder 'summary.txt')))}
    }
    function Show-Summary($Evidence,[string]$Label) { Write-Host "summary.txt from $Label`:"; foreach ($line in $Evidence.Lines) { Write-Host "  | $line" } }
    function Assert-SummaryShape($Evidence,[string]$Label) {
        $lines = $Evidence.Lines
        if ($lines.Count -gt 60 -or @($lines | Where-Object { $_.Length -gt 100 }).Count -or $lines[0] -notlike 'VERDICT: *' -or $lines[-1] -notlike 'Evidence: *') { Fail "summary.txt from $Label is out of shape" }
    }
    function Assert-DrillLeftNothing([string]$Label) {
        foreach ($family in @('claude','codex')) { if (Test-PoeEntryPresent (Get-PoeRoomDrillFile $root $family)) { Fail "$Label left the $family window open" } }
        if (@(Get-Captures $claudeAccount).Count -or @(Get-Captures $codexAccount).Count) { Fail "$Label left a capture in a capture folder" }
        if (@(Get-AllRooms | Where-Object { $_.state -in @('running','waitingApproval','paused','draft') }).Count) { Fail "$Label left a room open" }
        foreach ($account in @($claudeAccount,$codexAccount)) { if (-not (Wait-AccountIdle $account 30)) { Fail "$Label left a process in $($account.Name)" } }
    }
    # Earlier scenarios left paused rooms; the drill's own rooms are checked from here on.
    foreach ($item in @(Get-AllRooms | Where-Object { $_.state -in @('paused','draft') })) {
        $current = Get-Api "/rooms/$($item.roomId)"
        [void](Send-Api "/rooms/$($item.roomId)/cancel" ([ordered]@{expectedVersion=$current.version;idempotencyKey=[guid]::NewGuid().ToString()}))
    }
    foreach ($account in @($claudeAccount,$codexAccount)) { if (-not (Wait-AccountIdle $account 60)) { Fail "the seat $($account.Name) is not idle before the drill" } }
    Clear-Captures $claudeAccount; Clear-Captures $codexAccount
    $script:drillDefaultEvidence = Join-Path $env:LOCALAPPDATA 'PoeRooms'
    $script:drillDefaultExisted = Test-Path -LiteralPath $script:drillDefaultEvidence

    # 5.2 and 5.3: from the runner's own checkout the drill refuses to run.
    $fromCheckout = Invoke-Drill (New-Edition 'PowerShell 7' (Join-Path $repo 'tests\Poe.Collaboration.Integration.Tests\LivePilotDrill.ps1')) @('-StandIn')
    Write-Host "From the runner's checkout: exit $($fromCheckout.Code): $($fromCheckout.Output.Trim())"
    Write-Host "Checkout rules: $((Get-Acl -LiteralPath $repo).Sddl)"
    $refusedAt = $repo
    if ($fromCheckout.Code -ne 2) {
        # The checkout passed the rule: plant a folder that fails it and run a copy from there.
        $loose = Join-Path $work 'loose-checkout'
        foreach ($folder in @('install','tests\Poe.Collaboration.Integration.Tests')) { [void](New-Item -ItemType Directory -Path (Join-Path $loose $folder) -Force) }
        Copy-Item -Path (Join-Path $repo 'install\*') -Destination (Join-Path $loose 'install')
        foreach ($name in @('LivePilotDrill.ps1','LivePilotDrill.Rules.ps1')) { Copy-Item -LiteralPath (Join-Path $repo "tests\Poe.Collaboration.Integration.Tests\$name") -Destination (Join-Path $loose 'tests\Poe.Collaboration.Integration.Tests') }
        & icacls $loose /grant '*S-1-5-32-545:(OI)(CI)M' /T | Out-Null
        $fromCheckout = Invoke-Drill (New-Edition 'PowerShell 7' (Join-Path $loose 'tests\Poe.Collaboration.Integration.Tests\LivePilotDrill.ps1')) @('-StandIn')
        Write-Host "The runner's checkout passed the location rule; from a folder Users may modify: exit $($fromCheckout.Code): $($fromCheckout.Output.Trim())"
        $refusedAt = $loose
    }
    if ($fromCheckout.Code -ne 2 -or $fromCheckout.Output -notmatch '(?m)^Refused: .*move the checkout under your own profile' -or -not $fromCheckout.Output.Contains($refusedAt)) { Fail "the drill ran from a folder other accounts can write: $($fromCheckout.Output)" }
    Pass "5.2: the drill refuses to run from a folder other accounts can change, with exit 2, naming the location ($refusedAt)"

    foreach ($edition in $editions) {
        $label = "the drill under $($edition.Name)"
        $checkRun = Invoke-Drill $edition @('-StandIn')
        Write-Host $checkRun.Output
        if ($checkRun.Code -ne 0 -or $checkRun.Output -match '(?m)^FAIL ' -or -not $checkRun.Output.Contains('STAND-IN RUN') -or $checkRun.Output -notmatch '(?m)^PASS seat\.codex\.exe-folder' -or
            $checkRun.Output -notmatch '(?m)^PASS seat\.claude\.captures: .*has its rules and is empty' -or $checkRun.Output -notmatch '(?m)^PASS seat\.claude\.task: .* is enabled' -or
            $checkRun.Output -notmatch "(?m)^PASS install\.version: Installed version $version, image .*; the enrolment records name ") { Fail "check mode of $label exited $($checkRun.Code)" }
        Pass "check mode of $label passes against the stand-ins ($(@([regex]::Matches($checkRun.Output,'(?m)^(?:PASS|SKIP) ')).Count) PASS or SKIP lines)"

        $roomsBefore = Get-RoomCount
        $arguments = @('-Consent','-StandIn')
        if ($edition.Name -ne 'Windows PowerShell') { $arguments += @('-EvidenceRoot',(Join-Path $work 'drill-evidence')) }
        $consentRun = Invoke-Drill $edition $arguments
        Write-Host $consentRun.Output
        if ($consentRun.Code -ne 0) { Fail "$label with -Consent -StandIn exited $($consentRun.Code)" }
        $evidence = Get-Evidence $consentRun.Output $label
        $summary = $evidence.Summary; $lines = $evidence.Lines
        Show-Summary $evidence $label
        Assert-SummaryShape $evidence $label
        foreach ($member in @('Verdict','ExitCode','Problems','StandIn','Notes','StartedUtc','EndedUtc','OsBuild','PowerShell','InstalledVersion','Brief','Limits','Seats','Probes','Rooms','Profiles','Cleanup','Evidence')) {
            if (-not $summary.PSObject.Properties[$member]) { Fail "summary.json from $label lacks $member" }
        }
        $turns = @($summary.Rooms | ForEach-Object { $_.Turns })
        foreach ($turn in $turns) {
            foreach ($member in @('Status','Diagnostic','InputTokens','OutputTokens','ProcessesStarted','PeakJobBytes','PeakProcessBytes','LimitProcesses','LimitProcessBytes','LimitJobBytes','Census','StderrHead','ExitCode','Capture')) {
                if (-not $turn.PSObject.Properties[$member]) { Fail "a turn in summary.json from $label lacks $member" }
            }
        }
        foreach ($seat in @($summary.Seats)) { foreach ($member in @('AccountSid','ExecutableSha256','RecognisedBuild')) { if (-not $seat.PSObject.Properties[$member]) { Fail "a seat in summary.json lacks $member" } } }
        foreach ($profile in @($summary.Profiles)) { foreach ($member in @('Appeared','Changed')) { if (-not $profile.PSObject.Properties[$member]) { Fail "a profile in summary.json lacks $member" } } }
        $captureFiles = @(Get-ChildItem -LiteralPath (Join-Path $evidence.Folder 'captures') -Recurse -File)
        if ($summary.Verdict -cne 'PASS' -or -not $summary.StandIn -or @($summary.Notes)[0] -notlike 'STAND-IN RUN*' -or @($summary.Rooms).Count -ne 1 -or $summary.Rooms[0].FinalState -cne 'completed' -or
            $turns.Count -ne 2 -or @($turns | Where-Object { $_.Status -cne 'success' -or -not $_.Capture -or $_.PeakProcessBytes -le 0 }).Count -or @($summary.Seats).Count -ne 2 -or
            ($summary.Seats | Where-Object Family -eq 'claude').AccountSid -cne $claudeAccount.Sid -or -not $summary.Cleanup.Complete -or
            $lines[0] -cne 'VERDICT: PASS (stand-in run, not evidence about a real client)' -or @($summary.Probes | Where-Object { $_.StoppedAt -ceq 'worker.ticket' }).Count -ne 2 -or
            @($captureFiles | Where-Object { $_.Directory.Name -ceq 'probe' }).Count -ne 2 -or @($captureFiles | Where-Object { $_.Directory.Name -cne 'probe' }).Count -ne 2 -or
            -not (Test-Path -LiteralPath (Join-Path $evidence.Folder 'STAND-IN.txt'))) { Fail "unexpected evidence from $label in $($evidence.Folder)" }
        Assert-DrillLeftNothing $label
        if ((Get-RoomCount) -ne $roomsBefore + 1) { Fail "$label created $((Get-RoomCount) - $roomsBefore) rooms" }
        Pass "-Consent -StandIn under $($edition.Name) passes: a probe capture per seat at worker.ticket, one capture per turn from rooms-drill, every summary.json member, a stand-in label and STAND-IN.txt, and nothing left behind"

        $roomsBefore = Get-RoomCount
        $real = Invoke-Drill $edition @('-Consent')
        if ($real.Code -ne 2 -or $real.Output -notmatch '(?m)^FAIL seat\.claude\.build' -or $real.Output -notmatch '(?m)^FAIL seat\.codex\.build' -or (Get-RoomCount) -ne $roomsBefore) {
            Write-Host $real.Output; Fail "$label with -Consent and unrecognised builds exited $($real.Code)"
        }
        Assert-DrillLeftNothing $label
        Pass "-Consent without -StandIn under $($edition.Name) exits 2 because the builds are not recognised, and creates no room"

        $previous = $env:RUNNER_ENVIRONMENT
        try { $env:RUNNER_ENVIRONMENT = 'self-hosted'; $selfHosted = Invoke-Drill $edition @('-Consent','-StandIn') } finally { $env:RUNNER_ENVIRONMENT = $previous }
        if ($selfHosted.Code -ne 2 -or -not $selfHosted.Output.Contains('-StandIn is for CI') -or (Get-RoomCount) -ne $roomsBefore) { Write-Host $selfHosted.Output; Fail "$label accepted -StandIn off a GitHub-hosted runner" }
        Pass "decision 29: $label refuses -StandIn off a GitHub-hosted runner with exit 2 and no room"

        $codexHome = Join-Path (Get-ProfilePath $codexAccount.Sid) '.codex'
        $madeHome = -not (Test-Path -LiteralPath $codexHome)
        if ($madeHome) { [void](New-Item -ItemType Directory -Path $codexHome) }
        [IO.File]::WriteAllText((Join-Path $codexHome '.env'),'POE_DRILL=1')
        try { $fault = Invoke-Drill $edition @('-StandIn') }
        finally { Remove-Item -LiteralPath (Join-Path $codexHome '.env') -Force; if ($madeHome) { Remove-Item -LiteralPath $codexHome -Force } }
        if ($fault.Code -ne 1 -or $fault.Output -notmatch '(?m)^FAIL codex\.env: .* Do this: ') { Write-Host $fault.Output; Fail "$label check mode did not name a planted .env" }
        Pass "check mode of $label fails naming codex.env when a .env is planted in the Codex home"
    }

    # 4.2: a disabled seat task fails check mode.
    Disable-ScheduledTask -TaskPath '\' -TaskName 'PoeRooms-Seat-Claude' | Out-Null
    try { $disabled = Invoke-Drill $editions[1] @('-StandIn') } finally { Enable-ScheduledTask -TaskPath '\' -TaskName 'PoeRooms-Seat-Claude' | Out-Null }
    if ($disabled.Code -ne 1 -or $disabled.Output -notmatch '(?m)^FAIL seat\.claude\.task: .* is disabled') { Write-Host $disabled.Output; Fail 'check mode accepted a disabled seat task' }
    Pass '4.2: check mode fails naming the seat task when it is disabled'
    # Enabling a task through the scheduler may rewrite its access rules; enrolment registers it again.
    $reenabled = Invoke-Enrolment 'enrol' (Join-Path $work 'after-disabled-task.json')
    if ($reenabled.Code) { Fail "re-enrolment after the disabled task failed: $($reenabled.Output)" }

    # 9.4 (a), Windows PowerShell 5.1: a .env planted in the Codex home after the checks refuses the Codex turn.
    $label = 'failing run (a) under Windows PowerShell'
    $roomsBefore = Get-RoomCount
    $codexHome = Join-Path (Get-ProfilePath $codexAccount.Sid) '.codex'
    $madeHome = -not (Test-Path -LiteralPath $codexHome)
    $drill = Start-DrillAsync $editions[0] @('-Consent','-StandIn')
    try {
        if (-not (Wait-Window 'codex' $drill)) { if ($drill.HasExited) { Write-Host (Wait-DrillAsync $drill).Output }; Fail "$label opened no Codex window" }
        if ($madeHome) { [void](New-Item -ItemType Directory -Path $codexHome -Force) }
        [IO.File]::WriteAllText((Join-Path $codexHome '.env'),'POE_DRILL=1')
        $runA = Wait-DrillAsync $drill
    } finally {
        if (-not $drill.HasExited) { $drill.Kill($true) }
        if (Test-Path -LiteralPath (Join-Path $codexHome '.env')) { Remove-Item -LiteralPath (Join-Path $codexHome '.env') -Force }
        if ($madeHome -and (Test-Path -LiteralPath $codexHome)) { Remove-Item -LiteralPath $codexHome -Recurse -Force }
    }
    Write-Host $runA.Output
    $evidence = Get-Evidence $runA.Output $label
    Show-Summary $evidence $label
    Assert-SummaryShape $evidence $label
    $codexTurn = @($evidence.Summary.Rooms | ForEach-Object { $_.Turns } | Where-Object Family -ceq 'codex') | Select-Object -First 1
    Assert-Conditions $label ([ordered]@{
        'exit 1'=($runA.Code -eq 1)
        'verdict FAIL'=($evidence.Summary.Verdict -ceq 'FAIL')
        'leads with the Codex turn'=($evidence.Lines[2] -like 'First problem: codex turn T2 (room 1, round 1): denied / runtime.client_policy_unverified*')
        'stopped at managed_policy'=([bool]$codexTurn -and $codexTurn.StoppedAt -ceq 'managed_policy' -and $codexTurn.PolicySource -ceq 'codex.home_env_file')
        'cleanup complete'=([bool]$evidence.Summary.Cleanup.Complete)
        'one room'=(@($evidence.Summary.Rooms).Count -eq 1)
        'room cancelled at cleanup'=([bool]$evidence.Summary.Rooms[0].CancelledAtCleanup)
        'one room created'=((Get-RoomCount) -eq $roomsBefore + 1)
    })
    Assert-DrillLeftNothing $label
    Pass '9.4 (a): under Windows PowerShell 5.1 a .env planted after the checks refuses the Codex turn at managed_policy: exit 1, the summary leads with it, the paused room is cancelled and cleanup is complete'

    # 9.4 (b), PowerShell 7: a process started as the Claude seat once its window opens makes the seat busy;
    # the seat also plants files of odd names in its capture folder.
    $label = 'failing run (b) under PowerShell 7'
    $roomsBefore = Get-RoomCount
    $busy = $null
    $drill = Start-DrillAsync $editions[1] @('-Consent','-StandIn','-EvidenceRoot',(Join-Path $work 'drill-evidence'))
    try {
        if (-not (Wait-Window 'claude' $drill)) { if ($drill.HasExited) { Write-Host (Wait-DrillAsync $drill).Output }; Fail "$label opened no Claude window" }
        $busy = Start-AsUser $claudeAccount (Join-Path ([Environment]::SystemDirectory) 'PING.EXE') @('-n','600','127.0.0.1')
        $planted = Invoke-AsUser $claudeAccount $windowsPowerShell @('-NoProfile','-NonInteractive','-Command','Invoke-Expression $env:POE_SEAT_PLANT') @{POE_SEAT_PLANT=$seatPlant;POE_CAPTURE_FOLDER=(Get-DrillFolder $claudeAccount);POE_PLANT='1'} -Seconds 180
        Write-Host "Planted by the Claude seat during the drill: $($planted.Out.Trim()) $($planted.Err.Trim())"
        $runB = Wait-DrillAsync $drill
    } finally {
        if (-not $drill.HasExited) { $drill.Kill($true) }
        if ($busy -and -not $busy.HasExited) { $busy.Kill($true); $busy.WaitForExit() }
    }
    Write-Host $runB.Output
    $evidence = Get-Evidence $runB.Output $label
    Show-Summary $evidence $label
    Assert-SummaryShape $evidence $label
    $drillRooms = @($evidence.Summary.Rooms)
    $claudeTurns = @($drillRooms | ForEach-Object { $_.Turns } | Where-Object Family -ceq 'claude')
    $codexTurns = @($drillRooms | ForEach-Object { $_.Turns } | Where-Object Family -ceq 'codex')
    $text = $evidence.Lines -join "`n"
    Assert-Conditions $label ([ordered]@{
        'exit 1'=($runB.Code -eq 1)
        'two rooms, the second with Codex first'=($drillRooms.Count -eq 2 -and $drillRooms[1].FirstFamily -ceq 'codex')
        'a Claude turn refused at seat_busy'=(@($claudeTurns | Where-Object { $_.Status -ceq 'denied' -and $_.Diagnostic -ceq 'runtime.seat_busy' -and $_.StoppedAt -ceq 'seat_busy' }).Count -ge 1)
        'the Codex turn succeeded'=(@($codexTurns | Where-Object { $_.Status -ceq 'success' }).Count -eq 1)
        'leads with the Claude turn'=($evidence.Lines[2] -like 'First problem: claude turn T1 (room 1, round 1): denied / runtime.seat_busy*')
        'names PING.EXE still running'=($text.Contains('PING.EXE') -and @($evidence.Summary.Problems | Where-Object { $_ -like 'Still running as the claude seat*PING.EXE*' }).Count -eq 1)
        'names the planted files'=(@($evidence.Summary.Problems | Where-Object { $_ -like 'Unexpected capture: the claude capture folder held*' }).Count -ge 4)
        'names the unreadable planted capture'=(@($evidence.Summary.Problems | Where-Object { $_ -like 'Unreadable capture: the claude capture capture-20261204T100000000Z-*' }).Count -eq 1)
        'cleanup complete'=([bool]$evidence.Summary.Cleanup.Complete)
        'rooms cancelled at cleanup'=(@($drillRooms | Where-Object { -not $_.CancelledAtCleanup }).Count -eq 0)
        'two rooms created'=((Get-RoomCount) -eq $roomsBefore + 2)
        'capture folder empty'=(@(Get-PoeDrillEntryNames (Get-DrillFolder $claudeAccount)).Count -eq 0)
    })
    Assert-DrillLeftNothing $label
    Pass '9.4 (b): under PowerShell 7 a busy Claude seat is refused in room 1 and room 2 starts with Codex: exit 1, the summary names both and the process still running, files the seat planted are named and deleted, and cleanup is complete'

    # 9.4 (c), PowerShell 7: a seat task that cannot start (its stored password is stale) fails the worker probe.
    $label = 'failing run (c) under PowerShell 7'
    $roomsBefore = Get-RoomCount
    $claudeAccount.Plain = 'aA7!' + [guid]::NewGuid().ToString('N')
    $claudeAccount.Secure = ConvertTo-SecureString $claudeAccount.Plain -AsPlainText -Force
    Set-LocalUser -SID $claudeAccount.Sid -Password $claudeAccount.Secure
    $runC = Invoke-Drill $editions[1] @('-Consent','-StandIn','-EvidenceRoot',(Join-Path $work 'drill-evidence'))
    Write-Host $runC.Output
    $evidence = Get-Evidence $runC.Output $label
    Show-Summary $evidence $label
    Assert-SummaryShape $evidence $label
    Assert-Conditions $label ([ordered]@{
        'exit 2'=($runC.Code -eq 2)
        'verdict ERROR'=($evidence.Summary.Verdict -ceq 'ERROR')
        'no room'=(@($evidence.Summary.Rooms).Count -eq 0 -and (Get-RoomCount) -eq $roomsBefore)
        'leads with the probe'=($evidence.Lines[2] -like "First problem: The drill stopped during 'worker probe': NO PROBE CAPTURE: the claude seat*")
        'says no room was created'=($runC.Output.Contains('No room was created.'))
        'cleanup complete'=([bool]$evidence.Summary.Cleanup.Complete)
    })
    Assert-DrillLeftNothing $label
    Pass '9.4 (c): with a seat task that cannot start, the worker probe fails: exit 2, no room created, windows closed'
    $restored = Invoke-Enrolment 'enrol' (Join-Path $work 'after-stale-password.json')
    if ($restored.Code) { Fail "re-enrolment with the new password failed: $($restored.Output)" }
    $again = Start-Room 'After the stale password' 'fixture-complete' 'fixture-complete'
    if ((Wait-Room $again).state -ne 'completed') { Fail 'a room after re-enrolment with the new password did not complete' }
    Pass 're-enrolling with the seat''s current password lets its task start again'

    Step 'one seat and a synthetic participant'
    Stop-Host
    Write-Pilot @($claudeSeat)
    $agents = @(Start-Host)
    $native = @($agents | Where-Object { $_.executionProfile -ceq 'native.claude' -and $_.agentId -eq $claudeAgent -and $_.enabled })
    $synthetic = @($agents | Where-Object { $_.executionProfile -ceq 'fixture.synthetic' -and $_.enabled })
    if ($agents.Count -ne 2 -or $native.Count -ne 1 -or $synthetic.Count -ne 1) { Fail "agents with one seat: $($agents | ConvertTo-Json -Compress)" }
    Pass 'with only the Claude seat in pilot.json the host offers native.claude and one synthetic participant'
    $mixed = Start-Room 'One seat and a synthetic participant' 'fixture-complete' 'Reviewer' $synthetic[0].agentId
    $room = Wait-Room $mixed
    $text = Show-Turns $mixed
    $turns = @(Get-Turns $mixed)
    if ($room.state -ne 'completed' -or @($turns | Where-Object status -ne 'success').Count -or
        -not @($turns | Where-Object agentId -eq $claudeAgent).Count -or -not @($turns | Where-Object agentId -eq $synthetic[0].agentId).Count) {
        Fail "room with one seat ended $($room.state): $text"
    }
    Pass "a room with the Claude seat and the synthetic participant reaches Completed ($($turns.Count) turns)"

    Step 'Alpha host with the enrolled holds'
    Stop-Host
    # No turn can run: Alpha reports native seats as unqualified. The host reads both records at each request.
    Write-Pilot @($claudeSeat,$codexSeat) -Alpha
    [void](Start-Host)
    $alphaHolds = ($script:http.GetStringAsync("https://127.0.0.1:$($script:port)/api/v2/collaboration/account-holds").GetAwaiter().GetResult() | ConvertFrom-Json).data.accounts
    $shown = @($alphaHolds | ForEach-Object { "$($_.accountKey)=$($_.seat.usageHold)" } | Sort-Object) -join ','
    if ($shown -cne "claude-$($claudeAccount.Sid)=held,codex-$($codexAccount.Sid)=clear") { Fail "the Alpha host reports other usage holds: $($alphaHolds | ConvertTo-Json -Depth 5 -Compress)" }
    Pass 'an Alpha host starts on the enrolled seats as the ordinary host account and reads the held and the clear record'
    if ((Get-HoldHash) -cne $heldHash) { Fail 'the Alpha host changed a hold record' }

    Step 'remove with a drill window open'
    Stop-Host
    Open-DrillWindow 'claude' $claudeAccount ([DateTime]::UtcNow.AddMinutes(45))
    $plantedAgain = Invoke-AsUser $codexAccount $windowsPowerShell @('-NoProfile','-NonInteractive','-Command','Invoke-Expression $env:POE_SEAT_PLANT') @{POE_SEAT_PLANT=$seatPlant;POE_CAPTURE_FOLDER=(Get-DrillFolder $codexAccount);POE_PLANT='1'} -Seconds 180
    if (($plantedAgain.Out.Trim() -replace ',(?:own-rules|read-only)-refused[^,]*','') -cne 'folder-denied,junction-denied,planted' -or @(Get-PoeDrillEntryNames (Get-DrillFolder $codexAccount)).Count -ne 6) { Fail "the Codex seat could not plant files: $($plantedAgain.Out) $($plantedAgain.Err)" }
    if (-not (Wait-AccountIdle $codexAccount 30)) { Fail 'the Codex seat did not become idle' }
    $removed = Invoke-Enrolment 'remove' (Join-Path $work 'removed-early.txt')
    if ($removed.Code -or (Test-Path -LiteralPath "$root\rooms-seat-claude") -or (Test-Path -LiteralPath "$root\rooms-seat-codex") -or (Test-Path -LiteralPath (Get-PoeRoomDrillFolder $root)) -or
        (Get-ScheduledTask -TaskPath '\' -TaskName 'PoeRooms-Seat-Claude' -ErrorAction SilentlyContinue)) { Fail "Enable-RoomSeats -Remove with a drill window: $($removed.Output)" }
    Pass 'Enable-RoomSeats -Remove deletes the seat tasks, tickets and records and rooms-drill with the window and the files of odd names the Codex seat planted in its capture folder'
    if ((Get-HoldHash) -cne $heldHash) { Fail '-Remove changed a hold record' }
    $again = Invoke-Enrolment 'enrol' (Join-Path $work 'after-remove.json')
    if ($again.Code) { Fail "re-enrolment after -Remove failed: $($again.Output)" }
    Pass 're-enrolment after -Remove succeeds'
    if ((Get-HoldHash) -cne $heldHash) { Fail 're-enrolment after -Remove changed a hold record' }
    Pass 'a held record survives -Remove and the enrolment after it'

    Step 'installer against entries planted by the host'
    Open-DrillWindow 'codex' $codexAccount ([DateTime]::UtcNow.AddMinutes(45))
    $staleTicket = '{"Pipe":"PoeRooms.' + ('0' * 32) + '","ExpiresUtc":"2026-01-01T00:00:00Z"}'
    $plant = @'
$ErrorActionPreference = 'Stop'
$folder = $env:POE_SEAT_FOLDER
[IO.File]::WriteAllText((Join-Path $folder 'planted.txt'),'host')
[IO.File]::WriteAllText((Join-Path $folder 'ticket.json'),$env:POE_STALE_TICKET)
$target = Join-Path $env:LOCALAPPDATA 'poe-link-target.txt'
[IO.File]::WriteAllText($target,'host target')
New-Item -ItemType HardLink -Path (Join-Path $folder 'linked.txt') -Value $target | Out-Null
'@
    # CreateProcessWithLogonW takes at most 1024 characters of command line, so the script travels in the environment.
    $planted = Invoke-AsUser $hostAccount $windowsPowerShell @('-NoProfile','-NonInteractive','-Command','Invoke-Expression $env:POE_PLANT') `
        @{POE_PLANT=$plant;POE_SEAT_FOLDER="$root\rooms-seat-claude";POE_STALE_TICKET=$staleTicket}
    if ($planted.Code) { Fail "the host account could not plant entries: $($planted.Out) $($planted.Err)" }
    $plantedNames = @(Get-PoeSeatEntryNames "$root\rooms-seat-claude")
    $linkTarget = Join-Path (Get-ProfilePath $hostAccount.Sid) 'AppData\Local\poe-link-target.txt'
    Write-Host "Planted by the host: $($plantedNames -join ', ')"
    if (($plantedNames -join ',') -cne 'linked.txt,planted.txt,seat.json,ticket.json') { Fail "unexpected seat folder content: $($plantedNames -join ', ')" }
    $refused = Invoke-Enrolment 'enrol' (Join-Path $work 'planted.json')
    $message = $refused.Output
    $left = @(Get-PoeSeatEntryNames "$root\rooms-seat-claude")
    $closed = Get-Acl -LiteralPath "$root\rooms-seat-claude"
    $grantees = @($closed.Access | ForEach-Object { $_.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value } | Sort-Object -Unique)
    Write-Host "Enrolment refusal: $(($message.Trim() -split "`n" | Select-Object -Last 3) -join ' ')"
    Write-Host "Seat folder after the refusal: $($left -join ', '); access $($closed.Sddl)"
    if (-not $refused.Code -or -not $message.Contains('linked.txt') -or -not $message.Contains('planted.txt') -or 'ticket.json' -cin $left -or
        ($grantees -join ',') -cne 'S-1-5-18,S-1-5-32-544' -or -not $closed.AreAccessRulesProtected -or
        $closed.GetOwner([Security.Principal.SecurityIdentifier]).Value -cne 'S-1-5-32-544') { Fail 'enrolment did not stop naming the planted entries with the folder closed' }
    Pass 'enrolment deletes the stale ticket the host planted, stops naming the planted file and link, and leaves the folder closed to Administrators and SYSTEM'
    # #77 follow-up: a process running as the Codex seat holds a file in its capture folder open with no sharing.
    # The first uninstall does everything else and then stops naming that file; once the process has ended, a
    # second run completes. The first run already removes the seat folders with the host's planted entries; the
    # second finds the state files gone and finishes rooms-drill.
    $hold = @'
$ErrorActionPreference = 'Stop'
$stream = New-Object IO.FileStream (Join-Path $env:POE_CAPTURE_FOLDER 'held.bin'),([IO.FileMode]::CreateNew),([IO.FileAccess]::Write),([IO.FileShare]::None)
Start-Sleep -Seconds 900
'@
    $captureFolder = Get-DrillFolder $codexAccount
    $holder = Start-AsUser $codexAccount $windowsPowerShell @('-NoProfile','-NonInteractive','-Command','Invoke-Expression $env:POE_HOLD') @{POE_HOLD=$hold;POE_CAPTURE_FOLDER=$captureFolder}
    $until = [DateTime]::UtcNow.AddSeconds(60)
    while (-not $holder.HasExited -and 'held.bin' -cnotin @(Get-PoeDrillEntryNames $captureFolder) -and [DateTime]::UtcNow -lt $until) { Start-Sleep -Milliseconds 250 }
    if ($holder.HasExited -or 'held.bin' -cnotin @(Get-PoeDrillEntryNames $captureFolder)) { Fail "the Codex seat could not hold a file in its capture folder (exit $(if ($holder.HasExited) { $holder.ExitCode } else { 'none' }))" }
    # What the first run must remove before it reaches the held file: the four on-demand tasks Install.ps1 registers
    # (install/PilotTasks.ps1), both seat tasks and the worker. All must exist now, so their absence afterwards shows
    # which cleanup finished before the retry.
    $firstRunTasks = @('PoeWin-Fixture','PoeWin-Recover','PoeWin-Health','PoeWin-Triage','PoeRooms-Seat-Claude','PoeRooms-Seat-Codex')
    $missingBefore = @($firstRunTasks | Where-Object { -not (Get-ScheduledTask -TaskPath '\' -TaskName $_ -ErrorAction SilentlyContinue) })
    if (-not (Get-LocalUser -Name 'PoeWinWorker' -ErrorAction SilentlyContinue)) { $missingBefore += 'PoeWinWorker' }
    foreach ($file in @('task-owner','worker.sid')) { if (-not (Test-Path -LiteralPath "$root\state\$file")) { $missingBefore += "state\$file" } }
    if ($missingBefore.Count) { Fail "before the first uninstall these were already missing, so the test would prove nothing: $($missingBefore -join ', ')" }
    $firstRun = & $windowsPowerShell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $repo 'install\Uninstall.ps1') 2>&1 | Out-String
    $firstCode = $LASTEXITCODE
    # Windows PowerShell 5.1 wraps redirected error text at a fixed width, even inside a word (run 47730180307
    # broke "Uninstall.ps1" across two lines), so the checks compare the text with all whitespace removed.
    $flatRun = $firstRun -replace '\s+',''
    Write-Host "First uninstall (exit $firstCode): $(($firstRun.Trim() -split "`n" | Select-Object -Last 4) -join ' ')"
    # Checked at once, while the holder still runs.
    if ($holder.HasExited) { Fail "the holder exited during the first uninstall (exit $($holder.ExitCode))" }
    $tasksLeft = @($firstRunTasks | Where-Object { Get-ScheduledTask -TaskPath '\' -TaskName $_ -ErrorAction SilentlyContinue })
    $workerLeft = [bool](Get-LocalUser -Name 'PoeWinWorker' -ErrorAction SilentlyContinue)
    if (-not $firstCode -or -not $flatRun.Contains('Uninstallremovedeverythingelse.') -or -not $flatRun.Contains('held.bin') -or -not $flatRun.Contains('runinstall\Uninstall.ps1again')) {
        Fail "the first uninstall with a held capture did not stop naming held.bin and the next step: exit $firstCode, $firstRun"
    }
    if ($tasksLeft.Count -or (Test-Path -LiteralPath "$root\state\task-owner") -or (Test-Path -LiteralPath "$root\state\worker.sid") -or $workerLeft -or (Test-Path -LiteralPath "$root\rooms-seat-claude") -or (Test-Path -LiteralPath "$root\rooms-seat-codex")) {
        Fail "the first uninstall stopped before its other removals: tasks left $($tasksLeft -join ', '); worker left $workerLeft"
    }
    Pass 'with a capture the seat holds open, the first uninstall removes the Fixture, Recover, Health and Triage tasks, both seat tasks, the worker, task-owner, worker.sid and both seat folders, then stops naming the file and saying to run it again'
    if (-not $holder.HasExited) { $holder.Kill($true) }; [void]$holder.WaitForExit(30000)
    if (-not (Wait-AccountIdle $codexAccount 60)) { Fail 'the Codex seat still has processes after the holder was ended' }
    & $windowsPowerShell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $repo 'install\Uninstall.ps1')
    if ($LASTEXITCODE) { Fail "the second Uninstall.ps1 run, after the held file was released, exited $LASTEXITCODE" }
    Pass 'a second uninstall run, once the held file is released, succeeds'
    $installed = $false
    if ((Test-Path -LiteralPath "$root\rooms-seat-claude") -or (Test-Path -LiteralPath "$root\rooms-seat-codex") -or (Test-Path -LiteralPath (Get-PoeRoomDrillFolder $root)) -or
        [IO.File]::ReadAllText($linkTarget) -cne 'host target') { Fail 'uninstall left a seat folder or rooms-drill, or changed the link target' }
    Pass 'after the first run removed the seat folders with the planted file and link, the second run removes rooms-drill with its window, and the link target is unchanged'
    if ((Get-HoldHash) -cne $heldHash -or @(Get-ChildItem -LiteralPath "$root\state" -Filter 'seat-hold-*').Count -ne 2) { Fail 'uninstall changed a hold record or its marker' }
    Pass 'uninstall keeps the hold records and their markers'
    if ($script:deferred.Count) { $script:step = 'portable drill checks'; Fail ($script:deferred -join '; ') }
} catch {
    Write-Host "WindowsRooms failed at step '$script:step': $($_.Exception.Message)"
    throw
} finally {
    $problems = @()
    try { Stop-Host } catch { $problems += "host: $($_.Exception.Message)" }
    foreach ($account in $accounts) {
        foreach ($process in @(Get-AccountProcesses $account)) { try { Stop-Process -Id $process.Id -Force -ErrorAction Stop } catch { } }
    }
    if ($installed) {
        try {
            $removed = Invoke-Enrolment 'remove' (Join-Path $work 'removed.txt')
            if ($removed.Code) { $problems += "Enable-RoomSeats -Remove: $($removed.Output)" }
            foreach ($family in @('claude','codex')) {
                if (Get-ScheduledTask -TaskPath '\' -TaskName (Get-PoeRoomSeatTaskName $family) -ErrorAction SilentlyContinue) { $problems += "task left: $family" }
                if (Test-Path -LiteralPath "$root\rooms-seat-$family") { $problems += "seat folder left: $family" }
            }
            if (-not $problems.Count) { Pass 'Enable-RoomSeats -Remove deletes the seat tasks, tickets and records' }
        } catch { $problems += "remove: $($_.Exception.Message)" }
        & $windowsPowerShell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $repo 'install\Uninstall.ps1')
        if ($LASTEXITCODE) { $problems += "Uninstall.ps1 exited $LASTEXITCODE" }
    }
    if (Test-Path -LiteralPath $root) { try { Remove-Item -LiteralPath $root -Recurse -Force } catch { $problems += "PoeWin folder: $($_.Exception.Message)" } }
    if ($drillCopy -and (Test-Path -LiteralPath $drillCopy)) { try { Remove-Item -LiteralPath $drillCopy -Recurse -Force } catch { $problems += "drill copy: $($_.Exception.Message)" } }
    if ($standInDir -and (Test-Path -LiteralPath $standInDir)) { try { Remove-Item -LiteralPath $standInDir -Recurse -Force } catch { $problems += "stand-in folder: $($_.Exception.Message)" } }
    if (Test-Path -LiteralPath $poeData) { try { Remove-Item -LiteralPath $poeData -Recurse -Force } catch { $problems += "usage holds: $($_.Exception.Message)" } }
    if (-not $openAiExisted -and (Test-Path -LiteralPath $openAi)) { try { Remove-Item -LiteralPath $openAi -Force } catch { $problems += "OpenAI folder: $($_.Exception.Message)" } }
    foreach ($cert in @($serverCert,$clientCert)) {
        if ($cert -and (Test-Path ("Cert:\CurrentUser\My\" + $cert.Thumbprint))) { Remove-Item -LiteralPath ("Cert:\CurrentUser\My\" + $cert.Thumbprint) -DeleteKey }
    }
    if ($http) { $http.Dispose() }
    foreach ($account in $accounts) {
        try { Remove-LocalUser -SID $account.Sid } catch { $problems += "account $($account.Name): $($_.Exception.Message)" }
    }
    # Runs 47276004846 and 47278786002: after the seat tasks ran, the seat hives stayed loaded for more
    # than 180 s after the accounts and tasks were gone, and only Windows can unload them. The drill
    # waits, then names any profile it could not delete instead of failing on it.
    $left = @()
    foreach ($account in $accounts) {
        $until = [DateTime]::UtcNow.AddSeconds(120)
        while ($true) {
            $profile = Get-CimInstance Win32_UserProfile -Filter "SID='$($account.Sid)'"
            if (-not $profile) { break }
            try { $profile | Remove-CimInstance -ErrorAction Stop; break }
            catch {
                if ([DateTime]::UtcNow -ge $until) {
                    if ($profile.Loaded) { $left += "$($profile.LocalPath) (hive still loaded)" }
                    else { $problems += "profile $($account.Name): $($_.Exception.Message)" }
                    break
                }
                Start-Sleep -Seconds 5
            }
        }
    }
    # The drill's evidence folders, and the operator's PoeRooms folder if the drill created it.
    foreach ($folder in @($script:drillEvidence)) { if ($folder -and (Test-Path -LiteralPath $folder)) { try { Remove-Item -LiteralPath $folder -Recurse -Force } catch { $problems += "drill evidence: $($_.Exception.Message)" } } }
    if ($script:drillDefaultEvidence -and -not $script:drillDefaultExisted -and (Test-Path -LiteralPath $script:drillDefaultEvidence)) {
        try { Remove-Item -LiteralPath $script:drillDefaultEvidence -Recurse -Force } catch { $problems += "drill evidence root: $($_.Exception.Message)" }
    }
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
    if ($problems.Count) { throw ('Cleanup incomplete: ' + ($problems -join '; ')) }
    foreach ($item in $left) { Write-Host "LEFT profile of a deleted drill account: $item" }
    Pass "removed every account, task, folder and certificate the drill created; $($left.Count) loaded profile(s) left to the runner"
}
