#Requires -Version 7.4
# Prints an offline, non-secret summary of a Poe Desktop preview installation for acceptance evidence and support.
# It changes no file, setting or process, makes no network request and reads no review history, environment
# variable, credential or user name. Paths in your profile are shown from %USERPROFILE% or %LOCALAPPDATA%. Other
# paths are not shown. Read the output before you share it.
[CmdletBinding()]
param(
    # The installed preview folder: the -Destination given to Install-PoeDesktopPackage.ps1.
    [string]$PackageDirectory,
    # The candidate ZIP, to report its SHA-256 and download mark.
    [string]$Archive
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'PackageFiles.ps1')

$comparison = if ($IsWindows) { [StringComparison]::OrdinalIgnoreCase } else { [StringComparison]::Ordinal }
$separator = [IO.Path]::DirectorySeparatorChar
$localAppData = [IO.Path]::TrimEndingDirectorySeparator([Environment]::GetFolderPath('LocalApplicationData'))
$userProfile = [IO.Path]::TrimEndingDirectorySeparator([Environment]::GetFolderPath('UserProfile'))

function Format-PoeDiagnosticPath([string]$Path) {
    # LocalAppData usually sits inside the profile, so it is checked first.
    foreach ($root in @(@('%LOCALAPPDATA%', $localAppData), @('%USERPROFILE%', $userProfile))) {
        $base = $root[1]
        if ($base.Length -gt 1 -and ($Path.Equals($base, $comparison) -or $Path.StartsWith($base + $separator, $comparison))) {
            return $root[0] + $Path.Substring($base.Length)
        }
    }
    'a folder outside your user profile (not shown)'
}

function Resolve-PoeDiagnosticPath([string]$Path) {
    $provider = $null
    $drive = $null
    $resolved = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path, [ref]$provider, [ref]$drive)
    if ($provider.Name -ne 'FileSystem') { throw 'Give a file system path.' }
    [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($resolved))
}

function Select-PoeDiagnosticValue($Value, [string]$Pattern) {
    $text = [string]$Value
    if ($text -cmatch $Pattern) { $text } else { 'not recognised' }
}

function Get-PoeDiagnosticMark([string]$Path) {
    if (!(Get-Item -LiteralPath $Path -Stream '*' -Force | Where-Object Stream -EQ 'Zone.Identifier')) { return 'none' }
    # Only the zone number is shown. The mark can also record the download address, which stays private.
    $zone = Get-Content -LiteralPath $Path -Stream 'Zone.Identifier' -Raw
    if ($zone -cmatch '(?m)^ZoneId=([0-9])\r?$') { "ZoneId=$($Matches[1])" } else { 'present, zone not recognised' }
}

