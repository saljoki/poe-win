# Rooms seats (Revision 2, decisions 15, 18 and 20). Pure rules first; the Windows-only parts follow.
$script:PoeSeatTrusted = @('S-1-5-18','S-1-5-32-544','S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464')
# FILE_ADD_FILE, FILE_ADD_SUBDIRECTORY, FILE_WRITE_EA, FILE_DELETE_CHILD, FILE_WRITE_ATTRIBUTES, DELETE,
# WRITE_DAC, WRITE_OWNER, MAXIMUM_ALLOWED, GENERIC_ALL and GENERIC_WRITE. Same rule as ProgramDataAccess.Safe.
$script:PoeSeatWriteRights = 0x2 -bor 0x4 -bor 0x10 -bor 0x40 -bor 0x100 -bor 0x10000 -bor 0x40000 -bor 0x80000 -bor 0x02000000 -bor 0x10000000 -bor 0x40000000
# FILE_GENERIC_READ | FILE_GENERIC_EXECUTE: what the Rooms host needs to start the seat task.
$script:PoeSeatTaskRun = 0x1200a9

function Get-PoeRoomSeatTaskName([ValidateSet('claude','codex')][string]$Family) {
    if ($Family -ceq 'claude') { return 'PoeRooms-Seat-Claude' }
    if ($Family -ceq 'codex') { return 'PoeRooms-Seat-Codex' }
    throw 'Seat family must be claude or codex.'
}

# Decision 18: %ProgramData%\OpenAI must exist as a plain directory owned by Administrators, SYSTEM or
# TrustedInstaller and must grant nobody else a right to create, write, delete or change permissions.
function Test-PoeProgramDataGuard($Evidence) {
    if (-not $Evidence.Exists -or -not $Evidence.Plain -or $Evidence.Owner -notin $script:PoeSeatTrusted -or -not $Evidence.DaclPresent) { return $false }
    foreach ($ace in @($Evidence.Aces)) {
        if ($ace.Allow -and $ace.Sid -notin $script:PoeSeatTrusted -and ($ace.Mask -band $script:PoeSeatWriteRights)) { return $false }
    }
    return $true
}

# Decision 20: a seat account must differ from the Rooms host, the operator, the worker, the overnight
# author and reviewer, the chat and live accounts and the other seat. The host must differ from them too.
function Assert-PoeRoomSeatIdentities([string]$Root,[string]$HostSid,[hashtable]$Seats,[string[]]$Operators) {
    $roles=[ordered]@{}
    $roles['worker']=if ([IO.File]::Exists("$Root/state/worker.sid")) { [IO.File]::ReadAllText("$Root/state/worker.sid") }
    $roles['operator']=if ([IO.File]::Exists("$Root/state/operator.sid")) { [IO.File]::ReadAllText("$Root/state/operator.sid") }
    $roles['chat']=if ([IO.File]::Exists("$Root/state/chat.sid")) { [IO.File]::ReadAllText("$Root/state/chat.sid") }
    $roles['live']=if ([IO.File]::Exists("$Root/state/live.sid")) { [IO.File]::ReadAllText("$Root/state/live.sid") }
    foreach ($role in @('Author','Reviewer')) {
        $file="$Root/agent-$role/role.json"
        $roles[$role.ToLowerInvariant()]=if ([IO.File]::Exists($file)) { ([IO.File]::ReadAllText($file) | ConvertFrom-Json).Sid }
    }
    $index=0
    foreach ($sid in @($Operators)) { if ($sid) { $roles["operator$index"]=$sid; $index++ } }
    $all=[ordered]@{}
    foreach ($name in $roles.Keys) { if ($roles[$name]) { $all[$name]=$roles[$name] } }
    if (-not $HostSid) { throw 'The Rooms host account is required.' }
    foreach ($name in $all.Keys) {
        if ($all[$name] -ieq $HostSid) { throw "The Rooms host account must differ from the $($name -replace '[0-9]+$','') account." }
    }
    $seen=@{}
    foreach ($family in @($Seats.Keys)) {
        $sid=$Seats[$family]
        if (-not $sid) { continue }
        if ($sid -ieq $HostSid) { throw "The $family seat account must differ from the Rooms host account." }
        foreach ($name in $all.Keys) {
            if ($all[$name] -ieq $sid) { throw "The $family seat account must differ from the $($name -replace '[0-9]+$','') account." }
        }
        if ($seen.ContainsKey($sid.ToUpperInvariant())) { throw 'The claude and codex seats require distinct accounts.' }
        $seen[$sid.ToUpperInvariant()]=$family
    }
}

