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
# author and reviewer, the chat and live accounts and the other seat, enrolled now or earlier. The host must differ from them too.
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
    # A run for one seat: the other seat as its protected record names it.
    foreach ($family in @('claude','codex')) {
        $file="$Root/rooms-seat-$family/seat.json"
        if (-not $Seats[$family] -and (Test-PoeSeatRecordTrusted (Get-PoeEntryEvidence $file $false))) { $roles["enrolled $family seat"]=([IO.File]::ReadAllText($file) | ConvertFrom-Json).AccountSid }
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

# The seat folders uninstall checks and then removes with every entry; rooms-drill, which holds the
# capture folders, has its own pair (Assert-PoeRoomDrillRemovable, Remove-PoeRoomDrillFolder).
function Get-PoeRoomSeatFolders([string]$Root) {
    @(@('claude','codex') | ForEach-Object { Join-Path $Root "rooms-seat-$_" })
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
                    InheritOnly=((([int]$ace.AceFlags) -band 0x8) -ne 0);Flags=([int]$ace.AceFlags)}
            } else { $aces+=[pscustomobject]@{Allow=$true;Sid='';Mask=-1;InheritOnly=$false;Flags=0} }
        }
    }
    $owner=if ($raw.Owner) { $raw.Owner.Value } else { $null }
    $protected=(([int]$raw.ControlFlags) -band 0x1000) -ne 0
    return [pscustomobject]@{Exists=$true;Plain=$true;Owner=$owner;DaclPresent=($null -ne $raw.DiscretionaryAcl);Aces=$aces;Protected=$protected}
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

# Usage holds (#174). %ProgramData%\PoeWin\seat-holds keeps one record per provider and seat account that stops a paid
# or uncertain retry. The Rooms host reads and writes the records; a seat has no access. The rules are what the host
# checks at start-up (RoomsPilot.CheckPrivate) and what it needs to replace a record. -Remove and uninstall keep them.
function Test-PoeLocalAccountSid([string]$Sid) { $Sid -match '\AS-1-5-21-(?:[0-9]{1,10}-){3}[0-9]{1,10}\z' }

function Get-PoeSeatHoldSddl([string]$HostSid) {
    if (-not (Test-PoeLocalAccountSid $HostSid)) { throw 'The Rooms host must be a local account.' }
    return "O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1301bf;;;$HostSid)"
}

function New-PoeFolderSecurity([string]$Sddl) {
    $acl = New-Object Security.AccessControl.DirectorySecurity
    $acl.SetSecurityDescriptorSddlForm($Sddl,[Security.AccessControl.AccessControlSections]'Owner,Access')
    return $acl
}

# Whether a hold folder, as Get-PoeFolderEvidence reads it, has exactly those rules. SYSTEM may own it too.
function Test-PoeSeatHoldFolder($Evidence,[string]$HostSid) {
    if (-not $Evidence.Exists -or -not $Evidence.Plain -or $Evidence.Owner -notin @('S-1-5-18','S-1-5-32-544') -or -not $Evidence.DaclPresent -or -not $Evidence.Protected) { return $false }
    $want = @("True S-1-5-18 $(0x1F01FF) 3","True S-1-5-32-544 $(0x1F01FF) 3","True $HostSid $(0x1301BF) 3")
    $have = @($Evidence.Aces | ForEach-Object { "$([bool]$_.Allow) $($_.Sid) $([long]$_.Mask) $([int]$_.Flags)" })
    return ($have.Count -eq $want.Count -and @($want | Where-Object { $_ -cnotin $have }).Count -eq 0)
}

# Whether the host accepts a file in the hold folder at start-up and can use it: the host may modify it and nobody else has
# access. A moved file keeps the rules of the folder it came from. The operator may own it, as enrolment then corrects that.
function Test-PoeSeatHoldFile($Evidence,[string]$HostSid,[string]$Operator) {
    if (-not $Evidence.Exists -or -not $Evidence.Plain -or $Evidence.Owner -notin @('S-1-5-18','S-1-5-32-544',$HostSid,$Operator) -or -not $Evidence.DaclPresent) { return $false }
    $mask = 0
    foreach ($ace in @($Evidence.Aces)) {
        if (-not $ace.Allow -or $ace.Sid -notin @('S-1-5-18','S-1-5-32-544',$HostSid)) { return $false }
        if ($ace.Sid -ceq $HostSid) { $mask = $mask -bor $ace.Mask }
    }
    return (($mask -band 0x1301BF) -eq 0x1301BF)
}

