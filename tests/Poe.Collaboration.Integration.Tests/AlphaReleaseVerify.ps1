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
        $paths = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($entry in $zip.Entries) {
            $name = $entry.FullName
            if ($name -cnotmatch '\A(?:[A-Za-z0-9](?:[A-Za-z0-9._-]*[A-Za-z0-9_-])?/)*[A-Za-z0-9](?:[A-Za-z0-9._-]*[A-Za-z0-9_-])?\z' -or
                $name -match '(?:\A|/)(?:CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(?=\.|/|\z)' -or !$paths.Add($name)) {
                throw 'Candidate archive contains an invalid or duplicate file path.'
            }
        }
        [IO.Compression.ZipFileExtensions]::ExtractToDirectory($zip, $staged)
        $release = Get-Content -LiteralPath (Join-Path $staged 'release.json') -Raw | ConvertFrom-Json -AsHashtable -NoEnumerate
        if ($release -isnot [Collections.IDictionary] -or
            $release['schemaVersion'] -isnot [long] -or $release['schemaVersion'] -ne 1 -or
            $release['status'] -isnot [string] -or $release['status'] -cne 'candidate' -or
            $release['runtime'] -isnot [string] -or $release['runtime'] -cne 'win-x64' -or
            $release['revision'] -isnot [string] -or $release['version'] -isnot [string] -or
            $release['revision'] -cne $Revision -or $release['version'] -cne $Version) {
            throw 'Candidate manifest does not match the expected revision, version and runtime.'
        }
        foreach ($required in @('payload/PoeWin.exe','install/Install.ps1','install/Uninstall.ps1','install/Supervise.ps1')) {
            if (!(Test-Path -LiteralPath (Join-Path $staged $required) -PathType Leaf)) { throw "Missing candidate file $required." }
        }
        $hashes = $release['files']
        if ($hashes -isnot [Collections.IDictionary] -or $hashes.Count -ne ($paths.Count - 1)) {
            throw 'Candidate files do not match the manifest.'
        }
        $payloadHash = (Get-FileHash -LiteralPath (Join-Path $staged 'payload/PoeWin.exe') -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($release['payloadSha256'] -isnot [string] -or $payloadHash -cne $release['payloadSha256']) {
            throw 'Candidate executable SHA-256 mismatch.'
        }
        foreach ($entry in $zip.Entries) {
            $name = $entry.FullName
            if ($name -ceq 'release.json') { continue }
            if (!$hashes.Contains($name)) { throw 'Candidate files do not match the manifest.' }
            $expected = $hashes[$name]
            $actual = if ($name -ceq 'payload/PoeWin.exe') { $payloadHash }
                else { (Get-FileHash -LiteralPath (Join-Path $staged $name) -Algorithm SHA256).Hash.ToLowerInvariant() }
            if ($expected -isnot [string] -or $expected -cne $actual) { throw 'Candidate file SHA-256 mismatch.' }
        }
        [IO.Directory]::Move($staged, $destinationPath)
        $release
    } finally { $zip.Dispose() }
} finally {
    $file.Dispose()
    if (Test-Path -LiteralPath $staged) { [IO.Directory]::Delete($staged, $true) }
}
