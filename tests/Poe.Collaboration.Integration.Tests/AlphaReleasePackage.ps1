#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{40}\z')][string]$Revision,
    [Parameter(Mandatory)][ValidateSet('0.1-preview','0.1-alpha', IgnoreCase=$false)][string]$Version,
    [Parameter(Mandatory)][ValidatePattern('\A10\.0\.[0-9]+\z')][string]$SdkVersion,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$NuGetConfig
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repository = Split-Path (Split-Path $PSScriptRoot)
$commit = & git -C $repository rev-parse --verify "$Revision^{commit}"
if ($LASTEXITCODE -ne 0 -or $commit -cne $Revision) { throw 'Supply the full SHA of a commit in this checkout.' }
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$archiveName = "PoeWin-$Version-candidate-win-x64-$Revision.zip"
$archivePath = Join-Path $output $archiveName
$checksumPath = "$archivePath.sha256"
if ((Test-Path -LiteralPath $archivePath) -or (Test-Path -LiteralPath $checksumPath)) {
    throw 'Candidate output already exists. Choose a new output directory.'
}
if ($NuGetConfig) { $NuGetConfig = (Resolve-Path -LiteralPath $NuGetConfig).ProviderPath }

$scratch = [IO.Directory]::CreateTempSubdirectory('poe-alpha-').FullName
try {
    $source = Join-Path $scratch 'source'
    $sourceZip = Join-Path $scratch 'source.zip'
    & git -C $repository archive --format=zip --output=$sourceZip $Revision
    if ($LASTEXITCODE -ne 0) { throw 'Could not archive the candidate source commit.' }
    [IO.Compression.ZipFile]::ExtractToDirectory($sourceZip, $source)

    # The detached source snapshot excludes local changes and all previous build outputs.
    $sdkPin = @{ sdk = @{ version = $SdkVersion; rollForward = 'disable'; allowPrerelease = $false } }
    $globalJson = Join-Path $source 'global.json'
    if (Test-Path -LiteralPath $globalJson) {
        throw 'The source now declares an SDK. Reconcile the package SDK pin with global.json.'
    }
    [IO.File]::WriteAllText($globalJson, ($sdkPin | ConvertTo-Json -Compress))
    $published = Join-Path $scratch 'publish'
    $project = 'src/PoeWin/PoeWin.csproj'
    Push-Location -LiteralPath $source
    try {
        $actualSdk = & dotnet --version
        if ($LASTEXITCODE -ne 0 -or $actualSdk -cne $SdkVersion) {
            throw "The candidate requires .NET SDK $SdkVersion."
        }
        $restoreConfig = @()
        if ($NuGetConfig) { $restoreConfig = @('--configfile', $NuGetConfig) }
        & dotnet restore $project -r win-x64 -m:1 --disable-build-servers @restoreConfig | Out-Host
        if ($LASTEXITCODE -ne 0) { throw 'Candidate restore failed.' }
        & dotnet publish $project -c Release -r win-x64 --no-restore -m:1 --disable-build-servers -o $published `
            '-p:ContinuousIntegrationBuild=true' "-p:PathMap=$source=/_/" "-p:SourceRevisionId=$Revision" | Out-Host
        if ($LASTEXITCODE -ne 0) { throw 'Candidate publish failed.' }
    } finally { Pop-Location }

    $exe = Join-Path $published 'PoeWin.exe'
    if (!(Test-Path -LiteralPath $exe -PathType Leaf) -or
        (Test-Path -LiteralPath (Join-Path $published 'PoeWin.dll')) -or
        (Test-Path -LiteralPath (Join-Path $published 'PoeWin.runtimeconfig.json'))) {
        throw 'The installer requires a single-file Windows payload.'
    }
    $payloadHash = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
    $releaseManifest = [ordered]@{
        schemaVersion = 1
        version = $Version
        status = 'candidate'
        revision = $Revision
        runtime = 'win-x64'
        sdkVersion = $SdkVersion
        packagingPowerShell = $PSVersionTable.PSVersion.ToString()
        payloadSha256 = $payloadHash
    }
    $manifestPath = Join-Path $scratch 'release.json'
    [IO.File]::WriteAllText($manifestPath, ($releaseManifest | ConvertTo-Json -Compress) + "`n")

    $files = @{
        'README.md' = Join-Path $source 'README.md'
        'payload/PoeWin.exe' = $exe
        'release.json' = $manifestPath
    }
    foreach ($file in Get-ChildItem -LiteralPath (Join-Path $source 'install') -File) {
        if ($file.Extension -in @('.ps1','.cs')) { $files.Add("install/$($file.Name)", $file.FullName) }
    }
    foreach ($file in Get-ChildItem -LiteralPath (Join-Path $source 'channels') -File -Filter '*.mjs') {
        $files.Add("channels/$($file.Name)", $file.FullName)
    }
    foreach ($file in Get-ChildItem -LiteralPath (Join-Path $source 'docs') -File -Filter '*.md' -Recurse) {
        $relative = [IO.Path]::GetRelativePath($source, $file.FullName).Replace('\','/')
        $files.Add($relative, $file.FullName)
    }
    $paths = [string[]]@($files.Keys)
    [Array]::Sort($paths, [StringComparer]::Ordinal)
    $stagedArchive = Join-Path $scratch $archiveName
    $zip = [IO.Compression.ZipFile]::Open($stagedArchive, 'Create')
    try {
        foreach ($path in $paths) {
            $entry = $zip.CreateEntry($path, 'Optimal')
            $entry.LastWriteTime = [DateTimeOffset]::new(1980, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
            $entry.ExternalAttributes = 0
            $entryStream = $entry.Open()
            try {
                $sourceStream = [IO.File]::OpenRead($files[$path])
                try { $sourceStream.CopyTo($entryStream) }
                finally { $sourceStream.Dispose() }
            } finally { $entryStream.Dispose() }
        }
    } finally { $zip.Dispose() }
    $archiveHash = (Get-FileHash -LiteralPath $stagedArchive -Algorithm SHA256).Hash.ToLowerInvariant()

    # Stage beside the destination so publishing either file never copies incomplete bytes.
    [void][IO.Directory]::CreateDirectory($output)
    $stagedOutput = Join-Path $output ('.poe-alpha-' + [guid]::NewGuid().ToString('N'))
    [void][IO.Directory]::CreateDirectory($stagedOutput)
    try {
        $stagedZip = Join-Path $stagedOutput $archiveName
        $stagedSum = "$stagedZip.sha256"
        [IO.File]::Copy($stagedArchive, $stagedZip)
        [IO.File]::WriteAllText($stagedSum, "$archiveHash  $archiveName`n")
        [IO.File]::Move($stagedZip, $archivePath)
        try { [IO.File]::Move($stagedSum, $checksumPath) }
        catch { [IO.File]::Delete($archivePath); throw }
    } finally { [IO.Directory]::Delete($stagedOutput, $true) }
    [pscustomobject]@{ Archive = $archivePath; Checksum = $checksumPath; Sha256 = $archiveHash; PayloadSha256 = $payloadHash }
} finally { [IO.Directory]::Delete($scratch, $true) }
