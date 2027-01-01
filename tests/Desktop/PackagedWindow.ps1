#Requires -Version 7.4
# Drives the installed Desktop window with a real disposable Git change, under the caller's account and policy.
# Window 1 is the installed window, transport and production host, with nothing replaced. Windows 2 to 5 replace the
# installed send function, Start-PoeRoundtableExchange, which starts the host, serialises each request and sets up
# the write and the read. The replacement starts a staged copy of the separately built fixture host and its
# stand-ins; its other lines match the installed function, but the installed send path is not exercised there. The
# window's controls, Send-PoeRoundtableRequest, Receive-PoeRoundtableExchange, response handling and closing stay
# installed. Window 2 reviews with stand-in reviewers and Window 3 reopens the saved review with none. Window 4 loses
# its host during a turn, and Window 5 shows the reviewer that is held because of it and releases it. Windows are
# built with -CheckLayout and never shown, and a click is refused unless a person could make it. Nothing is added to
# the installed folder or the production history.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackageDirectory,
    [Parameter(Mandatory)][string]$FixtureHost,
    [switch]$UnregisteredStore
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if (!$IsWindows -or [Threading.Thread]::CurrentThread.GetApartmentState() -ne [Threading.ApartmentState]::STA) {
    throw 'Run the packaged window drill on Windows with pwsh -STA.'
}
if ($env:PSExecutionPolicyPreference -cne 'RemoteSigned' -or (Get-ExecutionPolicy) -ne 'RemoteSigned') {
    throw 'Run the packaged window drill under the RemoteSigned client default, as PackageUser.ps1 does.'
}
$package = (Resolve-Path -LiteralPath $PackageDirectory).ProviderPath
$fixture = Get-Item -LiteralPath $FixtureHost
if ($fixture.Name -cne 'Poe.Desktop.Host.Tests.exe') { throw 'Expected the separately built test host.' }
$root = [IO.Directory]::CreateTempSubdirectory('Poe desktop window ')
$harness = $root.CreateSubdirectory('harness').FullName
$rooms = $root.CreateSubdirectory('rooms').FullName
$repo = $root.CreateSubdirectory('project with spaces').FullName
$focus = 'Check both boundaries'

function Assert-Window([bool]$Condition, [string]$Label) {
    if (!$Condition) { throw "Packaged window drill failed at $Label." }
    "PASS $Label"
}
function Invoke-RepoGit {
    & git -C $repo -c commit.gpgsign=false -c user.name=Fixture -c user.email=fixture@example.invalid @args
    if ($LASTEXITCODE) { throw 'Disposable Git setup failed.' }
}
function Get-RepoFingerprint {
    foreach ($item in Get-ChildItem -LiteralPath $repo -Recurse -Force) {
        if ($item.PSIsContainer) { "D $($item.FullName)" }
        else { "F $($item.FullName) $($item.Length) $((Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash)" }
    }
}
function Get-Launches {
    $log = Join-Path $rooms 'launches.txt'
    if (![IO.File]::Exists($log)) { return 0 }
    # Share writes so reading never blocks a stand-in that is appending its launch.
    $reader = [IO.StreamReader]::new([IO.FileStream]::new($log, 'Open', 'Read', 'ReadWrite'))
    try { @($reader.ReadToEnd().Split("`n", [StringSplitOptions]::RemoveEmptyEntries)).Count }
    finally { $reader.Dispose() }
}

