#Requires -Version 7.4
using namespace System.Security.Cryptography
using namespace System.Security.Cryptography.Pkcs
using namespace System.Security.Cryptography.X509Certificates

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$work = [IO.Directory]::CreateTempSubdirectory('poe-envelope-test-').FullName
function Reject([scriptblock]$Action, [string]$Reason) {
    try { & $Action } catch {
        if ($_.Exception.Message -notlike "*$Reason*") { throw }
        Write-Host "PASS refused $Reason"
        return
    }
    throw "Expected refusal for $Reason"
}
$key = [RSA]::Create(3072)
$request = [CertificateRequest]::new('CN=Fixture', $key, [HashAlgorithmName]::SHA256, [RSASignaturePadding]::Pkcs1)
$cert = $request.CreateSelfSigned([DateTimeOffset]::Now.AddMinutes(-1), [DateTimeOffset]::Now.AddHours(1))
try {
    $pub = [Convert]::ToBase64String($cert.RawData)
    $seal = "$PSScriptRoot/AlphaReleaseEnvelope.ps1"
    $bad = Join-Path $work 'wrong.zip'
    $output = Join-Path $work 'preview.p7m'
    [IO.File]::WriteAllText($bad, 'wrong')
    Reject { & $seal -Archive $bad -Recipient $pub -Destination $output } 'digest mismatch'
    if (Test-Path -LiteralPath $output) { throw 'Unexpected output on refusal.' }

    # Exercise the transport on the exact approved build only. Ordinary CI builds
    # can have another revision. No certificate is imported into a user store.
    if (!$env:PREVIEW_ARCHIVE) { return }
    & $seal -Archive $env:PREVIEW_ARCHIVE -Recipient $pub -Destination $output
    $bytes = [IO.File]::ReadAllBytes($output)
    $cms = [EnvelopedCms]::new()
    $cms.Decode($bytes)
    if ($cms.RecipientInfos.Count -ne 1 -or $cms.RecipientInfos[0].KeyEncryptionAlgorithm.Oid.Value -ne '1.2.840.113549.1.1.7') {
        throw 'Expected one RSA-OAEP recipient.'
    }
    $cms.Decrypt($cms.RecipientInfos[0], $key)
    if ([Convert]::ToHexString([SHA256]::HashData($cms.ContentInfo.Content)) -cne (Get-FileHash -LiteralPath $env:PREVIEW_ARCHIVE).Hash) {
        throw 'Encrypted package did not round-trip.'
    }
    Write-Host 'PASS only the fixture key was needed to recover the reviewed ZIP'
    $bytes[12500] = $bytes[12500] -bxor 1
    $cms.Decode($bytes)
    $cms.Decrypt($cms.RecipientInfos[0], $key)
    if ([Convert]::ToHexString([SHA256]::HashData($cms.ContentInfo.Content)) -ceq (Get-FileHash -LiteralPath $env:PREVIEW_ARCHIVE).Hash) {
        throw 'Fixture corruption was not detected.'
    }
} finally {
    $cert.Dispose()
    $key.Dispose()
    [IO.Directory]::Delete($work, $true)
}
