# This script is installed beside PoeWin.exe and runs only as the scheduled supervisor.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Security
$state = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'PoeWin\state'
$protected = [IO.File]::ReadAllBytes((Join-Path $state 'worker.dpapi'))
$bytes = [Security.Cryptography.ProtectedData]::Unprotect($protected, $null, 'LocalMachine')
try {
    # Send the dedicated local account password over an anonymous stdin pipe.
    # Its generated alphabet is ASCII. It never appears on the command line.
    [Text.Encoding]::UTF8.GetString($bytes) | & (Join-Path $PSScriptRoot 'PoeWin.exe') supervise
    exit $LASTEXITCODE
} finally {
    [Array]::Clear($bytes, 0, $bytes.Length)
}
