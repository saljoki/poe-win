#Requires -RunAsAdministrator
# Revision 2, PR 3b-1: a Rooms host running as an ordinary account with two enrolled stand-in seats,
# through the installed payload and the HTTPS API. Disposable GitHub-hosted windows-2025 runner only.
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
        POE_DRILL_CLAUDE_EXE=(Join-Path $standInDir 'claude.exe');POE_DRILL_CODEX_EXE=(Join-Path $standInDir 'codex.exe')}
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
    [void](New-Item -ItemType Directory -Path $standInDir)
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
    $before = (Get-FileHash "$root\rooms-seat-claude\seat.json").Hash + (Get-FileHash "$root\rooms-seat-codex\seat.json").Hash
    foreach ($mode in @('same-account','host-as-seat','shim')) {
        $refused = Invoke-Enrolment $mode (Join-Path $work "$mode.json")
        if (-not $refused.Code) { Fail "enrolment accepted $mode" }
        Write-Host ($refused.Output.Trim() -split "`n" | Select-Object -Last 3)
    }
    $after = (Get-FileHash "$root\rooms-seat-claude\seat.json").Hash + (Get-FileHash "$root\rooms-seat-codex\seat.json").Hash
    if ($before -cne $after) { Fail 'a refused enrolment changed a seat record' }
    Pass 'enrolment refuses one account for two seats, the host as a seat and a shim, and changes no record'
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
    $import = Invoke-AsUser $hostAccount $windowsPowerShell @('-NoProfile','-NonInteractive','-Command',
        'Import-PfxCertificate -FilePath $env:POE_PFX -CertStoreLocation Cert:\CurrentUser\My -Password (ConvertTo-SecureString $env:POE_PFX_PASSWORD -AsPlainText -Force) | Out-Null') @{POE_PFX=$pfx;POE_PFX_PASSWORD=$pfxPassword}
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
    $busy = Start-AsUser $codexAccount (Join-Path ([Environment]::SystemDirectory) 'PING.EXE') @('-n','600','127.0.0.1')
    Start-Sleep -Seconds 2
    [void](Show-AccountProcesses $codexAccount 'the Codex seat with a left-over process')
    Assert-CodexRefused (Start-Room 'Busy Codex seat' 'fixture-complete' 'fixture-complete') 'runtime.seat_busy' 'a second process left running in the Codex seat'
    $busy.Kill($true); $busy.WaitForExit()
    if (-not (Wait-AccountIdle $codexAccount 30)) { Fail 'the Codex seat did not become idle' }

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
    } finally {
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
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
    if ($problems.Count) { throw ('Cleanup incomplete: ' + ($problems -join '; ')) }
    foreach ($item in $left) { Write-Host "LEFT profile of a deleted drill account: $item" }
    Pass "removed every account, task, folder and certificate the drill created; $($left.Count) loaded profile(s) left to the runner"
}