# The check phase, before any change. An existing hold folder is never given new rules: the host can create files in it,
# and Set-Acl would push the folder's entries through a hard link to a file elsewhere. With -Move it returns the account
# whose records must move first: the host of seat-holds, or after an interrupted move of the folder that has the records.
function Assert-PoeSeatHoldLocation([string]$Data,[string]$HostSid,[string]$Operator,[switch]$Move) {
    $parent = Get-PoeFolderEvidence $Data
    if ($parent.Exists -and -not (Test-PoeProgramDataGuard $parent)) {
        throw "$Data exists and lets an account other than Administrators, SYSTEM or TrustedInstaller create, write, delete or change permissions in it, or is not a plain folder owned by them. Enrolment changed nothing. Correct its owner and access rules, then run this script again."
    }
    $holds = Join-Path $Data 'seat-holds'; $owner = $HostSid
    # The complete copy of an interrupted move comes before the original records, seat-holds.old.
    $found = @(@($holds,"$holds.ready","$holds.old") | Where-Object { Test-PoeEntryPresent $_ })
    if (-not $found) {
        # An empty folder would hide that the records are elsewhere. No step of a move leaves this, but a hand can.
        $trace = @(if ($parent.Exists) { Get-ChildItem -Force -LiteralPath $Data -Filter 'seat-holds.*' })
        if ($trace) { throw "$holds is gone, but $($trace.FullName -join ', ') exists. Enrolment changed nothing, because it would start with an empty folder. Do not delete anything: the records stop a paid or uncertain retry. Stop the Rooms host and read 'A missing or damaged record' in docs/collaboration/alpha-providers.md." }
        return
    }
    $folder = $found[0]
    # A move never leaves both. A later one could otherwise go on from records that lack newer holds.
    if ($folder -ceq $holds -and $found.Count -gt 1) { throw "Both $holds and $($found[1]) exist. Enrolment changed nothing. Do not delete either: its records stop a paid or uncertain retry. Find out which one has the latest records, then read 'Move the records to another host account' in docs/collaboration/alpha-providers.md." }
    $evidence = Get-PoeFolderEvidence $folder
    $moves = $folder -cne $holds -or -not (Test-PoeSeatHoldFolder $evidence $HostSid)
    if ($moves) {
        $owner = @($evidence.Aces | ForEach-Object { $_.Sid } | Where-Object { Test-PoeLocalAccountSid $_ }) | Select-Object -First 1
        if (-not $owner -or -not (Test-PoeSeatHoldFolder $evidence $owner)) {
            throw "$folder does not have the access rules that enrolment gives it for a Rooms host. Enrolment changed nothing. Do not delete it: its records stop a paid or uncertain retry. Read 'Move the records to another host account' in docs/collaboration/alpha-providers.md."
        }
    }
    # The folder lets its host change every record. The records outlive -Remove, so they are asked, not only the enrolment.
    foreach ($file in @(Get-ChildItem -Force -LiteralPath $found)) {
        if ($file.Name -like "*-$HostSid.hold.json*") {
            throw "$($file.FullName) names the account given as -RoomsHost as a seat. A seat must not be able to change the records that hold it. Enrolment changed nothing. Do not delete the file. Use another account as the Rooms host."
        }
    }
    if ($moves -and -not $Move) {
        throw "$folder holds the usage hold records of another Rooms host account ($owner), or of a move that was interrupted. Enrolment changed nothing. Do not delete it: its records stop a paid or uncertain retry. Stop the Rooms host, then run this script again with -MoveSeatHolds."
    }
    foreach ($file in @(Get-ChildItem -Force -LiteralPath $folder)) {
        if (-not (Test-PoeSeatHoldFile (Get-PoeEntryEvidence $file.FullName $false) $owner $Operator)) {
            throw "$($file.FullName) is not a plain file with the access rules that the Rooms host needs. Enrolment changed nothing. Do not delete it: it may stop a paid or uncertain retry. Stop the Rooms host, move the file out of the folder and copy it back, so that it takes the folder's rules, then run this script again."
        }
    }
    if ($moves) { return $owner }
}

# %ProgramData%\PoeWin, for live-status.json and seat-holds. Ordinary users can create folders in %ProgramData%, so it is
# made under another name with its final rules and then renamed: the rename fails if a foreign path wins the race. The
# record in the state folder says that this installation made it. It comes first, so an interruption leaves a record
# without a folder, which the next run completes, and never a folder that Enable-LiveLane.ps1 refuses as unowned.
function New-PoeDataFolder([string]$State,[string]$Data) {
    $stage = "$Data.new-$([guid]::NewGuid().ToString('N'))"
    # Users may only traverse it (0x20, with SYNCHRONIZE).
    New-PoeProtectedFolder $stage (New-PoeFolderSecurity 'O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;;0x100020;;;BU)')
    $record = Join-Path $State 'live-status-owned'
    $recorded = Test-PoeEntryPresent $record
    [IO.File]::WriteAllText($record,'PoeWin live status v1')
    try { [IO.Directory]::Move($stage,$Data) }
    catch {
        # A foreign folder won. A record of this run would claim it, and uninstall would stop at it. The first error counts.
        if (-not $recorded) { try { [IO.File]::Delete($record) } catch { } }
        throw
    }
}

# Creates what is missing after the check phase. An existing hold folder and its records are left as they are.
function New-PoeSeatHoldFolder([string]$State,[string]$Data,[string]$HostSid) {
    if (-not (Test-PoeEntryPresent $Data)) { New-PoeDataFolder $State $Data }
    # Again: an ordinary user could have created the folder since the check phase, and could then replace what is in it.
    if (-not (Test-PoeProgramDataGuard (Get-PoeFolderEvidence $Data))) {
        throw "$Data appeared or changed while enrolment ran, and an account other than Administrators, SYSTEM or TrustedInstaller can change it. No usage hold, seat folder, record or task was changed. Find out who created it and remove it, then run this script again."
    }
    $holds = Join-Path $Data 'seat-holds'
    if (-not (Test-PoeEntryPresent $holds)) { New-PoeProtectedFolder $holds (New-PoeFolderSecurity (Get-PoeSeatHoldSddl $HostSid)) }
    if (-not (Test-PoeSeatHoldFolder (Get-PoeFolderEvidence $holds) $HostSid)) { throw "$holds does not have the expected access rules after it was created." }
}