# The helpers below run inside a window's scope and use its controls and functions. Start-PoeDesktop.ps1 sets
# variables such as $focused and $expected in that scope, so the drill's own names differ.
$openWindow = {
    param([string]$Mode)
    . (Join-Path $package 'Start-PoeDesktop.ps1') -CheckLayout
    # -CheckLayout reads a fixed patch. Restore the installed Git reader for Load changes.
    . (Join-Path $package 'BackgroundReview.ps1')
    $closed = [pscustomobject]@{ Value = $false }
    $window.add_Closed({ $closed.Value = $true })
    if ($Mode) {
        $fixtureMode = $Mode
        # Replaces the installed send function: the fixture host in place of the production host, with the same
        # request serialisation, write and read setup. Receiving, retries and closing stay installed.
        function Start-PoeRoundtableExchange {
            param([System.Collections.IDictionary]$Request)
            if ($null -ne $roundtable.Pending) { throw 'A review request is already in progress.' }
            if ($roundtable.Disconnected) { throw 'The review host has disconnected.' }
            if ($null -eq $roundtable.Process) {
                $info = [Diagnostics.ProcessStartInfo]::new((Join-Path $harness $fixture.Name))
                $info.WorkingDirectory = $harness
                foreach ($argument in '--fixture-session', $rooms, $fixtureMode) { $info.ArgumentList.Add($argument) }
                $info.Environment['POE_DESKTOP_PWSH'] = Join-Path $PSHOME 'pwsh.exe'
                $info.UseShellExecute = $false
                $info.CreateNoWindow = $true
                $info.RedirectStandardInput = $info.RedirectStandardOutput = $info.RedirectStandardError = $true
                $info.StandardInputEncoding = $info.StandardOutputEncoding = [Text.UTF8Encoding]::new($false, $true)
                $process = [Diagnostics.Process]::Start($info)
                $roundtable.Process = $process
                $process.StandardInput.NewLine = "`n"
                $process.StandardInput.AutoFlush = $true
                $roundtable.ErrorDrain = $process.StandardError.BaseStream.CopyToAsync([IO.Stream]::Null)
            }
            $process = $roundtable.Process
            $roundtable.Pending = [pscustomobject]@{
                Write = $process.StandardInput.WriteLineAsync((ConvertTo-Json -InputObject $Request -Compress -Depth 5))
                Read = $process.StandardOutput.ReadLineAsync()
                Deadline = [Environment]::TickCount64 + $(if ($Request.op -eq 'step') { 105000 } else { 65000 })
            }
        }
    }
}
function Invoke-WindowClick($Button) {
    # Only what a person could click: an enabled button that is visible, with every container above it visible
    # and on the selected tab.
    if (!$Button.IsEnabled) { throw "Refused a click on the disabled button $($Button.Name)." }
    for ($node = $Button; $null -ne $node -and $node -isnot [Windows.Window]; $node = [Windows.LogicalTreeHelper]::GetParent($node)) {
        if ($node -is [Windows.UIElement] -and $node.Visibility -ne [Windows.Visibility]::Visible) { throw "Refused a click on the hidden button $($Button.Name)." }
        if ($node -is [Windows.Controls.TabItem] -and !$node.IsSelected) { throw "Refused a click on $($Button.Name) in a tab that is not selected." }
    }
    $Button.RaiseEvent([Windows.RoutedEventArgs]::new([Windows.Controls.Primitives.ButtonBase]::ClickEvent))
}
function Wait-Roundtable([scriptblock]$Until, [string]$Label, [int]$Seconds = 120) {
    $deadline = [Environment]::TickCount64 + $Seconds * 1000
    while ($true) {
        Complete-PoeRoundtableRequest
        if (& $Until) { return }
        if ([Environment]::TickCount64 -gt $deadline) { throw "Timed out waiting for $Label. Window status: $($controls.SessionStatus.Text)" }
        Start-Sleep -Milliseconds 50
    }
}
function Close-Window {
    # The window waits for its host to settle and exit before it closes.
    $window.Close()
    Wait-Roundtable { $closed.Value } 'the window to close after its host stops' 30
}
function Get-DiffLine([string]$Prefix) {
    @($controls.DiffText.Document.Blocks | Where-Object { $_.Inlines.LastInline.Text.StartsWith($Prefix, [StringComparison]::Ordinal) })
}
function Import-WindowChange {
    Set-PoeDesktopRepository $repo
    $controls.ScopePicker.SelectedIndex = 1
    Invoke-WindowClick $controls.LoadContext
    if ($null -eq $state.Pending -or !$state.Pending.Result.AsyncWaitHandle.WaitOne(30000)) { throw 'The window did not read Git.' }
    Complete-PoeLoad
    if ($null -eq $state.Source) { throw "The window did not load the staged change: $($controls.ContextStatus.Text)" }
    $hunks = @(Get-DiffLine '@@ ')
    $added = @(Get-DiffLine '+return y <= 8;')
    Assert-Window ($controls.Files.Items.Count -eq 1 -and $controls.FileCount.Text -ceq '1' -and $controls.FilePath.Text -ceq 'limit.cs' -and
        $controls.AddedText.Text -ceq '+2' -and $controls.RemovedText.Text -ceq "$([char]0x2212)2" -and $hunks.Count -eq 2 -and
        $hunks[0].Inlines.LastInline.Text -ceq '@@ -1,4 +1,4 @@' -and $hunks[1].Inlines.LastInline.Text -clike '@@ -9,4 +9,4 @@*' -and
        $hunks[1].Background.Color.ToString() -ceq '#FFEDF3FF' -and $added.Count -eq 1 -and
        $added[0].Background.Color.ToString() -ceq '#FFEAF7EE' -and $added[0].Inlines.FirstInline.Text -cmatch ' 12 +\z' -and
        @(Get-DiffLine '+return x <= 16;').Count -eq 1 -and !@(Get-DiffLine '+// UNSTAGED').Count) 'installed window renders the real staged change as two hunks with line numbers'
    Assert-Window ($controls.BriefText.Text -ceq $stagedBrief -and $controls.RevisionText.Text -ceq $stagedSource.Head -and
        $controls.DigestText.Text -ceq $stagedSource.Sha256 -and $controls.BriefText.Text -cnotmatch 'UNSTAGED|UNTRACKED|fixture-secret') 'installed window brief and details match the reader and exclude unstaged and untracked content'
    $controls.FocusInput.Text = $focus
    Assert-Window ($controls.BriefText.Text -ceq $focusedBrief) 'review focus updates the outgoing brief'
}