# Mirrors WindowsSeat.Validate: the file that is started is <family>.exe, or node.exe with a .js, .cjs
# or .mjs entry point. Shims (.cmd, .bat, .ps1) are refused.
function Assert-PoeSeatExecutableName([string]$Family,[string]$Executable,[string]$Script) {
    $pattern='\A[A-Za-z]:\\(?:[^\\/:*?"<>|\x00-\x1f]+\\)*[^\\/:*?"<>|\x00-\x1f]+\z'
    if ($Executable -notmatch $pattern -or ($Script -and $Script -notmatch $pattern)) { throw "Use an absolute local path for the $Family seat." }
    $name=$Executable.Split('\')[-1]
    if ($Script) {
        if ($name -ine 'node.exe' -or $Script -notmatch '\.(?:js|cjs|mjs)\z') { throw "A $Family seat with a script must start node.exe with a .js, .cjs or .mjs entry point." }
    } elseif ($name -ine "$Family.exe") { throw "The $Family seat must start $Family.exe (shims such as .cmd, .bat and .ps1 are refused)." }
}

# The Seats fragment for pilot.json. It carries no OperatorConsentUtc and no AcceptedRisks:
# both are the owner's to add.
function Get-PoeRoomSeatFragment([object[]]$Records) {
    $entries=foreach ($record in $Records) {
        $entry=[ordered]@{Family=$record.Family;AgentId=$record.AgentId;ProviderId=$record.ProviderId;ModelId=$record.ModelId;
            AccountSid=$record.AccountSid;Executable=$record.Executable;ExecutableSha256=$record.ExecutableSha256}
        if ($record.ScriptSha256) { $entry.ScriptSha256=$record.ScriptSha256 }
        [pscustomobject]$entry
    }
    return (ConvertTo-Json -InputObject @{Seats=@($entries)} -Depth 4)
}

function Get-PoeRoomSeatTaskSddl([string]$HostSid) {
    if ($HostSid -notmatch '\AS-1-5-21-(?:[0-9]{1,10}-){3}[0-9]{1,10}\z') { throw 'The Rooms host must be a local account.' }
    return ('D:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;0x{0:x};;;{1})' -f $script:PoeSeatTaskRun,$HostSid)
}

# Reads the DACL of an SDDL string without Win32, so the rule also runs in the portable checks.
# An entry it cannot read becomes an allow entry with every right for an unknown SID.
function ConvertFrom-PoeDaclSddl([string]$Sddl) {
    $aliases=@{SY='S-1-5-18';BA='S-1-5-32-544';BU='S-1-5-32-545';AU='S-1-5-11';WD='S-1-1-0';IU='S-1-5-4';BG='S-1-5-32-546';CO='S-1-3-0';OW='S-1-3-4'}
    $rights=@{FA=0x1F01FF;FR=0x120089;FX=0x1200A0;FW=0x120116;GA=0x10000000;GR=[long]0x80000000;GW=0x40000000;GX=0x20000000;RC=0x20000;SD=0x10000;WD=0x40000;WO=0x80000}
    if ($Sddl -cnotmatch '\AD:[A-Z]*((?:\([^()]*\))*)\z') { return $null }
    $entries=@()
    foreach ($match in [regex]::Matches($Matches[1],'\(([^()]*)\)')) {
        $parts=$match.Groups[1].Value.Split(';')
        $unknown=[pscustomobject]@{Allow=$true;Sid='';Mask=[long]-1}
        if ($parts.Count -ne 6 -or $parts[0] -notin @('A','D') -or $parts[3] -or $parts[4]) { $entries+=$unknown; continue }
        $sid=if ($aliases.ContainsKey($parts[5])) { $aliases[$parts[5]] } elseif ($parts[5] -cmatch '\AS-1-[0-9-]+\z') { $parts[5] } else { '' }
        $mask=[long]0
        if ($parts[2] -cmatch '\A0x([0-9a-fA-F]{1,8})\z') { $mask=[Convert]::ToInt64($Matches[1],16) }
        elseif ($parts[2] -cmatch '\A(?:[A-Z]{2})+\z') {
            for ($i=0;$i -lt $parts[2].Length;$i+=2) {
                $code=$parts[2].Substring($i,2)
                if ($rights.ContainsKey($code)) { $mask=$mask -bor $rights[$code] } else { $mask=[long]-1 }
            }
        } else { $mask=[long]-1 }
        $entries+=[pscustomobject]@{Allow=($parts[0] -ceq 'A');Sid=$sid;Mask=$mask}
    }
    return ,$entries
}

# Decision 15: only the host may start the task, besides Administrators and SYSTEM, and the host may only read and run it.
function Test-PoeRoomSeatTaskSddl([string]$Sddl,[string]$HostSid) {
    $entries=ConvertFrom-PoeDaclSddl $Sddl
    if ($null -eq $entries) { return $false }
    $hostAce=$false
    foreach ($ace in $entries) {
        if (-not $ace.Allow) { continue }
        if ($ace.Sid -in @('S-1-5-18','S-1-5-32-544')) { continue }
        if ($ace.Sid -ine $HostSid -or ($ace.Mask -band (-bnot [long]$script:PoeSeatTaskRun))) { return $false }
        $hostAce=$true
    }
    return $hostAce
}

# The host may create files in its seat folder, so anything there but an Administrators-owned
# seat.json and the host's own tickets is untrusted input to the scripts that run as administrator.
# drill.json is not special here: drill windows live in rooms-drill (decision 25 as amended).
function Test-PoeSeatTicketName([string]$Name) { $Name -ceq 'ticket.json' -or $Name -cmatch '\Aticket-[0-9a-f]{32}\.tmp\z' }

# Revision 3, decision 24: the pinned builds, by the SHA-256 of the official Windows x64 executable in the
# vendor's npm package. The same values as NativeInvocation.Pinned; tests/RoomSeatsEnrollment.ps1 compares them.
$script:PoePinnedBuilds = @{
    claude = [pscustomobject]@{Version='2.1.335';Package='@anthropic-ai/claude-code-win32-x64';PackageVersion='2.1.335';Sha256='4aae08c238a535bc3671ef0d0745a18dafe5f237c008b33bbb48b7b27bfecd49'}
    codex = [pscustomobject]@{Version='0.173.0';Package='@openai/codex';PackageVersion='0.173.0-win32-x64';Sha256='ca2ad541683b3743e62bc3fb8b4d226bb4b88b555314e902a9851b45dd5fcaf7'}
}

# Enrolment reports whether an executable is a recognised pinned build. It does not refuse: stand-ins are
# enrolled the same way. The operator drill refuses an unrecognised build.
function Get-PoeSeatBuildMessage([string]$Family,[string]$Sha256) {
    $build = $script:PoePinnedBuilds[$Family]
    if ($build -and $Sha256 -ieq $build.Sha256) { return "The $Family executable is the recognised pinned build: $($build.Package)@$($build.PackageVersion) (client $($build.Version))." }
    return "The $Family executable is NOT a recognised pinned build (SHA-256 $Sha256). Enrolment continues; the operator drill refuses an unrecognised build. The pinned build is $($build.Package)@$($build.PackageVersion)."
}

# Leaves Administrators and SYSTEM as the only accounts with access, owner Administrators, protected.
# Explicit entries on a file the host created stay, but deleting it needs only the folder's rights.
function Close-PoeRoomSeatDirectory([string]$Path) {
    $closed = New-Object Security.AccessControl.DirectorySecurity
    $closed.SetOwner([Security.Principal.SecurityIdentifier]'S-1-5-32-544')
    $closed.SetAccessRuleProtection($true,$false)
    foreach ($sid in @('S-1-5-18','S-1-5-32-544')) {
        $closed.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]$sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
    }
    Set-Acl -LiteralPath $Path -AclObject $closed
}

