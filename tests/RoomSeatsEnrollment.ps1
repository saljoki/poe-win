# Portable checks for install/Enable-RoomSeats.ps1 and install/RoomSeats.ps1 (Revision 2, PR 3b-1).
# Synthetic SIDs and disposable temporary folders only; no account, task or ACL is changed.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$install = Join-Path $PSScriptRoot '../install'
. (Join-Path $install 'RoomSeats.ps1')
function Expect-Refusal([scriptblock]$Action,[string]$Message,[string]$Name) {
    try { & $Action } catch { if ($_.Exception.Message -like "*$Message*") { Write-Output "PASS $Name"; return }; throw }
    throw "Missing refusal: $Name"
}
function Check([bool]$Value,[string]$Name) { if (-not $Value) { throw "FAIL $Name" }; Write-Output "PASS $Name" }

Check ((Get-PoeRoomSeatTaskName 'claude') -ceq 'PoeRooms-Seat-Claude' -and (Get-PoeRoomSeatTaskName 'codex') -ceq 'PoeRooms-Seat-Codex') 'seat task names are fixed per family'

# Decision 18: the same rule as ProgramDataAccess.Safe.
$users='S-1-5-32-545'; $someone='S-1-5-21-1111-2222-3333-1099'
function Evidence($Aces,[string]$Owner='S-1-5-32-544',[bool]$Exists=$true,[bool]$Plain=$true,[bool]$Dacl=$true) {
    [pscustomobject]@{Exists=$Exists;Plain=$Plain;Owner=$Owner;DaclPresent=$Dacl;Aces=@($Aces)}
}
$base=@([pscustomobject]@{Allow=$true;Sid='S-1-5-18';Mask=0x1F01FF},[pscustomobject]@{Allow=$true;Sid='S-1-5-32-544';Mask=0x1F01FF},
    [pscustomobject]@{Allow=$true;Sid=$users;Mask=0x1200A9})
