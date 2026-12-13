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

function Assert-VerificationRejected([hashtable]$Arguments, [string]$Reason) {
    Assert-Rejected { & $verify @Arguments } $Reason
    if ((Test-Path -LiteralPath $Arguments.Destination) -or
        (Get-ChildItem -LiteralPath (Split-Path $Arguments.Destination) -Force -Filter '.poe-alpha-*')) {
        throw 'Refused verification left an extraction or staging directory.'
    }
}

function Invoke-FixtureGit {
    & git @args
    if ($LASTEXITCODE -ne 0) { throw 'Could not prepare the independent checkout fixture.' }
}

function Set-FixtureTreeEntry([string]$Path, [string]$Mode, [string]$Contents) {
    $blobFile = Join-Path $fixture 'blob'
    [IO.File]::WriteAllText($blobFile, $Contents)
    $oid = Invoke-FixtureGit -C $clone hash-object -w --no-filters -- $blobFile
    Invoke-FixtureGit -C $clone update-index --add --cacheinfo "$Mode,$oid,$Path"
}

function Assert-FixtureBuildRejected([scriptblock]$Edit, [string]$Reason) {
    Invoke-FixtureGit -C $clone read-tree $Revision
    & $Edit
    $tree = Invoke-FixtureGit -C $clone write-tree
    $arguments = $buildArguments.Clone()
    $arguments.Revision = Invoke-FixtureGit -C $clone -c user.name=Fixture -c user.email=fixture@example.invalid `
        -c commit.gpgSign=false commit-tree $tree -p $Revision -m $Reason
    Assert-Rejected { & $independentBuild @arguments -OutputDirectory $invalid } $Reason
}

function Get-TextSha256([string]$Text) {
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($Text))).ToLowerInvariant()
}

function New-VerificationFixture([string]$Path, [scriptblock]$Edit) {
    $entries = [Collections.Specialized.OrderedDictionary]::new([StringComparer]::Ordinal)
    $entries.Add('payload/PoeWin.exe', 'fixture executable')
    $entries.Add('install/Install.ps1', 'fixture install')
    $entries.Add('install/Uninstall.ps1', 'fixture uninstall')
    $entries.Add('install/Supervise.ps1', 'fixture supervisor')
    $entries.Add('README.md', 'fixture readme')
    $hashes = [ordered]@{}
    foreach ($name in $entries.Keys) { $hashes.Add($name, (Get-TextSha256 $entries[$name])) }
    $manifest = [ordered]@{
        schemaVersion = 1
        version = $Version
        status = 'candidate'
        revision = $Revision
        runtime = 'win-x64'
        sdkVersion = $SdkVersion
        payloadSha256 = $hashes['payload/PoeWin.exe']
        files = $hashes
    }
    & $Edit $manifest $entries
    $entries.Add('release.json', ($manifest | ConvertTo-Json -Depth 3 -Compress))
    $zip = [IO.Compression.ZipFile]::Open($Path, 'Create')
    try {
        foreach ($entry in $entries.GetEnumerator()) {
            $writer = [IO.StreamWriter]::new($zip.CreateEntry($entry.Key).Open())
            try { $writer.Write($entry.Value) }
            finally { $writer.Dispose() }
        }
    } finally { $zip.Dispose() }
}

function Assert-FixtureRejected([scriptblock]$Edit, [string]$Reason) {
    $archive = Join-Path $OutputDirectory 'invalid.zip'
    try {
        New-VerificationFixture $archive $Edit
        Assert-VerificationRejected @{
            Archive = $archive
            Sha256 = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
            Revision = $Revision
            Version = $Version
            Destination = $invalid
        } $Reason
    } finally { [IO.File]::Delete($archive) }
}

$build = Join-Path $PSScriptRoot 'AlphaReleasePackage.ps1'
$verify = Join-Path $PSScriptRoot 'AlphaReleaseVerify.ps1'
$destination = Join-Path $OutputDirectory 'verified'
$invalid = Join-Path $OutputDirectory 'invalid'
$buildArguments = @{ Revision = $Revision; Version = $Version; SdkVersion = $SdkVersion; NuGetConfig = $NuGetConfig }
$firstOutput = Join-Path $OutputDirectory 'first'
$first = & $build @buildArguments -OutputDirectory $firstOutput

$fixture = [IO.Directory]::CreateTempSubdirectory('poe-alpha-fixture-').FullName
try {
    $repository = Split-Path (Split-Path $PSScriptRoot)
    $clone = Join-Path $fixture 'checkout'
    Invoke-FixtureGit clone --quiet --shared --no-checkout -- $repository $clone
    Invoke-FixtureGit -C $clone config core.autocrlf true
    Invoke-FixtureGit -C $clone -c advice.detachedHead=false checkout --quiet --detach $Revision
    $independentBuild = Join-Path $clone 'tests/Poe.Collaboration.Integration.Tests/AlphaReleasePackage.ps1'
    Copy-Item -LiteralPath $build -Destination $independentBuild -Force
    [IO.File]::WriteAllText((Join-Path $clone '.git/info/attributes'), "install/Supervise.ps1 export-ignore`n")
    [IO.File]::AppendAllText((Join-Path $clone 'README.md'), "`nDirty tracked documentation.`n")
    [IO.File]::AppendAllText((Join-Path $clone 'src/PoeWin/Program.cs'), "`nThis dirty edit would fail compilation.`n")
    [IO.File]::WriteAllText((Join-Path $clone 'install/Untracked.ps1'), "throw 'untracked fixture'`n")
    [IO.File]::WriteAllText((Join-Path $clone 'docs/staged.md'), "Staged documentation fixture.`n")
    Invoke-FixtureGit -C $clone -c core.autocrlf=false add docs/staged.md

    Invoke-FixtureGit -C $clone -c user.name=Fixture -c user.email=fixture@example.invalid -c tag.gpgSign=false `
        tag -a package-check -m 'Annotation for the exact commit guard' $Revision
    $tagObject = Invoke-FixtureGit -C $clone rev-parse refs/tags/package-check
    $notCommit = $buildArguments.Clone()
    $notCommit.Revision = $tagObject
    Assert-Rejected { & $independentBuild @notCommit -OutputDirectory $invalid } 'Supply the full SHA of a commit in this checkout.'
    $notCommit.Revision = '0' * 40
    Assert-Rejected { & $independentBuild @notCommit -OutputDirectory $invalid } 'Supply the full SHA of a commit in this checkout.'

    $second = & $independentBuild @buildArguments -OutputDirectory (Join-Path $OutputDirectory 'rebuild')

    # Build from fixture commits without checking out a symlink or changing the working files.
    Assert-FixtureBuildRejected {
        Set-FixtureTreeEntry 'fixture-link' '120000' 'README.md'
    } 'Candidate source tree contains an unsupported file or path.'
    $lockDirectory = 'tests/Poe.Collaboration.Integration.Tests/AlphaReleaseLocks'
    Assert-FixtureBuildRejected {
        Invoke-FixtureGit -C $clone update-index --force-remove -- "$lockDirectory/Restore.targets"
    } 'Candidate source is missing its Windows restore lock configuration.'
    Assert-FixtureBuildRejected {
        # Stale requested ranges invalidate either lock while leaving all packages available to an unlocked restore.
        foreach ($name in @('PoeWin.lock.json', 'PoeWin.seats.lock.json')) {
            $path = "$lockDirectory/$name"
            $lock = Get-Content -Raw -LiteralPath (Join-Path $clone $path) | ConvertFrom-Json -AsHashtable
            $lock.dependencies['net10.0']['SQLitePCLRaw.provider.winsqlite3']['requested'] = '[0.0.0]'
            Set-FixtureTreeEntry $path '100644' (($lock | ConvertTo-Json -Depth 16) + "`n")
        }
    } 'Candidate restore failed.'
} finally {
    # Git for Windows creates read-only loose objects in the fixture repository.
    # Limit forced cleanup to the private disposable clone, never the source checkout.
    Remove-Item -LiteralPath $fixture -Recurse -Force -ErrorAction Stop
}
if (Test-Path -LiteralPath $fixture) { throw 'Disposable package checkout was not removed.' }

