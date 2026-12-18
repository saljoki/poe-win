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

# WPF reports both the work area (excluding the taskbar) and the window size
# in device-independent units. Limit only the initial size, so a larger monitor
# can still use the entire window after a move or a maximize.
function Set-PoeInitialWindowSize {
    param([Windows.Window]$Target, [Windows.Rect]$WorkArea)
    $Target.Width = [Math]::Min($Target.Width, $WorkArea.Width)
    $Target.Height = [Math]::Min($Target.Height, $WorkArea.Height)
}
Set-PoeInitialWindowSize $window ([Windows.SystemParameters]::WorkArea)

$controls = @{}
foreach ($name in @(
    'ChooseRepository', 'RepositoryPath', 'ScopePicker', 'LoadContext', 'FocusInput',
    'ContextStatus', 'BriefText', 'BriefPlaceholder', 'RevisionText', 'DigestText', 'CheckText', 'ClientText',
    'Files', 'FileCount', 'FilePlaceholder', 'ReviewTabs', 'ChangesTab', 'BriefTab', 'DetailsTab',
    'EmptyState', 'EmptyHeading', 'EmptyDescription', 'ChangesPane', 'DiffText', 'FilePath', 'AddedText', 'RemovedText'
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

. (Join-Path $PSScriptRoot 'ReviewBrief.ps1')
. (Join-Path $PSScriptRoot 'ReviewDiff.ps1')
. (Join-Path $PSScriptRoot 'DesktopDiff.ps1')
. (Join-Path $PSScriptRoot 'RoundtableUi.ps1')

function Show-PoeDesktopEmpty {
    param([string]$Heading, [string]$Description)

    $controls.Files.ItemsSource = $null
    $controls.Files.Visibility = 'Collapsed'
    $controls.FileCount.Text = ''
    $controls.FilePlaceholder.Visibility = 'Visible'
    $controls.ChangesPane.Visibility = 'Collapsed'
    $controls.DiffText.Document = [Windows.Documents.FlowDocument]::new()
    $controls.FilePath.Text = ''
    $controls.FilePath.ToolTip = $null
    $controls.AddedText.Text = ''
    $controls.RemovedText.Text = ''
    $controls.EmptyHeading.Text = $Heading
    $controls.EmptyDescription.Text = $Description
    $controls.EmptyState.Visibility = 'Visible'
    $controls.BriefText.Visibility = 'Collapsed'
    $controls.BriefText.Text = ''
    $controls.BriefPlaceholder.Visibility = 'Visible'
    $controls.BriefPlaceholder.Text = $Description
    $controls.RevisionText.Text = '—'
    $controls.DigestText.Text = '—'
    $controls.CheckText.Text = $Description
    $controls.ContextStatus.Text = $Heading
    Reset-PoeRoundtableSelection
}

function Clear-PoeDesktopContext {
    param([string]$Heading, [string]$Description)

    $state.Source = $null
    $controls.LoadContext.Content = '_Load changes'
    Show-PoeDesktopEmpty $Heading $Description
}

function Set-PoeDesktopRepository {
    param([string]$Path)

    $switching = $state.Repository -and $state.Repository -cne $Path
    $state.Repository = $Path
    $controls.RepositoryPath.Text = $Path
    $controls.RepositoryPath.ToolTip = $Path
    $controls.LoadContext.IsEnabled = $true
    Clear-PoeDesktopContext 'Load changes' 'Choose a Git scope and load the selected repository.'
    # Clear the old snapshot first so TextChanged cannot rebuild a previous repository's brief.
    if ($switching) { $controls.FocusInput.Clear() }
}

function Show-PoeDesktopBrief {
    try {
        $brief = New-PoeReviewBrief -Source $state.Source -Focus $controls.FocusInput.Text
        if ($brief.Blocked) {
            Show-PoeDesktopEmpty 'Review blocked' $brief.Reason
            return
        }

        $controls.BriefText.Text = $brief.Text
        $controls.BriefPlaceholder.Visibility = 'Collapsed'
        $controls.BriefText.Visibility = 'Visible'
        $controls.RevisionText.Text = $state.Source.Head
        $controls.DigestText.Text = $state.Source.Sha256
        $controls.CheckText.Text = $brief.Checks -join "`n`n"

        # Focus only changes the brief. Retain the current file and scroll position.
        if ($null -eq $controls.Files.ItemsSource) {
            $files = @(ConvertTo-PoeDiffFiles $state.Source.Patch)
            if ($files.Count -eq 0) { throw 'The accepted patch has no diff files.' }
            $controls.FileCount.Text = [string]$files.Count
            $controls.FilePlaceholder.Visibility = 'Collapsed'
            $controls.Files.ItemsSource = $files
            $controls.Files.Visibility = 'Visible'
            $controls.Files.SelectedIndex = 0
        }
        $controls.ContextStatus.Text = "Snapshot loaded · $($controls.ScopePicker.SelectedItem.Content)"
        Reset-PoeRoundtableSelection
    }
    catch {
        Show-PoeDesktopEmpty 'Preview unavailable' 'Could not prepare the review context.'
    }
}

$controls.Files.add_SelectionChanged({
    $file = $controls.Files.SelectedItem
    if ($null -eq $file) { return }
    $controls.FilePath.Text = $file.Path
    $controls.FilePath.ToolTip = $file.Description
    $controls.AddedText.Text = "+$($file.Added)"
    $controls.RemovedText.Text = "−$($file.Removed)"
    $controls.DiffText.Document = New-PoeDiffDocument -File $file -View $controls.DiffText
    $controls.EmptyState.Visibility = 'Collapsed'
    $controls.ChangesPane.Visibility = 'Visible'
    $controls.ReviewTabs.SelectedItem = $controls.ChangesTab
    Resize-PoeDiffDocument $controls.DiffText
    $controls.DiffText.ScrollToHome()
})
$controls.DiffText.add_SizeChanged({ Resize-PoeDiffDocument $controls.DiffText })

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
            Set-PoeDesktopRepository $dialog.SelectedPath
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
        Clear-PoeDesktopContext 'Scope changed' 'Load changes to review the selected scope.'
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
            Clear-PoeDesktopContext 'Selection changed' 'Load changes to review the current source.'
            return
        }
        $controls.LoadContext.Content = '_Refresh'
        Show-PoeDesktopBrief
    }
    catch {
        $message = switch -Wildcard ($_.Exception.Message) {
            'There are no changes*' { 'Choose another Git scope or refresh after making changes.' }
            'Git review source exceeds*' { 'The change is too large. Stage a smaller selection for the 16 KiB review context.' }
            'Working tree review requires*' { 'Git filters are configured. Choose Staged changes or Last commit.' }
            'Last commit review requires*' { 'Last commit requires complete Git history without grafts. Choose Working tree or Staged changes.' }
            'Git is required*' { 'Git for Windows was not found on PATH.' }
            'Select the absolute root*' { 'Choose the root of a standard local Git checkout.' }
            default { 'Could not read this scope. Check the local repository and refresh.' }
        }
        $heading = if ($_.Exception.Message -like 'There are no changes*') { 'No tracked changes' } else { 'Unable to load changes' }
        Clear-PoeDesktopContext $heading $message
    }
    finally {
        $controls.ScopePicker.IsEnabled = $controls.ChooseRepository.IsEnabled = $controls.LoadContext.IsEnabled = $true
    }
}
$poll.add_Tick({ Complete-PoeLoad })
$controls.LoadContext.add_Click({
    if ($null -ne $state.Pending) { return }
    Clear-PoeDesktopContext 'Loading changes…' 'Reading the selected scope from local Git.'
    try {
        $state.Pending = Start-PoeReviewRead $state.Repository ([string]$controls.ScopePicker.SelectedItem.Tag)
        $controls.ScopePicker.IsEnabled = $controls.ChooseRepository.IsEnabled = $controls.LoadContext.IsEnabled = $false
        $poll.Start()
    }
    catch { Clear-PoeDesktopContext 'Unable to load changes' 'Could not start the Git reader.' }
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
            $patch = @'
diff --git a/src/example.ps1 b/src/example.ps1
--- a/src/example.ps1
+++ b/src/example.ps1
@@ -7,2 +7,2 @@
 context
-old line
+new line
diff --git a/tests/example.js b/tests/example.js
new file mode 100644
--- /dev/null
+++ b/tests/example.js
@@ -0,0 +1,2 @@
+debugger;
+LONG_LINE
'@.ReplaceLineEndings("`n").Replace('+new line', "+new line`r").Replace('LONG_LINE', 'x' * 400)
            $bytes = [Text.Encoding]::UTF8.GetBytes($patch)
            [pscustomobject]@{
                Head = 'b' * 40
                Scope = 'WorkingTree'
                Patch = $patch
                Sha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
            }
        }.ToString())
        [pscustomobject]@{ Worker = $worker; Result = $worker.BeginInvoke(); Repository = $Repository; Scope = $Scope }
    }

    function Update-FixtureLayout {
        $size = [Windows.Size]::new($window.MinWidth, $window.MinHeight)
        $window.Content.Measure($size)
        $window.Content.Arrange([Windows.Rect]::new($size))
        $window.Content.UpdateLayout()
    }

    Update-FixtureLayout
    if ($controls.LoadContext.IsEnabled -or $controls.EmptyState.Visibility -ne 'Visible' -or
        $controls.Files.Visibility -ne 'Collapsed') {
        throw 'The layout did not begin with the repository empty state.'
    }
    Set-PoeDesktopRepository 'Layout fixture'
    $controls.LoadContext.RaiseEvent([Windows.RoutedEventArgs]::new([Windows.Controls.Primitives.ButtonBase]::ClickEvent))
    if ($controls.LoadContext.IsEnabled -or $controls.ScopePicker.IsEnabled -or
        $controls.ChooseRepository.IsEnabled -or !$state.Pending.Result.AsyncWaitHandle.WaitOne(10000)) {
        throw 'The window did not start the background read with selection locked.'
    }
    Complete-PoeLoad
    Update-FixtureLayout
    if (!$controls.LoadContext.IsEnabled -or !$controls.ScopePicker.IsEnabled -or
        !$controls.ChooseRepository.IsEnabled -or $controls.Files.Items.Count -ne 2 -or
        $controls.Files.SelectedIndex -ne 0 -or $controls.FilePath.Text -cne 'src/example.ps1' -or
        $controls.AddedText.Text -cne '+1' -or $controls.RemovedText.Text -cne '−1' -or
        $controls.ChangesPane.Visibility -ne 'Visible') {
        throw 'The layout did not render the fixture file navigation and counts.'
    }
    $document = $controls.DiffText.Document
    $removed = $document.Blocks.LastBlock.PreviousBlock
    $added = $document.Blocks.LastBlock
    if ($removed.Background.Color.ToString() -cne '#FFFCECEE' -or $added.Background.Color.ToString() -cne '#FFEAF7EE' -or
        $removed.Inlines.LastInline.Text -cne '-old line' -or $added.Inlines.LastInline.Text -cne '+new line␍') {
        throw 'The layout did not render both change lines with their expected colors and carriage return marker.'
    }
    $controls.Files.SelectedIndex = 1
    Update-FixtureLayout
    if ($controls.FilePath.Text -cne 'tests/example.js' -or
        $controls.DiffText.Document.PageWidth -le $controls.DiffText.ActualWidth) {
        throw 'The file navigator did not open the second file with a horizontally scrollable diff.'
    }
    $controls.ReviewTabs.SelectedItem = $controls.BriefTab
    Update-FixtureLayout
    $expected = New-PoeReviewBrief -Source $state.Source
    if ($controls.BriefText.Visibility -ne 'Visible' -or $controls.BriefText.Text -cne $expected.Text) {
        throw 'The brief tab did not display the exact fixture brief.'
    }
    $controls.FocusInput.Text = 'Check the example'
    $focused = New-PoeReviewBrief -Source $state.Source -Focus 'Check the example'
    if ($controls.BriefText.Text -cne $focused.Text -or $controls.Files.SelectedIndex -ne 1 -or
        $controls.ReviewTabs.SelectedItem -ne $controls.BriefTab) {
        throw 'Editing the focus did not update the brief while preserving navigation.'
    }
    $controls.LoadContext.RaiseEvent([Windows.RoutedEventArgs]::new([Windows.Controls.Primitives.ButtonBase]::ClickEvent))
    if (!$state.Pending.Result.AsyncWaitHandle.WaitOne(10000)) { throw 'Refresh did not complete.' }
    Complete-PoeLoad
    if ($controls.FocusInput.Text -cne 'Check the example' -or $controls.BriefText.Text -cne $focused.Text) {
        throw 'Refreshing the same repository lost the review focus.'
    }
    $controls.ReviewTabs.SelectedItem = $controls.DetailsTab
    Update-FixtureLayout
    if ($controls.RevisionText.Text -cne $state.Source.Head -or $controls.DigestText.Text -cne $state.Source.Sha256 -or
        $controls.CheckText.Text -notlike '*tests/example.js:1 *debugger statement*') {
        throw 'The details tab did not show the fixture revision, digest and check.'
    }
    $controls.FocusInput.Text = 'ghp_' + ('z' * 22)
    if ($controls.BriefText.Text -cne '' -or $controls.Files.Items.Count -ne 0 -or
        $controls.ChangesPane.Visibility -ne 'Collapsed' -or $controls.RevisionText.Text -cne '—' -or
        $controls.DigestText.Text -cne '—' -or $controls.EmptyHeading.Text -cne 'Review blocked') {
        throw 'The layout retained fixture data after refusing the new focus.'
    }
    $controls.FocusInput.Text = ''
    if ($controls.Files.Items.Count -ne 2 -or $controls.BriefText.Text -cne $expected.Text) {
        throw 'The layout did not recover after the blocked focus was removed.'
    }
    $controls.ScopePicker.SelectedIndex = 1
    if ($null -ne $state.Source -or $controls.Files.Items.Count -ne 0 -or $controls.BriefText.Text -cne '' -or
        $controls.EmptyHeading.Text -cne 'Scope changed' -or $controls.DigestText.Text -cne '—') {
        throw 'The layout retained fixture data after changing scope.'
    }

    $controls.ReviewTabs.SelectedItem = $controls.DetailsTab
    Clear-PoeDesktopContext 'Unable to load changes' 'Check the local repository and refresh.'
    if ($controls.CheckText.Text -cne 'Check the local repository and refresh.' -or
        $controls.ReviewTabs.SelectedItem -ne $controls.DetailsTab) {
        throw 'A failed refresh hid recovery instructions on Details.'
    }
    $controls.FocusInput.Text = 'Only for the first repository'
    Set-PoeDesktopRepository 'Another repository'
    if ($controls.FocusInput.Text -or $controls.BriefText.Text -or $null -ne $state.Source) {
        throw 'Switching repositories retained the previous review context.'
    }

    $roundtablePoll.Stop()
    'Poe Desktop layout check passed.'
    return
}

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