# Deletes one folder entry without following it: a file or a link to a file goes with File.Delete,
# a link to a folder with a non-recursive Directory.Delete, which removes the link and not its target.
# A plain subfolder is refused.
function Remove-PoeSeatEntry([string]$Entry) {
    $attributes=[IO.File]::GetAttributes($Entry)
    if ($attributes -band [IO.FileAttributes]::Directory) {
        if (-not ($attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "Refused subfolder $Entry" }
        [IO.Directory]::Delete($Entry,$false)
    } else {
        # DeleteFile refuses a read-only file; the attribute is cleared on a plain file only, never through a link.
        if (($attributes -band [IO.FileAttributes]::ReadOnly) -and -not ($attributes -band [IO.FileAttributes]::ReparsePoint)) {
            [IO.File]::SetAttributes($Entry,($attributes -band (-bnot [IO.FileAttributes]::ReadOnly)))
        }
        [IO.File]::Delete($Entry)
    }
}

function Get-PoeSeatEntryNames([string]$Path) { @([IO.Directory]::EnumerateFileSystemEntries($Path) | ForEach-Object { [IO.Path]::GetFileName($_) } | Sort-Object) }

# The folders uninstall checks and then removes with every entry: both seat folders and rooms-drill.
function Get-PoeRoomSeatFolders([string]$Root) {
    @(@('claude','codex') | ForEach-Object { Join-Path $Root "rooms-seat-$_" }) + @(Get-PoeRoomDrillFolder $Root)
}

# A seat folder must not be a link, and uninstall refuses one that holds a plain subfolder.
# Uninstall.ps1 calls this before it changes anything.
function Assert-PoeRoomSeatDirectoryRemovable([string]$Path) {
    if (-not [IO.Directory]::Exists($Path)) { return }
    if ((Get-Item -Force -LiteralPath $Path).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Refused reparse point $Path" }
    foreach ($entry in @([IO.Directory]::EnumerateFileSystemEntries($Path))) {
        $attributes=[IO.File]::GetAttributes($entry)
        if (($attributes -band [IO.FileAttributes]::Directory) -and -not ($attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "Refused $Path`: it contains the subfolder $([IO.Path]::GetFileName($entry))." }
    }
}

# -Remove: closes the folder, deletes the record, the ticket and its temporary files, then the folder.
# Anything else stays in the closed folder and removal stops, naming it, so the operator can inspect it.
# -Everything (Uninstall.ps1): every entry goes, links removed and never followed; a plain subfolder refuses.
function Remove-PoeRoomSeatDirectory([string]$Path,[switch]$Everything) {
    if (-not [IO.Directory]::Exists($Path)) { return }
    if ((Get-Item -Force -LiteralPath $Path).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Refused reparse point $Path" }
    Close-PoeRoomSeatDirectory $Path
    foreach ($entry in @([IO.Directory]::EnumerateFileSystemEntries($Path))) {
        $name=[IO.Path]::GetFileName($entry)
        if ($Everything -or $name -ceq 'seat.json' -or (Test-PoeSeatTicketName $name)) { Remove-PoeSeatEntry $entry }
    }
    $left=@(Get-PoeSeatEntryNames $Path)
    if ($left.Count) { throw "Unexpected content left in $Path ($($left -join ', ')); the folder is closed to Administrators and SYSTEM and was not removed." }
    [IO.Directory]::Delete($Path)
}

# Enrolment, after it closed the folder: a stale ticket from an earlier host goes; anything else but
# seat.json stops enrolment, naming it, with the folder left closed.
function Clear-PoeRoomSeatTickets([string]$Path) {
    foreach ($entry in @([IO.Directory]::EnumerateFileSystemEntries($Path))) {
        if (Test-PoeSeatTicketName ([IO.Path]::GetFileName($entry))) { Remove-PoeSeatEntry $entry }
    }
    $left=@(Get-PoeSeatEntryNames $Path | Where-Object { $_ -cne 'seat.json' })
    if ($left.Count) { throw "Unexpected content in $Path ($($left -join ', ')); the folder is closed to Administrators and SYSTEM. Inspect and remove it, then run this script again." }
}

# An earlier record is read for its identifiers only if it is a plain file owned by Administrators or
# SYSTEM that nobody else may write, the rule the host and the worker apply to it.
function Test-PoeSeatRecordTrusted($Evidence) { $Evidence.Owner -in @('S-1-5-18','S-1-5-32-544') -and (Test-PoeProgramDataGuard $Evidence) }

# Replaces whatever is at Path (file or link) with a new file; it never writes through an existing entry.
function New-PoeSeatRecordFile([string]$Path,[string]$Text) {
    $present=$true
    try { [void][IO.File]::GetAttributes($Path) } catch [IO.FileNotFoundException],[IO.DirectoryNotFoundException] { $present=$false }
    if ($present) { Remove-PoeSeatEntry $Path }
    $bytes=(New-Object Text.UTF8Encoding $false).GetBytes($Text)
    $file=[IO.File]::Open($Path,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
    try { $file.Write($bytes,0,$bytes.Length) } finally { $file.Dispose() }
}

# Culture-independent: the record's time must parse the same on every machine.
function Get-PoeUtcStamp([DateTime]$Time=[DateTime]::UtcNow) { $Time.ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ',[Globalization.CultureInfo]::InvariantCulture) }

function Get-PoeFolderEvidence([string]$Path) { Get-PoeEntryEvidence $Path $true }

function Get-PoeEntryEvidence([string]$Path,[bool]$Directory) {
    $none=[pscustomobject]@{Exists=$false;Plain=$false;Owner=$null;DaclPresent=$false;Aces=@()}
    $item=$null
    try { $item=Get-Item -Force -LiteralPath $Path -ErrorAction Stop } catch [Management.Automation.ItemNotFoundException] { return $none }
    if ($item.PSIsContainer -ne $Directory -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        return [pscustomobject]@{Exists=$true;Plain=$false;Owner=$null;DaclPresent=$false;Aces=@()}
    }
    $raw=New-Object Security.AccessControl.RawSecurityDescriptor ((Get-Acl -LiteralPath $Path).GetSecurityDescriptorBinaryForm()),0
    $aces=@()
    if ($raw.DiscretionaryAcl) {
        foreach ($ace in $raw.DiscretionaryAcl) {
            if ($ace -is [Security.AccessControl.CommonAce] -and $ace.AceQualifier -in @('AccessAllowed','AccessDenied')) {
                $aces+=[pscustomobject]@{Allow=($ace.AceQualifier -eq 'AccessAllowed');Sid=$ace.SecurityIdentifier.Value;Mask=$ace.AccessMask
                    InheritOnly=((([int]$ace.AceFlags) -band 0x8) -ne 0)}
            } else { $aces+=[pscustomobject]@{Allow=$true;Sid='';Mask=-1;InheritOnly=$false} }
        }
    }
    $owner=if ($raw.Owner) { $raw.Owner.Value } else { $null }
    return [pscustomobject]@{Exists=$true;Plain=$true;Owner=$owner;DaclPresent=($null -ne $raw.DiscretionaryAcl);Aces=$aces}
}

# Creates %ProgramData%\OpenAI with its final rules in one call, then checks the result with the worker's rule.
function New-PoeProgramDataGuard([string]$Path) {
    $acl=New-Object Security.AccessControl.DirectorySecurity
    $acl.SetOwner([Security.Principal.SecurityIdentifier]'S-1-5-32-544')
    $acl.SetAccessRuleProtection($true,$false)
    foreach ($entry in @(@('S-1-5-18','FullControl'),@('S-1-5-32-544','FullControl'),@('S-1-5-32-545','ReadAndExecute'))) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]$entry[0],$entry[1],'ContainerInherit,ObjectInherit','None','Allow'))
    }
    if ([IO.Directory].GetMethod('CreateDirectory',[type[]]@([string],[Security.AccessControl.DirectorySecurity]))) {
        [void][IO.Directory]::CreateDirectory($Path,$acl)
    } else { [IO.FileSystemAclExtensions]::Create([IO.DirectoryInfo]::new($Path),$acl) }
    if (-not (Test-PoeProgramDataGuard (Get-PoeFolderEvidence $Path))) { throw "$Path does not have the expected access rules after it was created." }
}

# Decision 15: an on-demand task that runs the installed PoeWin.exe as the seat, startable only by the host.
function Register-PoeRoomSeatTask([string]$Name,$Action,[PSCredential]$Credential,[string]$Tag,[string]$HostSid) {
    $settings=New-ScheduledTaskSettingsSet -MultipleInstances Parallel -ExecutionTimeLimit (New-TimeSpan -Minutes 15) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
    Register-ScheduledTask -TaskName $Name -TaskPath '\' -Action $Action -User $Credential.UserName -Password $Credential.GetNetworkCredential().Password `
        -RunLevel Limited -Description $Tag -Settings $settings -Force | Out-Null
    $service=New-Object -ComObject Schedule.Service
    $service.Connect()
    $task=$service.GetFolder('\').GetTask($Name)
    # TASK_DONT_ADD_PRINCIPAL_ACE: the seat account gets no right on its own task.
    $task.SetSecurityDescriptor((Get-PoeRoomSeatTaskSddl $HostSid),0x10)
    $applied=$service.GetFolder('\').GetTask($Name).GetSecurityDescriptor(4)
    if (-not (Test-PoeRoomSeatTaskSddl $applied $HostSid)) { throw "Task $Name has unexpected access rules: $applied" }
    return $applied
}


# --- Drill windows (Revision 3, decision 25 as amended after the audit of Part A) --------------------
# A window is rooms-drill\<family>.json under the installation folder. rooms-drill is owned by
# Administrators with inheritance off: SYSTEM and Administrators have full control, each enrolled seat may
# read, and nobody else, the host account included, has any access. The worker honours a window only if
# the folder and the file each pass Test-PoeProgramDataGuard (the rule of ProgramDataAccess.Safe).
function Get-PoeRoomDrillFolder([string]$Root) { Join-Path $Root 'rooms-drill' }
function Get-PoeRoomDrillFile([string]$Root,[ValidateSet('claude','codex')][string]$Family) { Join-Path (Get-PoeRoomDrillFolder $Root) "$Family.json" }
# Whether anything (file, folder or link) is at Path, without following it.
function Test-PoeEntryPresent([string]$Path) {
    try { [void][IO.File]::GetAttributes($Path); return $true } catch [IO.FileNotFoundException],[IO.DirectoryNotFoundException] { return $false }
}

# The folder's rules, naming the seats enrolled now.
function New-PoeRoomDrillSecurity([string[]]$SeatSids) {
    $acl=New-Object Security.AccessControl.DirectorySecurity
    $acl.SetOwner([Security.Principal.SecurityIdentifier]'S-1-5-32-544')
    $acl.SetAccessRuleProtection($true,$false)
    foreach ($sid in @('S-1-5-18','S-1-5-32-544')) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]$sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
    }
    foreach ($sid in @($SeatSids | Where-Object { $_ } | Sort-Object -Unique)) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]$sid,'ReadAndExecute','ContainerInherit,ObjectInherit','None','Allow'))
    }
    return $acl
}

