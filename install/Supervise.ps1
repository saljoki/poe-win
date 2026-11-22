# This script is installed beside PoeWin.exe and runs only as the scheduled supervisor.
param([switch]$Overnight)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Security
$state = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'PoeWin\state'
$protected = [IO.File]::ReadAllBytes((Join-Path $state 'worker.dpapi'))
$bytes = [Security.Cryptography.ProtectedData]::Unprotect($protected, $null, 'LocalMachine')
try {
    # Send the dedicated local account password over an anonymous stdin pipe.
    # Its generated alphabet is ASCII. It never appears on the command line.
    if ($Overnight) {
        $token = [Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes("$state\publisher.dpapi"),$null,'LocalMachine')
        try {
            @([Text.Encoding]::UTF8.GetString($bytes),[Text.Encoding]::UTF8.GetString($token)) | & (Join-Path $PSScriptRoot 'PoeWin.exe') overnight
            exit $LASTEXITCODE
        } finally { [Array]::Clear($token,0,$token.Length) }
    }
    [Text.Encoding]::UTF8.GetString($bytes) | & (Join-Path $PSScriptRoot 'PoeWin.exe') supervise
    exit $LASTEXITCODE
} finally {
    [Array]::Clear($bytes, 0, $bytes.Length)
}