# Moves the records to a folder for this host. PoeWin.exe marks every seat they name, renames their folder to seat-holds.old
# and copies them. Only a complete copy gets the name seat-holds.ready. So after every step one of these three folders has
# all records, Assert-PoeSeatHoldLocation finds it, and an interrupted move goes on from it.
function Move-PoeSeatHolds([string]$Image,[string]$Data,[string]$OldHostSid,[string]$HostSid) {
    $holds = Join-Path $Data 'seat-holds'
    if (Test-PoeEntryPresent "$holds.ready") {
        Complete-PoeSeatHoldMove $Data
        # That was all, unless the interrupted move was to another host account. Then the records go on from there.
        if ($OldHostSid -ceq $HostSid) { return }
    }
    $stage = "seat-holds.new-$([guid]::NewGuid().ToString('N'))"
    New-PoeProtectedFolder (Join-Path $Data $stage) (New-PoeFolderSecurity (Get-PoeSeatHoldSddl $HostSid))
    $output = @(& $Image rooms-seat-hold-move $OldHostSid $HostSid $stage)
    $code = $LASTEXITCODE
    foreach ($line in $output) { Write-Host $line }
    if ($code -ne 0) { throw "PoeWin.exe could not move the usage hold records (exit $code). No record was deleted, and no seat folder, record or task was changed. If it printed its usage, install the PoeWin.exe that came with this script first. If it named a file that does not belong to a seat, find out what it is and move it out of the folder. Otherwise make sure that the Rooms host is stopped. Then run this script again with -MoveSeatHolds." }
    [IO.Directory]::Move((Join-Path $Data $stage),"$holds.ready")
    Complete-PoeSeatHoldMove $Data
}

# The original records get their last name before the copy is in use. No later move goes on from them: they then lack newer holds.
function Complete-PoeSeatHoldMove([string]$Data) {
    $holds = Join-Path $Data 'seat-holds'
    if (Test-PoeEntryPresent "$holds.old") { [IO.Directory]::Move("$holds.old","$holds.moved-$([DateTime]::UtcNow.ToString('yyyyMMddTHHmmssfffffffZ',[Globalization.CultureInfo]::InvariantCulture))") }
    [IO.Directory]::Move("$holds.ready",$holds)
    Write-Host "Usage holds moved. The original records stay in $holds.moved-<time>."
}

