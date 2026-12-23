#Requires -Version 7.4
[CmdletBinding()]
param(
    [string]$ToolsDirectory = (Join-Path $PSScriptRoot '../../tools/Desktop'),
    [string]$Documentation = (Join-Path $PSScriptRoot '../../docs/collaboration/desktop-package.md')
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# Keep the expected inventory independent of the archiver and installer.
$names = @('BackgroundReview.ps1','Capture.ps1','Desktop.xaml','DesktopDiff.ps1','Poe.Desktop.Host.exe',
    'ReviewBrief.ps1','ReviewDiff.ps1','ReviewSource.ps1','RoundtableTransport.ps1','RoundtableUi.ps1','Start-PoeDesktop.ps1')
$revision = 'b' * 40
$installer = Join-Path $ToolsDirectory 'Install-PoeDesktopPackage.ps1'
$localRoot = if ($IsWindows) { [Environment]::GetFolderPath('LocalApplicationData') } else { [IO.Path]::GetTempPath() }
$root = Join-Path $localRoot ('PoeDesktopPackageChecks-' + [guid]::NewGuid().ToString('N'))
[void](New-Item -Path $root -ItemType Directory)
$encoding = [Text.UTF8Encoding]::new($false)
$files = [ordered]@{}
$hashes = [ordered]@{}
foreach ($name in $names) {
    $files[$name] = "Placeholder bytes only for $name."
    $hashes[$name] = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($encoding.GetBytes($files[$name]))).ToLowerInvariant()
}
$manifest = [ordered]@{ schemaVersion = 1; runtime = 'win-x64'; revision = $revision; files = $hashes }
$manifestJson = $manifest | ConvertTo-Json -Depth 3 -Compress

function Add-PackageTestEntry($Zip, [string]$Name, [string]$Text, [int]$Attributes) {
    $entry = $Zip.CreateEntry($Name)
    $entry.ExternalAttributes = $Attributes
    $writer = [IO.StreamWriter]::new($entry.Open(), $encoding)
    try { $writer.Write($Text) }
    finally { $writer.Dispose() }
}

function New-PackageTestArchive {
    param([string]$Json = $manifestJson, [string]$Extra, [string]$Skip, [string]$Tamper, [int]$Attributes)
    $file = Join-Path $root ([guid]::NewGuid().ToString('N') + '.zip')
    $zip = [IO.Compression.ZipFile]::Open($file, 'Create')
    try {
        foreach ($name in $names) {
            if ($name -ceq $Skip) { continue }
            $text = if ($name -ceq $Tamper) { 'Altered placeholder bytes' } else { $files[$name] }
            Add-PackageTestEntry $zip $name $text $Attributes
        }
        Add-PackageTestEntry $zip 'package.json' $Json 0
        if ($Extra) { Add-PackageTestEntry $zip $Extra 'Unexpected bytes' 0 }
    } finally { $zip.Dispose() }
    $file
}

function Assert-PackageRefused([string]$Archive, [string]$Failure, [string]$Sha256, [string]$Target = (Join-Path $root 'refused'), [string]$Signer) {
    if (!$Sha256) { $Sha256 = (Get-FileHash -LiteralPath $Archive -Algorithm SHA256).Hash }
    $signerArgument = if ($Signer) { @{ SignerSha256 = $Signer } } else { @{} }
    try { & $installer -Archive $Archive -Sha256 $Sha256 -Revision $revision -Destination $Target @signerArgument | Out-Null }
    catch {
        if ($_.Exception.Message -notlike "*$Failure*") { throw }
        if ((Test-Path -LiteralPath $Target) -and $Failure -ne 'fresh Desktop package destination') { throw 'Refusal left a destination.' }
        if (Get-ChildItem -LiteralPath $root -Force -Filter '.poe-desktop-*') { throw 'Refusal left a partial staging directory.' }
        return
    }
    throw "Invalid package was accepted. Expected $Failure."
}

