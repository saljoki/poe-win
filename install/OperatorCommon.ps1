function Get-PoeVersionedPayload([string]$Root,[string]$Version) {
    if ($Version -cnotmatch '\A[A-Fa-f0-9]{64}\z') { throw 'Invalid installed version' }
    return Join-Path $Root $Version
}
function Assert-TailnetEndpoint([string]$Address,[int]$Port) {
    $ip=[Net.IPAddress]::Parse($Address)
    $octets=$ip.GetAddressBytes()
    if ($octets.Length -ne 4 -or $octets[0] -ne 100 -or ($octets[1] -band 192) -ne 64 -or
        $Address -cne $ip.ToString() -or $Port -lt 1024 -or $Port -gt 65535) { throw 'Expected Tailscale IPv4 and a port in 1024..65535.' }
    $active=@(Get-NetIPAddress -AddressFamily IPv4 -IPAddress $Address -ErrorAction Stop | Where-Object InterfaceAlias -eq 'Tailscale')
    if ($active.Count -ne 1) { throw 'Address must belong to the active Tailscale interface.' }
}
function Get-OperatorSid([string]$Account,[string]$Root) {
    $sid=([Security.Principal.NTAccount]$Account).Translate([Security.Principal.SecurityIdentifier])
    $user=Get-LocalUser -SID $sid -ErrorAction Stop
    $admins=[Security.Principal.SecurityIdentifier]'S-1-5-32-544'
    if (-not $user.Enabled -or $sid.Value -in @((Get-LocalGroupMember -SID $admins).SID.Value) -or
        $sid.Value -eq [IO.File]::ReadAllText("$Root\state\worker.sid")) { throw 'Use an ordinary dedicated operator account.' }
    . (Join-Path $PSScriptRoot RoleIdentity.ps1)
    Assert-PoeRoles -Root $Root -OperatorId $sid.Value
    return $sid
}
function Set-OperatorIdentity([string]$Root,[Security.Principal.SecurityIdentifier]$Sid) {
    # Caller holds supervisor.lock through role validation and task registration.
    $path=Join-Path $Root 'state\operator.sid'
    if ([IO.File]::Exists($path) -and [IO.File]::ReadAllText($path) -ne $Sid.Value) {
        throw 'SSH and console must use the same dedicated operator identity.'
    }
    [IO.File]::WriteAllText($path,$Sid.Value)
}
function Set-OperatorDirectory([string]$Path,[Security.Principal.SecurityIdentifier]$Sid,[switch]$Controls) {
    [IO.Directory]::CreateDirectory($Path)|Out-Null
    if ((Get-Item -LiteralPath $Path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Refusing reparse point $Path" }
    $acl=New-Object Security.AccessControl.DirectorySecurity
    $acl.SetAccessRuleProtection($true,$false)
    foreach ($id in @('S-1-5-18','S-1-5-32-544')) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]$id,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
    }
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($Sid,'ReadAndExecute','ContainerInherit,ObjectInherit','None','Allow'))
    if ($Controls) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($Sid,'WriteData','Allow'))
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($Sid,'Modify','ObjectInherit','InheritOnly','Allow'))
    }
    # Avoid recursive ACL propagation into an operator-writable directory on reruns.
    if ($Controls -and @(Get-ChildItem -Force -LiteralPath $Path | Select-Object -First 1).Count -gt 0) {
        throw 'Stop the console and archive the entries in operator-controls before reconfiguration.'
    }
    Set-Acl -LiteralPath $Path -AclObject $acl
}
function Set-PoeFirewall([string]$Name,[string]$Tag,[string]$Address,[int]$Port) {
    $old=Get-NetFirewallRule -Name $Name -ErrorAction SilentlyContinue
    if ($old) {
        if ($old.Description -cne $Tag) { throw "Foreign firewall rule $Name" }
        Remove-NetFirewallRule -Name $Name -ErrorAction Stop
    }
    New-NetFirewallRule -Name $Name -DisplayName $Name -Description $Tag -Direction Inbound -Action Allow -Protocol TCP -LocalPort $Port -LocalAddress $Address -InterfaceAlias Tailscale -RemoteAddress '100.64.0.0/10' -Profile Any -ErrorAction Stop|Out-Null
}
