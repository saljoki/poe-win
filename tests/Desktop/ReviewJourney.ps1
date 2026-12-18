#Requires -Version 7.4
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/../../src/Poe.Desktop/ReviewSource.ps1"
. "$PSScriptRoot/../../src/Poe.Desktop/ReviewBrief.ps1"
. "$PSScriptRoot/../../src/Poe.Desktop/ReviewDiff.ps1"
. "$PSScriptRoot/../../src/Poe.Desktop/BackgroundReview.ps1"
$repo = [IO.Directory]::CreateTempSubdirectory('desktop project ')
try {
    function RunGit {
        & git -C $repo.FullName -c commit.gpgsign=false -c user.name=Fixture -c user.email=fixture@example.test @args
        if ($LASTEXITCODE) { throw "Git fixture failed." }
    }
    RunGit init -q
    $path = Join-Path $repo.FullName 'calc.js'
    [IO.File]::WriteAllText($path, "function sum(a,b) { return a + b; }`n")
    RunGit add -- calc.js
    RunGit commit -qm 'Baseline'
    [IO.File]::AppendAllText($path, "debugger;`n")
    RunGit add -- calc.js
    [IO.File]::AppendAllText($path, "const next = 42;`n")

    $staged = Get-PoeReviewSource -Repository $repo.FullName -Scope Staged
    foreach ($change in 'none','repository','scope') {
        $pending = Start-PoeReviewRead $repo.FullName Staged
        if (!$pending.Result.AsyncWaitHandle.WaitOne(15000)) { throw 'Git background read stalled.' }
        $current = if ($change -eq 'repository') { $repo.Parent.FullName } else { $repo.FullName }
        $scope = if ($change -eq 'scope') { 'WorkingTree' } else { 'Staged' }
        $result = Receive-PoeReviewRead $pending $current $scope
        if ($change -eq 'none') {
            if ($result.Sha256 -cne $staged.Sha256) { throw 'Background read changed the snapshot.' }
        } elseif ($null -ne $result) { throw 'Late read replaced the new selection.' }
        "PASS background read with selection change ($change)"
    }
    $review = New-PoeReviewBrief -Source $staged -Focus 'Check accidental debugging statements'
    if ($review.Blocked -or $review.Text.Contains('const next') -or
        !$review.Text.Contains('+debugger;') -or $review.Checks[1] -notlike 'calc.js:2 *debugger*') {
        throw 'The staged preview did not match the index.'
    }
    'PASS actual staged diff to cited check'
    $files = @(ConvertTo-PoeDiffFiles $staged.Patch)
    if ($files.Count -ne 1 -or $files[0].Path -cne 'calc.js' -or $files[0].Added -ne 1 -or
        $files[0].Removed -ne 0 -or $files[0].Rows[-1].New -cne '2' -or
        $files[0].Rows[-1].Text -cne '+debugger;') {
        throw 'The staged Git patch did not map to its file and line in the diff.'
    }
    'PASS actual staged diff to file navigation'
    $full = Get-PoeReviewSource -Repository $repo.FullName -Scope WorkingTree
    $review = New-PoeReviewBrief -Source $full
    if ($review.Blocked -or !$review.Text.Contains('+const next') -or $staged.Sha256 -eq $full.Sha256) {
        throw 'Changed worktree is indistinguishable from index.'
    }
    'PASS working tree sees staged and unstaged edits'
    [IO.File]::AppendAllText($path, 'ghp_' + ('z' * 22))
    $refused = New-PoeReviewBrief -Source (Get-PoeReviewSource -Repository $repo.FullName -Scope WorkingTree)
    if (!$refused.Blocked -or $refused.Text -or $refused.Checks.Count) { throw 'Stale preview after refusal.' }
    'PASS refusing a later selection clears the preview'

    RunGit -c core.autocrlf=false restore --source=HEAD --staged --worktree -- calc.js
    $large = Join-Path $repo.FullName 'large.txt'
    $raw = Join-Path $repo.FullName 'raw.txt'
    $lines = @(1..320 | ForEach-Object { "Fixture line $_ with enough text to exceed the review limit as a rewrite." })
    [IO.File]::WriteAllText($large, ($lines -join "`n") + "`n")
    [IO.File]::WriteAllText($raw, "context`nnew line`n")
    RunGit -c core.autocrlf=false add -- large.txt raw.txt
    RunGit commit -qm 'Line ending fixtures'
    $lines[100] = 'The only edited line'
    [IO.File]::WriteAllText($large, ($lines -join "`r`n") + "`r`n")

    $systemConfig = Join-Path $repo.FullName '.git/fixture-system'
    $globalConfig = Join-Path $repo.FullName '.git/fixture-global'
    $injectedConfig = Join-Path $repo.FullName '.git/fixture-injected'
    [IO.File]::WriteAllText($systemConfig, "[core]`n`tautocrlf = true`n[filter `"fixture`"]`n`tclean = echo invoked > filter-ran`n")
    [IO.File]::WriteAllText($globalConfig, "[diff]`n`tcontext = 0`n")
    [IO.File]::WriteAllText($injectedConfig, "[core]`n`tautocrlf = false`n")
    [IO.File]::WriteAllText((Join-Path $repo.FullName '.gitattributes'), "large.txt filter=fixture`n")
    function Read-WithLineEndingConfig {
        $overrides = @{
            GIT_CONFIG_SYSTEM = $systemConfig
            GIT_CONFIG_GLOBAL = $globalConfig
            GIT_CONFIG = $injectedConfig
            GIT_CONFIG_COUNT = '1'
            GIT_CONFIG_KEY_0 = 'core.autocrlf'
            GIT_CONFIG_VALUE_0 = 'false'
            GIT_CONFIG_PARAMETERS = "'core.autocrlf'='false'"
        }
        $saved = @{}
        try {
            foreach ($name in $overrides.Keys) {
                $saved[$name] = [Environment]::GetEnvironmentVariable($name)
                [Environment]::SetEnvironmentVariable($name, $overrides[$name])
            }
            Get-PoeReviewSource -Repository $repo.FullName -Scope WorkingTree
        } finally {
            foreach ($name in $saved.Keys) {
                if ($null -eq $saved[$name]) {
                    Remove-Item -LiteralPath "Env:$name"
                } else {
                    [Environment]::SetEnvironmentVariable($name, $saved[$name])
                }
            }
        }
    }

    $normalized = Read-WithLineEndingConfig
    $file = @(ConvertTo-PoeDiffFiles $normalized.Patch)[0]
    $review = New-PoeReviewBrief -Source $normalized
    if ($file.Added -ne 1 -or $file.Removed -ne 1 -or !$normalized.Patch.Contains(' Fixture line 100 ') -or
        $review.Blocked -or !$review.Text.Contains('+The only edited line') -or
        (Test-Path -LiteralPath (Join-Path $repo.FullName 'filter-ran'))) {
        throw 'System autocrlf must preserve a small review without importing unrelated settings.'
    }
    'PASS system autocrlf keeps a single edit within the 16 KiB brief limit'

    [IO.File]::WriteAllText($globalConfig, "[core]`n`tautocrlf = false`n")
    $rewrite = Read-WithLineEndingConfig
    $file = @(ConvertTo-PoeDiffFiles $rewrite.Patch)[0]
    if ($file.Added -ne $lines.Count -or $file.Removed -ne $lines.Count -or
        !(New-PoeReviewBrief -Source $rewrite).Blocked) {
        throw 'Global autocrlf must override system settings and expose the real line-ending rewrite.'
    }
    RunGit config --local core.autocrlf InPuT
    if ((Read-WithLineEndingConfig).Sha256 -cne $normalized.Sha256) {
        throw 'The local autocrlf value must override global and system settings.'
    }
    RunGit config --local --unset core.autocrlf
    foreach ($key in 'autocrlf', 'autocrlf = yes', 'autocrlf = 1', 'autocrlf = on') {
        [IO.File]::WriteAllText($globalConfig, "[core]`n`t$key`n")
        if ((Read-WithLineEndingConfig).Sha256 -cne $normalized.Sha256) {
            throw "Git boolean spelling must preserve the one-line edit for $key."
        }
    }
    foreach ($value in 'unsupported', '"true\n-c diff.context=0"') {
        [IO.File]::WriteAllText($globalConfig, "[core]`n`tautocrlf = $value`n")
        if ((Read-WithLineEndingConfig).Sha256 -cne $rewrite.Sha256) {
            throw 'A config value outside true, false, or input must not be forwarded to the diff.'
        }
    }
    'PASS autocrlf configuration precedence and value validation'

    RunGit -c core.autocrlf=false restore -- large.txt
    RunGit config --local core.autocrlf false
    [IO.File]::WriteAllText($raw, "context`nnew line`r`n\ No newline at end of file`r")
    $source = Read-WithLineEndingConfig
    $file = @(ConvertTo-PoeDiffFiles $source.Patch)[0]
    if ($file.Path -cne 'raw.txt' -or $file.Added -ne 2 -or $file.Removed -ne 1 -or
        $file.Rows[-3].Text -cne "+new line`r" -or $file.Rows[-3].New -cne '2' -or
        $file.Rows[-2].Text -cne "+\ No newline at end of file`r" -or $file.Rows[-2].Kind -cne 'Added' -or
        $file.Rows[-1].Text -cne '\ No newline at end of file' -or $file.Rows[-1].Kind -cne 'Metadata' -or
        $file.Rows[-1].Old -cne '' -or $file.Rows[-1].New -cne '') {
        throw 'The real Git patch did not preserve trailing carriage returns and separate no-newline metadata.'
    }
    'PASS real Git patch to carriage returns and separate no-newline metadata'
} finally { Remove-Item -LiteralPath $repo.FullName -Force -Recurse }
