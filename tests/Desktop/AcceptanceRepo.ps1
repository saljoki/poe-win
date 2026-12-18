#Requires -Version 7.4
# Offline checks for the disposable repository commands in docs/collaboration/desktop-acceptance.md. The commands are
# read from the guide's step 3 and step 9 blocks, not copied, and run one top-level statement at a time, carrying on
# after an error, as a console does with pasted lines. Each case uses a fake profile and starts in another repository
# with staged work, in a child with no Git settings of its own. Step 3 must only ever create a new folder, stop at the
# first failure, including its last Git call and the fingerprint, and change nothing that already existed. It must
# refuse inherited Git settings that point at another repository before creating anything, and leave them set. Step 3
# keeps a path, revision and fingerprint only when everything worked, and step 9 must remove only the folder that step 3
# created. Runs on Linux and Windows.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repository = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).ProviderPath
$guide = [IO.File]::ReadAllText((Join-Path $repository 'docs/collaboration/desktop-acceptance.md'))
$realGit = (Get-Command -Name git -CommandType Application -TotalCount 1).Source
$pattern = '\APoeAcceptanceRepo-[0-9a-f]{8}\z'
$env:GIT_OPTIONAL_LOCKS = '0'
# The console's own state, not the steps': on Windows PowerShell keeps its startup cache under the profile's AppData, which
# Windows places from USERPROFILE. On Linux the XDG folders below keep it outside the fake profile.
$shellState = if ($IsWindows) { @('AppData') } else { @() }

$script:lastRuns = @()
function Assert-Steps([bool]$Condition, [string]$Label) {
    if (!$Condition) {
        # Show what the documented commands did, without the file listing, so a failure on another platform can be read.
        $detail = @($script:lastRuns | ForEach-Object {
            [ordered]@{ Repo = $_.Repo; RepoIsText = $_.RepoIsText; Head = $_.Head; Before = $_.Before; Output = $_.Output; Failures = $_.Failures }
        }) | ConvertTo-Json -Depth 3 -Compress
        $folders = if (Get-Variable case -Scope Script -ErrorAction SilentlyContinue) {
            @(Get-ChildItem -LiteralPath $script:case.Profile -Force -Name -ErrorAction SilentlyContinue) -join ', '
        }
        throw "Acceptance repository check failed: $Label. Profile folder: $folders. Last runs: $detail"
    }
    "PASS $Label"
}

function Get-StepBlock([string]$Step, [string]$Contains) {
    $section = [regex]::Match($guide, "(?ms)^### $Step\. .*?(?=^##|\z)").Value
    $blocks = @([regex]::Matches($section, '(?ms)^```powershell\r?\n(.*?)^```') | ForEach-Object { $_.Groups[1].Value } |
        Where-Object { $_.Contains($Contains) })
    if ($blocks.Count -ne 1) { throw "Expected one step $Step block containing $Contains, found $($blocks.Count)." }
    $blocks[0]
}

function Invoke-FixtureGit([string]$Directory) {
    $output = & $realGit -C $Directory -c commit.gpgsign=false -c core.autocrlf=false -c user.name=Fixture `
        -c user.email=fixture@example.invalid @args
    if ($LASTEXITCODE) { throw "Fixture git $($args[0]) failed in $Directory." }
    $output
}

function New-StagedRepository([string]$Directory) {
    [void][IO.Directory]::CreateDirectory($Directory)
    Invoke-FixtureGit $Directory init -q
    [IO.File]::WriteAllText((Join-Path $Directory 'keep.txt'), "committed`n")
    Invoke-FixtureGit $Directory add -- keep.txt
    Invoke-FixtureGit $Directory commit -qm 'Existing work'
    [IO.File]::WriteAllText((Join-Path $Directory 'keep.txt'), "staged work`n")
    Invoke-FixtureGit $Directory add -- keep.txt
    [IO.File]::WriteAllText((Join-Path $Directory 'notes.txt'), 'keepme')
}

function Get-Tree([string]$Root, [string[]]$Skip = @()) {
    # Names, sizes, write times and SHA-256 of every file and folder, including .git.
    $prefix = $Root.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    @(foreach ($item in Get-ChildItem -LiteralPath $Root -Recurse -Force) {
        $relative = $item.FullName.Substring($prefix.Length)
        if (@($Skip | Where-Object { $relative -eq $_ -or $relative.StartsWith($_ + [IO.Path]::DirectorySeparatorChar) }).Count) { continue }
        if ($item.PSIsContainer) { "D $relative" }
        else { "F $relative $($item.Length) $($item.LastWriteTimeUtc.Ticks) $((Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash)" }
    }) | Sort-Object
}

