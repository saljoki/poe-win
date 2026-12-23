#Requires -RunAsAdministrator
# Enrols the Rooms seats (Revision 2, decisions 15, 18 and 20). The operator creates the seat accounts
# and signs in to each client inside its seat account. Nothing secret is written: Task Scheduler keeps
# each seat's credential. Safe to re-run. -Remove deletes the seat tasks, tickets and enrolment records
# and rooms-drill, the folder of drill windows and captures. Nothing here clears or deletes a usage hold record.
# -MoveSeatHolds moves the records of another Rooms host account to this one. Stop the Rooms host first.
[CmdletBinding(DefaultParameterSetName='Enrol')]
param(
    [Parameter(Mandatory,ParameterSetName='Enrol')][string]$RoomsHost,
    [Parameter(ParameterSetName='Enrol')][PSCredential]$Claude,
    [Parameter(ParameterSetName='Enrol')][string]$ClaudeExe,
    [Parameter(ParameterSetName='Enrol')][string]$ClaudeScript,
    [Parameter(ParameterSetName='Enrol')][ValidateLength(1,128)][string]$ClaudeModel='claude-code',
    [Parameter(ParameterSetName='Enrol')][PSCredential]$Codex,
    [Parameter(ParameterSetName='Enrol')][string]$CodexExe,
    [Parameter(ParameterSetName='Enrol')][string]$CodexScript,
    [Parameter(ParameterSetName='Enrol')][ValidateLength(1,128)][string]$CodexModel='codex-cli',
    [Parameter(ParameterSetName='Enrol')][switch]$MoveSeatHolds,
    [Parameter(Mandatory,ParameterSetName='Remove')][switch]$Remove
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'PoeWin'
$state = Join-Path $root 'state'
$data = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'PoeWin'
. (Join-Path $PSScriptRoot TaskOwnership.ps1)
. (Join-Path $PSScriptRoot BatchLogon.ps1)
. (Join-Path $PSScriptRoot RoomSeats.ps1)
$tag = [IO.File]::ReadAllText("$state\task-owner")
if ($tag -cnotmatch '\APoeWin:[0-9a-f-]{36}\z') { throw 'Invalid task ownership record.' }
$families = @('claude','codex')
$guard = [IO.File]::Open("$state\supervisor.lock",'OpenOrCreate','ReadWrite','None')
try {
    # Refuses a task of the same name that this installation does not own, and a running one.
    foreach ($family in $families) { Assert-PoeTask (Get-PoeRoomSeatTaskName $family) $tag }
    if ($Remove) {
        # Decision 25: refused before anything changes if rooms-drill is a link or holds a subfolder.
        Assert-PoeRoomDrillRemovable (Get-PoeRoomDrillFolder $root)
        foreach ($family in $families) {
            $name = Get-PoeRoomSeatTaskName $family
            if (Get-PoeOwnedTask $name $tag) { Unregister-ScheduledTask -TaskPath '\' -TaskName $name -Confirm:$false }
            Remove-PoeRoomSeatDirectory (Join-Path $root "rooms-seat-$family")
        }
        # Decision 25: rooms-drill goes with every window, capture folder and capture in it; links removed, never followed.
        Remove-PoeRoomDrillFolder (Get-PoeRoomDrillFolder $root)
        Write-Output "Rooms seat tasks, tickets, enrolment records, drill windows and drill captures removed. The 'Log on as a batch job' right this installer granted to a seat account is released. Seat accounts and their profiles were not otherwise changed. Usage hold records in $data\seat-holds were kept: they stop a paid or uncertain retry."
        return
    }
    if (-not $Claude -and -not $Codex) { throw 'Enrol at least one seat: -Claude with -ClaudeExe, or -Codex with -CodexExe.' }
    $version = [IO.File]::ReadAllText("$state\version")
    if ($version -cnotmatch '\A[A-Fa-f0-9]{64}\z') { throw 'Invalid installed version' }
    $app = Join-Path $root $version
    $image = Join-Path $app 'PoeWin.exe'
    if (-not [IO.File]::Exists($image)) { throw "Missing installed $image" }
    $admins = @((Get-LocalGroupMember -SID 'S-1-5-32-544').SID.Value)
    # Decision 20: an enabled local account of this machine that is not an administrator.
    function Get-PoeLocalSid([string]$Account,[string]$Label) {
        $sid = ([Security.Principal.NTAccount]$Account).Translate([Security.Principal.SecurityIdentifier])
        $local = Get-LocalUser -SID $sid -ErrorAction Stop
        if (-not $local.Enabled -or $sid.Value -notmatch '\AS-1-5-21-(?:[0-9]{1,10}-){3}[0-9]{1,10}\z' -or $sid.Value -in $admins) {
            throw "The $Label must be an enabled local account of this machine that is not an administrator."
        }
        return $sid
    }
    $hostSid = Get-PoeLocalSid $RoomsHost 'Rooms host'
    $plans = @()
    foreach ($family in $families) {
        $credential = if ($family -eq 'claude') { $Claude } else { $Codex }
        if (-not $credential) { continue }
        $exe = if ($family -eq 'claude') { $ClaudeExe } else { $CodexExe }
        $scriptPath = if ($family -eq 'claude') { $ClaudeScript } else { $CodexScript }
        if (-not $exe) { throw "Supply the $family executable." }
        $file = Get-Item -Force -LiteralPath $exe
        if ($file.PSProvider.Name -ne 'FileSystem' -or $file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "Use the installed $family executable." }
        $scriptFile = $null
        if ($scriptPath) {
            $scriptFile = Get-Item -Force -LiteralPath $scriptPath
            if ($scriptFile.PSProvider.Name -ne 'FileSystem' -or $scriptFile.PSIsContainer -or ($scriptFile.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "Use the installed $family entry point." }
        }
        Assert-PoeSeatExecutableName $family $file.FullName $(if ($scriptFile) { $scriptFile.FullName } else { $null })
        # A client that an ordinary account could change, in its folder or above it, is refused before any change.
        $located = @(,@('executable',$file.FullName))
        if ($scriptFile) { $located += ,@('script',$scriptFile.FullName) }
        foreach ($entry in $located) {
            $refusal = Get-PoeExecutableLocationRefusal $family $entry[0] $entry[1] (Get-PoeExecutableLocationEvidence $entry[1])
            if ($refusal) { throw $refusal }
        }
        $plans += [pscustomobject]@{Family=$family;Credential=$credential;Sid=(Get-PoeLocalSid $credential.UserName "$family seat account");
            Executable=$file.FullName;Script=$(if ($scriptFile) { $scriptFile.FullName } else { $null });
            Model=$(if ($family -eq 'claude') { $ClaudeModel } else { $CodexModel })}
    }
    $seatSids = @{}
    foreach ($plan in $plans) { $seatSids[$plan.Family] = $plan.Sid.Value }
    $operator = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    Assert-PoeRoomSeatIdentities -Root $root -HostSid $hostSid.Value -Seats $seatSids -Operators @($operator)
    # Refuses a seat account that another PoeWin task already runs as.
    $taskOwners = @{}
    foreach ($task in @(Get-ScheduledTask -TaskPath '\' -ErrorAction Stop)) {
        if ($task.Description -cne $tag -or $task.TaskName -in @('PoeRooms-Seat-Claude','PoeRooms-Seat-Codex') -or -not $task.Principal.UserId) { continue }
        $account = $task.Principal.UserId
        $taskOwners[$task.TaskName] = if ($account -match '\AS-1-[0-9-]+\z') { $account } else {
            ([Security.Principal.NTAccount]$account).Translate([Security.Principal.SecurityIdentifier]).Value }
    }
    foreach ($plan in $plans) {
        foreach ($name in $taskOwners.Keys) {
            if ($taskOwners[$name] -ieq $plan.Sid.Value) { throw "The $($plan.Family) seat account already runs the PoeWin task $name." }
        }
    }
    # Decision 18: check %ProgramData%\OpenAI before anything changes.
    $openAi = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'OpenAI'
    $createOpenAi = $false
    if (@($plans | Where-Object Family -eq 'codex').Count) {
        $evidence = Get-PoeFolderEvidence $openAi
        if ($evidence.Exists -and -not (Test-PoeProgramDataGuard $evidence)) {
            throw "$openAi exists and lets an account other than Administrators, SYSTEM or TrustedInstaller create, write, delete or change permissions in it, or is not a plain folder owned by them. Enrolment changed nothing. Correct its owner and access rules, or remove it, then run this script again."
        }
        $createOpenAi = -not $evidence.Exists
    }
    $oldHoldHost = Assert-PoeSeatHoldLocation $data $hostSid.Value $operator -Move:$MoveSeatHolds
    # Decision 25: an existing rooms-drill must be a plain folder.
    $drillFolder = Get-PoeRoomDrillFolder $root
    Assert-PoeRoomDrillFolder $drillFolder
    # Hashes are taken last before the changes so the record pins what is on disk now.
    foreach ($plan in $plans) {
        $plan | Add-Member -NotePropertyName ExecutableSha256 -NotePropertyValue (Get-FileHash -Algorithm SHA256 -LiteralPath $plan.Executable).Hash.ToLowerInvariant()
        $plan | Add-Member -NotePropertyName ScriptSha256 -NotePropertyValue $(if ($plan.Script) { (Get-FileHash -Algorithm SHA256 -LiteralPath $plan.Script).Hash.ToLowerInvariant() } else { $null })
        # Decision 24: reported, not enforced.
        Write-Host (Get-PoeSeatBuildMessage $plan.Family $plan.ExecutableSha256)
    }

    # Changes start here. Batch logon first, for every seat: it is where Windows first tests each seat's
    # password, so a wrong password leaves no folder, record or task (the finally releases unused grants).
    foreach ($plan in $plans) { Enable-PoeBatchLogon $state $plan.Sid $plan.Credential }
    if ($createOpenAi) { New-PoeProgramDataGuard $openAi }
    if ($oldHoldHost) { Move-PoeSeatHolds $image $data $oldHoldHost $hostSid.Value }
    New-PoeSeatHoldFolder $state $data $hostSid.Value
    $badHolds = [ordered]@{}
    foreach ($plan in $plans) {
        $problem = Initialize-PoeSeatHold $image $plan.Family $plan.Sid.Value $hostSid.Value
        if ($problem) { $badHolds[$plan.Family] = $problem }
    }
    $records = @()
    foreach ($plan in $plans) {
        $family = $plan.Family
        $directory = Join-Path $root "rooms-seat-$family"
        [IO.Directory]::CreateDirectory($directory) | Out-Null
        if ((Get-Item -Force -LiteralPath $directory).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Refused reparse point $directory" }
        # While the record is written, only SYSTEM and Administrators have access to the folder. Then a
        # stale ticket goes, and anything else the host may have created there stops enrolment.
        Close-PoeRoomSeatDirectory $directory
        Clear-PoeRoomSeatTickets $directory
        $recordPath = Join-Path $directory 'seat.json'
        $agentId = [guid]::NewGuid().ToString(); $providerId = [guid]::NewGuid().ToString()
        if (Test-PoeSeatRecordTrusted (Get-PoeEntryEvidence $recordPath $false)) {
            $previous = [IO.File]::ReadAllText($recordPath) | ConvertFrom-Json
            if ($previous.Family -ceq $family -and $previous.AccountSid -ceq $plan.Sid.Value -and
                $previous.AgentId -match '\A[0-9a-f-]{36}\z' -and $previous.ProviderId -match '\A[0-9a-f-]{36}\z') {
                $agentId = [string]$previous.AgentId; $providerId = [string]$previous.ProviderId
            }
        }
        $record = [ordered]@{Family=$family;AgentId=$agentId;ProviderId=$providerId;ModelId=$plan.Model;AccountSid=$plan.Sid.Value;
            HostSid=$hostSid.Value;Executable=$plan.Executable;ExecutableSha256=$plan.ExecutableSha256;Script=$plan.Script;
            ScriptSha256=$plan.ScriptSha256;Image=$image;EnrolledUtc=(Get-PoeUtcStamp)}
        # The old record, or anything else at its path, is deleted and a new file is created.
        New-PoeSeatRecordFile $recordPath (ConvertTo-Json -InputObject ([pscustomobject]$record) -Compress)
        # The record: readable by the host and the seat, writable by neither.
        $file = New-Object Security.AccessControl.FileSecurity
        $file.SetOwner([Security.Principal.SecurityIdentifier]'S-1-5-32-544')
        $file.SetAccessRuleProtection($true,$false)
        foreach ($entry in @(@('S-1-5-18','FullControl'),@('S-1-5-32-544','FullControl'),@($hostSid.Value,'Read'),@($plan.Sid.Value,'Read'))) {
            $file.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]$entry[0],$entry[1],'Allow'))
        }
        Set-Acl -LiteralPath $recordPath -AclObject $file
        # The folder: the host may read and add its ticket, which it then owns; the seat may read.
        $open = New-Object Security.AccessControl.DirectorySecurity
        $open.SetOwner([Security.Principal.SecurityIdentifier]'S-1-5-32-544')
        $open.SetAccessRuleProtection($true,$false)
        foreach ($sid in @('S-1-5-18','S-1-5-32-544')) {
            $open.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]$sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
        }
        $open.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($hostSid,'ReadAndExecute','ContainerInherit,ObjectInherit','None','Allow'))
        $open.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($hostSid,'CreateFiles','None','None','Allow'))
        $open.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]'S-1-3-0','Modify','ObjectInherit','InheritOnly','Allow'))
        $open.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($plan.Sid,'ReadAndExecute','ContainerInherit,ObjectInherit','None','Allow'))
        Set-Acl -LiteralPath $directory -AclObject $open
        $action = New-ScheduledTaskAction -Execute $image -Argument "rooms-seat $family" -WorkingDirectory ([Environment]::SystemDirectory)
        $sddl = Register-PoeRoomSeatTask (Get-PoeRoomSeatTaskName $family) $action $plan.Credential $tag $hostSid.Value
        Write-Host "$(Get-PoeRoomSeatTaskName $family) access: $sddl"
        $records += [pscustomobject]$record
    }
    # Decision 25: rooms-drill and its capture folders name the seats enrolled now (this run's, and another
    # family's earlier protected record); re-enrolling deletes every window and every capture.
    $drillSeats = @{}
    foreach ($plan in $plans) { $drillSeats[$plan.Family] = $plan.Sid.Value }
    foreach ($family in $families) {
        if ($drillSeats.ContainsKey($family)) { continue }
        $earlier = Join-Path (Join-Path $root "rooms-seat-$family") 'seat.json'
        if (Test-PoeSeatRecordTrusted (Get-PoeEntryEvidence $earlier $false)) { $drillSeats[$family] = [string]([IO.File]::ReadAllText($earlier) | ConvertFrom-Json).AccountSid }
    }
    Set-PoeRoomDrillFolder $drillFolder $drillSeats
    Get-PoeRoomSeatFragment $records
    Write-Host @"

Next steps for the operator:
 1. For each seat account, sign in to Windows as that account, run the enrolled client once
    from a terminal and complete the vendor's own sign-in. Do not copy any login file.
 2. Sign out of every seat account. A seat with any other process running refuses its turn.
 3. Add the Seats fragment above to rooms\pilot.json. Once you consent, add to each seat the time
    of your consent in UTC, for example "OperatorConsentUtc": "2026-12-04T10:00:00Z". The trailing Z
    is required; the host refuses any other form. A Codex seat also needs AcceptedRisks: read
    docs/collaboration/security.md.
 4. Restart the Rooms host. It refuses to start if a seat does not match this enrolment.
"@
    foreach ($family in $badHolds.Keys) {
        Write-Warning "The $family seat was enrolled or used before, but its usage hold record in $data\seat-holds $($badHolds[$family]). Enrolment did not create or change it, so the seat stays held. Read 'A missing or damaged record' in docs/collaboration/alpha-providers.md."
    }
} finally {
    try { Remove-PoeBatchGrants $state -UnusedOnly } finally { $guard.Dispose() }
}