# PoeWin.exe creates the record, because it alone defines the format, and only the first time the seat is enrolled.
# Returns what is wrong if the record is gone or damaged, and otherwise nothing. The seat then stays held.
function Initialize-PoeSeatHold([string]$Image,[string]$Family,[string]$SeatSid,[string]$HostSid) {
    $output = @(& $Image rooms-seat-hold $Family $SeatSid $HostSid)
    $code = $LASTEXITCODE
    foreach ($line in $output) { Write-Host $line }
    if ($code -notin @(0,3,4)) { throw "PoeWin.exe could not prepare the $Family seat's usage hold (exit $code). No seat folder, record or task was changed. If it printed its usage, install the PoeWin.exe that came with this script first." }
    # 3 and 4 are answers. A caller that reads the exit code of the whole script must not take them for a failure.
    $global:LASTEXITCODE = 0
    if ($code -eq 3) { return 'is missing' }
    if ($code -eq 4) { return 'cannot be read' }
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

# --- Capture folders (decision 25 as amended after the audit of Part B) ---------------------------------
# A capture is written by the seat's worker into rooms-drill\<family>. That folder is owned by
# Administrators with inheritance off: SYSTEM and Administrators have full control of it and of the files
# in it, and the seat may, on this folder only, list it, create files, traverse it, read its attributes and
# permissions, and synchronize: no subfolder, no link to one, no delete of a file it does not own, no change
# of attributes or rules. Files created there take an OWNER RIGHTS entry that grants their owner READ_CONTROL
# only, so the seat's other processes cannot write, delete, rename or re-rule a capture its worker wrote (the
# worker writes through the handle that created it). Every folder on the path to a capture is therefore one
# only an administrator can change. The seat can still create files of any name, with rules of its own
# choosing, at any time, so the scripts never fail on a name: they delete every file, links removed and never
# followed.
function Get-PoeRoomDrillFamilyFolder([string]$Root,[ValidateSet('claude','codex')][string]$Family) { Join-Path (Get-PoeRoomDrillFolder $Root) $Family }
# ListDirectory, CreateFiles, Traverse, ReadAttributes, ReadPermissions and Synchronize.
$script:PoeDrillSeatRights = 0x1 -bor 0x2 -bor 0x20 -bor 0x80 -bor 0x20000 -bor 0x100000

# The capture folder's rules as SDDL: owner Administrators, inheritance off; SYSTEM and Administrators full
# control of the folder and everything in it; OWNER RIGHTS READ_CONTROL on files only (object inherit, inherit
# only); the seat the rights above on the folder only.
function Get-PoeRoomDrillFamilySddl([string]$SeatSid) {
    if ($SeatSid -notmatch '\AS-1-5-21-(?:[0-9]{1,10}-){3}[0-9]{1,10}\z') { throw 'A capture folder names a local seat account.' }
    return ('O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OIIO;RC;;;S-1-3-4)(A;;0x{0:x};;;{1})' -f $script:PoeDrillSeatRights,$SeatSid)
}

function New-PoeRoomDrillFamilySecurity([string]$SeatSid) {
    $acl=New-Object Security.AccessControl.DirectorySecurity
    $acl.SetSecurityDescriptorSddlForm((Get-PoeRoomDrillFamilySddl $SeatSid),[Security.AccessControl.AccessControlSections]'Owner,Access')
    return $acl
}

# The OWNER RIGHTS entry of a capture folder: READ_CONTROL only, object inherit and inherit only, nothing else.
function Test-PoeDrillOwnerRightsAce($Ace) {
    $flags = 0; if ($Ace.PSObject.Properties['Flags']) { $flags = [int]$Ace.Flags }
    return ($Ace.Allow -and $Ace.Sid -ceq 'S-1-3-4' -and [long]$Ace.Mask -eq 0x20000 -and ($flags -band 0x1F) -eq 0x9)
}

# The capture folder's rules, as Get-PoeEntryEvidence reads them: a plain folder owned by Administrators,
# SYSTEM or TrustedInstaller whose only allow entries are SYSTEM, Administrators, exactly one OWNER RIGHTS
# entry as above and exactly one entry for the enrolled seat, with at most the rights above, list and create
# files among them, on this folder only (no inheritance flag). Deny entries only take rights away.
function Test-PoeRoomDrillFamilyEvidence($Evidence,[string]$SeatSid) {
    if ($null -eq $Evidence -or -not $Evidence.Exists -or -not $Evidence.Plain -or $Evidence.Owner -notin $script:PoeSeatTrusted -or -not $Evidence.DaclPresent) { return $false }
    $seat = 0; $ownerRights = 0
    foreach ($ace in @($Evidence.Aces)) {
        if (-not $ace.Allow -or $ace.Sid -cin @('S-1-5-18','S-1-5-32-544')) { continue }
        if (Test-PoeDrillOwnerRightsAce $ace) { $ownerRights++; continue }
        if (-not $SeatSid -or $ace.Sid -ine $SeatSid) { return $false }
        $flags = 0; if ($ace.PSObject.Properties['Flags']) { $flags = [int]$ace.Flags }
        if ($flags -band 0xB) { return $false }
        if (([long]$ace.Mask -band (-bnot [long]$script:PoeDrillSeatRights)) -or (([long]$ace.Mask -band 0x3) -ne 0x3)) { return $false }
        $seat++
    }
    return ($seat -eq 1 -and $ownerRights -eq 1)
}

# Whether a capture folder has exactly the rules enrolment gives it: owner Administrators, inheritance off,
# and the four entries of Get-PoeRoomDrillFamilySddl, nothing else.
function Test-PoeRoomDrillFamilyExact($Evidence,[string]$SeatSid) {
    if (-not (Test-PoeRoomDrillFamilyEvidence $Evidence $SeatSid) -or $Evidence.Owner -cne 'S-1-5-32-544' -or -not $Evidence.PSObject.Properties['Protected'] -or -not $Evidence.Protected) { return $false }
    $want = @(@('S-1-5-18',0x1F01FF,3),@('S-1-5-32-544',0x1F01FF,3),@('S-1-3-4',0x20000,9),@($SeatSid,[long]$script:PoeDrillSeatRights,0))
    $aces = @($Evidence.Aces)
    if ($aces.Count -ne $want.Count) { return $false }
    foreach ($entry in $want) {
        $found = @($aces | Where-Object { $flags = 0; if ($_.PSObject.Properties['Flags']) { $flags = [int]$_.Flags }
            $_.Allow -and $_.Sid -ieq $entry[0] -and [long]$_.Mask -eq [long]$entry[1] -and $flags -eq $entry[2] })
        if ($found.Count -ne 1) { return $false }
    }
    return $true
}

# Reads a folder's entry names and deletes one entry without following it, by the folder's path and the
# name as Windows stores it (\\?\ paths, so a name Win32 would rewrite, such as one ending in a dot or a
# space, is still the entry that is deleted). The handle is opened on the entry itself with DELETE only,
# which the folder's delete-child right grants whatever the file's own rules say, and the entry is removed
# with POSIX semantics, read-only attribute ignored; if that is refused, the same open and delete are tried
# once more with backup intent. Nothing sets an owner or rules. Compiled once per session under a name that
# carries a hash of its source. Off Windows (the portable checks) the plain .NET calls stand in.
$script:PoeEntrySource = @'
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
namespace PoeRoomSeatsHASH
{
    public static class Entries
    {
        // WIN32_FIND_DATAW: FILETIME is two DWORDs with 4-byte alignment, so no field here is a long. 592 bytes.
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct FindData
        {
            public uint Attributes, CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh, SizeHigh, SizeLow, Reserved0, Reserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string ShortName;
        }
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr FindFirstFileW(string pattern, out FindData data);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool FindNextFileW(IntPtr find, out FindData data);
        [DllImport("kernel32.dll")] static extern bool FindClose(IntPtr find);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, ref uint info, int size);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern uint GetFileAttributesW(string name);
        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr process, uint access, out SafeFileHandle token);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool LookupPrivilegeValueW(string system, string name, out long luid);
        // TOKEN_PRIVILEGES holding two LUID_AND_ATTRIBUTES: a DWORD count, then (LUID, DWORD) pairs at 4-byte
        // alignment, 28 bytes. A LUID is a DWORD and a LONG, read here as one little-endian long.
        [StructLayout(LayoutKind.Sequential, Pack = 4)] struct TwoPrivileges { public uint Count; public long Luid0; public uint Attributes0; public long Luid1; public uint Attributes1; }
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool AdjustTokenPrivileges(SafeFileHandle token, bool disableAll, ref TwoPrivileges state, uint length, ref TwoPrivileges previous, out uint returned);
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool AdjustTokenPrivileges(SafeFileHandle token, bool disableAll, ref TwoPrivileges state, uint length, IntPtr previous, IntPtr returned);

        static string Long(string folder)
        {
            if (folder == null || folder.Length < 3 || folder[1] != ':' || folder[2] != '\\') throw new ArgumentException("Use an absolute local path.");
            return @"\\?\" + folder.TrimEnd('\\');
        }

        public static string[] Names(string folder)
        {
            List<string> names = new List<string>();
            FindData data;
            IntPtr find = FindFirstFileW(Long(folder) + @"\*", out data);
            if (find == new IntPtr(-1))
            {
                int error = Marshal.GetLastWin32Error();
                if (error == 2 || error == 3 || error == 18) return names.ToArray();
                throw new Win32Exception(error, "list " + folder);
            }
            try
            {
                do { if (data.Name != "." && data.Name != "..") names.Add(data.Name); } while (FindNextFileW(find, out data));
                int last = Marshal.GetLastWin32Error();
                if (last != 18) throw new Win32Exception(last, "list " + folder);
            }
            finally { FindClose(find); }
            names.Sort(StringComparer.Ordinal);
            return names.ToArray();
        }

        static void CheckName(string name)
        {
            if (string.IsNullOrEmpty(name) || name == "." || name == ".." || name.IndexOf('\\') >= 0 || name.IndexOf('/') >= 0) throw new ArgumentException("Not an entry name.");
        }

        // The entry's own attributes (a link is not followed), or -1 if it is gone.
        public static long Attributes(string folder, string name)
        {
            CheckName(name);
            uint attributes = GetFileAttributesW(Long(folder) + "\\" + name);
            if (attributes == 0xFFFFFFFF)
            {
                int error = Marshal.GetLastWin32Error();
                if (error == 2 || error == 3) return -1;
                throw new Win32Exception(error, "inspect an entry of " + folder);
            }
            return attributes;
        }

        [StructLayout(LayoutKind.Sequential)] struct UnicodeName { public ushort Length, MaximumLength; public IntPtr Buffer; }
        [StructLayout(LayoutKind.Sequential)]
        struct ObjectAttributes { public int Length; public IntPtr Root; public IntPtr Name; public uint Attributes; public IntPtr Descriptor; public IntPtr Quality; }
        [StructLayout(LayoutKind.Sequential)] struct IoStatus { public IntPtr Status; public IntPtr Information; }
        [DllImport("ntdll.dll")] static extern int NtOpenFile(out SafeFileHandle handle, uint access, ref ObjectAttributes attributes, out IoStatus io, uint share, uint options);
        [DllImport("ntdll.dll")] static extern int RtlNtStatusToDosError(int status);

        // Opens the entry itself (FILE_OPEN_REPARSE_POINT: a link is never followed) with exactly the access asked
        // for. CreateFileW would add SYNCHRONIZE and FILE_READ_ATTRIBUTES, which a file whose own rules leave
        // Administrators out does not grant even when the folder grants delete-child. FILE_COMPLETE_IF_OPLOCKED: a
        // seat process holding an oplock cannot make this wait; STATUS_OPLOCK_BREAK_IN_PROGRESS (0x108, a success
        // code) is a refusal, its handle closed. Error is a Win32 code.
        static SafeFileHandle OpenEntry(string path, uint access, uint options, out int error)
        {
            string nt = @"\??\" + path.Substring(4);
            IntPtr buffer = Marshal.StringToHGlobalUni(nt), name = IntPtr.Zero;
            try
            {
                UnicodeName text = new UnicodeName();
                text.Length = checked((ushort)(nt.Length * 2)); text.MaximumLength = checked((ushort)(nt.Length * 2 + 2)); text.Buffer = buffer;
                name = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(UnicodeName)));
                Marshal.StructureToPtr(text, name, false);
                ObjectAttributes attributes = new ObjectAttributes();
                attributes.Length = Marshal.SizeOf(typeof(ObjectAttributes)); attributes.Name = name; attributes.Attributes = 0x40;
                IoStatus io;
                SafeFileHandle handle;
                int status = NtOpenFile(out handle, access, ref attributes, out io, 7, 0x00200000 | 0x00000100 | options);
                if (status == 0x108) { handle.Dispose(); error = 742; return handle; }
                error = status < 0 ? RtlNtStatusToDosError(status) : 0;
                return handle;
            }
            finally { if (name != IntPtr.Zero) Marshal.FreeHGlobal(name); Marshal.FreeHGlobal(buffer); }
        }

        // Returns 0 when the entry is gone, else the Win32 error and the stage that failed. The disposition is
        // FileDispositionInfoEx: FILE_DISPOSITION_DELETE | POSIX_SEMANTICS | IGNORE_READONLY_ATTRIBUTE.
        static int TryDelete(string path, uint access, uint options, out string stage)
        {
            int error;
            stage = "open";
            using (SafeFileHandle handle = OpenEntry(path, access, options, out error))
            {
                if (error != 0 || handle.IsInvalid) return error == 0 ? 6 : error;
                stage = "delete";
                uint flags = 0x13;
                if (!SetFileInformationByHandle(handle, 21, ref flags, 4)) return Marshal.GetLastWin32Error();
                return 0;
            }
        }

        // The second attempt, for an entry whose own rules refuse the first: the same open and the same delete,
        // asking for DELETE | FILE_WRITE_ATTRIBUTES with FILE_OPEN_FOR_BACKUP_INTENT, SeRestorePrivilege and
        // SeBackupPrivilege enabled for this call only (an elevated administrator holds both).
        // https://learn.microsoft.com/windows/win32/secauthz/privilege-constants: SE_RESTORE_NAME "causes the system
        // to grant all write access control to any file, regardless of the ACL specified for the file", listing
        // DELETE and FILE_GENERIC_WRITE (which holds FILE_WRITE_ATTRIBUTES).
        // https://learn.microsoft.com/windows-hardware/drivers/ddi/ntifs/nf-ntifs-ntcreatefile: with
        // FILE_OPEN_FOR_BACKUP_INTENT "the system should check for certain access rights and grant the caller the
        // appropriate access to the file - before checking the DesiredAccess parameter against the file's security
        // descriptor". Nothing sets an owner or rules, so a name swapped for a hard link costs at most the removal of
        // a name in this folder. The token's earlier state of both privileges is restored on every path.
        static int TryBackupDelete(string path, out string stage)
        {
            stage = "enable SeRestorePrivilege and SeBackupPrivilege";
            SafeFileHandle token;
            if (!OpenProcessToken(GetCurrentProcess(), 0x28, out token)) return Marshal.GetLastWin32Error();
            using (token)
            {
                TwoPrivileges wanted = new TwoPrivileges();
                wanted.Count = 2; wanted.Attributes0 = 2; wanted.Attributes1 = 2;
                if (!LookupPrivilegeValueW(null, "SeRestorePrivilege", out wanted.Luid0)) return Marshal.GetLastWin32Error();
                if (!LookupPrivilegeValueW(null, "SeBackupPrivilege", out wanted.Luid1)) return Marshal.GetLastWin32Error();
                TwoPrivileges previous = new TwoPrivileges();
                uint returned;
                bool adjusted = AdjustTokenPrivileges(token, false, ref wanted, (uint)Marshal.SizeOf(typeof(TwoPrivileges)), ref previous, out returned);
                // ERROR_NOT_ALL_ASSIGNED (1300) comes with success when the token lacks a privilege: a refusal.
                int adjustError = Marshal.GetLastWin32Error();
                if (!adjusted) return adjustError;
                int result;
                try { result = adjustError != 0 ? adjustError : TryDelete(path, 0x10000 | 0x100, 0x00004000, out stage); }
                finally
                {
                    if (previous.Count > 0 && !AdjustTokenPrivileges(token, false, ref previous, 0, IntPtr.Zero, IntPtr.Zero))
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "restore the token's earlier privileges");
                }
                return result;
            }
        }

        // DELETE alone first, which the folder's delete-child right grants whatever the entry's own rules say.
        // Windows still refuses when those rules leave Administrators out and the entry is read-only (ignoring the
        // attribute needs FILE_WRITE_ATTRIBUTES by the entry's rules); on access denied the entry is opened again
        // with backup intent. Returns true when that second open was needed.
        public static bool Delete(string folder, string name)
        {
            CheckName(name);
            string path = Long(folder) + "\\" + name;
            string stage;
            int error = TryDelete(path, 0x10000, 0, out stage);
            bool backup = false;
            if (error == 5) { backup = true; error = TryBackupDelete(path, out stage); }
            if (error != 0) throw new Win32Exception(error, stage + (backup ? " with backup intent" : "") + " failed: " + new Win32Exception(error).Message + " (Windows error " + error + ")");
            return backup;
        }
    }
}
'@

