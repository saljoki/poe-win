# The operator drill for the Rooms live pilot (Revision 3, PR 3b-2 Part B). Run it elevated, as the
# operator who holds the Rooms client certificate, under Windows PowerShell 5.1 or PowerShell 7.
#
#   .\LivePilotDrill.ps1             checks the machine and changes nothing; calls no model
#   .\LivePilotDrill.ps1 -Consent    runs one room with the fixed brief and writes evidence
#
# Everything it needs comes from the installation, rooms\pilot.json and the seat enrolment records. The
# only thing the caller chooses is where the evidence goes (-EvidenceRoot; default
# %LOCALAPPDATA%\PoeRooms\evidence). -StandIn is for CI on a GitHub-hosted runner only (decision 29).
# Exit codes: 0 pass, 1 fail, 2 the drill could not run. docs/collaboration/release.md is the operator's guide.
# The rules that decide and format are in LivePilotDrill.Rules.ps1 beside this file.
[CmdletBinding()]
param([switch]$Consent,[string]$EvidenceRoot,[switch]$StandIn)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
. (Join-Path (Join-Path $repo 'install') 'RoomSeats.ps1')
. (Join-Path $PSScriptRoot 'LivePilotDrill.Rules.ps1')

function Stop-DrillEarly([string]$Line) { Write-Host $Line; exit 2 }

$windows = [Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT
$elevated = $false
if ($windows) { $elevated = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) }
$refusal = Get-DrillStartRefusal $windows $elevated ([bool]$StandIn) $env:GITHUB_ACTIONS $env:RUNNER_ENVIRONMENT
if ($refusal) { Stop-DrillEarly $refusal }
if ($EvidenceRoot -and $EvidenceRoot -notmatch '\A[A-Za-z]:\\') { Stop-DrillEarly '-EvidenceRoot must be an absolute local path such as D:\PoeEvidence.' }
if ($StandIn) { Write-Host (Get-DrillStandInNotice) }

