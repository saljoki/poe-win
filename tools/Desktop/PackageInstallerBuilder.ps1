function New-PoeDesktopInstaller([string]$Path, [string]$Sha256, [string]$Revision, [string]$SignerSha256) {
    $header = @'
#Requires -Version 7.4
[CmdletBinding(DefaultParameterSetName = 'Install')]
param(
    [Parameter(ParameterSetName = 'Install', Position = 0)][string]$Archive,
    [Parameter(ParameterSetName = 'Remove', Mandatory)][switch]$Remove
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

'@
    $entryPoint = @'
if (!$IsWindows -or [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64') {
    throw 'Poe Desktop preview requires Windows x64.'
}
if (!$expectedSigner) { throw 'This installer is an unsigned build fixture. Obtain a signed installer from the publisher.' }
$item = Get-Item -LiteralPath $PSCommandPath -Force
if ($item -isnot [IO.FileInfo] -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'Supply a regular Desktop installer file.'
}
$signature = Get-AuthenticodeSignature -LiteralPath $item.FullName
$actualSigner = if ($signature.SignerCertificate) { Get-PoeDesktopCertificateSha256 $signature.SignerCertificate }
$trusted = $actualSigner -ceq $expectedSigner -and [string]$signature.Status -ceq 'Valid' -and
    (Test-PoeDesktopTrustedPublisher $signature.SignerCertificate)
Assert-PoeDesktopInstallerSignature ([string]$signature.Status) $actualSigner $expectedSigner $trusted
$paths = Get-PoeDesktopInstallPaths $packageRevision
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
try { $operationName = "Global\PoeDesktop-$($identity.User.Value)-$packageRevision" }
finally { $identity.Dispose() }
$operation = [Threading.Mutex]::new($false, $operationName)
try {
    try { $held = $operation.WaitOne(0) }
    catch [Threading.AbandonedMutexException] { $held = $true }
    if (!$held) { throw 'An install or removal of this Desktop preview is in progress.' }
    try {
        if ($Remove) {
            Remove-PoeDesktopInstallation $paths
            Write-Host "Removed Poe Desktop preview $packageRevision."
            return
        }
        if (!$Archive) { $Archive = Join-Path $PSScriptRoot "PoeDesktop-preview-win-x64-$packageRevision.zip" }
        Install-PoeDesktopForUser $paths $Archive $packageSha256 $packageRevision $expectedSigner (Get-PoeDesktopZone $item.FullName)
    } finally { $operation.ReleaseMutex() }
} finally { $operation.Dispose() }
'@
    $files = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'PackageFiles.ps1'))
    $delivery = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'PackageDelivery.ps1'))
    $pins = @"
`$packageSha256 = '$Sha256'
`$packageRevision = '$Revision'
`$expectedSigner = '$SignerSha256'
"@
    $script = ($header, $files, $delivery, $pins, $entryPoint -join "`n") -replace '\r?\n', "`r`n"
    [IO.File]::WriteAllText($Path, $script + "`r`n", [Text.UTF8Encoding]::new($true))
}
