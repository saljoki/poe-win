#Requires -Version 7.4
[CmdletBinding()]
param([switch]$CheckLayout)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not $IsWindows) {
    throw 'Poe Desktop requires Windows.'
}
if ([Threading.Thread]::CurrentThread.GetApartmentState() -ne [Threading.ApartmentState]::STA) {
    throw 'Start Poe Desktop with pwsh -STA -File Start-PoeDesktop.ps1.'
}

if (-not $CheckLayout) {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    try {
        $principal = [Security.Principal.WindowsPrincipal]::new($identity)
        if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
            throw 'Open Poe Desktop from an unelevated PowerShell session.'
        }
    }
    finally {
        $identity.Dispose()
    }
}

Add-Type -AssemblyName PresentationFramework
Add-Type -AssemblyName System.Windows.Forms

$reader = [System.Xml.XmlReader]::Create((Join-Path $PSScriptRoot 'Desktop.xaml'))
try {
    $window = [Windows.Markup.XamlReader]::Load($reader)
}
finally {
    $reader.Dispose()
}

$controls = @{}
foreach ($name in @(
    'ChooseRepository', 'RepositoryPath', 'ScopePicker', 'LoadContext', 'FocusInput',
    'ContextStatus', 'BriefText', 'RevisionText', 'DigestText', 'CheckText', 'ClientText'
)) {
    $control = $window.FindName($name)
    if ($null -eq $control) {
        throw "Poe Desktop layout is missing the $name control."
    }
    $controls[$name] = $control
}

$state = [pscustomobject]@{
    Pending = $null
    Repository = ''
    Source = $null
}

function Clear-PoeDesktopContext {
    param([string]$Status)

    $state.Source = $null
    $controls.BriefText.Text = ''
    $controls.RevisionText.Text = '—'
    $controls.DigestText.Text = '—'
    $controls.CheckText.Text = 'Load a patch to see local observations.'
    $controls.ContextStatus.Text = $Status
}

function Show-PoeDesktopBrief {
    $controls.BriefText.Text = ''
    try {
        $brief = New-PoeReviewBrief -Source $state.Source -Focus $controls.FocusInput.Text
        $controls.CheckText.Text = if ($brief.Checks.Count -gt 0) {
            $brief.Checks -join "`n`n"
        }
        else {
            'No local observations.'
        }
        if ($brief.Blocked) {
            $controls.ContextStatus.Text = $brief.Reason
            return
        }

        $controls.BriefText.Text = $brief.Text
        $controls.ContextStatus.Text = 'Local context ready.'
    }
    catch {
        $controls.CheckText.Text = 'No local observations available.'
        $controls.ContextStatus.Text = 'Could not prepare the review context.'
    }
}

$controls.ChooseRepository.add_Click({
    $dialog = [System.Windows.Forms.FolderBrowserDialog]::new()
    try {
        $dialog.Description = 'Choose a trusted local Git repository'
        $dialog.UseDescriptionForTitle = $true
        $dialog.ShowNewFolderButton = $false
        if ($state.Repository) {
            $dialog.SelectedPath = $state.Repository
        }
        if ($dialog.ShowDialog() -eq [System.Windows.Forms.DialogResult]::OK -and
            $dialog.SelectedPath -ne $state.Repository) {
            $state.Repository = $dialog.SelectedPath
            $controls.RepositoryPath.Text = $state.Repository
            $controls.RepositoryPath.ToolTip = $state.Repository
            $controls.LoadContext.IsEnabled = $true
            Clear-PoeDesktopContext 'Load the selected repository and scope.'
        }
    }
    catch {
        $controls.ContextStatus.Text = 'Could not open the folder picker.'
    }
    finally {
        $dialog.Dispose()
    }
})

$controls.ScopePicker.add_SelectionChanged({
    if ($state.Repository) {
        Clear-PoeDesktopContext 'Scope changed. Load the selected scope.'
    }
})

$controls.FocusInput.add_TextChanged({
    if ($null -ne $state.Source) {
        Show-PoeDesktopBrief
    }
})

. (Join-Path $PSScriptRoot 'BackgroundReview.ps1')
$poll = [Windows.Threading.DispatcherTimer]::new()
$poll.Interval = [TimeSpan]::FromMilliseconds(75)