try {
    Copy-Item -LiteralPath $fixture.FullName -Destination $harness
    foreach ($name in 'Capture.ps1', 'ReviewSource.ps1', 'ReviewBrief.ps1') {
        Copy-Item -LiteralPath (Join-Path $package $name) -Destination $harness
    }
    Invoke-RepoGit init -q
    Invoke-RepoGit config core.autocrlf false
    $file = Join-Path $repo 'limit.cs'
    $lines = @('return x < 16;') + (2..11 | ForEach-Object { "// note $_" }) + @('return y < 8;')
    [IO.File]::WriteAllText($file, ($lines -join "`n") + "`n")
    Invoke-RepoGit add -- limit.cs
    Invoke-RepoGit commit -qm 'Baseline'
    $lines[0] = 'return x <= 16;'
    $lines[11] = 'return y <= 8;'
    [IO.File]::WriteAllText($file, ($lines -join "`n") + "`n")
    Invoke-RepoGit add -- limit.cs
    [IO.File]::AppendAllText($file, "// UNSTAGED`n")
    [IO.File]::WriteAllText((Join-Path $repo 'private.txt'), 'UNTRACKED fixture-secret')
    $before = @(Get-RepoFingerprint)
    . (Join-Path $package 'ReviewSource.ps1')
    . (Join-Path $package 'ReviewBrief.ps1')
    $stagedSource = Get-PoeReviewSource -Repository $repo -Scope Staged
    $stagedBrief = (New-PoeReviewBrief -Source $stagedSource).Text
    $focusedBrief = (New-PoeReviewBrief -Source $stagedSource -Focus $focus).Text

    $enrollment = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'PoeDesktop\Providers\claude.json'
    if (Test-Path -LiteralPath $enrollment) { throw 'Expected a fresh hosted test account.' }
    # Unregistered MSIX must fail closed on the production transport. Git and test-only windows still work.
    if ($UnregisteredStore) {
        & {
            . $openWindow ''
            Import-WindowChange
            $controls.ReviewTabs.SelectedItem = $controls.RoundtableTab
            Wait-Roundtable { $null -eq $roundtable.Request } 'refusing a missing Store identity'
            Assert-Window ($roundtable.Disconnected -and !$roundtable.Loaded -and !$controls.PreviewSession.IsEnabled -and
                $controls.BriefText.Text -ceq $focusedBrief) 'unregistered host refused with local Git brief intact'
            Close-Window
        }
    } else {
    # Window 1: the installed transport and production host, unchanged.
    & {
        . $openWindow ''
        Import-WindowChange
        $controls.ReviewTabs.SelectedItem = $controls.RoundtableTab
        Wait-Roundtable { $null -eq $roundtable.Request } 'the production host status'
        $hostId = $roundtable.Process.Id
        Assert-Window ($roundtable.Loaded -and !$roundtable.Disconnected -and $controls.Participants.Children.Count -eq 0 -and
            $controls.ParticipantStatus.Text -ceq 'Live participants are disabled in this build. You can still inspect Git changes and the review brief.' -and
            !$controls.PreviewSession.IsEnabled -and $controls.BriefText.Text -ceq $focusedBrief) 'installed window and production host offer no participants and keep local review'
        Assert-Window ($controls.EnrollmentOptions.Children.Count -eq 2) 'production host reports both missing enrollments separately'
        # Replace only the file dialog. A text file named claude.exe cannot run and confers no authority.
        $exampleCli = Join-Path $root.FullName 'claude.exe'
        [IO.File]::WriteAllText($exampleCli, 'inert fixture')
        function Select-PoeReviewerExecutable { param($Provider) $exampleCli }
        $choice = $controls.EnrollmentOptions.Children[0].Children[0]
        Assert-Window ($choice.Tag -ceq 'Claude') 'file picker names the intended reviewer'
        Invoke-WindowClick $choice
        Wait-Roundtable { $null -eq $roundtable.Request } 'saving a private enrollment'
        $saved = Get-Content -Raw -LiteralPath $enrollment | ConvertFrom-Json
        Assert-Window ($saved.executable -ceq $exampleCli -and $null -eq $saved.authorization -and
            $saved.modelId -ceq 'client-default' -and !$controls.PreviewSession.IsEnabled) 'saving a client grants no authority'
        $digest = (Get-FileHash -LiteralPath $enrollment).Hash
        Send-PoeRoundtableRequest @{ op = 'enroll'; provider = 'Claude'; executable = $exampleCli }
        Wait-Roundtable { $null -eq $roundtable.Request } 'refusing replacement'
        Assert-Window ($controls.SessionStatus.Text -like '*refused*' -and (Get-FileHash -LiteralPath $enrollment).Hash -ceq $digest) 'duplicate enrollment refused'
        $controls.ReviewTabs.SelectedItem = $controls.HistoryTab
        Wait-Roundtable { $null -eq $roundtable.Request } 'the production history'
        Assert-Window ($controls.SessionHistory.Items.Count -eq 0 -and $controls.HistoryStatus.Text -ceq 'No saved reviews.') 'production history is empty through the window'
        Close-Window
        Assert-Window ($null -eq (Get-Process -Id $hostId -ErrorAction SilentlyContinue)) 'closing the window stops the production host'
    }

    & {
        . $openWindow ''
        $controls.ReviewTabs.SelectedItem = $controls.RoundtableTab
        Wait-Roundtable { $null -eq $roundtable.Request } 'status after enrollment'
        $choices = $controls.Participants.Children
        Assert-Window ($choices.Count -eq 1 -and !$choices[0].IsEnabled -and
            $choices[0].Content.Text -like 'Claude*' -and !$controls.PreviewSession.IsEnabled) 'restarted production host refuses unqualified selection'
        $corrected = Join-Path $root.FullName 'corrected' 'claude.exe'
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($corrected))
        [IO.File]::WriteAllText($corrected, 'inert replacement')
        function Select-PoeReviewerExecutable { param($Provider) $corrected }
        $choice = $controls.EnrollmentOptions.Children[0].Children[0]
        Assert-Window ($choice.Tag -ceq 'Claude') 'an unapproved selection can be corrected after restart'
        Invoke-WindowClick $choice
        Wait-Roundtable { $null -eq $roundtable.Request } 'correcting the unapproved path'
        $saved = Get-Content -Raw -LiteralPath $enrollment | ConvertFrom-Json
        Assert-Window ($saved.executable -ceq $corrected -and $null -eq $saved.authorization -and
            !$controls.PreviewSession.IsEnabled) 'correcting the executable grants no authority'
        Close-Window
    }
    # Owner authorization, even an expired one, makes the path ineligible for UI changes.
    $saved = Get-Content -Raw -LiteralPath $enrollment | ConvertFrom-Json
    $saved.authorization = [ordered]@{
        family = 'Claude'; termsRevision = 'fixture'; overageOff = $true; plans = @('max')
        decidedUtc = '2025-01-01T00:00:00Z'; recheckUtc = '2025-01-02T00:00:00Z'
    }
    [IO.File]::WriteAllText($enrollment, ($saved | ConvertTo-Json -Compress -Depth 5))
    & {
        . $openWindow ''
        $controls.ReviewTabs.SelectedItem = $controls.RoundtableTab
        Wait-Roundtable { $null -eq $roundtable.Request } 'an enrollment with an owner decision'
        $choices = $controls.EnrollmentOptions.Children
        Assert-Window ($controls.Participants.Children.Count -eq 1 -and $choices.Count -eq 1 -and
            $choices[0].Children[0].Tag -ceq 'Codex') 'no Locate action replaces an owner decision'
        $beforeGrant = (Get-FileHash -LiteralPath $enrollment).Hash
        Send-PoeRoundtableRequest @{ op = 'enroll'; provider = 'Claude'; executable = (Join-Path $root.FullName 'claude.exe') }
        Wait-Roundtable { $null -eq $roundtable.Request } 'refusing replacement of an owner decision'
        Assert-Window ($controls.SessionStatus.Text -like '*refused*' -and
            (Get-FileHash -LiteralPath $enrollment).Hash -ceq $beforeGrant) 'host preserves the owner decision'
        Close-Window
    }
    Remove-Item -LiteralPath $enrollment
    }
    # Window 2: the fixture host and its stand-ins through the window's own controls.
    & {
        . $openWindow 'normal'
        Import-WindowChange
        $controls.ReviewTabs.SelectedItem = $controls.RoundtableTab
        Wait-Roundtable { $null -eq $roundtable.Request } 'the fixture host status'
        $options = @($controls.Participants.Children)
        Assert-Window ($options.Count -eq 2 -and @($options | Where-Object IsEnabled).Count -eq 2 -and
            $controls.ParticipantStatus.Text -ceq 'Select two participants for independent assessments and peer replies, or one for a single review.') 'two stand-in reviewers are offered'
        foreach ($option in $options) { $option.IsChecked = $true }
        Invoke-WindowClick $controls.PreviewSession
        Wait-Roundtable { $null -eq $roundtable.Request } 'the sharing preview'
        Assert-Window ($null -ne $roundtable.Preview -and $controls.SessionApproval.Visibility -eq 'Visible' -and
            $controls.ApprovalContext.Text -ceq $focusedBrief -and $controls.ApprovalRecipients.Text -clike '*Claude*fixture-model*' -and
            $controls.ApprovalRecipients.Text -clike '*Codex*fixture-model*' -and
            $controls.ApprovalLimits.Text -clike '*5 turns*45s per turn*10 min deadline*8 attempts*' -and
            !$controls.StartSession.IsEnabled) 'consent view shows the exact brief, both recipients and limits before approval'
        $refusal = try { Invoke-WindowClick $controls.StartSession; '' } catch { $_.Exception.Message }
        Assert-Window ($refusal -ceq 'Refused a click on the disabled button StartSession.' -and $null -eq $roundtable.Request -and
            $null -eq $roundtable.Room -and (Get-Launches) -eq 0) 'the drill cannot click Start review before approval, and nothing is sent'
        $controls.ApproveSession.IsChecked = $true
        Invoke-WindowClick $controls.StartSession
        Wait-Roundtable { $null -eq $roundtable.Request } 'the start'
        Assert-Window ($roundtable.Room.state -ceq 'Running' -and $roundtable.Active) 'explicit approval starts the review'
        Wait-Roundtable { $null -ne $roundtable.Request -and $roundtable.Request.Op -ceq 'step' } 'the first turn'
        Invoke-WindowClick $controls.PauseSession
        Assert-Window ($roundtable.Queued -ceq 'pause' -and !$roundtable.Active) 'pause waits for the turn in flight'
        Wait-Roundtable { $null -eq $roundtable.Request -and !$roundtable.Queued -and $roundtable.Room.state -ceq 'Paused' } 'the pause'
        Assert-Window ($controls.SessionMessages.Items.Count -eq 1 -and $controls.SessionMessages.Items[0].Label -clike 'Claude*Assessment' -and
            $controls.SteerPanel.Visibility -eq 'Visible' -and (Get-Launches) -eq 1) 'first assessment attributed and paused before the next reviewer'
        $controls.SteerText.Text = 'Explain the precise boundary.'
        Invoke-WindowClick $controls.SteerSession
        Wait-Roundtable { $null -eq $roundtable.Request } 'the follow-up'
        Assert-Window ($roundtable.Room.messages.Count -eq 2 -and [string]$roundtable.Room.messages[1].kind -ceq 'Follow-up' -and
            !$controls.SteerText.Text -and !$roundtable.Active) 'follow-up saved through the window without dispatch'
        Invoke-WindowClick $controls.ResumeSession
        Wait-Roundtable { $null -eq $roundtable.Request -and !$roundtable.Active -and $roundtable.Room.state -cne 'Running' } 'the review to finish' 300
        $kinds = @($roundtable.Room.messages | ForEach-Object { [string]$_.kind }) -join ','
        $labels = @($controls.SessionMessages.Items | ForEach-Object Label)
        Assert-Window ($roundtable.Room.state -ceq 'Completed' -and $kinds -ceq 'Assessment,Follow-up,Assessment,Peer reply,Peer reply,Synthesis' -and
            $labels.Count -eq 6 -and $labels[0] -clike 'Claude*Assessment' -and $labels[2] -clike 'Codex*Assessment' -and
            $controls.SessionStatus.Text -clike 'Completed*All scheduled turns have finished.' -and (Get-Launches) -eq 5) 'two independent assessments, follow-up, peer replies and synthesis through the window'
        $controls.SessionMessages.SelectedIndex = 0
        Assert-Window ($controls.SessionMessageText.Text -clike '*limit.cs:1 accepts the excluded upper bound 16.*Remaining disagreements*Confirm whether zero is valid.*') 'remaining disagreement shown under the first assessment'
        $controls.SessionMessages.SelectedIndex = 3
        Assert-Window ($controls.SessionMessageText.Text -clike '*Peer reply*Check the regression with x equal to 16.*') 'peer reply shown'
        $controls.SessionMessages.SelectedIndex = 5
        Assert-Window ($controls.SessionMessageText.Text -clike '*Synthesis*Restore the exclusive bound and test 16.*') 'synthesis shown'
        Close-Window
    }

    # Window 3: a restart with no reviewers reopens the saved review without launching anything.
    & {
        . $openWindow 'history'
        $controls.ReviewTabs.SelectedItem = $controls.HistoryTab
        Wait-Roundtable { $null -eq $roundtable.Request } 'the saved history'
        Assert-Window ($controls.SessionHistory.Items.Count -eq 1 -and $controls.SessionHistory.Items[0].state -ceq 'Completed' -and
            $controls.Participants.Children.Count -eq 0) 'saved review listed after a restart with no reviewers'
        $controls.SessionHistory.SelectedIndex = 0
        Invoke-WindowClick $controls.OpenSession
        Wait-Roundtable { $null -eq $roundtable.Request } 'the saved review'
        $labels = @($controls.SessionMessages.Items | ForEach-Object Label)
        Assert-Window ($labels.Count -eq 6 -and $labels[5] -clike '*Synthesis' -and !$roundtable.Active -and
            $controls.ReviewTabs.SelectedItem -eq $controls.RoundtableTab -and
            $controls.SessionStatus.Text -clike 'Completed*All scheduled turns have finished.' -and (Get-Launches) -eq 5) 'history reopens the synthesis without launching a reviewer'
        Close-Window
    }

    # Windows 4 and 5 use a private history of their own, so the hold cannot affect the review above.
    $heldRooms = $root.CreateSubdirectory('held rooms').FullName
    # Window 4: the host and its stand-in are killed during the first turn.
    & {
        $rooms = $heldRooms
        . $openWindow 'gated'
        Import-WindowChange
        $controls.ReviewTabs.SelectedItem = $controls.RoundtableTab
        Wait-Roundtable { $null -eq $roundtable.Request } 'the fixture host status'
        foreach ($option in @($controls.Participants.Children)) { $option.IsChecked = $true }
        Invoke-WindowClick $controls.PreviewSession
        Wait-Roundtable { $null -eq $roundtable.Request } 'the sharing preview'
        $controls.ApproveSession.IsChecked = $true
        Invoke-WindowClick $controls.StartSession
        Wait-Roundtable { (Get-Launches) -eq 1 } 'the first turn to reach its stand-in' 60
        $lost = $roundtable.Process
        $lost.Kill($true)
        if (!$lost.WaitForExit(10000)) { throw 'The fixture host did not stop.' }
        Wait-Roundtable { $null -eq $roundtable.Request } 'the window to notice that its host is gone' 30
        Assert-Window ($roundtable.Disconnected -and !$roundtable.Active -and
            $controls.SessionStatus.Text -ceq 'Review host unavailable. Local Git review is still available.' -and
            !$controls.PauseSession.IsEnabled -and !$controls.CancelSession.IsEnabled -and !$controls.NewSession.IsEnabled -and
            $controls.BriefText.Text -ceq $focusedBrief -and (Get-Launches) -eq 1) 'a host lost during a turn is reported, sends nothing more and keeps local review'
        Close-Window
    }

    # Window 5: the reviewer whose turn never settled is held until the owner releases it. The other one can still work alone.
    & {
        $rooms = $heldRooms
        . $openWindow 'normal'
        Import-WindowChange
        $controls.ReviewTabs.SelectedItem = $controls.RoundtableTab
        Wait-Roundtable { $null -eq $roundtable.Request } 'the status after the lost turn'
        # Windows can list the stand-in for a moment after it was ended with its host. Ask again until the host has confirmed that it is gone.
        for ($i = 0; $i -lt 100 -and !$controls.EnrollmentOptions.Children.Count; $i++) {
            Start-Sleep -Milliseconds 100
            Invoke-WindowClick $controls.RefreshParticipants
            Wait-Roundtable { $null -eq $roundtable.Request } 'the status after the lost turn'
        }
        $held = @($controls.Participants.Children | Where-Object { $_.Content.Text -clike 'Claude*' })
        $free = @($controls.Participants.Children | Where-Object { $_.Content.Text -clike 'Codex*' })
        Assert-Window ($held.Count -eq 1 -and $free.Count -eq 1 -and !$held[0].IsEnabled -and $free[0].IsEnabled -and
            $held[0].Content.Text -clike "*Held: Poe could not confirm how this reviewer's last turn ended, and will not send it again. Poe has checked that this reviewer's program is no longer running. You can release it below. Cancel any paused review that uses this reviewer. Local Git review stays available." -and
            $controls.EnrollmentOptions.Children.Count -eq 1 -and $controls.EnrollmentOptions.Children[0].Children[0].Content -ceq 'Release Claude' -and
            [Windows.Automation.AutomationProperties]::GetName($held[0]) -ceq $held[0].Content.Text -and $free[0].Content.Text -cnotmatch 'Held' -and
            $controls.ParticipantStatus.Text -ceq 'A reviewer is held. Its note below explains why and what you can do. Local review is available.') 'held reviewer shown with its reason, next step and release, the other one still offered'
        $held[0].IsChecked = $true
        Assert-Window (!$controls.PreviewSession.IsEnabled) 'a held reviewer cannot be sent a review'
        $held[0].IsChecked = $false

        $controls.ReviewTabs.SelectedItem = $controls.HistoryTab
        Wait-Roundtable { $null -eq $roundtable.Request } 'the history after the lost turn'
        Assert-Window ($controls.SessionHistory.Items.Count -eq 1 -and $controls.SessionHistory.Items[0].state -ceq 'Paused') 'the interrupted review is saved as paused'
        $controls.SessionHistory.SelectedIndex = 0
        Invoke-WindowClick $controls.OpenSession
        Wait-Roundtable { $null -eq $roundtable.Request } 'the interrupted review'
        Assert-Window ($controls.SessionStatus.Text -clike "Paused*Claude's turn ended without a confirmed result, so this review stopped and that reviewer was held. Nothing in this review will be sent again. Only cancel is available." -and
            $controls.ResumeSession.Visibility -eq 'Collapsed' -and $controls.PauseSession.Visibility -eq 'Collapsed' -and
            $controls.SteerPanel.Visibility -eq 'Collapsed' -and $controls.SessionMessages.Items.Count -eq 0 -and
            !$roundtable.Active -and (Get-Launches) -eq 1) 'the interrupted review offers only cancel and replays nothing'
        Invoke-WindowClick $controls.CancelSession
        Wait-Roundtable { $null -eq $roundtable.Request } 'the cancel'
        Assert-Window ($controls.SessionStatus.Text -clike 'Cancelled*Nothing more will be sent.' -and
            $controls.CancelSession.Visibility -eq 'Collapsed') 'the interrupted review is cancelled through the window'

        Invoke-WindowClick $controls.NewSession
        Wait-Roundtable { $null -eq $roundtable.Request } 'the status after the cancel'
        $held = @($controls.Participants.Children | Where-Object { $_.Content.Text -clike 'Claude*' })
        $free = @($controls.Participants.Children | Where-Object { $_.Content.Text -clike 'Codex*' })
        Assert-Window ($held.Count -eq 1 -and !$held[0].IsEnabled -and $held[0].Content.Text -clike '*Held: *' -and $free.Count -eq 1 -and $free[0].IsEnabled) 'cancelling the review does not release the held reviewer'
        $free[0].IsChecked = $true
        Invoke-WindowClick $controls.PreviewSession
        Wait-Roundtable { $null -eq $roundtable.Request } 'the single review preview'
        Assert-Window ($controls.ApprovalRecipients.Text -clike 'Codex*' -and $controls.ApprovalRecipients.Text -cnotmatch 'Claude' -and
            $controls.ApprovalLimits.Text -clike '*no independent second opinion*2 turns*') 'consent for the other reviewer alone names no one else'
        $controls.ApproveSession.IsChecked = $true
        Invoke-WindowClick $controls.StartSession
        Wait-Roundtable { $null -eq $roundtable.Request -and !$roundtable.Active -and $null -ne $roundtable.Room -and $roundtable.Room.state -cne 'Running' } 'the single review to finish' 200
        $labels = @($controls.SessionMessages.Items | ForEach-Object Label)
        $launches = [IO.File]::ReadAllText((Join-Path $rooms 'launches.txt'))
        Assert-Window ($roundtable.Room.state -ceq 'Completed' -and $labels.Count -eq 2 -and $labels[0] -clike 'Codex*Assessment' -and
            $labels[1] -clike 'Codex*Final review' -and
            $launches -ceq "Claude InitialAssessment`nCodex InitialAssessment`nCodex Synthesis`n") 'the other reviewer completes a review alone and the lost turn is never sent again'

        Invoke-WindowClick $controls.NewSession
        Wait-Roundtable { $null -eq $roundtable.Request } 'the status after the single review'
        Invoke-WindowClick $controls.EnrollmentOptions.Children[0].Children[0]
        Wait-Roundtable { $null -eq $roundtable.Request } 'the release'
        $freed = @($controls.Participants.Children | Where-Object { $_.Content.Text -clike 'Claude*' })
        Assert-Window ($controls.SessionStatus.Text -ceq 'The hold is released. Poe will not send the turn again.' -and
            $controls.EnrollmentOptions.Children.Count -eq 0 -and $freed.Count -eq 1 -and $freed[0].IsEnabled -and
            $freed[0].Content.Text -cnotmatch 'Held' -and (Get-Launches) -eq 3) 'the released reviewer can be chosen again, and the release starts nothing'
        Close-Window
    }
    Assert-Window ((Compare-Object $before @(Get-RepoFingerprint) -SyncWindow 0 | Measure-Object).Count -eq 0) 'the window review changed no file in the repository, including .git'
} finally {
    # Stop any host or stand-in this drill started if a check failed before its window closed.
    foreach ($process in @(Get-Process -ErrorAction SilentlyContinue)) {
        $image = try { [string]$process.Path } catch { '' }
        if ($image -and ($image.StartsWith("$harness\", [StringComparison]::OrdinalIgnoreCase) -or
                $image.StartsWith("$package\", [StringComparison]::OrdinalIgnoreCase))) {
            try { $process.Kill($true); $null = $process.WaitForExit(10000) } catch { }
        }
    }
    Remove-Item -LiteralPath $root.FullName -Recurse -Force
}
