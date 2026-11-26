#Requires -RunAsAdministrator
# Stores the Telegram bot token and chat for Poe alerts (machine DPAPI, SYSTEM/Administrators only)
# and sends a test message. Rerun to rotate the token; pass -Disable to remove alerts.
[CmdletBinding()]
param([Security.SecureString]$BotToken,[string]$ChatId,[switch]$Disable)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'PoeWin'
$state = Join-Path $root 'state'
if (-not [IO.File]::Exists((Join-Path $state 'installation.id'))) { throw 'Install Poe first.' }
$file = Join-Path $state 'telegram.dpapi'
if ($Disable) { [IO.File]::Delete($file); Write-Output 'Telegram alerts disabled.'; return }
if (-not $BotToken -or -not $ChatId) { throw 'Supply -BotToken and -ChatId, or -Disable.' }
if (-not [regex]::IsMatch($ChatId, '\A(?:-?[0-9]{1,20}|@[A-Za-z][A-Za-z0-9_]{4,31})\z')) { throw 'ChatId must be a numeric chat id or @channel name.' }
Add-Type -AssemblyName System.Security
$ptr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($BotToken)
try {
    $token = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($ptr)
    if (-not [regex]::IsMatch($token, '\A[0-9]{5,16}:[A-Za-z0-9_-]{30,64}\z')) { throw 'That does not look like a Telegram bot token.' }
    $bytes = [Text.Encoding]::UTF8.GetBytes((@{ Token = $token; Chat = $ChatId } | ConvertTo-Json -Compress))
    $token = $null
    try { [IO.File]::WriteAllBytes($file, [Security.Cryptography.ProtectedData]::Protect($bytes, $null, 'LocalMachine')) }
    finally { [Array]::Clear($bytes, 0, $bytes.Length) }
} finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($ptr); $token = $null }
$exe = Join-Path (Join-Path $root ([IO.File]::ReadAllText((Join-Path $state 'version')))) 'PoeWin.exe'
$ErrorActionPreference = 'Continue'
& $exe notify-test 2>$null
if ($LASTEXITCODE) { throw 'Saved, but the test message failed. Check the token, the chat id, and that the bot can post to that chat.' }
Write-Output 'Telegram alerts enabled; a test message was sent.'
