#Requires -RunAsAdministrator
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Bundle)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $PSVersionTable.PSEdition -ne 'Desktop') {
    throw 'Use Windows PowerShell on a clean disposable GitHub-hosted Windows runner.'
}
$root = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'PoeWin'
if ((Test-Path -LiteralPath $root) -or (Get-LocalUser -Name PoeWinWorker -ErrorAction SilentlyContinue)) {
    throw 'Expected an empty machine.'
}
$installer = Join-Path $Bundle 'install\Install.ps1'
$payload = Join-Path $Bundle 'payload'
$expected = (Get-Content -LiteralPath (Join-Path $Bundle 'release.json') -Raw | ConvertFrom-Json).payloadSha256
$versionFile = Join-Path $root 'state\version'
function Assert-WrongHashRefused {
    try { & $installer -Payload $payload -ExpectedSha256 ('0' * 64) -OnDemand }
    catch {
        if ($_.Exception.Message -ceq 'Installed PoeWin.exe does not match the expected SHA-256.') { return }
        throw
    }
    throw 'The installer accepted a wrong digest.'
}
Assert-WrongHashRefused
if (Test-Path -LiteralPath $root) { throw 'A rejected payload created installation state.' }
Write-Host 'PASS mismatched digest refused before installation'
& $installer -Payload $payload -ExpectedSha256 $expected -OnDemand
try {
    $version = [IO.File]::ReadAllText($versionFile)
    $image = Join-Path (Join-Path $root $version) 'PoeWin.exe'
    if ((Get-FileHash -LiteralPath $image).Hash -ine $expected) { throw 'Installed image mismatch.' }
    Assert-WrongHashRefused
    # Simulate a bad copy after preflight. Scope the command override to this invocation.
    & {
        function Get-FileHash {
            param([string]$LiteralPath, [string]$Algorithm = 'SHA256')
            if ($LiteralPath.EndsWith('.pending')) { [IO.File]::AppendAllText($LiteralPath, 'fixture change') }
            Microsoft.PowerShell.Utility\Get-FileHash -LiteralPath $LiteralPath -Algorithm $Algorithm
        }
        try { & $installer -Payload $payload -ExpectedSha256 $expected -OnDemand }
        catch {
            if ($_.Exception.Message -ceq 'Installed PoeWin.exe does not match the expected SHA-256.') { return }
            throw
        }
        throw 'The installer skipped the protected copy hash check.'
    }
    if ([IO.File]::ReadAllText($versionFile) -cne $version -or (Get-FileHash -LiteralPath $image).Hash -ine $expected -or
        @(Get-ChildItem -LiteralPath $root -Filter '*.pending' -Force).Count) {
        throw 'Failed reinstall changed installed bytes, switched versions or left a staging file.'
    }
    Write-Host 'PASS copy mismatch preserves existing installation'
    # Report a bad digest only for the destination after the move. Keep the actual
    # executable intact so a failed assertion cannot leave a corrupt program behind.
    & {
        $imageCheck = @{ Destination = $null }
        function Move-Item {
            param([string]$LiteralPath, [string]$Destination, [switch]$Force)
            Microsoft.PowerShell.Management\Move-Item @PSBoundParameters
            if ($LiteralPath.EndsWith('.pending')) { $imageCheck.Destination = $Destination }
        }
        function Get-FileHash {
            param([string]$LiteralPath, [string]$Algorithm = 'SHA256')
            if ($LiteralPath -eq $imageCheck.Destination) { return @{ Hash = '0' * 64 } }
            Microsoft.PowerShell.Utility\Get-FileHash -LiteralPath $LiteralPath -Algorithm $Algorithm
        }
        try { & $installer -Payload $payload -ExpectedSha256 $expected -OnDemand }
        catch {
            if ($imageCheck.Destination -eq $image -and $_.Exception.Message -ceq 'Installed PoeWin.exe does not match the expected SHA-256.') { return }
            throw
        }
        throw 'The installer skipped the final image hash check.'
    }
    Write-Host 'PASS final image digest mismatch refused after the move'
    & $installer -Payload $payload -ExpectedSha256 $expected.ToLowerInvariant() -OnDemand
    if ([IO.File]::ReadAllText($versionFile) -cne $version -or (Get-FileHash -LiteralPath $image).Hash -ine $expected) {
        throw 'Reinstallation changed the verified version.'
    }
    Write-Host 'PASS verified installation, refused wrong update and repeated on-demand install'
} finally {
    & (Join-Path $Bundle 'install\Uninstall.ps1')
}
