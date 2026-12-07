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
$roomSeatsFile = Join-Path (Join-Path $repo 'install') 'RoomSeats.ps1'
$rulesFile = Join-Path $PSScriptRoot 'LivePilotDrill.Rules.ps1'

# Where the drill runs from (5.2 of the review of Part B). It runs elevated and loads two files, so its own
# folder, the folders of those files and the three files must be ones only Administrators, SYSTEM,
# TrustedInstaller and the current user can change: not links, owned by one of them, and with no allow
# entry for anyone else that gives a create, write, delete or permission right (inherit-only entries on a
# folder grant nothing on it). This guards against a misplaced checkout, not against an account that can
# already change the script. Before anything is loaded, so inline.
if ([Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT) {
    $placeFault = $null
    try {
        $placeAllowed = @('S-1-5-32-544','S-1-5-18','S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464',[Security.Principal.WindowsIdentity]::GetCurrent().User.Value)
        $placeRights = 0x2 -bor 0x4 -bor 0x10 -bor 0x40 -bor 0x100 -bor 0x10000 -bor 0x40000 -bor 0x80000 -bor 0x02000000 -bor 0x10000000 -bor 0x40000000
        foreach ($place in @($PSScriptRoot,(Split-Path -Parent $roomSeatsFile),$PSCommandPath,$roomSeatsFile,$rulesFile)) {
            if ($placeFault) { break }
            if ((Get-Item -Force -LiteralPath $place).Attributes -band [IO.FileAttributes]::ReparsePoint) { $placeFault = $place; break }
            $placeRules = New-Object Security.AccessControl.RawSecurityDescriptor ((Get-Acl -LiteralPath $place).GetSecurityDescriptorBinaryForm()),0
            if ($null -eq $placeRules.Owner -or $placeRules.Owner.Value -notin $placeAllowed -or $null -eq $placeRules.DiscretionaryAcl) { $placeFault = $place; break }
            foreach ($ace in $placeRules.DiscretionaryAcl) {
                if ($ace -isnot [Security.AccessControl.CommonAce]) { $placeFault = $place; break }
                if ($ace.AceQualifier -ne [Security.AccessControl.AceQualifier]::AccessAllowed -or (([int]$ace.AceFlags) -band 0x8)) { continue }
                if ($ace.SecurityIdentifier.Value -notin $placeAllowed -and ($ace.AccessMask -band $placeRights)) { $placeFault = $place; break }
            }
        }
    } catch { $placeFault = "$PSScriptRoot (its rules could not be read)" }
    if ($placeFault) {
        Write-Host "Refused: $placeFault can be changed by an account other than Administrators, SYSTEM, TrustedInstaller and you, or is a link or owned by another account. The drill runs elevated: move the checkout under your own profile (release.md, before step 1) and run it from there."
        exit 2
    }
}

# Any failure before the checks are printed, and in the checks themselves, means the drill could not run: exit 2.
try {
. $roomSeatsFile
. $rulesFile

function Stop-DrillEarly([string]$Line) { Write-Host $Line; exit 2 }

$windows = [Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT
$elevated = $false
if ($windows) { $elevated = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) }
$refusal = Get-DrillStartRefusal $windows $elevated ([bool]$StandIn) $env:GITHUB_ACTIONS $env:RUNNER_ENVIRONMENT
if ($refusal) { Stop-DrillEarly $refusal }
if ($EvidenceRoot -and $EvidenceRoot -notmatch '\A[A-Za-z]:\\') { Stop-DrillEarly '-EvidenceRoot must be an absolute local path such as D:\PoeEvidence.' }
if ($StandIn) { Write-Host (Get-DrillStandInNotice) }
$bounds = Get-DrillBounds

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

namespace PoeLiveDrillHASH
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
        // accepted only if the SHA-256 of its certificate equals the pin in pilot.json. The whole call,
        // connection, request and every read, ends within timeoutMs (a timer aborts it), and an answer
        // longer than maxBytes is refused.
        public static ApiResponse Send(string method, string url, string body, string serverPin, X509Certificate client, string origin, int timeoutMs, int maxBytes)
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
            bool expired = false;
            using (System.Threading.Timer timer = new System.Threading.Timer(delegate (object state) { expired = true; try { request.Abort(); } catch { } }, null, timeoutMs, System.Threading.Timeout.Infinite))
            {
                try
                {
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
                    using (Stream stream = response.GetResponseStream())
                    using (MemoryStream kept = new MemoryStream())
                    {
                        byte[] buffer = new byte[8192];
                        int n;
                        while ((n = stream.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            if (kept.Length + n > maxBytes) throw new InvalidDataException("the answer is larger than " + maxBytes + " bytes");
                            kept.Write(buffer, 0, n);
                        }
                        ApiResponse result = new ApiResponse();
                        result.Status = (int)response.StatusCode;
                        result.Body = new UTF8Encoding(false, false).GetString(kept.ToArray());
                        return result;
                    }
                }
                catch (Exception e)
                {
                    if (expired) throw new TimeoutException("no complete answer within " + (timeoutMs / 1000) + " s", e);
                    throw;
                }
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
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetFileInformationByHandle(SafeFileHandle file, out FILE_INFO info);
        [StructLayout(LayoutKind.Sequential)] struct UnicodeName { public ushort Length, MaximumLength; public IntPtr Buffer; }
        [StructLayout(LayoutKind.Sequential)]
        struct ObjectAttributes { public int Length; public IntPtr Root; public IntPtr Name; public uint Attributes; public IntPtr Descriptor; public IntPtr Quality; }
        [StructLayout(LayoutKind.Sequential)] struct IoStatus { public IntPtr Status; public IntPtr Information; }
        [DllImport("ntdll.dll")] static extern int NtOpenFile(out SafeFileHandle handle, uint access, ref ObjectAttributes attributes, out IoStatus io, uint share, uint options);
        [DllImport("ntdll.dll")] static extern int RtlNtStatusToDosError(int status);

        // Opens the capture for reading without waiting on an oplock (#77). CreateFileW cannot pass
        // FILE_COMPLETE_IF_OPLOCKED, so an open that breaks an oplock a seat process holds waits until that
        // process acknowledges the break, which it need never do. NtOpenFile with FILE_COMPLETE_IF_OPLOCKED returns
        // at once; STATUS_OPLOCK_BREAK_IN_PROGRESS (0x108, a success code) is a refusal and its handle is closed.
        // Once this handle is open no other handle can be granted an oplock that a read would break, so the reads
        // that follow do not wait either. Access: FILE_READ_DATA | FILE_READ_ATTRIBUTES | SYNCHRONIZE. Share: read
        // and delete. Options: FILE_OPEN_REPARSE_POINT (a link is never followed), FILE_COMPLETE_IF_OPLOCKED and
        // FILE_SYNCHRONOUS_IO_NONALERT.
        static SafeFileHandle OpenCaptureForRead(string path)
        {
            // The NT form of a DOS path (backslash, two question marks, backslash, path), spelled so that the script
            // never holds two question marks in a row, an operator Windows PowerShell 5.1 lacks.
            string nt = @"\" + new string('?', 2) + @"\" + path;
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
                int status = NtOpenFile(out handle, 0x1 | 0x80 | 0x100000, ref attributes, out io, 0x1 | 0x4, 0x00200000 | 0x00000100 | 0x00000020);
                if (status == 0x108) { handle.Dispose(); throw new IOException("another process holds it open with an oplock, so it was not read"); }
                if (status < 0) { handle.Dispose(); throw new IOException("cannot open it (error " + RtlNtStatusToDosError(status) + ")"); }
                return handle;
            }
            finally { if (name != IntPtr.Zero) Marshal.FreeHGlobal(name); Marshal.FreeHGlobal(buffer); }
        }

        // Reads a capture the seat wrote without following a link and without waiting on an oplock: the
        // handle is opened on the entry itself, by the folder and the name as Windows stores it, and refused
        // if an oplock break is in progress, or if it is a link, a folder, a hard-linked file or larger than maxBytes.
        public static byte[] ReadNoFollow(string folder, string name, int maxBytes)
        {
            if (folder == null || folder.Length < 3 || folder[1] != ':' || name == null || name.IndexOf('\\') >= 0) throw new ArgumentException("Not a capture path.");
            using (SafeFileHandle handle = OpenCaptureForRead(folder.TrimEnd('\\') + "\\" + name))
            {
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
# The type name carries a hash of the source, so a changed script is never served a type an earlier run in
# this session loaded.
$sha = [Security.Cryptography.SHA256]::Create()
try { $helperHash = (($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($helper)) | Select-Object -First 6 | ForEach-Object { $_.ToString('x2') }) -join '') } finally { $sha.Dispose() }
$nativeName = "PoeLiveDrill$helperHash.Native"
if (-not ($nativeName -as [type])) { Add-Type -TypeDefinition ($helper.Replace('PoeLiveDrillHASH',"PoeLiveDrill$helperHash")) -Language CSharp -IgnoreWarnings }
$native = $nativeName -as [type]

# --- The installation and its configuration ----------------------------------------------------------
$families = @('claude','codex')
$root = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'PoeWin'
$state = Join-Path $root 'state'
if (-not [IO.Directory]::Exists($state)) { Stop-DrillEarly "No PoeWin installation at $root. Install it first (docs/collaboration/release.md, step 2)." }
$version = $null
try { $version = [IO.File]::ReadAllText((Join-Path $state 'version')) } catch { }
$image = $null
if ($version -is [string] -and $version -cmatch '\A[0-9A-Fa-f]{64}\z') { $image = Join-Path (Join-Path $root $version) 'PoeWin.exe' }
$tag = $null
try { $tag = [IO.File]::ReadAllText((Join-Path $state 'task-owner')) } catch { }
$pilotPath = Join-Path (Join-Path $root 'rooms') 'pilot.json'
$pilot = $null
try { $pilot = [IO.File]::ReadAllText($pilotPath) | ConvertFrom-Json } catch { Stop-DrillEarly "Could not read $pilotPath ($(ConvertTo-DrillSafeText $_.Exception.Message 200)). Write it as release.md, step 7 describes." }
$serverPin = [string](Get-DrillMember $pilot 'ServerCertificate')
$clientPin = [string](Get-DrillMember $pilot 'OperatorCertificate')
$port = Get-DrillMember $pilot 'Port'
if ($serverPin -notmatch '\A[0-9A-Fa-f]{64}\z' -or $clientPin -notmatch '\A[0-9A-Fa-f]{64}\z' -or -not ($port -is [int] -or $port -is [long]) -or $port -lt 1024 -or $port -gt 65535) {
    Stop-DrillEarly "$pilotPath lacks a valid Port, ServerCertificate or OperatorCertificate."
}
$candidates = @(foreach ($certificate in @(Get-ChildItem -LiteralPath 'Cert:\CurrentUser\My')) {
    [pscustomobject]@{Sha256=$native::Sha256Hex($certificate.RawData);HasPrivateKey=$certificate.HasPrivateKey;Certificate=$certificate}
})
$operator = Select-DrillCertificate $candidates $clientPin
if (-not $operator) { Stop-DrillEarly "The operator certificate (SHA-256 $(Get-DrillShortHash $clientPin)) with its private key is not in this account's CurrentUser\My store; run the drill as the operator who holds it." }
$script:clientCertificate = $operator.Certificate
$script:serverPin = $serverPin
$script:origin = "https://127.0.0.1:$port"

# One API call, bounded in time and size (3.5); what it returns is sanitised wherever it is printed.
function Invoke-DrillApi([string]$Method,[string]$Path,$Body,[int[]]$Expected=@(200),[switch]$Raw) {
    $json = $null
    if ($null -ne $Body) { $json = ConvertTo-Json -InputObject ([ordered]@{schemaVersion=1;data=$Body}) -Depth 10 -Compress }
    $response = $native::Send($Method,"$script:origin/api/v1/collaboration$Path",$json,$script:serverPin,$script:clientCertificate,$script:origin,$bounds.ApiMilliseconds,$bounds.ApiBytes)
    if ($Raw) { return $response }
    if ($Expected -notcontains $response.Status) { throw "$Method $Path returned HTTP $($response.Status): $(ConvertTo-DrillSafeText $response.Body 300)" }
    return (Get-DrillMember ($response.Body | ConvertFrom-Json) 'data')
}

function Get-DrillInventory([string]$Path,[string]$IdMember) {
    $after = $null
    $all = @()
    for ($page = 0; $page -lt 100; $page++) {
        $query = '?limit=100'
        if ($after) { $query += "&afterId=$([Uri]::EscapeDataString($after))" }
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
        $next = Get-DrillMember $data 'nextCursor'
        if (-not (Test-DrillInteger $next 0 ([long]::MaxValue)) -or [long]$next -le $after) { break }
        $after = [long]$next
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
    if (-not $ProfilePath) { return 'NoProfile' }
    $codexHome = Join-Path $ProfilePath '.codex'
    try { $attributes = [IO.File]::GetAttributes($codexHome) }
    catch [IO.FileNotFoundException],[IO.DirectoryNotFoundException] { return 'Absent' }
    catch { return 'Unreadable' }
    if (($attributes -band [IO.FileAttributes]::ReparsePoint) -or -not ($attributes -band [IO.FileAttributes]::Directory)) { return 'NotFolder' }
    return (Get-DrillPathState (Join-Path $codexHome '.env'))
}

function Get-DrillTaskInfo([string]$Family) {
    $name = Get-PoeRoomSeatTaskName $Family
    $task = Get-ScheduledTask -TaskPath '\' -TaskName $name -ErrorAction SilentlyContinue
    if (-not $task) { return $null }
    $service = New-Object -ComObject Schedule.Service
    $service.Connect()
    $registered = $service.GetFolder('\').GetTask($name)
    $sddl = $registered.GetSecurityDescriptor(4)
    $user = [string]$task.Principal.UserId
    $sid = $null
    try { $sid = if ($user -match '\AS-1-[0-9-]+\z') { $user } else { ([Security.Principal.NTAccount]$user).Translate([Security.Principal.SecurityIdentifier]).Value } } catch { }
    $actions = @($task.Actions)
    return [pscustomobject]@{Execute=$(if ($actions.Count) { $actions[0].Execute } else { $null });Arguments=$(if ($actions.Count) { $actions[0].Arguments } else { $null })
        UserSid=$sid;Sddl=$sddl;Description=$task.Description;Actions=$actions.Count;Enabled=([bool]$registered.Enabled)}
}

# For a recognised Codex build: the target folder above bin and everything under it, at most the bound.
function Get-DrillCodexTree([string]$Executable) {
    $bin = Split-Path -Parent $Executable
    $target = Split-Path -Parent $bin
    $entries = New-Object Collections.Generic.List[object]
    $truncated = $false
    $stack = New-Object Collections.Stack
    $stack.Push($target)
    while ($stack.Count -and -not $truncated) {
        $folder = [string]$stack.Pop()
        $evidence = $null
        try { $evidence = Get-PoeEntryEvidence $folder $true } catch { }
        $entries.Add([pscustomobject]@{Path=$folder;Directory=$true;Evidence=$evidence})
        if ($null -eq $evidence -or -not $evidence.Plain) { continue }
        try {
            foreach ($child in (New-Object IO.DirectoryInfo $folder).EnumerateFileSystemInfos()) {
                if ($entries.Count + $stack.Count -ge $bounds.CodexTreeEntries) { $truncated = $true; break }
                $link = [bool]($child.Attributes -band [IO.FileAttributes]::ReparsePoint)
                if (($child.Attributes -band [IO.FileAttributes]::Directory) -and -not $link) { $stack.Push($child.FullName); continue }
                $entries.Add([pscustomobject]@{Path=$child.FullName;Directory=$false;Evidence=[pscustomobject]@{Exists=$true;Plain=(-not $link)}})
            }
        } catch { $entries.Add([pscustomobject]@{Path=$folder;Directory=$false;Evidence=$null}) }
    }
    return [pscustomobject]@{Root=$target;Entries=$entries.ToArray();Truncated=$truncated}
}

# --- Checks -------------------------------------------------------------------------------------------
Write-Host "Live pilot drill, $(if ($Consent) { 'consent run' } else { 'check only: nothing is changed and no model is called' }). PowerShell $($PSVersionTable.PSVersion) $($PSVersionTable.PSEdition)."
$checks = New-Object Collections.Generic.List[object]
$enrolled = @($families | Where-Object { [IO.Directory]::Exists((Join-Path $root "rooms-seat-$_")) })
$processes = @($native::Processes())
$records = @{}
$seats = @()
$seatChecks = New-Object Collections.Generic.List[object]
foreach ($family in $families) {
    if ($family -cnotin $enrolled) { $seatChecks.Add((New-DrillCheck "seat.$family" 'SKIP' "No $family seat is enrolled.")); continue }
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
    } catch { $readError = ConvertTo-DrillSafeText $_.Exception.Message 300 }
    $recordCheck = Test-DrillRecordCheck $family $record $evidence $image $readError
    $seatChecks.Add($recordCheck)
    if ($recordCheck.Result -cne 'PASS') {
        foreach ($name in @('task','hash','build','exe-protected','profile','idle','folder','exe-folder','captures')) { $seatChecks.Add((New-DrillCheck "seat.$family.$name" 'SKIP' 'Not checked: it needs a valid enrolment record.')) }
        $seatChecks.Add((New-DrillCheck "policy.$family" 'SKIP' 'Not checked: it needs a valid enrolment record.'))
        continue
    }
    $records[$family] = $record
    $seatChecks.Add((Test-DrillTaskCheck $family (Get-DrillTaskInfo $family) $record $image $tag))
    $exeHash = $null; $scriptHash = $null; $hashError = $null
    try {
        $exeHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $record.Executable).Hash.ToLowerInvariant()
        if (Get-DrillMember $record 'Script') { $scriptHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $record.Script).Hash.ToLowerInvariant() }
    } catch { $hashError = ConvertTo-DrillSafeText $_.Exception.Message 300 }
    $seatChecks.Add((Test-DrillHashCheck $family $record $exeHash $scriptHash $hashError))
    $hasScript = [bool](Get-DrillMember $record 'Script')
    $seatChecks.Add((Test-DrillBuildCheck $family $exeHash $hasScript $script:PoePinnedBuilds ([bool]$StandIn)))
    $recognised = if ($hasScript) { $null } else { Get-DrillRecognisedBuild $family $exeHash $script:PoePinnedBuilds }
    $scriptEvidence = if ($hasScript) { Get-PoeEntryEvidence $record.Script $false } else { $null }
    $seatChecks.Add((Test-DrillExecutableProtectedCheck $family (Get-PoeEntryEvidence $record.Executable $false) $scriptEvidence))
    $profilePath = Get-DrillProfilePath $record.AccountSid
    $seatChecks.Add((Test-DrillProfileCheck $family $profilePath))
    $seatChecks.Add((Test-DrillIdleCheck $family @($processes | Where-Object { $_.Sid -and $_.Sid -ieq $record.AccountSid })))
    $seatChecks.Add((Test-DrillSeatFolderCheck $family @(Get-PoeSeatEntryNames $folder) $folder))
    $seatChecks.Add((Test-DrillExecutableFolderCheck $family (Get-PoeWindowsParent ([string]$record.Executable)) (Get-PoeExecutableLocationEvidence ([string]$record.Executable))))
    if ($hasScript) { $seatChecks.Add((Test-DrillExecutableFolderCheck "$family.script" (Get-PoeWindowsParent ([string]$record.Script)) (Get-PoeExecutableLocationEvidence ([string]$record.Script)))) }
    if ($family -ceq 'codex') {
        if ($recognised) { $tree = Get-DrillCodexTree ([string]$record.Executable); $seatChecks.Add((Test-DrillCodexTreeCheck $true $tree.Root $tree.Entries $tree.Truncated)) }
        else { $seatChecks.Add((Test-DrillCodexTreeCheck $false '' @() $false)) }
    }
    $captureFolder = Get-PoeRoomDrillFamilyFolder $root $family
    $captureNames = @()
    try { if (Test-PoeEntryPresent $captureFolder) { $captureNames = @(Get-PoeDrillEntryNames $captureFolder) } } catch { $captureNames = @('(unreadable)') }
    $seatChecks.Add((Test-DrillCaptureFolderCheck $family (Get-PoeFolderEvidence $captureFolder) ([string]$record.AccountSid) $captureNames $captureFolder))
    $seatChecks.Add((Test-DrillPolicyCheck $family (Get-DrillPolicyProbes $family $record.AccountSid)))
    $seats += [pscustomobject]@{Family=$family;AccountSid=[string]$record.AccountSid;AgentId=[string]$record.AgentId;Executable=[string]$record.Executable
        ExecutableSha256=$exeHash;RecognisedBuild=$recognised;Profile=$profilePath;Folder=$folder}
}
$checks.Add((Test-DrillInstallCheck $version ([bool]($image -and [IO.File]::Exists($image))) $image @($records.Values | ForEach-Object { Get-DrillMember $_ 'Image' })))
$checks.Add((Test-DrillSeatsEnrolledCheck $enrolled))
foreach ($check in $seatChecks) { $checks.Add($check) }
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
        $cim = Get-CimInstance Win32_Process -Filter "ProcessId=$([int]$process.Id)" -ErrorAction SilentlyContinue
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
} catch { $apiError = ConvertTo-DrillSafeText $_.Exception.GetBaseException().Message 300 }
foreach ($check in @(Test-DrillApiChecks $agents $rooms $apiError $records)) { $checks.Add($check) }
foreach ($check in $checks) { Write-Host (Format-DrillCheckLine $check) }
$failed = @($checks | Where-Object { $_.Result -ceq 'FAIL' }).Count
Write-Host "$($checks.Count) checks: $(@($checks | Where-Object { $_.Result -ceq 'PASS' }).Count) passed, $failed failed, $(@($checks | Where-Object { $_.Result -ceq 'SKIP' }).Count) skipped."
if (-not $Consent) { if (Test-DrillChecksPassed $checks) { exit 0 }; exit 1 }
if (-not (Test-DrillChecksPassed $checks)) { Write-Host 'The consent run needs every check to pass. Nothing was started and nothing was written.'; exit 2 }
$order = @($seats | Sort-Object { [array]::IndexOf($families,$_.Family) })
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
if ($StandIn) { [IO.File]::WriteAllText((Join-Path $evidence 'STAND-IN.txt'),((Get-DrillStandInNotice) + "`r`n"),(New-Object Text.UTF8Encoding $false)) }
$os = Get-CimInstance Win32_OperatingSystem
$current = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
} catch {
    $message = [regex]::Replace([string]$_.Exception.GetBaseException().Message,'[^\x20-\x7E]','?')
    if (Get-Command ConvertTo-DrillSafeText -ErrorAction SilentlyContinue) { $message = ConvertTo-DrillSafeText $_.Exception.GetBaseException().Message 300 }
    if ($message.Length -gt 300) { $message = $message.Substring(0,297) + '...' }
    Write-Host "The drill could not run: $message (line $($_.InvocationInfo.ScriptLineNumber))."
    exit 2
}

# --- Consent run --------------------------------------------------------------------------------------
$timing = Get-DrillTiming
$participantsFor = @{}
foreach ($seat in $order) { $participantsFor[$seat.Family] = $seat }
$run = [pscustomobject]@{StandIn=[bool]$StandIn;StartedUtc=(Format-DrillUtc $started);EndedUtc=$null
    Os="$($os.Caption) $($os.Version).$(Get-DrillMember $current 'UBR') ($(Get-DrillMember $current 'DisplayVersion'))";PowerShell="$($PSVersionTable.PSVersion) $($PSVersionTable.PSEdition)"
    InstalledVersion=$version;Seats=@($order | Select-Object Family,AccountSid,AgentId,Executable,ExecutableSha256,RecognisedBuild);Rooms=(New-Object Collections.Generic.List[object])
    Captures=(New-Object Collections.Generic.List[object]);Probes=(New-Object Collections.Generic.List[object]);UnexpectedEntries=(New-Object Collections.Generic.List[string])
    Cleanup=(New-Object Collections.Generic.List[string]);WindowsLeftOpen=(New-Object Collections.Generic.List[string]);BusyAfter=@{}
    Error=$null;ErrorStep=$null;ProfilesBefore=@{};ProfilesAfter=@{};Evidence=$evidence}
$openedWindows = New-Object Collections.Generic.List[string]
$step = 'starting'
$finished = $false

# Names, sizes and times of the files in a seat profile, .claude and .codex first, then the rest by name.
# Folders are read one entry at a time and reparse points are never entered; at most the bound of entries
# are listed, and the top-level folders not reached are named.
function Get-DrillProfileSnapshot([string]$ProfilePath) {
    $files = @{}
    $unreadable = New-Object Collections.Generic.List[string]
    $unreached = New-Object Collections.Generic.List[string]
    $truncated = $false
    $prefix = $ProfilePath.TrimEnd('\').Length + 1
    $top = @()
    try { $top = @((New-Object IO.DirectoryInfo $ProfilePath).EnumerateFileSystemInfos()) } catch { $unreadable.Add('.') }
    $ordered = @(@($top | Where-Object { $_.Name -cin @('.claude','.codex') } | Sort-Object Name) + @($top | Where-Object { $_.Name -cnotin @('.claude','.codex') } | Sort-Object Name))
    $seen = 0
    for ($i = 0; $i -lt $ordered.Count -and -not $truncated; $i++) {
        $entry = $ordered[$i]
        if ($seen -ge $bounds.ProfileEntries) { $truncated = $true; break }
        $seen++
        if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { continue }
        if ($entry -isnot [IO.DirectoryInfo]) { $files[$entry.FullName.Substring($prefix)] = "$($entry.Length)|$($entry.LastWriteTimeUtc.Ticks)"; continue }
        $stack = New-Object Collections.Stack
        $stack.Push($entry)
        while ($stack.Count -and -not $truncated) {
            $directory = $stack.Pop()
            try {
                foreach ($child in $directory.EnumerateFileSystemInfos()) {
                    if ($seen -ge $bounds.ProfileEntries) { $truncated = $true; break }
                    $seen++
                    if ($child.Attributes -band [IO.FileAttributes]::ReparsePoint) { continue }
                    if ($child -is [IO.DirectoryInfo]) { $stack.Push($child); continue }
                    $files[$child.FullName.Substring($prefix)] = "$($child.Length)|$($child.LastWriteTimeUtc.Ticks)"
                }
            } catch { if ($directory.FullName.Length -ge $prefix) { $unreadable.Add($directory.FullName.Substring($prefix)) } }
        }
    }
    if ($truncated) {
        foreach ($entry in @($ordered | Select-Object -Skip $i)) { if ($entry -is [IO.DirectoryInfo]) { $unreached.Add($entry.Name) } }
    }
    return [pscustomobject]@{Files=$files;Unreadable=$unreadable.ToArray();Truncated=$truncated;Unreached=$unreached.ToArray()}
}

# Cancels a room the drill created, if it is in a state that can be cancelled. Returns whether it did.
function Close-DrillRoom($Room) {
    for ($attempt = 0; $attempt -lt 3; $attempt++) {
        $now = Invoke-DrillApi 'GET' "/rooms/$($Room.RoomId)" $null
        if ((Get-DrillMember $now 'state') -cnotin @('draft','running','waitingApproval','paused')) { return $false }
        $response = Invoke-DrillApi 'POST' "/rooms/$($Room.RoomId)/cancel" ([ordered]@{expectedVersion=(Get-DrillMember $now 'version');idempotencyKey=[guid]::NewGuid().ToString()}) -Raw
        if ($response.Status -eq 200) { return $true }
    }
    throw "room $($Room.Number) ($($Room.RoomId)) could not be cancelled"
}

function Stop-DrillRoom($Room) {
    if (Close-DrillRoom $Room) { $Room.CancelledByDrill = $true; $Room.FinalState = 'cancelled'; Write-Host "Room $($Room.Number) was still running at the drill's time bound and was cancelled."; return }
    $Room.FinalState = ConvertTo-DrillIdentifier (Get-DrillMember (Invoke-DrillApi 'GET' "/rooms/$($Room.RoomId)" $null) 'state')
}

function Wait-DrillRoom($Room,[DateTime]$Bound) {
    $failures = 0
    $since = [DateTime]::UtcNow
    $note = $since
    while ($true) {
        try { $now = Invoke-DrillApi 'GET' "/rooms/$($Room.RoomId)" $null; $failures = 0 }
        catch { $failures++; if ($failures -ge 5) { throw }; Start-Sleep -Seconds 3; continue }
        $state = [string](Get-DrillMember $now 'state')
        if ($state -cnotin @('running','waitingApproval')) { $Room.FinalState = ConvertTo-DrillIdentifier $state; return }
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
    $room = [pscustomobject]@{Number=$Number;RoomId=(ConvertTo-DrillIdentifier (Get-DrillMember $created 'roomId'));FirstFamily=[string]$Participants[0].Family;FinalState='draft';Reason=$null
        CancelledByDrill=$false;CancelledAtCleanup=$false;Turns=@()}
    if ($room.RoomId -cnotmatch '\A[0-9A-Za-z-]{1,64}\z') { throw 'the host returned a room identifier the drill does not accept' }
    $run.Rooms.Add($room)
    $posted = Invoke-DrillApi 'POST' "/rooms/$($room.RoomId)/messages" ([ordered]@{expectedVersion=(Get-DrillMember $created 'version');idempotencyKey=[guid]::NewGuid().ToString()
        recipientIds=@();kind='question';replyTo=$null;content=(Get-DrillBrief)})
    [void](Invoke-DrillApi 'POST' "/rooms/$($room.RoomId)/start" ([ordered]@{expectedVersion=(Get-DrillMember $posted 'version');idempotencyKey=[guid]::NewGuid().ToString()}))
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
                Round=(ConvertTo-DrillIdentifier (Get-DrillMember $turn 'round'));Status=(ConvertTo-DrillIdentifier (Get-DrillMember $turn 'status'));Diagnostic=(ConvertTo-DrillIdentifier (Get-DrillMember $turn 'diagnosticCode'))
                InputTokens=(Get-DrillMember $usage 'inputTokens');OutputTokens=(Get-DrillMember $usage 'outputTokens')
                ClaimedUtc=$(if ($claims.ContainsKey($id)) { $claims[$id] } else { $null });CompletedUtc=(ConvertTo-DrillInstant (Get-DrillMember $item 'createdUtc'))}
        } elseif ($kind -ceq 'stateChanged') { $Room.Reason = ConvertTo-DrillIdentifier (Get-DrillMember $item 'reason') }
    }
    $Room.Turns = $turns
}