function Get-PoeDiagnosticSha256([string]$Path) {
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

'Poe Desktop diagnostics (offline, read-only)'
"Collected: $([DateTimeOffset]::UtcNow.ToString('yyyy-MM-dd HH:mm', [Globalization.CultureInfo]::InvariantCulture)) UTC"
'Nothing was changed. Read this summary before you share it.'
''
'System'
"  OS: $(Select-PoeDiagnosticValue ([Runtime.InteropServices.RuntimeInformation]::OSDescription) '\A[ -~]{1,200}\z')"
if ($IsWindows) {
    $release = foreach ($name in 'DisplayVersion', 'CurrentBuild', 'UBR', 'EditionID') {
        try { Get-ItemPropertyValue -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' -Name $name }
        catch { '' }
    }
    "  Windows release: version $(Select-PoeDiagnosticValue $release[0] '\A[0-9A-Za-z]{2,8}\z'), build " +
        "$(Select-PoeDiagnosticValue $release[1] '\A[0-9]{1,6}\z').$(Select-PoeDiagnosticValue $release[2] '\A[0-9]{1,6}\z'), " +
        "edition $(Select-PoeDiagnosticValue $release[3] '\A[A-Za-z]{2,40}\z')"
} else { '  Windows release: Windows only' }
"  Architecture: $([Runtime.InteropServices.RuntimeInformation]::OSArchitecture) system, $([Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture) process"
"  PowerShell: $($PSVersionTable.PSVersion) ($($PSVersionTable.PSEdition))"
if ($IsWindows) {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    try { $elevated = [Security.Principal.WindowsPrincipal]::new($identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) }
    finally { $identity.Dispose() }
    "  Elevated: $(if ($elevated) { 'yes. Use an ordinary, unelevated PowerShell window for Poe Desktop.' } else { 'no' })"
} else { '  Elevated: Windows only' }
$git = Get-Command -Name $(if ($IsWindows) { 'git.exe' } else { 'git' }) -CommandType Application -TotalCount 1 -ErrorAction SilentlyContinue
if ($git) {
    $gitVersion = try { [string](& $git.Source --version) } catch { '' }
    "  Git: $(Select-PoeDiagnosticValue $gitVersion.Trim() '\Agit version [0-9A-Za-z.\-]{1,40}\z')"
} else { '  Git: not found on PATH' }

''
'Execution policy'
if ($IsWindows) {
    foreach ($entry in Get-ExecutionPolicy -List) { "  $($entry.Scope): $($entry.ExecutionPolicy)" }
} else { '  Windows only' }

''
'Candidate archive'
if (!$Archive) { '  Not given' }
else {
    $archivePath = Resolve-PoeDiagnosticPath $Archive
    "  Location: $(Format-PoeDiagnosticPath $archivePath)"
    if (![IO.File]::Exists($archivePath)) { '  Not found' }
    else {
        "  SHA-256: $(Get-PoeDiagnosticSha256 $archivePath)"
        "  Download mark: $(if ($IsWindows) { Get-PoeDiagnosticMark $archivePath } else { 'Windows only' })"
    }
}

''
'Installed preview'
if (!$PackageDirectory) { '  Not given' }
else {
    $folder = Resolve-PoeDiagnosticPath $PackageDirectory
    "  Location: $(Format-PoeDiagnosticPath $folder)"
    if (![IO.Directory]::Exists($folder)) { '  Not found' }
    else {
        # Mirror the verifier: exact, case-sensitive names and lowercase SHA-256 digests.
        $digests = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
        $schema = $runtime = $revision = 'not recognised'
        $unlisted = 0
        $manifestPath = Join-Path $folder $desktopManifest
        $manifestState = 'missing'
        if ([IO.File]::Exists($manifestPath)) {
            $manifestState = 'unreadable'
            if ((Get-Item -LiteralPath $manifestPath -Force).Length -le 16KB) {
                try {
                    $document = [Text.Json.JsonDocument]::Parse([ReadOnlyMemory[byte]]::new([IO.File]::ReadAllBytes($manifestPath)),
                        [Text.Json.JsonDocumentOptions]::new())
                    try {
                        foreach ($member in $document.RootElement.EnumerateObject()) {
                            $value = $member.Value
                            switch -CaseSensitive ($member.Name) {
                                'schemaVersion' { $schema = Select-PoeDiagnosticValue $value.GetRawText() '\A[0-9]{1,3}\z' }
                                'runtime' { if ($value.ValueKind -eq 'String') { $runtime = Select-PoeDiagnosticValue $value.GetString() '\A[a-z0-9-]{1,32}\z' } }
                                'revision' { if ($value.ValueKind -eq 'String') { $revision = Select-PoeDiagnosticValue $value.GetString() '\A[0-9a-f]{40}\z' } }
                                'files' {
                                    foreach ($file in $value.EnumerateObject()) {
                                        if ($file.Name -cin $desktopFiles -and $file.Value.ValueKind -eq 'String' -and
                                            $file.Value.GetString() -cmatch '\A[0-9a-f]{64}\z' -and !$digests.ContainsKey($file.Name)) {
                                            $digests[$file.Name] = $file.Value.GetString()
                                        } else { $unlisted++ }
                                    }
                                }
                                default { $unlisted++ }
                            }
                        }
                        $manifestState = 'read'
                    } finally { $document.Dispose() }
                } catch { $manifestState = 'unreadable' }
            }
        }
        if ($manifestState -ceq 'read') {
            "  Manifest: schema $schema, runtime $runtime, revision $revision"
            if ($unlisted) { "  Manifest entries this checkout does not expect: $unlisted" }
        } else { "  Manifest: $manifestState" }
        $matched = 0
        foreach ($name in $desktopFiles + $desktopManifest) {
            $path = Join-Path $folder $name
            $status = if (![IO.File]::Exists($path)) { 'missing' }
                elseif ($name -ceq $desktopManifest) { 'present' }
                elseif (!$digests.ContainsKey($name)) { 'not listed in package.json' }
                elseif ((Get-PoeDiagnosticSha256 $path) -ceq $digests[$name]) { 'SHA-256 matches package.json' }
                else { 'SHA-256 differs from package.json' }
            if ($status -ceq 'SHA-256 matches package.json') { $matched++ }
            if ($IsWindows -and $status -cne 'missing') { $status += "; download mark: $(Get-PoeDiagnosticMark $path)" }
            "  $($name): $status"
        }
        if (!$IsWindows) { '  Download marks: Windows only' }
        "  Files matching package.json: $matched of $($desktopFiles.Count)"
        $others = @(Get-ChildItem -LiteralPath $folder -Force | Where-Object { $_.Name -cnotin ($desktopFiles + $desktopManifest) }).Count
        "  Other items in the folder: $others"
        $here = 0
        $elsewhere = 0
        foreach ($process in @(Get-Process -Name 'Poe.Desktop.Host' -ErrorAction SilentlyContinue)) {
            $image = try { [string]$process.Path } catch { '' }
            if ($image -and $image.StartsWith($folder + $separator, $comparison)) { $here++ } else { $elsewhere++ }
        }
        "  Poe.Desktop.Host processes from this folder: $here"
        "  Poe.Desktop.Host processes from elsewhere or not readable: $elsewhere"
    }
}

''
'Private review history'
if ($localAppData.Length -gt 1) {
    $rooms = Join-Path (Join-Path $localAppData 'PoeDesktop') 'Rooms'
    "  $(Format-PoeDiagnosticPath $rooms): $(if ([IO.Directory]::Exists($rooms)) { 'present' } else { 'absent' })"
    foreach ($name in 'desktop-host.lock', 'rooms.lock') {
        "  $($name): $(if ([IO.File]::Exists((Join-Path $rooms $name))) { 'present' } else { 'absent' })"
    }
    '  Only presence was checked. The lock files stay after the host exits. Nothing in the folder was read.'
} else { '  LocalAppData folder not found' }
