#Requires -Version 7.4
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/../../src/Poe.Desktop/ReviewSource.ps1"
. "$PSScriptRoot/../../src/Poe.Desktop/ReviewBrief.ps1"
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
    $review = New-PoeReviewBrief -Source $staged -Focus 'Check accidental debugging statements'
    if ($review.Blocked -or $review.Text.Contains('const next') -or
        !$review.Text.Contains('+debugger;') -or $review.Checks[1] -notlike 'calc.js:2 *debugger*') {
        throw 'The staged preview did not match the index.'
    }
    'PASS actual staged diff to cited check'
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
} finally { Remove-Item -LiteralPath $repo.FullName -Force -Recurse }
