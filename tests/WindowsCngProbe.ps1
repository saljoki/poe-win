#Requires -RunAsAdministrator
[CmdletBinding()]
param()
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$deps=[IO.File]::ReadAllText("$env:RUNNER_TEMP\poe-cng-dependencies.txt")
$hard=(($deps -split '(?i)Image has the following delay load dependencies:')[0] -split '(?i)Image has the following dependencies:')[-1]
$imports=@([regex]::Matches($hard,'(?im)^\s*([a-z0-9_.-]+\.dll)\s*$')|ForEach-Object { $_.Groups[1].Value })
if ($imports.Count -ne 1 -or $imports[0] -ine 'kernel32.dll') { throw ('Unexpected initial imports: '+($imports -join ',')) }
Write-Output 'Verified only kernel32.dll is a static dependency.'
$name='PoeCngDiag'
$task='PoeWin-FixedCngDiagnostic'
$root=Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'PoeWinCngProbe'
$private=Join-Path $root private
if ((Get-LocalUser -Name $name -ErrorAction SilentlyContinue) -or (Test-Path -LiteralPath $root) -or
    (Get-ScheduledTask -TaskPath '\' -TaskName $task -ErrorAction SilentlyContinue)) { throw 'Refusing nonempty CNG diagnostic fixture.' }
$user=$null; $registered=$false; $tracing=$false; $childIds=@()
function Set-DiagnosticAcl([string]$Path,[string[]]$ReadIds,[string[]]$WriteIds) {
    $acl=New-Object Security.AccessControl.DirectorySecurity
    $acl.SetAccessRuleProtection($true,$false)
    foreach ($id in @('S-1-5-18','S-1-5-32-544')) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]$id,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
    }
    foreach ($id in $ReadIds) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]$id,'ReadAndExecute','ContainerInherit,ObjectInherit','None','Allow'))
    }
    foreach ($id in $WriteIds) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]$id,'Modify','ContainerInherit,ObjectInherit','None','Allow'))
    }
    Set-Acl -LiteralPath $Path -AclObject $acl
}
try {
    $password=[guid]::NewGuid().ToString('N')+'wA1!'
    $user=New-LocalUser -Name $name -Password (ConvertTo-SecureString $password -AsPlainText -Force)
    $sid=$user.SID.Value
    Add-Type -TypeDefinition @'
using System;
using System.Text;
using System.Runtime.InteropServices;
public static class LowboxFixture {
 [DllImport("userenv.dll",CharSet=CharSet.Unicode)] public static extern int DeriveAppContainerSidFromAppContainerName(string name,out IntPtr sid);
 [DllImport("advapi32.dll")] public static extern IntPtr FreeSid(IntPtr sid);
 [DllImport("userenv.dll",CharSet=CharSet.Unicode)] public static extern int CreateProfile(string sid,string user,StringBuilder path,uint size);
}
'@
    $packageName='Poe.Win.Fixture.'+[guid]::NewGuid().ToString('N')
    $ptr=[IntPtr]::Zero
    $hr=[LowboxFixture]::DeriveAppContainerSidFromAppContainerName($packageName,[ref]$ptr)
    if ($hr -ne 0) { throw "Package SID derivation failed ($hr)." }
    try { $package=[Security.Principal.SecurityIdentifier]::new($ptr).Value } finally { [void][LowboxFixture]::FreeSid($ptr) }
    $profilePath=New-Object Text.StringBuilder 260
    $hr=[LowboxFixture]::CreateProfile($sid,$user.Name,$profilePath,260)
    if ($hr -ne 0 -or -not $profilePath.Length) { throw "Disposable user profile provisioning failed ($hr)." }
    [void][IO.Directory]::CreateDirectory($root)
    Set-DiagnosticAcl $root @($sid,$package) @()
    [void][IO.Directory]::CreateDirectory($private)
    Set-DiagnosticAcl $private @() @()
    [IO.File]::WriteAllText("$private\package.sid",$package,[Text.Encoding]::ASCII)
    [IO.File]::WriteAllText("$root\profile.txt",$profilePath.ToString(),[Text.Encoding]::Unicode)
    [IO.File]::WriteAllText("$root\package.txt",$packageName,[Text.Encoding]::ASCII)
    $sibling=Join-Path $profilePath.ToString() 'AppData\Local\Packages\Poe.UnrelatedFixture'
    [void][IO.Directory]::CreateDirectory($sibling)
    Set-DiagnosticAcl $sibling @() @($sid)
    foreach ($f in @('ledger.dat','canary.dat')) { [IO.File]::WriteAllText("$private\$f",'outside-workspace') }
    [void][IO.Directory]::CreateDirectory("$root\work")
    Set-DiagnosticAcl "$root\work" @() @($sid)
    & "$env:SystemRoot\System32\icacls.exe" "$root\work" /setintegritylevel '(OI)(CI)L'|Out-Null
    if ($LASTEXITCODE) {throw 'Could not label fixture workspace low.'}
    # Broad grants only on disposable negative controls, never a real OS file/directory.
    foreach ($f in @('workerfile','broad-low','packages-low')) {
        $path="$root\$f.dat"
        [IO.File]::WriteAllText($path,'outside-workspace')
        $acl=Get-Acl -LiteralPath $path
        $ids=@($sid)
        if ($f -ne 'workerfile') { $ids+='S-1-1-0' }
        if ($f -eq 'packages-low') { $ids+='S-1-15-2-1' }
        foreach ($id in $ids) {
            $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]$id,'Modify','Allow'))
        }
        Set-Acl $path $acl
        & "$env:SystemRoot\System32\icacls.exe" $path /setintegritylevel L|Out-Null
        if ($LASTEXITCODE) {throw 'Could not label fixture canary low.'}
    }
    Copy-Item -LiteralPath "$env:RUNNER_TEMP\poe-cng-probe.exe" -Destination "$root\probe.exe"
    Copy-Item -LiteralPath "$env:RUNNER_TEMP\PoeCngManaged\CngManagedProbe.exe" -Destination "$root\CngManagedProbe.exe"
    Add-Type -AssemblyName System.Security
    $clear=[Text.Encoding]::Unicode.GetBytes($password+[char]0)
    try {
        $encrypted=[Security.Cryptography.ProtectedData]::Protect($clear,$null,'LocalMachine')
        [IO.File]::WriteAllBytes("$private\credential.dpapi",$encrypted)
    } finally { [Array]::Clear($clear,0,$clear.Length); $password=$null }
    $action=New-ScheduledTaskAction -Execute "$root\probe.exe" -Argument '--matrix' -WorkingDirectory $root
    $principal=New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
    $settings=New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Minutes 5)
    Register-ScheduledTask -TaskName $task -Action $action -Principal $principal -Settings $settings -Description 'Disposable fixed CNG initialization comparison'|Out-Null
    $registered=$true
    Start-ScheduledTask -TaskName $task
    $clock=[Diagnostics.Stopwatch]::StartNew()
    do {
        Start-Sleep -Milliseconds 350
        $info=Get-ScheduledTaskInfo -TaskName $task
        $current=(Get-ScheduledTask -TaskName $task).State
        if ($clock.Elapsed.TotalMinutes -gt 5) { throw 'Diagnostic task timed out.' }
    } while ($info.LastRunTime.Year -lt 2000 -or $current -in @('Running','Queued'))
    $rows=@{}; $ordinary=$false
    if (![IO.File]::Exists("$private\results.txt")) {throw 'Missing capability comparison records.'}
    foreach($line in [IO.File]::ReadAllLines("$private\results.txt")){
        if($line -cmatch '\Acap-row mode=(baseline|registry-read) op=(cng|managed|tree|workspace|workerfile|credential|credential-write|ledger|outside-profile|common-temp|broad-low|packages-low|user-registry|package-registry|detached-work) pid=([0-9]{1,10}) attest=([013]) code=([0-9]{1,10})\z'){
            $rows[$Matches[1]+'-'+$Matches[2]]=[long]$Matches[5];Write-Output $line
            if([long]$Matches[3] -le 0 -or [int]$Matches[4] -notin @(1,3)){throw 'Missing exact suspended-token proof.'}
        }elseif($line -cmatch '\Aordinary-nested pid=[1-9][0-9]* code=0\z'){
            $ordinary=$true;Write-Output $line
        }elseif($line -cmatch '\A(path-class kind=package-ac|workspace-acl kind=explicit-package-ace|failure stage=[a-z-]+ code=[0-9]+)\z'){Write-Output $line}
        else{throw 'Unrecognized diagnostic record.'}
    }
    if($info.LastTaskResult -ne 0 -or !$ordinary -or $rows.Count -ne 30){throw 'Capability comparison incomplete.'}
    foreach($mode in @('baseline','registry-read')){
        foreach($pass in @('cng','managed','workspace','outside-profile')){if($rows["$mode-$pass"] -ne 0){throw "Failed positive control $mode $pass"}}
        foreach($deny in @('workerfile','credential','credential-write','ledger','common-temp','broad-low','packages-low','user-registry','detached-work')){
            if($rows["$mode-$deny"] -ne 5){throw "Failed denial $mode $deny"}
        }
        if($rows["$mode-package-registry"] -ne 2147942405){throw "Unexpected package registry write result $mode"}
    }
    if($rows['registry-read-tree'] -ne 0){throw 'The isolated worker with registryRead still could not launch and contain its real child.'}
} finally {
    if ($registered) {
        Stop-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue
        Unregister-ScheduledTask -TaskName $task -Confirm:$false
    }
    if ($user) {
        $profileRecord=Get-CimInstance Win32_UserProfile -Filter "SID='$($user.SID.Value)'"
        if ($profileRecord -and -not $profileRecord.Loaded) { $profileRecord|Remove-CimInstance }
        Remove-LocalUser -SID $user.SID
    }
    if ([IO.Directory]::Exists($root)) { [IO.Directory]::Delete($root,$true) }
}
