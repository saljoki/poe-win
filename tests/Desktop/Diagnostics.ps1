#Requires -Version 7.4
# Offline checks for tools/Desktop/Get-PoeDesktopDiagnostics.ps1. The summary compares installed files with
# package.json, shows paths only from %USERPROFILE% or %LOCALAPPDATA%, never shows history, environment values,
# download addresses or unexpected names, and changes nothing. Runs on Linux and Windows. Windows cannot redirect the
# profile, so there the fake install sits in LocalAppData and the real private history folder is never touched.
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

function Invoke-Diagnostics([string[]]$Arguments) {
    $info = [Diagnostics.ProcessStartInfo]::new((Get-Process -Id $PID).Path)
    foreach ($argument in @('-NoProfile', '-NonInteractive', '-File', $tool) + $Arguments) { $info.ArgumentList.Add($argument) }
    $info.UseShellExecute = $false
    $info.RedirectStandardOutput = $info.RedirectStandardError = $true
    $info.WorkingDirectory = $work
    $info.Environment['POE_DIAGNOSTICS_CHECK'] = 'CANARY-ENVIRONMENT'
    $info.Environment['POWERSHELL_TELEMETRY_OPTOUT'] = '1'
    if (!$IsWindows) {
        $info.Environment['HOME'] = $profileRoot
        $info.Environment['XDG_DATA_HOME'] = $localRoot
    }
    $process = [Diagnostics.Process]::Start($info)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(120000)) { throw 'The diagnostics timed out.' }
        $text = $stdout.GetAwaiter().GetResult()
        $errors = $stderr.GetAwaiter().GetResult()
        if ($process.ExitCode -ne 0 -or $errors) { throw "The diagnostics failed ($($process.ExitCode)): $errors" }
        foreach ($canary in $canaries + @($work, $profileRoot)) {
            if ($text.Contains($canary, [StringComparison]::OrdinalIgnoreCase)) { throw "The diagnostics output contains $canary." }
        }
        $text
    } finally {
        if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit() }
        $process.Dispose()
    }
}

function Get-Snapshot([string[]]$Roots) {
    foreach ($root in $Roots) {
        $items = @(Get-Item -LiteralPath $root -Force)
        if ($items[0].PSIsContainer) { $items += @(Get-ChildItem -LiteralPath $root -Recurse -Force) }
        foreach ($item in $items) {
            $line = "$($item.FullName)|$($item.PSIsContainer)|$($item.LastWriteTimeUtc.Ticks)"
            if (!$item.PSIsContainer) {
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

$work = $profileRoot = $localRoot = $outside = $null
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
            [IO.File]::WriteAllText((Join-Path $rooms $name), 'CANARY-HISTORY')
        }
        $roots += Join-Path $localRoot 'PoeDesktop'
    }
    # NTFS can list a file's cached directory timestamps until the file is next opened, and the snapshot opens every
    # file to hash it. Take one pass to settle them, so the comparison sees only what the diagnostics change.
    $null = @(Get-Snapshot $roots)
    $before = @(Get-Snapshot $roots)

    $text = Invoke-Diagnostics @('-PackageDirectory', $installed, '-Archive', $archive)
    $location = "%LOCALAPPDATA%$sep$(if ($IsWindows) { Split-Path $work -Leaf } else { 'PoeDesktopPackages' })$($sep)Poe Desktop preview"
    Assert-Diagnostics ((Test-Line $text "  Location: $location") -and
        (Test-Line $text "  Manifest: schema 1, runtime win-x64, revision $revision") -and
        (Test-Line $text "  Files matching package.json: $($desktopFiles.Count) of $($desktopFiles.Count)") -and
        (Test-Line $text '  Other items in the folder: 0') -and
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
        (Test-Line $text '  Other items in the folder: 1')) 'changed, missing and unexpected files are reported without their names or values'
    Assert-Diagnostics (Test-Line $text '  Location: a folder outside your user profile (not shown)') 'a path outside the profile is not shown'

    $text = Invoke-Diagnostics @('-PackageDirectory', $broken)
    Assert-Diagnostics ((Test-Line $text '  Manifest: unreadable') -and
        (Test-Line $text "  Files matching package.json: 0 of $($desktopFiles.Count)")) 'malformed package.json is unreadable and matches nothing'
    $text = Invoke-Diagnostics @('-PackageDirectory', (Join-Path $installRoot 'removed preview'))
    Assert-Diagnostics ($text -cmatch '(?m)^Candidate archive\r?\n  Not given\r?$' -and (Test-Line $text '  Not found')) 'removed install and absent archive'

    $difference = @(Compare-Object $before @(Get-Snapshot $roots) -SyncWindow 0 | ForEach-Object { "$($_.SideIndicator) $($_.InputObject)" })
    if ($difference.Count) { $difference | ForEach-Object { Write-Host "DIFF $_" } }
    Assert-Diagnostics ($difference.Count -eq 0) 'diagnostics changed no file, mark or folder'
} finally {
    foreach ($folder in @($work, $outside)) {
        if ($folder -and (Test-Path -LiteralPath $folder)) { Remove-Item -LiteralPath $folder -Recurse -Force }
    }
}