function Complete-PoeLoad {
    $pending = $state.Pending
    if ($null -eq $pending -or !$pending.Result.IsCompleted) { return }
    $poll.Stop()
    $state.Pending = $null
    try {
        $scope = [string]$controls.ScopePicker.SelectedItem.Tag
        $state.Source = Receive-PoeReviewRead $pending $state.Repository $scope
        if ($null -eq $state.Source) {
            Clear-PoeDesktopContext 'Selection changed. Refresh the review.'
            return
        }
        $controls.RevisionText.Text = $state.Source.Head
        $controls.DigestText.Text = $state.Source.Sha256
        Show-PoeDesktopBrief
    }
    catch {
        $message = switch -Wildcard ($_.Exception.Message) {
            'There are no changes*' { 'No tracked changes in this scope. Try Last commit.' }
            'Git review source exceeds*' { 'The change is too large. Stage a smaller selection for the 16 KiB review context.' }
            'Working tree review requires*' { 'Git filters are configured. Choose Staged changes or Last commit.' }
            'Last commit review requires*' { 'Last commit requires complete Git history without grafts. Choose Working tree or Staged changes.' }
            'Git is required*' { 'Git for Windows was not found on PATH.' }
            'Select the absolute root*' { 'Choose the root of a standard local Git checkout.' }
            default { 'Could not read this scope. Check the local repository and refresh.' }
        }
        Clear-PoeDesktopContext $message
    }
    finally {
        $controls.ScopePicker.IsEnabled = $controls.ChooseRepository.IsEnabled = $controls.LoadContext.IsEnabled = $true
    }
}
$poll.add_Tick({ Complete-PoeLoad })
$controls.LoadContext.add_Click({
    if ($null -ne $state.Pending) { return }
    Clear-PoeDesktopContext 'Loading local Git context…'
    try {
        $state.Pending = Start-PoeReviewRead $state.Repository ([string]$controls.ScopePicker.SelectedItem.Tag)
        $controls.ScopePicker.IsEnabled = $controls.ChooseRepository.IsEnabled = $controls.LoadContext.IsEnabled = $false
        $poll.Start()
    }
    catch { Clear-PoeDesktopContext 'Could not start the Git reader.' }
})
$window.add_Closed({
    $poll.Stop()
    if ($null -ne $state.Pending) {
        try { $state.Pending.Worker.Stop() }
        finally {
            $state.Pending.Worker.Dispose()
            $state.Pending = $null
        }
    }
})

if ($CheckLayout) {
    function Start-PoeReviewRead {
        param($Repository, $Scope)
        $worker = [PowerShell]::Create()
        $null = $worker.AddScript({
            [pscustomobject]@{ Head = 'fixture revision'; Scope = 'WorkingTree'; Patch = 'fixture patch'; Sha256 = 'a' * 64 }
        }.ToString())
        [pscustomobject]@{ Worker = $worker; Result = $worker.BeginInvoke(); Repository = $Repository; Scope = $Scope }
    }
    function New-PoeReviewBrief {
        param($Source, $Focus)
        [pscustomobject]@{
            Text = $Source.Patch + $Focus
            Checks = @('fixture observation')
            Blocked = $false
            Reason = ''
        }
    }

    $size = [Windows.Size]::new($window.MinWidth, $window.MinHeight)
    $window.Content.Measure($size)
    $window.Content.Arrange([Windows.Rect]::new($size))
    $window.Content.UpdateLayout()

    $state.Repository = 'Layout fixture'
    $controls.LoadContext.IsEnabled = $true
    $controls.LoadContext.RaiseEvent([Windows.RoutedEventArgs]::new([Windows.Controls.Primitives.ButtonBase]::ClickEvent))
    if ($controls.LoadContext.IsEnabled -or $controls.ScopePicker.IsEnabled -or
        $controls.ChooseRepository.IsEnabled -or !$state.Pending.Result.AsyncWaitHandle.WaitOne(10000)) {
        throw 'The window did not start the background read with selection locked.'
    }
    Complete-PoeLoad
    if (!$controls.LoadContext.IsEnabled -or !$controls.ScopePicker.IsEnabled -or
        !$controls.ChooseRepository.IsEnabled -or $controls.BriefText.Text -cne 'fixture patch' -or
        $controls.RevisionText.Text -cne 'fixture revision' -or
        $controls.DigestText.Text -cne ('a' * 64) -or
        $controls.CheckText.Text -cne 'fixture observation') {
        throw 'The layout did not render the fixture review.'
    }
    $controls.FocusInput.Text = ' with focus'
    if ($controls.BriefText.Text -cne 'fixture patch with focus') {
        throw 'The layout did not refresh the fixture review with the new focus.'
    }
    $controls.ScopePicker.SelectedIndex = 1
    if ($null -ne $state.Source -or $controls.BriefText.Text -ne '' -or
        $controls.RevisionText.Text -eq 'fixture revision' -or $controls.DigestText.Text -eq ('a' * 64)) {
        throw 'The layout retained fixture data after changing scope.'
    }

    'Poe Desktop layout check passed.'
    return
}

. (Join-Path $PSScriptRoot 'ReviewBrief.ps1')

try {
    $clients = @(Get-PoeDesktopClients)
    $controls.ClientText.Text = if ($clients.Count -gt 0) {
        $clients -join "`n"
    }
    else {
        'No supported CLI clients found.'
    }
}
catch {
    $controls.ClientText.Text = 'Could not check local CLI availability.'
}

[void]$window.ShowDialog()
