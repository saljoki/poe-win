#Requires -Version 7.4

function Wait-PoeReviewGit {
    param([System.Threading.Tasks.Task]$Task, [System.Diagnostics.Stopwatch]$Timer)

    # Return from the .NET wait regularly so PowerShell can stop the background read.
    do {
        $remaining = [Math]::Max(0, 15000 - [int]$Timer.ElapsedMilliseconds)
        if ($Task.Wait([Math]::Min(100, $remaining))) { return }
    } while ($remaining -gt 0)
    throw 'Git did not finish reading the review source in time.'
}

function Invoke-PoeReviewGit {
    param(
        [string]$Executable,
        [string]$Directory,
        [string[]]$Arguments,
        [int]$Limit,
        [switch]$AllowNoMatch,
        [switch]$ReadAutoCrlf
    )

    $start = [System.Diagnostics.ProcessStartInfo]::new($Executable)
    $start.WorkingDirectory = $Directory
    $start.UseShellExecute = $false
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.CreateNoWindow = $true

    foreach ($name in @($start.Environment.Keys)) {
        if ($name.StartsWith('GIT_', [StringComparison]::OrdinalIgnoreCase) -and
            (!$ReadAutoCrlf -or $name -notin @('GIT_CONFIG_SYSTEM', 'GIT_CONFIG_GLOBAL'))) {
            [void]$start.Environment.Remove($name)
        }
    }

    $nullDevice = if ($IsWindows) { 'NUL' } else { '/dev/null' }
    if ($ReadAutoCrlf) {
        # Only this config query can read the operator's system and global files.
        $Arguments = @('config', '--includes', '--null', '--type=bool-or-str', '--get', 'core.autocrlf')
        $AllowNoMatch = $true
    } else {
        $start.Environment['GIT_CONFIG_NOSYSTEM'] = '1'
        $start.Environment['GIT_CONFIG_GLOBAL'] = $nullDevice
    }
    $start.Environment['GIT_ATTR_NOSYSTEM'] = '1'
    $start.Environment['GIT_OPTIONAL_LOCKS'] = '0'
    $start.Environment['GIT_TERMINAL_PROMPT'] = '0'
    $start.Environment['GIT_NO_LAZY_FETCH'] = '1'
    $start.Environment['GIT_NO_REPLACE_OBJECTS'] = '1'
    $start.Environment['GIT_ALLOW_PROTOCOL'] = ''

    $options = @(
        '--no-pager'
        '-c', 'core.fsmonitor=false'
        '-c', 'core.untrackedCache=false'
        '-c', "core.attributesFile=$nullDevice"
        '-c', 'protocol.allow=never'
    )
    foreach ($argument in ($options + $Arguments)) {
        $start.ArgumentList.Add($argument)
    }

    $process = [System.Diagnostics.Process]::new()
    $process.StartInfo = $start
    $output = [System.IO.MemoryStream]::new()
    $started = $false
    try {
        try {
            $started = $process.Start()
        } catch {
            throw 'Git could not be started.'
        }
        if (!$started) {
            throw 'Git could not be started.'
        }

        $process.StandardInput.Close()
        $errorDrain = $process.StandardError.BaseStream.CopyToAsync([System.IO.Stream]::Null)
        $stream = $process.StandardOutput.BaseStream
        $buffer = [byte[]]::new(8192)
        $timer = [System.Diagnostics.Stopwatch]::StartNew()
        do {
            $wanted = [int][Math]::Min($buffer.Length, $Limit - $output.Length + 1)
            $read = $stream.ReadAsync($buffer, 0, $wanted)
            Wait-PoeReviewGit -Task $read -Timer $timer
            $count = $read.Result
            if ($output.Length + $count -gt $Limit) {
                throw "Git review source exceeds the $Limit-byte limit."
            }
            $output.Write($buffer, 0, $count)
        } while ($count -ne 0)

        Wait-PoeReviewGit -Task $process.WaitForExitAsync() -Timer $timer
        Wait-PoeReviewGit -Task $errorDrain -Timer $timer

        if ($process.ExitCode -ne 0 -and (!$AllowNoMatch -or $process.ExitCode -ne 1)) {
            throw 'Git could not read the review source.'
        }

        [pscustomobject]@{ ExitCode = $process.ExitCode; Bytes = $output.ToArray() }
    } finally {
        if ($started -and !$process.HasExited) {
            try {
                $process.Kill($true)
                [void]$process.WaitForExit(500)
            } catch {
                # Git may exit before it can be stopped.
            }
        }
        $output.Dispose()
        $process.Dispose()
    }
}

