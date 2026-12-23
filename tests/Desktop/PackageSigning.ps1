#Requires -Version 7.4
# Builds a throwaway-signed Desktop candidate and derived refusal archives on a GitHub-hosted Windows runner.
# The certificates exist only in this account's CurrentUser\My store for the duration of this script and never
# reach Root or Trusted Publishers. They prove the signing mechanics and the refusal paths, not publisher trust.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{40}\z', Options = 'None')][string]$Revision,
    [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Set-StrictMode -Version Latest

if (!$IsWindows -or $env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw 'This check creates throwaway signing certificates on a GitHub-hosted Windows runner.'
}
$repository = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).ProviderPath
. (Join-Path $repository 'tools/Desktop/PackageFiles.ps1')
$outputPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
if (Test-Path -LiteralPath $outputPath) { throw 'Choose a new signing output directory.' }
[void](New-Item -Path $outputPath -ItemType Directory)
$work = [IO.Directory]::CreateTempSubdirectory('poe-desktop-signing-')
$thumbprints = [Collections.Generic.List[string]]::new()
$trustStores = 'Cert:\CurrentUser\Root', 'Cert:\LocalMachine\Root', 'Cert:\CurrentUser\TrustedPublisher', 'Cert:\LocalMachine\TrustedPublisher'

function New-ThrowawaySigner([string]$Label) {
    $created = New-SelfSignedCertificate -Type CodeSigningCert -Subject "CN=Poe Desktop throwaway $Label signer" `
        -CertStoreLocation 'Cert:\CurrentUser\My' -KeyAlgorithm RSA -KeyLength 3072 -HashAlgorithm SHA256 `
        -KeyExportPolicy NonExportable -NotAfter (Get-Date).AddHours(3)
    $thumbprints.Add($created.Thumbprint)
    foreach ($store in $trustStores) {
        if (Test-Path -LiteralPath (Join-Path $store $created.Thumbprint)) { throw 'A throwaway signer reached a trust store.' }
    }
    Get-Item -LiteralPath "Cert:\CurrentUser\My\$($created.Thumbprint)"
}

function Get-Signature([string]$Path) {
    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    [pscustomobject]@{
        Status = [string]$signature.Status
        StatusMessage = $signature.StatusMessage
        SignerSha256 = if ($signature.SignerCertificate) { Get-PoeDesktopCertificateSha256 $signature.SignerCertificate }
    }
}

# Re-archive extracted files the way the builder does, with a manifest matching their current bytes, so the
# installer's own digest checks pass and only the signature rule can refuse the result.
function New-DerivedArchive([string]$Directory, [string]$Name) {
    $files = [ordered]@{}
    foreach ($file in $desktopFiles) {
        $files[$file] = (Get-FileHash -LiteralPath (Join-Path $Directory $file) -Algorithm SHA256).Hash.ToLowerInvariant()
    }
    $manifest = [ordered]@{ schemaVersion = 1; runtime = 'win-x64'; revision = $Revision; files = $files }
    $archive = Join-Path $outputPath $Name
    $zip = [IO.Compression.ZipFile]::Open($archive, 'Create')
    try {
        foreach ($file in $desktopFiles + $desktopManifest) {
            $entry = $zip.CreateEntry($file, 'Optimal')
            $entry.ExternalAttributes = 0
            $stream = $entry.Open()
            try {
                if ($file -ceq $desktopManifest) {
                    $bytes = [Text.UTF8Encoding]::new($false).GetBytes(($manifest | ConvertTo-Json -Depth 3 -Compress) + "`n")
                    $stream.Write($bytes, 0, $bytes.Length)
                } else {
                    $source = [IO.File]::OpenRead((Join-Path $Directory $file))
                    try { $source.CopyTo($stream) } finally { $source.Dispose() }
                }
            } finally { $stream.Dispose() }
        }
    } finally { $zip.Dispose() }
    [ordered]@{ file = $Name; sha256 = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant() }
}