# Before enrolment changes anything: an existing rooms-drill must be a plain folder, not a link or a file.
function Assert-PoeRoomDrillFolder([string]$Path) {
    $evidence=Get-PoeEntryEvidence $Path $true
    if ($evidence.Exists -and -not $evidence.Plain) { throw "Refused $Path`: it is a link or a file. Remove it, then run this script again." }
}

# Enrolment: creates rooms-drill with its final rules in one call, or re-applies them so they name the
# seats enrolled now; then deletes every window file (re-enrolling ends a window) and stops on anything else.
function Set-PoeRoomDrillFolder([string]$Path,[string[]]$SeatSids) {
    Assert-PoeRoomDrillFolder $Path
    $acl=New-PoeRoomDrillSecurity $SeatSids
    if (-not [IO.Directory]::Exists($Path)) {
        if ([IO.Directory].GetMethod('CreateDirectory',[type[]]@([string],[Security.AccessControl.DirectorySecurity]))) {
            [void][IO.Directory]::CreateDirectory($Path,$acl)
        } else { [IO.FileSystemAclExtensions]::Create([IO.DirectoryInfo]::new($Path),$acl) }
    } else { Set-Acl -LiteralPath $Path -AclObject $acl }
    if (-not (Test-PoeProgramDataGuard (Get-PoeFolderEvidence $Path))) { throw "$Path does not have the expected access rules." }
    Clear-PoeRoomDrillFolder $Path
}