function Get-GitState([string]$Directory) {
    # Read-only with GIT_OPTIONAL_LOCKS=0: HEAD, the staged index and the repository's own config.
    @(Invoke-FixtureGit $Directory rev-parse HEAD) + @(Invoke-FixtureGit $Directory diff --cached --name-status) +
        @(Invoke-FixtureGit $Directory config --local --list)
}

function Test-Same($Before, $After) {
    $old = @($Before | Where-Object { $null -ne $_ })
    $new = @($After | Where-Object { $null -ne $_ })
    $old.Count -eq $new.Count -and ($old.Count -eq 0 -or (Compare-Object $old $new -SyncWindow 0 -CaseSensitive | Measure-Object).Count -eq 0)
}

$runner = @'
param([string]$Result, [Parameter(ValueFromRemainingArguments)][string[]]$Blocks)
# A console runs each pasted statement and carries on after an error.
$ErrorActionPreference = 'Continue'
$profileRoot = $env:USERPROFILE
$results = foreach ($block in $Blocks) {
    $parseErrors = $null
    $ast = [Management.Automation.Language.Parser]::ParseInput([IO.File]::ReadAllText($block), [ref]$null, [ref]$parseErrors)
    if ($parseErrors) { throw "The block does not parse: $($parseErrors -join '; ')" }
    $output = [Collections.Generic.List[string]]::new()
    $failures = [Collections.Generic.List[string]]::new()
    foreach ($statement in $ast.EndBlock.Statements) {
        try {
            foreach ($line in @(. ([scriptblock]::Create($statement.Extent.Text)) 2>&1)) {
                if ($line -is [Management.Automation.ErrorRecord]) { $failures.Add([string]$line) } else { $output.Add([string]$line) }
            }
        } catch { $failures.Add([string]$_) }
    }
    [ordered]@{
        Repo = if ($null -eq (Get-Variable repo -ValueOnly -ErrorAction SilentlyContinue)) { $null } else { $repo }
        RepoIsText = (Get-Variable repo -ValueOnly -ErrorAction SilentlyContinue) -is [string]
        Head = [string](Get-Variable head -ValueOnly -ErrorAction SilentlyContinue)
        Before = @(Get-Variable before -ValueOnly -ErrorAction SilentlyContinue | Where-Object { $null -ne $_ }).Count
        Output = @($output)
        Failures = @($failures)
        Tree = @(Get-ChildItem -LiteralPath $profileRoot -Recurse -Force -File | ForEach-Object {
            "$($_.FullName.Substring($profileRoot.Length + 1))|$($_.Length)|$($_.LastWriteTimeUtc.Ticks)|$((Get-FileHash -LiteralPath $_.FullName).Hash)"
        } | Sort-Object)
    }
}
[IO.File]::WriteAllText($Result, (ConvertTo-Json -InputObject @($results) -Depth 4))
'@