try {
    $publisher = New-ThrowawaySigner 'publisher'
    $other = New-ThrowawaySigner 'other'
    $build = & (Join-Path $repository 'tools/Desktop/New-PoeDesktopPackage.ps1') -Revision $Revision `
        -OutputDirectory (Join-Path $work.FullName 'build') -SigningCertificate $publisher
    $pin = Get-PoeDesktopCertificateSha256 $publisher
    if ($build.SignerSha256 -cne $pin) { throw 'The builder reported a different signer.' }
    Copy-Item -LiteralPath $build.Archive -Destination (Join-Path $outputPath 'signed.zip')
    $signed = [ordered]@{ file = 'signed.zip'; sha256 = $build.Sha256 }

    $installerName = [IO.Path]::GetFileName($build.Installer)
    $installerSignature = Get-Signature $build.Installer
    if ((Get-FileHash -LiteralPath $build.Installer -Algorithm SHA256).Hash -ine $build.InstallerSha256 -or
        $installerSignature.SignerSha256 -cne $pin -or $installerSignature.Status -cne 'UnknownError' -or
        $installerSignature.StatusMessage -notmatch 'root certificate which is not trusted') {
        throw 'The detached installer is not intact and signed by the throwaway publisher.'
    }
    Copy-Item -LiteralPath $build.Installer -Destination $outputPath

    $extracted = Join-Path $work.FullName 'signed'
    [IO.Compression.ZipFile]::ExtractToDirectory($build.Archive, $extracted)
    foreach ($name in $desktopSignedFiles) {
        $signature = Get-Signature (Join-Path $extracted $name)
        # Intact and from the supplied certificate. Windows refuses only the chain, since nothing trusts the root.
        if ($signature.SignerSha256 -cne $pin -or $signature.Status -cne 'UnknownError' -or
            $signature.StatusMessage -notmatch 'root certificate which is not trusted') {
            throw "Unexpected throwaway signature on $name ($($signature.Status)): $($signature.StatusMessage)"
        }
    }
    foreach ($name in $desktopScripts) {
        $bytes = [IO.File]::ReadAllBytes((Join-Path $extracted $name))
        if ($bytes[0] -ne 0xEF -or $bytes[1] -ne 0xBB -or $bytes[2] -ne 0xBF) { throw "The signed $name has no byte order mark." }
    }
    Write-Host "PASS builder signed $($desktopSignedFiles.Count) files with the supplied certificate; Windows reports: $($signature.StatusMessage)"

    $tampered = Join-Path $work.FullName 'tampered'
    Copy-Item -LiteralPath $extracted -Destination $tampered -Recurse
    $capture = Join-Path $tampered 'Capture.ps1'
    $text = [IO.File]::ReadAllText($capture)
    $changed = $text.Replace('# Child of the trusted desktop host.', '# Child of the altered desktop host.')
    if ($changed -ceq $text) { throw 'The tamper fixture did not change Capture.ps1.' }
    [IO.File]::WriteAllText($capture, $changed, [Text.UTF8Encoding]::new($true))
    if ((Get-Signature $capture).Status -cne 'HashMismatch') { throw 'The tampered Capture.ps1 still verifies.' }

    $mixed = Join-Path $work.FullName 'mixed'
    Copy-Item -LiteralPath $extracted -Destination $mixed -Recurse
    $null = Set-AuthenticodeSignature -LiteralPath (Join-Path $mixed 'Capture.ps1') -Certificate $other -HashAlgorithm SHA256
    if ((Get-Signature (Join-Path $mixed 'Capture.ps1')).SignerSha256 -cne (Get-PoeDesktopCertificateSha256 $other)) {
        throw 'The mixed fixture is not signed by the other certificate.'
    }

    # Without a byte order mark the signature verifies from disk, yet PowerShell decodes the non-ASCII script
    # differently at launch and reports a changed file. This is why the builder adds the mark before signing.
    $probe = Join-Path $work.FullName 'no-bom'
    [void](New-Item -Path $probe -ItemType Directory)
    $plain = Join-Path $probe 'ReviewBrief.ps1'
    Copy-Item -LiteralPath (Join-Path $repository 'src/Poe.Desktop/ReviewBrief.ps1') -Destination $plain
    $null = Set-AuthenticodeSignature -LiteralPath $plain -Certificate $publisher -HashAlgorithm SHA256
    Set-Content -LiteralPath $plain -Stream 'Zone.Identifier' -Value "[ZoneTransfer]`r`nZoneId=3`r`n" -NoNewline
    $info = [Diagnostics.ProcessStartInfo]::new((Join-Path $PSHOME 'pwsh.exe'))
    foreach ($argument in '-NoLogo', '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'RemoteSigned', '-File', $plain) {
        $info.ArgumentList.Add($argument)
    }
    $info.UseShellExecute = $false
    $info.RedirectStandardInput = $info.RedirectStandardOutput = $info.RedirectStandardError = $true
    $process = [Diagnostics.Process]::Start($info)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        $process.StandardInput.Close()
        if (!$process.WaitForExit(60000)) { throw 'The byte order mark probe timed out.' }
        $text = (($stdout.GetAwaiter().GetResult() + ' ' + $stderr.GetAwaiter().GetResult()) -replace '\e\[[0-9;]*m', '' -replace '\s+', ' ').Trim()
    } finally {
        if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit() }
        $process.Dispose()
    }
    if ((Get-Signature $plain).Status -cne 'UnknownError' -or !$text.Contains('hash of the file does not match')) {
        throw "Expected PowerShell to reject the script signed without a byte order mark: $text"
    }
    Write-Host "PASS a script signed without a byte order mark verifies from disk but is refused at launch: $text"

    [ordered]@{
        signerSha256 = $pin
        otherSignerSha256 = Get-PoeDesktopCertificateSha256 $other
        installer = [ordered]@{ file = $installerName; sha256 = $build.InstallerSha256 }
        signed = $signed
        tampered = New-DerivedArchive $tampered 'tampered.zip'
        mixed = New-DerivedArchive $mixed 'mixed.zip'
    } | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath (Join-Path $outputPath 'signing.json')
    [pscustomobject]@{
        Archive = Join-Path $outputPath 'signed.zip'
        Sha256 = $signed.sha256
        Installer = Join-Path $outputPath $installerName
        InstallerSha256 = $build.InstallerSha256
        SignerSha256 = $pin
    }
} finally {
    try {
        foreach ($thumbprint in $thumbprints) {
            Remove-Item -LiteralPath "Cert:\CurrentUser\My\$thumbprint" -DeleteKey
            foreach ($store in @('Cert:\CurrentUser\My') + $trustStores) {
                if (Test-Path -LiteralPath (Join-Path $store $thumbprint)) { throw 'A throwaway signer remained in a certificate store.' }
            }
        }
    } finally { $work.Delete($true) }
}