$script:PoeEntryType = $null
function Get-PoeEntryType {
    if (-not $script:PoeEntryType) {
        $sha = [Security.Cryptography.SHA256]::Create()
        try { $hash = (($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($script:PoeEntrySource)) | Select-Object -First 6 | ForEach-Object { $_.ToString('x2') }) -join '') } finally { $sha.Dispose() }
        $name = "PoeRoomSeats$hash.Entries"
        if (-not ($name -as [type])) { Add-Type -TypeDefinition ($script:PoeEntrySource.Replace('PoeRoomSeatsHASH',"PoeRoomSeats$hash")) -Language CSharp }
        $script:PoeEntryType = $name -as [type]
    }
    return $script:PoeEntryType
}
function Test-PoeWindowsHost { return ([Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT) }

function Get-PoeDrillEntryNames([string]$Folder) {
    if (Test-PoeWindowsHost) { return @((Get-PoeEntryType)::Names($Folder)) }
    return @(Get-PoeSeatEntryNames $Folder)
}

# An entry's own attributes by its stored name, or $null if it is gone.
function Get-PoeDrillEntryAttributes([string]$Folder,[string]$Name) {
    if (Test-PoeWindowsHost) { $value = (Get-PoeEntryType)::Attributes($Folder,$Name); if ($value -lt 0) { return $null }; return [IO.FileAttributes][int]$value }
    try { return [IO.File]::GetAttributes((Join-Path $Folder $Name)) } catch [IO.FileNotFoundException],[IO.DirectoryNotFoundException] { return $null }
}

# Returns $true when the entry's own rules refused a plain delete and backup intent was needed.
function Remove-PoeDrillEntry([string]$Folder,[string]$Name) {
    if (Test-PoeWindowsHost) { return [bool](Get-PoeEntryType)::Delete($Folder,$Name) }
    Remove-PoeSeatEntry (Join-Path $Folder $Name)
    return $false
}

# A name the seat chose, fit for a message: escape sequences for anything outside printable ASCII, at most 64 characters.
function ConvertTo-PoeEntryLabel([string]$Name) {
    $builder = New-Object Text.StringBuilder
    foreach ($c in $Name.ToCharArray()) {
        if ([int]$c -ge 0x20 -and [int]$c -le 0x7E) { [void]$builder.Append($c) } else { [void]$builder.Append(('\u{0:X4}' -f [int]$c)) }
    }
    $text = $builder.ToString()
    if ($text.Length -gt 64) { $text = $text.Substring(0,61) + '...' }
    return $text
}

# The one message for an entry of a capture folder that could not be deleted, in enrolment, -Remove, uninstall
# and the drill: the entry, why it may be held, and what to do.
function Get-PoeDrillEntryRefusal([string]$Folder,[string]$Name,[string]$Detail) {
    "Could not delete $(ConvertTo-PoeEntryLabel $Name) from $Folder ($Detail). Something running as the seat may be holding it open. " +
        'Sign the seat account out or end its processes, then run install\Enable-RoomSeats.ps1 (with -Remove if you were removing) or install\Uninstall.ps1 again; each deletes it.'
}

# Deletes every entry in a capture folder: files and links to files, links removed and never followed.
# A plain subfolder, which the seat cannot create, stops it (the check phase refuses one first).
function Clear-PoeRoomDrillFamilyFolder([string]$Path) {
    $failures = @()
    foreach ($name in @(Get-PoeDrillEntryNames $Path)) {
        try { if (Remove-PoeDrillEntry $Path $name) { Write-Host "Deleted $(ConvertTo-PoeEntryLabel $name) from $Path with backup intent: its own rules refused a plain delete." } }
        catch { $failures += (Get-PoeDrillEntryRefusal $Path $name $_.Exception.GetBaseException().Message) }
    }
    if ($failures.Count) { throw ($failures -join ' ') }
    $left = @(Get-PoeDrillEntryNames $Path)
    if ($left.Count) {
        $detail = 'it was still there after deletion'
        if ($left.Count -gt 1) { $detail += " with $($left.Count - 1) other entries" }
        throw (Get-PoeDrillEntryRefusal $Path $left[0] $detail)
    }
}

# The check phase, before any change: rooms-drill is absent or a plain folder; a family name in it is a plain
# folder holding no plain subfolder; every other entry is a window file or a link (deleted later).
function Assert-PoeRoomDrillFolder([string]$Path) {
    if (-not (Test-PoeEntryPresent $Path)) { return }
    $own = [IO.File]::GetAttributes($Path)
    if (($own -band [IO.FileAttributes]::ReparsePoint) -or -not ($own -band [IO.FileAttributes]::Directory)) { throw "Refused $Path`: it is a link or a file. Remove it, then run this script again." }
    foreach ($family in @('claude','codex')) {
        $folder = Join-Path $Path $family
        if (-not (Test-PoeEntryPresent $folder)) { continue }
        $attributes = [IO.File]::GetAttributes($folder)
        if (($attributes -band [IO.FileAttributes]::ReparsePoint) -or -not ($attributes -band [IO.FileAttributes]::Directory)) {
            throw "Refused $folder`: it is a link or a file, not a capture folder. Remove it, then run this script again."
        }
        foreach ($name in @(Get-PoeDrillEntryNames $folder)) {
            $inner = Get-PoeDrillEntryAttributes $folder $name
            if ($null -eq $inner) { continue }
            if (($inner -band [IO.FileAttributes]::Directory) -and -not ($inner -band [IO.FileAttributes]::ReparsePoint)) {
                throw "Refused $folder`: it holds the subfolder $(ConvertTo-PoeEntryLabel $name), which a seat cannot create. Inspect and remove it, then run this script again."
            }
        }
    }
}

# Creates a folder with its final rules in the creating call.
function New-PoeProtectedFolder([string]$Path,$Acl) {
    if ([IO.Directory].GetMethod('CreateDirectory',[type[]]@([string],[Security.AccessControl.DirectorySecurity]))) {
        [void][IO.Directory]::CreateDirectory($Path,$Acl)
    } else { [IO.FileSystemAclExtensions]::Create([IO.DirectoryInfo]::new($Path),$Acl) }
}

# A capture folder of an enrolled seat, after it was emptied: kept if its rules are exactly the ones wanted;
# otherwise the empty folder is removed and created again with its rules in the creating call. Rules are never
# set on an existing capture folder: Set-Acl would push inheritable entries through to every file in it, and
# through a hard link the seat planted there to the file it shares a body with.
function Set-PoeRoomDrillFamilyFolder([string]$Path,[string]$SeatSid) {
    $acl = New-PoeRoomDrillFamilySecurity $SeatSid
    if (Test-PoeEntryPresent $Path) {
        if (Test-PoeRoomDrillFamilyExact (Get-PoeFolderEvidence $Path) $SeatSid) { return }
        [IO.Directory]::Delete($Path)
    }
    New-PoeProtectedFolder $Path $acl
    if (-not (Test-PoeRoomDrillFamilyEvidence (Get-PoeFolderEvidence $Path) $SeatSid)) { throw "$Path does not have the expected access rules." }
}

# Enrolment: first deletes every window file, so re-enrolling always ends a window whatever happens next;
# then creates rooms-drill with its final rules in one call, or re-applies them so they name the seats
# enrolled now (only Administrators can create anything in it); then empties every capture folder, keeps or
# re-creates the one of each enrolled seat (Set-PoeRoomDrillFamilyFolder) and removes the one of a seat no
# longer enrolled. Seats maps a family to its seat SID.
function Set-PoeRoomDrillFolder([string]$Path,[hashtable]$Seats) {
    Assert-PoeRoomDrillFolder $Path
    if (Test-PoeEntryPresent $Path) { Remove-PoeRoomDrillWindows $Path }
    $sids = @($Seats.Values | Where-Object { $_ })
    $acl=New-PoeRoomDrillSecurity $sids
    if (-not [IO.Directory]::Exists($Path)) { New-PoeProtectedFolder $Path $acl } else { Set-Acl -LiteralPath $Path -AclObject $acl }
    if (-not (Test-PoeProgramDataGuard (Get-PoeFolderEvidence $Path))) { throw "$Path does not have the expected access rules." }
    foreach ($family in @('claude','codex')) {
        $folder = Join-Path $Path $family
        if (Test-PoeEntryPresent $folder) { Clear-PoeRoomDrillFamilyFolder $folder }
        if ($Seats.ContainsKey($family) -and $Seats[$family]) { Set-PoeRoomDrillFamilyFolder $folder $Seats[$family] }
        elseif (Test-PoeEntryPresent $folder) { [IO.Directory]::Delete($folder) }
    }
    Clear-PoeRoomDrillFolder $Path
}

# Deletes every window file in rooms-drill (*.json, links removed, never followed).
function Remove-PoeRoomDrillWindows([string]$Path) {
    foreach ($entry in @([IO.Directory]::EnumerateFileSystemEntries($Path))) {
        if ([IO.Path]::GetFileName($entry) -like '*.json') { Remove-PoeSeatEntry $entry }
    }
}

# Deletes every window file (*.json, links removed, never followed) and stops, naming it, on anything else
# but the two capture folders.
function Clear-PoeRoomDrillFolder([string]$Path) {
    Remove-PoeRoomDrillWindows $Path
    $left=@(Get-PoeSeatEntryNames $Path | Where-Object { $_ -cnotin @('claude','codex') })
    if ($left.Count) { throw "Unexpected content in $Path ($($left -join ', ')). Inspect and remove it, then run this script again." }
}

# -Remove and uninstall, check phase: rooms-drill must not be a link, and may hold only window files, links
# and the two capture folders, which hold no plain subfolder.
function Assert-PoeRoomDrillRemovable([string]$Path) {
    if (-not (Test-PoeEntryPresent $Path)) { return }
    Assert-PoeRoomDrillFolder $Path
    foreach ($entry in @([IO.Directory]::EnumerateFileSystemEntries($Path))) {
        $name = [IO.Path]::GetFileName($entry)
        if ($name -cin @('claude','codex')) { continue }
        $attributes=[IO.File]::GetAttributes($entry)
        if (($attributes -band [IO.FileAttributes]::Directory) -and -not ($attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "Refused $Path`: it contains the subfolder $name." }
    }
}

# -Remove and uninstall: everything under rooms-drill goes. rooms-drill is closed to Administrators and
# SYSTEM, each capture folder is emptied (links removed, never followed) and removed, every other entry is
# removed, then rooms-drill.
function Remove-PoeRoomDrillFolder([string]$Path) {
    if (-not (Test-PoeEntryPresent $Path)) { return }
    Assert-PoeRoomDrillRemovable $Path
    Close-PoeRoomSeatDirectory $Path
    foreach ($family in @('claude','codex')) {
        $folder = Join-Path $Path $family
        if (Test-PoeEntryPresent $folder) { Clear-PoeRoomDrillFamilyFolder $folder; [IO.Directory]::Delete($folder) }
    }
    foreach ($entry in @([IO.Directory]::EnumerateFileSystemEntries($Path))) { Remove-PoeSeatEntry $entry }
    $left=@(Get-PoeSeatEntryNames $Path)
    if ($left.Count) { throw "Unexpected content left in $Path ($($left -join ', ')); it was not removed." }
    [IO.Directory]::Delete($Path)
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
    Assert-PoeDrillWindowResult $folder $path
    return $path
}

# After the window file is written: the folder and the file must pass the worker's rule, or the window is refused.
function Assert-PoeDrillWindowResult([string]$Folder,[string]$Path) {
    if (-not (Test-PoeProgramDataGuard (Get-PoeFolderEvidence $Folder)) -or -not (Test-PoeProgramDataGuard (Get-PoeEntryEvidence $Path $false))) {
        throw "The drill window $Path or its folder does not pass the worker's rule."
    }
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
