#Requires -Version 7.4
# Prints an offline, non-secret summary of a Poe Desktop preview installation for acceptance evidence and support.
# It changes no file, setting or process, makes no network request and reads no review history, environment
# variable, credential or user name. Before it opens anything it refuses links, network and device paths and
# anything in %LOCALAPPDATA%\PoeDesktop. Every path is inspected from the top folder down, and nothing below a link or
# a folder it cannot inspect is looked up. Paths in your profile are shown from %USERPROFILE% or %LOCALAPPDATA%.
# Other paths are not shown. Read the output before you share it.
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
    # Returns nothing for input that is not a file system path. Nothing is opened here.
    try {
        $provider = $null
        $drive = $null
        $resolved = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path, [ref]$provider, [ref]$drive)
        if ($provider.Name -ne 'FileSystem') { return }
        [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($resolved))
    } catch { }
}

function Test-PoeDiagnosticPathShape([string]$Path, [string]$LocalAppData, [bool]$Windows) {
    # True only for a local path outside private history. Pure, so Windows inputs can be tested on any platform.
    if (!$Path) { return $false }
    $segments = @($Path.Split([char[]]'\/') | Where-Object { $_ })
    $rule = if ($Windows) { [StringComparison]::OrdinalIgnoreCase } else { [StringComparison]::Ordinal }
    if ($Windows) {
        # Drive-letter paths only: no UNC, device, extended-length or stream paths. Short 8.3 names, trailing dots
        # and spaces, and device names can stand for another folder or a device, so they are refused too.
        if ($Path -cnotmatch '\A[A-Za-z]:\\' -or $Path.IndexOf(':', 2) -ge 0 -or $Path.Contains('/')) { return $false }
        for ($index = 1; $index -lt $segments.Count; $index++) {
            if ($segments[$index] -match '~[0-9]|[. ]\z|\A(?:CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(?:\.|\z)') { return $false }
        }
    } elseif (!$Path.StartsWith('/')) { return $false }
    # Private history is %LOCALAPPDATA%\PoeDesktop. Any folder of that name is refused, wherever it is.
    foreach ($segment in $segments) { if ($segment.Equals('PoeDesktop', $rule)) { return $false } }
    $private = $LocalAppData.TrimEnd([char[]]'\/') + $(if ($Windows) { '\' } else { '/' }) + 'PoeDesktop'
    !($LocalAppData -and ($Path.Equals($private, $rule) -or $Path.StartsWith($private + $(if ($Windows) { '\' } else { '/' }), $rule)))
}

$refusedEntry = [pscustomobject]@{ State = 'refused'; Item = $null }
$absentEntry = [pscustomobject]@{ State = 'absent'; Item = $null }

function Get-PoeDiagnosticEntry([string]$Path) {
    # The one place that inspects a path. It starts at the top folder and works down, and stops at the first folder or
    # item that is a link, a junction, a hard link or another reparse point, or that cannot be inspected. Nothing
    # below that point is looked up. A missing folder ends the walk as absent. Returns refused, absent or the item.
    $chain = @(for ($current = $Path; $current; $current = [IO.Path]::GetDirectoryName($current)) { $current })
    [array]::Reverse($chain)
    $item = $null
    foreach ($current in $chain) {
        # A file holds nothing, so the rest of the path is absent.
        if ($null -ne $item -and !$item.PSIsContainer) { return $absentEntry }
        try {
            # On Linux, asking .NET about a symbolic link also looks up its target, so the link is read first.
            if (!$IsWindows -and $null -ne [IO.FileInfo]::new($current).LinkTarget) { return $refusedEntry }
            $item = Get-Item -LiteralPath $current -Force -ErrorAction Stop
            if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $item.LinkType) { return $refusedEntry }
        } catch [Management.Automation.ItemNotFoundException] { return $absentEntry }
        catch { return $refusedEntry }
    }
    [pscustomobject]@{ State = 'present'; Item = $item }
}

function Get-PoeDiagnosticInput([string]$Path) {
    # The path rule and no network drive, then the inspection walk.
    if (!(Test-PoeDiagnosticInput $Path)) { return $refusedEntry }
    Get-PoeDiagnosticEntry $Path
}

function Test-PoeDiagnosticInput([string]$Path) {
    if (!(Test-PoeDiagnosticPathShape $Path $localAppData $IsWindows)) { return $false }
    if ($IsWindows) {
        try { if ([IO.DriveInfo]::new($Path.Substring(0, 3)).DriveType -eq [IO.DriveType]::Network) { return $false } }
        catch { return $false }
    }
    $true
}

function Test-PoeDiagnosticJsonUnique([Text.Json.JsonElement]$Element) {
    # The verifier refuses a repeated field, so a manifest with one, at any depth, is unreadable here too.
    if ($Element.ValueKind -eq [Text.Json.JsonValueKind]::Object) {
        $seen = [Collections.Generic.Dictionary[string, bool]]::new([StringComparer]::Ordinal)
        foreach ($member in $Element.EnumerateObject()) {
            if ($seen.ContainsKey($member.Name) -or !(Test-PoeDiagnosticJsonUnique $member.Value)) { return $false }
            $seen[$member.Name] = $true
        }
    } elseif ($Element.ValueKind -eq [Text.Json.JsonValueKind]::Array) {
        foreach ($item in $Element.EnumerateArray()) { if (!(Test-PoeDiagnosticJsonUnique $item)) { return $false } }
    }
    $true
}

$refusal = '  Not checked: a link, a network or device path, private review history, or a folder that could not be inspected. It was not read.'
$notChecked = 'not checked (a link, or could not be inspected)'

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
elseif (($archiveEntry = Get-PoeDiagnosticInput ($archivePath = Resolve-PoeDiagnosticPath $Archive)).State -ceq 'refused') { $refusal }
else {
    "  Location: $(Format-PoeDiagnosticPath $archivePath)"
    if ($archiveEntry.State -cne 'present' -or $archiveEntry.Item.PSIsContainer) { '  Not found' }
    else {
        "  SHA-256: $(Get-PoeDiagnosticSha256 $archivePath)"
        "  Download mark: $(if ($IsWindows) { Get-PoeDiagnosticMark $archivePath } else { 'Windows only' })"
    }
}

''
'Installed preview'
if (!$PackageDirectory) { '  Not given' }
elseif (($folderEntry = Get-PoeDiagnosticInput ($folder = Resolve-PoeDiagnosticPath $PackageDirectory)).State -ceq 'refused') { $refusal }
else {
    "  Location: $(Format-PoeDiagnosticPath $folder)"
    if ($folderEntry.State -cne 'present' -or !$folderEntry.Item.PSIsContainer) { '  Not found' }
    else {
        # Mirror the verifier: exact, case-sensitive names and lowercase SHA-256 digests.
        $digests = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
        $schema = $runtime = $revision = 'not recognised'
        $unlisted = 0
        $manifestPath = Join-Path $folder $desktopManifest
        $manifestState = 'missing'
        $manifestEntry = Get-PoeDiagnosticInput $manifestPath
        if ($manifestEntry.State -ceq 'refused') { $manifestState = $notChecked }
        elseif ($manifestEntry.State -ceq 'present' -and !$manifestEntry.Item.PSIsContainer) {
            $manifestState = 'unreadable'
            if ($manifestEntry.Item.Length -le 16KB) {
                try {
                    $bytes = [byte[]](Get-Content -LiteralPath $manifestPath -AsByteStream -Raw)
                    $document = [Text.Json.JsonDocument]::Parse([ReadOnlyMemory[byte]]::new($bytes), [Text.Json.JsonDocumentOptions]::new())
                    try {
                        if (!(Test-PoeDiagnosticJsonUnique $document.RootElement)) { throw 'Repeated field.' }
                        # Read into separate values, kept only if the whole manifest reads.
                        $found = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
                        $foundSchema = $foundRuntime = $foundRevision = 'not recognised'
                        $foundUnlisted = 0
                        foreach ($member in $document.RootElement.EnumerateObject()) {
                            $value = $member.Value
                            switch -CaseSensitive ($member.Name) {
                                'schemaVersion' { $foundSchema = Select-PoeDiagnosticValue $value.GetRawText() '\A[0-9]{1,3}\z' }
                                'runtime' { if ($value.ValueKind -eq 'String') { $foundRuntime = Select-PoeDiagnosticValue $value.GetString() '\A[a-z0-9-]{1,32}\z' } }
                                'revision' { if ($value.ValueKind -eq 'String') { $foundRevision = Select-PoeDiagnosticValue $value.GetString() '\A[0-9a-f]{40}\z' } }
                                'files' {
                                    foreach ($file in $value.EnumerateObject()) {
                                        if ($file.Name -cin $desktopFiles -and $file.Value.ValueKind -eq 'String' -and
                                            $file.Value.GetString() -cmatch '\A[0-9a-f]{64}\z') {
                                            $found[$file.Name] = $file.Value.GetString()
                                        } else { $foundUnlisted++ }
                                    }
                                }
                                default { $foundUnlisted++ }
                            }
                        }
                        $digests = $found
                        $schema, $runtime, $revision, $unlisted = $foundSchema, $foundRuntime, $foundRevision, $foundUnlisted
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
            $entry = Get-PoeDiagnosticInput $path
            $status = if ($entry.State -ceq 'refused') { $notChecked }
                elseif ($entry.State -cne 'present' -or $entry.Item.PSIsContainer) { 'missing' }
                elseif ($name -ceq $desktopManifest) { 'present' }
                elseif (!$digests.ContainsKey($name)) { 'not listed in package.json' }
                elseif ((Get-PoeDiagnosticSha256 $path) -ceq $digests[$name]) { 'SHA-256 matches package.json' }
                else { 'SHA-256 differs from package.json' }
            if ($status -ceq 'SHA-256 matches package.json') { $matched++ }
            if ($IsWindows -and $status -cnotin 'missing', $notChecked) { $status += "; download mark: $(Get-PoeDiagnosticMark $path)" }
            "  $($name): $status"
        }
        if (!$IsWindows) { '  Download marks: Windows only' }
        "  Files matching package.json: $matched of $($desktopFiles.Count)"
        # Listing reads each entry's own attributes on Windows. On Linux, .NET also looks up the target of every link it
        # lists, so the count is left to Windows, where Poe Desktop runs.
        if ($IsWindows) {
            $others = @(Get-ChildItem -LiteralPath $folder -Force | Where-Object { $_.Name -cnotin ($desktopFiles + $desktopManifest) }).Count
            "  Other items in the folder: $others"
        } else { '  Other items in the folder: Windows only' }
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
    # Presence only, with the same walk from the top down. A link or a folder that cannot be inspected stops it.
    $rooms = Join-Path (Join-Path $localAppData 'PoeDesktop') 'Rooms'
    $roomsEntry = Get-PoeDiagnosticEntry $rooms
    $roomsState = if ($roomsEntry.State -ceq 'refused') { $notChecked }
        elseif ($roomsEntry.State -ceq 'present' -and $roomsEntry.Item.PSIsContainer) { 'present' } else { 'absent' }
    "  $(Format-PoeDiagnosticPath $rooms): $roomsState"
    foreach ($name in 'desktop-host.lock', 'rooms.lock') {
        $lockState = if ($roomsState -cne 'present') { $roomsState }
            else {
                $lockEntry = Get-PoeDiagnosticEntry (Join-Path $rooms $name)
                if ($lockEntry.State -ceq 'refused') { $notChecked }
                elseif ($lockEntry.State -ceq 'present' -and !$lockEntry.Item.PSIsContainer) { 'present' } else { 'absent' }
            }
        "  $($name): $lockState"
    }
    '  Only presence was checked. The lock files stay after the host exits. Nothing in the folder was read.'
} else { '  LocalAppData folder not found' }
