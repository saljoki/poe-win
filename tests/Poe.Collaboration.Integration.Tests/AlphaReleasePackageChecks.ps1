#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Revision,
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$SdkVersion,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$NuGetConfig
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Assert-Rejected([scriptblock]$Action, [string]$Reason) {
    try { & $Action | Out-Null }
    catch {
        if ($_.Exception.Message -cne $Reason) { throw }
        Write-Host "PASS refused: $Reason"
        return
    }
    throw "Expected refusal: $Reason"
}

$build = Join-Path $PSScriptRoot 'AlphaReleasePackage.ps1'
$verify = Join-Path $PSScriptRoot 'AlphaReleaseVerify.ps1'
$destination = Join-Path $OutputDirectory 'verified'
$verifyArguments = @{ Revision = $Revision; Version = $Version; Destination = $destination }
$buildArguments = @{ Revision = $Revision; Version = $Version; SdkVersion = $SdkVersion; NuGetConfig = $NuGetConfig }
$firstOutput = Join-Path $OutputDirectory 'first'
$first = & $build @buildArguments -OutputDirectory $firstOutput
$second = & $build @buildArguments -OutputDirectory (Join-Path $OutputDirectory 'rebuild')
if ($first.Sha256 -cne $second.Sha256 -or $first.PayloadSha256 -cne $second.PayloadSha256) {
    throw ('Independent builds differ. ZIP {0} / {1}; executable {2} / {3}.' -f
        $first.Sha256, $second.Sha256, $first.PayloadSha256, $second.PayloadSha256)
}
$checksum = "$($first.Sha256)  $([IO.Path]::GetFileName($first.Archive))`n"
if ((Get-Content -Raw -LiteralPath $first.Checksum) -cne $checksum -or
    (Get-Content -Raw -LiteralPath $second.Checksum) -cne $checksum) {
    throw 'Candidate checksum sidecar differs from the ZIP digest.'
}
Write-Host "PASS independent source snapshots produced the same ZIP SHA-256 $($first.Sha256) and executable SHA-256 $($first.PayloadSha256)"

$verifyArguments.Archive = $first.Archive
$verifyArguments.Sha256 = '0' * 64
Assert-Rejected { & $verify @verifyArguments } 'Candidate archive SHA-256 mismatch.'
$verifyArguments.Sha256 = $first.Sha256
$verifyArguments.Version = if ($Version -eq '0.1-preview') { '0.1-alpha' } else { '0.1-preview' }
Assert-Rejected { & $verify @verifyArguments } 'Candidate manifest does not match the expected revision, version and runtime.'
$verifyArguments.Version = $Version
$verifyArguments.Revision = '0' * 40
Assert-Rejected { & $verify @verifyArguments } 'Candidate manifest does not match the expected revision, version and runtime.'
$verifyArguments.Revision = $Revision
if (Test-Path -LiteralPath $destination) { throw 'Refused verification left an extracted candidate.' }

$release = & $verify @verifyArguments
if ($release.sdkVersion -cne $SdkVersion -or $release.payloadSha256 -cne $first.PayloadSha256) {
    throw 'Verified package metadata does not match the build.'
}
foreach ($required in @('install/PilotTasks.ps1','install/Supervise.ps1','install/WorkerPackage.ps1',
        'install/PoeBatchLogon.cs','install/Enable-Overnight.ps1','install/Enable-LiveLane.ps1',
        'install/Enable-WhatsApp.ps1','channels/whatsapp-channel.mjs','channels/whatsapp-lease.mjs',
        'channels/whatsapp-protocol.mjs','README.md','docs/collaboration/release.md')) {
    if (!(Test-Path -LiteralPath (Join-Path $destination $required) -PathType Leaf)) { throw "Missing candidate dependency $required." }
}
Assert-Rejected { & $build @buildArguments -OutputDirectory $firstOutput } 'Candidate output already exists. Choose a new output directory.'
Assert-Rejected { & $verify @verifyArguments } 'Verification requires a new extraction directory.'

# A correct outer digest still requires a payload matching the manifest.
$substitute = Join-Path $OutputDirectory 'substituted-payload.zip'
$zip = [IO.Compression.ZipFile]::Open($substitute, 'Create')
try {
    [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, (Join-Path $destination 'release.json'), 'release.json')
    [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, (Join-Path $destination 'README.md'), 'payload/PoeWin.exe')
} finally { $zip.Dispose() }
$verifyArguments.Archive = $substitute
$verifyArguments.Sha256 = (Get-FileHash -LiteralPath $substitute -Algorithm SHA256).Hash
$verifyArguments.Destination = Join-Path $OutputDirectory 'invalid'
Assert-Rejected { & $verify @verifyArguments } 'Candidate executable SHA-256 mismatch.'
if (Test-Path -LiteralPath $verifyArguments.Destination) { throw 'Refused verification left an extracted candidate.' }
Write-Host "PASS verified $Version Windows x64 candidate at revision $Revision with .NET SDK $SdkVersion"