# A failure says what the installer says (Get-PoeDrillEntryRefusal): the entry, that a seat process may hold
# it, and what to do.
function Remove-DrillCaptureEntry([string]$Family,[string]$Folder,[string]$Name) {
    try { [void](Remove-PoeDrillEntry $Folder $Name) }
    catch { $run.Cleanup.Add("$Family`: $(ConvertTo-DrillSafeText (Get-PoeDrillEntryRefusal $Folder $Name (ConvertTo-DrillSafeText $_.Exception.GetBaseException().Message 160)) 600)") }
}

# Moves every capture out of a seat's capture folder, rooms-drill\<family>, into the evidence folder (probes
# into captures\<family>\probe). Every folder on the way is an administrator's, so the paths cannot be led
# elsewhere; each entry is read by its stored name without following a link, and only in the capture form,
# at most 512 KiB, at most 64; anything else is deleted unread and fails the verdict.
function Save-DrillCaptures($Seat,[switch]$Probe) {
    $folder = Get-PoeRoomDrillFamilyFolder $root $Seat.Family
    $target = Join-Path (Join-Path $evidence 'captures') $Seat.Family
    if ($Probe) { $target = Join-Path $target 'probe' }
    $taken = 0
    foreach ($name in @(Get-PoeDrillEntryNames $folder)) {
        $action = Get-DrillCaptureAction $name $taken
        if ($action -cne 'take') {
            $why = if ($action -ceq 'over-limit') { "more than $($bounds.Captures) captures" } else { 'not a capture name' }
            $run.UnexpectedEntries.Add("the $($Seat.Family) capture folder held $(ConvertTo-DrillIdentifier $name) ($why)")
            Remove-DrillCaptureEntry $Seat.Family $folder $name
            continue
        }
        $taken++
        $bytes = $null; $readError = $null
        try { $bytes = $native::ReadNoFollow($folder,$name,$bounds.CaptureBytes) } catch { $readError = 'it could not be read: ' + (ConvertTo-DrillSafeText $_.Exception.GetBaseException().Message 200) }
        if ($null -ne $bytes) { [void][IO.Directory]::CreateDirectory($target); [IO.File]::WriteAllBytes((Join-Path $target $name),$bytes) }
        Remove-DrillCaptureEntry $Seat.Family $folder $name
        $data = $null
        if (-not $readError) {
            try { $data = (New-Object Text.UTF8Encoding $false,$true).GetString($bytes) | ConvertFrom-Json } catch { $readError = 'it is not valid UTF-8 JSON' }
            if (-not $readError) { $readError = Test-DrillCaptureSchema $data $Seat.Family }
            if ($readError) { $data = $null }
        }
        $entry = [pscustomobject]@{Family=$Seat.Family;Name=$name;Data=$data;Error=$readError
            StartUtc=(ConvertTo-DrillInstant (Get-DrillMember $data 'StartUtc'));EndUtc=(ConvertTo-DrillInstant (Get-DrillMember $data 'EndUtc'))}
        if ($Probe) { $run.Probes.Add($entry) } else { $run.Captures.Add($entry) }
    }
}

