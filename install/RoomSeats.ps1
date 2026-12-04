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

# -Remove and Uninstall.ps1: the ticket, its temporary files and the enrolment record, then the folder.
# Anything else in the folder stays, and removal stops so the operator can inspect it.
function Remove-PoeRoomSeatDirectory([string]$Path) {
    if (-not [IO.Directory]::Exists($Path)) { return }
    if ((Get-Item -Force -LiteralPath $Path).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Refused reparse point $Path" }
    foreach ($entry in @([IO.Directory]::EnumerateFileSystemEntries($Path))) {
        $name=[IO.Path]::GetFileName($entry)
        if ($name -ceq 'seat.json' -or $name -ceq 'ticket.json' -or $name -cmatch '\Aticket-[0-9a-f]{32}\.tmp\z') {
            if ([IO.File]::Exists($entry)) { [IO.File]::Delete($entry) }
        }
    }
    if (@([IO.Directory]::EnumerateFileSystemEntries($Path)).Count) { throw "Unexpected content left in $Path; it was not removed." }
    [IO.Directory]::Delete($Path)
}

function Get-PoeFolderEvidence([string]$Path) {
    $none=[pscustomobject]@{Exists=$false;Plain=$false;Owner=$null;DaclPresent=$false;Aces=@()}
    $item=$null
    try { $item=Get-Item -Force -LiteralPath $Path -ErrorAction Stop } catch [Management.Automation.ItemNotFoundException] { return $none }
    if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        return [pscustomobject]@{Exists=$true;Plain=$false;Owner=$null;DaclPresent=$false;Aces=@()}
    }
    $raw=New-Object Security.AccessControl.RawSecurityDescriptor ((Get-Acl -LiteralPath $Path).GetSecurityDescriptorBinaryForm()),0
    $aces=@()
    if ($raw.DiscretionaryAcl) {
        foreach ($ace in $raw.DiscretionaryAcl) {
            if ($ace -is [Security.AccessControl.CommonAce] -and $ace.AceQualifier -in @('AccessAllowed','AccessDenied')) {
                $aces+=[pscustomobject]@{Allow=($ace.AceQualifier -eq 'AccessAllowed');Sid=$ace.SecurityIdentifier.Value;Mask=$ace.AccessMask}
            } else { $aces+=[pscustomobject]@{Allow=$true;Sid='';Mask=-1} }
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