# Deletes every *.json entry (links removed, never followed) and stops, naming it, on anything else.
function Clear-PoeRoomDrillFolder([string]$Path) {
    foreach ($entry in @([IO.Directory]::EnumerateFileSystemEntries($Path))) {
        if ([IO.Path]::GetFileName($entry) -like '*.json') { Remove-PoeSeatEntry $entry }
    }
    $left=@(Get-PoeSeatEntryNames $Path)
    if ($left.Count) { throw "Unexpected content in $Path ($($left -join ', ')). Inspect and remove it, then run this script again." }
}

# The window file's bytes: UTF-8 through an encoding object that writes no byte-order mark (the worker does
# not strip one; Set-Content -Encoding UTF8 and Out-File in Windows PowerShell 5.1 would write one).
function Get-PoeDrillWindowBytes([DateTime]$OpenedUtc,[DateTime]$ExpiresUtc) {
    (New-Object Text.UTF8Encoding $false).GetBytes('{"OpenedUtc":"' + (Get-PoeUtcStamp $OpenedUtc) + '","ExpiresUtc":"' + (Get-PoeUtcStamp $ExpiresUtc) + '"}')
}

# Opens a window on one seat: deletes any existing file (stopping if that fails), creates the file with
# create-new and its final security in the same call, never writes into an existing entry and never sets
# rules afterwards, then requires the worker's rule for the folder and the file.
function Open-PoeDrillWindow([string]$Root,[ValidateSet('claude','codex')][string]$Family,[string]$SeatSid,[DateTime]$OpenedUtc,[DateTime]$ExpiresUtc) {
    $folder=Get-PoeRoomDrillFolder $Root
    $path=Get-PoeRoomDrillFile $Root $Family
    if ($SeatSid -notmatch '\AS-1-5-21-(?:[0-9]{1,10}-){3}[0-9]{1,10}\z') { throw 'A drill window names a local seat account.' }
    $opened=$OpenedUtc.ToUniversalTime(); $expires=$ExpiresUtc.ToUniversalTime()
    if ($expires -le $opened -or ($expires - $opened).TotalHours -gt 2) { throw 'A drill window lasts more than nothing and at most two hours.' }
    if (-not (Test-PoeProgramDataGuard (Get-PoeFolderEvidence $folder))) { throw "$folder is missing or not protected. Run install\Enable-RoomSeats.ps1 again." }
    if (Test-PoeEntryPresent $path) {
        Remove-PoeSeatEntry $path
        if (Test-PoeEntryPresent $path) { throw "The old window $path could not be deleted." }
    }
    $rules=New-Object Security.AccessControl.FileSecurity
    $rules.SetOwner([Security.Principal.SecurityIdentifier]'S-1-5-32-544')
    $rules.SetAccessRuleProtection($true,$false)
    foreach ($entry in @(@('S-1-5-18','FullControl'),@('S-1-5-32-544','FullControl'),@($SeatSid,'Read'))) {
        $rules.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]$entry[0],[Security.AccessControl.FileSystemRights]$entry[1],'Allow'))
    }
    $bytes=Get-PoeDrillWindowBytes $opened $expires
    $rights=[Security.AccessControl.FileSystemRights]::Write
    if ('System.IO.FileSystemAclExtensions' -as [type]) {
        $stream=[IO.FileSystemAclExtensions]::Create([IO.FileInfo]::new($path),[IO.FileMode]::CreateNew,$rights,[IO.FileShare]::None,4096,[IO.FileOptions]::None,$rules)
    } else {
        $stream=New-Object IO.FileStream $path,([IO.FileMode]::CreateNew),$rights,([IO.FileShare]::None),4096,([IO.FileOptions]::None),$rules
    }
    try { $stream.Write($bytes,0,$bytes.Length) } finally { $stream.Dispose() }
    if (-not (Test-PoeProgramDataGuard (Get-PoeFolderEvidence $folder)) -or -not (Test-PoeProgramDataGuard (Get-PoeEntryEvidence $path $false))) {
        throw "The drill window $path or its folder does not pass the worker's rule."
    }
    return $path
}

