#Requires -RunAsAdministrator
# Revision 2, PR 3b-1: a Rooms host running as an ordinary account with two enrolled stand-in seats,
# through the installed payload and the HTTPS API. Disposable GitHub-hosted windows-2025 runner only.
# Revision 3, PR 3b-2 Part A adds tool-call turns, drill windows and captures, and the installer against
# entries the host account planted in a seat folder.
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

$id = [guid]::NewGuid().ToString('N').Substring(0,8)
$accounts = @()
$serverCert = $null; $clientCert = $null; $standInDir = $null; $installed = $false
$hostProcess = $null; $hostLogs = $null; $http = $null; $port = 0
$script:drillEvidence = @(); $script:drillDefaultEvidence = $null; $script:drillDefaultExisted = $true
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
    $environment = @{POE_DRILL_MODE=$Mode;POE_DRILL_REPO=$repo;POE_DRILL_HOST=$hostAccount.Name;POE_DRILL_FRAGMENT=$Fragment;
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

function Write-Pilot([object[]]$Seats,[bool]$CodexRisk=$true) {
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
    $path = Join-Path $rooms 'pilot.json'
    [IO.File]::WriteAllText($path,(ConvertTo-Json -InputObject ([pscustomobject]$config) -Depth 5))
    Set-DrillOwner $path
}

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

# Revision 3, decision 25: drill windows and the captures they produce.
function Get-DrillFolder($Account) { Join-Path (Get-ProfilePath $Account.Sid) 'AppData\Local\PoeRooms\drill' }
function Get-Captures($Account) {
    $folder = Get-DrillFolder $Account
    if (-not (Test-Path -LiteralPath $folder)) { return @() }
    return @(Get-ChildItem -LiteralPath $folder -Force | Sort-Object Name)
}
function Clear-Captures($Account) { foreach ($item in @(Get-Captures $Account)) { Remove-Item -LiteralPath $item.FullName -Force } }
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

try {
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
    Clear-Captures $claudeAccount
    # A link where the capture folder would be, pointing to a folder the seat can write: the turn is
    # unchanged and nothing is written through the link.
    $claudeLocal = Join-Path (Get-ProfilePath $claudeAccount.Sid) 'AppData\Local'
    $poeRooms = Join-Path $claudeLocal 'PoeRooms'
    $aside = 'PoeRooms-aside-' + $id
    $elsewhere = Join-Path $claudeLocal ('poe-link-target-' + $id)
    Rename-Item -LiteralPath $poeRooms -NewName $aside
    try {
        [void](New-Item -ItemType Directory -Path $elsewhere)
        [void](New-Item -ItemType Junction -Path $poeRooms -Target $elsewhere)
        Open-DrillWindow 'claude' $claudeAccount ([DateTime]::UtcNow.AddMinutes(45))
        $linked = Measure-CaptureRoom 'Capture folder behind a link'
    } finally {
        Close-DrillWindow 'claude'
        if (Test-PoeEntryPresent $poeRooms) { [IO.Directory]::Delete($poeRooms,$false) }
        if (Test-PoeEntryPresent (Join-Path $claudeLocal $aside)) { Rename-Item -LiteralPath (Join-Path $claudeLocal $aside) -NewName 'PoeRooms' }
    }
    $through = @(Get-ChildItem -LiteralPath $elsewhere -Recurse -Force)
    Remove-Item -LiteralPath $elsewhere -Recurse -Force
    if ($through.Count -or @(Get-Captures $claudeAccount).Count) { Fail "a capture was written through a link: $(($through | ForEach-Object FullName) -join ', ')" }
    Pass 'with a link at PoeRooms in the seat profile the room completes and nothing is written through the link'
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
    # Revision 3, Part B: LivePilotDrill.ps1 against the two stand-in seats under both editions.
    $drillScript = Join-Path $repo 'tests\Poe.Collaboration.Integration.Tests\LivePilotDrill.ps1'
    $editions = @([pscustomobject]@{Name='Windows PowerShell';Exe=$windowsPowerShell;Args=@('-NoProfile','-NonInteractive','-ExecutionPolicy','Bypass','-File',$drillScript)},
        [pscustomobject]@{Name='PowerShell 7';Exe=(Join-Path $PSHOME 'pwsh.exe');Args=@('-NoProfile','-NonInteractive','-File',$drillScript)})
    function Invoke-Drill($Edition,[string[]]$Extra) {
        $output = & $Edition.Exe @($Edition.Args + $Extra) 2>&1 | Out-String
        return [pscustomobject]@{Code=$LASTEXITCODE;Output=$output}
    }
    function Get-RoomCount { @((Get-Api '/rooms?limit=100').items).Count }
    function Assert-DrillLeftNothing([string]$Label) {
        foreach ($family in @('claude','codex')) { if (Test-PoeEntryPresent (Get-PoeRoomDrillFile $root $family)) { Fail "$Label left the $family window open" } }
        if (@(Get-Captures $claudeAccount).Count -or @(Get-Captures $codexAccount).Count) { Fail "$Label left a capture in a seat profile" }
        if (@((Get-Api '/rooms?limit=100').items | Where-Object { $_.state -in @('running','waitingApproval') }).Count) { Fail "$Label left a room running" }
        foreach ($account in @($claudeAccount,$codexAccount)) { if (-not (Wait-AccountIdle $account 30)) { Fail "$Label left a process in $($account.Name)" } }
    }
    foreach ($account in @($claudeAccount,$codexAccount)) { if (-not (Wait-AccountIdle $account 60)) { Fail "the seat $($account.Name) is not idle before the drill" } }
    Clear-Captures $claudeAccount; Clear-Captures $codexAccount
    $script:drillDefaultEvidence = Join-Path $env:LOCALAPPDATA 'PoeRooms'
    $script:drillDefaultExisted = Test-Path -LiteralPath $script:drillDefaultEvidence
    foreach ($edition in $editions) {
        $label = "the drill under $($edition.Name)"
        $checkRun = Invoke-Drill $edition @('-StandIn')
        Write-Host $checkRun.Output
        if ($checkRun.Code -ne 0 -or $checkRun.Output -match '(?m)^FAIL ' -or -not $checkRun.Output.Contains('STAND-IN RUN') -or $checkRun.Output -notmatch '(?m)^PASS seat\.codex\.exe-folder') { Fail "check mode of $label exited $($checkRun.Code)" }
        Pass "check mode of $label passes against the stand-ins ($(@([regex]::Matches($checkRun.Output,'(?m)^(?:PASS|SKIP) ')).Count) PASS or SKIP lines)"

        $roomsBefore = Get-RoomCount
        $arguments = @('-Consent','-StandIn')
        if ($edition.Name -ne 'Windows PowerShell') { $arguments += @('-EvidenceRoot',(Join-Path $work 'drill-evidence')) }
        $consentRun = Invoke-Drill $edition $arguments
        Write-Host $consentRun.Output
        if ($consentRun.Code -ne 0) { Fail "$label with -Consent -StandIn exited $($consentRun.Code)" }
        if ($consentRun.Output -notmatch '(?m)^Evidence folder: (.+?)\s*$') { Fail "$label did not name its evidence folder" }
        $evidence = $Matches[1]
        $script:drillEvidence += @($evidence)
        $summary = [IO.File]::ReadAllText((Join-Path $evidence 'summary.json')) | ConvertFrom-Json
        $lines = @([IO.File]::ReadAllLines((Join-Path $evidence 'summary.txt')))
        Write-Host "summary.txt from $label`:"; foreach ($line in $lines) { Write-Host "  | $line" }
        foreach ($member in @('Verdict','ExitCode','Problems','StandIn','Notes','StartedUtc','EndedUtc','OsBuild','PowerShell','InstalledVersion','Brief','Limits','Seats','Rooms','Profiles','Cleanup','Evidence')) {
            if (-not $summary.PSObject.Properties[$member]) { Fail "summary.json from $label lacks $member" }
        }
        $turns = @($summary.Rooms | ForEach-Object { $_.Turns })
        foreach ($turn in $turns) {
            foreach ($member in @('Status','Diagnostic','InputTokens','OutputTokens','ProcessesStarted','PeakJobBytes','LimitProcesses','LimitProcessBytes','LimitJobBytes','Census','StderrHead','ExitCode','Capture')) {
                if (-not $turn.PSObject.Properties[$member]) { Fail "a turn in summary.json from $label lacks $member" }
            }
        }
        foreach ($seat in @($summary.Seats)) { foreach ($member in @('AccountSid','ExecutableSha256','RecognisedBuild')) { if (-not $seat.PSObject.Properties[$member]) { Fail "a seat in summary.json lacks $member" } } }
        foreach ($profile in @($summary.Profiles)) { foreach ($member in @('Appeared','Changed')) { if (-not $profile.PSObject.Properties[$member]) { Fail "a profile in summary.json lacks $member" } } }
        if ($summary.Verdict -cne 'PASS' -or -not $summary.StandIn -or @($summary.Notes)[0] -notlike 'STAND-IN RUN*' -or @($summary.Rooms).Count -ne 1 -or $summary.Rooms[0].FinalState -cne 'completed' -or
            $turns.Count -ne 2 -or @($turns | Where-Object { $_.Status -cne 'success' -or -not $_.Capture }).Count -or @($summary.Seats).Count -ne 2 -or
            ($summary.Seats | Where-Object Family -eq 'claude').AccountSid -cne $claudeAccount.Sid -or -not $summary.Cleanup.Complete -or
            $lines.Count -gt 60 -or @($lines | Where-Object { $_.Length -gt 100 }).Count -or $lines[0] -cne 'VERDICT: PASS (stand-in run, not evidence about a real client)' -or
            @(Get-ChildItem -LiteralPath (Join-Path $evidence 'captures') -Recurse -File).Count -ne 2) { Fail "unexpected evidence from $label in $evidence" }
        Assert-DrillLeftNothing $label
        if ((Get-RoomCount) -ne $roomsBefore + 1) { Fail "$label created $((Get-RoomCount) - $roomsBefore) rooms" }
        Pass "-Consent -StandIn under $($edition.Name) passes, writes summary.json with every member and a stand-in label, and leaves no window, capture, room or process"

        $roomsBefore = Get-RoomCount
        $real = Invoke-Drill $edition @('-Consent')
        if ($real.Code -eq 0 -or $real.Output -notmatch '(?m)^FAIL seat\.claude\.build' -or $real.Output -notmatch '(?m)^FAIL seat\.codex\.build' -or (Get-RoomCount) -ne $roomsBefore) {
            Write-Host $real.Output; Fail "$label with -Consent and unrecognised builds exited $($real.Code)"
        }
        Assert-DrillLeftNothing $label
        Pass "-Consent without -StandIn under $($edition.Name) exits $($real.Code) because the builds are not recognised, and creates no room"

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

    Step 'remove with a drill window open'
    Stop-Host
    Open-DrillWindow 'claude' $claudeAccount ([DateTime]::UtcNow.AddMinutes(45))
    $removed = Invoke-Enrolment 'remove' (Join-Path $work 'removed-early.txt')
    if ($removed.Code -or (Test-Path -LiteralPath "$root\rooms-seat-claude") -or (Test-Path -LiteralPath "$root\rooms-seat-codex") -or (Test-Path -LiteralPath (Get-PoeRoomDrillFolder $root)) -or
        (Get-ScheduledTask -TaskPath '\' -TaskName 'PoeRooms-Seat-Claude' -ErrorAction SilentlyContinue)) { Fail "Enable-RoomSeats -Remove with a drill window: $($removed.Output)" }
    Pass 'Enable-RoomSeats -Remove deletes the seat tasks, tickets and records and rooms-drill with the window in it'
    $again = Invoke-Enrolment 'enrol' (Join-Path $work 'after-remove.json')
    if ($again.Code) { Fail "re-enrolment after -Remove failed: $($again.Output)" }
    Pass 're-enrolment after -Remove succeeds'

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
    & $windowsPowerShell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $repo 'install\Uninstall.ps1')
    if ($LASTEXITCODE) { Fail "Uninstall.ps1 exited $LASTEXITCODE with planted entries in a seat folder" }
    $installed = $false
    if ((Test-Path -LiteralPath "$root\rooms-seat-claude") -or (Test-Path -LiteralPath "$root\rooms-seat-codex") -or (Test-Path -LiteralPath (Get-PoeRoomDrillFolder $root)) -or
        [IO.File]::ReadAllText($linkTarget) -cne 'host target') { Fail 'uninstall left a seat folder or rooms-drill, or changed the link target' }
    Pass 'uninstall completes with the planted file, link and drill window in the seat folders, and leaves the link target alone'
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
    if ($standInDir -and (Test-Path -LiteralPath $standInDir)) { try { Remove-Item -LiteralPath $standInDir -Recurse -Force } catch { $problems += "stand-in folder: $($_.Exception.Message)" } }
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
