#Requires -Version 7.4
# No installation, signing, certificate store or provider access.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$tools = Join-Path $PSScriptRoot '../../tools/Desktop'
. (Join-Path $tools 'PackageFiles.ps1')
. (Join-Path $tools 'Store/StoreLayout.ps1')
Add-Type -Path (Join-Path $tools 'Store/Launcher.cs')

function Assert-Store([bool]$Condition, [string]$Label) {
    if (!$Condition) { throw "Store check failed for $Label." }
    Write-Host "PASS $Label"
}
function Assert-StoreRefusal([scriptblock]$Action, [string]$Reason) {
    try { $null = & $Action }
    catch {
        if (!$_.Exception.Message.Contains($Reason)) { throw }
        return
    }
    throw "Expected refusal for $Reason."
}

$identity = @{
    Name = 'PoeDesktop.Fixture'; Publisher = 'CN=Poe-Test'; PublisherDisplayName = 'Local & test'
    DisplayName = 'Review & inspect'; Version = '1.0.65535.0'
}
$xml = New-PoeStoreManifest @identity
$root = ([xml]$xml.OuterXml).Package
$app = $root.Applications.Application
Assert-Store ($root.Identity.Publisher -ceq $identity.Publisher -and $root.Identity.Name -ceq $identity.Name -and
    $root.Identity.Version -ceq $identity.Version -and $root.Identity.ProcessorArchitecture -ceq 'x64' -and
    $root.Properties.DisplayName -ceq $identity.DisplayName -and $app.VisualElements.DisplayName -ceq $identity.DisplayName -and
    $root.Properties.PublisherDisplayName -ceq $identity.PublisherDisplayName) 'exact Store identity and XML escaping'
Assert-Store ($root.Applications.ChildNodes.Count -eq 1 -and $app.Executable -ceq 'PoeDesktop.exe' -and
    $app.RuntimeBehavior -ceq 'packagedClassicApp' -and $app.TrustLevel -ceq 'mediumIL' -and
    $root.Capabilities.ChildNodes.Count -eq 1 -and $root.Capabilities.Capability.Name -ceq 'runFullTrust' -and
    $root.Dependencies.TargetDeviceFamily.Name -ceq 'Windows.Desktop' -and
    $root.Dependencies.TargetDeviceFamily.MinVersion -ceq '10.0.22000.0') 'one Windows 11 desktop entry and no additional capabilities'
foreach ($version in '0.1.0.0','01.1.2.0','1.2.3','65536.0.0.0','1.65536.1.0','1.0.65536.0','1.1.1.1','1.0.1.0/other') {
    $invalid = $identity.Clone()
    $invalid.Version = $version
    Assert-StoreRefusal { New-PoeStoreManifest @invalid } 'Store version'
}
foreach ($item in @{ Name = 'invalid/name'; Publisher = 'not a DN'; DisplayName = ' '; PublisherDisplayName = 'ms-resource:unresolved' }.GetEnumerator()) {
    $invalid = $identity.Clone()
    $invalid[$item.Key] = $item.Value
    Assert-StoreRefusal { New-PoeStoreManifest @invalid } 'Partner Center'
}
Write-Host 'PASS Store identity and version refusals'

# Run only the failure classifier from the disposable-account script on portable test hosts.
. (Join-Path $PSScriptRoot 'StoreRegistration.ps1')
$loggedOff = 'Deployment failed with HRESULT: 0x80073D19, An error occurred because a user was logged off.'
Assert-Store ((Test-LoggedOffRegistration $loggedOff) -and
    !(Test-LoggedOffRegistration "$loggedOff Access was denied for file: microsoft.system.package.metadata") -and
    !(Test-LoggedOffRegistration "$loggedOff Error 0x80070005") -and
    !(Test-LoggedOffRegistration 'Deployment failed with HRESULT: 0x80073D19') -and
    !(Test-LoggedOffRegistration 'Invalid manifest')) 'registration failures cannot masquerade as a logged-off runner'

Assert-Store ([PoeStoreLauncher]::DesktopAppPolicy -eq 0x20012 -and [PoeStoreLauncher]::KeepPackage -eq 6 -and
    [PoeStoreLauncher]::SelectMode(122, 32, $false) -eq 'Packaged' -and
    [PoeStoreLauncher]::SelectMode(122, 32, $true) -eq 'Packaged') 'packaged shell and descendants keep identity including the layout probe'