# A cleanup stage that failed: recorded for the summary with where it failed, and the next stage still runs.
function Add-DrillCleanupProblem([string]$What,$ErrorRecord) {
    $text = "$What`: $(ConvertTo-DrillSafeText $ErrorRecord.Exception.GetBaseException().Message 200) (line $($ErrorRecord.InvocationInfo.ScriptLineNumber))"
    $run.Cleanup.Add($text)
    Write-Host "Cleanup problem: $text"
}

# The processes running as each seat, by family; with -WorkerOnly only the installed PoeWin.exe.
function Get-DrillSeatProcesses([switch]$WorkerOnly) {
    $found = @{}
    foreach ($process in @($native::Processes())) {
        $sid = $process.Sid
        if (-not $sid) { continue }
        if ($WorkerOnly -and -not ($process.Path -and $process.Path -ieq $image)) { continue }
        foreach ($seat in $order) {
            if ($seat.AccountSid -ieq $sid) {
                if (-not $found.ContainsKey($seat.Family)) { $found[$seat.Family] = @() }
                $found[$seat.Family] += (ConvertTo-DrillIdentifier $process.Name)
            }
        }
    }
    return $found
}

# Waits until nothing (or, with -WorkerOnly, no seat worker) runs as a seat; returns what still runs.
function Wait-DrillSeatsIdle([int]$Seconds,[switch]$WorkerOnly) {
    $until = [DateTime]::UtcNow.AddSeconds($Seconds)
    while ($true) {
        $busy = Get-DrillSeatProcesses -WorkerOnly:$WorkerOnly
        if (-not $busy.Count -or [DateTime]::UtcNow -ge $until) { return $busy }
        Start-Sleep -Seconds 1
    }
}