try {
    $candidate = New-PackageTestArchive
    $sha256 = (Get-FileHash -LiteralPath $candidate -Algorithm SHA256).Hash
    $destination = Join-Path $root 'Poe Desktop preview with spaces'
    if ($IsWindows) {
        $zone = "[ZoneTransfer]`r`nZoneId=3`r`n"
        Set-Content -LiteralPath $candidate -Stream 'Zone.Identifier' -Value $zone -NoNewline
    }
    $installed = & $installer -Archive $candidate -Sha256 $sha256 -Revision $revision -Destination $destination
    if ($installed.FullName -cne $destination) { throw 'The verifier returned the wrong installation directory.' }
    $items = @(Get-ChildItem -LiteralPath $destination -Force)
    if ($items.Count -ne ($names.Count + 1)) { throw 'The verifier installed unexpected files.' }
    foreach ($name in $names) {
        $file = Join-Path $destination $name
        if ([IO.File]::ReadAllText($file) -cne $files[$name]) { throw 'The verifier extracted incorrect bytes.' }
        if ($IsWindows -and (Get-Content -LiteralPath $file -Stream 'Zone.Identifier' -Raw) -cne $zone) {
            throw 'The verifier removed a download-zone mark.'
        }
    }
    Assert-PackageRefused $candidate 'fresh Desktop package destination' $sha256 $destination
    if ([IO.File]::ReadAllText((Join-Path $destination 'Start-PoeDesktop.ps1')) -cne $files['Start-PoeDesktop.ps1']) { throw 'A rerun changed the first installation.' }
    Assert-PackageRefused $candidate 'archive SHA-256 mismatch' ('0' * 64)
    Assert-PackageRefused (New-PackageTestArchive -Tamper 'Poe.Desktop.Host.exe') 'file SHA-256 mismatch'
    Assert-PackageRefused (New-PackageTestArchive -Tamper 'RoundtableTransport.ps1') 'file SHA-256 mismatch'
    Assert-PackageRefused (New-PackageTestArchive -Skip 'Desktop.xaml') 'missing a required file'
    foreach ($extra in @('FixtureHost.exe','secrets.json','../escaped.ps1','sub/extra','C:\extra','Start-PoeDesktop.ps1:extra',
            'Start-PoeDesktop.ps1','start-poedesktop.ps1','package.json')) {
        Assert-PackageRefused (New-PackageTestArchive -Extra $extra) 'unexpected or duplicate file name'
    }
    Assert-PackageRefused (New-PackageTestArchive -Attributes -1610612736) 'invalid attributes or size'
    Assert-PackageRefused (New-PackageTestArchive -Json (' ' * 16385)) 'invalid attributes or size'
    Assert-PackageRefused (New-PackageTestArchive -Json $manifestJson.Replace('win-x64','win-arm64')) 'required schema, runtime and revision'
    Assert-PackageRefused (New-PackageTestArchive -Json $manifestJson.Replace($revision, ('c' * 40))) 'required schema, runtime and revision'
    Assert-PackageRefused (New-PackageTestArchive -Json $manifestJson.Replace('"schemaVersion":1','"schemaVersion":2')) 'required schema, runtime and revision'
    Assert-PackageRefused (New-PackageTestArchive -Json $manifestJson.Replace('"schemaVersion":1','"schemaVersion":0,"schemaVersion":1')) 'duplicate file name'
    Assert-PackageRefused (New-PackageTestArchive -Json $manifestJson.Replace('"files":{','"files":{"extra":"bad",')) 'unexpected or duplicate file name'
    Assert-PackageRefused (New-PackageTestArchive -Json $manifestJson.Replace('Desktop.xaml','desktop.xaml')) 'unexpected or duplicate file name'
    Assert-PackageRefused (New-PackageTestArchive -Json $manifestJson.Replace($hashes['Desktop.xaml'],'not-a-sha256')) 'invalid file SHA-256'
    Assert-PackageRefused $candidate 'existing directory' $sha256 (Join-Path $root 'missing/target')
    if (!$IsWindows) {
        $redirect = Join-Path $root 'redirect'
        [void](New-Item -Path $redirect -ItemType SymbolicLink -Target $destination)
        Assert-PackageRefused $candidate 'linked ancestors' $sha256 (Join-Path $redirect 'target')
    }
    if (Test-Path -LiteralPath (Join-Path $root 'escaped.ps1')) { throw 'An archive entry escaped the install directory.' }
    # A required signer refuses the unsigned placeholders, and the check needs Windows' Authenticode support.
    Assert-PackageRefused $candidate $(if ($IsWindows) { 'BackgroundReview.ps1 is not signed' } else { 'requires Windows' }) $sha256 -Signer ('a' * 64)

    & {
        . (Join-Path $ToolsDirectory 'PackageFiles.ps1')
        . (Join-Path $ToolsDirectory 'PackageDelivery.ps1')
        . (Join-Path $ToolsDirectory 'PackageInstallerBuilder.ps1')
        $installPin = 'd' * 64
        $standalone = Join-Path $root "Install-PoeDesktop-preview-win-x64-$revision.ps1"
        New-PoeDesktopInstaller $standalone $sha256 $revision $installPin
        $standaloneText = [IO.File]::ReadAllText($standalone).Replace("`r`n", "`n")
        foreach ($source in 'PackageFiles.ps1', 'PackageDelivery.ps1') {
            $helpers = [IO.File]::ReadAllText((Join-Path $ToolsDirectory $source)).Replace("`r`n", "`n")
            if (!$standaloneText.Contains($helpers)) { throw "The detached installer differs from the shared $source helpers." }
        }
        foreach ($pin in $sha256, $revision, $installPin) {
            if (!$standaloneText.Contains("'$pin'")) { throw 'The detached installer lost a release pin.' }
        }
        $tokens = $null
        $errors = $null
        $null = [Management.Automation.Language.Parser]::ParseFile($standalone, [ref]$tokens, [ref]$errors)
        if ($errors) { throw "The detached installer failed to parse: $errors" }
        Assert-PoeDesktopInstallerSignature 'Valid' $installPin $installPin $true
        foreach ($case in @(
            @{ Status = 'NotSigned'; Signer = ''; Trusted = $false; Reason = 'not signed by the expected publisher' }
            @{ Status = 'Valid'; Signer = 'e' * 64; Trusted = $true; Reason = 'not signed by the expected publisher' }
            @{ Status = 'HashMismatch'; Signer = $installPin; Trusted = $true; Reason = 'does not trust the Desktop installer signature' }
            @{ Status = 'UnknownError'; Signer = $installPin; Trusted = $false; Reason = 'does not trust the Desktop installer signature' }
            @{ Status = 'Valid'; Signer = $installPin; Trusted = $false; Reason = 'not in Trusted Publishers' }
        )) {
            $failure = ''
            try { Assert-PoeDesktopInstallerSignature $case.Status $case.Signer $installPin $case.Trusted }
            catch { $failure = $_.Exception.Message }
            if (!$failure.Contains($case.Reason)) { throw "The detached installer signature rule gave: $failure" }
        }
        Write-Host 'PASS standalone installer composition, release pins and recorded signature decisions'

        $aliasPath = Join-Path $localRoot 'Microsoft' 'WindowsApps' 'Microsoft.PowerShell_8wekyb3d8bbwe' 'pwsh.exe'
        $oldHome = Join-Path $root 'WindowsApps' 'Microsoft.PowerShell_7.6.0.0_x64__8wekyb3d8bbwe'
        $newHome = Join-Path $root 'WindowsApps' 'Microsoft.PowerShell_7.6.1.0_x64__8wekyb3d8bbwe'
        if ((Get-PoeDesktopPowerShellAlias $oldHome $localRoot) -cne $aliasPath -or
            (Get-PoeDesktopPowerShellAlias $newHome $localRoot) -cne $aliasPath -or
            (Get-PoeDesktopPowerShellAlias (Join-Path $root 'PowerShell' '7') $localRoot)) {
            throw 'The shortcut target selection did not keep the MSIX alias stable across versions.'
        }

        $paths = [pscustomobject]@{
            Destination = $destination
            Shortcut = Join-Path $root 'Poe Desktop preview.lnk'
            Arguments = '-NoProfile -STA -File "' + (Join-Path $destination 'Start-PoeDesktop.ps1') + '"'
        }
        [IO.File]::WriteAllText($paths.Shortcut, 'Placeholder for a shortcut.')
        $recordedLink = [pscustomobject]@{
            TargetPath = Join-Path $oldHome 'pwsh.exe'
            Arguments = $paths.Arguments
            WorkingDirectory = $destination
        }
        function New-Object([string]$ComObject) {
            if ($ComObject -cne 'WScript.Shell') { throw 'Expected the Windows shortcut reader.' }
            $shell = [pscustomobject]@{}
            $shell | Add-Member -MemberType ScriptMethod -Name CreateShortcut -Value { $recordedLink }
            $shell
        }
        if (!$IsWindows) {
            function Assert-PoeDesktopOwnedDirectory([string]$Path) { Assert-PoeDesktopDirectory $Path }
        }
        foreach ($change in @(
            @{ Property = 'Arguments'; Value = $paths.Arguments + ' -CheckLayout' }
            @{ Property = 'WorkingDirectory'; Value = $root }
            @{ Property = 'TargetPath'; Value = (Join-Path $oldHome 'not-pwsh.exe') }
        )) {
            $property = $change.Property
            $expected = $recordedLink.$property
            try {
                $recordedLink.$property = $change.Value
                $failure = ''
                try { Remove-PoeDesktopInstallation $paths }
                catch { $failure = $_.Exception.Message }
                if (!$failure.Contains('The Start Menu entry changed') -or ![IO.File]::Exists($paths.Shortcut) -or
                    ![IO.File]::Exists((Join-Path $destination 'Poe.Desktop.Host.exe'))) {
                    throw "Removal did not refuse a changed shortcut $property and retain the installation."
                }
            } finally { $recordedLink.$property = $expected }
        }
        Remove-PoeDesktopInstallation $paths
        if ((Test-Path -LiteralPath $paths.Shortcut) -or (Test-Path -LiteralPath $destination)) {
            throw 'Removal left a shortcut or package files after a PowerShell path change.'
        }
        Write-Host 'PASS stable PowerShell MSIX alias, removal with an old target, and changed shortcut refusals'
    }
    Write-Host 'PASS Desktop package inventory, integrity, path and refusal checks'
} finally { [IO.Directory]::Delete($root, $true) }

