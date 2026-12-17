#Requires -Version 7.4

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../../src/Poe.Desktop/ReviewSource.ps1')

function Assert-That {
    param([bool]$Condition, [string]$Message)
    if (!$Condition) {
        throw $Message
    }
}

function Assert-ReviewError {
    param([scriptblock]$Action, [string]$Expected)
    try {
        $null = & $Action
    } catch {
        if ($_.Exception.Message -like $Expected) {
            return
        }
        throw
    }
    throw "Expected a review-source error matching '$Expected'."
}

function Invoke-FixtureGit {
    param([string[]]$Arguments)
    $result = & $git.Source -C $repository @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "Git fixture command failed: $($Arguments -join ' ')."
    }
    $result
}

$git = Get-Command -Name git -CommandType Application -TotalCount 1
$temp = Join-Path ([System.IO.Path]::GetTempPath()) ('poe git review ' + [guid]::NewGuid())
$repository = Join-Path $temp 'project é'
$null = New-Item -ItemType Directory -Path $repository
$tracked = Join-Path $repository 'tracked.txt'
$untracked = Join-Path $repository 'private.txt'
$envOverrides = [ordered]@{
    GIT_DIR = Join-Path $temp 'not-a-repository'
    GIT_WORK_TREE = $temp
    GIT_CONFIG_COUNT = '1'
    GIT_CONFIG_KEY_0 = 'filter.inherited.clean'
    GIT_CONFIG_VALUE_0 = 'false'
    GIT_EXTERNAL_DIFF = 'false'
}
$savedEnvironment = @{}
function Restore-FixtureVariable([string]$Name) {
    # Newer runtimes preserve an empty GIT_DIR, which changes Git discovery.
    if ($null -eq $savedEnvironment[$Name]) {
        Remove-Item -LiteralPath "Env:$Name" -ErrorAction SilentlyContinue
    } else {
        [System.Environment]::SetEnvironmentVariable($Name, $savedEnvironment[$Name])
    }
}
try {
    $null = Invoke-FixtureGit -Arguments @('init', '--quiet')
    $null = Invoke-FixtureGit -Arguments @('config', 'user.email', 'test@example.invalid')
    $null = Invoke-FixtureGit -Arguments @('config', 'user.name', 'Poe test')
    $null = Invoke-FixtureGit -Arguments @('config', 'core.autocrlf', 'false')
    $null = Invoke-FixtureGit -Arguments @('config', 'commit.gpgSign', 'false')
    Assert-ReviewError { Get-PoeReviewSource -Repository $repository -Scope Staged } '*could not read*'
    [System.IO.File]::WriteAllText($tracked, "tracked root commit`n")
    $null = Invoke-FixtureGit -Arguments @('add', 'tracked.txt')
    $null = Invoke-FixtureGit -Arguments @('commit', '--quiet', '-m', 'root')
    $rootHead = Invoke-FixtureGit -Arguments @('rev-parse', 'HEAD')

    $rootCommit = Get-PoeReviewSource -Repository $repository -Scope LastCommit
    Assert-That ($rootCommit.Head -ceq $rootHead -and $rootCommit.Patch.Contains('+tracked root commit')) 'The root commit must produce a creation patch.'
    Assert-ReviewError { Get-PoeReviewSource -Repository $repository -Scope WorkingTree } '*no changes*'

    [System.IO.File]::WriteAllText($tracked, "committed café`n")
    $null = Invoke-FixtureGit -Arguments @('add', 'tracked.txt')
    $null = Invoke-FixtureGit -Arguments @('commit', '--quiet', '-m', 'second')
    $head = Invoke-FixtureGit -Arguments @('rev-parse', 'HEAD')
    [System.IO.File]::WriteAllText($tracked, "staged café`n")
    $null = Invoke-FixtureGit -Arguments @('add', 'tracked.txt')
    [System.IO.File]::WriteAllText($tracked, "working café`n")
    [System.IO.File]::WriteAllText($untracked, "untracked private content`n")
    $index = Join-Path $repository '.git/index'
    $indexHash = (Get-FileHash -LiteralPath $index).Hash

    $null = Invoke-FixtureGit -Arguments @('config', 'diff.external', 'echo invoked > external-ran')
    $null = Invoke-FixtureGit -Arguments @('config', 'diff.fixture.textconv', 'echo invoked > textconv-ran')
    [System.IO.File]::WriteAllText((Join-Path $repository '.gitattributes'), "tracked.txt diff=fixture`n")
    $fsmonitor = Join-Path $repository '.git/hooks/review-fsmonitor'
    [System.IO.File]::WriteAllText($fsmonitor, "#!/bin/sh`necho invoked > fsmonitor-ran`n")
    if (!$IsWindows) {
        [System.IO.File]::SetUnixFileMode($fsmonitor, 'UserRead, UserWrite, UserExecute')
    }
    $null = Invoke-FixtureGit -Arguments @('config', 'core.fsmonitor', './.git/hooks/review-fsmonitor')

    foreach ($name in $envOverrides.Keys) {
        $savedEnvironment[$name] = [System.Environment]::GetEnvironmentVariable($name)
        [System.Environment]::SetEnvironmentVariable($name, $envOverrides[$name])
    }
    try {
        $working = @(Get-PoeReviewSource -Repository $repository -Scope workingtree -ExpectedHead $head)
        $staged = Get-PoeReviewSource -Repository $repository -Scope Staged
        $commit = Get-PoeReviewSource -Repository $repository -Scope LastCommit
    } finally {
        foreach ($name in $savedEnvironment.Keys) {
            Restore-FixtureVariable $name
        }
        $savedEnvironment.Clear()
    }

    Assert-That ($working.Count -eq 1 -and $working[0].Scope -ceq 'WorkingTree') 'WorkingTree must return one result with the canonical scope.'
    $working = $working[0]
    Assert-That ($working.Patch.Contains('+working café') -and !$working.Patch.Contains('untracked private content')) 'WorkingTree must compare tracked working files with HEAD.'
    Assert-That ($staged.Scope -ceq 'Staged' -and $staged.Patch.Contains('+staged café') -and !$staged.Patch.Contains('working café')) 'Staged must read index contents.'
    Assert-That ($commit.Scope -ceq 'LastCommit' -and $commit.Patch.Contains('+committed café') -and !$commit.Patch.Contains('staged café')) 'LastCommit must compare HEAD with its parent.'
    foreach ($source in @($working, $staged, $commit)) {
        $bytes = [System.Text.Encoding]::UTF8.GetBytes($source.Patch)
        $expectedHash = [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
        Assert-That ($source.Head -ceq $head -and $source.Sha256 -ceq $expectedHash) 'The result must identify the commit and hash the full UTF-8 patch.'
    }
    Assert-That ((Get-FileHash -LiteralPath $index).Hash -eq $indexHash) 'Reading a review source must leave the index intact.'
    Assert-That (!(Test-Path (Join-Path $repository 'external-ran')) -and !(Test-Path (Join-Path $repository 'textconv-ran'))) 'Git diff drivers must stay disabled.'
    Assert-That (!(Test-Path (Join-Path $repository 'fsmonitor-ran'))) 'Git filesystem monitor hooks must stay disabled.'
    $null = Invoke-FixtureGit -Arguments @('config', '--unset', 'core.fsmonitor')
    Assert-ReviewError { Get-PoeReviewSource -Repository $repository -Scope WorkingTree -ExpectedHead $rootHead } '*HEAD changed*'
    Assert-ReviewError { Get-PoeReviewSource -Repository $repository -Scope WorkingTree -ExpectedHead 'HEAD~1' } '*full expected Git commit ID*'
    Assert-ReviewError { Get-PoeReviewSource -Repository '.' -Scope Staged } '*absolute root*'
    Assert-ReviewError { Get-PoeReviewSource -Repository $temp -Scope Staged } '*absolute root*'
    Assert-ReviewError { Get-PoeReviewSource -Repository $git.Source -Scope Staged } '*absolute root*'

    $null = Invoke-FixtureGit -Arguments @('config', 'filter.fixture.clean', 'echo invoked > filter-ran')
    [System.IO.File]::WriteAllText((Join-Path $repository '.gitattributes'), "tracked.txt filter=fixture`n")
    Assert-ReviewError { Get-PoeReviewSource -Repository $repository -Scope WorkingTree } '*configured Git filters*'
    Assert-That ((Get-PoeReviewSource -Repository $repository -Scope Staged).Patch.Contains('+staged café')) 'Staged review must avoid worktree filters.'
    Assert-That (!(Test-Path (Join-Path $repository 'filter-ran'))) 'Review must not execute a configured filter.'
    $null = Invoke-FixtureGit -Arguments @('config', '--unset', 'filter.fixture.clean')

    $filterMarker = Join-Path $repository 'filter-ran'
    $filterCommand = 'echo invoked > filter-ran'
    $include = Join-Path $repository '.git/review-filter.config'
    [System.IO.File]::WriteAllText($include, "[filter `"fixture`"]`n`tclean = $filterCommand`n")
    $null = Invoke-FixtureGit -Arguments @('config', 'include.path', 'review-filter.config')
    Assert-ReviewError { Get-PoeReviewSource -Repository $repository -Scope WorkingTree } '*configured Git filters*'
    Assert-That (!(Test-Path -LiteralPath $filterMarker)) 'Review must not execute a filter from an included Git config.'
    $null = Invoke-FixtureGit -Arguments @('config', '--unset', 'include.path')

    $null = Invoke-FixtureGit -Arguments @('config', 'extensions.worktreeConfig', 'true')
    $null = Invoke-FixtureGit -Arguments @('config', '--worktree', 'filter.fixture.clean', $filterCommand)
    Assert-ReviewError { Get-PoeReviewSource -Repository $repository -Scope WorkingTree } '*configured Git filters*'
    Assert-That (!(Test-Path -LiteralPath $filterMarker)) 'Review must not execute a filter from the worktree config.'
    $null = Invoke-FixtureGit -Arguments @('config', '--worktree', '--unset', 'filter.fixture.clean')
    $null = Invoke-FixtureGit -Arguments @('config', '--unset', 'extensions.worktreeConfig')

    $null = Invoke-FixtureGit -Arguments @('config', 'filter.fixture.process', $filterCommand)
    Assert-ReviewError { Get-PoeReviewSource -Repository $repository -Scope WorkingTree } '*configured Git filters*'
    Assert-That (!(Test-Path -LiteralPath $filterMarker)) 'Review must not execute a process filter.'
    $null = Invoke-FixtureGit -Arguments @('config', '--unset', 'filter.fixture.process')

    $grafts = Join-Path $repository '.git/info/grafts'
    [System.IO.File]::WriteAllText($grafts, "$head`n")
    Assert-ReviewError { Get-PoeReviewSource -Repository $repository -Scope LastCommit } '*without Git grafts*'
    Assert-That ((Get-PoeReviewSource -Repository $repository -Scope Staged).Patch.Contains('+staged café')) 'Grafts must only block last-commit review.'
    Remove-Item -LiteralPath $grafts

    $shallow = Join-Path $temp 'shallow'
    $null = Invoke-FixtureGit -Arguments @('-c', 'protocol.file.allow=always', 'clone', '--quiet', '--no-local', '--depth=1', $repository, $shallow)
    Assert-ReviewError { Get-PoeReviewSource -Repository $shallow -Scope LastCommit } '*complete history*'

    foreach ($alternateName in 'alternates', 'http-alternates') {
        $alternate = Join-Path $repository ".git/objects/info/$alternateName"
        [System.IO.File]::WriteAllText($alternate, (Join-Path $shallow '.git/objects') + "`n")
        Assert-ReviewError { Get-PoeReviewSource -Repository $repository -Scope Staged } '*standard local Git repository*'
        Remove-Item -LiteralPath $alternate
    }

    [System.IO.File]::WriteAllText((Join-Path $repository '.gitattributes'), "tracked.txt diff`n")
    [System.IO.File]::WriteAllBytes($tracked, [byte[]]@(0x66, 0x6f, 0x80, 0x0a))
    Assert-ReviewError { Get-PoeReviewSource -Repository $repository -Scope WorkingTree } '*valid UTF-8*'
    [System.IO.File]::WriteAllText($tracked, ('x' * 256KB) + "`n")
    Assert-ReviewError { Get-PoeReviewSource -Repository $repository -Scope WorkingTree } '*262144-byte limit*'

    $nested = Join-Path $repository 'nested'
    $null = New-Item -ItemType Directory -Path $nested
    Assert-ReviewError { Get-PoeReviewSource -Repository $nested -Scope Staged } '*absolute root*'
    $worktree = Join-Path $temp 'linked'
    $null = Invoke-FixtureGit -Arguments @('worktree', 'add', '--quiet', '--detach', $worktree, $head)
    Assert-ReviewError { Get-PoeReviewSource -Repository $worktree -Scope LastCommit } '*absolute root*'

    $null = Invoke-FixtureGit -Arguments @('reset', '--quiet', '--hard', $head)
    $null = Invoke-FixtureGit -Arguments @('checkout', '--quiet', '--detach', $rootHead)
    [System.IO.File]::WriteAllText((Join-Path $repository 'side.txt'), "second-parent content`n")
    $null = Invoke-FixtureGit -Arguments @('add', 'side.txt')
    $null = Invoke-FixtureGit -Arguments @('commit', '--quiet', '-m', 'side')
    $sideHead = Invoke-FixtureGit -Arguments @('rev-parse', 'HEAD')
    $null = Invoke-FixtureGit -Arguments @('checkout', '--quiet', '--detach', $head)
    $null = Invoke-FixtureGit -Arguments @('merge', '--quiet', '--no-ff', '-m', 'merge', $sideHead)
    $merge = Get-PoeReviewSource -Repository $repository -Scope LastCommit
    Assert-That ($merge.Patch.Contains('+second-parent content') -and !$merge.Patch.Contains('committed café')) 'LastCommit must compare a merge with its first parent.'

    $slowChild = Join-Path $temp 'stalled.ps1'
    $ready = Join-Path $temp 'stalled.ready'
    [IO.File]::WriteAllText($slowChild, @'
param([string]$Ready)
[IO.File]::WriteAllText("$Ready.tmp", [string]$PID)
[IO.File]::Move("$Ready.tmp", $Ready)
Start-Sleep -Seconds 30
'@)
    $worker = [PowerShell]::Create()
    try {
        $null = $worker.AddScript({
            param($Reader, $Executable, $Directory, $Child, $Ready)
            $ErrorActionPreference = 'Stop'
            . $Reader
            Invoke-PoeReviewGit -Executable $Executable -Directory $Directory -Arguments @(
                '-c', 'alias.review-stall=!exec pwsh -NoProfile -NonInteractive -File', 'review-stall', $Child, $Ready
            ) -Limit 4096
        }.ToString()).AddArgument((Join-Path $PSScriptRoot '../../src/Poe.Desktop/ReviewSource.ps1'))
        $null = $worker.AddArgument($git.Source).AddArgument($repository).AddArgument($slowChild).AddArgument($ready)
        $null = $worker.BeginInvoke()
        $startup = [Diagnostics.Stopwatch]::StartNew()
        while (!(Test-Path -LiteralPath $ready) -and $startup.ElapsedMilliseconds -lt 10000) {
            Start-Sleep -Milliseconds 25
        }
        Assert-That (Test-Path -LiteralPath $ready) 'The stalled process did not start.'
        $childId = [int][IO.File]::ReadAllText($ready)
        $stop = [Diagnostics.Stopwatch]::StartNew()
        $worker.Stop()
        Assert-That ($stop.ElapsedMilliseconds -lt 3000) 'Stopping a stalled review read should not wait for the Git deadline.'
        $exited = $null -eq (Get-Process -Id $childId -ErrorAction SilentlyContinue)
        if (!$exited -and $IsLinux) {
            # Some container init processes leave terminated children in the process table.
            $status = Get-Content -LiteralPath "/proc/$childId/status" -ErrorAction SilentlyContinue
            $exited = !$status -or ($status -match '^State:\s+Z').Count -gt 0
        }
        Assert-That $exited 'Stopping a review read must terminate the process.'
    } finally {
        $worker.Dispose()
    }

    Write-Output 'Desktop Git review source tests passed.'
} finally {
    foreach ($name in $savedEnvironment.Keys) {
        Restore-FixtureVariable $name
    }
    Remove-Item -LiteralPath $temp -Recurse -Force
}
