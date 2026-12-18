#Requires -Version 7.4
# Offline checks for tools/Desktop/Get-PoeDesktopDiagnostics.ps1. The summary compares installed files with
# package.json, shows paths only from %USERPROFILE% or %LOCALAPPDATA%, never shows history, environment values,
# download addresses or unexpected names, and changes nothing. It refuses links, network and device paths and private
# history before opening them, and a manifest with a repeated field matches nothing. Every run records the tool's file
# system cmdlet calls, and fails on any lookup below a link, below a folder that could not be inspected, or in private
# history beyond the presence check. Runs on Linux and Windows.
# Windows cannot redirect the profile, so there the fake install sits in LocalAppData, the real private history
# folder is never touched, a stand-in folder holds the link targets and the path rule covers private history.
# Windows needs the right to create symbolic links, as the runner's administrator has.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repository = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).ProviderPath
$tool = Join-Path $repository 'tools/Desktop/Get-PoeDesktopDiagnostics.ps1'
. (Join-Path $repository 'tools/Desktop/PackageFiles.ps1')
$revision = 'b' * 40
$userCanary = 'poe-diagnostics-user'
$canaries = @($userCanary, 'CANARY-HISTORY', 'CANARY-ENVIRONMENT', 'CANARY-DOWNLOAD-ADDRESS', 'CANARY-MANIFEST', 'CANARY-OUTSIDE')
$sep = [IO.Path]::DirectorySeparatorChar
$pathRule = if ($IsWindows) { [StringComparison]::OrdinalIgnoreCase } else { [StringComparison]::Ordinal }

function Assert-Diagnostics([bool]$Condition, [string]$Label) {
    if (!$Condition) { throw "Desktop diagnostics check failed: $Label" }
    "PASS $Label"
}

function New-FakeInstall([string]$Folder) {
    [void][IO.Directory]::CreateDirectory($Folder)
    $hashes = [ordered]@{}
    foreach ($name in $desktopFiles) {
        $path = Join-Path $Folder $name
        [IO.File]::WriteAllText($path, "Placeholder bytes only for $name.")
        $hashes[$name] = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
    }
    $hashes
}

function Write-FakeManifest([string]$Folder, $Hashes, [string]$Revision = $revision) {
    $manifest = [ordered]@{ schemaVersion = 1; runtime = 'win-x64'; revision = $Revision; files = $Hashes }
    [IO.File]::WriteAllText((Join-Path $Folder 'package.json'), ($manifest | ConvertTo-Json -Compress))
}

# Runs the tool with every file system cmdlet it can call replaced by a recorder that logs the command and path, and
# then forwards the call unchanged. -Fail makes the recorder refuse one path, as an inspection error would. The
# recorder sees Get-Item, Get-ChildItem, Get-Content and Get-FileHash. It cannot see .NET calls or the system calls
# a cmdlet makes inside, so the static check above keeps .NET file system calls inside the tool's one inspection
# function, which reads a link without following it before it asks Get-Item about the same path.
$spyText = @'
param([string]$Tool, [string]$Log, [string]$Fail, [string]$PackageDirectory, [string]$Archive)
$global:PoeSpyLog = $Log
$global:PoeSpyFail = $Fail
function global:Write-PoeSpy([string]$Command, [object[]]$Arguments) {
    $path = ''
    for ($index = 0; $index -lt $Arguments.Count - 1; $index++) {
        if ([string]$Arguments[$index] -match '\A-(?:Literal)?Path\z') { $path = [string]$Arguments[$index + 1]; break }
    }
    [IO.File]::AppendAllText($global:PoeSpyLog, "$Command|$path`n")
    if ($global:PoeSpyFail -and $path -eq $global:PoeSpyFail) { throw [UnauthorizedAccessException]::new('Inspection refused by the check.') }
}
function global:Get-Item { Write-PoeSpy 'Get-Item' $args; Microsoft.PowerShell.Management\Get-Item @args }
function global:Get-ChildItem { Write-PoeSpy 'Get-ChildItem' $args; Microsoft.PowerShell.Management\Get-ChildItem @args }
function global:Get-Content { Write-PoeSpy 'Get-Content' $args; Microsoft.PowerShell.Management\Get-Content @args }
function global:Get-FileHash { Write-PoeSpy 'Get-FileHash' $args; Microsoft.PowerShell.Utility\Get-FileHash @args }
$forward = @{}
foreach ($name in 'PackageDirectory', 'Archive') { if ($PSBoundParameters.ContainsKey($name)) { $forward[$name] = $PSBoundParameters[$name] } }
& $Tool @forward
'@

function Test-Under([string]$Path, [string]$Folder) {
    $Path.StartsWith($Folder.TrimEnd($sep) + $sep, $pathRule)
}

function Assert-Lookups([string[]]$Lookups, [string]$Fail, [string[]]$Private) {
    # Nothing below a link, a folder that failed inspection or private history may be looked up. A link itself may
    # only be asked about with Get-Item on Windows, which reads its own attributes there; .NET on Linux would follow it.
    foreach ($entry in $Lookups) {
        $command, $path = $entry.Split('|', 2)
        foreach ($link in $redirects) {
            if (Test-Under $path $link) { throw "The diagnostics looked up $path below the link $link." }
            if ($path.Equals($link, $pathRule) -and !($IsWindows -and $command -ceq 'Get-Item')) { throw "The diagnostics used $command on the link $link." }
        }
        if ($Fail -and ((Test-Under $path $Fail) -or ($path.Equals($Fail, $pathRule) -and $command -cne 'Get-Item'))) {
            throw "The diagnostics used $command on $path at or below $Fail, which could not be inspected."
        }
        foreach ($root in $Private) {
            $allowed = @('', "$($sep)Rooms", "$($sep)Rooms$($sep)desktop-host.lock", "$($sep)Rooms$($sep)rooms.lock") | ForEach-Object { $root + $_ }
            if (($path.Equals($root, $pathRule) -or (Test-Under $path $root)) -and !($command -ceq 'Get-Item' -and @($allowed | Where-Object { $_.Equals($path, $pathRule) }).Count)) {
                throw "The diagnostics used $command on $path in private history."
            }
        }
    }
}

