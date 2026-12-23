$desktopScripts = @(
    'BackgroundReview.ps1'
    'Capture.ps1'
    'DesktopDiff.ps1'
    'ReviewBrief.ps1'
    'ReviewDiff.ps1'
    'ReviewSource.ps1'
    'RoundtableTransport.ps1'
    'RoundtableUi.ps1'
    'Start-PoeDesktop.ps1'
)
$desktopFiles = $desktopScripts + @('Desktop.xaml', 'Poe.Desktop.Host.exe')
# Desktop.xaml and package.json cannot carry an Authenticode signature. The manifest digests cover them.
$desktopSignedFiles = $desktopScripts + @('Poe.Desktop.Host.exe')
$desktopManifest = 'package.json'

function Assert-PoeDesktopFileNames([string[]]$Actual, [string[]]$Expected) {
    $remaining = [Collections.Generic.HashSet[string]]::new($Expected, [StringComparer]::Ordinal)
    foreach ($name in $Actual) {
        if (!$remaining.Remove($name)) { throw 'The Desktop package contains an unexpected or duplicate file name.' }
    }
    if ($remaining.Count) { throw 'The Desktop package is missing a required file.' }
}

# The signer is pinned by the SHA-256 of the whole certificate, supplied out of band like the ZIP digest.
function Get-PoeDesktopCertificateSha256([Security.Cryptography.X509Certificates.X509Certificate2]$Certificate) {
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($Certificate.RawData)).ToLowerInvariant()
}

# Decide from recorded signature facts so every outcome, including acceptance, is testable without a trusted
# certificate. Each record has Name, Status, StatusMessage and SignerSha256. Every signable file must be signed,
# unchanged and from the expected publisher before trust is considered, so a mixed package names the odd file.
function Assert-PoeDesktopSignatures([object[]]$Signatures, [string]$ExpectedSigner, [bool]$PublisherTrusted) {
    Assert-PoeDesktopFileNames @($Signatures | ForEach-Object Name) $desktopSignedFiles
    foreach ($signature in $Signatures) {
        if ($signature.Status -ceq 'HashMismatch') { throw "Desktop package file $($signature.Name) changed after it was signed." }
        if ($signature.Status -ceq 'NotSigned' -or !$signature.SignerSha256) { throw "Desktop package file $($signature.Name) is not signed." }
        if ($signature.SignerSha256 -cne $ExpectedSigner) { throw "Desktop package file $($signature.Name) is signed by a different publisher." }
    }
    foreach ($signature in $Signatures) {
        if ($signature.Status -cne 'Valid') {
            throw "Windows does not trust the Desktop package signature on $($signature.Name): $($signature.StatusMessage)"
        }
    }
    if (!$PublisherTrusted) {
        throw 'The expected Desktop package publisher is not in Trusted Publishers for this Windows account, so PowerShell would refuse the downloaded scripts.'
    }
}

function Assert-PoeDesktopDirectory([string]$Path) {
    $directory = [IO.DirectoryInfo]::new($Path)
    while ($directory) {
        if (!$directory.Exists -or ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'The destination parent must be an existing directory with no redirected or linked ancestors.'
        }
        $directory = $directory.Parent
    }
}

# Mirror PowerShell's own publisher check: the current user's view of Trusted Publishers, which includes machine
# and Group Policy entries, with no matching entry in Untrusted Certificates.
function Test-PoeDesktopTrustedPublisher([Security.Cryptography.X509Certificates.X509Certificate2]$Certificate) {
    $expected = Get-PoeDesktopCertificateSha256 $Certificate
    $found = @{}
    foreach ($name in 'TrustedPublisher', 'Disallowed') {
        $store = [Security.Cryptography.X509Certificates.X509Store]::new($name, 'CurrentUser')
        try {
            $store.Open('ReadOnly')
            $found[$name] = [bool]@($store.Certificates | Where-Object { (Get-PoeDesktopCertificateSha256 $_) -ceq $expected }).Count
        } finally { $store.Dispose() }
    }
    $found['TrustedPublisher'] -and !$found['Disallowed']
}

