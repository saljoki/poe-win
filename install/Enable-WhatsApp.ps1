#Requires -RunAsAdministrator
[CmdletBinding(DefaultParameterSetName='Enable')]
param(
    [Parameter(Mandatory,ParameterSetName='Enable')][PSCredential]$Chat,
    [Parameter(Mandatory,ParameterSetName='Enable')][Security.SecureString]$AgentKey,
    [Parameter(Mandatory,ParameterSetName='Enable')][string]$ClaudeExe,
    [Parameter(Mandatory,ParameterSetName='Enable')][string]$NodeExe,
    [Parameter(Mandatory,ParameterSetName='Disable')][switch]$Disable
)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot TaskOwnership.ps1)
. (Join-Path $PSScriptRoot BatchLogon.ps1)
. (Join-Path $PSScriptRoot OperatorCommon.ps1)
. (Join-Path $PSScriptRoot RoleIdentity.ps1)
$root=Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'PoeWin'
$state=Join-Path $root state
$dir=Join-Path $root whatsapp
$guard=[IO.File]::Open("$state\supervisor.lock",'OpenOrCreate','ReadWrite','None')
try {
    $tag=[IO.File]::ReadAllText("$state\task-owner")
    Assert-PoeTask 'PoeWin-WhatsApp' $tag
    if ($Disable) {
        if (Get-ScheduledTask -TaskName PoeWin-WhatsApp -TaskPath '\' -ErrorAction SilentlyContinue) {
            Unregister-ScheduledTask -TaskName PoeWin-WhatsApp -TaskPath '\' -Confirm:$false
        }
        if ([IO.File]::Exists("$dir\key.dpapi")) { [IO.File]::Delete("$dir\key.dpapi") }
        [IO.File]::Delete("$state\chat.sid")
        return
    }
    $sid=([Security.Principal.NTAccount]$Chat.UserName).Translate([Security.Principal.SecurityIdentifier])
    $user=Get-LocalUser -SID $sid
    if ($user.Name -ine 'PoeWinChat' -or -not $user.Enabled -or
        $sid.Value -in @((Get-LocalGroupMember -SID 'S-1-5-32-544').SID.Value)) { throw 'Use the dedicated, ordinary local PoeWinChat account.' }
    Assert-PoeRoles -Root $root -ChatId $sid.Value
    if ([IO.File]::Exists("$state\chat.sid") -and [IO.File]::ReadAllText("$state\chat.sid") -ne $sid.Value) { throw 'Disable the old chat account before replacing it.' }
    foreach ($exe in @($ClaudeExe,$NodeExe)) {
        if ($exe -notmatch '\A[A-Za-z]:\\(?:[A-Za-z0-9_. ()-]+\\)*[A-Za-z0-9_. ()-]+\.exe\z' -or
            [IO.Path]::GetFullPath($exe) -cne $exe -or -not [IO.File]::Exists($exe)) { throw 'Expected an absolute trusted executable path.' }
    }
    Enable-PoeBatchLogon $state $sid $Chat
    Set-OperatorDirectory $dir $sid
    $payload=Join-Path $root ([IO.File]::ReadAllText("$state\version"))
    Copy-Item -LiteralPath "$payload\PoeWin.exe" -Destination "$dir\PoeWin.exe" -Force
    foreach ($module in @('whatsapp-channel.mjs','whatsapp-lease.mjs','whatsapp-protocol.mjs')) {
        Copy-Item -LiteralPath "$PSScriptRoot\..\channels\$module" -Destination "$dir\$module" -Force
    }
    $enc=[Text.UTF8Encoding]::new($false)
    $mcp=@{mcpServers=@{whatsapp=@{command=$NodeExe;args=@("$dir\whatsapp-channel.mjs")}}}
    [IO.File]::WriteAllText("$dir\mcp.json",($mcp|ConvertTo-Json -Depth 6),$enc)
    foreach ($name in @('status.json','restart.status')) {
        $path=Join-Path $dir $name
        [IO.File]::Delete($path)
        if ($name -ceq 'status.json') { [IO.File]::WriteAllText($path,'{}',$enc) }
        else { [IO.File]::WriteAllBytes($path,[byte[]]@(0)) }
        $acl=Get-Acl -LiteralPath $path
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'Write','Allow'))
        Set-Acl -LiteralPath $path -AclObject $acl
    }
    Add-Type -AssemblyName System.Security
    $ptr=[Runtime.InteropServices.Marshal]::SecureStringToBSTR($AgentKey)
    try {
        $key=[Runtime.InteropServices.Marshal]::PtrToStringBSTR($ptr)
        if ($key -ceq 'replace-me' -or $key -cnotmatch '\A[A-Za-z0-9._~+/=-]{8,512}\z') { throw 'Invalid WhatsApp agent key.' }
        $bytes=$enc.GetBytes($key)
        try { [IO.File]::WriteAllBytes("$dir\key.dpapi",[Security.Cryptography.ProtectedData]::Protect($bytes,$null,'LocalMachine')) }
        finally { [Array]::Clear($bytes,0,$bytes.Length) }
    } finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($ptr); $key=$null }
    [IO.File]::WriteAllText("$state\chat.sid",$sid.Value)
    # The coordinator never uses this account. Run an interactive CLI in a private
    # console in the scheduled logon session; it has no repository tools.
    [IO.File]::WriteAllText("$dir\claude.path",$ClaudeExe,$enc)
    $action=New-ScheduledTaskAction -Execute "$dir\PoeWin.exe" -Argument whatsapp-chat -WorkingDirectory $dir
    $settings=New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -ExecutionTimeLimit ([TimeSpan]::Zero)
    Register-ScheduledTask -TaskName PoeWin-WhatsApp -Action $action -User $Chat.UserName -Password $Chat.GetNetworkCredential().Password -RunLevel Limited -Trigger (New-ScheduledTaskTrigger -AtStartup) -Settings $settings -Description $tag -Force | Out-Null
    Start-ScheduledTask -TaskName PoeWin-WhatsApp
} finally {
    try { Remove-PoeBatchGrants $state -UnusedOnly } finally { $guard.Dispose() }
}