$work = [IO.Directory]::CreateTempSubdirectory('poe-acceptance-repo-').FullName
try {
    $runnerPath = Join-Path $work 'runner.ps1'
    [IO.File]::WriteAllText($runnerPath, $runner)
    function Get-BlockFile([string]$Name, [string]$Step, [string]$Contains) {
        $path = Join-Path $work "$Name.ps1"
        [IO.File]::WriteAllText($path, (Get-StepBlock $Step $Contains))
        $path
    }
    $blockFiles = @{ create = Get-BlockFile 'create' 3 'PoeAcceptanceRepo'; compare = Get-BlockFile 'compare' 9 'Compare-Object' }

    function New-Case([string]$Name) {
        $root = Join-Path $work $Name
        $case = [pscustomobject]@{ Root = $root; Profile = (Join-Path $root 'profile'); Current = (Join-Path $root 'current repo') }
        [void][IO.Directory]::CreateDirectory($case.Profile)
        New-StagedRepository $case.Current
        $case
    }

    function Invoke-Steps($Case, [string[]]$Blocks) {
        $result = Join-Path $Case.Root 'result.json'
        $info = [Diagnostics.ProcessStartInfo]::new((Get-Process -Id $PID).Path)
        foreach ($argument in @('-NoProfile', '-NonInteractive', '-File', $runnerPath, '-Result', $result) + $Blocks) {
            $info.ArgumentList.Add($argument)
        }
        $info.UseShellExecute = $false
        $info.RedirectStandardOutput = $info.RedirectStandardError = $true
        $info.WorkingDirectory = $Case.Current
        # Start from a window with no Git settings of its own, as a new console would have. A case sets any it needs in a block.
        foreach ($name in @($info.Environment.Keys | Where-Object { $_ -like 'GIT_*' })) { [void]$info.Environment.Remove($name) }
        foreach ($name in 'USERPROFILE', 'HOME') { $info.Environment[$name] = $Case.Profile }
        foreach ($name in 'XDG_CONFIG_HOME', 'XDG_CACHE_HOME', 'XDG_DATA_HOME') { $info.Environment[$name] = Join-Path $Case.Root $name }
        $info.Environment['GIT_CONFIG_NOSYSTEM'] = '1'
        $info.Environment['GIT_TERMINAL_PROMPT'] = '0'
        $info.Environment['POWERSHELL_TELEMETRY_OPTOUT'] = '1'
        $process = [Diagnostics.Process]::Start($info)
        try {
            $stdout = $process.StandardOutput.ReadToEndAsync()
            $stderr = $process.StandardError.ReadToEndAsync()
            if (!$process.WaitForExit(120000)) { throw 'The documented commands timed out.' }
            [void]$stdout.GetAwaiter().GetResult()
            $errors = $stderr.GetAwaiter().GetResult()
            if ($process.ExitCode -ne 0 -or ![IO.File]::Exists($result)) { throw "The runner failed ($($process.ExitCode)): $errors" }
        } finally {
            if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit() }
            $process.Dispose()
        }
        $script:lastRuns = @(Get-Content -LiteralPath $result -Raw | ConvertFrom-Json)
        $script:lastRuns
    }

    function Get-NewFolders($Case, [string[]]$Known) {
        @(Get-ChildItem -LiteralPath $Case.Profile -Force -Directory | Where-Object { $_.Name -cnotin (@($Known) + $shellState) } |
            ForEach-Object Name)
    }

    function Get-ProfileTree($Case, [string[]]$Skip = @()) { Get-Tree $Case.Profile (@($Skip) + $shellState) }

    # A first run beside an old PoeAcceptanceRepo that holds a repository with staged work.
    $case = New-Case 'first run'
    $old = Join-Path $case.Profile 'PoeAcceptanceRepo'
    New-StagedRepository $old
    $oldTree = Get-Tree $old
    $oldGit = Get-GitState $old
    $currentTree = Get-Tree $case.Current
    $runs = Invoke-Steps $case $blockFiles.create, $blockFiles.compare
    $new = @(Get-NewFolders $case @('PoeAcceptanceRepo'))
    Assert-Steps ($runs[0].RepoIsText -and $new.Count -eq 1 -and $new[0] -cmatch $pattern -and
        $runs[0].Repo -ceq (Join-Path $case.Profile $new[0]) -and !$runs[0].Failures.Count) 'step 3 creates one new PoeAcceptanceRepo-<8 hex> folder and returns its path'
    $repo = $runs[0].Repo
    $staged = @(Invoke-FixtureGit $repo diff --cached --numstat)
    $patch = (Invoke-FixtureGit $repo diff --cached) -join "`n"
    Assert-Steps ($runs[0].Head -ceq (Invoke-FixtureGit $repo rev-parse HEAD) -and $runs[0].Before -gt 0 -and
        $staged.Count -eq 1 -and $staged[0] -ceq "2`t2`tlimit.cs" -and $patch.Contains('@@ -1,4 +1,4 @@') -and $patch.Contains('@@ -9,4 +9,4 @@') -and
        @(Invoke-FixtureGit $repo diff --numstat)[0] -ceq "1`t0`tlimit.cs" -and
        @(Invoke-FixtureGit $repo ls-files --others --exclude-standard) -ceq 'notes.txt' -and
        @(Invoke-FixtureGit $repo config --local user.email) -ceq 'acceptance@example.invalid') 'the new repository has the staged two-hunk change, one unstaged line and one untracked file'
    Assert-Steps (!$runs[1].Output.Count -and !$runs[1].Failures.Count) 'the step 9 comparison prints nothing after an unchanged repository'
    Assert-Steps ((Test-Same $oldTree (Get-Tree $old)) -and (Test-Same $oldGit (Get-GitState $old)) -and
        (Test-Same $currentTree (Get-Tree $case.Current))) 'an old PoeAcceptanceRepo and the current repository keep their contents, index, HEAD and config'

    $blockFiles.cleanup = Get-BlockFile 'cleanup' 9 'Remove-Item'

    # A taken name: step 3 stops before Git and leaves the existing repository alone.
    $case = New-Case 'name taken'
    $taken = Join-Path $case.Profile 'PoeAcceptanceRepo-0123abcd'
    New-StagedRepository $taken
    $takenTree = Get-Tree $taken
    $takenGit = Get-GitState $taken
    $profileTree = Get-ProfileTree $case
    $currentTree = Get-Tree $case.Current
    $prelude = Join-Path $case.Root 'prelude.ps1'
    [IO.File]::WriteAllText($prelude, "function New-Guid { [guid]'00000000-0000-4000-8000-00000123abcd' }")
    $runs = Invoke-Steps $case $prelude, $blockFiles.create, $blockFiles.cleanup
    Assert-Steps ($null -eq $runs[1].Repo -and !$runs[1].Head -and !$runs[1].Before -and
        ($runs[1].Failures -join ' ') -match 'already exists') 'a taken folder name stops step 3 with no path, revision or fingerprint'
    Assert-Steps ((Test-Same $takenTree (Get-Tree $taken)) -and (Test-Same $takenGit (Get-GitState $taken)) -and
        (Test-Same $profileTree (Get-ProfileTree $case)) -and (Test-Same $currentTree (Get-Tree $case.Current))) 'the taken repository keeps its contents, index, HEAD and config, and nothing else changed'
    Assert-Steps ($runs[2].Output -join ' ' -match 'Not removed') 'step 9 removes nothing after step 3 stopped'

    # A Git failure inside a profile that is itself a repository: nothing may fall through to the profile.
    $case = New-Case 'git fails'
    New-StagedRepository $case.Profile
    $profileTree = Get-ProfileTree $case
    $profileGit = Get-GitState $case.Profile
    $currentTree = Get-Tree $case.Current
    $prelude = Join-Path $case.Root 'prelude.ps1'
    [IO.File]::WriteAllText($prelude, @'
$fixtureGit = (Get-Command -Name git -CommandType Application -TotalCount 1).Source
function git {
    if ($args -contains 'init') { $global:LASTEXITCODE = 128; return }
    & $fixtureGit @args
}
'@)
    $runs = Invoke-Steps $case $prelude, $blockFiles.create, $blockFiles.cleanup
    $new = @(Get-NewFolders $case @('.git'))
    Assert-Steps ($null -eq $runs[1].Repo -and !$runs[1].Head -and ($runs[1].Failures -join ' ') -match 'exit code 128' -and
        $new.Count -eq 1 -and $new[0] -cmatch $pattern -and !@(Get-ChildItem -LiteralPath (Join-Path $case.Profile $new[0]) -Force).Count) 'a failed git init stops step 3 and leaves only an empty new folder'
    Assert-Steps ((Test-Same $profileTree (Get-ProfileTree $case @($new[0]))) -and (Test-Same $profileGit (Get-GitState $case.Profile)) -and
        (Test-Same $currentTree (Get-Tree $case.Current))) 'no commit, config or file reached the surrounding profile repository or the current one'
    Assert-Steps ($runs[2].Output -join ' ' -match 'Not removed') 'step 9 removes nothing after a failed init'

    # Late failures: Git's last call stops or returns no revision, or a file cannot be hashed. Step 3 must not report
    # success, and step 9 must find nothing to remove.
    $fixtureGit = @'
$fixtureGit = (Get-Command -Name git -CommandType Application -TotalCount 1).Source
function git { if ($args -contains 'rev-parse') { $global:LASTEXITCODE = REVPARSE; return }; & $fixtureGit @args }
'@
    $late = [ordered]@{
        'git rev-parse stops with exit code 88' = @{ Prelude = $fixtureGit.Replace('REVPARSE', '88'); Message = 'exit code 88' }
        'git rev-parse returns no revision' = @{ Prelude = $fixtureGit.Replace('REVPARSE', '0'); Message = 'did not return one revision' }
        'a file cannot be hashed' = @{
            Prelude = 'function Get-FileHash { [CmdletBinding()] param([Parameter(ValueFromPipeline)] $InputObject) process { Write-Error ''Fixture hash failure'' } }'
            Message = 'Fixture hash failure'
        }
    }
    foreach ($label in $late.Keys) {
        $case = New-Case "late $($late[$label].Message)"
        $currentTree = Get-Tree $case.Current
        $prelude = Join-Path $case.Root 'prelude.ps1'
        [IO.File]::WriteAllText($prelude, $late[$label].Prelude)
        $runs = Invoke-Steps $case $prelude, $blockFiles.create, $blockFiles.cleanup
        Assert-Steps ($null -eq $runs[1].Repo -and !$runs[1].Head -and !$runs[1].Before -and !($runs[1].Output -match 'Created') -and
            ($runs[1].Failures -join ' ').Contains($late[$label].Message) -and $runs[2].Output -join ' ' -match 'Not removed' -and
            (Test-Same $currentTree (Get-Tree $case.Current))) "when $label, step 3 reports no path, revision or fingerprint and step 9 removes nothing"
    }

    # A failure after an earlier success in the same window must not leave the earlier path, revision or fingerprint behind.
    $case = New-Case 'late failure after success'
    $prelude = Join-Path $case.Root 'prelude.ps1'
    [IO.File]::WriteAllText($prelude, $late['git rev-parse stops with exit code 88'].Prelude)
    $runs = Invoke-Steps $case $blockFiles.create, $prelude, $blockFiles.create, $blockFiles.cleanup
    Assert-Steps ($runs[0].Repo -and $null -eq $runs[2].Repo -and !$runs[2].Head -and !$runs[2].Before -and
        $runs[3].Output -join ' ' -match 'Not removed' -and [IO.Directory]::Exists($runs[0].Repo)) 'a failed second run clears the first run''s path, revision and fingerprint, and step 9 removes nothing'

    # A file that cannot be hashed in step 9 stops the comparison with one error instead of listing differences.
    $case = New-Case 'step 9 hash failure'
    $prelude = Join-Path $case.Root 'prelude.ps1'
    [IO.File]::WriteAllText($prelude, $late['a file cannot be hashed'].Prelude)
    $runs = Invoke-Steps $case $blockFiles.create, $prelude, $blockFiles.compare
    Assert-Steps ($runs[0].Repo -and !$runs[2].Output.Count -and $runs[2].Failures.Count -eq 1 -and
        $runs[2].Failures[0].Contains('Fixture hash failure')) 'a file that cannot be hashed stops the step 9 comparison with one error and no list of differences'

    # Git settings inherited from the window that point at another repository: step 3 refuses before creating anything,
    # leaves the setting as it was, and the other repository keeps its files, index, HEAD and config.
    foreach ($name in 'GIT_DIR', 'GIT_WORK_TREE', 'GIT_COMMON_DIR', 'GIT_INDEX_FILE', 'GIT_OBJECT_DIRECTORY', 'GIT_CONFIG_COUNT') {
        $case = New-Case "inherited $name"
        $sentinel = Join-Path $case.Root 'sentinel'
        New-StagedRepository $sentinel
        Invoke-FixtureGit $sentinel config user.name Sentinel
        $value = @{
            GIT_DIR = Join-Path $sentinel '.git'; GIT_WORK_TREE = $sentinel; GIT_COMMON_DIR = Join-Path $sentinel '.git'
            GIT_INDEX_FILE = Join-Path (Join-Path $sentinel '.git') 'index'; GIT_OBJECT_DIRECTORY = Join-Path (Join-Path $sentinel '.git') 'objects'
            GIT_CONFIG_COUNT = '1'
        }[$name]
        $set = "`$env:$name = '$($value.Replace("'", "''"))'"
        if ($name -eq 'GIT_CONFIG_COUNT') { $set += "`n`$env:GIT_CONFIG_KEY_0 = 'core.worktree'`n`$env:GIT_CONFIG_VALUE_0 = '$($sentinel.Replace("'", "''"))'" }
        $prelude = Join-Path $case.Root 'prelude.ps1'
        [IO.File]::WriteAllText($prelude, $set)
        $show = Join-Path $case.Root 'show.ps1'
        [IO.File]::WriteAllText($show, "`$env:$name")
        $sentinelTree = Get-Tree $sentinel
        $sentinelGit = Get-GitState $sentinel
        $currentTree = Get-Tree $case.Current
        $profileTree = Get-ProfileTree $case
        $runs = Invoke-Steps $case $prelude, $blockFiles.create, $show, $blockFiles.cleanup
        Assert-Steps ($null -eq $runs[1].Repo -and !$runs[1].Head -and !$runs[1].Before -and !($runs[1].Output -match 'Created') -and
            ($runs[1].Failures -join ' ').Contains($name) -and !@(Get-NewFolders $case @()).Count -and
            (Test-Same $profileTree (Get-ProfileTree $case))) "an inherited $name stops step 3 before it creates anything"
        Assert-Steps ((Test-Same $sentinelTree (Get-Tree $sentinel)) -and (Test-Same $sentinelGit (Get-GitState $sentinel)) -and
            (Test-Same $currentTree (Get-Tree $case.Current)) -and $runs[2].Output -ceq $value -and
            $runs[3].Output -join ' ' -match 'Not removed') "with $name inherited, the repository it names keeps its files, index, HEAD and config, the setting stays, and step 9 removes nothing"
    }

    # A second run in the same window makes a second folder and leaves the first alone. Step 9 removes only the second.
    $case = New-Case 'second run'
    $currentTree = Get-Tree $case.Current
    $runs = Invoke-Steps $case $blockFiles.create, $blockFiles.create, $blockFiles.compare, $blockFiles.cleanup
    $first = $runs[0].Repo
    $second = $runs[1].Repo
    Assert-Steps ($first -and $second -and $first -cne $second -and (Split-Path -Leaf $second) -cmatch $pattern -and
        !$runs[2].Output.Count -and !$runs[3].Failures.Count -and ![IO.Directory]::Exists($second) -and [IO.Directory]::Exists($first) -and
        @(Get-NewFolders $case @()).Count -eq 1) 'a second run makes a new folder, and step 9 removes only that one'
    $firstName = (Split-Path -Leaf $first) + [IO.Path]::DirectorySeparatorChar
    $firstAfterOne = @($runs[0].Tree | Where-Object { $_.StartsWith($firstName) })
    Assert-Steps ($firstAfterOne.Count -gt 0 -and (Test-Same $firstAfterOne @($runs[3].Tree | Where-Object { $_.StartsWith($firstName) })) -and
        (Invoke-FixtureGit $first rev-parse HEAD) -ceq $runs[0].Head -and @(Invoke-FixtureGit $first diff --cached --numstat)[0] -ceq "2`t2`tlimit.cs" -and
        (Test-Same $currentTree (Get-Tree $case.Current))) 'the first folder keeps every file, its commit and its staged change'

    # Step 9 refuses any $repo that step 3 could not have made.
    $case = New-Case 'cleanup guard'
    $elsewhere = Join-Path $case.Root 'PoeAcceptanceRepo-0123abcd'
    $old = Join-Path $case.Profile 'PoeAcceptanceRepo'
    $upper = Join-Path $case.Profile 'PoeAcceptanceRepo-0123ABCD'
    $nested = Join-Path (Join-Path $case.Profile 'PoeAcceptanceRepo-fedcba98') 'PoeAcceptanceRepo-89abcdef'
    foreach ($folder in $elsewhere, $old, $upper, $nested) { New-StagedRepository $folder }
    $profileTree = Get-ProfileTree $case
    $elsewhereTree = Get-Tree $elsewhere
    $targets = @($elsewhere, $old, $upper, $nested, $case.Profile, '')
    $blocks = for ($index = 0; $index -lt $targets.Count; $index++) {
        $set = Join-Path $case.Root "set $index.ps1"
        [IO.File]::WriteAllText($set, "`$repo = '$($targets[$index].Replace("'", "''"))'")
        $set
        $blockFiles.cleanup
    }
    $runs = Invoke-Steps $case $blocks
    $refusals = @(for ($index = 1; $index -lt $runs.Count; $index += 2) { $runs[$index].Output -join ' ' -match 'Not removed' })
    Assert-Steps ($refusals.Count -eq 6 -and !@($refusals | Where-Object { !$_ }).Count -and (Test-Same $profileTree (Get-ProfileTree $case)) -and
        (Test-Same $elsewhereTree (Get-Tree $elsewhere))) 'step 9 refuses a folder outside the profile, the old name, other cases, nested folders, the profile and an empty value'
} finally {
    Remove-Item -LiteralPath $work -Recurse -Force
}
