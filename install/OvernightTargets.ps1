# Stage a complete generation under the protected state directory. The caller holds supervisor.lock.
function Set-PoeTargets([string]$State, [string]$App, [string[]]$Sources, [Nullable[int]]$MaxUnits) {
    $dest = Join-Path $State 'targets'
    $previous = "$dest.previous"
    $legacy = Join-Path $State 'target.json'
    $archive = "$legacy.migrated"
    if ([IO.Directory]::Exists($previous) -and -not [IO.Directory]::Exists($dest)) {
        [IO.Directory]::Move($previous,$dest)
    }
    $stage = Join-Path $State ('targets-stage-' + [guid]::NewGuid().ToString('N'))
    [IO.Directory]::CreateDirectory($stage) | Out-Null
    $candidates = Join-Path $stage 'targets'
    [IO.Directory]::CreateDirectory($candidates) | Out-Null
    $migratingRepository = $null
    if ([IO.File]::Exists($legacy) -and -not [IO.Directory]::Exists($dest)) {
        $migratingRepository = ([IO.File]::ReadAllText($legacy) | ConvertFrom-Json).Repository
    }
    $names = @{}
    $repos = @{}
    function Add-PoeTarget([string]$Name,[string]$Source,[bool]$Migrating) {
        if ($Name -cnotmatch '\A[a-z0-9][a-z0-9-]{0,40}\z') { throw "Invalid target name: $Name" }
        $resolved = Resolve-Path -LiteralPath $Source -ErrorAction Stop
        $path = $resolved.ProviderPath
        if ($resolved.Provider.Name -ne 'FileSystem' -or $path -notmatch '\A[A-Za-z]:\\[^<>:"|?*\x00-\x1f]+\.json\z') { throw 'Expected a local JSON file' }
        $item = Get-Item -Force -LiteralPath $path
        if ($item.PSIsContainer -or $item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Expected a regular target file' }
        $contents = [IO.File]::ReadAllText($path)
        $target = $contents | ConvertFrom-Json
        if ($target.Repository -notmatch '\A[A-Za-z0-9][A-Za-z0-9_-]{0,99}/[A-Za-z0-9][A-Za-z0-9_-]{0,99}\z') {
            throw 'Invalid owner/repository name'
        }
        $repository = [string]$target.Repository
        $short = $repository.Split('/')[1]
        # An explicit input for the same repository supersedes its legacy settings.
        if ($Migrating -and $repos[$short] -eq $repository) { return }
        if ($repository -eq $migratingRepository) { $Name = 'default' }
        if ($names.ContainsKey($Name) -or $repos.ContainsKey($short)) { throw "Duplicate target or colliding repository name: $Name" }
        if ($names.Count -ge 8) { throw 'Configure at most eight targets' }
        $setup = $target.PSObject.Properties['SetupExe']
        $executables = @($target.TestExe)
        if ($setup -and $null -ne $setup.Value) { $executables += $setup.Value }
        foreach ($exe in $executables) {
            if ($exe -isnot [string] -or $exe -notmatch '\A[A-Za-z]:\\[^<>:"|?*\x00-\x1f]+\.exe\z' -or -not [IO.File]::Exists($exe)) {
                throw 'TestExe and SetupExe must be fully qualified paths to installed .exe files'
            }
        }
        $names[$Name] = $true
        $repos[$short] = $repository
        [IO.File]::WriteAllText((Join-Path $candidates "$Name.json"),$contents)
    }
    try {
        foreach ($source in $Sources) {
            $name = [IO.Path]::GetFileNameWithoutExtension($source)
            if ([IO.Path]::GetExtension($source) -ine '.json') { throw 'Target files must end in .json' }
            Add-PoeTarget $name $source $false
        }
        if ([IO.File]::Exists($legacy)) {
            if ([IO.File]::Exists($archive)) { throw 'Both the legacy file and its archive exist; inspect them before retrying.' }
            if (-not [IO.Directory]::Exists($dest)) { Add-PoeTarget 'default' $legacy $true }
        }
        $settings = Join-Path $State 'overnight.json'
        $stagedSettings = Join-Path $stage 'overnight.json'
        if ($null -ne $MaxUnits -or -not [IO.File]::Exists($settings)) {
            if ($null -eq $MaxUnits) { $MaxUnits = 4 }
            [IO.File]::WriteAllText($stagedSettings,(@{MaxUnitsPerRun=$MaxUnits} | ConvertTo-Json -Compress))
        } else { [IO.File]::Copy($settings,$stagedSettings) }

        # Validate the exact bytes with the same strict JSON schema the coordinator loads.
        & (Join-Path $App 'PoeWin.exe') validate-targets ([IO.Path]::GetFileName($stage))
        if ($LASTEXITCODE -ne 0) { throw 'Invalid target set or overnight settings' }
        if ([IO.Directory]::Exists($previous)) { [IO.Directory]::Delete($previous,$true) }
        if ([IO.Directory]::Exists($dest)) { [IO.Directory]::Move($dest,$previous) }
        try { [IO.Directory]::Move($candidates,$dest) }
        catch {
            if ([IO.Directory]::Exists($previous)) { [IO.Directory]::Move($previous,$dest) }
            throw
        }
        if ([IO.File]::Exists($settings)) {
            [IO.File]::Replace($stagedSettings,$settings,(Join-Path $stage 'overnight.old'))
        } else { [IO.File]::Move($stagedSettings,$settings) }
        if ([IO.File]::Exists($legacy)) { [IO.File]::Move($legacy,$archive) }
        if ([IO.Directory]::Exists($previous)) { [IO.Directory]::Delete($previous,$true) }
    } finally { if ([IO.Directory]::Exists($stage)) { [IO.Directory]::Delete($stage,$true) } }
}
