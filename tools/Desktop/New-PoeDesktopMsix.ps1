#Requires -Version 7.4
# Build only. This script does not install, sign, upload or change publisher trust.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{40}\z', Options = 'None')][string]$Revision,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][string]$Name,
    [Parameter(Mandatory)][string]$Publisher,
    [Parameter(Mandatory)][string]$PublisherDisplayName,
    [Parameter(Mandatory)][string]$DisplayName,
    [Parameter(Mandatory)][string]$Version
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'PackageFiles.ps1')
. (Join-Path $PSScriptRoot 'Store/StoreLayout.ps1')

if (!$IsWindows -or ![Environment]::Is64BitProcess) { throw 'Build the Store package on Windows x64.' }
$manifest = New-PoeStoreManifest $Name $Publisher $PublisherDisplayName $DisplayName $Version
Add-Type -Path (Join-Path $PSScriptRoot 'Store/PackageIdentity.cs')
$family = [PoeStoreIdentity]::Family($Name, $Publisher)
if (!$family.StartsWith($Name + '_', [StringComparison]::Ordinal)) { throw 'Unexpected Store identity.' }
$makeAppx = Get-PoeMakeAppx
$csc = Join-Path ([Environment]::GetFolderPath('Windows')) 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$outputPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
if (Test-Path -LiteralPath $outputPath) { throw 'Choose a fresh MSIX output directory.' }
$work = [IO.Directory]::CreateTempSubdirectory('poe-store-')
$staged = $null
try {
    # Only consume the clean, revision-checked build made here. Never repackage an external download.
    $build = & (Join-Path $PSScriptRoot 'New-PoeDesktopPackage.ps1') -Revision $Revision -StoreFamily $family -OutputDirectory (Join-Path $work.FullName 'build')
    $layout = $work.CreateSubdirectory('layout').FullName
    $file = [IO.File]::OpenRead($build.Archive)
    try {
        if ((Get-FileHash -InputStream $file).Hash -ine $build.Sha256) { throw 'Desktop build digest changed.' }
        $file.Position = 0
        $zip = [IO.Compression.ZipArchive]::new($file, 'Read', $true)
        try {
            Assert-PoeDesktopFileNames @($zip.Entries | ForEach-Object FullName) ($desktopFiles + $desktopManifest)
            foreach ($entry in $zip.Entries) {
                Copy-PoeDesktopEntry $entry (Join-Path $layout $entry.FullName) 256MB
            }
        } finally { $zip.Dispose() }
    } finally { $file.Dispose() }

    $manifest.Save((Join-Path $layout 'AppxManifest.xml'))
    New-PoeStoreAssets (Join-Path $layout 'Assets')
    $launcher = Join-Path $layout 'PoeDesktop.exe'
    & $csc /nologo /noconfig /target:winexe /platform:x64 /optimize+ /warnaserror+ /reference:System.dll "/out:$launcher" (Join-Path $PSScriptRoot 'Store/Launcher.cs') | Out-Host
    if ($LASTEXITCODE -ne 0 -or ![IO.File]::Exists($launcher)) { throw 'Desktop launcher build failed.' }

    $parent = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($outputPath))
    $staged = $parent.CreateSubdirectory('.poe-store-' + [guid]::NewGuid().ToString('N')).FullName
    $nameOnDisk = "PoeDesktop-$Version-x64-$Revision.msix"
    $package = Join-Path $staged $nameOnDisk
    & $makeAppx pack /d $layout /p $package /no | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'MSIX packing failed.' }
    Assert-PoeStorePackage $package $layout
    $hash = (Get-FileHash -LiteralPath $package).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText("$package.sha256", "$hash  $nameOnDisk" + [Environment]::NewLine)
    [IO.Directory]::Move($staged, $outputPath)
    [pscustomobject]@{
        Package = Join-Path $outputPath $nameOnDisk
        Sha256 = $hash
        Revision = $Revision
        Version = $Version
        HostSha256 = $build.HostSha256
    }
} finally {
    $work.Delete($true)
    if ($staged -and [IO.Directory]::Exists($staged)) { [IO.Directory]::Delete($staged, $true) }
}
