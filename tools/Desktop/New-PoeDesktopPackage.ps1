#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{40}\z', Options = 'None')][string]$Revision,
    # An MSIX build must not be able to use the unpackaged history, even after losing identity.
    [ValidatePattern('\A[A-Za-z0-9.-]{3,50}_[a-z0-9]{13}\z', Options = 'None')][string]$StoreFamily,
    # Optional code-signing certificate with its private key, supplied by whoever builds the candidate (for example
    # Get-Item Cert:\CurrentUser\My\<thumbprint>). The repository and CI hold no publisher credential.
    [Security.Cryptography.X509Certificates.X509Certificate2]$SigningCertificate
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'PackageFiles.ps1')
. (Join-Path $PSScriptRoot 'PackageInstallerBuilder.ps1')

function Set-PoeDesktopSignature([string]$Path, [string]$Signer) {
    if ($Path.EndsWith('.ps1', [StringComparison]::Ordinal)) {
        # The BOM keeps PowerShell and the Authenticode provider in agreement on non-ASCII script text.
        $bytes = [IO.File]::ReadAllBytes($Path)
        if ($bytes.Length -lt 3 -or $bytes[0] -ne 0xEF -or $bytes[1] -ne 0xBB -or $bytes[2] -ne 0xBF) {
            [IO.File]::WriteAllBytes($Path, [byte[]](@(0xEF, 0xBB, 0xBF) + $bytes))
        }
    }
    $null = Set-AuthenticodeSignature -LiteralPath $Path -Certificate $SigningCertificate -HashAlgorithm SHA256
    # The build machine need not trust the publisher. Require an intact signature from the supplied certificate.
    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    if (!$signature.SignerCertificate -or (Get-PoeDesktopCertificateSha256 $signature.SignerCertificate) -cne $Signer -or
        [string]$signature.Status -cin 'NotSigned', 'HashMismatch', 'NotSupportedFileFormat', 'Incompatible') {
        throw "Authenticode signing failed for $([IO.Path]::GetFileName($Path))."
    }
}

$repository = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).ProviderPath
$head = & git -C $repository rev-parse HEAD
if ($LASTEXITCODE -ne 0 -or $head -cne $Revision) { throw 'Check out the requested full revision before rebuilding the Desktop package.' }
$changes = & git -C $repository status --porcelain --untracked-files=all
if ($LASTEXITCODE -ne 0 -or $changes) { throw 'Build the Desktop package from a clean checkout.' }

if ($SigningCertificate) {
    if (!$IsWindows) { throw 'Authenticode signing of the Desktop package requires Windows.' }
    if (!$SigningCertificate.HasPrivateKey) { throw 'Supply the signing certificate with its private key.' }
}

$outputPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
if (Test-Path -LiteralPath $outputPath) { throw 'Choose a new package output directory.' }
$archiveName = "PoeDesktop-preview-win-x64-$Revision.zip"
$installerName = "Install-PoeDesktop-preview-win-x64-$Revision.ps1"
$desktopSource = Join-Path $repository 'src/Poe.Desktop'
Assert-PoeDesktopFileNames @(Get-ChildItem -LiteralPath $desktopSource -Force -File -Filter '*.ps1' | ForEach-Object Name) $desktopScripts