function Copy-PoeDesktopEntry([IO.Compression.ZipArchiveEntry]$Entry, [string]$Path, [long]$Limit) {
    if ($Entry.ExternalAttributes -ne 0 -or $Entry.Length -lt 1 -or $Entry.Length -gt $Limit) {
        throw 'The Desktop package entry has invalid attributes or size.'
    }
    $source = $Entry.Open()
    try {
        $output = [IO.File]::Open($Path, 'CreateNew')
        try {
            $buffer = [byte[]]::new(65536)
            while (($read = $source.Read($buffer, 0, $buffer.Length)) -gt 0) {
                if ($output.Length + $read -gt $Entry.Length) { throw 'The Desktop package entry extends beyond its declared length.' }
                $output.Write($buffer, 0, $read)
            }
            if ($output.Length -ne $Entry.Length) { throw 'The Desktop package entry ended early.' }
        } finally { $output.Dispose() }
    } finally { $source.Dispose() }
}

function Get-PoeDesktopZone([string]$Path) {
    if (Get-Item -LiteralPath $Path -Stream '*' | Where-Object Stream -eq 'Zone.Identifier') {
        Get-Content -LiteralPath $Path -Stream 'Zone.Identifier' -Raw
    }
}

function Assert-PoeDesktopLocalPath([string]$Path, [string]$Root) {
    if (!$Root -or $Path -notmatch '\A[A-Z]:\\' -or
        !$Path.StartsWith($Root.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Choose a destination under the current user profile on a local drive.'
    }
    $volume = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($Path))
    if ($volume.DriveType -ne 'Fixed' -or $volume.DriveFormat -ne 'NTFS' -or
        $Path.Substring(3) -match '(?:[. ](?:\\|\z)|[:<>"|?*]|(?:\A|\\)(?:CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³])(?=\.|\\|\z))') {
        throw 'Choose an ordinary directory path on a local fixed NTFS drive.'
    }
}

function Assert-PoeDesktopOwnedDirectory([string]$Path) {
    Assert-PoeDesktopDirectory $Path
    $owner = (Get-Acl -LiteralPath $Path).GetOwner([Security.Principal.SecurityIdentifier])
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    try {
        $principal = [Security.Principal.WindowsPrincipal]::new($identity)
        if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) -or !$identity.User.Equals($owner)) {
            throw 'Run the installer unelevated in a directory owned by your Windows account.'
        }
    } finally { $identity.Dispose() }
}

function Assert-PoeDesktopInstallLocation([string]$DestinationPath, [string]$ParentPath) {
    Assert-PoeDesktopLocalPath $DestinationPath ([Environment]::GetFolderPath('LocalApplicationData'))
    Assert-PoeDesktopOwnedDirectory $ParentPath
}

