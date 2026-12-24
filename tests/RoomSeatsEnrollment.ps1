# Portable checks for install/Enable-RoomSeats.ps1 and install/RoomSeats.ps1 (Revision 2, PR 3b-1).
# Synthetic SIDs and disposable temporary folders only; no account, task or ACL is changed.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$install = Join-Path $PSScriptRoot '../install'
. (Join-Path $install 'RoomSeats.ps1')
function Expect-Refusal([scriptblock]$Action,[string]$Message,[string]$Name) {
    try { & $Action } catch { if ($_.Exception.Message -like "*$Message*") { Write-Output "PASS $Name"; return }; throw "FAIL $Name (refused for another reason: $($_.Exception.Message))" }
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
# Where a client executable may live (audit of Part A): the executable's folder, and every ancestor.
$ti='S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464'
function Ace([string]$Sid,[long]$Mask,[bool]$InheritOnly=$false) { [pscustomobject]@{Allow=$true;Sid=$Sid;Mask=$Mask;InheritOnly=$InheritOnly} }
function Folder([string]$Owner,$Aces) { [pscustomobject]@{Exists=$true;Plain=$true;Owner=$Owner;DaclPresent=$true;Aces=@($Aces)} }
# C:\ on Windows 11: O:<TrustedInstaller> D:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)(A;OICIIO;SDGXGWGR;;;AU)(A;;LC;;;AU)
$driveRoot=Folder $ti @((Ace 'S-1-5-18' 0x1F01FF),(Ace 'S-1-5-32-544' 0x1F01FF),(Ace 'S-1-5-32-545' 0x1200A9),(Ace 'S-1-5-11' 0xE0010000 $true),(Ace 'S-1-5-11' 0x4))
# C:\Program Files: O:<TrustedInstaller> D:PAI(A;CIIO;GA;;;CO)(A;;FA;;;TI)(A;CIIO;GA;;;TI)(A;;0x1301bf;;;SY)(A;OICIIO;GA;;;SY)(A;;0x1301bf;;;BA)
# (A;OICIIO;GA;;;BA)(A;;0x1200a9;;;BU)(A;OICIIO;GXGR;;;BU)(A;;0x1200a9;;;AC)(A;OICIIO;GXGR;;;AC)(A;;0x1200a9;;;S-1-15-2-2)(A;OICIIO;GXGR;;;S-1-15-2-2)
$programFiles=Folder $ti @((Ace 'S-1-3-0' 0x10000000 $true),(Ace $ti 0x1F01FF),(Ace $ti 0x10000000 $true),(Ace 'S-1-5-18' 0x1301BF),(Ace 'S-1-5-18' 0x10000000 $true),
    (Ace 'S-1-5-32-544' 0x1301BF),(Ace 'S-1-5-32-544' 0x10000000 $true),(Ace 'S-1-5-32-545' 0x1200A9),(Ace 'S-1-5-32-545' 0xA0000000 $true),
    (Ace 'S-1-15-2-1' 0x1200A9),(Ace 'S-1-15-2-1' 0xA0000000 $true),(Ace 'S-1-15-2-2' 0x1200A9),(Ace 'S-1-15-2-2' 0xA0000000 $true))
Check ((Test-PoeAncestorFolderEvidence $driveRoot) -and (Test-PoeAncestorFolderEvidence $programFiles)) 'executable location: the default rules of C:\ and C:\Program Files pass the ancestor rule'
Check (-not (Test-PoeExecutableFolderEvidence $programFiles)) 'executable location: a folder with the rules of C:\Program Files (CREATOR OWNER full control on children) fails the executable folder rule'
$userWritable=Folder 'S-1-5-32-544' @((Ace 'S-1-5-18' 0x1F01FF),(Ace 'S-1-5-32-544' 0x1F01FF),(Ace 'S-1-5-11' 0x1301BF))
Check (-not (Test-PoeAncestorFolderEvidence $userWritable) -and -not (Test-PoeExecutableFolderEvidence $userWritable)) 'executable location: a folder Authenticated Users may modify fails both rules'
foreach ($bit in @(0x40,0x10000,0x40000,0x80000,0x02000000,0x10000000)) {
    Check (-not (Test-PoeAncestorFolderEvidence (Folder $ti @((Ace 'S-1-5-18' 0x1F01FF),(Ace 'S-1-5-32-545' (0x1200A9 -bor $bit)))))) ('executable location: an ancestor granting Users 0x{0:X} fails' -f $bit)
}
Check (Test-PoeAncestorFolderEvidence (Folder $ti @((Ace 'S-1-5-18' 0x1F01FF),(Ace 'S-1-5-32-545' 0x10000 $true)))) 'executable location: an inherit-only entry grants nothing on the ancestor itself'
Check (-not (Test-PoeAncestorFolderEvidence (Folder 'S-1-5-21-1-2-3-1001' @((Ace 'S-1-5-18' 0x1F01FF)))) -and
    -not (Test-PoeAncestorFolderEvidence ([pscustomobject]@{Exists=$true;Plain=$false;Owner=$ti;DaclPresent=$true;Aces=@()})) -and
    -not (Test-PoeAncestorFolderEvidence ([pscustomobject]@{Exists=$false;Plain=$false;Owner=$null;DaclPresent=$false;Aces=@()})) -and
    -not (Test-PoeAncestorFolderEvidence (Folder $ti @((Ace '' -1))))) 'executable location: an ancestor owned by a user, a link, a missing one or one with an unreadable entry fails'
$protectedFolder=Folder 'S-1-5-32-544' @((Ace 'S-1-5-18' 0x1F01FF),(Ace 'S-1-5-32-544' 0x1F01FF),(Ace 'S-1-5-32-545' 0x1200A9))
Check (Test-PoeExecutableFolderEvidence $protectedFolder) 'executable location: a folder with protected rules (SYSTEM and Administrators full, Users read) passes'
Check ((@(Get-PoeAncestorPaths 'C:\Program Files\PoeClients\claude-code-2.1.335\package') -join '|') -ceq 'C:\Program Files\PoeClients\claude-code-2.1.335|C:\Program Files\PoeClients|C:\Program Files|C:\') 'executable location: the ancestors run up to the drive root'
$exeFolder='C:\Program Files\PoeClients\claude'
$map=@{$exeFolder=$protectedFolder;'C:\Program Files\PoeClients'=$protectedFolder;'C:\Program Files'=$programFiles;'C:\'=$driveRoot}
Check ($null -eq (Get-PoeExecutableLocationFault $exeFolder $map)) 'executable location: a protected folder under the default Program Files and C:\ passes'
$map['C:\Program Files\PoeClients']=$userWritable
Check ((Get-PoeExecutableLocationFault $exeFolder $map) -ceq 'C:\Program Files\PoeClients') 'executable location: the first ancestor that fails is named'
$map['C:\Program Files\PoeClients']=$protectedFolder; $map[$exeFolder]=$programFiles
Check ((Get-PoeExecutableLocationFault $exeFolder $map) -ceq $exeFolder) 'executable location: an executable folder that fails its rule is named'
# Enrolment's refusal (from the review of Part B): the same rules, with a message that names the folder and says what to do.
Check ((Get-PoeWindowsParent 'C:\Program Files\PoeClients\claude.exe') -ceq 'C:\Program Files\PoeClients' -and (Get-PoeWindowsParent 'C:\claude.exe') -ceq 'C:\') 'enrolment: the folder of a client is read from its Windows path'
$exeFile="$exeFolder\claude.exe"
$map[$exeFolder]=$protectedFolder
Check ($null -eq (Get-PoeExecutableLocationRefusal 'claude' 'executable' $exeFile $map)) 'enrolment: a client in a protected folder under the default Program Files is accepted'
$map[$exeFolder]=$programFiles
$message=Get-PoeExecutableLocationRefusal 'claude' 'executable' $exeFile $map
Check ($message.Contains("The claude executable $exeFile is in $exeFolder,") -and $message.Contains('Enrolment changed nothing') -and
    $message.Contains("icacls `"$exeFolder`" /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-32-545:(OI)(CI)RX'") -and
    $message.Contains("icacls `"$exeFolder`" /setowner '*S-1-5-32-544'")) 'enrolment: a client folder that inherits the rules of Program Files is refused, naming it, with the icacls commands of release.md'
$map[$exeFolder]=$userWritable
Check ((Get-PoeExecutableLocationRefusal 'codex' 'script' $exeFile $map).Contains("The codex script $exeFile is in $exeFolder,")) 'enrolment: a script in a folder Users may write is refused, naming it'
$map[$exeFolder]=$protectedFolder; $map['C:\Program Files\PoeClients']=$userWritable
$message=Get-PoeExecutableLocationRefusal 'claude' 'executable' $exeFile $map
Check ($message.Contains('is under C:\Program Files\PoeClients, which an ordinary account could rename') -and $message.Contains('Enrolment changed nothing')) 'enrolment: a client under a folder an ordinary account may rename is refused, naming that folder'
$map['C:\Program Files\PoeClients']=$protectedFolder; $map.Remove('C:\')
Check ((Get-PoeExecutableLocationRefusal 'claude' 'executable' $exeFile $map).Contains('is under C:\,')) 'enrolment: a folder whose rules could not be read is refused'
$map['C:\']=$driveRoot; $map.Remove($exeFolder)
Check (-not (Test-PoeExecutableFolderEvidence $null) -and (Get-PoeExecutableLocationFault $exeFolder $map) -ceq $exeFolder -and
    (Get-PoeExecutableLocationRefusal 'claude' 'executable' $exeFile $map).Contains("is in $exeFolder,")) 'executable location: an executable folder whose rules could not be read fails the rule and is named'
$map[$exeFolder]=$protectedFolder
# Decision 25 as amended after the audit of Part B: the capture folder's rules.
$seatSidA='S-1-5-21-1111-2222-3333-1101'
function FamilyAce([string]$Sid,[long]$Mask,[int]$Flags=0) { [pscustomobject]@{Allow=$true;Sid=$Sid;Mask=$Mask;InheritOnly=(($Flags -band 0x8) -ne 0);Flags=$Flags} }
$ownerRights=FamilyAce 'S-1-3-4' 0x20000 9
$familyBase=@((FamilyAce 'S-1-5-18' 0x1F01FF 3),(FamilyAce 'S-1-5-32-544' 0x1F01FF 3),$ownerRights)
Check ((Test-PoeRoomDrillFamilyEvidence (Folder 'S-1-5-32-544' ($familyBase+(FamilyAce $seatSidA 0x1200A3))) $seatSidA) -and
    (Test-PoeRoomDrillFamilyEvidence (Folder 'S-1-5-32-544' ($familyBase+(FamilyAce $seatSidA 0x3))) $seatSidA)) 'decision 25: a capture folder owned by Administrators in which only the seat may list and create files, with the OWNER RIGHTS entry, passes'
foreach ($case in @(@('the seat may create a subfolder',(Folder 'S-1-5-32-544' ($familyBase+(FamilyAce $seatSidA 0x1200A7)))),
    @('the seat may delete children',(Folder 'S-1-5-32-544' ($familyBase+(FamilyAce $seatSidA 0x1200E3)))),
    @('the seat may change permissions',(Folder 'S-1-5-32-544' ($familyBase+(FamilyAce $seatSidA 0x1600A3)))),
    @('the seat may write attributes',(Folder 'S-1-5-32-544' ($familyBase+(FamilyAce $seatSidA 0x1201A3)))),
    @('the seat entry is inherited by files',(Folder 'S-1-5-32-544' ($familyBase+(FamilyAce $seatSidA 0x1200A3 1)))),
    @('the seat entry is inherited by folders',(Folder 'S-1-5-32-544' ($familyBase+(FamilyAce $seatSidA 0x1200A3 2)))),
    @('the seat may not create files',(Folder 'S-1-5-32-544' ($familyBase+(FamilyAce $seatSidA 0x1200A1)))),
    @('another account has an entry',(Folder 'S-1-5-32-544' ($familyBase+(FamilyAce $seatSidA 0x1200A3)+(FamilyAce 'S-1-5-32-545' 0x1200A9)))),
    @('TrustedInstaller has an allow entry',(Folder 'S-1-5-32-544' ($familyBase+(FamilyAce $seatSidA 0x1200A3)+(FamilyAce 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464' 0x1)))),
    @('another seat has the entry',(Folder 'S-1-5-32-544' ($familyBase+(FamilyAce 'S-1-5-21-1111-2222-3333-1102' 0x1200A3)))),
    @('the seat has two entries',(Folder 'S-1-5-32-544' ($familyBase+(FamilyAce $seatSidA 0x1200A3)+(FamilyAce $seatSidA 0x3)))),
    @('the seat has no entry',(Folder 'S-1-5-32-544' $familyBase)),
    @('the OWNER RIGHTS entry is missing',(Folder 'S-1-5-32-544' @((FamilyAce 'S-1-5-18' 0x1F01FF 3),(FamilyAce 'S-1-5-32-544' 0x1F01FF 3),(FamilyAce $seatSidA 0x1200A3)))),
    @('there are two OWNER RIGHTS entries',(Folder 'S-1-5-32-544' ($familyBase+$ownerRights+(FamilyAce $seatSidA 0x1200A3)))),
    @('the OWNER RIGHTS entry grants more than READ_CONTROL',(Folder 'S-1-5-32-544' @((FamilyAce 'S-1-5-18' 0x1F01FF 3),(FamilyAce 'S-1-5-32-544' 0x1F01FF 3),(FamilyAce 'S-1-3-4' 0x20002 9),(FamilyAce $seatSidA 0x1200A3)))),
    @('the OWNER RIGHTS entry applies to the folder itself',(Folder 'S-1-5-32-544' @((FamilyAce 'S-1-5-18' 0x1F01FF 3),(FamilyAce 'S-1-5-32-544' 0x1F01FF 3),(FamilyAce 'S-1-3-4' 0x20000 1),(FamilyAce $seatSidA 0x1200A3)))),
    @('the OWNER RIGHTS entry is inherited by subfolders',(Folder 'S-1-5-32-544' @((FamilyAce 'S-1-5-18' 0x1F01FF 3),(FamilyAce 'S-1-5-32-544' 0x1F01FF 3),(FamilyAce 'S-1-3-4' 0x20000 11),(FamilyAce $seatSidA 0x1200A3)))),
    @('the seat owns it',(Folder $seatSidA ($familyBase+(FamilyAce $seatSidA 0x1200A3)))),
    @('it is a link',([pscustomobject]@{Exists=$true;Plain=$false;Owner=$null;DaclPresent=$false;Aces=@()})),
    @('it is missing',$null))) {
    Check (-not (Test-PoeRoomDrillFamilyEvidence $case[1] $seatSidA)) "decision 25: a capture folder fails when $($case[0])"
}
# The rules enrolment writes, read back through the portable SDDL reader, pass the rule; the exact match decides
# whether an existing capture folder is kept or created again.
$familySddl=Get-PoeRoomDrillFamilySddl $seatSidA
Check ($familySddl -ceq "O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OIIO;RC;;;S-1-3-4)(A;;0x1200a3;;;$seatSidA)") 'decision 25: the capture folder''s rules: SYSTEM and Administrators full control, OWNER RIGHTS READ_CONTROL on files only, the seat list and create files on the folder only'
$exact=[pscustomobject]@{Exists=$true;Plain=$true;Owner='S-1-5-32-544';DaclPresent=$true;Protected=$true;Aces=@($familyBase+(FamilyAce $seatSidA 0x1200A3))}
Check (Test-PoeRoomDrillFamilyExact $exact $seatSidA) 'decision 25: a capture folder with exactly the rules enrolment gives it is kept'
foreach ($case in @(@('inheritance is on',@{Protected=$false}),@('the owner is SYSTEM',@{Owner='S-1-5-18'}),@('the seat may only list and create files',@{Aces=@($familyBase+(FamilyAce $seatSidA 0x3))}),
    @('an extra deny entry is present',@{Aces=@($familyBase+(FamilyAce $seatSidA 0x1200A3)+[pscustomobject]@{Allow=$false;Sid='S-1-1-0';Mask=0x1;InheritOnly=$false;Flags=0})}))) {
    $copy=[pscustomobject]@{Exists=$true;Plain=$true;Owner='S-1-5-32-544';DaclPresent=$true;Protected=$true;Aces=$exact.Aces}
    foreach ($key in $case[1].Keys) { $copy.$key=$case[1][$key] }
    Check (-not (Test-PoeRoomDrillFamilyExact $copy $seatSidA)) "decision 25: a capture folder is created again when $($case[0])"
}
# Decision 25 as amended: the window file is UTF-8 without a byte-order mark.
$bytes=Get-PoeDrillWindowBytes ([DateTime]::SpecifyKind([DateTime]'2026-12-04T10:00:00',[DateTimeKind]::Utc)) ([DateTime]::SpecifyKind([DateTime]'2026-12-04T10:45:00',[DateTimeKind]::Utc))
Check ($bytes[0] -eq [byte][char]'{' -and [Text.Encoding]::UTF8.GetString($bytes) -ceq '{"OpenedUtc":"2026-12-04T10:00:00Z","ExpiresUtc":"2026-12-04T10:45:00Z"}') 'decision 25: the window file is {"OpenedUtc","ExpiresUtc"} in UTF-8 with no byte-order mark'

Check ($sddl -ceq "D:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;0x1200a9;;;$hostSid)") 'decision 15: the seat task grants the host read and execute only'
Check (Test-PoeRoomSeatTaskSddl $sddl $hostSid) 'decision 15: the applied task access rules are accepted'
foreach ($case in @(@('another user',"$sddl(A;;0x1200a9;;;S-1-5-21-1111-2222-3333-1099)"),@('Users',"$sddl(A;;GRGX;;;BU)"),
    @('Authenticated Users',"$sddl(A;;GRGX;;;AU)"),@('the host with write',"D:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FA;;;$hostSid)"),
    @('no host entry','D:P(A;;FA;;;SY)(A;;FA;;;BA)'),@('the seat as principal',"$sddl(A;;0x1200a9;;;S-1-5-21-1111-2222-3333-1061)"))) {
    Check (-not (Test-PoeRoomSeatTaskSddl $case[1] $hostSid)) "decision 15: refuses task access for $($case[0])"
}
Expect-Refusal { Get-PoeRoomSeatTaskSddl 'S-1-5-18' } 'local account' 'decision 15: the host must be a local account'

# Usage holds (#174): the folder's rules, and what enrolment does when it exists, is missing or has other rules.
$holdSddl=Get-PoeSeatHoldSddl $hostSid
Check ($holdSddl -ceq "O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1301bf;;;$hostSid)") 'usage holds: SYSTEM and Administrators have full control of the folder, the host may modify, and nobody else has access'
Expect-Refusal { Get-PoeSeatHoldSddl 'S-1-5-32-545' } 'local account' 'usage holds: the host must be a local account'
$holdAces=@((FamilyAce 'S-1-5-18' 0x1F01FF 3),(FamilyAce 'S-1-5-32-544' 0x1F01FF 3),(FamilyAce $hostSid 0x1301BF 3))
function HoldFolder($Change=@{}) {
    $folder=[pscustomobject]@{Exists=$true;Plain=$true;Owner='S-1-5-32-544';DaclPresent=$true;Protected=$true;Aces=$holdAces}
    foreach ($key in $Change.Keys) { $folder.$key=$Change[$key] }
    return $folder
}
Check ((Test-PoeSeatHoldFolder (HoldFolder) $hostSid) -and (Test-PoeSeatHoldFolder (HoldFolder @{Owner='S-1-5-18'}) $hostSid)) 'usage holds: a folder with the expected rules is kept'
$otherHost=@($holdAces[0..1])+(FamilyAce $someone 0x1301BF 3)
foreach ($case in @(@('a link or file',@{Plain=$false}),@('the host as owner',@{Owner=$hostSid}),@('TrustedInstaller as owner',@{Owner=$ti}),@('inheritance on',@{Protected=$false}),@('no DACL',@{DaclPresent=$false;Aces=@()}),
    @('a seat that may read',@{Aces=$holdAces+(FamilyAce $seatSidA 0x120089 3)}),@('Users that may read',@{Aces=$holdAces+(FamilyAce $users 0x1200A9 3)}),
    @('another host account',@{Aces=$otherHost}),@('no host entry',@{Aces=$holdAces[0..1]}),@('a host that may only read',@{Aces=@($holdAces[0..1])+(FamilyAce $hostSid 0x1200A9 3)}),
    @('a host with full control',@{Aces=@($holdAces[0..1])+(FamilyAce $hostSid 0x1F01FF 3)}),@('a host entry that files do not inherit',@{Aces=@($holdAces[0..1])+(FamilyAce $hostSid 0x1301BF 2)}),
    @('a deny entry',@{Aces=$holdAces+[pscustomobject]@{Allow=$false;Sid=$hostSid;Mask=0x2;Flags=3}}),@('a denied host',@{Aces=@($holdAces[0..1])+[pscustomobject]@{Allow=$false;Sid=$hostSid;Mask=0x1301BF;Flags=3}}))) {
    Check (-not (Test-PoeSeatHoldFolder (HoldFolder $case[1]) $hostSid)) "usage holds: refuses a folder with $($case[0])"
}
# The files in it: the host must accept each one at start-up, so the operator's own access does not count.
$holdOperator='S-1-5-21-1111-2222-3333-1001'
function HoldFile($Change=@{}) {
    $file=[pscustomobject]@{Exists=$true;Plain=$true;Owner=$hostSid;DaclPresent=$true;Protected=$false;Aces=@((FamilyAce 'S-1-5-18' 0x1F01FF 16),(FamilyAce 'S-1-5-32-544' 0x1F01FF 16),(FamilyAce $hostSid 0x1301BF 16))}
    foreach ($key in $Change.Keys) { $file.$key=$Change[$key] }
    return $file
}
foreach ($owner in @($hostSid,'S-1-5-32-544','S-1-5-18',$holdOperator)) { Check (Test-PoeSeatHoldFile (HoldFile @{Owner=$owner}) $hostSid $holdOperator) "usage holds: a file with the folder's rules may belong to $owner" }
$fileAces=(HoldFile).Aces
foreach ($case in @(@('a link or folder',@{Plain=$false}),@('a seat as owner',@{Owner=$seatSidA}),@('no DACL',@{DaclPresent=$false;Aces=@()}),@('an entry for the operator',@{Aces=$fileAces+(FamilyAce $holdOperator 0x1F01FF)}),
    @('an entry for a seat',@{Aces=$fileAces+(FamilyAce $seatSidA 0x120089)}),@('no entry for the host',@{Aces=$fileAces[0..1]}),@('a host that may only read',@{Aces=@($fileAces[0..1])+(FamilyAce $hostSid 0x1200A9)}),
    @('a deny entry',@{Aces=$fileAces+[pscustomobject]@{Allow=$false;Sid=$hostSid;Mask=0x1;Flags=0}}))) {
    Check (-not (Test-PoeSeatHoldFile (HoldFile $case[1]) $hostSid $holdOperator)) "usage holds: refuses a file with $($case[0])"
}
$holdTmp=Join-Path ([IO.Path]::GetTempPath()) ('poe-holds-'+[guid]::NewGuid().ToString('N'))
try {
    $holdState=[IO.Directory]::CreateDirectory((Join-Path $holdTmp 'state')).FullName
    $holdData=Join-Path $holdTmp 'PoeWin'; $holds=Join-Path $holdData 'seat-holds'; $aside="$holds.old"; $ready="$holds.ready"
    $userFolder=Evidence ($base+[pscustomobject]@{Allow=$true;Sid=$someone;Mask=0x1F01FF}) $someone
    $liveRecord=Join-Path $holdState 'live-status-owned'
    & {
        $script:rules=@{}; $script:made=@(); $script:exposed=$false; $script:onCreate=$null
        function New-PoeFolderSecurity([string]$Sddl) { $Sddl }
        function New-PoeProtectedFolder([string]$Path,$Acl) { $script:made+=$Acl; [void][IO.Directory]::CreateDirectory($Path); if ($script:onCreate) { & $script:onCreate } }
        function Get-PoeEntryEvidence([string]$Path,[bool]$Directory) {
            if ($script:rules.ContainsKey($Path)) { return $script:rules[$Path] }
            if (-not (Test-PoeEntryPresent $Path)) { return (Evidence $base -Exists $false) }
            if (-not $Directory) { return (HoldFile) }
            if ($Path -cin @($holds,$aside,$ready)) { return $(if ($script:exposed) { HoldFolder @{Protected=$false} } else { HoldFolder }) }
            return (Evidence $base)
        }
        function Assert-Holds([switch]$Move) { Assert-PoeSeatHoldLocation $holdData $hostSid $holdOperator -Move:$Move }
        function Clear-Holds { foreach ($folder in [IO.Directory]::GetDirectories($holdTmp,'PoeWin*')) { [IO.Directory]::Delete($folder,$true) }; [IO.File]::Delete($liveRecord); $script:rules=@{}; $script:made=@(); $script:onCreate=$null }
        Check ($null -eq (Assert-Holds) -and -not (Test-PoeEntryPresent $holdData)) 'usage holds: the check changes nothing when the folders do not exist yet'
        New-PoeSeatHoldFolder $holdState $holdData $hostSid
        Check (($script:made -join ' ') -ceq "O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;;0x100020;;;BU) $holdSddl" -and [IO.Directory]::Exists($holds) -and
            [IO.File]::ReadAllText($liveRecord) -ceq 'PoeWin live status v1' -and @([IO.Directory]::GetDirectories($holdTmp)).Count -eq 2) 'usage holds: enrolment creates %ProgramData%\PoeWin, records it as its own for the live lane, and creates seat-holds in it'
        $record=Join-Path $holds 'claude-x.hold.json'; [IO.File]::WriteAllText($record,'held'); $script:made=@()
        Check ($null -eq (Assert-Holds) -and $null -eq (Assert-Holds -Move)) 'usage holds: nothing moves when the records already belong to this host'
        New-PoeSeatHoldFolder $holdState $holdData $hostSid
        Check ($script:made.Count -eq 0 -and [IO.File]::ReadAllText($record) -ceq 'held') 'usage holds: enrolling again leaves the folder and its records as they are'
        $ordinary=@(@('a parent Users may write',$holdData,(Evidence ($base+[pscustomobject]@{Allow=$true;Sid=$users;Mask=0x6})),'Correct its owner'),
            @('a linked parent',$holdData,(Evidence $base -Plain $false),'Correct its owner'),
            @('a hold folder a seat may read',$holds,(HoldFolder @{Aces=$holdAces+(FamilyAce $seatSidA 0x120089 3)}),'Do not delete it'),
            @('a hold folder Users may change',$holds,(HoldFolder @{Aces=@($holdAces[0..1])+(FamilyAce $users 0x1301BF 3)}),'Do not delete it'),
            @('a record that keeps the rules of another folder',$record,(HoldFile @{Aces=$fileAces+(FamilyAce $holdOperator 0x1F01FF)}),'Do not delete it*copy it back'))
        foreach ($move in @($false,$true)) {
            foreach ($case in $ordinary) {
                $script:rules=@{$case[1]=$case[2]}
                Expect-Refusal { Assert-Holds -Move:$move } "$($case[1]) *Enrolment changed nothing.*$($case[3])" "usage holds: enrolment $(if ($move) { 'with -MoveSeatHolds ' })stops before any change at $($case[0])"
            }
        }
        # An account that a record names as a seat never gets the folder, whether or not its enrolment was removed since.
        foreach ($trace in @('','.lock','.tmp')) {
            $own=Join-Path $holds "codex-$hostSid.hold.json$trace"; [IO.File]::WriteAllText($own,'')
            foreach ($case in @(@($false,$otherHost,'without -MoveSeatHolds'),@($true,$otherHost,'with -MoveSeatHolds'),@($false,$holdAces,'when the folder is already its own'))) {
                $script:rules=@{$holds=(HoldFolder @{Aces=$case[1]});$record=(HoldFile @{Aces=@($fileAces[0..1])+(FamilyAce $someone 0x1301BF 16)})}
                Expect-Refusal { Assert-Holds -Move:$case[0] } "codex-$hostSid.hold.json$trace names the account given as -RoomsHost as a seat*Enrolment changed nothing." "usage holds: a host that codex-<SID>.hold.json$trace names as a seat is refused $($case[2])"
            }
            [IO.File]::Delete($own)
        }
        [IO.File]::WriteAllText((Join-Path $holds "codex-${hostSid}1.hold.json"),''); $script:rules=@{}
        Check ($null -eq (Assert-Holds)) 'usage holds: a seat whose SID only begins like the host''s is another account'
        [IO.File]::Delete((Join-Path $holds "codex-${hostSid}1.hold.json"))
        # Another host account: only -MoveSeatHolds goes on, and it takes records from one folder.
        $script:rules=@{$holds=(HoldFolder @{Aces=$otherHost});$record=(HoldFile @{Owner=$someone;Aces=@($fileAces[0..1])+(FamilyAce $someone 0x1301BF 16)})}
        Expect-Refusal { Assert-Holds } "$holds *($someone)*Enrolment changed nothing.*Do not delete it*-MoveSeatHolds" 'usage holds: enrolment stops before any change at a hold folder of another host'
        Check ((Assert-Holds -Move) -ceq $someone) 'usage holds: -MoveSeatHolds accepts the exact folder of another host account and names that account'
        $otherRules=$script:rules
        foreach ($other in @($aside,$ready)) {
            [void][IO.Directory]::CreateDirectory($other)
            foreach ($current in @($otherRules,@{})) {
                $script:rules=$current
                foreach ($move in @($false,$true)) { Expect-Refusal { Assert-Holds -Move:$move } "Both $holds and $other exist. Enrolment changed nothing. Do not delete either" "usage holds: enrolment $(if ($move) { 'with -MoveSeatHolds ' })stops when $([IO.Path]::GetFileName($other)) exists too, with the records of $(if ($current.Count) { 'another' } else { 'this' }) host in seat-holds" }
            }
            [IO.Directory]::Delete($other)
        }
        # An interrupted move leaves seat-holds.old, and from some point also a complete copy. The next run checks what it goes on from.
        foreach ($found in @($aside,$ready)) {
            $leaf=[IO.Path]::GetFileName($found); [IO.Directory]::Move($(if ($found -ceq $aside) { $holds } else { $aside }),$found); $script:rules=@{}
            Expect-Refusal { Assert-Holds } "$found *interrupted*Enrolment changed nothing.*-MoveSeatHolds" "usage holds: enrolment stops before any change after an interrupted move that left $leaf"
            Check ((Assert-Holds -Move) -ceq $hostSid) "usage holds: -MoveSeatHolds goes on with an interrupted move from $leaf"
            $script:rules=@{$found=(HoldFolder @{Aces=@($holdAces[0..1])+(FamilyAce $users 0x1301BF 3)})}
            Expect-Refusal { Assert-Holds -Move } "$found does not have the access rules*Enrolment changed nothing.*Do not delete it" "usage holds: -MoveSeatHolds refuses $leaf with other access rules"
            $file=Join-Path $found 'claude-x.hold.json'; $script:rules=@{$file=(HoldFile @{Aces=$fileAces+(FamilyAce $seatSidA 0x120089)})}
            Expect-Refusal { Assert-Holds -Move } "$file is not a plain file*Enrolment changed nothing.*Do not delete it" "usage holds: -MoveSeatHolds refuses a record in $leaf that another account may read"
            $script:rules=@{}
        }
        # A damaged record is not in the copy, so the original folder can be the only one that names the seat.
        [void][IO.Directory]::CreateDirectory($aside); [IO.File]::WriteAllText((Join-Path $aside "codex-$hostSid.hold.json"),'')
        Expect-Refusal { Assert-Holds -Move } "codex-$hostSid.hold.json names the account given as -RoomsHost as a seat" 'usage holds: a host that only the original records name as a seat is refused beside the copy too'
        # The folder is gone, but not every sign of it. Only a hand does that.
        foreach ($trace in @('moved-20261224T120000000Z','new-0123','unused')) {
            Clear-Holds; [void][IO.Directory]::CreateDirectory("$holds.$trace")
            foreach ($move in @($false,$true)) { Expect-Refusal { Assert-Holds -Move:$move } "$holds is gone, but $holds.$trace exists. Enrolment changed nothing*empty folder*A missing or damaged record" "usage holds: enrolment $(if ($move) { 'with -MoveSeatHolds ' })does not start with an empty folder beside seat-holds.$($trace -replace '-.*')" }
        }
        Clear-Holds
        # An ordinary user creates the folder while enrolment hashes the clients and tests the passwords.
        $appear={ [void][IO.Directory]::CreateDirectory($holdData); $script:rules=@{$holdData=$userFolder} }
        [void](Assert-Holds); & $appear
        Expect-Refusal { New-PoeSeatHoldFolder $holdState $holdData $hostSid } "$holdData appeared or changed" 'usage holds: a foreign %ProgramData%\PoeWin that appears after the check stops enrolment'
        Check (-not (Test-PoeEntryPresent $holds)) 'usage holds: nothing is created in a foreign folder'
        [void][IO.Directory]::CreateDirectory($holds)
        Expect-Refusal { New-PoeSeatHoldFolder $holdState $holdData $hostSid } "$holdData appeared or changed" 'usage holds: a foreign folder that already has a seat-holds stops enrolment too'
        foreach ($earlier in @($false,$true)) {
            Clear-Holds; $script:onCreate=$appear
            if ($earlier) { [IO.File]::WriteAllText($liveRecord,'PoeWin live status v1') }
            Expect-Refusal { New-PoeSeatHoldFolder $holdState $holdData $hostSid } 'already exists' "usage holds: a foreign folder that appears just before the rename wins no race$(if ($earlier) { ', with an earlier ownership record' })"
            Check (-not (Test-PoeEntryPresent $holds)) 'usage holds: the lost race creates nothing in the foreign folder'
            Check ((Test-PoeEntryPresent $liveRecord) -eq $earlier) "usage holds: the lost race $(if ($earlier) { 'keeps an ownership record from before' } else { 'leaves no ownership record for the foreign folder, so uninstall goes on' })"
        }
        Clear-Holds
        # The process really ends between the ownership record and the folder. The folder never exists without the record.
        $scripts=Join-Path $PSScriptRoot '../install/RoomSeats.ps1'
        $rename=@(Select-String -LiteralPath $scripts -SimpleMatch '[IO.Directory]::Move($stage,$Data)')
        [IO.File]::WriteAllText((Join-Path $holdTmp 'stop.ps1'),'param($Scripts,$Line,$State,$Data); . $Scripts; function New-PoeFolderSecurity { }; function New-PoeProtectedFolder($Path) { [void][IO.Directory]::CreateDirectory($Path) }; [void](Set-PSBreakpoint -Script $Scripts -Line $Line -Action { [Environment]::Exit(9) }); New-PoeDataFolder $State $Data')
        & (Get-Process -Id $PID).Path -NoProfile -NonInteractive -File (Join-Path $holdTmp 'stop.ps1') (Resolve-Path -LiteralPath $scripts).Path $rename[0].LineNumber $holdState $holdData
        Check ($rename.Count -eq 1 -and $LASTEXITCODE -eq 9 -and (Test-PoeEntryPresent $liveRecord) -and -not (Test-PoeEntryPresent $holdData)) 'usage holds: an interrupted creation leaves the ownership record, not an unowned folder'
        $script:onCreate=$null
        # The live lane's own condition, on the same functions.
        $data=$holdData; $state=$holdState; $record=$liveRecord
        $live=[Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot '../install/Enable-LiveLane.ps1'),[ref]$null,[ref]$null)
        $condition=@($live.FindAll({param($n) $n -is [Management.Automation.Language.IfStatementAst] -and $n.Extent.Text.Contains('New-PoeDataFolder')},$true))[0].Extent.Text
        Invoke-Expression $condition
        Check ((Test-PoeEntryPresent $holdData) -and (Test-PoeEntryPresent $liveRecord)) 'usage holds: Enable-LiveLane completes an interrupted creation'
        $script:made=@(); Invoke-Expression $condition
        Check ($script:made.Count -eq 0) 'usage holds: Enable-LiveLane keeps the folder that enrolment created'
        [IO.File]::Delete($liveRecord)
        Expect-Refusal { Invoke-Expression $condition } 'Existing unowned status directory' 'usage holds: Enable-LiveLane still refuses a folder without the ownership record'
        Clear-Holds; $script:exposed=$true
        Expect-Refusal { New-PoeSeatHoldFolder $holdState $holdData $hostSid } 'expected access rules' 'usage holds: a new folder without the expected rules stops enrolment'
        # The stand-in for PoeWin.exe records its arguments and answers as rooms-seat-hold and rooms-seat-hold-move do.
        $standIn=Join-Path $holdTmp 'PoeWin.ps1'; $arguments=Join-Path $holdTmp 'arguments'; $codeFile=Join-Path $holdTmp 'code'
        [IO.File]::WriteAllText($standIn,'[IO.File]::WriteAllText((Join-Path $PSScriptRoot ''arguments''),($args -join '' '')); Write-Output ''answer''; exit [int][IO.File]::ReadAllText((Join-Path $PSScriptRoot ''code''))')
        foreach ($case in @(@('0',''),@('3','is missing'),@('4','cannot be read'))) {
            [IO.File]::WriteAllText($codeFile,$case[0])
            $answer=@(Initialize-PoeSeatHold $standIn 'claude' $seatSidA $hostSid 6>$null)
            Check (($answer -join '|') -ceq $case[1] -and [IO.File]::ReadAllText($arguments) -ceq "rooms-seat-hold claude $seatSidA $hostSid") "usage holds: PoeWin.exe creates the record; exit $($case[0]) means '$($case[1])'"
            Check ($LASTEXITCODE -eq 0) "usage holds: answer $($case[0]) does not stay behind as the exit code of enrolment"
        }
        foreach ($code in @('1','2','5')) {
            [IO.File]::WriteAllText($codeFile,$code)
            Expect-Refusal { Initialize-PoeSeatHold $standIn 'codex' $seatSidA $hostSid 6>$null } "codex seat's usage hold (exit $code)" "usage holds: exit $code of PoeWin.exe stops enrolment"
        }
        $script:made=@(); [IO.File]::WriteAllText($codeFile,'0'); [IO.Directory]::Delete($holds)
        $moved=@(Move-PoeSeatHolds $standIn $holdData $someone $hostSid 6>$null)
        Check ($moved.Count -eq 0 -and ($script:made -join ' ') -ceq $holdSddl -and [IO.File]::ReadAllText($arguments) -cmatch "\Arooms-seat-hold-move $someone $hostSid seat-holds\.new-[0-9a-f]{32}\z" -and
            @([IO.Directory]::GetDirectories($holdData)).Count -eq 1 -and [IO.Directory]::Exists($holds)) 'usage holds: a move gives PoeWin.exe both accounts and a new folder with the rules for this host, which becomes seat-holds'
        [IO.File]::WriteAllText($codeFile,'3')
        Expect-Refusal { Move-PoeSeatHolds $standIn $holdData $someone $hostSid 6>$null } '(exit 3)*If it printed its usage, install the PoeWin.exe that came with this script first.*does not belong to a seat*move it out of the folder*Rooms host is stopped*-MoveSeatHolds' 'usage holds: a move that PoeWin.exe did not finish stops enrolment and says what can help'
    }
    # A move that really ends before each step of the installer and of PoeWin.exe, and then the next run. These are the
    # statements of Enable-RoomSeats.ps1. The file named host stands for a folder's rules, and stays with it in a rename.
    $moveScript=Join-Path $holdTmp 'enrol.ps1'; $moveSteps=Join-Path $holdTmp 'steps.ps1'; $mover=Join-Path $holdTmp 'mover.ps1'
    $enrolment=[Management.Automation.Language.Parser]::ParseFile((Join-Path $install 'Enable-RoomSeats.ps1'),[ref]$null,[ref]$null)
    $body=@($enrolment.EndBlock.Statements | Where-Object { $_ -is [Management.Automation.Language.TryStatementAst] })[0].Body
    $text=@($body.Statements | ForEach-Object { $_.Extent.Text } | Where-Object { $_ -match '(Assert-PoeSeatHoldLocation|Move-PoeSeatHolds|New-PoeSeatHoldFolder) ' })
    Check ($text.Count -eq 3) 'usage holds: enrolment checks the folder, moves the records and creates what is missing'
    [IO.File]::WriteAllLines($moveSteps,$text)
    [IO.File]::WriteAllText($moveScript,@'
param($Scripts,$Steps,$Image,$Root,$To,[switch]$MoveSeatHolds,$Stop,$Line)
$ErrorActionPreference='Stop'
. $Scripts
function New-PoeFolderSecurity([string]$Sddl) { $Sddl }
function New-PoeProtectedFolder([string]$Path,$Acl) { [void][IO.Directory]::CreateDirectory($Path); [IO.File]::WriteAllText((Join-Path $Path 'host'),[regex]::Match($Acl,'S-1-5-21-[0-9-]+').Value) }
function Get-PoeEntryEvidence([string]$Path,[bool]$Directory) {
    $aces=@('S-1-5-18','S-1-5-32-544' | ForEach-Object { [pscustomobject]@{Allow=$true;Sid=$_;Mask=0x1F01FF;Flags=3} })
    $rules=Join-Path $(if ($Directory) { $Path } else { Split-Path $Path }) 'host'
    if ([IO.File]::Exists($rules)) { $aces+=[pscustomobject]@{Allow=$true;Sid=[IO.File]::ReadAllText($rules);Mask=0x1301BF;Flags=3} }
    [pscustomobject]@{Exists=(Test-PoeEntryPresent $Path);Plain=$true;Owner='S-1-5-32-544';DaclPresent=$true;Protected=$true;Aces=$aces}
}
$state=Join-Path $Root 'state'; $data=Join-Path $Root 'PoeWin'; $hostSid=[pscustomobject]@{Value=$To}; $operator='S-1-5-32-544'
if ($Line) { [void](Set-PSBreakpoint -Script $Stop -Line $Line -Action { [Environment]::Exit(9) }) }
. $Steps
'@)
    # What SeatHoldEnrollment.Move does to the folders. AlphaHostNativeChecks.cs checks the real one.
    $held="claude-$seatSidA.hold.json"; $clear="codex-$seatSidA.hold.json"
    [IO.File]::WriteAllText($mover,@"
param(`$Command,`$From,`$To,`$Stage)
`$folder=Join-Path `$Data 'seat-holds'
if ([IO.Directory]::Exists(`$folder)) { [IO.Directory]::Move(`$folder,"`$folder.old") }
[IO.File]::Copy("`$folder.old/$held","`$Data/`$Stage/$held")
[IO.File]::Copy("`$folder.old/$clear","`$Data/`$Stage/$clear")
exit 0
"@)
    $roomSeats=(Resolve-Path -LiteralPath (Join-Path $install 'RoomSeats.ps1')).Path
    function New-Holds([string]$Name,[string]$Copy) {
        $root=Join-Path $holdTmp $Name
        if ($Copy) { Copy-Item -LiteralPath (Join-Path $holdTmp $Copy) -Destination $root -Recurse; return $root }
        $folder=[IO.Directory]::CreateDirectory("$root/PoeWin/seat-holds").FullName; [void][IO.Directory]::CreateDirectory("$root/state")
        [IO.File]::WriteAllText("$folder/host",$someone); [IO.File]::WriteAllText("$folder/$held",'held'); [IO.File]::WriteAllText("$folder/$clear",'clear')
        return $root
    }
    function Show-Holds([string]$Folder) { @(Get-ChildItem -Recurse -LiteralPath $Folder | ForEach-Object { "$([IO.Path]::GetRelativePath($Folder,$_.FullName))$(if (-not $_.PSIsContainer) { '='+[IO.File]::ReadAllText($_.FullName) })" } | Sort-Object) -join ',' }
    # Runs those statements and returns the refusal, if any.
    function Enrol-Holds([string]$Root,[string]$To,[switch]$Move,[string]$Image=$mover) {
        try { & $moveScript $roomSeats $moveSteps $Image $Root $To -MoveSeatHolds:$Move 6>$null } catch { return $_.Exception.Message }
    }
    function Names([string]$Root) { @([IO.Directory]::GetDirectories("$Root/PoeWin") | ForEach-Object { [IO.Path]::GetFileName($_) -replace '(new|moved)-.*','$1' } | Sort-Object) -join ' ' }
    $stops=@(@(1..3 | ForEach-Object { ,@($moveSteps,$_) }) + @(3..6 | ForEach-Object { ,@($mover,$_) }) +
        @(Get-Command Move-PoeSeatHolds,Complete-PoeSeatHoldMove | ForEach-Object { $_.ScriptBlock.Ast.Body.EndBlock.Statements } | ForEach-Object { ,@($roomSeats,$_.Extent.StartLineNumber) }))
    $third='S-1-5-21-1111-2222-3333-1088'; $records="$held=held,$clear=clear,host="; $number=0; $states=@{}
    foreach ($stop in $stops) {
        $number++; $name="stop-$number"; $root=New-Holds $name
        & (Get-Process -Id $PID).Path -NoProfile -NonInteractive -File $moveScript $roomSeats $moveSteps $mover $root $hostSid -MoveSeatHolds -Stop $stop[0] -Line $stop[1] | Out-Null
        $left=Show-Holds $root; $names=Names $root
        Check ($LASTEXITCODE -eq 9) "usage holds: a move ends before '$(([IO.File]::ReadAllLines($stop[0])[$stop[1]-1]).Trim() -replace '(?<=^.{60}).+','...')' and leaves $names"
        # The next run sees only what is left, so each state is tried once.
        $state=$left -replace '\.(new|moved)-\w+','.$1'
        if ($states.ContainsKey($state)) { continue }
        $states[$state]=$names; $current=Join-Path $root 'PoeWin/seat-holds/host'
        foreach ($next in @(@($hostSid,'for its new host'),@($third,'for a third host'),@($someone,'for its old host'))) {
            $refusal=Enrol-Holds $root $next[0]
            $own=[IO.File]::Exists($current) -and [IO.File]::ReadAllText($current) -ceq $next[0]
            Check ((Show-Holds $root) -ceq $left -and $(if ($own) { -not $refusal } else { $refusal -like '*Enrolment changed nothing.*Do not delete it*-MoveSeatHolds*' })) "usage holds: from $names enrolment $($next[1]) without -MoveSeatHolds changes nothing$(if (-not $own) { ' and says what to do' })"
            $copy=New-Holds "$name-$($next[0])" $name; $refusal=Enrol-Holds $copy $next[0] -Move
            Check (-not $refusal -and (Show-Holds "$copy/PoeWin/seat-holds") -ceq "$records$($next[0])" -and (Names $copy) -cnotmatch '\.(old|ready)' -and
                ($next[0] -cne $hostSid -or [regex]::Matches((Names $copy),'moved').Count -eq 1)) "usage holds: from $names the next move $($next[1]) has every record"
        }
        # The new host records a hold. A later move takes that record and no earlier one.
        $copy="$root-$hostSid"; [IO.File]::WriteAllText("$copy/PoeWin/seat-holds/$clear",'held later')
        Check (-not (Enrol-Holds $copy $third -Move) -and [IO.File]::ReadAllText("$copy/PoeWin/seat-holds/$clear") -ceq 'held later') "usage holds: after a move that was interrupted at $names a later one takes the newest records"
    }
    # A copy that fails after its first record, for example on a full disk, must not pass for a complete one.
    $part=Join-Path $holdTmp 'part.ps1'; [IO.File]::WriteAllLines($part,[string[]]([IO.File]::ReadAllLines($mover)[0..3]+'exit 1'))
    $root=New-Holds 'part'; $refusal=Enrol-Holds $root $hostSid -Move -Image $part
    Check ($refusal -like '*(exit 1)*' -and (Names $root) -ceq 'seat-holds.new seat-holds.old' -and (Show-Holds "$root/PoeWin/seat-holds.old") -ceq "$records$someone" -and
        @([IO.Directory]::GetFiles("$root/PoeWin",'*.hold.json','AllDirectories')).Count -eq 3) 'usage holds: a copy that fails part way is not named seat-holds.ready and leaves every original record'
    Check (-not (Enrol-Holds $root $hostSid -Move) -and (Show-Holds "$root/PoeWin/seat-holds") -ceq "$records$hostSid") 'usage holds: the move after a copy that failed part way has every record'
    $states=@($states.Values | Sort-Object -Unique) -join ', '
    Check ($states -ceq 'seat-holds, seat-holds seat-holds.moved, seat-holds seat-holds.new, seat-holds.moved seat-holds.ready, seat-holds.new seat-holds.old, seat-holds.old seat-holds.ready') "usage holds: those are all the states of a move ($states)"
} finally {
    # GitHub's shell ends with "exit $LASTEXITCODE", and the stand-in's last answer was an error on purpose.
    $global:LASTEXITCODE=0
    if ([IO.Directory]::Exists($holdTmp)) { [IO.Directory]::Delete($holdTmp,$true) }
}
# The commands, the exit codes of a lost and a damaged record and the folders are the same in the code.
$holdSource=[IO.File]::ReadAllText((Join-Path $PSScriptRoot '../src/PoeWin/SeatHoldEnrollment.cs')); $programSource=[IO.File]::ReadAllText((Join-Path $PSScriptRoot '../src/PoeWin/Program.cs'))
Check ($holdSource.Contains('MissingExitCode = 3, UnreadableExitCode = 4;') -and $holdSource.Contains('SpecialFolder.CommonApplicationData), "PoeWin", "seat-holds")') -and
    $holdSource.Contains('folder + ".old"') -and $holdSource.Contains('StartsWith("seat-holds.new-"') -and $programSource.Contains('args is ["rooms-seat-hold", var holdFamily, var holdSeat, var holdHost]') -and
    $programSource.Contains('args is ["rooms-seat-hold-move", var oldHost, var newHost, var holdStage]')) 'usage holds: the installer and PoeWin.exe agree on the commands, the folders and the exit codes'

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
    # A run for one seat also looks at the other seat's protected enrolment record.
    & {
        $script:owner='S-1-5-32-544'
        function Get-PoeEntryEvidence([string]$Path,[bool]$Directory) { if (Test-PoeEntryPresent $Path) { Evidence $base $script:owner } else { Evidence @() $null -Exists $false } }
        [void][IO.Directory]::CreateDirectory("$tmp/rooms-seat-codex")
        [IO.File]::WriteAllText("$tmp/rooms-seat-codex/seat.json",(@{AccountSid=$codexSid}|ConvertTo-Json))
        Expect-Refusal { Assert-PoeRoomSeatIdentities -Root $tmp -HostSid $codexSid -Seats @{claude=$claudeSid} -Operators @() } 'The Rooms host account must differ from the enrolled codex seat account' 'decision 20: a host on the other enrolled seat''s account is refused'
        Expect-Refusal { Assert-PoeRoomSeatIdentities -Root $tmp -HostSid $hostSid -Seats @{claude=$codexSid} -Operators @() } 'The claude seat account must differ from the enrolled codex seat account' 'decision 20: a seat on the other enrolled seat''s account is refused'
        foreach ($again in @(@{claude=$claudeSid},@{codex=$codexSid},@{claude=$claudeSid;codex=$codexSid},@{claude=$codexSid;codex=$claudeSid},@{codex=$claudeSid})) {
            Assert-PoeRoomSeatIdentities -Root $tmp -HostSid $hostSid -Seats $again -Operators @($ids.runner)
        }
        Write-Output 'PASS decision 20: re-enrolling one seat or both, swapping both accounts and giving a seat a new account still work'
        $script:owner=$hostSid
        Assert-PoeRoomSeatIdentities -Root $tmp -HostSid $codexSid -Seats @{claude=$claudeSid} -Operators @()
        Write-Output 'PASS decision 20: an enrolment record that the host could have written does not count'
        [IO.Directory]::Delete("$tmp/rooms-seat-codex",$true)
    }

    # A1: -Remove closes the folder first, then deletes the record, the ticket and its temporary files.
    # Close-PoeRoomSeatDirectory sets Windows access rules; here it records when it ran.
    $script:closedAt=@()
    function Close-PoeRoomSeatDirectory([string]$Path) { $script:closedAt+=,@($Path,@(Get-PoeSeatEntryNames $Path)) }
    $seat=[IO.Directory]::CreateDirectory("$tmp/rooms-seat-codex").FullName
    $outside=Join-Path $tmp 'outside.txt'; [IO.File]::WriteAllText($outside,'keep')
    $tmpTicket='ticket-'+[guid]::NewGuid().ToString('N')+'.tmp'
    foreach ($name in @('seat.json',$tmpTicket)) { [IO.File]::WriteAllText((Join-Path $seat $name),'x') }
    [void](New-Item -ItemType SymbolicLink -Path (Join-Path $seat 'ticket.json') -Target $outside)
    Remove-PoeRoomSeatDirectory $seat
    Check (-not [IO.Directory]::Exists($seat) -and $script:closedAt.Count -eq 1 -and ($script:closedAt[0][1] -join ',') -ceq ((@('seat.json','ticket.json',$tmpTicket) | Sort-Object) -join ',')) 'A1: removal closes the folder while it still holds its record and tickets, then removes them and the folder'
    Check ([IO.File]::ReadAllText($outside) -ceq 'keep') 'A1: removal deletes a linked ticket, not its target'
    # Decision 25 as amended: drill.json in a seat folder is ordinary unexpected content.
    [IO.Directory]::CreateDirectory($seat)|Out-Null
    foreach ($name in @('seat.json','drill.json')) { [IO.File]::WriteAllText((Join-Path $seat $name),'x') }
    $script:closedAt=@()
    Expect-Refusal { Remove-PoeRoomSeatDirectory $seat } 'drill.json' 'decision 25: -Remove stops on a drill.json in a seat folder, naming it'
    Check ([IO.File]::Exists((Join-Path $seat 'drill.json')) -and -not (Test-PoeSeatTicketName 'drill.json')) 'decision 25: drill.json in a seat folder is not treated as a ticket or a window'
    [IO.File]::Delete((Join-Path $seat 'drill.json')); [IO.Directory]::Delete($seat)
    $script:closedAt=@()
    [IO.Directory]::CreateDirectory($seat)|Out-Null
    [IO.File]::WriteAllText((Join-Path $seat 'seat.json'),'x'); [IO.File]::WriteAllText((Join-Path $seat 'operator-notes.txt'),'keep')
    [IO.File]::WriteAllText((Join-Path $seat 'ticket-ABC.tmp'),'x')
    Expect-Refusal { Remove-PoeRoomSeatDirectory $seat } 'Unexpected content left' 'A1: seat removal stops on content it did not create'
    try { Remove-PoeRoomSeatDirectory $seat } catch { Check ($_.Exception.Message.Contains('operator-notes.txt, ticket-ABC.tmp') -and $_.Exception.Message.Contains('closed')) 'A1: the refusal names every unexpected entry and says the folder is closed' }
    Check ([IO.File]::Exists((Join-Path $seat 'operator-notes.txt')) -and -not [IO.File]::Exists((Join-Path $seat 'seat.json')) -and $script:closedAt.Count -eq 2) 'A1: seat removal keeps the unexpected file in the closed folder and deletes the record'
    $script:closedAt=@()
    $linkedFolder=Join-Path $tmp 'rooms-seat-claude'
    $realFolder=[IO.Directory]::CreateDirectory((Join-Path $tmp 'elsewhere')).FullName
    [IO.File]::WriteAllText((Join-Path $realFolder 'seat.json'),'x')
    [void](New-Item -ItemType SymbolicLink -Path $linkedFolder -Target $realFolder)
    Expect-Refusal { Remove-PoeRoomSeatDirectory $linkedFolder } 'reparse point' 'A1: removal refuses a seat folder that is a link'
    Check ($script:closedAt.Count -eq 0 -and [IO.File]::Exists((Join-Path $realFolder 'seat.json'))) 'A1: a linked seat folder is neither closed nor emptied'
    Expect-Refusal { Assert-PoeRoomSeatDirectoryRemovable $linkedFolder } 'reparse point' 'A2: uninstall refuses a seat folder that is a link before it changes anything'
    [IO.Directory]::Delete($linkedFolder)
    Remove-PoeRoomSeatDirectory $linkedFolder
    Write-Output 'PASS seat removal ignores an absent folder'

    # A2: uninstall removes every file, links removed and never followed; a plain subfolder refuses.
    $script:closedAt=@()
    [IO.File]::WriteAllText((Join-Path $seat 'planted.bin'),'x')
    [IO.File]::WriteAllText((Join-Path $seat 'read-only.bin'),'x'); [IO.File]::SetAttributes((Join-Path $seat 'read-only.bin'),[IO.FileAttributes]::ReadOnly)
    [void](New-Item -ItemType SymbolicLink -Path (Join-Path $seat 'to-file') -Target $outside)
    [void](New-Item -ItemType SymbolicLink -Path (Join-Path $seat 'to-folder') -Target $realFolder)
    Assert-PoeRoomSeatDirectoryRemovable $seat
    Remove-PoeRoomSeatDirectory $seat -Everything
    Check (-not [IO.Directory]::Exists($seat) -and $script:closedAt.Count -eq 1 -and [IO.File]::ReadAllText($outside) -ceq 'keep' -and
        [IO.File]::Exists((Join-Path $realFolder 'seat.json'))) 'A2: uninstall closes the folder, removes planted files and links without following them, and removes the folder'
    [IO.Directory]::CreateDirectory("$seat/sub")|Out-Null
    Expect-Refusal { Assert-PoeRoomSeatDirectoryRemovable $seat } 'subfolder sub' 'A2: uninstall refuses a seat folder with a subfolder, naming it'
    [IO.Directory]::Delete("$seat/sub"); [IO.Directory]::Delete($seat)

    # A3: enrolment clears stale tickets after it closes the folder and refuses anything else.
    [IO.Directory]::CreateDirectory($seat)|Out-Null
    foreach ($name in @('seat.json','ticket.json',$tmpTicket)) { [IO.File]::WriteAllText((Join-Path $seat $name),'x') }
    Clear-PoeRoomSeatTickets $seat
    Check ((Get-PoeSeatEntryNames $seat) -join ',' -ceq 'seat.json') 'A3: enrolment deletes a stale ticket and its temporary files and keeps the record'
    [IO.File]::WriteAllText((Join-Path $seat 'drill.json'),'{"ExpiresUtc":"2026-12-04T11:00:00Z"}')
    Expect-Refusal { Clear-PoeRoomSeatTickets $seat } 'drill.json' 'decision 25: enrolment stops on a drill.json planted in a seat folder, naming it'
    [IO.File]::Delete((Join-Path $seat 'drill.json'))
    [IO.File]::WriteAllText((Join-Path $seat 'ticket.json'),'x'); [IO.File]::WriteAllText((Join-Path $seat 'planted.txt'),'x')
    Expect-Refusal { Clear-PoeRoomSeatTickets $seat } 'planted.txt' 'A3: enrolment refuses content other than seat.json, naming it'
    Check (-not [IO.File]::Exists((Join-Path $seat 'ticket.json'))) 'A3: the stale ticket is gone even when enrolment refuses'
    [IO.File]::Delete((Join-Path $seat 'planted.txt'))
    [IO.File]::Delete((Join-Path $seat 'seat.json'))
    [void](New-Item -ItemType SymbolicLink -Path (Join-Path $seat 'seat.json') -Target $outside)
    $wrote=try { New-PoeSeatRecordFile (Join-Path $seat 'seat.json') '{"new":1}'; $true } catch { $false }
    Check ($wrote -and [IO.File]::ReadAllText($outside) -ceq 'keep' -and -not ([IO.File]::GetAttributes((Join-Path $seat 'seat.json')) -band [IO.FileAttributes]::ReparsePoint) -and
        [IO.File]::ReadAllText((Join-Path $seat 'seat.json')) -ceq '{"new":1}') 'A3: a new record replaces a link at its path and never writes through it'

    # Decision 25 as amended: rooms-drill and the two window helpers.
    $drill=Get-PoeRoomDrillFolder $tmp
    Check ($drill -ceq (Join-Path $tmp 'rooms-drill') -and (Get-PoeRoomDrillFile $tmp 'codex') -ceq (Join-Path $drill 'codex.json')) 'decision 25: the window is rooms-drill\<family>.json under the installation folder'
    Assert-PoeRoomDrillFolder $drill
    Write-Output 'PASS decision 25: enrolment accepts an absent rooms-drill'
    [IO.File]::WriteAllText($drill,'x')
    Expect-Refusal { Assert-PoeRoomDrillFolder $drill } 'link or a file' 'decision 25: enrolment refuses a file at rooms-drill before it changes anything'
    [IO.File]::Delete($drill)
    [void](New-Item -ItemType SymbolicLink -Path $drill -Target $realFolder)
    Expect-Refusal { Assert-PoeRoomDrillFolder $drill } 'link or a file' 'decision 25: enrolment refuses a link at rooms-drill before it changes anything'
    [IO.Directory]::Delete($drill)
    [IO.Directory]::CreateDirectory($drill)|Out-Null
    foreach ($name in @('claude.json','codex.json')) { [IO.File]::WriteAllText((Join-Path $drill $name),'{}') }
    [void](New-Item -ItemType SymbolicLink -Path (Join-Path $drill 'old.json') -Target $outside)
    Clear-PoeRoomDrillFolder $drill
    Check (@(Get-PoeSeatEntryNames $drill).Count -eq 0 -and [IO.File]::ReadAllText($outside) -ceq 'keep') 'decision 25: re-enrolling deletes every window file in rooms-drill, a link without following it'
    [IO.File]::WriteAllText((Join-Path $drill 'notes.txt'),'x')
    Expect-Refusal { Clear-PoeRoomDrillFolder $drill } 'notes.txt' 'decision 25: enrolment stops on anything else in rooms-drill, naming it'
    [IO.File]::Delete((Join-Path $drill 'notes.txt'))
    # The entry helper compiles under strict mode on any platform (its calls run on Windows only).
    $entryType = Get-PoeEntryType
    Check ($entryType.Name -ceq 'Entries' -and $entryType.Namespace -cmatch '\APoeRoomSeats[0-9a-f]{12}\z' -and $null -ne $entryType.GetMethod('Attributes') -and (Get-PoeEntryType) -eq $entryType) 'the entry helper compiles once per session under a name that carries a hash of its source'
    Check ([Runtime.InteropServices.Marshal]::SizeOf([type]$entryType.GetNestedType('FindData')) -eq 592 -and
        [Runtime.InteropServices.Marshal]::OffsetOf([type]$entryType.GetNestedType('FindData'),'Name').ToInt32() -eq 44) 'the entry helper''s WIN32_FIND_DATAW is 592 bytes with the name at offset 44'
    # Decision 25 as amended after the audit of Part B: the capture folders rooms-drill\<family>.
    Check ((Get-PoeRoomDrillFamilyFolder $tmp 'codex') -ceq (Join-Path $drill 'codex')) 'decision 25: captures go to rooms-drill\<family> under the installation folder'
    $captureFolder=[IO.Directory]::CreateDirectory((Join-Path $drill 'claude')).FullName
    Clear-PoeRoomDrillFolder $drill
    Write-Output 'PASS decision 25: re-enrolling keeps the capture folders when it deletes the windows'
    # The seat may create files of any name; every one goes, links removed and never followed.
    foreach ($name in @('capture-20261204T100000000Z-0123456789abcdef0123456789abcdef.json','odd name ;$(x)','--','x.json.lnk')) { [IO.File]::WriteAllText((Join-Path $captureFolder $name),'seat') }
    [void](New-Item -ItemType SymbolicLink -Path (Join-Path $captureFolder 'link') -Target $outside)
    Assert-PoeRoomDrillFolder $drill
    Clear-PoeRoomDrillFamilyFolder $captureFolder
    Check (@(Get-PoeSeatEntryNames $captureFolder).Count -eq 0 -and [IO.File]::ReadAllText($outside) -ceq 'keep') 'decision 25: a capture folder is emptied of files of any name, a link removed without following it'
    [IO.File]::WriteAllText((Join-Path $captureFolder 'held'),'seat')
    & {
        function Remove-PoeDrillEntry([string]$Folder,[string]$Name) { }
        Expect-Refusal { Clear-PoeRoomDrillFamilyFolder $captureFolder } 'Could not delete held from' 'decision 25: a capture folder that still holds an entry after deletion stops, naming it'
    }
    [IO.File]::Delete((Join-Path $captureFolder 'held'))
    [IO.Directory]::CreateDirectory((Join-Path $captureFolder 'sub')) | Out-Null
    Expect-Refusal { Assert-PoeRoomDrillFolder $drill } 'subfolder sub' 'decision 25: a plain subfolder in a capture folder, which a seat cannot create, refuses in the check phase'
    Expect-Refusal { Assert-PoeRoomDrillRemovable $drill } 'subfolder sub' 'decision 25: -Remove and uninstall refuse a plain subfolder in a capture folder before any change'
    [IO.Directory]::Delete((Join-Path $captureFolder 'sub'))
    [IO.Directory]::Delete($captureFolder)
    [IO.File]::WriteAllText($captureFolder,'x')
    Expect-Refusal { Assert-PoeRoomDrillFolder $drill } 'not a capture folder' 'decision 25: a file at a capture folder''s path refuses in the check phase'
    [IO.File]::Delete($captureFolder)
    [void](New-Item -ItemType SymbolicLink -Path $captureFolder -Target $realFolder)
    Expect-Refusal { Assert-PoeRoomDrillFolder $drill } 'not a capture folder' 'decision 25: a link at a capture folder''s path refuses in the check phase'
    [IO.Directory]::Delete($captureFolder)
    [IO.Directory]::CreateDirectory((Join-Path $drill 'other')) | Out-Null
    Expect-Refusal { Assert-PoeRoomDrillRemovable $drill } 'subfolder other' 'decision 25: -Remove and uninstall refuse another plain subfolder in rooms-drill before any change'
    [IO.Directory]::Delete((Join-Path $drill 'other'))
    $script:closedAt=@()
    [void](New-Item -ItemType SymbolicLink -Path (Join-Path $drill 'codex.json') -Target $outside)
    foreach ($family in @('claude','codex')) { [IO.Directory]::CreateDirectory((Join-Path $drill $family)) | Out-Null; [IO.File]::WriteAllText((Join-Path $drill "$family\odd name. "),'seat') }
    [void](New-Item -ItemType SymbolicLink -Path (Join-Path $drill 'codex\link') -Target $outside)
    Remove-PoeRoomDrillFolder $drill
    Check (-not [IO.Directory]::Exists($drill) -and $script:closedAt.Count -eq 1 -and [IO.File]::ReadAllText($outside) -ceq 'keep') 'decision 25: -Remove and uninstall close rooms-drill, empty and remove its capture folders and every other entry without following links, and remove it'
    Remove-PoeRoomDrillFolder $drill
    Write-Output 'PASS decision 25: removing an absent rooms-drill succeeds'
    # Uninstall.ps1's folder lists, run as Uninstall.ps1 runs them: both seat folders, then rooms-drill.
    $uninstallRoot=[IO.Directory]::CreateDirectory((Join-Path $tmp 'uninstall-root')).FullName
    foreach ($name in @('rooms-seat-claude','rooms-drill','rooms-drill\codex')) { [IO.Directory]::CreateDirectory((Join-Path $uninstallRoot $name)) | Out-Null }
    foreach ($name in @('seat.json','ticket.json','planted.txt')) { [IO.File]::WriteAllText((Join-Path $uninstallRoot "rooms-seat-claude\$name"),'x') }
    foreach ($name in @('claude.json','codex.json','codex\capture-x.json')) { [IO.File]::WriteAllText((Join-Path $uninstallRoot "rooms-drill\$name"),'{}') }
    [void](New-Item -ItemType SymbolicLink -Path (Join-Path $uninstallRoot 'rooms-drill\old.json') -Target $outside)
    $folders=@(Get-PoeRoomSeatFolders $uninstallRoot)
    Check ((($folders | ForEach-Object { Split-Path -Leaf $_ }) -join ',') -ceq 'rooms-seat-claude,rooms-seat-codex') 'uninstall: the seat folders it removes are both seat folders; rooms-drill has its own removal'
    foreach ($folder in $folders) { Assert-PoeRoomSeatDirectoryRemovable $folder }
    Assert-PoeRoomDrillRemovable (Get-PoeRoomDrillFolder $uninstallRoot)
    foreach ($folder in $folders) { Remove-PoeRoomSeatDirectory $folder -Everything }
    Remove-PoeRoomDrillFolder (Get-PoeRoomDrillFolder $uninstallRoot)
    Check (@(Get-PoeSeatEntryNames $uninstallRoot).Count -eq 0 -and [IO.File]::ReadAllText($outside) -ceq 'keep') 'uninstall: rooms-drill with its windows, a capture folder and a link, and a seat folder with planted content, are removed; the link target stays'
    # Item 4 of the second audit: re-enrolment deletes the windows first, empties each capture folder, and never
    # sets rules on an existing capture folder: one whose rules are not exactly right is removed and created again.
    $orderDrill=Get-PoeRoomDrillFolder ([IO.Directory]::CreateDirectory((Join-Path $tmp 'enrol-order')).FullName)
    foreach ($name in @('claude','codex')) { [IO.Directory]::CreateDirectory((Join-Path $orderDrill $name)) | Out-Null; [IO.File]::WriteAllText((Join-Path (Join-Path $orderDrill $name) 'capture-x.json'),'seat') }
    [IO.File]::WriteAllText((Join-Path $orderDrill 'claude.json'),'{}')
    $script:events=@(); $script:exact=@(); $script:failRoot=$false
    & {
        function New-PoeRoomDrillSecurity($SeatSids) { 'root-rules' }
        function New-PoeRoomDrillFamilySecurity([string]$SeatSid) { 'family-rules' }
        function New-PoeProtectedFolder([string]$Path,$Acl) { $script:events+="create $(Split-Path -Leaf $Path) $Acl present $([IO.Directory]::Exists($Path))"; [void][IO.Directory]::CreateDirectory($Path) }
        function Set-Acl([string]$LiteralPath,$AclObject) {
            $script:events+="set-acl $(Split-Path -Leaf $LiteralPath) windows $(@(Get-PoeSeatEntryNames $LiteralPath | Where-Object { $_ -like '*.json' }).Count)"
            if ($script:failRoot) { throw 'root rules failed' }
        }
        function Get-PoeFolderEvidence([string]$Path) { [pscustomobject]@{Path=$Path} }
        function Test-PoeProgramDataGuard($Evidence) { $true }
        function Test-PoeRoomDrillFamilyEvidence($Evidence,[string]$SeatSid) { $true }
        function Test-PoeRoomDrillFamilyExact($Evidence,[string]$SeatSid) {
            $leaf=Split-Path -Leaf $Evidence.Path
            $script:events+="exact $leaf entries $(@(Get-PoeSeatEntryNames $Evidence.Path).Count)"
            return ($script:exact -contains $leaf)
        }
        try { Set-PoeRoomDrillFolder $orderDrill @{claude=$seatSidA} } catch { $script:events+="error $($_.Exception.Message)" }
        Check ((($script:events) -join ',') -ceq 'set-acl rooms-drill windows 0,exact claude entries 0,create claude family-rules present False' -and
            -not (Test-PoeEntryPresent (Join-Path $orderDrill 'codex')) -and (@(Get-PoeSeatEntryNames $orderDrill) -join ',') -ceq 'claude' -and
            @(Get-PoeSeatEntryNames (Join-Path $orderDrill 'claude')).Count -eq 0) 'item 4: re-enrolment deletes the windows before anything else, empties a capture folder before it looks at its rules, creates one whose rules are not exact again with its rules in the creating call, never sets rules on it, and removes the one of a seat no longer enrolled'
        $script:events=@(); $script:exact=@('claude')
        [IO.File]::WriteAllText((Join-Path (Join-Path $orderDrill 'claude') 'capture-y.json'),'seat')
        Set-PoeRoomDrillFolder $orderDrill @{claude=$seatSidA}
        Check ((($script:events) -join ',') -ceq 'set-acl rooms-drill windows 0,exact claude entries 0' -and @(Get-PoeSeatEntryNames (Join-Path $orderDrill 'claude')).Count -eq 0) 'item 4: a capture folder whose rules are exactly right is emptied and kept, its rules untouched'
        $script:events=@(); $script:failRoot=$true
        [IO.File]::WriteAllText((Join-Path $orderDrill 'codex.json'),'{}')
        Expect-Refusal { Set-PoeRoomDrillFolder $orderDrill @{claude=$seatSidA} } 'root rules failed' 'item 4: a later step of re-enrolment can fail'
        Check (-not (Test-PoeEntryPresent (Join-Path $orderDrill 'codex.json'))) 'item 4: re-enrolling ends a window even when a later step fails'
    }
    $script:failRoot=$false
    # The one message for an entry that could not be deleted names it, says a seat process may hold it, and what to do.
    [IO.File]::WriteAllText((Join-Path (Join-Path $orderDrill 'claude') 'held;name'),'seat')
    & {
        function Remove-PoeDrillEntry([string]$Folder,[string]$Name) { throw 'open failed: The process cannot access the file (Windows error 32)' }
        try { Clear-PoeRoomDrillFamilyFolder (Join-Path $orderDrill 'claude'); $refusal='' } catch { $refusal=$_.Exception.Message }
        Check ($refusal.StartsWith("Could not delete held;name from $(Join-Path $orderDrill 'claude') (open failed:") -and $refusal.Contains('Something running as the seat may be holding it open.') -and
            $refusal.Contains('Sign the seat account out or end its processes, then run install\Enable-RoomSeats.ps1 (with -Remove if you were removing) or install\Uninstall.ps1 again')) 'item 4: an entry that cannot be deleted is named, with why a seat process may hold it and what to do'
    }
    $seatSid='S-1-5-21-1-2-3-1101'
    $opened=[DateTime]::SpecifyKind([DateTime]'2026-12-04T10:00:00',[DateTimeKind]::Utc)
    Expect-Refusal { Open-PoeDrillWindow $tmp 'claude' $seatSid $opened $opened.AddHours(2).AddSeconds(1) } 'at most two hours' 'decision 25: the opening helper refuses a span over two hours'
    Expect-Refusal { Open-PoeDrillWindow $tmp 'claude' $seatSid $opened $opened } 'at most two hours' 'decision 25: the opening helper refuses a window that expires when it opens'
    Expect-Refusal { Open-PoeDrillWindow $tmp 'claude' 'S-1-5-18' $opened $opened.AddMinutes(45) } 'local seat account' 'decision 25: the opening helper names a local seat account'
    Expect-Refusal { Open-PoeDrillWindow $tmp 'claude' $seatSid $opened $opened.AddMinutes(45) } 'missing or not protected' 'decision 25: the opening helper refuses when rooms-drill is missing'
    [IO.Directory]::CreateDirectory($drill)|Out-Null
    $window=Get-PoeRoomDrillFile $tmp 'claude'
    [IO.File]::WriteAllText($window,'host-held')
    & {
        function Get-PoeFolderEvidence([string]$Path) { [pscustomobject]@{Exists=$true} }
        function Test-PoeProgramDataGuard($Evidence) { $true }
        function Remove-PoeSeatEntry([string]$Entry) { }
        Expect-Refusal { Open-PoeDrillWindow $tmp 'claude' $seatSid $opened $opened.AddMinutes(45) } 'could not be deleted' 'decision 25: the opening helper stops when an existing window cannot be deleted'
        Check ([IO.File]::ReadAllText($window) -ceq 'host-held') 'decision 25: the opening helper never writes into an existing entry'
        Expect-Refusal { Close-PoeDrillWindow $tmp 'claude' } 'still there' 'decision 25: the closing helper throws when the window is still there'
    }
    Close-PoeDrillWindow $tmp 'claude'
    Check (-not [IO.File]::Exists($window)) 'decision 25: the closing helper deletes the window and confirms it is gone'
    [void](New-Item -ItemType SymbolicLink -Path $window -Target $outside)
    Close-PoeDrillWindow $tmp 'claude'
    Check (-not (Test-PoeEntryPresent $window) -and [IO.File]::ReadAllText($outside) -ceq 'keep') 'decision 25: the closing helper removes a link without following it'
    Close-PoeDrillWindow $tmp 'codex'
    Write-Output 'PASS decision 25: closing a window that is not open succeeds'
    [IO.Directory]::Delete($drill)
    $wrote=try { New-PoeSeatRecordFile (Join-Path $seat 'seat.json') '{"newer":1}'; $true } catch { $false }
    Check ($wrote -and [IO.File]::ReadAllText((Join-Path $seat 'seat.json')) -ceq '{"newer":1}') 'A3: a new record replaces an existing file'
    $recordAces=@([pscustomobject]@{Allow=$true;Sid='S-1-5-18';Mask=0x1F01FF},[pscustomobject]@{Allow=$true;Sid='S-1-5-32-544';Mask=0x1F01FF},
        [pscustomobject]@{Allow=$true;Sid=$hostSid;Mask=0x120089},[pscustomobject]@{Allow=$true;Sid=$claudeSid;Mask=0x120089})
    Check ((Test-PoeSeatRecordTrusted (Evidence $recordAces)) -and (Test-PoeSeatRecordTrusted (Evidence $recordAces 'S-1-5-18'))) 'A3: an Administrators- or SYSTEM-owned record that only they may write is read'
    foreach ($case in @(@('a record owned by TrustedInstaller',(Evidence $recordAces 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464')),
        @('a record owned by the host',(Evidence $recordAces $hostSid)),@('a record the host may write',(Evidence ($recordAces+[pscustomobject]@{Allow=$true;Sid=$hostSid;Mask=0x120116}))),
        @('a link or folder at the record path',(Evidence $recordAces -Plain $false)),@('a missing record',(Evidence $recordAces -Exists $false)),@('a record without a DACL',(Evidence @() -Dacl $false)))) {
        Check (-not (Test-PoeSeatRecordTrusted $case[1])) "A3: enrolment does not read $($case[0])"
    }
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

# Revision 3, decision 24: the installer's pinned builds are the ones in the code, and enrolment reports
# whether an executable is one of them without refusing.
$source=[IO.File]::ReadAllText((Join-Path $PSScriptRoot '../src/Poe.Providers/NativeInvocation.cs'))
foreach ($family in @('claude','codex')) {
    $build=$script:PoePinnedBuilds[$family]
    $pattern='NativeFamily\.' + $(if ($family -eq 'claude') { 'Claude' } else { 'Codex' }) + ' => new\(NativeFamily\.[A-Za-z]+, "([^"]+)", "([^"]+)", "([^"]+)",\s*"[^"]+",\s*"[^"]+",\s*"([0-9a-f]{64})"\)'
    $found=[regex]::Match($source,$pattern)
    Check ($found.Success -and $found.Groups[1].Value -ceq $build.Version -and $found.Groups[2].Value -ceq $build.Package -and
        $found.Groups[3].Value -ceq $build.PackageVersion -and $found.Groups[4].Value -ceq $build.Sha256) "decision 24: the installer's $family pinned build matches NativeInvocation.Pinned"
    Check ((Get-PoeSeatBuildMessage $family $build.Sha256.ToUpperInvariant()) -clike "*is the recognised pinned build: $($build.Package)@$($build.PackageVersion)*") "decision 24: enrolment reports the $family pinned build as recognised"
    Check ((Get-PoeSeatBuildMessage $family ('0'*64)) -clike '*NOT a recognised pinned build*continues*') "decision 24: enrolment reports another $family executable as unrecognised and continues"
}
Check ((Get-PoeSeatBuildMessage 'codex' $script:PoePinnedBuilds.claude.Sha256) -clike '*NOT a recognised*') 'decision 24: the Claude build is not recognised as the Codex build'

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

# Enable-RoomSeats.ps1, read through its syntax tree: what it checks before its first change, and in
# what order it changes things.
$command=Get-Command (Join-Path $install 'Enable-RoomSeats.ps1')
$ast=$command.ScriptBlock.Ast
$text=$ast.Extent.Text
function Get-Calls($Tree,[string]$Name) { @($Tree.FindAll({param($n) $n -is [Management.Automation.Language.CommandAst] -and $n.GetCommandName() -ceq $Name},$true)) }
function Get-MemberCalls($Tree,[string]$Name) { @($Tree.FindAll({param($n) $n -is [Management.Automation.Language.InvokeMemberExpressionAst] -and $n.Member.Extent.Text -ceq $Name},$true)) }
function Get-At($Nodes) { @($Nodes | ForEach-Object { $_.Extent.StartOffset }) }
$changeNames=@('New-PoeProgramDataGuard','Move-PoeSeatHolds','New-PoeSeatHoldFolder','Initialize-PoeSeatHold','Close-PoeRoomSeatDirectory','Clear-PoeRoomSeatTickets','New-PoeSeatRecordFile','Set-Acl','Register-PoeRoomSeatTask')
$changes=@(foreach ($name in $changeNames) { Get-Calls $ast $name }) + @(Get-MemberCalls $ast 'CreateDirectory')
foreach ($name in $changeNames) { Check (@(Get-Calls $ast $name).Count -ge 1) "Enable-RoomSeats calls $name" }
$batchCalls=@(Get-Calls $ast 'Enable-PoeBatchLogon')
$firstChange=(@(Get-At ($changes+$batchCalls)) | Measure-Object -Minimum).Minimum
foreach ($guard in @('Test-PoeProgramDataGuard','Assert-PoeRoomSeatIdentities','Assert-PoeSeatExecutableName','Get-PoeLocalSid','Get-FileHash','Get-PoeExecutableLocationRefusal','Assert-PoeSeatHoldLocation')) {
    $at=@(Get-At @(Get-Calls $ast $guard))
    Check ($at.Count -ge 1 -and @($at | Where-Object { $_ -gt $firstChange }).Count -eq 0) "Enable-RoomSeats checks $guard before its first change"
}
Check ($text.Contains("`$located = @(,@('executable',`$file.FullName))") -and $text.Contains("`$located += ,@('script',`$scriptFile.FullName)") -and
    $text.Contains('Get-PoeExecutableLocationRefusal $family $entry[0] $entry[1] (Get-PoeExecutableLocationEvidence $entry[1])') -and
    $text.Contains('if ($refusal) { throw $refusal }')) 'enrolment checks the location of each seat''s executable and of its script'
$buildAt=@(Get-At @(Get-Calls $ast 'Get-PoeSeatBuildMessage'))
Check ($buildAt.Count -eq 1 -and $buildAt[0] -lt $firstChange -and $buildAt[0] -gt (@(Get-At @(Get-Calls $ast 'Get-FileHash')) | Measure-Object -Minimum).Minimum) 'decision 24: Enable-RoomSeats reports each recognised build after hashing and before its first change'
# A5: batch logon (where Windows first tests each password) for every seat, before any folder, record or task.
$firstOther=(@(Get-At $changes) | Measure-Object -Minimum).Minimum
Check ($batchCalls.Count -eq 1 -and @(Get-At $batchCalls | Where-Object { $_ -gt $firstOther }).Count -eq 0) 'A5: Enable-RoomSeats grants batch logon before it creates %ProgramData%\OpenAI or touches a seat folder, record or task'
foreach ($call in $batchCalls) {
    $loop=$call.Parent; while ($loop -and $loop -isnot [Management.Automation.Language.ForEachStatementAst]) { $loop=$loop.Parent }
    $inside=@($changes | Where-Object { $loop -and $_.Extent.StartOffset -ge $loop.Extent.StartOffset -and $_.Extent.EndOffset -le $loop.Extent.EndOffset })
    Check ($loop -and $loop.Condition.Extent.Text -ceq '$plans' -and $inside.Count -eq 0) 'A5: the batch logon loop covers every seat and changes nothing else'
}
# Usage holds: the folder, then a record for every seat, before any seat folder, record or task. A lost record is said last.
$holdAt=@(@('Move-PoeSeatHolds','New-PoeSeatHoldFolder','Initialize-PoeSeatHold','Close-PoeRoomSeatDirectory') | ForEach-Object { @(Get-At @(Get-Calls $ast $_)) })
Check ($holdAt.Count -eq 4 -and $holdAt[0] -lt $holdAt[1] -and $holdAt[1] -lt $holdAt[2] -and $holdAt[2] -lt $holdAt[3] -and
    $text.Contains('$oldHoldHost = Assert-PoeSeatHoldLocation $data $hostSid.Value $operator -Move:$MoveSeatHolds') -and
    $text.Contains('if ($oldHoldHost) { Move-PoeSeatHolds $image $data $oldHoldHost $hostSid.Value }') -and
    ($text -replace '\s+',' ').Contains('foreach ($plan in $plans) { $problem = Initialize-PoeSeatHold $image $plan.Family $plan.Sid.Value $hostSid.Value if ($problem) { $badHolds[$plan.Family] = $problem } }')) 'usage holds: enrolment prepares the folder and every seat''s record before it touches a seat folder, record or task'
$warning=@(Get-Calls $ast 'Write-Warning')
Check ($warning.Count -eq 1 -and $warning[0].Extent.Text.Contains('usage hold record') -and $warning[0].Extent.Text.Contains('$($badHolds[$family])') -and $warning[0].Parent.Parent.Parent.Condition.Extent.Text -ceq '$badHolds.Keys' -and
    $warning[0].Extent.StartOffset -gt (@(Get-At @(Get-Calls $ast 'Write-Host')) | Measure-Object -Maximum).Maximum) 'usage holds: enrolment ends with a warning for each seat whose record is lost or damaged'
# A3: in the seat loop the folder is closed, stale tickets go, the old record is read only if trusted, then a new file is created.
$order=@('Close-PoeRoomSeatDirectory','Clear-PoeRoomSeatTickets','Test-PoeSeatRecordTrusted','New-PoeSeatRecordFile','Set-Acl','Register-PoeRoomSeatTask') | ForEach-Object { @(Get-At @(Get-Calls $ast $_))[0] }
Check ((@($order) -join ',') -ceq (@($order | Sort-Object) -join ',')) 'A3: enrolment closes the folder, clears tickets, checks the old record, creates the new one, then opens the folder and registers the task'
$reads=@(Get-MemberCalls $ast 'ReadAllText' | Where-Object { $_.Extent.Text -like '*$recordPath*' })
$guarded=@($reads | Where-Object { $node=$_.Parent; $ok=$false
    while ($node) { if ($node -is [Management.Automation.Language.IfStatementAst] -and $node.Clauses[0].Item1.Extent.Text -like '*Test-PoeSeatRecordTrusted*') { $ok=$true; break }; $node=$node.Parent }
    $ok })
Check ($reads.Count -eq 1 -and $guarded.Count -eq 1) 'A3: the old record is read only inside the trusted-record check'
Check (-not $text.Contains('WriteAllText') -and -not $text.Contains('WriteAllBytes')) 'A3: enrolment writes the record only through New-PoeSeatRecordFile'
# A4: the seat task runs in the system directory, not in the host-writable ticket folder.
$action=@(Get-Calls $ast 'New-ScheduledTaskAction')
$working=if ($action.Count -eq 1) { $elements=$action[0].CommandElements; for ($i=0;$i -lt $elements.Count-1;$i++) { if ($elements[$i] -is [Management.Automation.Language.CommandParameterAst] -and $elements[$i].ParameterName -ceq 'WorkingDirectory') { $elements[$i+1].Extent.Text } } }
Check ($working -ceq '([Environment]::SystemDirectory)') 'A4: the seat task runs in the Windows system directory'
# A6: timestamps are written with the invariant culture.
$stamp=[DateTime]::new(2026,12,4,10,0,0,[DateTimeKind]::Utc)
$culture=[Globalization.CultureInfo]::CurrentCulture
try {
    foreach ($name in @('th-TH','fi-FI','ar-SA')) {
        [Globalization.CultureInfo]::CurrentCulture=[Globalization.CultureInfo]::GetCultureInfo($name)
        Check ((Get-PoeUtcStamp $stamp) -ceq '2026-12-04T10:00:00Z') "A6: the enrolment time is 2026-12-04T10:00:00Z under $name"
    }
} finally { [Globalization.CultureInfo]::CurrentCulture=$culture }
Check (@(Get-Calls $ast 'Get-PoeUtcStamp').Count -eq 1) 'A6: EnrolledUtc comes from Get-PoeUtcStamp'
$cultureBound=@(Get-ChildItem -LiteralPath $install -Filter '*.ps1' | Where-Object { (Get-Content -Raw -LiteralPath $_.FullName) -match "ToString\('[^']*(?:yyyy|HH)[^']*'\)" })
Check ($cultureBound.Count -eq 0) 'A6: no installer formats a timestamp with the current culture'
# A7: what -Remove says, and the consent format in the next steps.
$removeText=@($ast.FindAll({param($n) $n -is [Management.Automation.Language.CommandAst] -and $n.GetCommandName() -ceq 'Write-Output'},$true) | ForEach-Object { $_.Extent.Text }) -join ' '
Check ($removeText.Contains("'Log on as a batch job' right this installer granted") -and $removeText.Contains('not otherwise changed')) 'A7: -Remove says it releases the batch logon right it granted'
Check ($text.Contains('"OperatorConsentUtc": "2026-12-04T10:00:00Z"') -and $text.Contains('The trailing Z') -and $text.Contains('is required')) 'A7: the next steps give the exact consent format and require the trailing Z'
Check ($removeText.Contains('Usage hold records in $data\seat-holds were kept')) 'usage holds: -Remove says it keeps the records'
# No installer deletes or writes a usage hold record or its marker: apart from messages, only RoomSeats.ps1 names the
# folder, and nothing names a record or a marker. A path with a variable in it counts too.
function Test-Message($Node) {
    for ($up=$Node.Parent; $up; $up=$up.Parent) {
        if ($up -is [Management.Automation.Language.ThrowStatementAst] -or
            ($up -is [Management.Automation.Language.CommandAst] -and $up.GetCommandName() -in @('Write-Output','Write-Host','Write-Warning'))) { return $true }
    }
    return $false
}
foreach ($file in @(Get-ChildItem -LiteralPath $install -Filter '*.ps1')) {
    $named=@([Management.Automation.Language.Parser]::ParseFile($file.FullName,[ref]$null,[ref]$null).FindAll({param($n)
        ($n -is [Management.Automation.Language.StringConstantExpressionAst] -or $n -is [Management.Automation.Language.ExpandableStringExpressionAst]) -and
        $n.Value -match 'hold\.json|seat-hold-(?!move)|seat-holds'},$true) | Where-Object { -not (Test-Message $_) } | ForEach-Object Value)
    Check (($named -join ',') -ceq $(if ($file.Name -ceq 'RoomSeats.ps1') { 'seat-holds,seat-holds.*,*-$HostSid.hold.json*,seat-holds,seat-holds,seat-holds.new-$([guid]::NewGuid().ToString(''N'')),seat-holds' } else { '' })) "usage holds: $($file.Name) neither deletes nor writes a record"
}
# The folder above them goes to nothing that could delete it: every other use of $data is the assignment or a message.
$dataUses=@($ast.FindAll({param($n) $n -is [Management.Automation.Language.VariableExpressionAst] -and $n.VariablePath.UserPath -ceq 'data'},$true) | Where-Object { -not (Test-Message $_) } |
    ForEach-Object { if ($_.Parent -is [Management.Automation.Language.CommandAst]) { $_.Parent.GetCommandName() } else { $_.Parent.GetType().Name } })
$uninstallText=[IO.File]::ReadAllText((Join-Path $install 'Uninstall.ps1'))
Check (($dataUses -join ',') -ceq 'AssignmentStatementAst,Assert-PoeSeatHoldLocation,Move-PoeSeatHolds,New-PoeSeatHoldFolder' -and
    [regex]::Matches($uninstallText,'CommonApplicationData|env:ProgramData').Count -eq 1 -and
    $uninstallText.Contains("Remove-PoeOwnedLiveStatus `$state (Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'PoeWin')")) 'usage holds: neither -Remove nor uninstall deletes %ProgramData%\PoeWin'
# A2: Uninstall.ps1 refuses a linked seat folder or one with a subfolder before it changes anything,
# and removes every file at removal.
$uninstallAst=[Management.Automation.Language.Parser]::ParseFile((Join-Path $install 'Uninstall.ps1'),[ref]$null,[ref]$null)
$assertAt=@(Get-At @(Get-Calls $uninstallAst 'Assert-PoeRoomSeatDirectoryRemovable'))
$uninstallChanges=@(Get-At (@(Get-Calls $uninstallAst 'Stop-PoeOwnedLive')+@(Get-Calls $uninstallAst 'Unregister-ScheduledTask')+@(Get-Calls $uninstallAst 'Remove-PoeRoomSeatDirectory')))
Check ($assertAt.Count -eq 1 -and $assertAt[0] -lt ($uninstallChanges | Measure-Object -Minimum).Minimum) 'A2: Uninstall checks the seat folders before it changes anything'
$removal=@(Get-Calls $uninstallAst 'Remove-PoeRoomSeatDirectory')
Check ($removal.Count -eq 1 -and @($removal[0].CommandElements | Where-Object { $_ -is [Management.Automation.Language.CommandParameterAst] -and $_.ParameterName -ceq 'Everything' }).Count -eq 1) 'A2: Uninstall removes every file in a seat folder'
$enrolRemoval=@(Get-Calls $ast 'Remove-PoeRoomSeatDirectory')
$seatRemoval=@($enrolRemoval | Where-Object { -not @($_.CommandElements | Where-Object { $_ -is [Management.Automation.Language.CommandParameterAst] }).Count })
$drillRemoval=@(Get-Calls $ast 'Remove-PoeRoomDrillFolder' | Where-Object { $_.Extent.Text -ceq 'Remove-PoeRoomDrillFolder (Get-PoeRoomDrillFolder $root)' })
Check ($enrolRemoval.Count -eq 1 -and $seatRemoval.Count -eq 1 -and $seatRemoval[0].Extent.Text.Contains('rooms-seat-')) 'A2: Enable-RoomSeats -Remove keeps the stricter removal for seat folders'
Check ($drillRemoval.Count -eq 1) 'decision 25: Enable-RoomSeats -Remove deletes rooms-drill with every window, capture folder and capture, links never followed'
$removableAt=@(Get-At @(Get-Calls $ast 'Assert-PoeRoomDrillRemovable'))
$unregisterAt=@(Get-At @(Get-Calls $ast 'Unregister-ScheduledTask'))
Check ($removableAt.Count -eq 1 -and $removableAt[0] -lt $unregisterAt[0]) 'decision 25: Enable-RoomSeats -Remove checks rooms-drill before it changes anything'
$assertDrillAt=@(Get-At @(Get-Calls $ast 'Assert-PoeRoomDrillFolder'))
$firstChangeAt=@(Get-At @(Get-Calls $ast 'Enable-PoeBatchLogon'))
Check ($assertDrillAt.Count -eq 1 -and $assertDrillAt[0] -lt $firstChangeAt[0] -and @(Get-Calls $ast 'Set-PoeRoomDrillFolder').Count -eq 1) 'decision 25: enrolment checks rooms-drill before any change and then sets its rules and clears it'
Check ($command.Parameters['Remove'].SwitchParameter -and $command.Parameters.ContainsKey('RoomsHost') -and
    -not $command.Parameters.ContainsKey('AcceptedRisks') -and -not $command.Parameters.ContainsKey('OperatorConsentUtc')) 'Enable-RoomSeats has -Remove and no consent or risk parameter'
$tasks=[regex]::Matches($text,"'(Poe[A-Za-z]+-[A-Za-z-]+)'") | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique
Check ((@($tasks) -join ',') -ceq 'PoeRooms-Seat-Claude,PoeRooms-Seat-Codex') 'Enable-RoomSeats names only the seat tasks'
$uninstall=Get-Content -Raw -LiteralPath (Join-Path $install 'Uninstall.ps1')
Check ($uninstall.Contains("'PoeRooms-Seat-Claude','PoeRooms-Seat-Codex'") -and $uninstall.Contains('Remove-PoeRoomSeatDirectory')) 'Uninstall removes the seat tasks and folders'
$drillAssertAt=@(Get-At @(Get-Calls $uninstallAst 'Assert-PoeRoomDrillRemovable'))
Check ($uninstall.Contains('$seatFolders = Get-PoeRoomSeatFolders (Split-Path $state)') -and @(Get-Calls $uninstallAst 'Get-PoeRoomSeatFolders').Count -eq 1 -and
    $drillAssertAt.Count -eq 1 -and $drillAssertAt[0] -lt ($uninstallChanges | Measure-Object -Minimum).Minimum -and @(Get-Calls $uninstallAst 'Remove-PoeRoomDrillFolder').Count -eq 1) 'decision 25: Uninstall checks rooms-drill before any change and removes it with the seat folders'
# Item 2 of the second audit: the compiled delete, read as text (it runs on Windows only). No take-over: nothing
# sets an owner or rules. A refused DELETE is retried with backup intent and the two privileges, which are put
# back as they were in a finally block. Every open passes FILE_COMPLETE_IF_OPLOCKED and treats an oplock break
# in progress as a refusal.
$entrySource=$script:PoeEntrySource
Check (-not $entrySource.Contains('TakeOver') -and -not $entrySource.Contains('NtSetSecurityObject') -and -not $entrySource.Contains('SeTakeOwnershipPrivilege') -and
    -not $entrySource.Contains('ConvertStringSecurityDescriptor')) 'item 2: the entry helper never takes an entry over, sets an owner or rewrites rules'
Check ($entrySource.Contains('NtOpenFile(out handle, access, ref attributes, out io, 7, 0x00200000 | 0x00000100 | options)') -and
    $entrySource.Contains('if (status == 0x108) { handle.Dispose(); error = 742; return handle; }')) 'item 4: every open of an entry passes FILE_OPEN_REPARSE_POINT and FILE_COMPLETE_IF_OPLOCKED, and an oplock break in progress is a refusal'
Check ($entrySource.Contains('int error = TryDelete(path, 0x10000, 0, out stage);') -and $entrySource.Contains('if (error == 5) { backup = true; error = TryBackupDelete(path, out stage); }') -and
    $entrySource.Contains('TryDelete(path, 0x10000 | 0x100, 0x00004000, out stage)') -and $entrySource.Contains('"SeRestorePrivilege"') -and $entrySource.Contains('"SeBackupPrivilege"')) 'item 2: an entry whose rules refuse DELETE is opened again with backup intent for DELETE and FILE_WRITE_ATTRIBUTES, with the restore and backup privileges'
$restoreAt=$entrySource.IndexOf('finally', $entrySource.IndexOf('static int TryBackupDelete'))
Check ($restoreAt -gt 0 -and $entrySource.IndexOf('AdjustTokenPrivileges(token, false, ref previous, 0, IntPtr.Zero, IntPtr.Zero)',$restoreAt) -gt $restoreAt -and
    $entrySource.Contains('ref TwoPrivileges previous, out uint returned') -and [Runtime.InteropServices.Marshal]::SizeOf([type](Get-PoeEntryType).GetNestedType('TwoPrivileges',[Reflection.BindingFlags]'NonPublic')) -eq 28) 'item 2: the privileges'' earlier state is taken in the enabling call and restored in a finally block; TOKEN_PRIVILEGES with two entries is 28 bytes'
# Item 4 of the second audit: a seat that holds a file open cannot stop the rest of uninstall. The seat folders
# and rooms-drill go last, each in its own try, and a failure is raised only after everything else.
$lastOthers=@(Get-At (@(Get-Calls $uninstallAst 'Invoke-PoeWorkerPackage')+@(Get-Calls $uninstallAst 'Remove-NetFirewallRule')+@(Get-Calls $uninstallAst 'Remove-PoeBatchGrants')+
    @(Get-Calls $uninstallAst 'Remove-LocalUser')+@(Get-Calls $uninstallAst 'Invoke-PoeEnrollmentUpdate')+@(Get-Calls $uninstallAst 'Remove-PoeWorkerRead')))
$seatRemovalAt=@(Get-At (@(Get-Calls $uninstallAst 'Remove-PoeRoomSeatDirectory')+@(Get-Calls $uninstallAst 'Remove-PoeRoomDrillFolder')))
$inTry=@((@(Get-Calls $uninstallAst 'Remove-PoeRoomSeatDirectory')+@(Get-Calls $uninstallAst 'Remove-PoeRoomDrillFolder')) | Where-Object {
    $node=$_.Parent; $found=$false; while ($node) { if ($node -is [Management.Automation.Language.TryStatementAst] -and $node.CatchClauses.Count -and $node.Body.Extent.Text.Contains($_.Extent.Text)) { $found=$true; break }; $node=$node.Parent }; $found })
Check ($lastOthers.Count -ge 6 -and $seatRemovalAt.Count -eq 2 -and ($seatRemovalAt | Measure-Object -Minimum).Minimum -gt ($lastOthers | Measure-Object -Maximum).Maximum -and $inTry.Count -eq 2 -and
    $uninstall.Contains('if ($seatFailures.Count) { throw "Uninstall removed everything else.')) 'item 4: Uninstall removes the seat folders and rooms-drill after the worker package, registry, firewall and batch-logon clean-up, and fails only after the rest is done'
# The window helper checks the folder and the file after it writes, with the worker's rule.
$seatsAst=[Management.Automation.Language.Parser]::ParseFile((Join-Path $install 'RoomSeats.ps1'),[ref]$null,[ref]$null)
$openFn=$seatsAst.Find({param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq 'Open-PoeDrillWindow'},$true)
$writeAt=@(Get-At @($openFn.FindAll({param($n) $n -is [Management.Automation.Language.InvokeMemberExpressionAst] -and $n.Member.Extent.Text -ceq 'Write'},$true)))
$resultAt=@(Get-At @(Get-Calls $openFn 'Assert-PoeDrillWindowResult'))
Check ($resultAt.Count -eq 1 -and $writeAt.Count -eq 1 -and $resultAt[0] -gt $writeAt[0]) 'decision 25: the opening helper checks the folder and the file with the worker''s rule after it writes'
$batch=Get-Content -Raw -LiteralPath (Join-Path $install 'BatchLogon.ps1')
Check ($batch.Contains("'PoeRooms-Seat-Claude','PoeRooms-Seat-Codex'")) 'batch logon grants for seat accounts stay while their tasks exist'