function Get-PoeReviewSource {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [string]$Repository,

        [Parameter(Mandatory)]
        [ValidateSet('WorkingTree', 'Staged', 'LastCommit')]
        [string]$Scope,

        [string]$ExpectedHead
    )

    try {
        if (![System.IO.Path]::IsPathFullyQualified($Repository)) {
            throw 'An absolute path is required.'
        }
        $root = [System.IO.Path]::TrimEndingDirectorySeparator([System.IO.Path]::GetFullPath($Repository))
        $directory = [System.IO.DirectoryInfo]::new($root)
        if ($IsWindows) {
            if ($root -notmatch '^[A-Za-z]:\\' -or
                [System.IO.DriveInfo]::new($directory.Root.FullName).DriveType -eq [System.IO.DriveType]::Network) {
                throw 'A local drive is required.'
            }
            $ancestors = [System.Collections.Generic.Stack[System.IO.DirectoryInfo]]::new()
            for ($ancestor = $directory; $null -ne $ancestor; $ancestor = $ancestor.Parent) {
                $ancestors.Push($ancestor)
            }
            foreach ($ancestor in $ancestors) {
                if ($ancestor.Attributes -band [System.IO.FileAttributes]::ReparsePoint) {
                    throw 'A local directory is required.'
                }
            }
        }
        $gitDirectory = [System.IO.DirectoryInfo]::new([System.IO.Path]::Combine($root, '.git'))
        if (!$directory.Exists -or
            ($gitDirectory.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -or
            !$gitDirectory.Exists -or
            [System.IO.File]::Exists([System.IO.Path]::Combine($gitDirectory.FullName, 'commondir'))) {
            throw 'A standard repository is required.'
        }
        foreach ($name in @('alternates', 'http-alternates')) {
            if ([System.IO.File]::Exists([System.IO.Path]::Combine($gitDirectory.FullName, 'objects', 'info', $name))) {
                throw 'Self-contained object storage is required.'
            }
        }
    } catch {
        throw 'Select the absolute root of a standard local Git repository.'
    }

    $gitName = if ($IsWindows) { 'git.exe' } else { 'git' }
    $git = Get-Command -Name $gitName -CommandType Application -TotalCount 1 -ErrorAction SilentlyContinue
    if ($null -eq $git) {
        throw 'Git is required to read a review source.'
    }

    $utf8 = [System.Text.UTF8Encoding]::new($false, $true)
    $call = @{ Executable = $git.Source; Directory = $root }
    $top = Invoke-PoeReviewGit @call -Arguments @('rev-parse', '--show-toplevel') -Limit 32768
    try {
        $reportedRoot = [System.IO.Path]::TrimEndingDirectorySeparator(
            [System.IO.Path]::GetFullPath($utf8.GetString($top.Bytes).TrimEnd("`r", "`n"))
        )
    } catch {
        throw 'Git could not identify the selected repository root.'
    }
    $comparison = if ($IsWindows) { [StringComparison]::OrdinalIgnoreCase } else { [StringComparison]::Ordinal }
    if (![string]::Equals($reportedRoot, $root, $comparison)) {
        throw 'Select the absolute root of a standard local Git repository.'
    }

    $headArguments = @('rev-parse', '--verify', 'HEAD^{commit}')
    $headResult = Invoke-PoeReviewGit @call -Arguments $headArguments -Limit 128
    $head = $utf8.GetString($headResult.Bytes).TrimEnd("`r", "`n")
    $oidPattern = '\A(?:[0-9a-f]{40}|[0-9a-f]{64})\z'
    if ($head -cnotmatch $oidPattern) {
        throw 'Git did not return a valid commit ID.'
    }
    if ($PSBoundParameters.ContainsKey('ExpectedHead')) {
        if ($ExpectedHead -notmatch $oidPattern) {
            throw 'Supply the full expected Git commit ID.'
        }
        if (![string]::Equals($head, $ExpectedHead, [StringComparison]::OrdinalIgnoreCase)) {
            throw 'The repository HEAD changed. Refresh the review source.'
        }
    }

    $diffOptions = @(
        '--patch', '--no-color', '--no-ext-diff', '--no-textconv',
        '--no-relative', '--src-prefix=a/', '--dst-prefix=b/',
        '--submodule=short', '--ignore-submodules=dirty'
    )
    switch ($Scope) {
        'WorkingTree' {
            # Git can run a clean filter when comparing worktree contents with a commit.
            $filters = Invoke-PoeReviewGit @call -Arguments @(
                'config', '--includes', '--name-only', '--get-regexp',
                '^filter\..*\.(clean|smudge|process|required)$'
            ) -Limit 4096 -AllowNoMatch
            if ($filters.ExitCode -eq 0) {
                throw 'Working tree review requires a repository without configured Git filters.'
            }
            $Scope = 'WorkingTree'
            $arguments = @('diff') + $diffOptions + @($head, '--')
            $config = Invoke-PoeReviewGit @call -ReadAutoCrlf -Limit 4096
            $autoCrlf = [Text.Encoding]::ASCII.GetString($config.Bytes)
            if ($config.ExitCode -eq 0 -and $autoCrlf -match '\A(true|false|input)\x00\z') {
                $arguments = @('-c', "core.autocrlf=$($Matches[1].ToLowerInvariant())") + $arguments
            }
        }
        'Staged' {
            $Scope = 'Staged'
            $arguments = @('diff', '--cached') + $diffOptions + @($head, '--')
        }
        'LastCommit' {
            if ([System.IO.File]::Exists([System.IO.Path]::Combine($gitDirectory.FullName, 'info', 'grafts'))) {
                throw 'Last commit review requires a repository without Git grafts.'
            }
            $shallow = Invoke-PoeReviewGit @call -Arguments @('rev-parse', '--is-shallow-repository') -Limit 32
            if ($utf8.GetString($shallow.Bytes).TrimEnd("`r", "`n") -ne 'false') {
                throw 'Last commit review requires a repository with complete history.'
            }
            $Scope = 'LastCommit'
            $ancestry = Invoke-PoeReviewGit @call -Arguments @(
                'rev-list', '--parents', '--first-parent', '--max-count=1', $head, '--'
            ) -Limit 32768
            $commits = $utf8.GetString($ancestry.Bytes).TrimEnd("`r", "`n").Split(' ')
            if ($commits[0] -cne $head -or ($commits.Length -gt 1 -and $commits[1] -cnotmatch $oidPattern)) {
                throw 'Git could not identify the previous commit.'
            }
            if ($commits.Length -eq 1) {
                $arguments = @('diff-tree', '--root', '--no-commit-id', '-r') + $diffOptions + @($head, '--')
            } else {
                $arguments = @('diff') + $diffOptions + @($commits[1], $head, '--')
            }
        }
    }

    $result = Invoke-PoeReviewGit @call -Arguments $arguments -Limit 256KB
    if ($result.Bytes.Length -eq 0) {
        throw 'There are no changes in the selected review scope.'
    }
    try {
        $patch = $utf8.GetString($result.Bytes)
    } catch {
        throw 'The Git patch is not valid UTF-8.'
    }

    $current = Invoke-PoeReviewGit @call -Arguments $headArguments -Limit 128
    if ($utf8.GetString($current.Bytes).TrimEnd("`r", "`n") -cne $head) {
        throw 'The repository HEAD changed. Refresh the review source.'
    }

    [pscustomobject]@{
        Head = $head
        Scope = $Scope
        Patch = $patch
        Sha256 = [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($result.Bytes)).ToLowerInvariant()
    }
}
