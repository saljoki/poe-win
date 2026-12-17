#Requires -Version 7.4
[CmdletBinding()]
param([string]$ReadStaged)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = (Resolve-Path "$PSScriptRoot/../..").Path
. "$root/src/Poe.Desktop/ReviewSource.ps1"
. "$root/src/Poe.Desktop/ReviewBrief.ps1"
if ($PSBoundParameters.ContainsKey('ReadStaged')) {
    $source = Get-PoeReviewSource -Repository $ReadStaged -Scope Staged
    $brief = New-PoeReviewBrief -Source $source -Focus 'Check the boundary at 16.'
    if ($brief.Blocked) { throw 'Fixture selection refused.' }
    [pscustomobject]@{ Sha256 = $source.Sha256; Context = $brief.Text } | ConvertTo-Json -Compress
    return
}

$repo = [IO.Directory]::CreateTempSubdirectory('poe staged review ')
function Invoke-FixtureGit {
    & git -C $repo.FullName -c core.autocrlf=false -c commit.gpgsign=false -c user.name=Fixture -c user.email=fixture@example.invalid @args
    if ($LASTEXITCODE) { throw 'Git fixture setup failed.' }
}
Push-Location $root
try {
    Invoke-FixtureGit init -q
    Invoke-FixtureGit config core.autocrlf false
    $path = Join-Path $repo.FullName limit.cs
    [IO.File]::WriteAllText($path, "return x < 16;`n")
    Invoke-FixtureGit add -- limit.cs
    Invoke-FixtureGit commit -qm Initial
    [IO.File]::WriteAllText($path, "return x <= 16;`n")
    Invoke-FixtureGit add -- limit.cs
    [IO.File]::AppendAllText($path, "// UNSTAGED`n")
    [IO.File]::WriteAllText((Join-Path $repo.FullName private.txt), 'UNTRACKED')
    $index = Join-Path $repo.FullName '.git/index'
    $before = (Get-FileHash -LiteralPath $index).Hash
    $file = (Get-FileHash -LiteralPath $path).Hash
    dotnet run --no-build -c Release --project tests/Poe.Collaboration.Integration.Tests -- --desktop-git $repo.FullName
    if ($LASTEXITCODE) { throw 'Git-to-Roundtable journey failed.' }
    if ((Get-FileHash -LiteralPath $index).Hash -cne $before -or (Get-FileHash -LiteralPath $path).Hash -cne $file) {
        throw 'Review changed the Git index or working file.'
    }
    'PASS desktop review leaves index and tracked file unchanged'
} finally {
    Pop-Location
    Remove-Item -LiteralPath $repo.FullName -Recurse -Force
}
