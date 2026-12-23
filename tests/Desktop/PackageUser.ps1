#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Sha256,
    [Parameter(Mandatory)][string]$Revision,
    [Parameter(Mandatory)][string]$Sid
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
try {
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    if ($identity.User.Value -cne $Sid -or $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Expected the disposable standard account for the packaged Desktop checks.'
    }
} finally { $identity.Dispose() }

# Populate the child environment from the profile loaded for the disposable account.
$env:USERPROFILE = [Environment]::GetFolderPath('UserProfile')
$env:APPDATA = [Environment]::GetFolderPath('ApplicationData')
$env:LOCALAPPDATA = [Environment]::GetFolderPath('LocalApplicationData')
if (!$env:USERPROFILE -or !$env:LOCALAPPDATA) { throw 'The standard account profile is unavailable.' }
$env:TEMP = Join-Path $env:LOCALAPPDATA 'Temp'
$env:TMP = $env:TEMP
[void][IO.Directory]::CreateDirectory($env:TEMP)

# Model the PowerShell 7 client default for this drill and every child, whatever the runner image sets.
$env:PSExecutionPolicyPreference = 'RemoteSigned'
if ((Get-ExecutionPolicy) -ne 'RemoteSigned') { throw 'Expected the RemoteSigned client default for the packaged Desktop checks.' }
$signing = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'signing.json') -Raw | ConvertFrom-Json
$fixtureHost = Join-Path $PSScriptRoot 'Poe.Desktop.Host.Tests.exe'
$installer = Join-Path $PSScriptRoot 'Install-PoeDesktopPackage.ps1'
$policy = Join-Path $PSScriptRoot 'PackagePolicy.ps1'
$appData = Join-Path $env:LOCALAPPDATA 'PoeDesktop'
$downloads = Join-Path $env:USERPROFILE 'Downloads'
[void][IO.Directory]::CreateDirectory($downloads)
# Independent of the archiver and installer.
$inventory = @('BackgroundReview.ps1','Capture.ps1','Desktop.xaml','DesktopDiff.ps1','Poe.Desktop.Host.exe','ReviewBrief.ps1',
    'ReviewDiff.ps1','ReviewSource.ps1','RoundtableTransport.ps1','RoundtableUi.ps1','Start-PoeDesktop.ps1','package.json')

function Install-Candidate([string]$Archive, [string]$Digest, [string]$Name) {
    $target = Join-Path $parent $Name
    & $installer -Archive $Archive -Sha256 $Digest -Revision $Revision -Destination $target | Out-Null
    $names = @(Get-ChildItem -LiteralPath $target -Force -Recurse | ForEach-Object Name)
    if (@($names | Where-Object { $_ -like 'Poe.Desktop.Host.Tests*' -or $_ -like '*.Tests.*' -or $_ -like '*.pdb' -or $_ -like '*.dll' }).Count -or
        $names.Count -ne $inventory.Count -or @($inventory | Where-Object { $_ -cnotin $names }).Count) {
        throw 'The installed Desktop package holds test binaries or differs from the expected inventory.'
    }
    $target
}

function Assert-InstallRefused([string]$Archive, [string]$Digest, [string]$Signer, [string[]]$Failure, [string]$Label) {
    $target = Join-Path $parent 'refused preview'
    try { & $installer -Archive $Archive -Sha256 $Digest -Revision $Revision -Destination $target -SignerSha256 $Signer | Out-Null }
    catch {
        $message = $_.Exception.Message
        if (@($Failure | Where-Object { !$message.Contains($_) }).Count) { throw }
        if ((Test-Path -LiteralPath $target) -or (Get-ChildItem -LiteralPath $parent -Force -Filter '.poe-desktop-*')) {
            throw 'A refused signed install left files behind.'
        }
        Write-Host "REFUSED install of the $Label with a required signer: $message"
        return
    }
    throw "The $Label was installed despite the required signer."
}

function New-DownloadedCopy([string]$Archive, [string]$Name) {
    $copy = Join-Path $downloads $Name
    Copy-Item -LiteralPath $Archive -Destination $copy
    Set-Content -LiteralPath $copy -Stream 'Zone.Identifier' -Value "[ZoneTransfer]`r`nZoneId=3`r`n" -NoNewline
    $copy
}

