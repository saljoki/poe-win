# Runs inside Windows Sandbox, launched by New-SandboxDrill.ps1. Never run it on a real machine.
[CmdletBinding()]
param([ValidateSet('Pilot','Overnight','All')][string]$Drill = 'All')
$ErrorActionPreference = 'Stop'
$out = 'C:\poe\out'
Start-Transcript -LiteralPath (Join-Path $out 'transcript.txt') | Out-Null
$os = Get-CimInstance Win32_OperatingSystem
$result = [ordered]@{
    started = [DateTime]::UtcNow.ToString('o')
    environment = 'windows-sandbox'
    os = [ordered]@{ caption = $os.Caption; version = $os.Version; build = $os.BuildNumber; arch = $env:PROCESSOR_ARCHITECTURE }
    payload_sha256 = $null
    checks = @()
    status = 'fail'
    note = 'Fixture evidence from a disposable Sandbox. Sign-out and reboot are not covered; use tests/Windows11Release.ps1 on a Hyper-V VM.'
}
function Save { $result | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $out 'result.json') -Encoding UTF8 }
function Step([string]$Name, [scriptblock]$Body) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $entry = [ordered]@{ name = $Name; status = 'fail'; seconds = 0; output = '' }
    try {
        $entry.output = (& $Body 2>&1 | Out-String).Trim()
        $entry.status = 'pass'
    } catch {
        $entry.output = ($_ | Out-String).Trim()
    } finally {
        $entry.seconds = [Math]::Round($clock.Elapsed.TotalSeconds, 1)
        $script:result.checks += $entry
        Save
    }
    return $entry.status -eq 'pass'
}
try {
    if ($env:USERNAME -ne 'WDAGUtilityAccount') { throw 'Refusing to run outside Windows Sandbox.' }
    $admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if (-not $admin) { throw 'Sandbox logon command is not elevated.' }
    $work = 'C:\poe\work'
    Copy-Item -LiteralPath 'C:\poe\src' -Destination $work -Recurse -Force
    $result.payload_sha256 = (Get-FileHash -LiteralPath 'C:\poe\payload\PoeWin.exe' -Algorithm SHA256).Hash
    Save
    $ok = Step 'task-ownership' { & "$work\tests\TaskOwnership.ps1" }
    if ($Drill -in 'Pilot','All') {
        $ok = (Step 'pilot-lifecycle' { & "$work\tests\WindowsPilot.ps1" -Payload 'C:\poe\payload' }) -and $ok
    }
    if ($Drill -in 'Overnight','All') {
        $ok = (Step 'overnight-integration' { & "$work\tests\WindowsOvernight.ps1" -Payload 'C:\poe\payload' -StubPayload 'C:\poe\stubs' }) -and $ok
    }
    if ($ok) { $result.status = 'pass' }
} catch {
    $result.checks += [ordered]@{ name = 'harness'; status = 'fail'; seconds = 0; output = ($_ | Out-String).Trim() }
} finally {
    $result.finished = [DateTime]::UtcNow.ToString('o')
    Save
    Stop-Transcript | Out-Null
}
