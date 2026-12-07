# #77 follow-up: the operator drill's read of a capture must not wait on an oplock that a seat process holds.
# Compiles the drill's own helper from LivePilotDrill.ps1, takes a read-write-handle oplock on a capture with a
# handle that never acknowledges a break, and reads the capture through the helper with a deadline. Windows only;
# no administrator rights, accounts or network. Runs under PowerShell 7 and Windows PowerShell 5.1.
[CmdletBinding()]
param([int]$DeadlineMs = 15000)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ([Environment]::OSVersion.Platform -ne 'Win32NT') { throw 'Run on Windows.' }

$script:failed = 0
function Pass([string]$Name) { Write-Host "PASS $Name" }
function Fail([string]$Name) { Write-Host "FAIL $Name"; $script:failed++ }

$drill = Join-Path $PSScriptRoot 'Poe.Collaboration.Integration.Tests/LivePilotDrill.ps1'
$errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($drill, [ref]$null, [ref]$errors)
if ($errors) { throw "LivePilotDrill.ps1 does not parse: $($errors -join '; ')" }
$assignment = $ast.Find({ param($node) $node -is [Management.Automation.Language.AssignmentStatementAst] -and
    $node.Left -is [Management.Automation.Language.VariableExpressionAst] -and $node.Left.VariablePath.UserPath -eq 'helper' }, $false)
if (-not $assignment) { throw 'LivePilotDrill.ps1 has no $helper assignment' }
$source = $assignment.Right.Expression.Value
$suffix = [guid]::NewGuid().ToString('N').Substring(0, 8)
Add-Type -TypeDefinition ($source.Replace('PoeLiveDrillHASH', "PoeOplockDrill$suffix")) -Language CSharp -IgnoreWarnings
$native = "PoeOplockDrill$suffix.Native" -as [type]

$check = @'
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace PoeOplockCheckHASH
{
    // Holds a read-write-handle oplock on a file through an overlapped handle and never acknowledges a break,
    // as a hostile process running as the seat could. Closing the handle releases the oplock. The buffers the
    // pending request writes into are deliberately never freed, so the kernel never writes into freed memory.
    public sealed class OplockHolder : IDisposable
    {
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool DeviceIoControl(SafeFileHandle device, uint code, IntPtr input, int inputSize, IntPtr output, int outputSize, IntPtr returned, IntPtr overlapped);

        readonly SafeFileHandle handle;
        public readonly int RequestError;

        public OplockHolder(string path) : this(path, 1 | 2 | 4) { }

        public OplockHolder(string path, int level)
        {
            // GENERIC_READ, share read/write/delete, OPEN_EXISTING, FILE_FLAG_OVERLAPPED.
            handle = CreateFileW(path, 0x80000000, 7, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero);
            if (handle.IsInvalid) throw new IOException("the holder could not open the file (error " + Marshal.GetLastWin32Error() + ")");
            IntPtr input = Marshal.AllocHGlobal(12), output = Marshal.AllocHGlobal(24), overlapped = Marshal.AllocHGlobal(64);
            for (int i = 0; i < 64; i++) Marshal.WriteByte(overlapped, i, 0);
            for (int i = 0; i < 24; i++) Marshal.WriteByte(output, i, 0);
            // REQUEST_OPLOCK_INPUT_BUFFER: version 1, length 12, the level asked for (READ 1, HANDLE 2, WRITE 4), flag REQUEST.
            Marshal.WriteInt16(input, 0, 1); Marshal.WriteInt16(input, 2, 12); Marshal.WriteInt32(input, 4, level); Marshal.WriteInt32(input, 8, 1);
            Marshal.WriteInt16(output, 0, 1); Marshal.WriteInt16(output, 2, 24);
            // FSCTL_REQUEST_OPLOCK. A granted oplock leaves the request pending: ERROR_IO_PENDING (997).
            bool done = DeviceIoControl(handle, 0x00090240, input, 12, output, 24, IntPtr.Zero, overlapped);
            RequestError = done ? 0 : Marshal.GetLastWin32Error();
        }

        public void Dispose() { handle.Dispose(); }
    }

    public static class Deadline
    {
        // Runs the read on a pool thread and waits at most ms for it. A read still waiting is reported as
        // STALLED; its thread finishes once the holder closes its handle.
        public static string Read(Func<string, string, int, byte[]> read, string folder, string name, int maxBytes, int ms)
        {
            Task<byte[]> task = Task.Run(() => read(folder, name, maxBytes));
            try
            {
                if (!task.Wait(ms)) return "STALLED";
                return "READ " + task.Result.Length;
            }
            catch (AggregateException e) { return "REFUSED " + e.InnerException.GetBaseException().Message; }
        }
    }
}
'@
Add-Type -TypeDefinition $check.Replace('PoeOplockCheckHASH', "PoeOplockCheck$suffix") -Language CSharp
$holderType = "PoeOplockCheck$suffix.OplockHolder" -as [type]
$deadline = "PoeOplockCheck$suffix.Deadline" -as [type]
$read = [Delegate]::CreateDelegate([Func[string,string,int,byte[]]], $native.GetMethod('ReadNoFollow'))

