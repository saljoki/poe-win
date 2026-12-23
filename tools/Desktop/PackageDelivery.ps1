function Assert-PoeDesktopInstallerSignature([string]$Status, [string]$ActualSigner, [string]$ExpectedSigner, [bool]$PublisherTrusted) {
    if (!$ActualSigner -or $ActualSigner -cne $ExpectedSigner) {
        throw 'The Desktop installer is not signed by the expected publisher.'
    }
    if ($Status -cne 'Valid') { throw 'Windows does not trust the Desktop installer signature.' }
    if (!$PublisherTrusted) { throw 'The Desktop installer publisher is not in Trusted Publishers for this Windows account.' }
}

function Get-PoeDesktopInstallPaths([string]$Revision) {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    try {
        $principal = [Security.Principal.WindowsPrincipal]::new($identity)
        if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
            throw 'Open the Desktop installer in an unelevated PowerShell window.'
        }
    } finally { $identity.Dispose() }

    $local = [Environment]::GetFolderPath('LocalApplicationData')
    $programs = [Environment]::GetFolderPath('Programs')
    $roaming = [Environment]::GetFolderPath('ApplicationData')
    if (!$local -or !$programs -or !$roaming) { throw 'The current user profile must have LocalAppData and a Start Menu.' }

    $root = Join-Path $local 'PoeDesktopPackages'
    $destination = Join-Path $root $Revision
    $shortcutPath = Join-Path $programs ('Poe Desktop preview ' + $Revision.Substring(0, 12) + '.lnk')
    Assert-PoeDesktopLocalPath $destination $local
    Assert-PoeDesktopLocalPath $shortcutPath $roaming
    Assert-PoeDesktopDirectory $local
    Assert-PoeDesktopDirectory $programs

    [pscustomobject]@{
        Root = $root
        Destination = $destination
        Shortcut = $shortcutPath
        Arguments = '-NoProfile -STA -File "' + (Join-Path $destination 'Start-PoeDesktop.ps1') + '"'
    }
}

function Get-PoeDesktopPowerShellAlias([string]$PowerShellHome, [string]$LocalAppData) {
    $directory = [IO.DirectoryInfo]::new($PowerShellHome)
    if (!$directory.Parent -or $directory.Parent.Name -ine 'WindowsApps') { return }
    if ($directory.Name -notmatch '\AMicrosoft\.PowerShell_\d+(?:\.\d+){3}_[^_]+__8wekyb3d8bbwe\z') {
        throw 'Open the installer in the stable release of PowerShell 7 for Windows.'
    }
    # The Windows-managed alias for this package family keeps its path across MSIX updates.
    Join-Path $LocalAppData 'Microsoft' 'WindowsApps' 'Microsoft.PowerShell_8wekyb3d8bbwe' 'pwsh.exe'
}

function New-PoeDesktopShortcut($Paths) {
    $target = Get-PoeDesktopPowerShellAlias $PSHOME ([Environment]::GetFolderPath('LocalApplicationData'))
    if ($target) {
        $alias = Get-Item -LiteralPath $target -Force -ErrorAction Ignore
        if ($alias -isnot [IO.FileInfo] -or !($alias.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            $alias.LinkTarget -or $alias.Length -ne 0) {
            throw 'Enable the PowerShell app execution alias in Windows Settings and run the installer again.'
        }
        Assert-PoeDesktopDirectory $alias.DirectoryName
    } else {
        $target = Join-Path $PSHOME 'pwsh.exe'
        if (!(Test-Path -LiteralPath $target -PathType Leaf)) { throw 'Open the installer in PowerShell 7 for Windows.' }
    }
    # Save alongside the verified package, then publish without overwriting any Start Menu entry.
    $temporary = Join-Path $Paths.Root ('.poe-desktop-' + [guid]::NewGuid().ToString('N') + '.lnk')
    try {
        $shell = New-Object -ComObject WScript.Shell
        $link = $shell.CreateShortcut($temporary)
        $link.TargetPath = $target
        $link.Arguments = $Paths.Arguments
        $link.WorkingDirectory = $Paths.Destination
        $link.Description = 'Open Poe Desktop preview'
        $link.Save()
        [IO.File]::Move($temporary, $Paths.Shortcut)
    } finally {
        if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) }
    }
}

function Remove-PoeDesktopInstallation($Paths) {
    $shortcut = Get-Item -LiteralPath $Paths.Shortcut -Force -ErrorAction Ignore
    if ($shortcut) {
        if ($shortcut -isnot [IO.FileInfo] -or ($shortcut.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'The Start Menu entry was replaced. Remove it yourself after checking its location.'
        }
        $shell = New-Object -ComObject WScript.Shell
        $link = $shell.CreateShortcut($Paths.Shortcut)
        # PowerShell can move during an update. The arguments and working directory identify the Poe revision.
        if ([IO.Path]::GetFileName($link.TargetPath) -ine 'pwsh.exe' -or
            $link.Arguments -cne $Paths.Arguments -or $link.WorkingDirectory -ine $Paths.Destination) {
            throw 'The Start Menu entry changed. Remove it yourself after checking its target.'
        }
    }

    if (Test-Path -LiteralPath $Paths.Destination) {
        Assert-PoeDesktopOwnedDirectory $Paths.Destination
        $files = @(Get-ChildItem -LiteralPath $Paths.Destination -Force)
        foreach ($file in $files) {
            if ($file -isnot [IO.FileInfo] -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                $file.Name -cnotin ($desktopFiles + $desktopManifest)) {
                throw 'The Desktop installation contains unexpected files. Check the directory before removing it.'
            }
        }
        # Windows denies deletion of the running host. Try it first so the user can close the app and retry.
        [IO.File]::Delete((Join-Path $Paths.Destination 'Poe.Desktop.Host.exe'))
        foreach ($file in $files) { [IO.File]::Delete($file.FullName) }
        [IO.Directory]::Delete($Paths.Destination)
    }
    if ($shortcut) { [IO.File]::Delete($Paths.Shortcut) }
}

function Install-PoeDesktopForUser($Paths, [string]$Archive, [string]$Sha256, [string]$Revision, [string]$SignerSha256, [object]$SourceZone) {
    if (Test-Path -LiteralPath $Paths.Shortcut) { throw 'This Desktop preview already has a Start Menu entry.' }
    [void][IO.Directory]::CreateDirectory($Paths.Root)
    $installed = Install-PoeDesktopFiles -Archive $Archive -Sha256 $Sha256 -Revision $Revision `
        -Destination $Paths.Destination -SignerSha256 $SignerSha256 -SourceZone $SourceZone
    try {
        New-PoeDesktopShortcut $Paths
    } catch {
        foreach ($name in ($desktopFiles + $desktopManifest)) { [IO.File]::Delete((Join-Path $installed.FullName $name)) }
        [IO.Directory]::Delete($installed.FullName)
        throw
    }
    [pscustomobject]@{ Destination = $installed.FullName; Shortcut = $Paths.Shortcut; Revision = $Revision }
}