$build = [IO.Directory]::CreateTempSubdirectory('poe-desktop-build-')
$staged = $null
try {
    $published = Join-Path $build.FullName 'publish'
    & dotnet publish (Join-Path $repository 'src/Poe.Desktop.Host') -m:1 -r win-x64 -c Release -o $published `
        --self-contained true "-p:PoeStoreFamily=$StoreFamily" '-p:PublishSingleFile=true' '-p:DebugType=embedded' '-p:ContinuousIntegrationBuild=true' '-p:NuGetLockFilePath=obj/desktop.packages.lock.json' | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'Desktop host publish failed.' }
    # PoeWin's console runtime configuration and the IIS hosting shim are build outputs for other entry points.
    $hostFile = Join-Path $published 'Poe.Desktop.Host.exe'
    $allowedOutputs = @('Poe.Desktop.Host.exe', 'PoeWin.runtimeconfig.json', 'aspnetcorev2_inprocess.dll')
    $unexpected = Get-ChildItem -LiteralPath $published -Force |
        Where-Object { $_.PSIsContainer -or $_.Name -cnotin $allowedOutputs }
    if (!(Test-Path -LiteralPath $hostFile -PathType Leaf) -or $unexpected) {
        throw 'Desktop publish produced an unexpected file set for the single-file host.'
    }

    $payload = Join-Path $build.FullName 'payload'
    [void][IO.Directory]::CreateDirectory($payload)
    foreach ($name in $desktopFiles) {
        $file = if ($name -ceq 'Poe.Desktop.Host.exe') { $hostFile } else { Join-Path $desktopSource $name }
        [IO.File]::Copy($file, (Join-Path $payload $name))
    }
    $signerSha256 = $null
    if ($SigningCertificate) {
        $signerSha256 = Get-PoeDesktopCertificateSha256 $SigningCertificate
        foreach ($name in $desktopSignedFiles) {
            Set-PoeDesktopSignature (Join-Path $payload $name) $signerSha256
        }
    }

    $parentPath = [IO.Path]::GetDirectoryName($outputPath)
    [void][IO.Directory]::CreateDirectory($parentPath)
    $staged = (New-Item -Path (Join-Path $parentPath ('.poe-desktop-' + [guid]::NewGuid().ToString('N'))) -ItemType Directory).FullName
    $archivePath = Join-Path $staged $archiveName
    $hashes = [ordered]@{}
    $entryTime = [DateTimeOffset]::new(1980, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
    $zip = [IO.Compression.ZipFile]::Open($archivePath, 'Create')
    try {
        foreach ($name in $desktopFiles) {
            # Digest the final, possibly signed, bytes that go into the archive.
            $file = Join-Path $payload $name
            $entry = $zip.CreateEntry($name, 'Optimal')
            $entry.LastWriteTime = $entryTime
            $entry.ExternalAttributes = 0
            $source = [IO.File]::OpenRead($file)
            try {
                $hashes.Add($name, (Get-FileHash -InputStream $source -Algorithm SHA256).Hash.ToLowerInvariant())
                $source.Position = 0
                $entryStream = $entry.Open()
                try { $source.CopyTo($entryStream) }
                finally { $entryStream.Dispose() }
            } finally { $source.Dispose() }
        }
        $manifest = [ordered]@{ schemaVersion = 1; runtime = 'win-x64'; revision = $Revision; files = $hashes }
        $entry = $zip.CreateEntry($desktopManifest, 'Optimal')
        $entry.LastWriteTime = $entryTime
        $entry.ExternalAttributes = 0
        $writer = [IO.StreamWriter]::new($entry.Open())
        try { $writer.WriteLine(($manifest | ConvertTo-Json -Depth 3 -Compress)) }
        finally { $writer.Dispose() }
    } finally { $zip.Dispose() }

    $sha256 = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText("$archivePath.sha256", "$sha256  $archiveName`n")
    $installerPath = Join-Path $staged $installerName
    New-PoeDesktopInstaller $installerPath $sha256 $Revision $signerSha256
    if ($SigningCertificate) { Set-PoeDesktopSignature $installerPath $signerSha256 }
    $installerSha256 = (Get-FileHash -LiteralPath $installerPath -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText("$installerPath.sha256", "$installerSha256  $installerName`n")
    [IO.Directory]::Move($staged, $outputPath)
    [pscustomobject]@{
        Archive = Join-Path $outputPath $archiveName
        Installer = Join-Path $outputPath $installerName
        InstallerSha256 = $installerSha256
        Sha256 = $sha256
        HostSha256 = $hashes['Poe.Desktop.Host.exe']
        Revision = $Revision
        SignerSha256 = $signerSha256
    }
} finally {
    if ($staged -and [IO.Directory]::Exists($staged)) { [IO.Directory]::Delete($staged, $true) }
    $build.Delete($true)
}