# The installer's signer rule from recorded signature facts. CI cannot show acceptance without installing a trust
# root, so this table is the only evidence for the trusted path. Load the rule in a child scope.
& {
    . (Join-Path $ToolsDirectory 'PackageFiles.ps1')
    $pin = 'a' * 64
    $signable = @($names | Where-Object { $_ -cne 'Desktop.xaml' })
    function New-SignatureFacts([string]$Status = 'Valid', [hashtable]$Odd = @{}) {
        foreach ($name in $signable) {
            $fact = [pscustomobject]@{ Name = $name; Status = $Status; StatusMessage = "Recorded $Status status."; SignerSha256 = $pin }
            if ($Odd.ContainsKey($name)) { foreach ($key in $Odd[$name].Keys) { $fact.$key = $Odd[$name][$key] } }
            $fact
        }
    }
    $cases = @(
        @{ Label = 'trusted pinned publisher'; Facts = New-SignatureFacts; Trusted = $true; Failure = '' }
        @{ Label = 'changed script'; Facts = New-SignatureFacts -Odd @{ 'Capture.ps1' = @{ Status = 'HashMismatch' } }; Trusted = $true
            Failure = 'Capture.ps1 changed after it was signed' }
        @{ Label = 'unsigned script'; Facts = New-SignatureFacts -Odd @{ 'ReviewBrief.ps1' = @{ Status = 'NotSigned'; SignerSha256 = $null } }
            Trusted = $true; Failure = 'ReviewBrief.ps1 is not signed' }
        @{ Label = 'host without a signer'; Facts = New-SignatureFacts -Odd @{ 'Poe.Desktop.Host.exe' = @{ Status = 'UnknownError'; SignerSha256 = $null } }
            Trusted = $true; Failure = 'Poe.Desktop.Host.exe is not signed' }
        @{ Label = 'another publisher before trust'; Facts = New-SignatureFacts 'UnknownError' @{ 'Start-PoeDesktop.ps1' = @{ SignerSha256 = 'b' * 64 } }
            Trusted = $false; Failure = 'Start-PoeDesktop.ps1 is signed by a different publisher' }
        @{ Label = 'untrusted root'; Facts = New-SignatureFacts 'UnknownError'; Trusted = $false
            Failure = 'Windows does not trust the Desktop package signature on BackgroundReview.ps1: Recorded UnknownError status.' }
        @{ Label = 'distrusted host'; Facts = New-SignatureFacts -Odd @{ 'Poe.Desktop.Host.exe' = @{ Status = 'NotTrusted' } }; Trusted = $true
            Failure = 'does not trust the Desktop package signature on Poe.Desktop.Host.exe' }
        @{ Label = 'valid chain outside Trusted Publishers'; Facts = New-SignatureFacts; Trusted = $false; Failure = 'not in Trusted Publishers' }
        @{ Label = 'missing file'; Facts = @(New-SignatureFacts | Where-Object Name -cne 'Capture.ps1'); Trusted = $true; Failure = 'missing a required file' }
        @{ Label = 'unsignable file'; Facts = @(New-SignatureFacts) + [pscustomobject]@{ Name = 'Desktop.xaml'; Status = 'Valid'; StatusMessage = ''; SignerSha256 = $pin }
            Trusted = $true; Failure = 'unexpected or duplicate file name' }
        @{ Label = 'duplicate file'; Facts = @(New-SignatureFacts) + @(New-SignatureFacts)[0]; Trusted = $true; Failure = 'unexpected or duplicate file name' }
    )
    foreach ($case in $cases) {
        $failure = ''
        try { Assert-PoeDesktopSignatures @($case.Facts) $pin $case.Trusted }
        catch { $failure = $_.Exception.Message }
        if ($case.Failure ? !$failure.Contains($case.Failure) : $failure) { throw "Signature rule case '$($case.Label)' gave: $failure" }
    }
    Write-Host "PASS Desktop package signer rule across $($cases.Count) recorded cases"
}