function Install-PoeDesktopFiles {
    param(
        [string]$Archive,
        [string]$Sha256,
        [string]$Revision,
        [string]$Destination,
        [string]$SignerSha256,
        [object]$SourceZone
    )
    if ($SignerSha256) {
        if (!$IsWindows) { throw 'Checking the Desktop package signer requires Windows.' }
        $SignerSha256 = $SignerSha256.ToLowerInvariant()
    }
    $archiveItem = Get-Item -LiteralPath $Archive -Force
    if ($archiveItem -isnot [IO.FileInfo] -or ($archiveItem.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Supply a regular Desktop package archive file.'
    }
    $destinationProvider = $null
    $destinationDrive = $null
    $destinationPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination, [ref]$destinationProvider, [ref]$destinationDrive)
    if ($destinationProvider.Name -ne 'FileSystem') { throw 'The Desktop package destination must be in the file system.' }
    $destinationPath = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($destinationPath))
    $parentPath = [IO.Path]::GetDirectoryName($destinationPath)
    if (!$parentPath -or (Test-Path -LiteralPath $destinationPath)) { throw 'Choose a fresh Desktop package destination.' }
    Assert-PoeDesktopDirectory $parentPath

    if ($IsWindows) { Assert-PoeDesktopInstallLocation $destinationPath $parentPath }

    $staged = $null
    $file = [IO.File]::OpenRead($archiveItem.FullName)
    try {
        if ($file.Length -gt 256MB -or (Get-FileHash -InputStream $file -Algorithm SHA256).Hash -ine $Sha256) {
            throw 'Desktop package archive SHA-256 mismatch or archive exceeds the size limit.'
        }
        $file.Position = 0
        $zip = [IO.Compression.ZipArchive]::new($file, 'Read', $true)
        try {
            Assert-PoeDesktopFileNames @($zip.Entries | ForEach-Object FullName) ($desktopFiles + $desktopManifest)
            $staged = (New-Item -Path (Join-Path $parentPath ('.poe-desktop-' + [guid]::NewGuid().ToString('N'))) -ItemType Directory).FullName
            $manifestPath = Join-Path $staged $desktopManifest
            Copy-PoeDesktopEntry $zip.GetEntry($desktopManifest) $manifestPath 16KB
            $jsonBytes = [ReadOnlyMemory[byte]]::new([IO.File]::ReadAllBytes($manifestPath))
            $manifest = [Text.Json.JsonDocument]::Parse($jsonBytes, [Text.Json.JsonDocumentOptions]::new())
            try {
                $root = $manifest.RootElement
                Assert-PoeDesktopFileNames @($root.EnumerateObject() | ForEach-Object Name) @('schemaVersion', 'runtime', 'revision', 'files')
                if ($root.GetProperty('schemaVersion').GetInt32() -ne 1 -or $root.GetProperty('runtime').GetString() -cne 'win-x64' -or
                    $root.GetProperty('revision').GetString() -cne $Revision) {
                    throw 'Desktop package manifest does not match the required schema, runtime and revision.'
                }
                $hashes = $root.GetProperty('files')
                Assert-PoeDesktopFileNames @($hashes.EnumerateObject() | ForEach-Object Name) $desktopFiles
                foreach ($name in $desktopFiles) {
                    $digest = $hashes.GetProperty($name).GetString()
                    if ($digest -cnotmatch '\A[0-9a-f]{64}\z') { throw 'Desktop package manifest contains an invalid file SHA-256.' }
                    $limit = if ($name -ceq 'Poe.Desktop.Host.exe') { 256MB } else { 1MB }
                    $path = Join-Path $staged $name
                    Copy-PoeDesktopEntry $zip.GetEntry($name) $path $limit
                    if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ine $digest) {
                        throw "Desktop package file SHA-256 mismatch for $name."
                    }
                }
            } finally { $manifest.Dispose() }

            if ($SignerSha256) {
                $signatures = foreach ($name in $desktopSignedFiles) {
                    $signature = Get-AuthenticodeSignature -LiteralPath (Join-Path $staged $name)
                    [pscustomobject]@{
                        Name = $name
                        Status = [string]$signature.Status
                        StatusMessage = $signature.StatusMessage
                        SignerSha256 = if ($signature.SignerCertificate) { Get-PoeDesktopCertificateSha256 $signature.SignerCertificate }
                        Certificate = $signature.SignerCertificate
                    }
                }
                $publisher = @($signatures | Where-Object SignerSha256 -ceq $SignerSha256) | Select-Object -First 1
                Assert-PoeDesktopSignatures $signatures $SignerSha256 ([bool]$publisher -and (Test-PoeDesktopTrustedPublisher $publisher.Certificate))
            }

            # Carry the archive's Internet-zone mark forward so PowerShell still applies the operator's policy.
            # Never remove or relax it here: the pinned digest proves integrity, not that this machine trusts the publisher.
            if ($IsWindows) {
                $zone = Get-PoeDesktopZone $archiveItem.FullName
                if ($null -eq $zone) { $zone = $SourceZone }
                if ($null -ne $zone) {
                    foreach ($name in ($desktopFiles + $desktopManifest)) {
                        Set-Content -LiteralPath (Join-Path $staged $name) -Stream 'Zone.Identifier' -Value $zone -NoNewline
                    }
                }
            }
            [IO.Directory]::Move($staged, $destinationPath)
            Get-Item -LiteralPath $destinationPath
        } finally { $zip.Dispose() }
    } finally {
        $file.Dispose()
        if ($staged -and [IO.Directory]::Exists($staged)) { [IO.Directory]::Delete($staged, $true) }
    }
}
