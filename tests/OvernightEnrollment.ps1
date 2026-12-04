# Cross-platform disk transaction with synthetic bytes and disposable fixture paths.
$ErrorActionPreference = 'Stop'
$command=Get-Command (Join-Path $PSScriptRoot '../install/Enable-Overnight.ps1')
foreach ($expected in @(@('Author','CodexExe','codex'),@('Reviewer','ClaudeExe','claude'))) {
    $role,$oldName,$default=$expected
    $parameter=$command.Parameters[$role+'Provider']
    $allowed=@($parameter.Attributes | Where-Object {$_ -is [Management.Automation.ValidateSetAttribute]} | ForEach-Object {$_.ValidValues})
    $declaration=$command.ScriptBlock.Ast.ParamBlock.Parameters | Where-Object {$_.Name.VariablePath.UserPath -eq $role+'Provider'}
    if ($command.Parameters[$role+'Exe'].Aliases -notcontains $oldName -or
        $allowed.Count -ne 2 -or $allowed -cnotcontains $default -or $allowed -cnotcontains 'antigravity' -or
        $declaration.DefaultValue.Value -cne $default) { throw "Incompatible enrollment options for $role" }
}
$same=$command.Parameters['AllowSameProvider']
$guard=$command.ScriptBlock.Ast.FindAll({param($node) $node -is [Management.Automation.Language.CommandAst] -and
    $node.GetCommandName() -ceq 'Assert-PoeRoleProviders'},$true)