$edition = $PSVersionTable.PSEdition
$folder = Join-Path ([IO.Path]::GetTempPath()) "poe-oplock-$suffix"
[void][IO.Directory]::CreateDirectory($folder)
$name = 'capture-1.json'
$content = [Text.Encoding]::UTF8.GetBytes('{"Family":"codex"}')
[IO.File]::WriteAllBytes((Join-Path $folder $name), $content)
$holder = $null
try {
    $plain = $deadline::Read($read, $folder, $name, 4096, $DeadlineMs)
    if ($plain -eq "READ $($content.Length)") { Pass "$edition`: a capture nobody holds is read whole" } else { Fail "$edition`: a capture nobody holds was not read: $plain" }

    $holder = $holderType::new((Join-Path $folder $name))
    if ($holder.RequestError -eq 997) { Pass "$edition`: a read-write-handle oplock is held on the capture" }
    else { Fail "$edition`: the oplock was not granted (error $($holder.RequestError)), so this run proves nothing" }

    $clock = [Diagnostics.Stopwatch]::StartNew()
    $held = $deadline::Read($read, $folder, $name, 4096, $DeadlineMs)
    $clock.Stop()
    $seconds = [math]::Round($clock.Elapsed.TotalSeconds, 1)
    if ($held -eq 'STALLED') { Fail "$edition`: the read waited on the oplock for the whole $($DeadlineMs / 1000)-second deadline" }
    elseif ($held -like 'REFUSED *oplock*' -and $clock.ElapsedMilliseconds -lt 5000) { Pass "$edition`: the read of a held capture is refused at once ($seconds s): $($held.Substring(8))" }
    else { Fail "$edition`: the read of a held capture returned '$held' after $seconds s" }

    $holder.Dispose(); $holder = $null
    $released = $deadline::Read($read, $folder, $name, 4096, $DeadlineMs)
    if ($released -eq "READ $($content.Length)") { Pass "$edition`: once the holder closes its handle the capture is read whole" } else { Fail "$edition`: after release the capture was not read: $released" }

    # A read-handle oplock, as an indexer or antivirus may hold, is not broken by a read and must not be refused.
    $holder = [Activator]::CreateInstance($holderType, [object[]]@((Join-Path $folder $name), 3))
    if ($holder.RequestError -ne 997) { Fail "$edition`: the read-handle oplock was not granted (error $($holder.RequestError))" }
    $shared = $deadline::Read($read, $folder, $name, 4096, $DeadlineMs)
    if ($shared -eq "READ $($content.Length)") { Pass "$edition`: a capture under another handle's read-handle oplock is still read whole" } else { Fail "$edition`: a read-handle oplock made the read return '$shared'" }
    $holder.Dispose(); $holder = $null
}
finally {
    if ($holder) { $holder.Dispose() }
    Remove-Item -LiteralPath $folder -Recurse -Force -ErrorAction SilentlyContinue
}
if ($script:failed) { Write-Host "$script:failed check(s) failed"; exit 1 }
Write-Host 'All oplock checks passed'