function Invoke-Diagnostics([string[]]$Arguments, [int]$Seconds = 120, [string]$LocalRoot = $localRoot, [string]$Fail = '') {
    $log = Join-Path $logs ('lookups-' + [guid]::NewGuid().ToString('N') + '.txt')
    $info = [Diagnostics.ProcessStartInfo]::new((Get-Process -Id $PID).Path)
    foreach ($argument in @('-NoProfile', '-NonInteractive', '-File', $spy, '-Tool', $tool, '-Log', $log, '-Fail', $Fail) + $Arguments) {
        $info.ArgumentList.Add($argument)
    }
    $info.UseShellExecute = $false
    $info.RedirectStandardOutput = $info.RedirectStandardError = $true
    $info.WorkingDirectory = $work
    $info.Environment['POE_DIAGNOSTICS_CHECK'] = 'CANARY-ENVIRONMENT'
    $info.Environment['POWERSHELL_TELEMETRY_OPTOUT'] = '1'
    if (!$IsWindows) {
        $info.Environment['HOME'] = $profileRoot
        $info.Environment['XDG_DATA_HOME'] = $LocalRoot
    }
    $process = [Diagnostics.Process]::Start($info)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        # A pipe stands in for private history on Linux: opening it blocks, so a run that opens it never finishes.
        if (!$process.WaitForExit($Seconds * 1000)) { throw "The diagnostics did not finish in $Seconds s and may have opened a private target." }
        $text = $stdout.GetAwaiter().GetResult()
        $errors = $stderr.GetAwaiter().GetResult()
        if ($process.ExitCode -ne 0 -or $errors) { throw "The diagnostics failed ($($process.ExitCode)): $errors" }
        foreach ($canary in $canaries + $privateDigests + @($work, $profileRoot)) {
            if ($text.Contains($canary, [StringComparison]::OrdinalIgnoreCase)) { throw "The diagnostics output contains $canary." }
        }
        $script:lookups = @(if ([IO.File]::Exists($log)) { [IO.File]::ReadAllLines($log) })
        if (!$script:lookups.Count) { throw 'The lookup recorder saw nothing.' }
        Assert-Lookups $script:lookups $Fail @(Join-Path ([IO.Path]::TrimEndingDirectorySeparator($LocalRoot)) 'PoeDesktop')
        $text
    } finally {
        if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit() }
        $process.Dispose()
        if ([IO.File]::Exists($log)) { [IO.File]::Delete($log) }
    }
}

function Get-Snapshot([string[]]$Roots) {
    foreach ($root in $Roots) {
        $items = @(Get-Item -LiteralPath $root -Force)
        if ($items[0].PSIsContainer) { $items += @(Get-ChildItem -LiteralPath $root -Recurse -Force) }
        foreach ($item in $items) {
            # A listing on NTFS can give a folder's times from its parent's cached entry, which can lag behind the
            # folder itself. Reading the item's own record makes a file added and removed inside a folder show.
            $item.Refresh()
            $line = "$($item.FullName)|$($item.PSIsContainer)|$($item.LastWriteTimeUtc.Ticks)"
            # Links are recorded, not followed, and pipes are never opened.
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { $line += "|link $($item.LinkTarget)" }
            elseif ($item.FullName -cin $pipes) { $line += '|pipe' }
            elseif (!$item.PSIsContainer) {
                $line += "|$($item.Length)|$((Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash)"
                if ($IsWindows) {
                    $line += '|' + ((Get-Item -LiteralPath $item.FullName -Stream '*' -Force | ForEach-Object { "$($_.Stream)=$($_.Length)" }) -join ',')
                }
            }
            $line
        }
    }
}

function Test-Line([string]$Text, [string]$Line) {
    $Text.Split("`n").TrimEnd("`r") -ccontains $Line
}

function Get-Section([string]$Text, [string]$Title) {
    $lines = $Text.Split("`n").TrimEnd("`r")
    $start = [array]::IndexOf($lines, $Title)
    if ($start -lt 0) { throw "The diagnostics output has no $Title section." }
    @(for ($index = $start + 1; $index -lt $lines.Count -and $lines[$index]; $index++) { $lines[$index] })
}

function New-Link([string]$Path, [string]$Target, [string]$Type) {
    $null = New-Item -ItemType $Type -Path $Path -Target $Target
    $script:links += $Path
    # A hard link is the file itself, so asking about it follows nothing. The others redirect.
    if ($Type -cne 'HardLink') { $script:redirects += $Path }
}

