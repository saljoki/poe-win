#Requires -Version 7.4
using namespace System.Security.Cryptography
using namespace System.Security.Cryptography.Pkcs
using namespace System.Security.Cryptography.X509Certificates

[CmdletBinding(DefaultParameterSetName='Open')]
param(
    [Parameter(Mandatory, ParameterSetName='Seal')][string]$Archive,
    [Parameter(Mandatory, ParameterSetName='Seal')][string]$Recipient,
    [Parameter(Mandatory, ParameterSetName='Open')][string]$Envelope,
    [Parameter(Mandatory)][string]$Destination
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
# Reviewed Windows build, run 49083567132. Never accept a digest from the download.
$revision = '04b4f4f6777aeaeaefbfdc54366a2891973255e3'
$zipHash = '518d732d40bccae575f59ed1fb285f8bb5542efd1bab0414880a65c040a93459'
$exeHash = '4b6020e50bb2dfacfb01e280cae82c9749f997c444150294942521e018e7c7eb'
$algorithm = '2.16.840.1.101.3.4.1.42' # AES-256-CBC
$seal = $PSCmdlet.ParameterSetName -eq 'Seal'
$path = if ($seal) { $Archive } else { $Envelope }
$file = Get-Item -LiteralPath $path
if ($file.Length -gt 64MB) { throw 'Unexpected preview size.' }
$bytes = [IO.File]::ReadAllBytes($file.FullName)
if (!$seal) {
    $message = [EnvelopedCms]::new()
    $message.Decode($bytes)
    if ($message.ContentEncryptionAlgorithm.Oid.Value -cne $algorithm -or $message.RecipientInfos.Count -ne 1) {
        throw 'Unexpected preview envelope.'
    }
    $message.Decrypt()
    $bytes = $message.ContentInfo.Content
}
if ([Convert]::ToHexString([SHA256]::HashData($bytes)) -ine $zipHash) {
    throw 'Preview archive digest mismatch.'
}
$destinationPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination)
$scratch = [IO.Directory]::CreateTempSubdirectory('poe-envelope-').FullName
try {
    $copy = Join-Path $scratch 'candidate.zip'
    [IO.File]::WriteAllBytes($copy, $bytes)
    $checked = & "$PSScriptRoot/AlphaReleaseVerify.ps1" -Archive $copy -Sha256 $zipHash `
        -Revision $revision -Version '0.1-preview' -Destination (Join-Path $scratch 'checked')
    if ($checked.payloadSha256 -cne $exeHash) { throw 'Unexpected executable digest.' }
    if ($seal) {
        $der = [Convert]::FromBase64String($Recipient)
        if ([X509Certificate2]::GetCertContentType($der) -ne [X509ContentType]::Cert) { throw 'Expected one public DER certificate.' }
        $cert = [X509Certificate2]::new($der)
        $key = [RSACertificateExtensions]::GetRSAPublicKey($cert)
        if (!$key -or $key.ExportParameters($false).Modulus.Length -lt 384 -or $cert.NotBefore -gt [DateTime]::Now -or $cert.NotAfter -lt [DateTime]::Now) {
            throw 'Expected a current RSA certificate of at least 3072 bits.'
        }
        $message = [EnvelopedCms]::new([ContentInfo]::new($bytes), [AlgorithmIdentifier]::new([Oid]::new($algorithm)))
        $message.Encrypt([CmsRecipient]::new($cert, [RSAEncryptionPadding]::OaepSHA256))
        $output = [IO.File]::Open($destinationPath, 'CreateNew', 'Write', 'None')
        try { $output.Write($message.Encode()) } finally { $output.Dispose() }
    } else {
        # Verify again at the destination so staging and final rename are on the same volume.
        & "$PSScriptRoot/AlphaReleaseVerify.ps1" -Archive $copy -Sha256 $zipHash `
            -Revision $revision -Version '0.1-preview' -Destination $destinationPath
    }
} finally { [IO.Directory]::Delete($scratch, $true) }
