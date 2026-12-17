#Requires -Version 7.4
# Runs an installed Desktop package under the PowerShell 7 client default, RemoteSigned, as an ordinary account.
# Exercises the documented launch with -CheckLayout, each installed script as the host starts its child, and
# Capture.ps1 through the separately built fixture host. Never relaxes the policy or removes a download mark.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackageDirectory,
    # An unmarked install of the same scripts. It builds the brief and is the control for the Capture.ps1 child.
    [Parameter(Mandatory)][string]$ReferenceDirectory,
    [Parameter(Mandatory)][string]$FixtureHost,
    [Parameter(Mandatory)][ValidateSet('Runs', 'NotSigned', 'Untrusted')][string]$Expect
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if (!$IsWindows -or $env:PSExecutionPolicyPreference -cne 'RemoteSigned' -or (Get-ExecutionPolicy) -ne 'RemoteSigned') {
    throw 'Run the Desktop policy checks on Windows with the RemoteSigned client default for this process and its children.'
}
$package = (Resolve-Path -LiteralPath $PackageDirectory).ProviderPath
$reference = (Resolve-Path -LiteralPath $ReferenceDirectory).ProviderPath
$fixture = Get-Item -LiteralPath $FixtureHost
if ($fixture.Name -cne 'Poe.Desktop.Host.Tests.exe') { throw 'Expected the separately built test host.' }
$pwsh = Join-Path $PSHOME 'pwsh.exe'
$scripts = @('BackgroundReview.ps1', 'Capture.ps1', 'DesktopDiff.ps1', 'ReviewBrief.ps1', 'ReviewDiff.ps1', 'ReviewSource.ps1',
    'RoundtableTransport.ps1', 'RoundtableUi.ps1', 'Start-PoeDesktop.ps1')
$refusal = @{ NotSigned = 'is not digitally signed'; Untrusted = 'terminated in a root certificate which is not trusted' }
$unavailable = 'The snapshot or a reviewer is unavailable. Refresh and check the selection.'

function Get-ZoneText([string]$Path) {
    if (Get-Item -LiteralPath $Path -Stream '*' | Where-Object Stream -ceq 'Zone.Identifier') {
        Get-Content -LiteralPath $Path -Stream 'Zone.Identifier' -Raw
    }
}

function Invoke-PolicyProbe([string[]]$Arguments) {
    $info = [Diagnostics.ProcessStartInfo]::new($pwsh)
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.WorkingDirectory = $env:USERPROFILE
    $info.RedirectStandardInput = $info.RedirectStandardOutput = $info.RedirectStandardError = $true
    $process = [Diagnostics.Process]::Start($info)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        # A closed input makes any unexpected prompt fail instead of waiting.
        $process.StandardInput.Close()
        if (!$process.WaitForExit(120000)) { throw 'A PowerShell policy probe timed out.' }
        $text = $stdout.GetAwaiter().GetResult() + "`n" + $stderr.GetAwaiter().GetResult()
        [pscustomobject]@{ ExitCode = $process.ExitCode; Text = ($text -replace '\e\[[0-9;]*m', '' -replace '\s+', ' ').Trim() }
    } finally {
        if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit() }
        $process.Dispose()
    }
}

function Assert-PolicyRefusal($Probe, [string]$Name, [string]$Label) {
    $loaded = [regex]::Escape($Name) + ' cannot be loaded'
    if ($Probe.ExitCode -eq 0 -or $Probe.Text -notmatch $loaded -or !$Probe.Text.Contains($refusal[$Expect]) -or
        $Probe.Text.Contains('hash of the file does not match')) {
        throw "Expected PowerShell to refuse $Name ($Expect). Exit $($Probe.ExitCode): $($Probe.Text)"
    }
    Write-Host "REFUSED $Label under RemoteSigned (exit $($Probe.ExitCode)): $($Probe.Text)"
}

# Every installed file must carry the expected mark, or the refusal checks would prove nothing.
foreach ($file in Get-ChildItem -LiteralPath $package -File -Force) {
    $zone = Get-ZoneText $file.FullName
    if ($Expect -eq 'Runs' ? $null -ne $zone : $zone -notmatch '(?m)^ZoneId=3\r?$') {
        throw "Unexpected download-zone mark on the installed $($file.Name) for the $Expect checks."
    }
}
foreach ($name in $scripts) {
    if ([IO.File]::ReadAllText((Join-Path $package $name)) -cmatch 'ExecutionPolicy|Unblock-File|Bypass|Unrestricted') {
        throw "The installed $name relaxes the execution policy."
    }
}

# The documented launch, verbatim apart from the explicit client policy and the layout switch.
$launch = Invoke-PolicyProbe @('-NoProfile', '-ExecutionPolicy', 'RemoteSigned', '-STA', '-File',
    (Join-Path $package 'Start-PoeDesktop.ps1'), '-CheckLayout')
