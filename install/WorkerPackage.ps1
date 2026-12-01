# Sourced under supervisor.lock by the elevated installer or uninstaller.
function Invoke-PoeWorkerPackage([string]$State,[string]$Version,[ValidateSet('provision','retire')][string]$Operation) {
    if ($Version -cnotmatch '\A[A-Fa-f0-9]{64}\z') { throw 'Invalid package helper version.' }
    Add-Type -AssemblyName System.Security
    $payload=Join-Path (Split-Path $State) "$Version\PoeWin.exe"
    $key=Join-Path $State 'worker.dpapi'
    $clear=[Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($key),$null,'LocalMachine')
    try {
        # The installation generates an ASCII-only password. Set native stdin
        # encoding here so an embedding PowerShell host cannot add a preamble.
        $OutputEncoding=[Text.Encoding]::ASCII
        $result=@([Text.Encoding]::UTF8.GetString($clear) | & $payload worker-package $Operation)
        if ($LASTEXITCODE -ne 0) { throw "Worker package $Operation failed. Worker identity and package data were retained." }
    } finally { [Array]::Clear($clear,0,$clear.Length) }
    if ($Operation -eq 'provision') {
        if ($result.Count -ne 1 -or $result[0] -cnotmatch '\AS-1-15-2-(?:[0-9]{1,10}-){6}[0-9]{1,10}\z') {
            throw 'Invalid package identity returned by the trusted helper.'
        }
        return [Security.Principal.SecurityIdentifier]$result[0]
    }
}
function Grant-PoeWorkerRead([string]$Path,[Security.Principal.SecurityIdentifier]$Sid,[string]$Rights) {
    $item=Get-Item -LiteralPath $Path -Force
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {throw 'Refused linked installed package input.'}
    $acl=Get-Acl -LiteralPath $Path
    $acl.SetAccessRule([Security.AccessControl.FileSystemAccessRule]::new($Sid,$Rights,'Allow'))
    Set-Acl -LiteralPath $Path -AclObject $acl
}
function Remove-PoeWorkerRead([string]$Path,[Security.Principal.SecurityIdentifier]$Sid) {
    if (!(Test-Path -LiteralPath $Path)) {return}
    $item=Get-Item -LiteralPath $Path -Force
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {throw 'Refused linked installation path during package cleanup.'}
    $acl=Get-Acl -LiteralPath $Path
    $grants=@($acl.GetAccessRules($true,$false,[Security.Principal.SecurityIdentifier]) | Where-Object { $_.IdentityReference -eq $Sid })
    if ($grants.Count) {
        foreach ($grant in $grants) {[void]$acl.RemoveAccessRuleSpecific($grant)}
        Set-Acl -LiteralPath $Path -AclObject $acl
    }
}