Assert-Store ([PoeStoreLauncher]::SelectMode(15700, 0, $true) -eq 'LayoutOnly' -and
    [PoeStoreLauncher]::SelectMode(15700, 0, $false) -eq 'Refuse' -and
    [PoeStoreLauncher]::SelectMode(15700, 1, $true) -eq 'Refuse' -and
    [PoeStoreLauncher]::SelectMode(122, 0, $true) -eq 'Refuse' -and
    [PoeStoreLauncher]::SelectMode(5, 0, $true) -eq 'Refuse') 'only an unregistered layout check may use ordinary process creation'
if ([Environment]::Is64BitProcess) {
    $type = [PoeStoreLauncher].GetNestedType('StartupInfoEx', [Reflection.BindingFlags]::NonPublic)
    Assert-Store ([Runtime.InteropServices.Marshal]::SizeOf([Activator]::CreateInstance($type)) -eq 112 -and
        [Runtime.InteropServices.Marshal]::OffsetOf($type, 'Attributes').ToInt64() -eq 104) 'native x64 STARTUPINFOEX layout'
}

$family = 'Microsoft.PowerShell_7.6.10.0_x64__8wekyb3d8bbwe'
Assert-Store ([PoeStoreLauncher]::IsStableShell($family) -and
    [PoeStoreLauncher]::IsStableShell($family.Replace('7.6.10','7.6.11'))) 'stable PowerShell MSIX identities across upgrades'
foreach ($invalid in $family.Replace('_7.', 'Preview_7.'), $family.Replace('x64','x86'), $family.Replace('8weky','other'), ($family + '/pwsh.exe')) {
    if ([PoeStoreLauncher]::IsStableShell($invalid)) { throw 'Accepted an unrelated PowerShell package.' }
}

$storeDir = Join-Path ([IO.Path]::GetTempPath()) 'Store PowerShell'
$storeShell = Join-Path $storeDir 'pwsh.exe'
$standardShell = Join-Path ([IO.Path]::GetTempPath()) 'Program Files/PowerShell/7/pwsh.exe'
$resolve = [Func[string,string]]{ param($name)
    if ($name -cne $family) { throw 'Attempted to resolve a different package.' }
    $storeDir
}
$approvedVersion = [Func[string,version]]{ param($exe)
    if ($exe -cne $storeShell) { throw 'Unexpected shell path.' }
    [version]'7.6'
}
$lookup = [Func[string]]{
    [PoeStoreLauncher]::StoreShell(@('unrelated', $family), $resolve, $approvedVersion)
}
Assert-Store ([PoeStoreLauncher]::SelectShell($standardShell, { [version]'7.4' }, { throw 'Unexpected fallback.' }) -ceq $standardShell) 'PowerShell 7.4 satisfies the minimum without a Store query'
Assert-Store ([PoeStoreLauncher]::SelectShell($standardShell, { [version]'7.2' }, $lookup) -ceq $storeShell -and
    [PoeStoreLauncher]::SelectShell($standardShell, { $null }, $lookup) -ceq $storeShell) 'old or missing Program Files engine falls through to registered PowerShell'
Assert-Store (![PoeStoreLauncher]::StoreShell(@($family,$family), { throw 'Ambiguous selection.' }, $approvedVersion) -and
    ![PoeStoreLauncher]::StoreShell(@('foreign'), { throw 'Foreign selection.' }, $approvedVersion) -and
    ![PoeStoreLauncher]::StoreShell(@($family), { $null }, $approvedVersion) -and
    ![PoeStoreLauncher]::StoreShell(@($family), $resolve, { [version]'7.3' })) 'ambiguous, missing, foreign and obsolete packages refused'
if ($IsWindows) {
    Add-Type -Path (Join-Path $tools 'Store/PackageIdentity.cs')
    $pfn = [PoeStoreIdentity]::Family('Microsoft.PowerShell', 'CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US')
    Assert-Store ($pfn -ceq 'Microsoft.PowerShell_8wekyb3d8bbwe') 'Windows resolves the exact family including the publisher ID'
    $developerMode = Get-ItemPropertyValue -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock' -Name AllowDevelopmentWithoutDevLicense -ErrorAction SilentlyContinue
    Write-Host "Developer mode already enabled: $($developerMode -eq 1). This check makes no policy changes."
    $installed = [PoeStoreLauncher]::StoreShell()
    if ($installed) {
        Assert-Store ([IO.File]::Exists($installed) -and [IO.Path]::GetFileName($installed) -ceq 'pwsh.exe') 'native Store PowerShell discovery'
    } else {
        Write-Host 'SKIP registered PowerShell launch. No eligible Store release resolved on this runner.'
    }
}