# Closes a window: deletes the file (a link is removed, never followed) and confirms it is gone.
function Close-PoeDrillWindow([string]$Root,[ValidateSet('claude','codex')][string]$Family) {
    $path=Get-PoeRoomDrillFile $Root $Family
    if (Test-PoeEntryPresent $path) { Remove-PoeSeatEntry $path }
    if (Test-PoeEntryPresent $path) { throw "The drill window $path is still there." }
}


# --- Where a client executable may live (from the audit of Part A) ------------------------------------
# Pure rules over the evidence Get-PoeEntryEvidence reads; the operator drill and enrolment use them. The executable's own folder: nobody but Administrators, SYSTEM or TrustedInstaller may create,
# write, delete or change permissions in it, inherit-only entries included (Test-PoeProgramDataGuard).
function Test-PoeExecutableFolderEvidence($Evidence) { if ($null -eq $Evidence) { return $false }; Test-PoeProgramDataGuard $Evidence }

# Each ancestor up to the drive root: a plain folder with a trusted owner in which nobody else holds
# delete, delete-child, change-permissions, take-ownership, generic-all or maximum-allowed, so the folder
# below cannot be renamed, deleted or replaced. Inherit-only entries grant nothing on the folder itself and
# create rights are allowed: the default rules of C:\ and C:\Program Files pass.
function Test-PoeAncestorFolderEvidence($Evidence) {
    if ($null -eq $Evidence) { return $false }
    if (-not $Evidence.Exists -or -not $Evidence.Plain -or $Evidence.Owner -notin $script:PoeSeatTrusted -or -not $Evidence.DaclPresent) { return $false }
    $dangerous = 0x40 -bor 0x10000 -bor 0x40000 -bor 0x80000 -bor 0x02000000 -bor 0x10000000
    foreach ($ace in @($Evidence.Aces)) {
        if (-not $ace.Allow -or $ace.Sid -in $script:PoeSeatTrusted) { continue }
        if ($ace.PSObject.Properties['InheritOnly'] -and $ace.InheritOnly) { continue }
        if ([long]$ace.Mask -band $dangerous) { return $false }
    }
    return $true
}

