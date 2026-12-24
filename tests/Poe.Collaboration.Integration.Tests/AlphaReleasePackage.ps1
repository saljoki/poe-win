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

function Copy-CommitSource([string]$Repository, [string]$Commit, [string]$Destination) {
    $tree = & git -C $Repository --no-replace-objects ls-tree -r --full-tree $Commit
    if ($LASTEXITCODE -ne 0) { throw 'Could not read the candidate source tree.' }
    $start = [Diagnostics.ProcessStartInfo]::new('git')
    foreach ($argument in @('-C', $Repository, '--no-replace-objects', 'cat-file', '--batch')) {
        $start.ArgumentList.Add($argument)
    }
    $start.UseShellExecute = $false
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
    $git = [Diagnostics.Process]::Start($start)
    try {
        # Read raw blob bytes so local Git configuration and attributes cannot change the snapshot.
        $stream = $git.StandardOutput.BaseStream
        $buffer = [byte[]]::new(65536)
        foreach ($entry in $tree) {
            if ($entry -cnotmatch '\A100(?:644|755) blob ([0-9a-f]{40})\t((?:[A-Za-z0-9._-]*[A-Za-z0-9_-]/)*[A-Za-z0-9._-]*[A-Za-z0-9_-])\z') {
                throw 'Candidate source tree contains an unsupported file or path.'
            }
            $oid = $Matches[1]
            $relative = $Matches[2]
            $git.StandardInput.WriteLine($oid)
            $git.StandardInput.Flush()
            $header = [Text.StringBuilder]::new()
            while (($byte = $stream.ReadByte()) -ne 10) {
                if ($byte -lt 0 -or $header.Length -ge 80) { throw 'Could not read the candidate source blob header.' }
                [void]$header.Append([char]$byte)
            }
            if ($header.ToString() -cnotmatch "\A$oid blob ([0-9]+)\z") {
                throw 'Could not read the candidate source blob.'
            }
            $remaining = [long]$Matches[1]
            $path = Join-Path $Destination $relative
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
            $file = [IO.File]::Open($path, 'CreateNew')
            try {
                while ($remaining -gt 0) {
                    $read = $stream.Read($buffer, 0, [int][Math]::Min($buffer.Length, $remaining))
                    if ($read -eq 0) { throw 'Candidate source blob ended early.' }
                    $file.Write($buffer, 0, $read)
                    $remaining -= $read
                }
            } finally { $file.Dispose() }
            if ($stream.ReadByte() -ne 10) { throw 'Invalid candidate source blob terminator.' }
        }
        $git.StandardInput.Close()
        $git.WaitForExit()
        if ($git.ExitCode -ne 0) { throw 'Could not copy the candidate source tree.' }
    } finally {
        # On Windows the git on PATH starts the real one and waits for it. Killing the first leaves the second in the
        # repository's folder, which then cannot be removed. Closing its pipes ends both.
        $git.StandardInput.Dispose()
        $git.StandardOutput.Dispose()
        if (!$git.WaitForExit(10000)) { $git.Kill($true); $git.WaitForExit() }
        $git.Dispose()
    }
}

$repository = Split-Path (Split-Path $PSScriptRoot)
$commit = & git -C $repository --no-replace-objects rev-parse --quiet --verify "$Revision^{commit}"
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
    Copy-CommitSource $repository $Revision $source

    # The detached source snapshot excludes local changes and all previous build outputs.
    $sdkPin = @{ sdk = @{ version = $SdkVersion; rollForward = 'disable'; allowPrerelease = $false } }
    $globalJson = Join-Path $source 'global.json'
    if (Test-Path -LiteralPath $globalJson) {
        throw 'The source now declares an SDK. Reconcile the package SDK pin with global.json.'
    }
    [IO.File]::WriteAllText($globalJson, ($sdkPin | ConvertTo-Json -Compress))
    $published = Join-Path $scratch 'publish'
    $project = 'src/PoeWin/PoeWin.csproj'
    $lockTargets = Join-Path $source 'tests/Poe.Collaboration.Integration.Tests/AlphaReleaseLocks/Restore.targets'
    if (!(Test-Path -LiteralPath $lockTargets -PathType Leaf)) { throw 'Candidate source is missing its Windows restore lock configuration.' }
    Push-Location -LiteralPath $source
    try {
        $actualSdk = & dotnet --version
        if ($LASTEXITCODE -ne 0 -or $actualSdk -cne $SdkVersion) {
            throw "The candidate requires .NET SDK $SdkVersion."
        }
        $restoreConfig = @()
        if ($NuGetConfig) { $restoreConfig = @('--configfile', $NuGetConfig) }
        & dotnet restore $project -r win-x64 --locked-mode "-p:CustomAfterMicrosoftCommonTargets=$lockTargets" `
            -m:1 --disable-build-servers @restoreConfig | Out-Host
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
    $files = @{
        'README.md' = Join-Path $source 'README.md'
        'payload/PoeWin.exe' = $exe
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
    $hashes = [ordered]@{}
    foreach ($path in $paths) {
        $hashes.Add($path, (Get-FileHash -LiteralPath $files[$path] -Algorithm SHA256).Hash.ToLowerInvariant())
    }
    $payloadHash = $hashes['payload/PoeWin.exe']
    $releaseManifest = [ordered]@{
        schemaVersion = 1
        version = $Version
        status = 'candidate'
        revision = $Revision
        runtime = 'win-x64'
        sdkVersion = $SdkVersion
        payloadSha256 = $payloadHash
        files = $hashes
    }
    $manifestPath = Join-Path $scratch 'release.json'
    [IO.File]::WriteAllText($manifestPath, ($releaseManifest | ConvertTo-Json -Depth 3 -Compress) + "`n")
    $files.Add('release.json', $manifestPath)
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