function Get-Digest([string]$Path) { (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant() }

function Assert-Refused([string]$Text, [string]$Title, [string]$Label) {
    # The section is one generic line, so it has no location, digest or match. No private path appears beyond the
    # fixed presence line.
    $section = @(Get-Section $Text $Title)
    $private = @($Text.Split("`n") | Where-Object { $_ -match "PoeDesktop[\\/]" -or $_.Contains('CANARY') })
    Assert-Diagnostics ($section.Count -eq 1 -and $section[0] -ceq $refused -and
        $private.Count -eq 1 -and $private[0] -cmatch '^  %LOCALAPPDATA%.PoeDesktop.Rooms: ') $Label
}

# The tool may only read: an allow-list of commands, no redirection, no environment and no writing members.
$tokens = $errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($tool, [ref]$tokens, [ref]$errors)
if ($errors) { throw "The diagnostics script does not parse: $($errors -join '; ')" }
$readers = @('Get-ChildItem', 'Get-Command', 'Get-Content', 'Get-ExecutionPolicy', 'Get-FileHash', 'Get-Item', 'Get-ItemPropertyValue',
    'Get-Process', 'Join-Path', 'Set-StrictMode', 'Where-Object') +
    @($ast.FindAll({ $args[0] -is [Management.Automation.Language.FunctionDefinitionAst] }, $true) | ForEach-Object Name)
foreach ($command in $ast.FindAll({ $args[0] -is [Management.Automation.Language.CommandAst] }, $true)) {
    $name = $command.GetCommandName()
    $text = $command.Extent.Text
    $known = ($command.InvocationOperator -eq 'Dot' -and $text -clike "*'PackageFiles.ps1'*") -or
        ($command.InvocationOperator -eq 'Ampersand' -and $text -ceq '& $git.Source --version')
    if (($name -and $name -cnotin $readers) -or (!$name -and !$known)) {
        throw "The diagnostics script runs an unexpected command: $text"
    }
}
$found = $ast.FindAll({ param($node)
    $node -is [Management.Automation.Language.FileRedirectionAst] -or
    ($node -is [Management.Automation.Language.VariableExpressionAst] -and $node.VariablePath.DriveName -eq 'env') -or
    ($node -is [Management.Automation.Language.MemberExpressionAst] -and $node.Member -is [Management.Automation.Language.StringConstantExpressionAst] -and
        $node.Member.Value -match ('\A(?:Kill|Start|Delete|Save|Refresh|Flush|Encrypt|Decrypt|Replace|UserName|UserDomainName|MachineName|' +
            'GetEnvironmentVariables?|ExpandEnvironmentVariables)\z|\A(?:Write|Append|Create|Set|Open|Copy|Move|Remove|Add|Clear|Truncate)')) -or
    ($node -is [Management.Automation.Language.TypeExpressionAst] -and
        $node.TypeName.FullName -match '(?i)\bNet\.|Http|WebClient|Socket|FileStream|StreamWriter|BinaryWriter|Diagnostics\.Process|Win32\.Registry')
}, $true)
if (@($found).Count) { throw "The diagnostics script can write, reach the network or read the environment: $(@($found)[0].Extent.Text)" }
if ([IO.File]::ReadAllText($tool) -match 'Unblock-File|Bypass|Unrestricted|Set-ExecutionPolicy') { throw 'The diagnostics script relaxes the execution policy.' }
'PASS diagnostics script only reads: allowed commands, no redirection, environment, writing members or network types'

# The recorder below sees file system cmdlets only. .NET file system types are allowed in exactly two places: the
# inspection function reads a link without following it, and the input check asks for a drive's type. Nothing may
# resolve a link's final target.
$owners = @{ 'IO.FileInfo' = 'Get-PoeDiagnosticEntry'; 'IO.DriveInfo' = 'Test-PoeDiagnosticInput' }
$stray = @($ast.FindAll({ param($node)
    $type = if ($node -is [Management.Automation.Language.TypeExpressionAst] -or $node -is [Management.Automation.Language.TypeConstraintAst]) {
        $node.TypeName.FullName -replace '(?i)\ASystem\.', '' }
    $member = if ($node -is [Management.Automation.Language.MemberExpressionAst] -and $node.Member -is [Management.Automation.Language.StringConstantExpressionAst]) {
        $node.Member.Value }
    $owner = $node.Parent
    while ($owner -and $owner -isnot [Management.Automation.Language.FunctionDefinitionAst]) { $owner = $owner.Parent }
    $function = if ($owner) { $owner.Name } else { '' }
    ($type -match '(?i)\AIO\.(?:File|Directory|FileInfo|DirectoryInfo|FileSystemInfo|DriveInfo|Enumeration\..+)\z' -and
        $owners[$type] -cne $function) -or
    ($member -match '\A(?:LinkTarget|ResolveLinkTarget)\z' -and $function -cne 'Get-PoeDiagnosticEntry') -or
    $member -match '\A(?:ResolvedTarget|Target)\z'
}, $true))
if ($stray.Count -or !@($ast.FindAll({ $args[0] -is [Management.Automation.Language.FunctionDefinitionAst] -and $args[0].Name -ceq 'Get-PoeDiagnosticEntry' }, $true)).Count) {
    throw "The diagnostics script looks up files outside its inspection function: $(@($stray | ForEach-Object { $_.Extent.Text }) -join '; ')"
}
'PASS file system lookups go through cmdlets the recorder sees, apart from one inspection function'

# The acceptance guide runs the tool as documented and, like the package guide, never relaxes the policy or a mark.
$guide = [IO.File]::ReadAllText((Join-Path $repository 'docs/collaboration/desktop-acceptance.md'))
$commands = @([regex]::Matches($guide, '(?ms)^```powershell\r?\n(.*?)^```') | ForEach-Object { $_.Groups[1].Value })
$relaxed = 'ExecutionPolicy|Unblock-File|Bypass|Unrestricted|Remove-Item[^\r\n]*-Stream|Clear-Content[^\r\n]*-Stream'
$documented = './tools/Desktop/Get-PoeDesktopDiagnostics.ps1 -PackageDirectory $destination -Archive $archive'
$parameters = (Get-Command -Name $tool).Parameters
if (!$commands.Count -or @($commands | Where-Object { $_ -match $relaxed }).Count -or
    !@($commands | Where-Object { $_.Split("`n").Trim() -ccontains $documented }).Count -or
    !$parameters.ContainsKey('PackageDirectory') -or !$parameters.ContainsKey('Archive')) {
    throw 'The acceptance guide relaxes the execution policy or a mark, or no longer runs the diagnostics as documented.'
}
'PASS acceptance guide commands keep the execution policy and run the diagnostics as documented'

# The path rule is pure, so Windows inputs are checked on every platform. It is read from the tool, not copied.
$shape = @($ast.FindAll({ $args[0] -is [Management.Automation.Language.FunctionDefinitionAst] -and $args[0].Name -ceq 'Test-PoeDiagnosticPathShape' }, $true))
if ($shape.Count -ne 1) { throw 'The diagnostics script has no Test-PoeDiagnosticPathShape rule.' }
. ([scriptblock]::Create($shape[0].Extent.Text))
$windowsData = 'C:\Users\Ann\AppData\Local'
$linuxData = '/home/ann/.local/share'
$shapes = @(
    @($true, $windowsData, 'C:\Users\Ann\AppData\Local\PoeDesktopPackages\0123', $true),
    @($true, $windowsData, 'C:\Users\Ann\Downloads\candidate.zip', $true),
    @($true, $windowsData, 'D:\builds\candidate.zip', $true),
    @($true, $windowsData, '\\server\share\x.zip', $false),
    @($true, $windowsData, '\\?\UNC\server\share\x.zip', $false),
    @($true, $windowsData, '\\?\C:\Users\Ann\Downloads\x.zip', $false),
    @($true, $windowsData, '\\.\C:\Users\Ann\Downloads\x.zip', $false),
    @($true, $windowsData, '\\.\pipe\poe', $false),
    @($true, $windowsData, '//server/share/x.zip', $false),
    @($true, $windowsData, 'C:\Users\Ann\AppData\Local\PoeDesktop', $false),
    @($true, $windowsData, 'C:\Users\Ann\AppData\Local\PoeDesktop\Rooms\history.txt', $false),
    @($true, $windowsData, 'c:\users\ann\appdata\local\poedesktop\rooms', $false),
    @($true, $windowsData, 'E:\copy\PoeDesktop\Rooms\history.txt', $false),
    @($true, $windowsData, 'C:\Users\ANN~1\AppData\Local\POEDES~1\Rooms', $false),
    @($true, $windowsData, 'C:\Users\Ann\AppData\Local\PoeDesktop.\Rooms', $false),
    @($true, $windowsData, 'C:\Users\Ann\Downloads\candidate.zip:Zone.Identifier', $false),
    @($true, $windowsData, 'C:\Users\Ann\Downloads\NUL', $false),
    @($true, $windowsData, 'C:\Users\Ann\Downloads\com1.zip', $false),
    @($true, $windowsData, 'Downloads\candidate.zip', $false),
    @($true, $windowsData, '', $false),
    @($false, $linuxData, '/home/ann/.local/share/PoeDesktopPackages/0123', $true),
    @($false, $linuxData, '/home/ann/Downloads/candidate.zip', $true),
    @($false, $linuxData, '/home/ann/.local/share/PoeDesktop', $false),
    @($false, $linuxData, '/home/ann/.local/share/PoeDesktop/Rooms/history.txt', $false),
    @($false, $linuxData, '/media/copy/PoeDesktop/Rooms/history.txt', $false),
    @($false, $linuxData, 'Downloads/candidate.zip', $false)
)
$wrong = @(foreach ($case in $shapes) {
    if ((Test-PoeDiagnosticPathShape $case[2] $case[1] $case[0]) -ne $case[3]) { "$($case[2]) (Windows: $($case[0]))" }
})
if ($wrong.Count) { throw "The diagnostics path rule is wrong for: $($wrong -join '; ')" }
"PASS path rule refuses network, device, extended, stream, short-name and private history paths ($($shapes.Count) cases)"

$work = $profileRoot = $localRoot = $outside = $logs = $null
$pipes = @()
$links = @()
$privateDigests = @()
$refused = '  Not checked: a link, a network or device path, private review history, or a folder that could not be inspected. It was not read.'
$notChecked = 'not checked (a link, or could not be inspected)'
$redirects = @()
try {
    if ($IsWindows) {
        $profileRoot = [Environment]::GetFolderPath('UserProfile')
        $localRoot = [Environment]::GetFolderPath('LocalApplicationData')
        $work = Join-Path $localRoot ('PoeDesktopDiagnosticsChecks-' + [guid]::NewGuid().ToString('N'))
        [void][IO.Directory]::CreateDirectory($work)
        $downloads = Join-Path $work 'Downloads'
        $outside = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) ('PoeDesktopDiagnosticsChecks-' + [guid]::NewGuid().ToString('N'))
    } else {
        $work = [IO.Directory]::CreateTempSubdirectory('poe-diagnostics-').FullName
        $profileRoot = Join-Path $work $userCanary
        $localRoot = Join-Path $profileRoot '.local/share'
        [void][IO.Directory]::CreateDirectory($localRoot)
        $downloads = Join-Path $profileRoot 'Downloads'
        $outside = Join-Path $work 'elsewhere'
    }
    [void][IO.Directory]::CreateDirectory($downloads)
    # Lookup logs go outside every folder the snapshot covers, because writing one changes its folder's time.
    $logs = [IO.Directory]::CreateTempSubdirectory('poe-diagnostics-lookups-').FullName
    $spy = Join-Path $work 'spy.ps1'
    [IO.File]::WriteAllText($spy, $spyText)
    $installRoot = if ($IsWindows) { $work } else { Join-Path $localRoot 'PoeDesktopPackages' }
    $installed = Join-Path $installRoot 'Poe Desktop preview'
    Write-FakeManifest $installed (New-FakeInstall $installed)
    $archive = Join-Path $downloads 'candidate.zip'
    [IO.File]::WriteAllText($archive, 'Placeholder archive bytes.')
    $archiveSha256 = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
    $outsideArchive = Join-Path (Join-Path $outside 'CANARY-OUTSIDE') 'candidate.zip'
    [void][IO.Directory]::CreateDirectory((Split-Path $outsideArchive))
    [IO.File]::WriteAllText($outsideArchive, 'Placeholder archive bytes.')

    $changed = Join-Path $installRoot 'changed preview'
    $hashes = New-FakeInstall $changed
    $hashes['CANARY-MANIFEST.ps1'] = 'c' * 64
    Write-FakeManifest $changed $hashes 'CANARY-MANIFEST'
    [IO.File]::WriteAllText((Join-Path $changed 'Capture.ps1'), 'Altered placeholder bytes.')
    [IO.File]::Delete((Join-Path $changed 'Desktop.xaml'))
    [IO.File]::WriteAllText((Join-Path $changed 'notes CANARY-OUTSIDE.txt'), 'Unexpected file.')
    $broken = Join-Path $installRoot 'broken preview'
    [void](New-FakeInstall $broken)
    [IO.File]::WriteAllText((Join-Path $broken 'package.json'), '{"schemaVersion":1,"files":{CANARY-MANIFEST')

    $zone = "[ZoneTransfer]`r`nZoneId=3`r`nHostUrl=https://example.invalid/CANARY-DOWNLOAD-ADDRESS`r`n"
    $roots = @($installRoot, $downloads, $outside)
    if ($IsWindows) {
        Set-Content -LiteralPath $archive -Stream 'Zone.Identifier' -Value $zone -NoNewline
        Set-Content -LiteralPath (Join-Path $installed 'Start-PoeDesktop.ps1') -Stream 'Zone.Identifier' -Value $zone -NoNewline
    } else {
        # Private history with content that must never be read or shown. Only Linux can redirect LocalAppData.
        $rooms = Join-Path $localRoot 'PoeDesktop/Rooms'
        [void][IO.Directory]::CreateDirectory($rooms)
        foreach ($name in 'desktop-host.lock', 'rooms.lock', 'rooms.sqlite', 'CANARY-HISTORY.txt') {
            [IO.File]::WriteAllText((Join-Path $rooms $name), "CANARY-HISTORY $name")
        }
        $roots += Join-Path $localRoot 'PoeDesktop'
        # Opening a pipe for reading blocks until something writes to it, and nothing does. A run that finishes has
        # not opened it, whatever the file times say.
        $historyPipe = Join-Path $rooms 'CANARY-HISTORY-PIPE'
        $roomsManifest = Join-Path $rooms 'package.json'
        foreach ($pipe in $historyPipe, $roomsManifest) {
            & mkfifo -- $pipe
            if ($LASTEXITCODE) { throw 'mkfifo failed.' }
            $pipes += $pipe
        }
        $privateFolder = Join-Path $localRoot 'PoeDesktop'
        $privateFile = Join-Path $rooms 'CANARY-HISTORY.txt'
        $privateOther = Join-Path $rooms 'rooms.sqlite'
    }
    if ($IsWindows) {
        # Windows cannot redirect LocalAppData, so a stand-in folder holds the link targets. Targets that a run must
        # not open are locked against reading during that run: opening them would fail and stop the run.
        $privateFolder = Join-Path $work 'private stand-in'
        Write-FakeManifest $privateFolder (New-FakeInstall $privateFolder)
        $privateFile = Join-Path $privateFolder 'CANARY-HISTORY.txt'
        $privateOther = Join-Path $privateFolder 'rooms.sqlite'
        foreach ($name in $privateFile, $privateOther) { [IO.File]::WriteAllText($name, "CANARY-HISTORY $(Split-Path -Leaf $name)") }
        # A folder below the link, so the inputs below it are under a linked parent, as on Linux.
        $nested = Join-Path $privateFolder 'nested'
        Write-FakeManifest $nested (New-FakeInstall $nested)
        [IO.File]::Copy($privateFile, (Join-Path $nested 'CANARY-HISTORY.txt'))
    }
    $privateDigests = @(Get-Digest $privateFile) + @(Get-Digest $privateOther)

    # An install whose files are a symbolic link and a hard link to private files, with their digests in package.json.
    $linked = Join-Path $installRoot 'linked preview'
    $hashes = New-FakeInstall $linked
    foreach ($entry in @(@('Capture.ps1', $privateFile, 'SymbolicLink'), @('ReviewSource.ps1', $privateOther, 'HardLink'))) {
        [IO.File]::Delete((Join-Path $linked $entry[0]))
        New-Link (Join-Path $linked $entry[0]) $entry[1] $entry[2]
        $hashes[$entry[0]] = Get-Digest $entry[1]
    }
    Write-FakeManifest $linked $hashes
    # An install whose manifest is a link, and a folder that is a link to a good install.
    $manifestLinked = Join-Path $installRoot 'manifest link preview'
    $hashes = New-FakeInstall $manifestLinked
    $linkedFolder = Join-Path $installRoot 'linked folder'
    $linkedHealthy = Join-Path $installRoot 'linked healthy'
    $folderLink = if ($IsWindows) { 'Junction' } else { 'SymbolicLink' }
    New-Link $linkedFolder $privateFolder $folderLink
    New-Link $linkedHealthy $installed $folderLink
    $piped = Join-Path $installRoot 'piped preview'
    Write-FakeManifest $piped (New-FakeInstall $piped)
    [IO.File]::Delete((Join-Path $piped 'Capture.ps1'))
    if ($IsWindows) {
        New-Link (Join-Path $manifestLinked 'package.json') (Join-Path $privateFolder 'package.json') 'SymbolicLink'
        $locked = Join-Path $privateFolder 'locked.txt'
        [IO.File]::WriteAllText($locked, 'CANARY-HISTORY locked')
        New-Link (Join-Path $piped 'Capture.ps1') $locked 'SymbolicLink'
        $privateDigests += Get-Digest $locked
    } else {
        New-Link (Join-Path $manifestLinked 'package.json') $roomsManifest 'SymbolicLink'
        New-Link (Join-Path $piped 'Capture.ps1') $historyPipe 'SymbolicLink'
        [IO.File]::Delete((Join-Path $piped 'ReviewSource.ps1'))
        New-Link (Join-Path $piped 'ReviewSource.ps1') $historyPipe 'HardLink'
        $pipes += Join-Path $piped 'ReviewSource.ps1'
    }

    # Manifests with a repeated field. The verifier refuses them, so nothing in them may count.
    $entries = @($hashes.GetEnumerator() | ForEach-Object { '"{0}":"{1}"' -f $_.Key, $_.Value }) -join ','
    $head = '{"schemaVersion":1,"runtime":"win-x64","revision":"' + $revision + '","files":{' + $entries
    $duplicates = [ordered]@{
        'repeated files' = $head + '},"files":1}'
        'repeated file name' = $head + ',"Capture.ps1":"' + $hashes['Capture.ps1'] + '"}}'
        'repeated nested field' = $head + '},"extra":{"a":1,"a":2}}'
    }
    foreach ($entry in $duplicates.GetEnumerator()) {
        $folder = Join-Path $installRoot "$($entry.Key) preview"
        $null = New-FakeInstall $folder
        [IO.File]::WriteAllText((Join-Path $folder 'package.json'), $entry.Value)
    }
    # NTFS can list a file's cached directory timestamps until the file is next opened, and the snapshot opens every
    # file to hash it. Take one pass to settle them, so the comparison sees only what the diagnostics change.
    $null = @(Get-Snapshot $roots)
    $before = @(Get-Snapshot $roots)
    Assert-Diagnostics (!@($roots | Where-Object {
        [string]::Equals($logs.TrimEnd($sep), $_.TrimEnd($sep), $pathRule) -or (Test-Under $logs $_) -or (Test-Under $_ $logs) }).Count) 'lookup logs sit outside every folder the snapshot covers'

    $text = Invoke-Diagnostics @('-PackageDirectory', $installed, '-Archive', $archive)
    $location = "%LOCALAPPDATA%$sep$(if ($IsWindows) { Split-Path $work -Leaf } else { 'PoeDesktopPackages' })$($sep)Poe Desktop preview"
    Assert-Diagnostics ((Test-Line $text "  Location: $location") -and
        (Test-Line $text "  Manifest: schema 1, runtime win-x64, revision $revision") -and
        (Test-Line $text "  Files matching package.json: $($desktopFiles.Count) of $($desktopFiles.Count)") -and
        (Test-Line $text "  Other items in the folder: $(if ($IsWindows) { '0' } else { 'Windows only' })") -and
        (Test-Line $text '  Poe.Desktop.Host processes from this folder: 0')) 'healthy install matches package.json and is shown from %LOCALAPPDATA%'
    $archiveLocation = if ($IsWindows) { "%LOCALAPPDATA%$sep$(Split-Path $work -Leaf)$($sep)Downloads$($sep)candidate.zip" } else { "%USERPROFILE%$($sep)Downloads$($sep)candidate.zip" }
    Assert-Diagnostics ((Test-Line $text "  Location: $archiveLocation") -and (Test-Line $text "  SHA-256: $archiveSha256")) 'archive digest and profile-relative location'
    Assert-Diagnostics ($text -cmatch '(?m)^  PowerShell: 7\.\S+ \(Core\)\r?$' -and $text -cmatch '(?m)^  Git: (git version \S+|not found on PATH)\r?$' -and
        $text -cmatch '(?m)^  OS: \S') 'system, PowerShell and Git lines'
    if ($IsWindows) {
        Assert-Diagnostics ((Test-Line $text '  Download mark: ZoneId=3') -and
            (Test-Line $text '  Start-PoeDesktop.ps1: SHA-256 matches package.json; download mark: ZoneId=3') -and
            (Test-Line $text '  Capture.ps1: SHA-256 matches package.json; download mark: none')) 'download marks show the zone only'
        Assert-Diagnostics (@('MachinePolicy', 'UserPolicy', 'Process', 'CurrentUser', 'LocalMachine' | Where-Object {
            $text -cnotmatch "(?m)^  $($_): \w+\r?$" }).Count -eq 0 -and $text -cmatch '(?m)^  Windows release: version ' -and
            $text -cmatch '(?m)^  Elevated: (no|yes\. )') 'execution policy scopes, Windows release and elevation'
        Assert-Diagnostics ($text -cmatch '(?m)^  %LOCALAPPDATA%\\PoeDesktop\\Rooms: (present|absent)\r?$' -and
            $text -cmatch '(?m)^  desktop-host\.lock: (present|absent)\r?$') 'private history presence only'
    } else {
        Assert-Diagnostics ((Test-Line $text '  Windows release: Windows only') -and (Test-Line $text '  Elevated: Windows only') -and
            (Test-Line $text '  Download mark: Windows only') -and (Test-Line $text '  Download marks: Windows only') -and
            $text -cmatch '(?m)^Execution policy\r?\n  Windows only\r?$') 'Windows-only facts say so on Linux'
        Assert-Diagnostics ((Test-Line $text "  %LOCALAPPDATA%$($sep)PoeDesktop$($sep)Rooms: present") -and
            (Test-Line $text '  desktop-host.lock: present') -and (Test-Line $text '  rooms.lock: present')) 'private history presence without its contents'
    }

    $text = Invoke-Diagnostics @('-PackageDirectory', $changed, '-Archive', $outsideArchive)
    Assert-Diagnostics ((Test-Line $text '  Manifest: schema 1, runtime win-x64, revision not recognised') -and
        (Test-Line $text '  Manifest entries this checkout does not expect: 1') -and
        $text -cmatch '(?m)^  Capture\.ps1: SHA-256 differs from package\.json' -and (Test-Line $text '  Desktop.xaml: missing') -and
        (Test-Line $text "  Files matching package.json: $($desktopFiles.Count - 2) of $($desktopFiles.Count)") -and
        (Test-Line $text "  Other items in the folder: $(if ($IsWindows) { '1' } else { 'Windows only' })")) 'changed, missing and unexpected files are reported without their names or values'
    Assert-Diagnostics (Test-Line $text '  Location: a folder outside your user profile (not shown)') 'a path outside the profile is not shown'

    $text = Invoke-Diagnostics @('-PackageDirectory', $broken)
    Assert-Diagnostics ((Test-Line $text '  Manifest: unreadable') -and
        (Test-Line $text "  Files matching package.json: 0 of $($desktopFiles.Count)")) 'malformed package.json is unreadable and matches nothing'
    $text = Invoke-Diagnostics @('-PackageDirectory', (Join-Path $installRoot 'removed preview'))
    Assert-Diagnostics ($text -cmatch '(?m)^Candidate archive\r?\n  Not given\r?$' -and (Test-Line $text '  Not found')) 'removed install and absent archive'

    foreach ($entry in $duplicates.GetEnumerator()) {
        $text = Invoke-Diagnostics @('-PackageDirectory', (Join-Path $installRoot "$($entry.Key) preview"))
        Assert-Diagnostics ((Test-Line $text '  Manifest: unreadable') -and (Test-Line $text "  Files matching package.json: 0 of $($desktopFiles.Count)") -and
            $text -cnotmatch 'matches package\.json') "package.json with a $($entry.Key) is unreadable and matches nothing"
    }

    $text = Invoke-Diagnostics @('-PackageDirectory', $linked) 30
    Assert-Diagnostics ((Test-Line $text "  Capture.ps1: $notChecked") -and (Test-Line $text "  ReviewSource.ps1: $notChecked") -and
        (Test-Line $text "  Files matching package.json: $($desktopFiles.Count - 2) of $($desktopFiles.Count)") -and
        (Test-Line $text "  Location: $(Split-Path $location)$($sep)linked preview")) 'a symbolic or hard link to private history inside the install is not read and does not match'
    $text = Invoke-Diagnostics @('-PackageDirectory', $manifestLinked) 30
    Assert-Diagnostics ((Test-Line $text "  Manifest: $notChecked") -and (Test-Line $text "  package.json: $notChecked") -and
        (Test-Line $text "  Files matching package.json: 0 of $($desktopFiles.Count)")) 'a linked package.json is not read'
    $locks = @(if ($IsWindows) { [IO.File]::Open($locked, 'Open', 'Read', 'None') })
    try { $text = Invoke-Diagnostics @('-PackageDirectory', $piped) 30 }
    finally { $locks | ForEach-Object Dispose }
    Assert-Diagnostics ((Test-Line $text "  Capture.ps1: $notChecked") -and
        (Test-Line $text "  Files matching package.json: $($desktopFiles.Count - $(if ($IsWindows) { 1 } else { 2 })) of $($desktopFiles.Count)")) 'a link target that must not be opened is never opened'
    $text = Invoke-Diagnostics @('-PackageDirectory', $linkedHealthy, '-Archive', (Join-Path $linkedHealthy 'Capture.ps1')) 30
    Assert-Refused $text 'Installed preview' 'an install folder that is a link is refused without its path'
    Assert-Refused $text 'Candidate archive' 'an archive under a linked folder is refused without its path or digest'
    $inside = Join-Path $linkedFolder $(if ($IsWindows) { 'nested' } else { 'Rooms' })
    $text = Invoke-Diagnostics @('-PackageDirectory', $inside, '-Archive', (Join-Path $inside (Split-Path -Leaf $privateFile))) 30
    Assert-Refused $text 'Installed preview' 'a folder reached through a link to private history is refused'
    Assert-Refused $text 'Candidate archive' 'a private file reached through a linked parent is refused'
    if (!$IsWindows) {
        $text = Invoke-Diagnostics @('-PackageDirectory', $rooms, '-Archive', $historyPipe) 30
        Assert-Refused $text 'Installed preview' 'private history given as the install folder is refused and never opened'
        Assert-Refused $text 'Candidate archive' 'private history given as the archive is refused and never opened'
        $text = Invoke-Diagnostics @('-PackageDirectory', $privateFolder, '-Archive',
            (Join-Path $localRoot "PoeDesktopPackages$($sep)..$($sep)PoeDesktop$($sep)Rooms$($sep)CANARY-HISTORY.txt")) 30
        Assert-Refused $text 'Installed preview' 'the private history parent is refused'
        Assert-Refused $text 'Candidate archive' 'a private file named through .. is refused without its digest'
    }

    # An inspection error fails closed and nothing below the folder is looked up. The recorder refuses the folder.
    $text = Invoke-Diagnostics @('-PackageDirectory', $installed, '-Archive', $archive) -Fail $downloads
    Assert-Refused $text 'Candidate archive' 'an archive below a folder that cannot be inspected is not checked'
    Assert-Diagnostics (Test-Line $text "  Files matching package.json: $($desktopFiles.Count) of $($desktopFiles.Count)") 'the other sections carry on after a refusal'
    $text = Invoke-Diagnostics @('-PackageDirectory', $installed) -Fail $installed
    Assert-Refused $text 'Installed preview' 'an install folder that cannot be inspected is not checked'
    $text = Invoke-Diagnostics @('-PackageDirectory', $installed) -Fail (Join-Path $installed 'Capture.ps1')
    Assert-Diagnostics ((Test-Line $text "  Capture.ps1: $notChecked") -and
        (Test-Line $text "  Files matching package.json: $($desktopFiles.Count - 1) of $($desktopFiles.Count)")) 'a package file that cannot be inspected is not hashed and does not match'
    $history = Join-Path $localRoot 'PoeDesktop'
    $text = Invoke-Diagnostics @('-PackageDirectory', $installed) -Fail $history
    Assert-Diagnostics ((Test-Line $text "  %LOCALAPPDATA%$($sep)PoeDesktop$($sep)Rooms: $notChecked") -and
        (Test-Line $text "  desktop-host.lock: $notChecked") -and (Test-Line $text "  rooms.lock: $notChecked")) 'history presence fails closed when its parent cannot be inspected'

    if (!$IsWindows) {
        # Linked history folders, in a LocalAppData of their own. The recorder fails any lookup below the link.
        $linkedHistory = Join-Path $work 'local with linked history'
        [void][IO.Directory]::CreateDirectory($linkedHistory)
        New-Link (Join-Path $linkedHistory 'PoeDesktop') $history 'SymbolicLink'
        $linkedRooms = Join-Path $work 'local with linked rooms'
        [void][IO.Directory]::CreateDirectory((Join-Path $linkedRooms 'PoeDesktop'))
        New-Link (Join-Path $linkedRooms "PoeDesktop$($sep)Rooms") $rooms 'SymbolicLink'
        foreach ($local in $linkedHistory, $linkedRooms) {
            $text = Invoke-Diagnostics @('-PackageDirectory', $installed) -LocalRoot $local
            Assert-Diagnostics ((Test-Line $text "  %LOCALAPPDATA%$($sep)PoeDesktop$($sep)Rooms: $notChecked") -and
                (Test-Line $text "  desktop-host.lock: $notChecked") -and (Test-Line $text "  rooms.lock: $notChecked")) "history presence stops at a link: $(Split-Path -Leaf $local)"
        }
        $linkedLock = Join-Path $work 'local with a linked lock'
        $lockRooms = Join-Path $linkedLock "PoeDesktop$($sep)Rooms"
        [void][IO.Directory]::CreateDirectory($lockRooms)
        [IO.File]::WriteAllText((Join-Path $lockRooms 'rooms.lock'), '')
        New-Link (Join-Path $lockRooms 'desktop-host.lock') $historyPipe 'SymbolicLink'
        $text = Invoke-Diagnostics @('-PackageDirectory', $installed) -LocalRoot $linkedLock 30
        Assert-Diagnostics ((Test-Line $text "  %LOCALAPPDATA%$($sep)PoeDesktop$($sep)Rooms: present") -and
            (Test-Line $text "  desktop-host.lock: $notChecked") -and (Test-Line $text '  rooms.lock: present')) 'a lock file that is a link is not checked, and the other lock still is'
        $emptyLocal = Join-Path $work 'local without history'
        [void][IO.Directory]::CreateDirectory($emptyLocal)
        $text = Invoke-Diagnostics @('-PackageDirectory', $installed) -LocalRoot $emptyLocal
        Assert-Diagnostics ((Test-Line $text "  %LOCALAPPDATA%$($sep)PoeDesktop$($sep)Rooms: absent") -and
            (Test-Line $text '  desktop-host.lock: absent') -and (Test-Line $text '  rooms.lock: absent')) 'absent history is still reported as absent'
    }

    $difference = @(Compare-Object $before @(Get-Snapshot $roots) -SyncWindow 0 | ForEach-Object { "$($_.SideIndicator) $($_.InputObject)" })
    if ($difference.Count) { $difference | ForEach-Object { Write-Host "DIFF $_" } }
    Assert-Diagnostics ($difference.Count -eq 0) 'diagnostics changed no file, mark or folder'

    # The comparison itself: writing and deleting a lookup log changes nothing it covers, and the same under the
    # install still shows. The pauses keep the two writes apart from the snapshots in time.
    function Test-WriteShows([string]$Folder) {
        $quiet = @(Get-Snapshot $roots)
        Start-Sleep -Milliseconds 60
        $probe = Join-Path $Folder ('lookups-' + [guid]::NewGuid().ToString('N') + '.txt')
        [IO.File]::AppendAllText($probe, "Get-Item|probe`n")
        [IO.File]::Delete($probe)
        Start-Sleep -Milliseconds 60
        @(Compare-Object $quiet @(Get-Snapshot $roots) -SyncWindow 0).Count -ne 0
    }
    Assert-Diagnostics (!(Test-WriteShows $logs)) 'writing and deleting a lookup log leaves the snapshot unchanged'
    Assert-Diagnostics (Test-WriteShows $installed) 'writing and deleting a file in the test install still changes the snapshot'
} finally {
    # Remove links first, so nothing below follows them.
    foreach ($link in $links) { if (Test-Path -LiteralPath $link) { Remove-Item -LiteralPath $link -Force } }
    foreach ($folder in @($work, $outside, $logs)) {
        if ($folder -and (Test-Path -LiteralPath $folder)) { Remove-Item -LiteralPath $folder -Recurse -Force }
    }
}
