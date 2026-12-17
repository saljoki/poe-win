#Requires -Version 7.4
# Child of the trusted desktop host. Receive the selection on stdin, never as shell text.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
[Console]::InputEncoding = [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false, $true)
try {
    . "$PSScriptRoot/ReviewSource.ps1"
    . "$PSScriptRoot/ReviewBrief.ps1"
    # Read literal strings, including a focus that happens to be an ISO timestamp.
    $document = [Text.Json.JsonDocument]::Parse([Console]::ReadLine())
    $data = $document.RootElement
    $focus = $data.GetProperty('focus').GetString()
    if ($data.GetProperty('followUp').GetBoolean()) {
        if (Get-PoeReviewRefusal -Focus $focus) { exit 1 }
        [Console]::WriteLine('accepted')
        exit 0
    }
    $source = Get-PoeReviewSource -Repository $data.GetProperty('repository').GetString() -Scope $data.GetProperty('scope').GetString()
    $brief = New-PoeReviewBrief -Source $source -Focus $focus
    if ($brief.Blocked) { exit 1 }
    [Console]::WriteLine((ConvertTo-Json -Compress -InputObject @{ fingerprint = $source.Sha256; context = $brief.Text }))
} catch { exit 1 }
