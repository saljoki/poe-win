#Requires -Version 5.1
# Runs the native Windows drills inside a throwaway Windows Sandbox on this machine.
# Publishes self-contained payloads, writes a .wsb configuration and launches it.
# Nothing is installed on the host. Evidence lands in -Evidence, outside the checkout.
[CmdletBinding()]
param(
    [string]$Evidence = (Join-Path $env:USERPROFILE 'PoeWin-sandbox-evidence'),
    [ValidateSet('Pilot','Overnight','WhatsApp','Live','All')][string]$Drill = 'All',
    [switch]$NoLaunch
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repo = (Resolve-Path (Split-Path $PSScriptRoot)).ProviderPath
$sandbox = Join-Path ([Environment]::SystemDirectory) 'WindowsSandbox.exe'
if (-not $NoLaunch -and -not [IO.File]::Exists($sandbox)) {
    throw 'Windows Sandbox is not enabled. Enable "Windows Sandbox" in Windows Features (Windows 11 Pro), reboot, then rerun.'
}
if ($Evidence.StartsWith($repo, [StringComparison]::OrdinalIgnoreCase)) { throw 'Keep evidence outside the checkout.' }
$stamp = [DateTime]::Now.ToString('yyyyMMdd-HHmmss')
$runDir = Join-Path $Evidence $stamp
$payload = Join-Path $runDir 'payload'
$stubs = Join-Path $runDir 'stubs'
$out = Join-Path $runDir 'out'
foreach ($d in @($payload, $stubs, $out)) { [IO.Directory]::CreateDirectory($d) | Out-Null }

& dotnet publish (Join-Path $repo 'src\PoeWin') -c Release -r win-x64 -o $payload
if ($LASTEXITCODE) { throw 'Publishing PoeWin failed.' }
& dotnet publish (Join-Path $repo 'tests\PoeWin.Tests') -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o $stubs
if ($LASTEXITCODE) { throw 'Publishing offline stubs failed.' }

function Escape([string]$s) { [Security.SecurityElement]::Escape($s) }
$command = 'powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\poe\src\tests\SandboxDrill.ps1 -Drill ' + $Drill
$wsb = @"
<Configuration>
  <Networking>Disable</Networking>
  <ClipboardRedirection>Disable</ClipboardRedirection>
  <PrinterRedirection>Disable</PrinterRedirection>
  <AudioInput>Disable</AudioInput>
  <VideoInput>Disable</VideoInput>
  <MemoryInMB>4096</MemoryInMB>
  <MappedFolders>
    <MappedFolder><HostFolder>$(Escape $repo)</HostFolder><SandboxFolder>C:\poe\src</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
    <MappedFolder><HostFolder>$(Escape $payload)</HostFolder><SandboxFolder>C:\poe\payload</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
    <MappedFolder><HostFolder>$(Escape $stubs)</HostFolder><SandboxFolder>C:\poe\stubs</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
    <MappedFolder><HostFolder>$(Escape $out)</HostFolder><SandboxFolder>C:\poe\out</SandboxFolder><ReadOnly>false</ReadOnly></MappedFolder>
  </MappedFolders>
  <LogonCommand><Command>$(Escape $command)</Command></LogonCommand>
</Configuration>
"@
$wsbPath = Join-Path $runDir 'poe-drill.wsb'
[IO.File]::WriteAllText($wsbPath, $wsb)
Write-Output "Sandbox configuration: $wsbPath"
Write-Output "Evidence will be written to: $out (result.json, transcript.txt)"
if (-not $NoLaunch) {
    Start-Process -FilePath $sandbox -ArgumentList ('"{0}"' -f $wsbPath)
    Write-Output 'Sandbox launched. Wait for result.json, then close the Sandbox window to discard it.'
}
