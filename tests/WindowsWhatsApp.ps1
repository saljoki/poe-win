#Requires -RunAsAdministrator
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Payload,[Parameter(Mandatory)][string]$StubPayload)
$ErrorActionPreference='Stop'
$repo=Split-Path $PSScriptRoot
$root=Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'PoeWin'
if ((Get-LocalUser -Name PoeWinChat -ErrorAction SilentlyContinue) -or
    (Get-ScheduledTask -TaskName PoeWin-WhatsApp -ErrorAction SilentlyContinue)) { throw 'Use a disposable machine with no existing chat account or task.' }
& "$repo\install\Install.ps1" -Payload $Payload -OnDemand
$user=$null
try {
    $password=ConvertTo-SecureString (([guid]::NewGuid().ToString('N'))+'aA1!') -AsPlainText -Force
    $user=New-LocalUser -Name PoeWinChat -Password $password
    $stub=Join-Path $root offline-chat-stubs
    [IO.Directory]::CreateDirectory($stub)|Out-Null
    Get-ChildItem -LiteralPath $StubPayload -File|Copy-Item -Destination $stub
    $fixture=Join-Path $stub PoeWin.Tests.exe
    & "$repo\install\Enable-WhatsApp.ps1" -Chat ([PSCredential]::new("$env:COMPUTERNAME\PoeWinChat",$password)) -NodeExe $fixture -ClaudeExe $fixture -AgentKey (ConvertTo-SecureString 'offline-canary' -AsPlainText -Force)
    if ((Get-ScheduledTask -TaskName PoeWin-WhatsApp).Settings.RestartCount -gt 0) {
        throw 'Task Scheduler must not multiply the chat supervisor restart budget.'
    }
    $clock=[Diagnostics.Stopwatch]::StartNew()
    do {
        $stream=[IO.File]::Open("$root\whatsapp\status.json",'Open','Read','ReadWrite')
        try {
            $reader=[IO.StreamReader]::new($stream)
            try {$observed=$reader.ReadToEnd()} finally {$reader.Dispose()}
        } finally {$stream.Dispose()}
        if ($observed -ceq 'offline second chat is running') {break}
        if ($clock.Elapsed.TotalMinutes -gt 2) {
            $info=Get-ScheduledTaskInfo -TaskName PoeWin-WhatsApp
            $task=(Get-ScheduledTask -TaskName PoeWin-WhatsApp -TaskPath '\').State
            throw ('Chat did not restart after a clean exit. Task {0}, result 0x{1:X8}, last start {2}.' -f $task,$info.LastTaskResult,$info.LastRunTime)
        }
        Start-Sleep -Milliseconds 300
    } while ($true)
    Write-Output 'PASS chat account console, protected state, status write and a supervised replacement after clean exit'
} finally {
    Stop-ScheduledTask PoeWin-WhatsApp -ErrorAction SilentlyContinue
    $stopping=[Diagnostics.Stopwatch]::StartNew()
    while ((Get-ScheduledTask -TaskName PoeWin-WhatsApp -ErrorAction SilentlyContinue).State -eq 'Running') {
        if ($stopping.Elapsed.TotalSeconds -gt 30) {throw 'Chat task did not stop before uninstall.'}
        Start-Sleep -Milliseconds 200
    }
    & "$repo\install\Uninstall.ps1"
    if ($user) { Remove-LocalUser -SID $user.SID }
}
