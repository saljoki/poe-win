#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{40}\z', Options = 'None')][string]$Revision
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'PackageFiles.ps1')

$repository = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).ProviderPath
$head = & git -C $repository rev-parse HEAD
if ($LASTEXITCODE -ne 0 -or $head -cne $Revision) { throw 'Check out the requested full revision before rebuilding the Desktop package.' }
$changes = & git -C $repository status --porcelain --untracked-files=all
if ($LASTEXITCODE -ne 0 -or $changes) { throw 'Build the Desktop package from a clean checkout.' }

$outputPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
if (Test-Path -LiteralPath $outputPath) { throw 'Choose a new package output directory.' }
$archiveName = "PoeDesktop-preview-win-x64-$Revision.zip"
$desktopSource = Join-Path $repository 'src/Poe.Desktop'
Assert-PoeDesktopFileNames @(Get-ChildItem -LiteralPath $desktopSource -Force -File -Filter '*.ps1' | ForEach-Object Name) $desktopScripts

$build = [IO.Directory]::CreateTempSubdirectory('poe-desktop-build-')
$staged = $null
try {
    $published = Join-Path $build.FullName 'publish'
    & dotnet publish (Join-Path $repository 'src/Poe.Desktop.Host') -m:1 -r win-x64 -c Release -o $published `
        --self-contained true '-p:PublishSingleFile=true' '-p:DebugType=embedded' '-p:ContinuousIntegrationBuild=true' '-p:NuGetLockFilePath=obj/desktop.packages.lock.json' | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'Desktop host publish failed.' }
    # PoeWin's console runtime configuration and the IIS hosting shim are build outputs for other entry points.
    $hostFile = Join-Path $published 'Poe.Desktop.Host.exe'
    $allowedOutputs = @('Poe.Desktop.Host.exe', 'PoeWin.runtimeconfig.json', 'aspnetcorev2_inprocess.dll')
    $unexpected = Get-ChildItem -LiteralPath $published -Force |
        Where-Object { $_.PSIsContainer -or $_.Name -cnotin $allowedOutputs }
    if (!(Test-Path -LiteralPath $hostFile -PathType Leaf) -or $unexpected) {
        throw 'Desktop publish produced an unexpected file set for the single-file host.'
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
            $file = if ($name -ceq 'Poe.Desktop.Host.exe') { $hostFile } else { Join-Path $desktopSource $name }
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
    [IO.Directory]::Move($staged, $outputPath)
    [pscustomobject]@{
        Archive = Join-Path $outputPath $archiveName
        Sha256 = $sha256
        HostSha256 = $hashes['Poe.Desktop.Host.exe']
        Revision = $Revision
    }
} finally {
    if ($staged -and [IO.Directory]::Exists($staged)) { [IO.Directory]::Delete($staged, $true) }
    $build.Delete($true)
}