$rootDir = [IO.Directory]::CreateTempSubdirectory('Poe store fixture ')
try {
    $layout = $rootDir.CreateSubdirectory('Program Files').FullName
    $shell = Join-Path $layout 'PowerShell/7/pwsh.exe'
    $launch = [PoeStoreLauncher]::StartInfo(@(), $layout, $shell)
    $script = Join-Path $layout 'Start-PoeDesktop.ps1'
    Assert-Store ($launch.FileName -ceq $shell -and !$launch.UseShellExecute -and $launch.CreateNoWindow -and
        $launch.WorkingDirectory -ceq $layout -and
        $launch.Arguments -ceq ('-NoLogo -NoProfile -NonInteractive -STA -File "' + $script + '"')) 'fixed launcher with quoted script, no policy switch or shell expansion'
    Assert-Store ([PoeStoreLauncher]::StartInfo(@('--check-layout'), $layout, $shell).Arguments -ceq
        ($launch.Arguments + ' -CheckLayout')) 'layout check is an exact switch'
    foreach ($bad in '--session','--fixture-session','--stand-in','-Command','--check-layout -File other.ps1') {
        if ([PoeStoreLauncher]::StartInfo(@($bad), $layout, $shell) -or
            [PoeStoreLauncher]::StartInfo(@('--check-layout', $bad), $layout, $shell)) { throw 'Launcher accepted extra arguments.' }
    }
    Write-Host 'PASS arbitrary and fixture arguments refused'

    $inventory = @('BackgroundReview.ps1','Capture.ps1','Desktop.xaml','DesktopDiff.ps1','Poe.Desktop.Host.exe',
        'ReviewBrief.ps1','ReviewDiff.ps1','ReviewSource.ps1','RoundtableTransport.ps1','RoundtableUi.ps1',
        'Start-PoeDesktop.ps1','package.json','PoeDesktop.exe','AppxManifest.xml','Assets/Small.png','Assets/Tile.png','Assets/Store.png')
    [void][IO.Directory]::CreateDirectory((Join-Path $layout 'Assets'))
    foreach ($name in $inventory) { [IO.File]::WriteAllText((Join-Path $layout $name), "fixture $name") }
    $archive = Join-Path $rootDir.FullName 'fixture.msix'
    function New-TestMsix([string[]]$Names) {
        if ([IO.File]::Exists($archive)) { [IO.File]::Delete($archive) }
        $zip = [IO.Compression.ZipFile]::Open($archive, 'Create')
        try {
            foreach ($entry in $Names + @('AppxBlockMap.xml','[Content_Types].xml')) {
                $writer = [IO.StreamWriter]::new($zip.CreateEntry($entry).Open())
                try { $writer.Write("fixture $entry") } finally { $writer.Dispose() }
            }
        } finally { $zip.Dispose() }
    }
    New-TestMsix $inventory
    Assert-PoeStorePackage $archive $layout
    [IO.File]::WriteAllText($script, 'changed')
    Assert-StoreRefusal { Assert-PoeStorePackage $archive $layout } 'payload mismatch'
    [IO.File]::WriteAllText($script, 'fixture Start-PoeDesktop.ps1')
    foreach ($extra in 'Poe.Desktop.Host.Tests.exe','../other','Start-PoeDesktop.ps1','AppxSignature.p7x') {
        New-TestMsix ($inventory + $extra)
        Assert-StoreRefusal { Assert-PoeStorePackage $archive $layout } 'unexpected or duplicate'
    }
    New-TestMsix ($inventory -ne 'PoeDesktop.exe')
    Assert-StoreRefusal { Assert-PoeStorePackage $archive $layout } 'missing a required file'
    Write-Host 'PASS exact unsigned inventory, tamper, test host, traversal, duplicate and missing file refusals'
} finally { $rootDir.Delete($true) }