if ($first.Sha256 -cne $second.Sha256 -or $first.PayloadSha256 -cne $second.PayloadSha256) {
    throw ('Independent builds differ. ZIP {0} / {1}; executable {2} / {3}.' -f
        $first.Sha256, $second.Sha256, $first.PayloadSha256, $second.PayloadSha256)
}
$checksum = "$($first.Sha256)  $([IO.Path]::GetFileName($first.Archive))`n"
if ((Get-Content -Raw -LiteralPath $first.Checksum) -cne $checksum -or
    (Get-Content -Raw -LiteralPath $second.Checksum) -cne $checksum) {
    throw 'Candidate checksum sidecar differs from the ZIP digest.'
}
$zip = [IO.Compression.ZipFile]::OpenRead($first.Archive)
try {
    foreach ($entry in $zip.Entries) {
        if ($entry.LastWriteTime.DateTime -ne [DateTime]::new(1980, 1, 1) -or $entry.ExternalAttributes -ne 0) {
            throw 'Candidate ZIP entry metadata differs from the reproducible format.'
        }
    }
} finally { $zip.Dispose() }
Write-Host "PASS independent source snapshots produced the same ZIP SHA-256 $($first.Sha256) and executable SHA-256 $($first.PayloadSha256)"

# Exercise the guard even when a stale launcher reports a version successfully.
& {
    function dotnet { $global:LASTEXITCODE = 0; '10.0.9999' }
    Assert-Rejected { & $build @buildArguments -OutputDirectory $invalid } "The candidate requires .NET SDK $SdkVersion."
}