# 4.1: before any room, start each seat's task once with no ticket present. The worker refuses at its ticket
# stage and, inside the window, writes a capture that stopped at worker.ticket. A seat without one within
# the bound means an installed PoeWin older than this checkout or a task that cannot start.
function Invoke-DrillWorkerProbe {
    foreach ($seat in $order) {
        $tickets = @(Get-PoeSeatEntryNames $seat.Folder | Where-Object { Test-PoeSeatTicketName $_ })
        if ($tickets.Count) { return "The $($seat.Family) seat folder holds a ticket, so a room may be starting. Wait until no room runs, then run the drill again." }
    }
    $startErrors = @{}
    foreach ($seat in $order) {
        try { Start-ScheduledTask -TaskPath '\' -TaskName (Get-PoeRoomSeatTaskName $seat.Family) -ErrorAction Stop }
        catch { $startErrors[$seat.Family] = ConvertTo-DrillSafeText $_.Exception.GetBaseException().Message 200 }
    }
    # Captures are collected only while no seat worker runs, so none is read while its worker writes it.
    $until = [DateTime]::UtcNow.AddSeconds($timing.ProbeSeconds)
    while ($true) {
        if (-not (Get-DrillSeatProcesses -WorkerOnly).Count) { foreach ($seat in $order) { Save-DrillCaptures $seat -Probe } }
        $missing = @($order | Where-Object { -not $startErrors.ContainsKey($_.Family) -and (Get-DrillProbeProblem $_.Family $run.Probes.ToArray() '') })
        if (-not $missing.Count -or [DateTime]::UtcNow -ge $until) { break }
        Start-Sleep -Seconds 1
    }
    $busy = Wait-DrillSeatsIdle $timing.ProbeIdleSeconds -WorkerOnly
    foreach ($seat in $order) { Save-DrillCaptures $seat -Probe }
    $problems = @()
    foreach ($seat in $order) {
        $problem = Get-DrillProbeProblem $seat.Family $run.Probes.ToArray() $(if ($startErrors.ContainsKey($seat.Family)) { $startErrors[$seat.Family] } else { '' })
        if ($problem) { $problems += $problem }
    }
    if (-not $problems.Count -and $busy.Count) { $problems += "A seat worker started by the probe was still running after $($timing.ProbeIdleSeconds) s: $(@($busy.Keys) -join ', ')." }
    if ($problems.Count) { return ($problems -join ' ') }
    Write-Host "Worker probe: every seat's installed worker started and wrote its capture (stopped at worker.ticket)."
    return $null
}

# Cleanup on every path: rooms read, windows closed, the seats idle, captures collected, profiles listed,
# then every room the drill created that did not complete cancelled. Each stage is guarded, so a failure in
# one never skips the next.
function Invoke-DrillCleanup {
    $agentFamilies = @{}
    foreach ($seat in $order) { $agentFamilies[$seat.AgentId.ToLowerInvariant()] = $seat.Family }
    foreach ($room in $run.Rooms.ToArray()) {
        try { if ($room.FinalState -cin @('running','waitingApproval')) { Stop-DrillRoom $room } }
        catch { Add-DrillCleanupProblem "room $($room.Number) ($($room.RoomId)) may still be running" $_ }
        try { Read-DrillRoomOutcome $room $agentFamilies } catch { Add-DrillCleanupProblem "the turns of room $($room.Number) could not be read" $_ }
    }
    try {
        $number = 0
        foreach ($room in $run.Rooms.ToArray()) { foreach ($turn in @($room.Turns)) { $number++; $turn.Number = $number } }
    } catch { Add-DrillCleanupProblem 'numbering the turns' $_ }
    foreach ($family in $openedWindows) {
        try { Close-PoeDrillWindow $root $family }
        catch { $run.WindowsLeftOpen.Add((Get-PoeRoomDrillFile $root $family)); Write-Host "THE DRILL WINDOW $(Get-PoeRoomDrillFile $root $family) COULD NOT BE CLOSED. $(Get-DrillWindowRemedy (Get-PoeRoomDrillFile $root $family))" }
    }
    # 2.3: nothing may run as a seat when its captures are collected and its profile listed.
    try {
        $busy = Wait-DrillSeatsIdle $timing.IdleSeconds
        foreach ($family in @($busy.Keys)) { $run.BusyAfter[$family] = @($busy[$family] | Sort-Object -Unique) }
    } catch { Add-DrillCleanupProblem 'waiting for the seats to be idle' $_ }
    foreach ($seat in $order) {
        try { Save-DrillCaptures $seat } catch { Add-DrillCleanupProblem "$($seat.Family) captures" $_ }
        if ($run.BusyAfter.ContainsKey($seat.Family)) { Write-Host "The $($seat.Family) profile is not listed: something still runs as the seat."; continue }
        try { $run.ProfilesAfter[$seat.Family] = Get-DrillProfileSnapshot $seat.Profile } catch { Add-DrillCleanupProblem "$($seat.Family) profile listing" $_ }
    }
    foreach ($room in $run.Rooms.ToArray()) {
        if ($room.FinalState -ceq 'completed' -or $room.CancelledByDrill) { continue }
        try { if (Close-DrillRoom $room) { $room.CancelledAtCleanup = $true; Write-Host "Room $($room.Number) ($($room.FinalState)) was cancelled at cleanup." } }
        catch { Add-DrillCleanupProblem "room $($room.Number) ($($room.RoomId)) could not be cancelled" $_ }
    }
}

function Write-DrillEvidence {
    $run.EndedUtc = Format-DrillUtc ([DateTime]::UtcNow)
    $script:exitCode = 2
    try {
        # The rules see plain arrays only: Windows PowerShell 5.1 failed with 'Argument types do not match'
        # on foreach (... in @($run.Rooms)) over the generic list (runs 47403484653, 47407116672).
        $snapshot = [pscustomobject]@{StandIn=$run.StandIn;StartedUtc=$run.StartedUtc;EndedUtc=$run.EndedUtc;Os=$run.Os;PowerShell=$run.PowerShell
            InstalledVersion=$run.InstalledVersion;Seats=@($run.Seats);Rooms=$run.Rooms.ToArray();Captures=$run.Captures.ToArray();Probes=$run.Probes.ToArray()
            UnexpectedEntries=$run.UnexpectedEntries.ToArray();BusyAfter=$run.BusyAfter;Cleanup=$run.Cleanup.ToArray()
            WindowsLeftOpen=$run.WindowsLeftOpen.ToArray();Error=$run.Error;ErrorStep=$run.ErrorStep;ProfilesBefore=$run.ProfilesBefore;ProfilesAfter=$run.ProfilesAfter;Evidence=$run.Evidence}
        $summary = New-DrillSummary $snapshot $script:PoePinnedBuilds
        $text = @(Format-DrillSummaryText $summary)
        $utf8 = New-Object Text.UTF8Encoding $false
        [IO.File]::WriteAllText((Join-Path $evidence 'summary.json'),(ConvertTo-Json -InputObject $summary -Depth 10),$utf8)
        [IO.File]::WriteAllText((Join-Path $evidence 'summary.txt'),(($text -join "`r`n") + "`r`n"),$utf8)
        Write-Host ''
        foreach ($line in $text) { Write-Host $line }
        $script:exitCode = $summary.ExitCode
    } catch { Write-Host "The summary could not be written: $(ConvertTo-DrillSafeText $_.Exception.GetBaseException().Message 300) (line $($_.InvocationInfo.ScriptLineNumber)). The raw captures are in $evidence." }
}

Write-Host "Evidence folder: $evidence"
try {
    $step = 'listing the seat profiles'
    foreach ($seat in $order) { $run.ProfilesBefore[$seat.Family] = Get-DrillProfileSnapshot $seat.Profile }
    $step = 'opening the drill windows'
    $window = Get-DrillWindowTimes ([DateTime]::UtcNow)
    foreach ($seat in $order) { $openedWindows.Add($seat.Family); [void](Open-PoeDrillWindow $root $seat.Family $seat.AccountSid $window.Opened $window.Expires) }
    Write-Host "Drill windows open until $(Format-DrillUtc $window.Expires). The drill stops waiting at $(Format-DrillUtc $window.Deadline)."
    $step = 'worker probe'
    $probeProblem = Invoke-DrillWorkerProbe
    if ($probeProblem) {
        $run.Error = $probeProblem; $run.ErrorStep = $step
        Write-Host "No room was created. $probeProblem"
    } else {
        $step = 'room 1'
        $first = if ($synthetic) { @($order[0],[pscustomobject]@{Family='synthetic';AgentId=[string](Get-DrillMember $synthetic 'agentId')}) } else { $order }
        $room = Invoke-DrillRoom 1 $first $window.Deadline
        $agentFamilies = @{}
        foreach ($seat in $order) { $agentFamilies[$seat.AgentId.ToLowerInvariant()] = $seat.Family }
        Read-DrillRoomOutcome $room $agentFamilies
        $secondFamily = Get-DrillSecondRoomFamily @($order | ForEach-Object Family) $room
        if ($secondFamily) {
            if (Test-DrillSecondRoomTime ([DateTime]::UtcNow) $window.Deadline) {
                $step = 'room 2'
                Write-Host "The $secondFamily seat got no turn because room 1 paused first; room 2 starts with it."
                $second = @($participantsFor[$secondFamily]) + @($order | Where-Object { $_.Family -cne $secondFamily })
                [void](Invoke-DrillRoom 2 $second $window.Deadline)
            } else { Write-Host "The $secondFamily seat got no turn, and too little time is left for a second room." }
        }
    }
    $finished = $true
} catch {
    $run.Error = ConvertTo-DrillSafeText ($_.Exception.GetBaseException().Message + " (line $($_.InvocationInfo.ScriptLineNumber))") 400
    $run.ErrorStep = $step
    Write-Host "The drill stopped during '$step': $($run.Error)"
} finally {
    if (-not $finished -and -not $run.Error) { $run.Error = 'The drill was interrupted (Ctrl+C or a stop request).'; $run.ErrorStep = $step }
    Write-Host 'Cleaning up: rooms, drill windows, captures.'
    try { Invoke-DrillCleanup } catch { Add-DrillCleanupProblem 'cleanup' $_ }
    Write-DrillEvidence
}
exit $script:exitCode