# The review's verbatim regression: the offline journey dot-sources the installed scripts, so a marked install
# without a trusted signature stops at the first one.
function Assert-JourneyRefused([string]$Directory, [string]$Reason) {
    try { & (Join-Path $PSScriptRoot 'PackagedJourney.ps1') -PackageDirectory $Directory -FixtureHost $fixtureHost }
    catch {
        $message = ($_.Exception.Message -replace '\s+', ' ').Trim()
        if ($message -notmatch 'ReviewSource\.ps1 cannot be loaded' -or !$message.Contains($Reason)) { throw }
        Write-Host "REFUSED packaged journey from the marked install under RemoteSigned: $message"
        return
    }
    throw 'The packaged journey ran from a marked install without a trusted signature.'
}

function Invoke-InstalledHost([string]$Directory, [string[]]$Arguments) {
    $start = [Diagnostics.ProcessStartInfo]::new((Join-Path $Directory 'Poe.Desktop.Host.exe'))
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.WorkingDirectory = $env:USERPROFILE
    $start.RedirectStandardInput = $true
    $start.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $hostProcess = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $hostProcess.StandardOutput.ReadToEndAsync()
        $stderr = $hostProcess.StandardError.ReadToEndAsync()
        $hostProcess.StandardInput.NewLine = "`n"
        $hostProcess.StandardInput.WriteLine('{"op":"status"}')
        $hostProcess.StandardInput.Close()
        if (!$hostProcess.WaitForExit(30000)) { throw 'The installed Desktop host did not exit after EOF.' }
        $null = $stderr.GetAwaiter().GetResult()
        [pscustomobject]@{ ExitCode = $hostProcess.ExitCode; Output = $stdout.GetAwaiter().GetResult() }
    } finally {
        if (!$hostProcess.HasExited) { $hostProcess.Kill($true); $hostProcess.WaitForExit() }
        $hostProcess.Dispose()
    }
}

function Assert-DisabledHost([string]$Directory) {
    $result = Invoke-InstalledHost $Directory @('--session')
    if ($result.ExitCode -ne 0) { throw "The disabled Desktop host exited with code $($result.ExitCode)." }
    $status = $result.Output | ConvertFrom-Json -AsHashtable
    if ($status['ok'] -ne $true -or $status['agents'] -isnot [array] -or $status['agents'].Count -ne 0 -or
        $status['history'] -isnot [array] -or $status['history'].Count -ne 0 -or $null -ne $status['room'] -or
        $null -ne $status['preview']) {
        throw 'Unexpected status from the fresh disabled Desktop host.'
    }
}

& (Join-Path $PSScriptRoot 'PackageChecks.ps1') -ToolsDirectory $PSScriptRoot -Documentation (Join-Path $PSScriptRoot 'desktop-package.md')
$parent = Join-Path $env:LOCALAPPDATA 'Poe Desktop package checks'
[void](New-Item -Path $parent -ItemType Directory)
$archive = Join-Path $PSScriptRoot 'candidate.zip'

