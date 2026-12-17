#Requires -Version 7.4
# Child of the trusted desktop host. Receive the selection on stdin, never as shell text.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
[Console]::InputEncoding = [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false, $true)
try {
    . "$PSScriptRoot/ReviewSource.ps1"
    . "$PSScriptRoot/ReviewBrief.ps1"
    $inputData = ConvertFrom-Json -InputObject ([Console]::ReadLine()) -AsHashtable
    $source = Get-PoeReviewSource -Repository $inputData.repository -Scope $inputData.scope
    $brief = New-PoeReviewBrief -Source $source -Focus $inputData.focus
    if ($brief.Blocked) { exit 1 }
    [Console]::WriteLine((ConvertTo-Json -Compress -InputObject @{ fingerprint = $source.Sha256; context = $brief.Text }))
} catch { exit 1 }