# A stand-in publish returns a framework-dependent executable and its companion files.
& {
    function dotnet {
        $global:LASTEXITCODE = 0
        if ($args[0] -eq '--version') { return $SdkVersion }
        if ($args[0] -eq 'publish') {
            $publish = $args[[Array]::IndexOf($args, '-o') + 1]
            [void][IO.Directory]::CreateDirectory($publish)
            foreach ($name in $fixtureFiles) { [IO.File]::WriteAllText((Join-Path $publish $name), 'fixture') }
        }
    }
    foreach ($fixtureFiles in @(@('PoeWin.exe','PoeWin.dll'), @('PoeWin.exe','PoeWin.runtimeconfig.json'), @())) {
        Assert-Rejected { & $build @buildArguments -OutputDirectory $invalid } 'The installer requires a single-file Windows payload.'
    }
}

$verifyArguments = @{ Archive = $first.Archive; Sha256 = '0' * 64; Revision = $Revision; Version = $Version; Destination = $invalid }
Assert-VerificationRejected $verifyArguments 'Candidate archive SHA-256 mismatch.'
$verifyArguments.Sha256 = $first.Sha256
$manifestMismatch = 'Candidate manifest does not match the expected revision, version and runtime.'
$verifyArguments.Version = if ($Version -eq '0.1-preview') { '0.1-alpha' } else { '0.1-preview' }
Assert-VerificationRejected $verifyArguments $manifestMismatch
$verifyArguments.Version = $Version
$verifyArguments.Revision = '0' * 40
Assert-VerificationRejected $verifyArguments $manifestMismatch
$verifyArguments.Revision = $Revision
$verifyArguments.Destination = $destination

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

# Each fixture receives an independently recomputed outer digest.
Assert-FixtureRejected { param($manifest) $manifest.status = 'final' } $manifestMismatch
Assert-FixtureRejected { param($manifest) $manifest.runtime = 'linux-x64' } $manifestMismatch
Assert-FixtureRejected { param($manifest) $manifest.schemaVersion = 2 } $manifestMismatch
Assert-FixtureRejected { param($manifest) $manifest.schemaVersion = '1' } $manifestMismatch
foreach ($member in @('status','runtime','revision','version')) {
    Assert-FixtureRejected { param($manifest) $manifest[$member] = @($manifest[$member]) } $manifestMismatch
}
Assert-FixtureRejected { param($manifest) $manifest.payloadSha256 = @($manifest.payloadSha256) } 'Candidate executable SHA-256 mismatch.'
Assert-FixtureRejected { param($manifest) $manifest.files['README.md'] = @($manifest.files['README.md']) } 'Candidate file SHA-256 mismatch.'
Assert-FixtureRejected {
    param($manifest, $entries)
    $entries.Remove('install/Install.ps1')
    $manifest.files.Remove('install/Install.ps1')
} 'Missing candidate file install/Install.ps1.'
Assert-FixtureRejected {
    param($manifest, $entries)
    $entries.Remove('install/Uninstall.ps1')
    $manifest.files.Remove('install/Uninstall.ps1')
} 'Missing candidate file install/Uninstall.ps1.'
Assert-FixtureRejected {
    param($manifest, $entries)
    $entries.Remove('install/Supervise.ps1')
    $manifest.files.Remove('install/Supervise.ps1')
} 'Missing candidate file install/Supervise.ps1.'
Assert-FixtureRejected {
    param($manifest, $entries)
    $entries['payload/PoeWin.exe'] = 'replacement executable'
    $manifest.files['payload/PoeWin.exe'] = Get-TextSha256 $entries['payload/PoeWin.exe']
} 'Candidate executable SHA-256 mismatch.'
Assert-FixtureRejected { param($manifest, $entries) $entries['README.md'] = 'tampered readme' } 'Candidate file SHA-256 mismatch.'
Assert-FixtureRejected { param($manifest, $entries) $entries.Add('install/Extra.ps1', 'extra file') } 'Candidate files do not match the manifest.'
Assert-FixtureRejected { param($manifest, $entries) $entries.Remove('README.md') } 'Candidate files do not match the manifest.'
Assert-FixtureRejected {
    param($manifest, $entries)
    $entries.Remove('README.md')
    $entries.Add('install/Extra.ps1', 'replacement file')
} 'Candidate files do not match the manifest.'
Assert-FixtureRejected { param($manifest, $entries) $entries.Add('../escaped.txt', 'outside') } 'Candidate archive contains an invalid or duplicate file path.'
Assert-FixtureRejected { param($manifest, $entries) $entries.Add('/absolute.txt', 'absolute') } 'Candidate archive contains an invalid or duplicate file path.'
Assert-FixtureRejected { param($manifest, $entries) $entries.Add('readme.md', 'duplicate') } 'Candidate archive contains an invalid or duplicate file path.'
Assert-FixtureRejected {
    param($manifest, $entries)
    $entries.Add('install/NUL.ps1', 'reserved device name')
    $manifest.files.Add('install/NUL.ps1', (Get-TextSha256 $entries['install/NUL.ps1']))
} 'Candidate archive contains an invalid or duplicate file path.'

Write-Host "PASS verified $Version Windows x64 candidate at revision $Revision with .NET SDK $SdkVersion"
$first
