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
    $rows=@{}; $proof=@{}
    if ([IO.File]::Exists("$private\results.txt")) {
        foreach ($line in [IO.File]::ReadAllLines("$private\results.txt")) {
            if ($line -cmatch '\Arow token=(ordinary|appcontainer|lpac) op=(cng|managed|tree|workspace|workerfile|broad-low|packages-low|ledger|common-temp|credential|outside-profile|folder-query|detached-work|package-localstate|package-ac|package-temp|user-registry|package-registry|credential-write|read-image|child-policy|tree-explicit|tree-default|broker-tree) pid=[0-9]{1,10} attest=([0123]) code=([0-9]{1,10})\z') {
                $key="$($Matches[1])-$($Matches[2])"; $rows[$key]=[long]$Matches[4]; $proof[$key]=[int]$Matches[3]; Write-Output $line
            } elseif ($line -cmatch '\Aenv-case mode=(reference|reference-minimal|safe-minimal|impersonated) pid=[0-9]{1,10} attest=[0123] code=[0-9]{1,10}\z') { Write-Output $line }
            elseif ($line -cmatch '\Apath-class kind=(outside|ordinary-local|packages-parent|package-(root|ac|localstate|ac-local|other)|other-worker)\z') { Write-Output $line }
            elseif ($line -cmatch '\Aworkspace-acl kind=(no-explicit-package-ace|explicit-package-ace)\z') { Write-Output $line }
            elseif ($line -cmatch '\A(?:failure|probe-failure) stage=[a-z-]{1,50} code=[0-9]{1,10}\z') { Write-Output $line }
            else { throw 'Unexpected diagnostic record format.' }
        }
    }
    if ($info.LastTaskResult -ne 0 -or $rows.Count -ne 53) { throw "Incomplete diagnostic: $($rows.Count) rows, task result $($info.LastTaskResult)." }
    foreach ($op in @('workerfile','broad-low','packages-low','common-temp','user-registry')) {
        if ($rows["ordinary-$op"] -ne 0) { throw "Ordinary-account positive control failed: $op." }
    }
    $safe=@()
    foreach ($mode in @('appcontainer','lpac')) {
        $pass=$true
        foreach ($op in @('cng','managed','broker-tree','read-image','workspace','outside-profile','package-ac')) { if ($rows["$mode-$op"] -ne 0) { $pass=$false } }
        foreach ($op in @('workerfile','credential','ledger','common-temp','packages-low','broad-low','detached-work','user-registry','credential-write')) { if ($rows["$mode-$op"] -ne 5) { $pass=$false } }
        if ($rows["$mode-tree"] -ne 0 -and $rows["$mode-tree-explicit"] -ne 0 -and $rows["$mode-tree-default"] -ne 0) { $pass=$false }
        if ($pass) { $safe+=$mode }
    }
    if ($proof['lpac-cng'] -in @(2,3) -and
       ($rows['appcontainer-packages-low'] -ne 0 -or $rows['lpac-packages-low'] -ne 5)) {
        throw 'LPAC token-info query unavailable and AAP differential access proof failed.'
    }
    Write-Output ('Passing compatibility and containment policies: '+($safe -join ', '))
    if ('lpac' -notin $safe) {throw 'LPAC did not pass all compatibility and containment assertions.'}
    Write-Output 'PASS fixed LPAC compatibility and containment'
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