# Certificate pinning, the HTTP client, the process list and reads that never follow a link. A compiled
# helper, because Windows PowerShell 5.1 cannot run a script block as a TLS callback on a pool thread.
$helper = @'
// HttpWebRequest is marked obsolete in .NET 6 and later but is the one client both editions share.
#pragma warning disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PoeLiveDrill
{
    public sealed class ApiResponse { public int Status; public string Body; }
    public sealed class ProcessEntry { public int Id; public int Session; public string Name; public string Sid; public string Path; }

    public static class Native
    {
        public static string Sha256Hex(byte[] data)
        {
            using (SHA256 sha = SHA256.Create())
            {
                StringBuilder text = new StringBuilder(64);
                foreach (byte b in sha.ComputeHash(data)) text.Append(b.ToString("x2"));
                return text.ToString();
            }
        }

        // One request to the Rooms API: no proxy, the operator's client certificate, and the server
        // accepted only if the SHA-256 of its certificate equals the pin in pilot.json.
        public static ApiResponse Send(string method, string url, string body, string serverPin, X509Certificate client, string origin, int timeoutMs)
        {
            if (Environment.Version.Major == 4) ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(url);
            request.Method = method;
            request.Proxy = null;
            request.KeepAlive = false;
            request.AllowAutoRedirect = false;
            request.Timeout = timeoutMs;
            request.ReadWriteTimeout = timeoutMs;
            request.Accept = "application/json";
            request.ClientCertificates.Add(client);
            string pin = serverPin.ToLowerInvariant();
            request.ServerCertificateValidationCallback = delegate (object sender, X509Certificate certificate, X509Chain chain, SslPolicyErrors errors)
            {
                return certificate != null && Sha256Hex(certificate.GetRawCertData()) == pin;
            };
            request.Headers["Origin"] = origin;
            request.Headers["X-Poe-Operator"] = "1";
            // PowerShell passes $null to a string parameter as "", so an empty body means none.
            if (!string.IsNullOrEmpty(body))
            {
                byte[] bytes = new UTF8Encoding(false).GetBytes(body);
                request.ContentType = "application/json";
                request.ContentLength = bytes.Length;
                using (Stream stream = request.GetRequestStream()) stream.Write(bytes, 0, bytes.Length);
            }
            HttpWebResponse response;
            try { response = (HttpWebResponse)request.GetResponse(); }
            catch (WebException e)
            {
                response = e.Response as HttpWebResponse;
                if (response == null) throw;
            }
            using (response)
            using (StreamReader reader = new StreamReader(response.GetResponseStream(), new UTF8Encoding(false)))
            {
                ApiResponse result = new ApiResponse();
                result.Status = (int)response.StatusCode;
                result.Body = reader.ReadToEnd();
                return result;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct WTS_PROCESS_INFO { public int SessionId; public int ProcessId; public IntPtr ProcessName; public IntPtr UserSid; }
        [DllImport("wtsapi32.dll", SetLastError = true)]
        static extern bool WTSEnumerateProcessesW(IntPtr server, int reserved, int version, out IntPtr info, out int count);
        [DllImport("wtsapi32.dll")] static extern void WTSFreeMemory(IntPtr memory);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool ConvertSidToStringSidW(IntPtr sid, out IntPtr text);
        [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr memory);
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(int access, bool inherit, int id);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool QueryFullProcessImageNameW(IntPtr process, int flags, StringBuilder name, ref int size);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);

        static string SidText(IntPtr sid)
        {
            if (sid == IntPtr.Zero) return null;
            IntPtr text;
            if (!ConvertSidToStringSidW(sid, out text)) return null;
            try { return Marshal.PtrToStringUni(text); } finally { LocalFree(text); }
        }

        static string ImagePath(int id)
        {
            IntPtr process = OpenProcess(0x1000, false, id);
            if (process == IntPtr.Zero) return null;
            try
            {
                StringBuilder name = new StringBuilder(1024);
                int size = name.Capacity;
                return QueryFullProcessImageNameW(process, 0, name, ref size) ? name.ToString(0, size) : null;
            }
            finally { CloseHandle(process); }
        }

        // Every process with its owner, from the Terminal Services list, as the seat worker reads it.
        public static ProcessEntry[] Processes()
        {
            IntPtr info; int count;
            if (!WTSEnumerateProcessesW(IntPtr.Zero, 0, 1, out info, out count))
                throw new InvalidOperationException("The process list could not be read (error " + Marshal.GetLastWin32Error() + ").");
            try
            {
                List<ProcessEntry> list = new List<ProcessEntry>();
                int size = Marshal.SizeOf(typeof(WTS_PROCESS_INFO));
                for (int i = 0; i < count; i++)
                {
                    WTS_PROCESS_INFO item = (WTS_PROCESS_INFO)Marshal.PtrToStructure(new IntPtr(info.ToInt64() + (long)i * size), typeof(WTS_PROCESS_INFO));
                    ProcessEntry entry = new ProcessEntry();
                    entry.Id = item.ProcessId;
                    entry.Session = item.SessionId;
                    entry.Name = item.ProcessName == IntPtr.Zero ? null : Marshal.PtrToStringUni(item.ProcessName);
                    entry.Sid = SidText(item.UserSid);
                    entry.Path = ImagePath(item.ProcessId);
                    list.Add(entry);
                }
                return list.ToArray();
            }
            finally { WTSFreeMemory(info); }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct FILE_INFO
        {
            public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh, Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetFileInformationByHandle(SafeFileHandle file, out FILE_INFO info);

        // Reads a capture the seat wrote without following a link: the handle is opened on the entry
        // itself and refused if it is a link, a folder, a hard-linked file or larger than maxBytes.
        public static byte[] ReadNoFollow(string path, int maxBytes)
        {
            using (SafeFileHandle handle = CreateFileW(path, 0x80000000, 0x1 | 0x4, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero))
            {
                if (handle.IsInvalid) throw new IOException("cannot open it (error " + Marshal.GetLastWin32Error() + ")");
                FILE_INFO info;
                if (!GetFileInformationByHandle(handle, out info)) throw new IOException("cannot inspect it");
                if ((info.Attributes & (0x400 | 0x10)) != 0) throw new IOException("it is a link or a folder");
                if (info.Links != 1) throw new IOException("it has more than one name (a hard link)");
                if (info.SizeHigh != 0 || info.SizeLow > (uint)maxBytes) throw new IOException("it is larger than " + maxBytes + " bytes");
                byte[] data = new byte[info.SizeLow];
                using (FileStream stream = new FileStream(handle, FileAccess.Read))
                {
                    int read = 0;
                    while (read < data.Length)
                    {
                        int n = stream.Read(data, read, data.Length - read);
                        if (n <= 0) break;
                        read += n;
                    }
                    if (read != data.Length || stream.ReadByte() != -1) throw new IOException("it changed while it was read");
                }
                return data;
            }
        }
    }
}
'@
if (-not ('PoeLiveDrill.Native' -as [type])) { Add-Type -TypeDefinition $helper -Language CSharp -IgnoreWarnings }

# --- The installation and its configuration ----------------------------------------------------------
$families = @('claude','codex')
$root = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'PoeWin'
$state = Join-Path $root 'state'
if (-not [IO.Directory]::Exists($state)) { Stop-DrillEarly "No PoeWin installation at $root. Install it first (docs/collaboration/release.md)." }
$version = $null
try { $version = [IO.File]::ReadAllText((Join-Path $state 'version')) } catch { }
$image = $null
if ($version -is [string] -and $version -cmatch '\A[0-9A-Fa-f]{64}\z') { $image = Join-Path (Join-Path $root $version) 'PoeWin.exe' }
$tag = $null
try { $tag = [IO.File]::ReadAllText((Join-Path $state 'task-owner')) } catch { }
$pilotPath = Join-Path (Join-Path $root 'rooms') 'pilot.json'
$pilot = $null
try { $pilot = [IO.File]::ReadAllText($pilotPath) | ConvertFrom-Json } catch { Stop-DrillEarly "Could not read $pilotPath ($($_.Exception.Message)). Write it as release.md, step 7 describes." }
$serverPin = [string](Get-DrillMember $pilot 'ServerCertificate')
$clientPin = [string](Get-DrillMember $pilot 'OperatorCertificate')
$port = Get-DrillMember $pilot 'Port'
if ($serverPin -notmatch '\A[0-9A-Fa-f]{64}\z' -or $clientPin -notmatch '\A[0-9A-Fa-f]{64}\z' -or -not ($port -is [int] -or $port -is [long]) -or $port -lt 1024 -or $port -gt 65535) {
    Stop-DrillEarly "$pilotPath lacks a valid Port, ServerCertificate or OperatorCertificate."
}
$candidates = @(foreach ($certificate in @(Get-ChildItem -LiteralPath 'Cert:\CurrentUser\My')) {
    [pscustomobject]@{Sha256=[PoeLiveDrill.Native]::Sha256Hex($certificate.RawData);HasPrivateKey=$certificate.HasPrivateKey;Certificate=$certificate}
})
$operator = Select-DrillCertificate $candidates $clientPin
if (-not $operator) { Stop-DrillEarly "The operator certificate (SHA-256 $(Get-DrillShortHash $clientPin)) with its private key is not in this account's CurrentUser\My store; run the drill as the operator who holds it." }
$script:clientCertificate = $operator.Certificate
$script:serverPin = $serverPin
$script:origin = "https://127.0.0.1:$port"

function Invoke-DrillApi([string]$Method,[string]$Path,$Body,[int[]]$Expected=@(200),[switch]$Raw) {
    $json = $null
    if ($null -ne $Body) { $json = ConvertTo-Json -InputObject ([ordered]@{schemaVersion=1;data=$Body}) -Depth 10 -Compress }
    $response = [PoeLiveDrill.Native]::Send($Method,"$script:origin/api/v1/collaboration$Path",$json,$script:serverPin,$script:clientCertificate,$script:origin,20000)
    if ($Raw) { return $response }
    if ($Expected -notcontains $response.Status) {
        $text = ConvertTo-DrillPrintable $response.Body
        if ($text.Length -gt 300) { $text = $text.Substring(0,300) }
        throw "$Method $Path returned HTTP $($response.Status): $text"
    }
    return (Get-DrillMember ($response.Body | ConvertFrom-Json) 'data')
}

function Get-DrillInventory([string]$Path,[string]$IdMember) {
    $after = $null
    $all = @()
    for ($page = 0; $page -lt 100; $page++) {
        $query = '?limit=100'
        if ($after) { $query += "&afterId=$after" }
        $items = @(Get-DrillMember (Invoke-DrillApi 'GET' ($Path + $query) $null) 'items')
        $all += $items
        if ($items.Count -lt 100) { break }
        $after = [string](Get-DrillMember $items[-1] $IdMember)
    }
    return $all
}

function Get-DrillEvents([string]$RoomId) {
    $after = [long]0
    $all = @()
    for ($page = 0; $page -lt 200; $page++) {
        $data = Invoke-DrillApi 'GET' "/rooms/$RoomId/events?after=$after&limit=100" $null
        $all += @(Get-DrillMember $data 'items')
        $next = [long](Get-DrillMember $data 'nextCursor')
        if ($next -le $after) { break }
        $after = $next
    }
    return $all
}

function Get-DrillProfilePath([string]$Sid) {
    if (-not $Sid) { return $null }
    $key = "HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\$Sid"
    if (-not (Test-Path -LiteralPath $key)) { return $null }
    $path = Get-DrillMember (Get-ItemProperty -LiteralPath $key) 'ProfileImagePath'
    if ($path) { $path = [Environment]::ExpandEnvironmentVariables([string]$path) }
    if ($path -and [IO.Directory]::Exists($path)) { return $path }
    return $null
}

function Get-DrillPathState([string]$Path) {
    try { [void][IO.File]::GetAttributes($Path); return 'Present' }
    catch [IO.FileNotFoundException],[IO.DirectoryNotFoundException] { return 'Absent' }
    catch { return 'Unreadable' }
}

function Get-DrillKeyState([Microsoft.Win32.RegistryHive]$Hive,[Microsoft.Win32.RegistryView]$View,[string]$SubKey) {
    try {
        $base = [Microsoft.Win32.RegistryKey]::OpenBaseKey($Hive,$View)
        try {
            $key = $base.OpenSubKey($SubKey)
            if ($key) { $key.Close(); return 'Present' }
            return 'Absent'
        } finally { $base.Close() }
    } catch { return 'Unreadable' }
}

# Decisions 6a and 18: the managed sources an administrator can read now. The seat's own hive is loaded
# only while something runs as the seat; the worker reads it on every turn.
function Get-DrillPolicyProbes([string]$Family,[string]$SeatSid) {
    $probes = @()
    if ($Family -ceq 'claude') {
        foreach ($programFiles in @(@([Environment]::GetFolderPath('ProgramFiles'),'C:\Program Files') | Sort-Object -Unique)) {
            $folder = Join-Path $programFiles 'ClaudeCode'
            $folderState = Get-DrillPathState $folder
            if ($folderState -ceq 'Present') {
                $attributes = [IO.File]::GetAttributes($folder)
                if (($attributes -band [IO.FileAttributes]::ReparsePoint) -or -not ($attributes -band [IO.FileAttributes]::Directory)) {
                    $probes += [pscustomobject]@{Source="$folder (a link or a file)";State='Present'}; continue
                }
            }
            foreach ($name in @('managed-settings.json','managed-settings.d','managed-mcp.json')) {
                $path = Join-Path $folder $name
                $probes += [pscustomobject]@{Source=$path;State=$(if ($folderState -ceq 'Absent') { 'Absent' } else { Get-DrillPathState $path })}
            }
        }
        foreach ($view in @('Registry64','Registry32')) {
            $probes += [pscustomobject]@{Source="HKLM\SOFTWARE\Policies\ClaudeCode ($view)";State=(Get-DrillKeyState 'LocalMachine' $view 'SOFTWARE\Policies\ClaudeCode')}
        }
        $hive = Get-DrillKeyState 'Users' 'Default' $SeatSid
        $userState = if ($hive -ceq 'Absent') { 'NotLoaded' } elseif ($hive -ceq 'Present') { Get-DrillKeyState 'Users' 'Default' "$SeatSid\SOFTWARE\Policies\ClaudeCode" } else { 'Unreadable' }
        $probes += [pscustomobject]@{Source='the seat''s own HKCU\SOFTWARE\Policies\ClaudeCode';State=$userState}
    } else {
        foreach ($programData in @(@([Environment]::GetFolderPath('CommonApplicationData'),'C:\ProgramData') | Sort-Object -Unique)) {
            $path = Join-Path (Join-Path $programData 'OpenAI') 'Codex'
            $probes += [pscustomobject]@{Source=$path;State=(Get-DrillPathState $path)}
        }
        foreach ($view in @('Registry64','Registry32')) {
            $probes += [pscustomobject]@{Source="HKLM\SOFTWARE\Policies\OpenAI\Codex ($view)";State=(Get-DrillKeyState 'LocalMachine' $view 'SOFTWARE\Policies\OpenAI\Codex')}
        }
    }
    return $probes
}

function Get-DrillCodexEnvState([string]$ProfilePath) {
    if (-not $ProfilePath) { return 'Unreadable' }
    $codexHome = Join-Path $ProfilePath '.codex'
    try { $attributes = [IO.File]::GetAttributes($codexHome) }
    catch [IO.FileNotFoundException],[IO.DirectoryNotFoundException] { return 'Absent' }
    catch { return 'Unreadable' }
    if (($attributes -band [IO.FileAttributes]::ReparsePoint) -or -not ($attributes -band [IO.FileAttributes]::Directory)) { return 'NotFolder' }
    return (Get-DrillPathState (Join-Path $codexHome '.env'))
}

# The capture folder, %LOCALAPPDATA%\PoeRooms\drill in the seat profile, checked from the profile down.
function Get-DrillCaptureFolder([string]$ProfilePath) {
    $path = Join-Path $ProfilePath 'AppData\Local\PoeRooms\drill'
    $current = $ProfilePath
    foreach ($part in @('AppData','Local','PoeRooms','drill')) {
        $current = Join-Path $current $part
        try { $attributes = [IO.File]::GetAttributes($current) }
        catch [IO.FileNotFoundException],[IO.DirectoryNotFoundException] { return [pscustomobject]@{Path=$path;Link=$false;Exists=$false;Count=0} }
        if (($attributes -band [IO.FileAttributes]::ReparsePoint) -or -not ($attributes -band [IO.FileAttributes]::Directory)) {
            return [pscustomobject]@{Path=$path;Link=$true;Exists=$false;Count=0}
        }
    }
    return [pscustomobject]@{Path=$path;Link=$false;Exists=$true;Count=@([IO.Directory]::GetFileSystemEntries($path)).Count}
}

function Get-DrillTaskInfo([string]$Family) {
    $name = Get-PoeRoomSeatTaskName $Family
    $task = Get-ScheduledTask -TaskPath '\' -TaskName $name -ErrorAction SilentlyContinue
    if (-not $task) { return $null }
    $service = New-Object -ComObject Schedule.Service
    $service.Connect()
    $sddl = $service.GetFolder('\').GetTask($name).GetSecurityDescriptor(4)
    $user = [string]$task.Principal.UserId
    $sid = $null
    try { $sid = if ($user -match '\AS-1-[0-9-]+\z') { $user } else { ([Security.Principal.NTAccount]$user).Translate([Security.Principal.SecurityIdentifier]).Value } } catch { }
    $actions = @($task.Actions)
    return [pscustomobject]@{Execute=$(if ($actions.Count) { $actions[0].Execute } else { $null });Arguments=$(if ($actions.Count) { $actions[0].Arguments } else { $null })
        UserSid=$sid;Sddl=$sddl;Description=$task.Description;Actions=$actions.Count}
}

# --- Checks -------------------------------------------------------------------------------------------
Write-Host "Live pilot drill, $(if ($Consent) { 'consent run' } else { 'check only: nothing is changed and no model is called' }). PowerShell $($PSVersionTable.PSVersion) $($PSVersionTable.PSEdition)."
$checks = New-Object Collections.Generic.List[object]
$checks.Add((Test-DrillInstallCheck $version ([bool]($image -and [IO.File]::Exists($image))) $image))
$enrolled = @($families | Where-Object { [IO.Directory]::Exists((Join-Path $root "rooms-seat-$_")) })
$checks.Add((Test-DrillSeatsEnrolledCheck $enrolled))
$processes = @([PoeLiveDrill.Native]::Processes())
$records = @{}
$seats = @()
foreach ($family in $families) {
    if ($family -cnotin $enrolled) { $checks.Add((New-DrillCheck "seat.$family" 'SKIP' "No $family seat is enrolled.")); continue }
    $folder = Join-Path $root "rooms-seat-$family"
    $recordPath = Join-Path $folder 'seat.json'
    $evidence = Get-PoeEntryEvidence $recordPath $false
    $record = $null; $readError = $null
    try {
        if (-not $evidence.Exists) { throw "$recordPath is missing" }
        if (-not $evidence.Plain) { throw "$recordPath is a link or a folder" }
        $bytes = [IO.File]::ReadAllBytes($recordPath)
        if ($bytes.Length -gt 4096) { throw "$recordPath is larger than 4096 bytes" }
        $record = (New-Object Text.UTF8Encoding $false,$true).GetString($bytes) | ConvertFrom-Json
    } catch { $readError = $_.Exception.Message }
    $recordCheck = Test-DrillRecordCheck $family $record $evidence $image $readError
    $checks.Add($recordCheck)
    if ($recordCheck.Result -cne 'PASS') {
        foreach ($name in @('task','hash','build','exe-protected','profile','idle','folder','exe-folder','captures')) { $checks.Add((New-DrillCheck "seat.$family.$name" 'SKIP' 'Not checked: it needs a valid enrolment record.')) }
        $checks.Add((New-DrillCheck "policy.$family" 'SKIP' 'Not checked: it needs a valid enrolment record.'))
        continue
    }
    $records[$family] = $record
    $checks.Add((Test-DrillTaskCheck $family (Get-DrillTaskInfo $family) $record $image $tag))
    $exeHash = $null; $scriptHash = $null; $hashError = $null
    try {
        $exeHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $record.Executable).Hash.ToLowerInvariant()
        if (Get-DrillMember $record 'Script') { $scriptHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $record.Script).Hash.ToLowerInvariant() }
    } catch { $hashError = $_.Exception.Message }
    $checks.Add((Test-DrillHashCheck $family $record $exeHash $scriptHash $hashError))
    $hasScript = [bool](Get-DrillMember $record 'Script')
    $checks.Add((Test-DrillBuildCheck $family $exeHash $hasScript $script:PoePinnedBuilds ([bool]$StandIn)))
    $scriptEvidence = if ($hasScript) { Get-PoeEntryEvidence $record.Script $false } else { $null }
    $checks.Add((Test-DrillExecutableProtectedCheck $family (Get-PoeEntryEvidence $record.Executable $false) $scriptEvidence))
    $profilePath = Get-DrillProfilePath $record.AccountSid
    $checks.Add((Test-DrillProfileCheck $family $profilePath))
    $checks.Add((Test-DrillIdleCheck $family @($processes | Where-Object { $_.Sid -and $_.Sid -ieq $record.AccountSid })))
    $checks.Add((Test-DrillSeatFolderCheck $family @(Get-PoeSeatEntryNames $folder) $folder))
    $exeFolder = Split-Path -Parent ([string]$record.Executable)
    $locationEvidence = @{}
    foreach ($path in @(@($exeFolder) + @(Get-PoeAncestorPaths $exeFolder))) { try { $locationEvidence[$path] = Get-PoeEntryEvidence $path $true } catch { } }
    $checks.Add((Test-DrillExecutableFolderCheck $family $exeFolder $locationEvidence))
    if ($hasScript) {
        $scriptFolder = Split-Path -Parent ([string]$record.Script)
        $scriptEvidence2 = @{}
        foreach ($path in @(@($scriptFolder) + @(Get-PoeAncestorPaths $scriptFolder))) { try { $scriptEvidence2[$path] = Get-PoeEntryEvidence $path $true } catch { } }
        $checks.Add((Test-DrillExecutableFolderCheck "$family.script" $scriptFolder $scriptEvidence2))
    }
    if ($profilePath) { $checks.Add((Test-DrillCaptureFolderCheck $family (Get-DrillCaptureFolder $profilePath))) }
    else { $checks.Add((New-DrillCheck "seat.$family.captures" 'SKIP' 'Not checked: the seat has no profile.')) }
    $checks.Add((Test-DrillPolicyCheck $family (Get-DrillPolicyProbes $family $record.AccountSid)))
    $seats += [pscustomobject]@{Family=$family;AccountSid=[string]$record.AccountSid;AgentId=[string]$record.AgentId;Executable=[string]$record.Executable
        ExecutableSha256=$exeHash;RecognisedBuild=$(if ($hasScript) { $null } else { Get-DrillRecognisedBuild $family $exeHash $script:PoePinnedBuilds });Profile=$profilePath;Folder=$folder}
}
$drillFolder = Get-PoeRoomDrillFolder $root
$drillNames = @()
if ([IO.Directory]::Exists($drillFolder)) { try { $drillNames = @(Get-PoeSeatEntryNames $drillFolder) } catch { $drillNames = @('(unreadable)') } }
$checks.Add((Test-DrillWindowFolderCheck (Get-PoeFolderEvidence $drillFolder) $drillNames $drillFolder))
if ($records.ContainsKey('codex')) {
    $openAi = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'OpenAI'
    $checks.Add((Test-DrillOpenAiCheck (Get-PoeFolderEvidence $openAi) $openAi))
    $codexProfile = Get-DrillProfilePath $records['codex'].AccountSid
    $envPath = if ($codexProfile) { Join-Path (Join-Path $codexProfile '.codex') '.env' } else { '(no profile)\.codex\.env' }
    $checks.Add((Test-DrillCodexEnvCheck (Get-DrillCodexEnvState $codexProfile) $envPath))
} else {
    $checks.Add((New-DrillCheck 'codex.programdata' 'SKIP' 'No codex seat is enrolled.'))
    $checks.Add((New-DrillCheck 'codex.env' 'SKIP' 'No codex seat is enrolled.'))
}
if ($records.Count) {
    $poe = @(foreach ($process in @($processes | Where-Object { $_.Name -ieq 'PoeWin.exe' })) {
        $cim = Get-CimInstance Win32_Process -Filter "ProcessId=$($process.Id)" -ErrorAction SilentlyContinue
        $commandLine = ''; if ($cim -and $cim.CommandLine) { $commandLine = [string]$cim.CommandLine }
        $path = $process.Path; if (-not $path -and $cim) { $path = $cim.ExecutablePath }
        [pscustomobject]@{Id=$process.Id;Path=$path;CommandLine=$commandLine;Sid=$process.Sid}
    })
    $checks.Add((Test-DrillHostCheck $poe @($records.Values | ForEach-Object { $_.HostSid }) $image))
    foreach ($check in @(Test-DrillPilotChecks $pilot $records ([DateTime]::UtcNow))) { $checks.Add($check) }
} else {
    $checks.Add((New-DrillCheck 'host.process' 'SKIP' 'Not checked: no valid enrolment record.'))
    $checks.Add((New-DrillCheck 'pilot.seats' 'SKIP' 'Not checked: no valid enrolment record.'))
}
$agents = @(); $rooms = @(); $apiError = $null
try {
    $agents = @(Get-DrillInventory '/agents' 'agentId')
    $rooms = @(Get-DrillInventory '/rooms' 'roomId')
} catch { $apiError = $_.Exception.GetBaseException().Message }
foreach ($check in @(Test-DrillApiChecks $agents $rooms $apiError $records)) { $checks.Add($check) }
foreach ($check in $checks) { Write-Host (Format-DrillCheckLine $check) }
$failed = @($checks | Where-Object { $_.Result -ceq 'FAIL' }).Count
Write-Host "$($checks.Count) checks: $(@($checks | Where-Object { $_.Result -ceq 'PASS' }).Count) passed, $failed failed, $(@($checks | Where-Object { $_.Result -ceq 'SKIP' }).Count) skipped."
if (-not $Consent) { if (Test-DrillChecksPassed $checks) { exit 0 }; exit 1 }
if (-not (Test-DrillChecksPassed $checks)) { Write-Host 'The consent run needs every check to pass. Nothing was started and nothing was written.'; exit 2 }

# --- Consent run --------------------------------------------------------------------------------------
$timing = Get-DrillTiming
$order = @($seats | Sort-Object { [array]::IndexOf($families,$_.Family) })
$participantsFor = @{}
foreach ($seat in $order) { $participantsFor[$seat.Family] = $seat }
$synthetic = $null
if ($order.Count -eq 1) {
    $synthetic = @($agents | Where-Object { (Get-DrillMember $_ 'executionProfile') -ceq 'fixture.synthetic' -and (Get-DrillMember $_ 'enabled') -eq $true }) | Select-Object -First 1
    if (-not $synthetic) { Write-Host 'With one seat the host must offer its synthetic participant, and it does not. Nothing was started.'; exit 2 }
}
$started = [DateTime]::UtcNow
$evidenceBase = if ($EvidenceRoot) { $EvidenceRoot } else { Join-Path (Join-Path $env:LOCALAPPDATA 'PoeRooms') 'evidence' }
$evidence = Join-Path $evidenceBase ('drill-' + $started.ToString('yyyyMMddTHHmmssZ',[Globalization.CultureInfo]::InvariantCulture))
if ([IO.Directory]::Exists($evidence) -or [IO.File]::Exists($evidence)) { Stop-DrillEarly "$evidence already exists. Wait a second and run the drill again." }
[void][IO.Directory]::CreateDirectory($evidence)
$os = Get-CimInstance Win32_OperatingSystem
$current = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
$run = [pscustomobject]@{StandIn=[bool]$StandIn;StartedUtc=(Format-DrillUtc $started);EndedUtc=$null
    Os="$($os.Caption) $($os.Version).$(Get-DrillMember $current 'UBR') ($(Get-DrillMember $current 'DisplayVersion'))";PowerShell="$($PSVersionTable.PSVersion) $($PSVersionTable.PSEdition)"
    InstalledVersion=$version;Seats=@($order | Select-Object Family,AccountSid,AgentId,Executable,ExecutableSha256,RecognisedBuild);Rooms=(New-Object Collections.Generic.List[object])
    Captures=(New-Object Collections.Generic.List[object]);Cleanup=(New-Object Collections.Generic.List[string]);WindowsLeftOpen=(New-Object Collections.Generic.List[string])
    Error=$null;ErrorStep=$null
    ProfilesBefore=@{};ProfilesAfter=@{};Evidence=$evidence}
$capturesBefore = @{}
$openedWindows = New-Object Collections.Generic.List[string]
$step = 'starting'
$finished = $false

# Names, sizes and times of the files in a seat profile. Reparse points are not entered; at most 20,000
# entries are listed and the summary says when that bound was hit.
function Get-DrillProfileSnapshot([string]$ProfilePath) {
    $files = @{}
    $unreadable = New-Object Collections.Generic.List[string]
    $truncated = $false
    $prefix = $ProfilePath.TrimEnd('\').Length + 1
    $stack = New-Object Collections.Stack
    $stack.Push((New-Object IO.DirectoryInfo $ProfilePath))
    $seen = 0
    while ($stack.Count -and -not $truncated) {
        $directory = $stack.Pop()
        try { $entries = $directory.GetFileSystemInfos() }
        catch { if ($directory.FullName.Length -ge $prefix) { $unreadable.Add($directory.FullName.Substring($prefix)) }; continue }
        foreach ($entry in $entries) {
            $seen++
            if ($seen -gt 20000) { $truncated = $true; break }
            if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { continue }
            if ($entry -is [IO.DirectoryInfo]) { $stack.Push($entry); continue }
            $files[$entry.FullName.Substring($prefix)] = "$($entry.Length)|$($entry.LastWriteTimeUtc.Ticks)"
        }
    }
    return [pscustomobject]@{Files=$files;Unreadable=$unreadable.ToArray();Truncated=$truncated}
}

function Get-DrillCaptureNames([string]$ProfilePath) {
    $folder = Get-DrillCaptureFolder $ProfilePath
    if (-not $folder.Exists) { return @() }
    return @([IO.Directory]::GetFileSystemEntries($folder.Path) | ForEach-Object { [IO.Path]::GetFileName($_) })
}

function Stop-DrillRoom($Room) {
    for ($attempt = 0; $attempt -lt 3; $attempt++) {
        $now = Invoke-DrillApi 'GET' "/rooms/$($Room.RoomId)" $null
        if ((Get-DrillMember $now 'state') -cnotin @('running','waitingApproval')) { $Room.FinalState = [string]$now.state; return }
        $response = Invoke-DrillApi 'POST' "/rooms/$($Room.RoomId)/cancel" ([ordered]@{expectedVersion=$now.version;idempotencyKey=[guid]::NewGuid().ToString()}) -Raw
        if ($response.Status -eq 200) { $Room.CancelledByDrill = $true; $Room.FinalState = 'cancelled'; Write-Host "Room $($Room.Number) was still running at the drill's time bound and was cancelled."; return }
    }
    throw "room $($Room.Number) ($($Room.RoomId)) could not be cancelled"
}

function Wait-DrillRoom($Room,[DateTime]$Bound) {
    $failures = 0
    $since = [DateTime]::UtcNow
    $note = $since
    while ($true) {
        try { $now = Invoke-DrillApi 'GET' "/rooms/$($Room.RoomId)" $null; $failures = 0 }
        catch { $failures++; if ($failures -ge 5) { throw }; Start-Sleep -Seconds 3; continue }
        $state = [string](Get-DrillMember $now 'state')
        if ($state -cnotin @('running','waitingApproval')) { $Room.FinalState = $state; return }
        if ([DateTime]::UtcNow -ge $Bound) { Stop-DrillRoom $Room; return }
        if (([DateTime]::UtcNow - $note).TotalSeconds -ge 30) { $note = [DateTime]::UtcNow; Write-Host "Room $($Room.Number) is running ($([int]($note - $since).TotalSeconds) s)." }
        Start-Sleep -Seconds 2
    }
}

function Invoke-DrillRoom([int]$Number,$Participants,[DateTime]$Deadline) {
    $role = Get-DrillRole ([bool]$StandIn)
    $list = @(foreach ($participant in $Participants) { [ordered]@{agentId=[string]$participant.AgentId;role=$role} })
    $created = Invoke-DrillApi 'POST' '/rooms' ([ordered]@{idempotencyKey=[guid]::NewGuid().ToString();projectId=$null;title="Poe live pilot drill, room $Number"
        mode='roundtable';participants=$list;limits=(Get-DrillLimits);classification='nonSensitive'}) @(201)
    $room = [pscustomobject]@{Number=$Number;RoomId=[string]$created.roomId;FirstFamily=[string]$Participants[0].Family;FinalState='draft';Reason=$null;CancelledByDrill=$false;Turns=@()}
    $run.Rooms.Add($room)
    $posted = Invoke-DrillApi 'POST' "/rooms/$($room.RoomId)/messages" ([ordered]@{expectedVersion=$created.version;idempotencyKey=[guid]::NewGuid().ToString()
        recipientIds=@();kind='question';replyTo=$null;content=(Get-DrillBrief)})
    [void](Invoke-DrillApi 'POST' "/rooms/$($room.RoomId)/start" ([ordered]@{expectedVersion=$posted.version;idempotencyKey=[guid]::NewGuid().ToString()}))
    $room.FinalState = 'running'
    $limits = Get-DrillLimits
    $bound = [DateTime]::UtcNow.AddSeconds($limits.roomTimeoutSeconds + $timing.RoomGraceSeconds)
    if ($bound -gt $Deadline) { $bound = $Deadline }
    Write-Host "Room $Number started ($($room.RoomId)), $($Participants[0].Family) first. Waiting until $(Format-DrillUtc $bound) at the latest."
    Wait-DrillRoom $room $bound
    Write-Host "Room $Number ended $($room.FinalState)."
    return $room
}

# Turns, their claim and settlement times and the room's last reason, from the room's own events.
function Read-DrillRoomOutcome($Room,[hashtable]$Families) {
    $claims = @{}
    $turns = @()
    foreach ($item in @(Get-DrillEvents $Room.RoomId)) {
        $kind = [string](Get-DrillMember $item 'kind')
        $turn = Get-DrillMember $item 'turn'
        if ($kind -ceq 'turnClaimed') { $claims[[string](Get-DrillMember $turn 'turnId')] = ConvertTo-DrillInstant (Get-DrillMember $item 'createdUtc') }
        elseif ($kind -ceq 'turnCompleted') {
            $agent = ([string](Get-DrillMember $turn 'agentId')).ToLowerInvariant()
            $usage = Get-DrillMember $turn 'usage'
            $id = [string](Get-DrillMember $turn 'turnId')
            $turns += [pscustomobject]@{Number=0;Room=$Room.Number;Family=$(if ($Families.ContainsKey($agent)) { $Families[$agent] } else { 'synthetic' })
                Round=(Get-DrillMember $turn 'round');Status=[string](Get-DrillMember $turn 'status');Diagnostic=(Get-DrillMember $turn 'diagnosticCode')
                InputTokens=(Get-DrillMember $usage 'inputTokens');OutputTokens=(Get-DrillMember $usage 'outputTokens')
                ClaimedUtc=$(if ($claims.ContainsKey($id)) { $claims[$id] } else { $null });CompletedUtc=(ConvertTo-DrillInstant (Get-DrillMember $item 'createdUtc'))}
        } elseif ($kind -ceq 'stateChanged') { $Room.Reason = Get-DrillMember $item 'reason' }
    }
    $Room.Turns = $turns
}

# Moves the captures this run caused into the evidence folder and deletes them from the seat profile:
# only plain files with names in the capture format, at most 512 KiB each and 64 in all, only in the
# capture folder (each of AppData, Local, PoeRooms and drill checked to be a plain folder), never through
# a link. A file that does not parse, or is not a schema version 1 capture of this seat, is unreadable.
function Save-DrillCaptures($Seat,$Before) {
    $folder = Get-DrillCaptureFolder $Seat.Profile
    if ($folder.Link) { $run.Cleanup.Add("$($Seat.Family): a folder on the path to $($folder.Path) is a link; nothing was read there"); return }
    if (-not $folder.Exists) { return }
    $target = Join-Path (Join-Path $evidence 'captures') $Seat.Family
    $taken = 0
    foreach ($path in @([IO.Directory]::GetFileSystemEntries($folder.Path) | Sort-Object)) {
        $name = [IO.Path]::GetFileName($path)
        if (@($Before) -contains $name) { continue }
        if (-not (Test-DrillCaptureName $name)) { $run.Cleanup.Add("$($Seat.Family): left $(ConvertTo-DrillIdentifier $name) in $($folder.Path): not a capture name"); continue }
        if ($taken -ge 64) { $run.Cleanup.Add("$($Seat.Family): more than 64 new captures; left $name"); continue }
        $taken++
        try { $bytes = [PoeLiveDrill.Native]::ReadNoFollow($path,524288) }
        catch { $run.Cleanup.Add("$($Seat.Family): left $name in $($folder.Path): $($_.Exception.GetBaseException().Message)"); continue }
        [void][IO.Directory]::CreateDirectory($target)
        [IO.File]::WriteAllBytes((Join-Path $target $name),$bytes)
        try { [IO.File]::Delete($path) } catch { $run.Cleanup.Add("$($Seat.Family): capture $name could not be deleted from $($folder.Path)") }
        $data = $null; $parseError = $null
        try { $data = (New-Object Text.UTF8Encoding $false,$true).GetString($bytes) | ConvertFrom-Json } catch { $parseError = 'it is not valid UTF-8 JSON' }
        if (-not $parseError -and ($data -isnot [Management.Automation.PSCustomObject] -or (Get-DrillMember $data 'SchemaVersion') -ne 1 -or (Get-DrillMember $data 'Family') -cne $Seat.Family)) {
            $parseError = 'it is not a schema version 1 capture of this seat'; $data = $null
        }
        $run.Captures.Add([pscustomobject]@{Family=$Seat.Family;Name=$name;Data=$data;Error=$parseError
            StartUtc=(ConvertTo-DrillInstant (Get-DrillMember $data 'StartUtc'));EndUtc=(ConvertTo-DrillInstant (Get-DrillMember $data 'EndUtc'))})
    }
    if (-not @([IO.Directory]::GetFileSystemEntries($folder.Path)).Count) {
        try { [IO.Directory]::Delete($folder.Path,$false) } catch { $run.Cleanup.Add("$($Seat.Family): the empty capture folder could not be removed") }
    }
}

# A cleanup stage that failed: recorded for the summary with where it failed, and the next stage still runs.
function Add-DrillCleanupProblem([string]$What,$ErrorRecord) {
    $text = ConvertTo-DrillPrintable "$What`: $($ErrorRecord.Exception.GetBaseException().Message) (line $($ErrorRecord.InvocationInfo.ScriptLineNumber))"
    $run.Cleanup.Add($text)
    Write-Host "Cleanup problem: $text"
}

function Wait-DrillSeatsIdle([int]$Seconds) {
    $until = [DateTime]::UtcNow.AddSeconds($Seconds)
    while ($true) {
        $busy = @([PoeLiveDrill.Native]::Processes() | Where-Object { $sid = $_.Sid; $sid -and @($order | Where-Object { $_.AccountSid -ieq $sid }).Count })
        if (-not $busy.Count) { return $true }
        if ([DateTime]::UtcNow -ge $until) { return $false }
        Start-Sleep -Seconds 1
    }
}

# Cleanup on every path (step 5 and 6): rooms, windows, captures, profile listing. It runs in functions
# called from the finally block, each stage guarded, so a failure in one never skips the next.
function Invoke-DrillCleanup {
    $agentFamilies = @{}
    foreach ($seat in $order) { $agentFamilies[$seat.AgentId.ToLowerInvariant()] = $seat.Family }
    foreach ($room in $run.Rooms.ToArray()) {
        try {
            if ($room.FinalState -cin @('running','waitingApproval','draft')) { Stop-DrillRoom $room }
        } catch { Add-DrillCleanupProblem "room $($room.Number) ($($room.RoomId)) may still be running" $_ }
        try { Read-DrillRoomOutcome $room $agentFamilies } catch { Add-DrillCleanupProblem "the turns of room $($room.Number) could not be read" $_ }
    }
    try {
        $number = 0
        foreach ($room in $run.Rooms.ToArray()) { foreach ($turn in @($room.Turns)) { $number++; $turn.Number = $number } }
    } catch { Add-DrillCleanupProblem 'numbering the turns' $_ }
    foreach ($family in $openedWindows) {
        try { Close-PoeDrillWindow $root $family }
        catch { $run.WindowsLeftOpen.Add((Get-PoeRoomDrillFile $root $family)); Write-Host "THE DRILL WINDOW $(Get-PoeRoomDrillFile $root $family) COULD NOT BE CLOSED. Delete it now." }
    }
    try { if (-not (Wait-DrillSeatsIdle $timing.IdleSeconds)) { $run.Cleanup.Add("a seat still had processes after $($timing.IdleSeconds) seconds") } }
    catch { Add-DrillCleanupProblem 'waiting for the seats to be idle' $_ }
    # A capture can be written just after the result reached the host; give it a moment before listing.
    Start-Sleep -Seconds 5
    foreach ($seat in $order) {
        try { Save-DrillCaptures $seat $capturesBefore[$seat.Family] } catch { Add-DrillCleanupProblem "$($seat.Family) captures" $_ }
        try { $run.ProfilesAfter[$seat.Family] = Get-DrillProfileSnapshot $seat.Profile } catch { Add-DrillCleanupProblem "$($seat.Family) profile listing" $_ }
    }
}

function Write-DrillEvidence {
    $run.EndedUtc = Format-DrillUtc ([DateTime]::UtcNow)
    $script:exitCode = 2
    try {
        # The rules see plain arrays only: Windows PowerShell 5.1 failed with 'Argument types do not match'
        # on foreach (... in @($run.Rooms)) over the generic list (runs 47403484653, 47407116672).
        $snapshot = [pscustomobject]@{StandIn=$run.StandIn;StartedUtc=$run.StartedUtc;EndedUtc=$run.EndedUtc;Os=$run.Os;PowerShell=$run.PowerShell
            InstalledVersion=$run.InstalledVersion;Seats=@($run.Seats);Rooms=$run.Rooms.ToArray();Captures=$run.Captures.ToArray();Cleanup=$run.Cleanup.ToArray()
            WindowsLeftOpen=$run.WindowsLeftOpen.ToArray();Error=$run.Error;ErrorStep=$run.ErrorStep;ProfilesBefore=$run.ProfilesBefore;ProfilesAfter=$run.ProfilesAfter;Evidence=$run.Evidence}
        $summary = New-DrillSummary $snapshot $script:PoePinnedBuilds
        $text = @(Format-DrillSummaryText $summary)
        $utf8 = New-Object Text.UTF8Encoding $false
        [IO.File]::WriteAllText((Join-Path $evidence 'summary.json'),(ConvertTo-Json -InputObject $summary -Depth 10),$utf8)
        [IO.File]::WriteAllText((Join-Path $evidence 'summary.txt'),(($text -join "`r`n") + "`r`n"),$utf8)
        Write-Host ''
        foreach ($line in $text) { Write-Host $line }
        $script:exitCode = $summary.ExitCode
    } catch { Write-Host "The summary could not be written: $(ConvertTo-DrillPrintable $_.Exception.GetBaseException().Message) (line $($_.InvocationInfo.ScriptLineNumber)). The raw captures are in $evidence." }
}

Write-Host "Evidence folder: $evidence"
try {
    $step = 'listing the seat profiles'
    foreach ($seat in $order) {
        $run.ProfilesBefore[$seat.Family] = Get-DrillProfileSnapshot $seat.Profile
        $capturesBefore[$seat.Family] = @(Get-DrillCaptureNames $seat.Profile)
    }
    $step = 'opening the drill windows'
    $expiry = [DateTime]::UtcNow.AddMinutes($timing.WindowMinutes - 1)
    $opening = [DateTime]::UtcNow.AddSeconds(-5)
    foreach ($seat in $order) { $openedWindows.Add($seat.Family); [void](Open-PoeDrillWindow $root $seat.Family $seat.AccountSid $opening $expiry) }
    $deadline = [DateTime]::UtcNow.AddMinutes($timing.DrillMinutes)
    Write-Host "Drill windows open until $(Format-DrillUtc $expiry). The drill stops waiting at $(Format-DrillUtc $deadline)."
    $step = 'room 1'
    $first = if ($synthetic) { @($order[0],[pscustomobject]@{Family='synthetic';AgentId=[string](Get-DrillMember $synthetic 'agentId')}) } else { $order }
    $room = Invoke-DrillRoom 1 $first $deadline
    $agentFamilies = @{}
    foreach ($seat in $order) { $agentFamilies[$seat.AgentId.ToLowerInvariant()] = $seat.Family }
    Read-DrillRoomOutcome $room $agentFamilies
    $secondFamily = Get-DrillSecondRoomFamily @($order | ForEach-Object Family) $room
    if ($secondFamily) {
        $needed = [DateTime]::UtcNow.AddSeconds((Get-DrillLimits).roomTimeoutSeconds + $timing.RoomGraceSeconds)
        if ($needed -le $deadline) {
            $step = 'room 2'
            Write-Host "The $secondFamily seat got no turn because room 1 paused first; room 2 starts with it."
            $second = @($participantsFor[$secondFamily]) + @($order | Where-Object { $_.Family -cne $secondFamily })
            [void](Invoke-DrillRoom 2 $second $deadline)
        } else { Write-Host "The $secondFamily seat got no turn, and too little time is left for a second room." }
    }
    $finished = $true
} catch {
    $run.Error = ConvertTo-DrillPrintable ($_.Exception.GetBaseException().Message + " (line $($_.InvocationInfo.ScriptLineNumber))")
    $run.ErrorStep = $step
    Write-Host "The drill stopped during '$step': $($run.Error)"
} finally {
    if (-not $finished -and -not $run.Error) { $run.Error = 'The drill was interrupted (Ctrl+C or a stop request).'; $run.ErrorStep = $step }
    Write-Host 'Cleaning up: rooms, drill windows, captures.'
    try { Invoke-DrillCleanup } catch { Add-DrillCleanupProblem 'cleanup' $_ }
    Write-DrillEvidence
}
exit $script:exitCode