if ($Expect -eq 'Runs') {
    if ($launch.ExitCode -ne 0) { throw "The documented launch failed under RemoteSigned. Exit $($launch.ExitCode): $($launch.Text)" }
    Write-Host 'PASS documented launch loads the installed WPF layout under RemoteSigned'
} else {
    Assert-PolicyRefusal $launch 'Start-PoeDesktop.ps1' 'documented launch'
    # The host starts Capture.ps1 with these arguments and the inherited process policy. Check every script the
    # same way, because the launcher dot-sources most of them and a refusal stops before any script runs.
    foreach ($name in $scripts) {
        $probe = Invoke-PolicyProbe @('-NoLogo', '-NoProfile', '-NonInteractive', '-File', (Join-Path $package $name))
        Assert-PolicyRefusal $probe $name "installed $name as a child"
    }
}

$root = [IO.Directory]::CreateTempSubdirectory('Poe desktop policy ')
try {
    $repo = $root.CreateSubdirectory('project').FullName
    function Invoke-RepoGit {
        & git -C $repo -c commit.gpgsign=false -c user.name=Fixture -c user.email=fixture@example.invalid @args
        if ($LASTEXITCODE) { throw 'Disposable Git setup failed.' }
    }
    Invoke-RepoGit init -q
    Invoke-RepoGit config core.autocrlf false
    $file = Join-Path $repo 'limit.cs'
    [IO.File]::WriteAllText($file, "return x < 16;`n")
    Invoke-RepoGit add -- limit.cs
    Invoke-RepoGit commit -qm 'Baseline'
    [IO.File]::WriteAllText($file, "return x <= 16;`n")
    Invoke-RepoGit add -- limit.cs
    . (Join-Path $reference 'ReviewSource.ps1')
    . (Join-Path $reference 'ReviewBrief.ps1')
    $focus = 'Check the boundary at 16'
    $context = (New-PoeReviewBrief -Source (Get-PoeReviewSource -Repository $repo -Scope Staged) -Focus $focus).Text

    # Stage the fixture host beside one copy of the capture scripts, keeping any download mark they carry.
    function Invoke-CapturePreview([string]$From, [string]$Label) {
        $stage = $root.CreateSubdirectory("$Label host").FullName
        Copy-Item -LiteralPath $fixture.FullName -Destination $stage
        foreach ($name in 'Capture.ps1', 'ReviewSource.ps1', 'ReviewBrief.ps1') {
            $source = Join-Path $From $name
            $target = Join-Path $stage $name
            [IO.File]::Copy($source, $target)
            $zone = Get-ZoneText $source
            if ($zone) { Set-Content -LiteralPath $target -Stream 'Zone.Identifier' -Value $zone -NoNewline }
            if ((Get-ZoneText $target) -cne $zone) { throw 'The capture stage did not keep the download-zone mark.' }
        }
        $info = [Diagnostics.ProcessStartInfo]::new((Join-Path $stage $fixture.Name))
        $info.WorkingDirectory = $stage
        $info.UseShellExecute = $false
        $info.CreateNoWindow = $true
        $info.RedirectStandardInput = $info.RedirectStandardOutput = $true
        $info.StandardInputEncoding = $info.StandardOutputEncoding = [Text.UTF8Encoding]::new($false, $true)
        $info.Environment['POE_DESKTOP_PWSH'] = $pwsh
        if ($info.Environment['PSExecutionPolicyPreference'] -cne 'RemoteSigned') { throw 'The host would not inherit RemoteSigned.' }
        foreach ($argument in '--fixture-session', $root.CreateSubdirectory("$Label rooms").FullName, 'normal') {
            $info.ArgumentList.Add($argument)
        }
        $client = [Diagnostics.Process]::Start($info)
        try {
            function Send-Request([hashtable]$Request) {
                $client.StandardInput.WriteLine((ConvertTo-Json -Compress -Depth 6 -InputObject $Request))
                $read = $client.StandardOutput.ReadLineAsync()
                if (!$read.Wait(60000) -or !$read.Result) { throw 'Timed out waiting for the fixture host.' }
                ConvertFrom-Json -InputObject $read.Result
            }
            $status = Send-Request @{ op = 'status' }
            $reply = Send-Request @{ op = 'preview'; repository = $repo; scope = 'Staged'; agents = @($status.agents.id); context = $context; focus = $focus }
            $client.StandardInput.Close()
            if (!$client.WaitForExit(10000) -or $client.ExitCode -ne 0) { throw 'The fixture host failed to shut down.' }
            $reply
        } finally {
            if (!$client.HasExited) { $client.Kill($true); $client.WaitForExit() }
            $client.Dispose()
        }
    }

    $preview = Invoke-CapturePreview $package 'package'
    if ($Expect -eq 'Runs') {
        if ($preview.ok -ne $true -or $preview.preview.context -cne $context) { throw 'The installed Capture.ps1 did not run as the host child.' }
        Write-Host 'PASS installed Capture.ps1 runs as the host child under RemoteSigned'
    } else {
        $control = Invoke-CapturePreview $reference 'control'
        if ($preview.ok -ne $false -or $preview.error -cne $unavailable -or $control.ok -ne $true -or $control.preview.context -cne $context) {
            throw 'Expected only the marked Capture.ps1 to be refused as the host child.'
        }
        Write-Host "REFUSED marked Capture.ps1 as the host child under RemoteSigned, shown to the operator as: $unavailable"
        Write-Host 'PASS the same request succeeds with the unmarked Capture.ps1'
    }
} finally { Remove-Item -LiteralPath $root.FullName -Recurse -Force }