# The folders above an executable's folder, nearest first, ending at the drive root (C:\).
function Get-PoeAncestorPaths([string]$Folder) {
    if ($Folder -notmatch '\A[A-Za-z]:\\') { throw "Use an absolute local path: $Folder" }
    $parts = $Folder.TrimEnd('\').Split('\')
    for ($i = $parts.Count - 1; $i -ge 1; $i--) {
        if ($i -eq 1) { $parts[0] + '\' } else { ($parts[0..($i - 1)] -join '\') }
    }
}

# The executable's folder and every ancestor: $null when all pass, else the first path that fails.
# Evidence maps each path to what Get-PoeEntryEvidence read for it.
function Get-PoeExecutableLocationFault([string]$Folder,$Evidence) {
    if (-not (Test-PoeExecutableFolderEvidence $Evidence[$Folder])) { return $Folder }
    foreach ($path in @(Get-PoeAncestorPaths $Folder)) {
        if (-not (Test-PoeAncestorFolderEvidence $Evidence[$path])) { return $path }
    }
    return $null
}

# The folder that holds a file, by its Windows path, on any platform (C:\x.exe gives C:\).
function Get-PoeWindowsParent([string]$File) {
    if ($File -notmatch '\A[A-Za-z]:\\') { throw "Use an absolute local path: $File" }
    $folder = $File.Substring(0, $File.TrimEnd('\').LastIndexOf('\'))
    if ($folder.Length -eq 2) { return $folder + '\' }
    return $folder
}

# Enrolment's refusal for a client an ordinary account could change: $null when the folder and every
# ancestor pass, else the message, which names the folder, says what is wrong and what to do. Label is
# 'executable' or 'script'. Pure: Evidence maps each path to what Get-PoeEntryEvidence read for it.
function Get-PoeExecutableLocationRefusal([string]$Family,[string]$Label,[string]$File,$Evidence) {
    $folder = Get-PoeWindowsParent $File
    $fault = Get-PoeExecutableLocationFault $folder $Evidence
    if (-not $fault) { return $null }
    if ($fault -ceq $folder) {
        return ("The $Family $Label $File is in $folder, which lets an account other than Administrators, SYSTEM or TrustedInstaller " +
            "create, write, delete or change permissions in it, or is not a plain folder they own. Enrolment changed nothing. " +
            "Give the folder its own rules, as docs/collaboration/release.md, step 3 does, then run this script again: " +
            "icacls `"$folder`" /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-32-545:(OI)(CI)RX' " +
            "and icacls `"$folder`" /setowner '*S-1-5-32-544'.")
    }
    return ("The $Family $Label $File is under $fault, which an ordinary account could rename, delete or replace, or which is a link " +
        "or not owned by Administrators, SYSTEM or TrustedInstaller. Enrolment changed nothing. Install the client under " +
        "C:\Program Files as docs/collaboration/release.md, step 3 describes, then run this script again.")
}

# What Get-PoeEntryEvidence reads for a file's folder and every ancestor. An entry that cannot be read is
# left out, so the rule above refuses it.
function Get-PoeExecutableLocationEvidence([string]$File) {
    $folder = Get-PoeWindowsParent $File
    $evidence = @{}
    foreach ($path in @(@($folder) + @(Get-PoeAncestorPaths $folder))) { try { $evidence[$path] = Get-PoeEntryEvidence $path $true } catch { } }
    return $evidence
}
