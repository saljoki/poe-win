#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Account,
    [Parameter(Mandatory)][string]$Address,
    [Parameter(Mandatory)][string]$PublicKeyFile,
    [ValidateRange(1024,65535)][int]$Port=2222
)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot TaskOwnership.ps1)
. (Join-Path $PSScriptRoot OperatorCommon.ps1)
Assert-TailnetEndpoint $Address $Port
$root=Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'PoeWin'
$guard=[IO.File]::Open("$root\state\supervisor.lock",'OpenOrCreate','ReadWrite','None')
try {
$sid=Get-OperatorSid $Account $root
Set-OperatorIdentity $root $sid
$user=(Get-LocalUser -SID $sid).Name.ToLowerInvariant()
if ($user -notmatch '^[a-z][a-z0-9_-]{0,19}$') { throw 'Expected a simple local operator username.' }
$tag=[IO.File]::ReadAllText("$root\state\task-owner")
$name='PoeWin-Interactive'
Assert-PoeTask $name $tag
$ssh=Join-Path ([Environment]::SystemDirectory) 'OpenSSH'
$sshd=Join-Path $ssh 'sshd.exe'
$keygen=Join-Path $ssh 'ssh-keygen.exe'
if (-not [IO.File]::Exists($sshd) -or -not [IO.File]::Exists($keygen)) { throw 'Install the Windows OpenSSH Server capability first.' }
$key=[IO.File]::ReadAllText((Resolve-Path -LiteralPath $PublicKeyFile).ProviderPath).TrimEnd([char]13,[char]10)
if ($key -notmatch '\Assh-ed25519 [A-Za-z0-9+/]+=*( [^\r\n]*)?\z') { throw 'Expected one option-free ed25519 public key.' }
$dir=Join-Path $root 'interactive'
[IO.Directory]::CreateDirectory($dir)|Out-Null
if ((Get-Item -LiteralPath $dir -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Refused reparse directory' }
# Private host keys inherit only SYSTEM and Administrator access.
$acl=New-Object Security.AccessControl.DirectorySecurity
$acl.SetAccessRuleProtection($true,$false)
foreach ($id in @('S-1-5-18','S-1-5-32-544')) {
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]$id,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
}
$acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'ReadAndExecute','Allow'))
Set-Acl -LiteralPath $dir -AclObject $acl
$hostKey="$dir\host_ed25519"
if (-not [IO.File]::Exists($hostKey)) {
    # Windows PowerShell 5.1 needs a quoted empty argv value for native keygen.
    $emptyPass = if ($PSVersionTable.PSVersion.Major -le 5) { '""' } else { '' }
    & $keygen -q -t ed25519 -N $emptyPass -f $hostKey
    if ($LASTEXITCODE) { throw 'Could not generate dedicated SSH host key' }
}
[IO.File]::WriteAllText("$dir\authorized_keys",$key+[Environment]::NewLine,[Text.Encoding]::ASCII)
$keyAcl=Get-Acl -LiteralPath "$dir\authorized_keys"
$keyAcl.SetAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'Read','Allow'))
Set-Acl -LiteralPath "$dir\authorized_keys" -AclObject $keyAcl
$parsed=@(& $keygen -lf "$dir\authorized_keys")
if ($LASTEXITCODE -or $parsed.Count -ne 1 -or $parsed[0] -notmatch '\(ED25519\)$') { throw 'OpenSSH rejected the operator public key' }
$d=$dir.Replace('\','/')
$adminGroup=(Get-LocalGroup -SID ([Security.Principal.SecurityIdentifier]'S-1-5-32-544')).Name.ToLowerInvariant()
if ($adminGroup -match '["\r\n]') { throw 'Unsupported administrators group name' }
$config=@("DenyGroups `"$adminGroup`"","Port $Port","ListenAddress $Address","HostKey `"$d/host_ed25519`"","PidFile `"$d/sshd.pid`"",
    "AuthorizedKeysFile `"$d/authorized_keys`"","AllowUsers $user","PubkeyAuthentication yes","AuthenticationMethods publickey",
    "PasswordAuthentication no","KbdInteractiveAuthentication no","PermitEmptyPasswords no","PermitRootLogin no","DisableForwarding yes","PermitUserEnvironment no")
[IO.File]::WriteAllLines("$dir\sshd_config",$config,[Text.UTF8Encoding]::new($false))
& $sshd -t -f "$dir\sshd_config"
if ($LASTEXITCODE) { throw 'Dedicated SSH configuration is invalid' }
$effective=@(& $sshd -T -C "user=$user,host=localhost,addr=$Address,laddr=$Address,lport=$Port" -f "$dir\sshd_config")
if ($LASTEXITCODE) { throw 'Cannot evaluate SSH authorization' }
foreach ($required in @("denygroups $adminGroup","allowusers $user","listenaddress ${Address}:$Port","authenticationmethods publickey","passwordauthentication no","kbdinteractiveauthentication no","disableforwarding yes")) {
    if ($required -notin $effective) { throw "Missing effective SSH setting $required" }
}
Set-PoeFirewall $name $tag $Address $Port
$action=New-ScheduledTaskAction -Execute $sshd -Argument ('-D -f "{0}\sshd_config"' -f $dir)
$principal=New-ScheduledTaskPrincipal -UserId SYSTEM -LogonType ServiceAccount -RunLevel Highest
$settings=New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -ExecutionTimeLimit ([TimeSpan]::Zero)
Register-ScheduledTask -TaskName $name -Action $action -Principal $principal -Trigger (New-ScheduledTaskTrigger -AtStartup) -Settings $settings -Description $tag -Force|Out-Null
Start-ScheduledTask $name
& $keygen -lf "$hostKey.pub"
Write-Output "Verify this host fingerprint from the console before connecting with ssh -p $Port $user@$Address."
} finally { $guard.Dispose() }