Check (Test-PoeProgramDataGuard (Evidence $base)) 'decision 18: Administrators-owned folder with read-only Users is accepted'
Check (Test-PoeProgramDataGuard (Evidence $base 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464')) 'decision 18: TrustedInstaller may own the folder'
Check (Test-PoeProgramDataGuard (Evidence ($base+[pscustomobject]@{Allow=$false;Sid=$users;Mask=-1}))) 'decision 18: a deny entry is accepted'
foreach ($case in @(
    @('missing folder',(Evidence $base -Exists $false)),@('link or file',(Evidence $base -Plain $false)),
    @('user owner',(Evidence $base $someone)),@('no owner',(Evidence $base $null)),@('null DACL',(Evidence @() -Dacl $false)),
    @('unknown entry',(Evidence ($base+[pscustomobject]@{Allow=$true;Sid='';Mask=-1}))),
    @('CREATOR OWNER full control',(Evidence ($base+[pscustomobject]@{Allow=$true;Sid='S-1-3-0';Mask=0x1F01FF}))))) {
    Check (-not (Test-PoeProgramDataGuard $case[1])) "decision 18: refuses $($case[0])"
}
foreach ($bit in @(0x2,0x4,0x10,0x40,0x100,0x10000,0x40000,0x80000,0x02000000,0x10000000,0x40000000)) {
    foreach ($sid in @($users,'S-1-1-0',$someone)) {
        Check (-not (Test-PoeProgramDataGuard (Evidence ($base+[pscustomobject]@{Allow=$true;Sid=$sid;Mask=(0x1200A9 -bor $bit)})))) ('decision 18: refuses 0x{0:X} for {1}' -f $bit,$sid)
    }
}

# Decision 15: the host may read and run its seat task; nobody else but SYSTEM and Administrators has an entry.
$hostSid='S-1-5-21-1111-2222-3333-1050'
$sddl=Get-PoeRoomSeatTaskSddl $hostSid
Check ($sddl -ceq "D:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;0x1200a9;;;$hostSid)") 'decision 15: the seat task grants the host read and execute only'
Check (Test-PoeRoomSeatTaskSddl $sddl $hostSid) 'decision 15: the applied task access rules are accepted'
foreach ($case in @(@('another user',"$sddl(A;;0x1200a9;;;S-1-5-21-1111-2222-3333-1099)"),@('Users',"$sddl(A;;GRGX;;;BU)"),
    @('Authenticated Users',"$sddl(A;;GRGX;;;AU)"),@('the host with write',"D:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FA;;;$hostSid)"),
    @('no host entry','D:P(A;;FA;;;SY)(A;;FA;;;BA)'),@('the seat as principal',"$sddl(A;;0x1200a9;;;S-1-5-21-1111-2222-3333-1061)"))) {
    Check (-not (Test-PoeRoomSeatTaskSddl $case[1] $hostSid)) "decision 15: refuses task access for $($case[0])"
}
Expect-Refusal { Get-PoeRoomSeatTaskSddl 'S-1-5-18' } 'local account' 'decision 15: the host must be a local account'

# Decision 20: distinct accounts.
$tmp=Join-Path ([IO.Path]::GetTempPath()) ('poe-seats-'+[guid]::NewGuid().ToString('N'))
try {
    [IO.Directory]::CreateDirectory("$tmp/state")|Out-Null
    foreach ($role in @('Author','Reviewer')) { [IO.Directory]::CreateDirectory("$tmp/agent-$role")|Out-Null }
    $ids=@{worker='S-1-5-21-1-2-3-1001';operator='S-1-5-21-1-2-3-1002';chat='S-1-5-21-1-2-3-1003';live='S-1-5-21-1-2-3-1004';
        author='S-1-5-21-1-2-3-1005';reviewer='S-1-5-21-1-2-3-1006';runner='S-1-5-21-1-2-3-1007'}
    foreach ($name in @('worker','operator','chat','live')) { [IO.File]::WriteAllText("$tmp/state/$name.sid",$ids[$name]) }
    [IO.File]::WriteAllText("$tmp/agent-Author/role.json",(@{Sid=$ids.author}|ConvertTo-Json))
    [IO.File]::WriteAllText("$tmp/agent-Reviewer/role.json",(@{Sid=$ids.reviewer}|ConvertTo-Json))
    $claudeSid='S-1-5-21-1-2-3-1101'; $codexSid='S-1-5-21-1-2-3-1102'
    Assert-PoeRoomSeatIdentities -Root $tmp -HostSid $hostSid -Seats @{claude=$claudeSid;codex=$codexSid} -Operators @($ids.runner)
    Write-Output 'PASS decision 20: distinct host, seats and roles are accepted'
    Expect-Refusal { Assert-PoeRoomSeatIdentities -Root $tmp -HostSid $hostSid -Seats @{claude=$hostSid} -Operators @() } 'Rooms host' 'decision 20: a seat on the host account is refused'
    Expect-Refusal { Assert-PoeRoomSeatIdentities -Root $tmp -HostSid $hostSid -Seats @{claude=$claudeSid;codex=$claudeSid.ToLowerInvariant()} -Operators @() } 'distinct accounts' 'decision 20: one account for both seats is refused'
    foreach ($role in @('worker','operator','chat','live','author','reviewer')) {
        $roleSid=$ids[$role]
        Expect-Refusal { Assert-PoeRoomSeatIdentities -Root $tmp -HostSid $hostSid -Seats @{codex=$roleSid} -Operators @() } "the $role account" "decision 20: a seat on the $role account is refused"
        Expect-Refusal { Assert-PoeRoomSeatIdentities -Root $tmp -HostSid $roleSid -Seats @{codex=$codexSid} -Operators @() } "the $role account" "decision 20: a host on the $role account is refused"
    }
    Expect-Refusal { Assert-PoeRoomSeatIdentities -Root $tmp -HostSid $hostSid -Seats @{claude=$ids.runner} -Operators @($ids.runner) } 'the operator account' 'decision 20: a seat on the account running enrolment is refused'

    # -Remove and Uninstall.ps1 delete the ticket, its temporary files and the record, and nothing else.
    $seat=[IO.Directory]::CreateDirectory("$tmp/rooms-seat-codex").FullName
    foreach ($name in @('seat.json','ticket.json',('ticket-'+[guid]::NewGuid().ToString('N')+'.tmp'))) { [IO.File]::WriteAllText((Join-Path $seat $name),'x') }
    Remove-PoeRoomSeatDirectory $seat
    Check (-not [IO.Directory]::Exists($seat)) 'seat folder with only its record, ticket and temporary ticket is removed'
    [IO.Directory]::CreateDirectory($seat)|Out-Null
    [IO.File]::WriteAllText((Join-Path $seat 'seat.json'),'x'); [IO.File]::WriteAllText((Join-Path $seat 'operator-notes.txt'),'keep')
    Expect-Refusal { Remove-PoeRoomSeatDirectory $seat } 'Unexpected content' 'seat removal stops on content it did not create'
    Check ([IO.File]::Exists((Join-Path $seat 'operator-notes.txt')) -and -not [IO.File]::Exists((Join-Path $seat 'seat.json'))) 'seat removal keeps the unexpected file'
    Remove-PoeRoomSeatDirectory "$tmp/rooms-seat-claude"
    Write-Output 'PASS seat removal ignores an absent folder'
} finally { if ([IO.Directory]::Exists($tmp)) { [IO.Directory]::Delete($tmp,$true) } }

# Mirrors WindowsSeat.Validate.
Assert-PoeSeatExecutableName 'claude' 'C:\Tools\claude.exe' $null
Assert-PoeSeatExecutableName 'codex' 'C:\Tools\Codex.EXE' $null
Assert-PoeSeatExecutableName 'codex' 'C:\node\node.exe' 'C:\npm\codex\bin\codex.js'
Write-Output 'PASS enrolment accepts <family>.exe and node.exe with a pinned entry point'
foreach ($case in @(@('claude','C:\Tools\claude.cmd',$null),@('claude','C:\Tools\claude.ps1',$null),@('codex','C:\Tools\codex.bat',$null),
    @('codex','C:\Tools\claude.exe',$null),@('codex','codex.exe',$null),@('codex','\\server\share\codex.exe',$null),
    @('codex','C:\node\node.exe','C:\npm\codex.ps1'),@('codex','C:\Tools\codex.exe','C:\npm\codex.js'))) {
    Expect-Refusal { Assert-PoeSeatExecutableName $case[0] $case[1] $case[2] } 'seat' "enrolment refuses $($case[1]) for $($case[0])"
}

# The printed fragment holds no consent and no accepted risk.
$records=@([pscustomobject]@{Family='claude';AgentId='a';ProviderId='b';ModelId='m';AccountSid='s';Executable='C:\x\claude.exe';ExecutableSha256='h';ScriptSha256=$null},
    [pscustomobject]@{Family='codex';AgentId='c';ProviderId='d';ModelId='n';AccountSid='t';Executable='C:\x\node.exe';ExecutableSha256='i';ScriptSha256='j'})
$fragment=(Get-PoeRoomSeatFragment $records) | ConvertFrom-Json
$names=@($fragment.Seats | ForEach-Object { $_.PSObject.Properties.Name -join ',' })
Check ($fragment.Seats.Count -eq 2 -and $names[0] -ceq 'Family,AgentId,ProviderId,ModelId,AccountSid,Executable,ExecutableSha256' -and
    $names[1] -ceq 'Family,AgentId,ProviderId,ModelId,AccountSid,Executable,ExecutableSha256,ScriptSha256') 'the Seats fragment has the seat fields and no OperatorConsentUtc or AcceptedRisks'

# Decision 17: no shipped installer file accepts a risk for the owner.
$shipped=@(Get-ChildItem -LiteralPath $install -Filter '*.ps1' -Recurse | Where-Object { (Get-Content -Raw -LiteralPath $_.FullName) -match 'apply_patch_reads' })
Check ($shipped.Count -eq 0) 'decision 17: no installer names an accepted risk code'

# Enable-RoomSeats.ps1 checks %ProgramData%\OpenAI and every identity before its first change.
$command=Get-Command (Join-Path $install 'Enable-RoomSeats.ps1')
$text=$command.ScriptBlock.Ast.Extent.Text
$firstChange=$text.IndexOf('# Changes start here.',[StringComparison]::Ordinal)
foreach ($guard in @('Test-PoeProgramDataGuard $evidence','Assert-PoeRoomSeatIdentities','Assert-PoeSeatExecutableName','Get-PoeLocalSid $RoomsHost')) {
    $at=$text.IndexOf($guard,[StringComparison]::Ordinal)
    Check ($at -ge 0 -and $firstChange -gt $at) "Enable-RoomSeats checks $guard before its first change"
}
foreach ($write in @('New-PoeProgramDataGuard $openAi','Enable-PoeBatchLogon','Register-PoeRoomSeatTask','Set-Acl','WriteAllText')) {
    $at=$text.IndexOf($write,[StringComparison]::Ordinal)
    Check ($at -gt $firstChange) "Enable-RoomSeats changes $write only after its checks"
}
Check ($command.Parameters['Remove'].SwitchParameter -and $command.Parameters.ContainsKey('RoomsHost') -and
    -not $command.Parameters.ContainsKey('AcceptedRisks') -and -not $command.Parameters.ContainsKey('OperatorConsentUtc')) 'Enable-RoomSeats has -Remove and no consent or risk parameter'
$tasks=[regex]::Matches($text,"'(Poe[A-Za-z]+-[A-Za-z-]+)'") | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique
Check ((@($tasks) -join ',') -ceq 'PoeRooms-Seat-Claude,PoeRooms-Seat-Codex') 'Enable-RoomSeats names only the seat tasks'
$uninstall=Get-Content -Raw -LiteralPath (Join-Path $install 'Uninstall.ps1')
Check ($uninstall.Contains("'PoeRooms-Seat-Claude','PoeRooms-Seat-Codex'") -and $uninstall.Contains('Remove-PoeRoomSeatDirectory')) 'Uninstall removes the seat tasks and folders'
$batch=Get-Content -Raw -LiteralPath (Join-Path $install 'BatchLogon.ps1')
Check ($batch.Contains("'PoeRooms-Seat-Claude','PoeRooms-Seat-Codex'")) 'batch logon grants for seat accounts stay while their tasks exist'
