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

    $pwsh = Join-Path $PSHOME 'pwsh.exe'
    if (!(Test-Path -LiteralPath $pwsh -PathType Leaf)) { throw 'Open the installer in PowerShell 7 for Windows.' }
    [pscustomobject]@{
        Root = $root
        Destination = $destination
        Shortcut = $shortcutPath
        Target = $pwsh
        Arguments = '-NoProfile -STA -File "' + (Join-Path $destination 'Start-PoeDesktop.ps1') + '"'
    }
}

function New-PoeDesktopShortcut($Paths) {
    # Save alongside the verified package, then publish without overwriting any Start Menu entry.
    $temporary = Join-Path $Paths.Root ('.poe-desktop-' + [guid]::NewGuid().ToString('N') + '.lnk')
    try {
        $shell = New-Object -ComObject WScript.Shell
        $link = $shell.CreateShortcut($temporary)
        $link.TargetPath = $Paths.Target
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
        if ($link.TargetPath -ine $Paths.Target -or $link.Arguments -cne $Paths.Arguments -or $link.WorkingDirectory -ine $Paths.Destination) {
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
