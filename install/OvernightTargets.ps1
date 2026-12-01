# Called under supervisor.lock by consumers before reading any overnight target.
function Assert-PoeActiveOvernightEnrollment([string]$State) {
    foreach ($name in @('overnight-roles-pending','overnight-rollback')) {
        try { $null = [IO.File]::GetAttributes((Join-Path $State $name)) }
        catch [IO.FileNotFoundException] { continue }
        catch { throw 'Cannot verify overnight enrollment. Recover it with Enable-Overnight before enrolling Live.' }
        throw 'Incomplete overnight enrollment. Recover it with Enable-Overnight before enrolling Live.'
    }
}

# Triage snapshots the targets and publisher under this same file lock.
# Keep it out of the overnight pipeline and release it before remote requests.
function Invoke-PoeEnrollmentUpdate([string]$State,[scriptblock]$Update) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($true) {
        try {
            $snapshot = [IO.File]::Open((Join-Path $State 'enrollment.lock'),'OpenOrCreate','ReadWrite','None')
            break
        } catch [IO.IOException] {
            $code = $_.Exception.GetBaseException().HResult -band 0xffff
            if ($code -notin @(32,33,11) -or $timer.Elapsed.TotalSeconds -ge 3) { throw }
            Start-Sleep -Milliseconds 50
        }
    }
    try { & $Update } finally { $snapshot.Dispose() }
}

# Stage a complete generation under the protected state directory. The caller holds supervisor.lock.
function Set-PoeTargets([string]$State, [string]$App, [string[]]$Sources, [Nullable[int]]$MaxUnits,[byte[]]$Cipher,[scriptblock]$Enroll) {
    $dest = Join-Path $State 'targets'
    $legacy = Join-Path $State 'target.json'
    $archive = "$legacy.migrated"
    Invoke-PoeEnrollmentUpdate $State {
        Restore-PoeOvernightActivation $State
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
        # Both batch logons and the owned task registrations must succeed before
        # the coordinator can select this target generation and its publisher.
        & $Enroll
        Invoke-PoeEnrollmentUpdate $State {
            Publish-PoeOvernightActivation $State $candidates $stagedSettings $Cipher
        }
    } finally { if ([IO.Directory]::Exists($stage)) { [IO.Directory]::Delete($stage,$true) } }
}

function Restore-PoeOvernightActivation([string]$State) {
    $pending = Join-Path $State 'overnight-rollback'
    $retired = Join-Path $State 'overnight-retired'
    $preparing = Join-Path $State 'overnight-preparing'
    foreach ($scratch in @($preparing,$retired)) {
        if ([IO.Directory]::Exists($scratch)) { [IO.Directory]::Delete($scratch,$true) }
    }
    if (-not [IO.Directory]::Exists($pending)) { return }
    # Restore is repeatable after an interrupted restore. Keep the marker until
    # all original files are back. The coordinator refuses a pending generation.
    foreach ($name in @('overnight.json','publisher.dpapi')) {
        $saved = Join-Path $pending $name
        $live = Join-Path $State $name
        if ([IO.File]::Exists($saved)) { [IO.File]::Copy($saved,$live,$true) }
        else { [IO.File]::Delete($live) }
    }
    $dest = Join-Path $State 'targets'
    $access = Join-Path $pending 'target-access.json'
    if ([IO.File]::Exists($access)) { [IO.File]::Move($access,(Join-Path $State 'target-access.json')) }
    $old = Join-Path $pending 'targets'
    if ([IO.Directory]::Exists($old)) {
        if ([IO.Directory]::Exists($dest)) { [IO.Directory]::Delete($dest,$true) }
        [IO.Directory]::Move($old,$dest)
    } elseif (-not [IO.File]::Exists((Join-Path $pending 'had-targets')) -and [IO.Directory]::Exists($dest)) {
        [IO.Directory]::Delete($dest,$true)
    }
    $legacy = Join-Path $State 'target.json'
    if ([IO.File]::Exists((Join-Path $pending 'had-legacy')) -and -not [IO.File]::Exists($legacy)) {
        [IO.File]::Move("$legacy.migrated",$legacy)
    }
    [IO.Directory]::Move($pending,$retired)
    [IO.Directory]::Delete($retired,$true)
}

function Publish-PoeOvernightActivation([string]$State,[string]$Candidates,[string]$Settings,[byte[]]$Cipher) {
    $dest = Join-Path $State 'targets'
    $legacy = Join-Path $State 'target.json'
    $preparing = Join-Path $State 'overnight-preparing'
    $pending = Join-Path $State 'overnight-rollback'
    $retired = Join-Path $State 'overnight-retired'
    [IO.Directory]::CreateDirectory($preparing) | Out-Null
    try {
        foreach ($name in @('overnight.json','publisher.dpapi')) {
            $source = Join-Path $State $name
            if ([IO.File]::Exists($source)) { [IO.File]::Copy($source,(Join-Path $preparing $name)) }
        }
        if ([IO.Directory]::Exists($dest)) { [IO.File]::WriteAllText((Join-Path $preparing 'had-targets'),'') }
        if ([IO.File]::Exists($legacy)) { [IO.File]::WriteAllText((Join-Path $preparing 'had-legacy'),'') }
        [IO.Directory]::Move($preparing,$pending)
        if ([IO.Directory]::Exists($dest)) { [IO.Directory]::Move($dest,(Join-Path $pending 'targets')) }
        [IO.Directory]::Move($Candidates,$dest)
        [IO.File]::Copy($Settings,(Join-Path $State 'overnight.json'),$true)
        [IO.File]::WriteAllBytes((Join-Path $State 'publisher.dpapi'),$Cipher)
        if ([IO.File]::Exists($legacy)) { [IO.File]::Move($legacy,"$legacy.migrated") }
        # Retire health observations from the old generation at the same commit.
        $access = Join-Path $State 'target-access.json'
        try { [IO.File]::Move($access,(Join-Path $pending 'target-access.json')) }
        catch [IO.FileNotFoundException] { }
        # One rename marks the entire enrollment active.
        [IO.Directory]::Move($pending,$retired)
    } catch {
        Restore-PoeOvernightActivation $State
        throw
    }
    [IO.Directory]::Delete($retired,$true)
}
