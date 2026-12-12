#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Archive,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9A-Fa-f]{64}\z')][string]$Sha256,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{40}\z')][string]$Revision,
    [Parameter(Mandatory)][ValidateSet('0.1-preview','0.1-alpha', IgnoreCase=$false)][string]$Version,
    [Parameter(Mandatory)][string]$Destination
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$path = (Resolve-Path -LiteralPath $Archive).ProviderPath
$destinationPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination)
if (Test-Path -LiteralPath $destinationPath) { throw 'Verification requires a new extraction directory.' }
$parent = [IO.Directory]::CreateDirectory((Split-Path $destinationPath))
$staged = Join-Path $parent.FullName ('.poe-alpha-' + [guid]::NewGuid().ToString('N'))
$file = [IO.File]::OpenRead($path)
try {
    if ((Get-FileHash -InputStream $file -Algorithm SHA256).Hash -ine $Sha256) {
        throw 'Candidate archive SHA-256 mismatch.'
    }
    $file.Position = 0
    $zip = [IO.Compression.ZipArchive]::new($file, 'Read', $true)
    try {
        [IO.Compression.ZipFileExtensions]::ExtractToDirectory($zip, $staged)
        $release = Get-Content -LiteralPath (Join-Path $staged 'release.json') -Raw | ConvertFrom-Json -AsHashtable
        if ($release.schemaVersion -ne 1 -or $release.status -cne 'candidate' -or $release.runtime -cne 'win-x64' -or
            $release.revision -cne $Revision -or $release.version -cne $Version) {
            throw 'Candidate manifest does not match the expected revision, version and runtime.'
        }
        $payloadHash = (Get-FileHash -LiteralPath (Join-Path $staged 'payload/PoeWin.exe') -Algorithm SHA256).Hash
        if ($payloadHash -ine $release.payloadSha256) { throw 'Candidate executable SHA-256 mismatch.' }
        foreach ($required in @('install/Install.ps1','install/Uninstall.ps1')) {
            if (!(Test-Path -LiteralPath (Join-Path $staged $required) -PathType Leaf)) { throw "Missing candidate file $required." }
        }
        [IO.Directory]::Move($staged, $destinationPath)
        $release
    } finally { $zip.Dispose() }
} finally {
    $file.Dispose()
    if (Test-Path -LiteralPath $staged) { [IO.Directory]::Delete($staged, $true) }
}