$firstWrite=$command.ScriptBlock.Ast.Extent.Text.IndexOf('overnight-roles-pending',[StringComparison]::Ordinal)
if ($null -eq $same -or -not $same.SwitchParameter -or @($guard).Count -ne 1 -or $firstWrite -lt 0 -or
    $guard[0].Extent.StartOffset -gt $firstWrite -or
    $guard[0].Extent.Text -cne 'Assert-PoeRoleProviders $AuthorProvider $ReviewerProvider $AllowSameProvider.IsPresent') {
    throw 'Enrollment does not check the two providers before it changes role state'
}
Write-Output 'PASS existing author/reviewer executable names and provider defaults remain valid'
Write-Output 'PASS enrollment checks the two role providers before it changes role state'

Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot '../install/OvernightTargets.ps1')
$root = Join-Path ([IO.Path]::GetTempPath()) ('poe-enroll-'+[guid]::NewGuid().ToString('N'))
try {
    $state = [IO.Directory]::CreateDirectory((Join-Path $root 'state')).FullName
    $targets = [IO.Directory]::CreateDirectory((Join-Path $state 'targets')).FullName
    [IO.File]::WriteAllText((Join-Path $targets 'old.json'),'old-target')
    [IO.File]::WriteAllText((Join-Path $state 'overnight.json'),'old-budget')
    [IO.File]::WriteAllBytes((Join-Path $state 'publisher.dpapi'),[byte[]](1,2,3))
    Assert-PoeActiveOvernightEnrollment $state
    foreach ($name in @('overnight-roles-pending','overnight-rollback')) {
        $path = Join-Path $state $name
        if ($name -eq 'overnight-rollback') { [void][IO.Directory]::CreateDirectory($path) }
        else { [IO.File]::WriteAllText($path,'') }
        $refused = $false
        try { Assert-PoeActiveOvernightEnrollment $state }
        catch { if ($_.Exception.Message -notlike 'Incomplete overnight enrollment*') { throw }; $refused=$true }
        if (-not $refused) { throw "Live accepted the pending enrollment marker $name." }
        if ([IO.Directory]::Exists($path)) { [IO.Directory]::Delete($path) } else { [IO.File]::Delete($path) }
    }
    $refused = $false
    try { Assert-PoeActiveOvernightEnrollment (Join-Path $root 'missing-state') }
    catch { if ($_.Exception.Message -notlike 'Cannot verify overnight enrollment*') { throw }; $refused=$true }
    if (-not $refused) { throw 'Live accepted an unreadable enrollment location.' }
    Write-Output 'PASS Live target selection refuses both overnight markers and unreadable marker paths'
    $access = Join-Path $state 'target-access.json'
    [IO.File]::WriteAllText($access,'old-access')
    function Candidate {
        $dir = [IO.Directory]::CreateDirectory((Join-Path $root 'next')).FullName
        [IO.File]::WriteAllText((Join-Path $dir 'new.json'),'new-target')
        return $dir
    }
    function Confirm-Old {
        if ([IO.File]::ReadAllText((Join-Path $targets 'old.json')) -cne 'old-target' -or
            [IO.File]::Exists((Join-Path $targets 'new.json')) -or
            [IO.File]::ReadAllText((Join-Path $state 'overnight.json')) -cne 'old-budget' -or
            [IO.File]::ReadAllText($access) -cne 'old-access' -or
            [Convert]::ToBase64String([IO.File]::ReadAllBytes((Join-Path $state 'publisher.dpapi'))) -cne 'AQID') {
            throw 'The previous enrollment was not restored.'
        }
    }
    $settings = Join-Path $root 'new-budget'
    $failed = $false
    try { Publish-PoeOvernightActivation $state (Candidate) $settings ([byte[]](4,5,6)) }
    catch { if ($_.Exception.GetBaseException() -isnot [IO.FileNotFoundException]) { throw }; $failed=$true }
    if (-not $failed) { throw 'Missing staged settings should fail after the target swap.' }
    Confirm-Old
    Write-Output 'PASS a failed target swap preserves the previous target, budget and publisher'

    # Interrupt after the old target directory has moved and the new credential
    # has landed, then recover twice to exercise idempotent restart.
    $journal = [IO.Directory]::CreateDirectory((Join-Path $state 'overnight-rollback')).FullName
    foreach ($name in @('publisher.dpapi','overnight.json')) {
        [IO.File]::Copy((Join-Path $state $name),(Join-Path $journal $name))
    }
    [IO.File]::WriteAllText((Join-Path $journal 'had-targets'),'')
    [IO.Directory]::Move($targets,(Join-Path $journal 'targets'))
    [IO.Directory]::Move((Candidate),$targets)
    [IO.File]::WriteAllBytes((Join-Path $state 'publisher.dpapi'),[byte[]](7,8,9))
    [IO.File]::Move($access,(Join-Path $journal 'target-access.json'))
    # An actual reader holding its snapshot must exclude installer recovery.
    $snapshot = [IO.File]::Open((Join-Path $state 'enrollment.lock'),'OpenOrCreate','ReadWrite','None')
    try {
        $blocked = $false
        try { Set-PoeTargets $state $root @('unreached.json') $null ([byte[]](1)) {} }
        catch [IO.IOException] {
            if (($_.Exception.GetBaseException().HResult -band 0xffff) -notin @(32,33,11)) { throw }
            $blocked = $true
        }
        if (-not $blocked -or -not [IO.Directory]::Exists($journal) -or
            [IO.File]::Exists((Join-Path $targets 'old.json'))) { throw 'Enrollment recovery raced a triage snapshot.' }
    } finally { $snapshot.Dispose() }
    Write-Output 'PASS a concurrent triage snapshot excludes installer recovery before it changes any active files'
    Restore-PoeOvernightActivation $state
    Restore-PoeOvernightActivation $state
    Confirm-Old
    Write-Output 'PASS interrupted publication restores the previous complete enrollment and target health report before retry'

    [IO.File]::WriteAllText($settings,'new-budget')
    Publish-PoeOvernightActivation $state (Candidate) $settings ([byte[]](4,5,6))
    if ([IO.File]::ReadAllText((Join-Path $targets 'new.json')) -cne 'new-target' -or
        [IO.File]::ReadAllText((Join-Path $state 'overnight.json')) -cne 'new-budget' -or
        [Convert]::ToBase64String([IO.File]::ReadAllBytes((Join-Path $state 'publisher.dpapi'))) -cne 'BAUG' -or
        [IO.File]::Exists($access) -or @(Get-ChildItem -LiteralPath $state -Directory -Filter 'overnight-*').Count -ne 0) { throw 'Incomplete enrollment commit.' }
    Write-Output 'PASS successful activation commits all replacement inputs and retires stale health and temporary credentials'
} finally { if ([IO.Directory]::Exists($root)) { [IO.Directory]::Delete($root,$true) } }