& {
    . (Join-Path $PSScriptRoot 'PackageFiles.ps1')
    . (Join-Path $PSScriptRoot 'PackageDelivery.ps1')

    # The disposable profile may have been loaded without Explorer creating its Start Menu yet.
    $null = [Environment]::GetFolderPath('Programs', 'Create')
    $paths = Get-PoeDesktopInstallPaths $Revision
    $signedInstaller = Join-Path $PSScriptRoot $signing.installer.file
    if ((Get-FileHash -LiteralPath $signedInstaller -Algorithm SHA256).Hash -ine $signing.installer.sha256) {
        throw 'The detached installer changed during staging.'
    }
    $downloadedInstaller = New-DownloadedCopy $signedInstaller $signing.installer.file
    $zone = Get-PoeDesktopZone $downloadedInstaller
    function Assert-DetachedInstallerRefused([string]$Path, [string]$Reason) {
        try { & $Path -Archive $archive | Out-Null }
        catch {
            if (!$_.Exception.Message.Contains($Reason) -or (Test-Path -LiteralPath $paths.Destination) -or
                (Test-Path -LiteralPath $paths.Shortcut)) { throw }
            return
        }
        throw 'The detached installer accepted a publisher the disposable account does not trust.'
    }
    Assert-DetachedInstallerRefused $signedInstaller 'Windows does not trust the Desktop installer signature'
    Assert-DetachedInstallerRefused $downloadedInstaller 'root certificate which is not trusted'
    if ((Get-PoeDesktopZone $downloadedInstaller) -cne $zone) { throw 'The installer lost its download-zone mark.' }
    Write-Host 'PASS detached installer refused the untrusted publisher both before installation and under RemoteSigned'

    # Exercise the shared per-user install and removal actions with the local unsigned fixture. The detached
    # entry requires trusted signing before reaching these actions, as shown by the refusal checks above.
    $installed = Install-PoeDesktopForUser $paths $archive $Sha256 $Revision '' $zone
    try {
        if ($installed.Destination -cne $paths.Destination -or $installed.Shortcut -cne $paths.Shortcut -or
            (Get-PoeDesktopZone (Join-Path $paths.Destination 'Start-PoeDesktop.ps1')) -cne $zone) {
            throw 'The per-user install did not register the expected paths and retain the installer download mark.'
        }
        $shell = New-Object -ComObject WScript.Shell
        $link = $shell.CreateShortcut($paths.Shortcut)
        $expected = '-NoProfile -STA -File "' + (Join-Path $paths.Destination 'Start-PoeDesktop.ps1') + '"'
        $expectedTarget = if ((Split-Path (Split-Path $PSHOME) -Leaf) -ieq 'WindowsApps') {
            Join-Path $env:LOCALAPPDATA 'Microsoft\WindowsApps\Microsoft.PowerShell_8wekyb3d8bbwe\pwsh.exe'
        } else { Join-Path $PSHOME 'pwsh.exe' }
        if ($link.TargetPath -ine $expectedTarget -or $link.Arguments -cne $expected -or
            $link.WorkingDirectory -ine $paths.Destination) {
            throw 'The per-user Start Menu shortcut points to the wrong launch.'
        }
        $failure = ''
        try { Install-PoeDesktopForUser $paths $archive $Sha256 $Revision '' $null | Out-Null }
        catch { $failure = $_.Exception.Message }
        if (!$failure.Contains('already has a Start Menu entry')) { throw 'A duplicate per-user install was not refused.' }

        # Model a shortcut left behind by an older PowerShell installation.
        $oldTarget = Join-Path $parent 'previous powershell\pwsh.exe'
        [void][IO.Directory]::CreateDirectory((Split-Path $oldTarget))
        Copy-Item -LiteralPath (Join-Path $PSHOME 'pwsh.exe') -Destination $oldTarget
        $link.TargetPath = $oldTarget
        $link.Arguments = $expected + ' -CheckLayout'
        $link.Save()
        try {
            $failure = ''
            try { Remove-PoeDesktopInstallation $paths }
            catch { $failure = $_.Exception.Message }
            if (!$failure.Contains('The Start Menu entry changed') -or !(Test-Path -LiteralPath $paths.Shortcut) -or
                !(Test-Path -LiteralPath (Join-Path $paths.Destination 'Poe.Desktop.Host.exe'))) {
                throw 'Removal did not refuse the changed shortcut arguments and retain the installation.'
            }
        } finally {
            $link.Arguments = $expected
            $link.Save()
        }
        $saved = $shell.CreateShortcut($paths.Shortcut)
        if ($saved.TargetPath -ine $oldTarget) { throw 'The previous PowerShell path was not recorded in the shortcut.' }
    } finally { Remove-PoeDesktopInstallation $paths }
    if ((Test-Path -LiteralPath $paths.Destination) -or (Test-Path -LiteralPath $paths.Shortcut)) {
        throw 'Per-user removal left an installation or shortcut.'
    }
    Write-Host 'PASS per-user installation, download-mark fallback, Start Menu registration, duplicate refusal, and removal after a PowerShell path change'
}
$destination = Install-Candidate $archive $Sha256 'installed preview'
Write-Host 'PASS installed inventory holds no test binaries'

# Before the first production --session use, the installed host must refuse every fixture switch and leave no state.
if (Test-Path -LiteralPath $appData) { throw 'Expected no Desktop app data before the first production host start.' }
$probe = [IO.Directory]::CreateTempSubdirectory('poe-fixture-probe-').FullName
$switches = @(
    , [string[]]@()
    , [string[]]@('--fixture-session', $probe, 'normal')
    , [string[]]@('--stand-in', 'Claude')
    , [string[]]@('--session', '--fixture-session', $probe, 'normal')
    , [string[]]@('--session', '--stand-in', 'Claude')
)
foreach ($arguments in $switches) {
    $result = Invoke-InstalledHost $destination $arguments
    if ($result.ExitCode -ne 2 -or $result.Output -or (Test-Path -LiteralPath $appData) -or (Get-ChildItem -LiteralPath $probe -Force)) {
        throw "The installed Desktop host accepted '$($arguments -join ' ')' (exit $($result.ExitCode)) or created state."
    }
}
Write-Host "PASS installed production host refused $($switches.Count) fixture argument sets with exit 2 and no app data"