# Nothing in the supported path relaxes the execution policy or strips the download mark.
$relaxed = 'ExecutionPolicy|Unblock-File|Bypass|Unrestricted|Remove-Item[^\r\n]*-Stream|Clear-Content[^\r\n]*-Stream'
foreach ($tool in 'Install-PoeDesktopPackage.ps1', 'PackageFiles.ps1', 'New-PoeDesktopPackage.ps1', 'PackageDelivery.ps1', 'PackageInstallerBuilder.ps1') {
    if ([IO.File]::ReadAllText((Join-Path $ToolsDirectory $tool)) -cmatch $relaxed) { throw "$tool relaxes the execution policy or a download mark." }
}
$guide = [IO.File]::ReadAllText((Resolve-Path -LiteralPath $Documentation).ProviderPath)
$commands = @([regex]::Matches($guide, '(?ms)^```powershell\r?\n(.*?)^```') | ForEach-Object { $_.Groups[1].Value })
if (!$commands.Count) { throw 'The Desktop package guide has no PowerShell commands.' }
foreach ($command in $commands) {
    if ($command -match $relaxed) { throw 'A documented Desktop package command relaxes the execution policy or a download mark.' }
}
# The drill runs this exact launch line, adding only -ExecutionPolicy RemoteSigned and -CheckLayout.
$launch = "pwsh -NoProfile -STA -File (Join-Path `$destination 'Start-PoeDesktop.ps1')"
if (!@($commands | Where-Object { $_.Split("`n").Trim() -ccontains $launch }).Count) { throw 'The documented Desktop launch changed.' }
Write-Host 'PASS supported Desktop package path keeps the execution policy and download marks'
