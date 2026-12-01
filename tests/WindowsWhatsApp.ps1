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
    $clock=[Diagnostics.Stopwatch]::StartNew()
    do {
        $stream=[IO.File]::Open("$root\whatsapp\status.json",'Open','Read','ReadWrite')
        try {
            $reader=New-Object IO.StreamReader($stream)
            try { $ok=$reader.ReadToEnd() -eq 'offline console and status ACL verified' } finally { $reader.Dispose() }
        } finally { $stream.Dispose() }
        if ($ok) { break }
        if ($clock.Elapsed.TotalSeconds -gt 60) { $taskInfo=Get-ScheduledTaskInfo -TaskName PoeWin-WhatsApp
            $task=(Get-ScheduledTask -TaskName PoeWin-WhatsApp).State
            throw ("Offline chat probe failed. Task {0}, exit 0x{1:X8}, last start {2}." -f $task,$taskInfo.LastTaskResult,$taskInfo.LastRunTime) }
        Start-Sleep -Milliseconds 300
    } while ($true)
    Write-Output 'PASS chat account console, protected state and shared status write'
} finally {
    Stop-ScheduledTask PoeWin-WhatsApp -ErrorAction SilentlyContinue
    & "$repo\install\Uninstall.ps1"
    if ($user) { Remove-LocalUser -SID $user.SID }
}
