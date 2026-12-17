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
} finally { Remove-Item -LiteralPath $repo.FullName -Force -Recurse }