Push-Location -LiteralPath $env:USERPROFILE
try {
    # The unmarked candidate runs under the client default: documented launch, WPF layout and the Capture.ps1 child.
    & $policy -PackageDirectory $destination -ReferenceDirectory $destination -FixtureHost $fixtureHost -Expect Runs
    Assert-DisabledHost $destination
    Write-Host 'PASS installed WPF layout and disabled production host under a standard Windows account'

    & (Join-Path $PSScriptRoot 'PackagedJourney.ps1') -PackageDirectory $destination -FixtureHost $fixtureHost
    # The installed window's own controls, with real Git, the production host and then the fixture host's stand-ins.
    & (Join-Path $PSHOME 'pwsh.exe') -NoLogo -NoProfile -NonInteractive -STA -File (Join-Path $PSScriptRoot 'PackagedWindow.ps1') `
        -PackageDirectory $destination -FixtureHost $fixtureHost
    if ($LASTEXITCODE) { throw "The installed window drill failed ($LASTEXITCODE)." }

    # MakeAppx-unpacked files only. No registration, trusted root or Store identity on the runner.
    $storeLayout = Join-Path $PSScriptRoot 'Store layout'
    $storeManifest = Get-Content -LiteralPath (Join-Path $storeLayout 'package.json') -Raw | ConvertFrom-Json
    if ($storeManifest.revision -cne $Revision) { throw 'The MSIX has a different source revision.' }
    foreach ($file in $inventory | Where-Object { $_ -ne 'package.json' }) {
        if ((Get-FileHash -LiteralPath (Join-Path $storeLayout $file)).Hash -ine $storeManifest.files.$file) {
            throw "MSIX unpack changed $file."
        }
    }
    foreach ($case in @(@{ Argument = '--check-layout'; Exit = 0 }, @{ Argument = '--fixture-session'; Exit = 2 })) {
        $info = [Diagnostics.ProcessStartInfo]::new((Join-Path $storeLayout 'PoeDesktop.exe'))
        $info.UseShellExecute = $false
        $info.WorkingDirectory = $env:USERPROFILE
        $info.ArgumentList.Add($case.Argument)
        $launcher = [Diagnostics.Process]::Start($info)
        try {
            if (!$launcher.WaitForExit(60000)) { $launcher.Kill($true); throw 'Store launcher timed out.' }
            if ($launcher.ExitCode -ne $case.Exit) { throw "Store launcher $($case.Argument) exited $($launcher.ExitCode)." }
        } finally { $launcher.Dispose() }
    }
    $before = (Get-FileHash -LiteralPath (Join-Path $appData 'Rooms/rooms.sqlite')).Hash
    $denied = Invoke-InstalledHost $storeLayout @('--session')
    if ($denied.ExitCode -ne 4 -or $denied.Output) { throw 'An unregistered Store host accepted session traffic.' }
    & (Join-Path $PSHOME 'pwsh.exe') -NoLogo -NoProfile -NonInteractive -STA -File (Join-Path $PSScriptRoot 'PackagedWindow.ps1') `
        -PackageDirectory $storeLayout -FixtureHost $fixtureHost -UnregisteredStore
    if ($LASTEXITCODE) { throw "The unpacked Store window drill failed ($LASTEXITCODE)." }
    if ((Get-FileHash -LiteralPath (Join-Path $appData 'Rooms/rooms.sqlite')).Hash -cne $before) {
        throw 'The unregistered Store fixture changed ZIP history.'
    }
    Write-Host 'PASS unpacked MSIX launcher, Git, missing identity refusal, unchanged ZIP history, stand-in review and history'

    # Use Windows PowerShell for the inbox Appx module in this disposable profile.
    & (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe') -NoProfile -NonInteractive -File `
        (Join-Path $PSScriptRoot 'StoreRegistration.ps1') -Sid $Sid
    if ($LASTEXITCODE) { throw 'The registered desktop package check failed.' }
    if ((Get-FileHash -LiteralPath (Join-Path $appData 'Rooms/rooms.sqlite')).Hash -cne $before) {
        throw 'The registered Store fixture changed ZIP history.'
    }

    # A downloaded candidate keeps its Internet-zone mark, so RemoteSigned refuses the unsigned scripts. This is
    # the intended outcome until signed delivery is approved. Nothing in the supported path unblocks or bypasses it.
    $downloaded = Install-Candidate (New-DownloadedCopy $archive 'candidate.zip') $Sha256 'downloaded preview'
    & $policy -PackageDirectory $downloaded -ReferenceDirectory $destination -FixtureHost $fixtureHost -Expect NotSigned
    Assert-JourneyRefused $downloaded 'is not digitally signed'
    Remove-Item -LiteralPath $downloaded -Recurse

    # Throwaway-signed candidate: the signatures are intact and from the supplied certificate, the signed host and
    # scripts still run when unmarked, and nothing trusts the certificate on this machine.
    $signed = Install-Candidate (Join-Path $PSScriptRoot $signing.signed.file) $signing.signed.sha256 'signed preview'
    foreach ($name in @($inventory | Where-Object { $_ -like '*.ps1' -or $_ -like '*.exe' })) {
        $signature = Get-AuthenticodeSignature -LiteralPath (Join-Path $signed $name)
        if (!$signature.SignerCertificate -or [string]$signature.Status -cne 'UnknownError' -or
            [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($signature.SignerCertificate.RawData)) -ne $signing.signerSha256) {
            throw "Unexpected signature on the installed $name."
        }
    }
    Assert-DisabledHost $signed
    & $policy -PackageDirectory $signed -ReferenceDirectory $destination -FixtureHost $fixtureHost -Expect Runs
    Remove-Item -LiteralPath $signed -Recurse
    Write-Host 'PASS throwaway-signed host and scripts run unmarked, with intact signatures from the supplied certificate'

    $pin = $signing.signerSha256
    Assert-InstallRefused (Join-Path $PSScriptRoot $signing.signed.file) $signing.signed.sha256 $pin @(
        'Windows does not trust the Desktop package signature on BackgroundReview.ps1', 'root certificate which is not trusted') 'untrusted signed candidate'
    Assert-InstallRefused $archive $Sha256 $pin @('BackgroundReview.ps1 is not signed') 'unsigned candidate'
    Assert-InstallRefused (Join-Path $PSScriptRoot $signing.tampered.file) $signing.tampered.sha256 $pin @(
        'Capture.ps1 changed after it was signed') 'candidate with a script changed after signing'
    Assert-InstallRefused (Join-Path $PSScriptRoot $signing.mixed.file) $signing.mixed.sha256 $pin @(
        'Capture.ps1 is signed by a different publisher') 'candidate with one script from another signer'
    Assert-InstallRefused (Join-Path $PSScriptRoot $signing.signed.file) $signing.signed.sha256 $signing.otherSignerSha256 @(
        'BackgroundReview.ps1 is signed by a different publisher') 'signed candidate pinned to another signer'

    # The marked, untrusted-signed download is refused for the untrusted root, not for a changed script.
    $signedDownload = Install-Candidate (New-DownloadedCopy (Join-Path $PSScriptRoot $signing.signed.file) 'signed.zip') $signing.signed.sha256 'signed download'
    & $policy -PackageDirectory $signedDownload -ReferenceDirectory $destination -FixtureHost $fixtureHost -Expect Untrusted
    Assert-JourneyRefused $signedDownload 'terminated in a root certificate which is not trusted'
    Remove-Item -LiteralPath $signedDownload -Recurse

    Remove-Item -LiteralPath $destination -Recurse
    if (Test-Path -LiteralPath $destination) { throw 'The standard account could not remove the installed Desktop package.' }
    $null = Install-Candidate $archive $Sha256 'installed preview'
    if (!(Test-Path -LiteralPath (Join-Path $destination 'Poe.Desktop.Host.exe') -PathType Leaf)) { throw 'The standard account could not reinstall the verified Desktop package.' }
    Remove-Item -LiteralPath $destination -Recurse
    Write-Host 'PASS per-user package removal and verified reinstall'
} finally { Pop-Location }
