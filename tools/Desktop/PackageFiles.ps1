$desktopScripts = @(
    'BackgroundReview.ps1'
    'Capture.ps1'
    'DesktopDiff.ps1'
    'ReviewBrief.ps1'
    'ReviewDiff.ps1'
    'ReviewSource.ps1'
    'RoundtableTransport.ps1'
    'RoundtableUi.ps1'
    'Start-PoeDesktop.ps1'
)
$desktopFiles = $desktopScripts + @('Desktop.xaml', 'Poe.Desktop.Host.exe')
# Desktop.xaml and package.json cannot carry an Authenticode signature. The manifest digests cover them.
$desktopSignedFiles = $desktopScripts + @('Poe.Desktop.Host.exe')
$desktopManifest = 'package.json'

function Assert-PoeDesktopFileNames([string[]]$Actual, [string[]]$Expected) {
    $remaining = [Collections.Generic.HashSet[string]]::new($Expected, [StringComparer]::Ordinal)
    foreach ($name in $Actual) {
        if (!$remaining.Remove($name)) { throw 'The Desktop package contains an unexpected or duplicate file name.' }
    }
    if ($remaining.Count) { throw 'The Desktop package is missing a required file.' }
}

# The signer is pinned by the SHA-256 of the whole certificate, supplied out of band like the ZIP digest.
function Get-PoeDesktopCertificateSha256([Security.Cryptography.X509Certificates.X509Certificate2]$Certificate) {
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($Certificate.RawData)).ToLowerInvariant()
}

# Decide from recorded signature facts so every outcome, including acceptance, is testable without a trusted
# certificate. Each record has Name, Status, StatusMessage and SignerSha256. Every signable file must be signed,
# unchanged and from the expected publisher before trust is considered, so a mixed package names the odd file.
function Assert-PoeDesktopSignatures([object[]]$Signatures, [string]$ExpectedSigner, [bool]$PublisherTrusted) {
    Assert-PoeDesktopFileNames @($Signatures | ForEach-Object Name) $desktopSignedFiles
    foreach ($signature in $Signatures) {
        if ($signature.Status -ceq 'HashMismatch') { throw "Desktop package file $($signature.Name) changed after it was signed." }
        if ($signature.Status -ceq 'NotSigned' -or !$signature.SignerSha256) { throw "Desktop package file $($signature.Name) is not signed." }
        if ($signature.SignerSha256 -cne $ExpectedSigner) { throw "Desktop package file $($signature.Name) is signed by a different publisher." }
    }
    foreach ($signature in $Signatures) {
        if ($signature.Status -cne 'Valid') {
            throw "Windows does not trust the Desktop package signature on $($signature.Name): $($signature.StatusMessage)"
        }
    }
    if (!$PublisherTrusted) {
        throw 'The expected Desktop package publisher is not in Trusted Publishers for this Windows account, so PowerShell would refuse the downloaded scripts.'
    }
}
