#Requires -Version 7.4
# Run on Windows with pwsh -NoProfile -NonInteractive -STA -File tests/Desktop/SessionUi.ps1.
# The fixture loads the same WPF controls without starting the sidecar or opening an interactive window.
. (Join-Path $PSScriptRoot '../../src/Poe.Desktop/Start-PoeDesktop.ps1') -CheckLayout

$roundtablePoll.Stop()
$sessionFixture = [pscustomobject]@{
    Requests = [Collections.Generic.List[System.Collections.IDictionary]]::new()
    Answers = [Collections.Generic.Queue[object]]::new()
    Reply = $null
    HostRunning = $false
    StdinClosed = $false
    Closed = $false
}
$window.add_Closed({ $sessionFixture.Closed = $true })
function Start-PoeRoundtableExchange {
    param([System.Collections.IDictionary]$Request)
    $sessionFixture.Requests.Add($Request)
    if (!$sessionFixture.Answers.Count) {
        throw "Unexpected fixture request: $($Request.op)"
    }
    $response = $sessionFixture.Answers.Dequeue()
    if ($Request.op -ne $response.Op) { throw "Expected $($response.Op), received $($Request.op)." }
    $sessionFixture.Reply = $response.Answer
}
function Receive-PoeRoundtableExchange {
    $response = $sessionFixture.Reply
    $sessionFixture.Reply = $null
    $response
}
function Test-PoeRoundtableHostRunning { $sessionFixture.HostRunning }
function Stop-PoeRoundtableHost { $sessionFixture.StdinClosed = $true }

function Click-SessionFixture {
    param($Button)
    $Button.RaiseEvent([Windows.RoutedEventArgs]::new([Windows.Controls.Primitives.ButtonBase]::ClickEvent))
}
function Stage-SessionReply {
    param([string]$Op, $Reply)
    $sessionFixture.Answers.Enqueue([pscustomobject]@{ Op = $Op; Answer = $Reply })
}
function Assert-SessionFixture {
    param([bool]$Condition, [string]$Failure)
    if (!$Condition) { throw $Failure }
}
function New-SessionFixturePreview {
    param([string[]]$Recipients = @('Claude Code / Reviewer A', 'Codex / Reviewer B'))
    [pscustomobject]@{ ok = $true; preview = [pscustomobject]@{
        digest = 'a' * 64
        context = $controls.BriefText.Text
        brief = 'Find incorrect behavior and missing tests.'
        recipients = $Recipients
        sharing = 'room-only-after-independent-assessments'
        turns = 5
        turnSeconds = 45
        deadlineMinutes = 10
        maxAttempts = 8
    } }
}
function New-SessionFixtureRoom {
    param([string]$State, [long]$Version, [string[]]$Actions, [object[]]$Messages = @(), [string]$Id = 'fixture-room',
        [string]$Reason = '')
    [pscustomobject]@{ ok = $true; room = [pscustomobject]@{
        id = $Id; title = 'Fixture review'; state = $State; version = $Version
        reason = $Reason; actions = $Actions; messages = $Messages
    } }
}
function New-SessionFixtureAgent {
    param([string]$Id, [string]$Provider, [bool]$Ready = $true, [bool]$Held = $false, [string]$Note = '', $Release = $null)
    [pscustomobject]@{ id = $Id; provider = $Provider; model = 'Fixture'; ready = $Ready
        reason = $(if ($Ready) { 'Ready' } else { 'Unknown' }); held = $Held; note = $Note; release = $Release }
}

$controls.ScopePicker.SelectedIndex = 0
Click-SessionFixture $controls.LoadContext
Assert-SessionFixture ($state.Pending.Result.AsyncWaitHandle.WaitOne(10000)) 'The session fixture could not load Git changes.'
Complete-PoeLoad
Assert-SessionFixture ($sessionFixture.Requests.Count -eq 0) 'Local review opened the sidecar.'

# A closed window's host can still be settling its turn. The new window waits and sends the same request again.
Stage-SessionReply status 'busy'
$controls.ReviewTabs.SelectedItem = $controls.RoundtableTab
Complete-PoeRoundtableRequest
Assert-SessionFixture ($roundtable.Request.Op -eq 'status' -and $roundtable.Request.RetryAt -gt 0 -and !$roundtable.Disconnected -and
    $controls.SessionStatus.Text -like 'Another Poe Desktop window is finishing a review turn*' -and
    !$controls.RefreshParticipants.IsEnabled) 'A busy host was reported as a failure or left the controls enabled.'
Complete-PoeRoundtableRequest
Assert-SessionFixture ($sessionFixture.Requests.Count -eq 1) 'The busy request was resent before the retry delay.'
$roundtable.Request.RetryAt = 1
Stage-SessionReply status ([pscustomobject]@{ ok = $true; agents = @(); history = @() })
Complete-PoeRoundtableRequest
Complete-PoeRoundtableRequest
Assert-SessionFixture ($sessionFixture.Requests.Count -eq 2 -and $roundtable.Loaded -and $null -eq $roundtable.Request -and
    $controls.SessionStatus.Text -notlike '*finishing*') 'The window did not reconnect after the busy host exited.'
Assert-SessionFixture ($sessionFixture.Requests[-1].op -eq 'status' -and
    !$controls.PreviewSession.IsEnabled -and $controls.ParticipantStatus.Text -like '*Live participants are disabled*' -and
    $controls.BriefText.Text.Contains('+debugger;')) 'The disabled roster blocked local review or enabled sharing.'

# The chooser can save only an executable path. It cannot promote a reviewer or send context.
$notices = @(
    [pscustomobject]@{ provider = 'Claude'; canEnroll = $true; note = 'Choose the installed client.' }
    [pscustomobject]@{ provider = 'Codex'; canEnroll = $false; note = 'Enrollment unavailable.' }
)
Stage-SessionReply status ([pscustomobject]@{ ok = $true; agents = @(); history = @(); providerNotices = $notices })
Click-SessionFixture $controls.RefreshParticipants
Complete-PoeRoundtableRequest
$rows = $controls.EnrollmentOptions.Children
Assert-SessionFixture ($rows.Count -eq 2 -and $rows[0].Children[0].Tag -ceq 'Claude' -and
    $rows[1].Children.Count -eq 1 -and $rows[1].Children[0].Text -like '*Enrollment unavailable*') 'Only a missing enrollment may be selected.'
$beforePick = $sessionFixture.Requests.Count
function Select-PoeReviewerExecutable { param($Provider) }
Click-SessionFixture $rows[0].Children[0]
Assert-SessionFixture ($sessionFixture.Requests.Count -eq $beforePick) 'Cancelling the file dialog contacted the host.'
function Select-PoeReviewerExecutable { param($Provider) 'C:\fixture\claude.exe' }
Stage-SessionReply enroll ([pscustomobject]@{ ok = $true; agents = @(); history = @(); providerNotices = @() })
Click-SessionFixture $rows[0].Children[0]
$selection = $sessionFixture.Requests[-1]
Assert-SessionFixture ($selection.Count -eq 3 -and $selection.op -ceq 'enroll' -and $selection.provider -ceq 'Claude' -and
    $selection.executable -ceq 'C:\fixture\claude.exe' -and !$controls.EnrollmentOptions.IsEnabled) 'Enrollment sent extra fields or allowed duplicate selection.'
Complete-PoeRoundtableRequest
Assert-SessionFixture (!$controls.PreviewSession.IsEnabled -and $controls.SessionStatus.Text -like '*No sign-in*') 'Recording a path implied readiness.'

$heldNote = "Held: Poe could not confirm how this reviewer's last turn ended, and will not send it again. Cancel any paused review that uses this reviewer."
Stage-SessionReply status ([pscustomobject]@{ ok = $true; history = @(); agents = @(
    New-SessionFixtureAgent claude 'Claude Code' -Ready $false -Held $true -Note $heldNote
    New-SessionFixtureAgent codex Codex
) })
Click-SessionFixture $controls.RefreshParticipants
Complete-PoeRoundtableRequest
$heldOption = $controls.Participants.Children[0]
Assert-SessionFixture (!$heldOption.IsEnabled -and $heldOption.Content.Text -ceq "Claude Code · Fixture`n$heldNote" -and
    [Windows.Automation.AutomationProperties]::GetName($heldOption) -ceq $heldOption.Content.Text -and
    $controls.Participants.Children[1].Content.Text -ceq 'Codex · Fixture' -and
    $controls.EnrollmentOptions.Children.Count -eq 0 -and
    $controls.ParticipantStatus.Text -like 'A reviewer is held*' -and !$controls.PreviewSession.IsEnabled) 'A held participant was selectable or shown without its explanation.'

# Each kind of hold offers one button, and its request names only the reviewer and the hold that was shown. A hold that no
# review recorded has an empty ID and version 0.
$heldRoom = '5d2f9c1e-0b77-4c53-9a6e-3f1f0b6a7d10'
foreach ($case in @(
    @{ Op = 'confirmSignIn'; Id = $heldRoom; Version = 7; Button = 'I have signed in to Claude'
        Label = 'Claude · Confirm after you have signed in outside Poe.*'
        Done = 'Your confirmation is saved. Poe has not checked the sign-in yet*' }
    @{ Op = 'releaseUsage'; Id = $heldRoom; Version = 8; Button = 'My Claude limit has reset'
        Label = "Claude · Choose this only after your plan's page shows that the limit has reset.*"
        Done = 'The hold for the usage limit is released. Poe cannot see the limit itself.*' }
    @{ Op = 'releaseUnknown'; Id = [guid]::Empty.ToString(); Version = 0; Button = 'Release Claude'
        Label = 'Claude · Poe has checked that the program is no longer running. Its last turn will not be sent again*'
        Done = 'The hold is released. Poe will not send the turn again.' }
)) {
    Stage-SessionReply status ([pscustomobject]@{ ok = $true; history = @(); agents = @(
        New-SessionFixtureAgent claude Claude -Ready $false -Held $true -Note 'Held: the host says why.' -Release ([pscustomobject]@{
            op = $case.Op; id = $case.Id; version = $case.Version })
        New-SessionFixtureAgent codex Codex
    ) })
    Click-SessionFixture $controls.RefreshParticipants
    Complete-PoeRoundtableRequest
    $rows = $controls.EnrollmentOptions.Children
    Assert-SessionFixture ($controls.Participants.Children.Count -eq 2 -and $rows.Count -eq 1 -and $controls.EnrollmentOptions.IsEnabled -and
        $rows[0].Children[0].Content -ceq $case.Button -and $rows[0].Children[1].Text -clike $case.Label -and
        "Claude · $([Windows.Automation.AutomationProperties]::GetHelpText($rows[0].Children[0]))" -ceq $rows[0].Children[1].Text) "A hold was shown without its $($case.Op) button."
    Stage-SessionReply $case.Op ([pscustomobject]@{ ok = $false; error = 'The request was refused.' })
    Click-SessionFixture $rows[0].Children[0]
    Complete-PoeRoundtableRequest
    Assert-SessionFixture ($controls.SessionStatus.Text -like 'The reviewer is still held. Choose Check availability*' -and
        !$controls.Participants.Children[0].IsEnabled) "A refused $($case.Op) gave no next step or freed the reviewer."
    Stage-SessionReply $case.Op ([pscustomobject]@{ ok = $true; history = @(); agents = @(
        New-SessionFixtureAgent claude Claude
        New-SessionFixtureAgent codex Codex
    ) })
    Click-SessionFixture $rows[0].Children[0]
    $confirmed = $sessionFixture.Requests[-1]
    Assert-SessionFixture ($confirmed.Count -eq 4 -and $confirmed.op -ceq $case.Op -and ($confirmed.agents -join ',') -ceq 'claude' -and
        $confirmed.id -ceq $case.Id -and $confirmed.version -eq $case.Version -and !$controls.EnrollmentOptions.IsEnabled) "$($case.Op) sent extra fields or could be repeated."
    Complete-PoeRoundtableRequest
    Assert-SessionFixture ($controls.EnrollmentOptions.Children.Count -eq 0 -and $controls.Participants.Children[0].IsEnabled -and
        $controls.SessionStatus.Text -clike $case.Done) "$($case.Op) still showed the hold or claimed something that Poe had not checked."
}

# Only a held reviewer with a release that the window knows gets a button.
$release = [pscustomobject]@{ op = 'releaseUnknown'; id = $heldRoom; version = 7 }
foreach ($agent in @(
    New-SessionFixtureAgent claude Claude -Ready $false -Held $true -Release ([pscustomobject]@{ op = 'cancel'; id = $heldRoom; version = 7 })
    New-SessionFixtureAgent claude Claude -Ready $false -Held $true -Release ([pscustomobject]@{ op = 'RELEASEUNKNOWN'; id = $heldRoom; version = 7 })
    New-SessionFixtureAgent claude Claude -Release $release
)) {
    Stage-SessionReply status ([pscustomobject]@{ ok = $true; history = @(); agents = @($agent) })
    Click-SessionFixture $controls.RefreshParticipants
    Complete-PoeRoundtableRequest
    Assert-SessionFixture ($controls.Participants.Children.Count -eq 1 -and $controls.EnrollmentOptions.Children.Count -eq 0) 'An unknown release, or one for a reviewer that is not held, got a button.'
}

$agents = @(
    New-SessionFixtureAgent claude 'Claude Code'
    New-SessionFixtureAgent codex Codex
)
Stage-SessionReply status ([pscustomobject]@{ ok = $true; agents = $agents; history = @() })
Click-SessionFixture $controls.RefreshParticipants
Complete-PoeRoundtableRequest
$controls.Participants.Children[0].IsChecked = $true
Assert-SessionFixture ($controls.PreviewSession.IsEnabled -and $controls.ParticipantStatus.Text -clike '*or one for a single review.') 'One participant could not preview a single review.'

Stage-SessionReply preview (New-SessionFixturePreview 'Claude Code / Reviewer A')
Click-SessionFixture $controls.PreviewSession
Complete-PoeRoundtableRequest
Assert-SessionFixture ($null -ne $roundtable.Preview -and $controls.ApprovalRecipients.Text -ceq 'Claude Code / Reviewer A' -and
    @($sessionFixture.Requests[-1].agents).Count -eq 1 -and !$controls.StartSession.IsEnabled) 'A single preview was refused or skipped explicit approval.'
# The recipients shown for approval must match the number selected.
$mismatch = try {
    Set-PoeRoundtablePreview (New-SessionFixturePreview).preview ([pscustomobject]@{ Generation = $roundtable.Generation; Body = @{ agents = @('claude') } })
    'accepted'
} catch { $_.Exception.Message }
Assert-SessionFixture ($mismatch -ceq 'The review preview could not be verified.') 'A preview with an unselected recipient was accepted.'
$controls.Participants.Children[1].IsChecked = $true
Assert-SessionFixture $controls.PreviewSession.IsEnabled 'The selected pair did not enable the sharing preview.'

Stage-SessionReply preview (New-SessionFixturePreview)
Click-SessionFixture $controls.PreviewSession
$controls.FocusInput.Text = 'Check fixture behavior'
Complete-PoeRoundtableRequest
Assert-SessionFixture ($controls.SessionApproval.Visibility -eq 'Collapsed' -and !$controls.StartSession.IsEnabled) 'A late preview survived a focus change.'

Stage-SessionReply preview (New-SessionFixturePreview)
Click-SessionFixture $controls.PreviewSession
Complete-PoeRoundtableRequest
Update-FixtureLayout
Assert-SessionFixture ($controls.ApprovalContext.ActualHeight -gt 0 -and
    $controls.ApprovalContext.Text -ceq $controls.BriefText.Text -and
    $controls.ApprovalRecipients.Text -like '*Claude Code*Codex*' -and
    $controls.ApprovalBrief.Text -ceq 'Find incorrect behavior and missing tests.' -and
    $controls.ApprovalLimits.Text -like '*5 turns*45s*10 min*8 attempts*' -and
    !$controls.ApproveSession.IsChecked -and !$controls.StartSession.IsEnabled) 'The consent view omitted context, recipients, limits or explicit approval.'
# A 1366 x 768 laptop at 125% with space reserved for the taskbar.
$laptop = [Windows.Window]::new()
$laptop.Width = 1200
$laptop.Height = 790
Set-PoeInitialWindowSize $laptop ([Windows.Rect]::new(0, 0, 1092, 566))
Assert-SessionFixture ($laptop.Width -eq 1092 -and $laptop.Height -eq 566 -and
    $window.MinWidth -le 1092 -and $window.MinHeight -le 566) 'Initial window exceeds the available laptop work area.'
$laptop.Close()
$viewport = $window.Content
Assert-SessionFixture ($viewport.ScrollableHeight -gt 0 -and $viewport.ScrollableWidth -gt 0) 'Compact window clipped the approval layout.'
$viewport.ScrollToBottom()
$viewport.ScrollToRightEnd()
$viewport.UpdateLayout()
$end = $controls.StartSession.TranslatePoint([Windows.Point]::new($controls.StartSession.ActualWidth, $controls.StartSession.ActualHeight), $viewport)
Assert-SessionFixture ($end.Y -gt 0 -and $end.Y -le $viewport.ViewportHeight + 1 -and
    $end.X -gt 0 -and $end.X -le $viewport.ViewportWidth + 1) 'The Start review action cannot be brought into view.'
$wide = [Windows.Size]::new(1280, 800)
$viewport.Measure($wide)
$viewport.Arrange([Windows.Rect]::new($wide))
$viewport.UpdateLayout()
Assert-SessionFixture ($viewport.ScrollableHeight -eq 0 -and $viewport.ScrollableWidth -eq 0 -and
    $viewport.Content.ActualHeight -ge 799 -and $viewport.Content.ActualWidth -ge 1279) 'Large window failed to use the available space.'
Update-FixtureLayout
$request = $sessionFixture.Requests[-1]
Assert-SessionFixture ($request.context -ceq $controls.BriefText.Text -and $request.scope -ceq 'WorkingTree' -and
    $request.focus -ceq 'Check fixture behavior' -and ($request.agents -join ',') -ceq 'claude,codex') 'The preview request differed from the visible selection.'
Click-SessionFixture $controls.StartSession
Assert-SessionFixture ($sessionFixture.Requests[-1].op -eq 'preview') 'The start button dispatched without consent.'
$controls.ApproveSession.IsChecked = $true
Assert-SessionFixture $controls.StartSession.IsEnabled 'Explicit checkbox approval did not enable the start button.'
$controls.FocusInput.Text = 'Updated focus'
Assert-SessionFixture (!$controls.StartSession.IsEnabled -and !$controls.ApproveSession.IsChecked -and
    !$controls.ApprovalContext.Text) 'Changing the brief retained the previous consent.'

Stage-SessionReply preview (New-SessionFixturePreview)
Click-SessionFixture $controls.PreviewSession
Complete-PoeRoundtableRequest
$controls.ApproveSession.IsChecked = $true
Stage-SessionReply start ([pscustomobject]@{ ok = $false; error = 'Snapshot changed. Refresh the changes.' })
Click-SessionFixture $controls.StartSession
Complete-PoeRoundtableRequest
Assert-SessionFixture (!$controls.StartSession.IsEnabled -and !$roundtable.Active -and
    $controls.SessionStatus.Text -like '*Snapshot changed*') 'A stale start request retained approval or armed dispatch.'

Stage-SessionReply preview (New-SessionFixturePreview)
Click-SessionFixture $controls.PreviewSession
Complete-PoeRoundtableRequest
$controls.ApproveSession.IsChecked = $true
Stage-SessionReply start (New-SessionFixtureRoom Running 1 @('step','pause','cancel'))
Click-SessionFixture $controls.StartSession
Assert-SessionFixture ($sessionFixture.Requests[-1].digest -ceq ('a' * 64)) 'Start did not use the approved digest.'
Complete-PoeRoundtableRequest

$assessment = [pscustomobject]@{ author = 'Claude Code'; kind = 'Assessment'; text = 'Inspect the fixture condition.'; disagreements = @() }
Assert-SessionFixture ($controls.SteerPanel.Visibility -eq 'Collapsed') 'A running review offered follow-up focus.'
Stage-SessionReply step (New-SessionFixtureRoom Running 2 @('step','pause','cancel') @($assessment))
Stage-SessionReply pause (New-SessionFixtureRoom Paused 3 @('resume','steer','cancel') @($assessment))
$roundtable.NextStep = 0
Complete-PoeRoundtableRequest
Click-SessionFixture $controls.PauseSession
Assert-SessionFixture ($roundtable.Queued -eq 'pause' -and $sessionFixture.Requests[-1].op -eq 'step') 'Pause raced with the in-flight turn.'
Complete-PoeRoundtableRequest
Assert-SessionFixture ($sessionFixture.Requests[-1].op -eq 'pause' -and $sessionFixture.Requests[-1].version -eq 2) 'Pause used the version from before the settled turn.'
Complete-PoeRoundtableRequest
Assert-SessionFixture ($controls.SessionMessageText.Text -like '*Claude Code*Assessment*Inspect the fixture condition*' -and
    !$roundtable.Active) 'The review did not show the attributed assessment after pausing.'
Update-FixtureLayout
Assert-SessionFixture ($controls.SteerPanel.Visibility -eq 'Visible' -and $controls.SteerNote.ActualHeight -gt 0 -and
    $controls.SteerNote.Text -like 'Every reviewer in this session receives your follow-up word for word*private history*') 'The follow-up panel did not explain who receives the text.'

Stage-SessionReply steer (New-SessionFixtureRoom Paused 4 @('resume','steer','cancel') @($assessment))
$controls.SteerText.Text = 'Check the boundary case'
Click-SessionFixture $controls.SteerSession
Complete-PoeRoundtableRequest
Assert-SessionFixture ($sessionFixture.Requests[-1].text -ceq 'Check the boundary case' -and
    !$controls.SteerText.Text -and !$roundtable.Active) 'Saving follow-up focus dispatched or retained the sent input.'
Stage-SessionReply resume (New-SessionFixtureRoom Running 5 @('step','pause','cancel') @($assessment))
Click-SessionFixture $controls.ResumeSession
Complete-PoeRoundtableRequest
Assert-SessionFixture $roundtable.Active 'The explicit resume did not re-arm stepping.'
Stage-SessionReply cancel (New-SessionFixtureRoom Cancelled 6 @() @($assessment))
Click-SessionFixture $controls.CancelSession
Complete-PoeRoundtableRequest
Assert-SessionFixture (!$roundtable.Active -and $controls.SessionStatus.Text -eq 'Cancelled') 'Cancel left dispatch armed.'

# The stopped review left a reviewer on hold. New review shows that and the release at once.
Stage-SessionReply status ([pscustomobject]@{ ok = $true; history = @(); agents = @(
    New-SessionFixtureAgent claude Claude -Ready $false -Held $true -Note 'Held: a turn stopped at a usage limit.' -Release ([pscustomobject]@{
        op = 'releaseUsage'; id = $heldRoom; version = 8 })
    New-SessionFixtureAgent codex Codex
) })
Click-SessionFixture $controls.NewSession
Assert-SessionFixture ($sessionFixture.Requests[-1].op -ceq 'status' -and !$controls.PreviewSession.IsEnabled) 'New review did not ask for the reviewers again.'
Complete-PoeRoundtableRequest
Assert-SessionFixture ($null -eq $roundtable.Room -and $controls.SessionSetup.Visibility -eq 'Visible' -and !$controls.Participants.Children[0].IsEnabled -and
    $controls.EnrollmentOptions.Children.Count -eq 1 -and $controls.EnrollmentOptions.IsEnabled) 'New review offered a held reviewer or hid its release.'
# Both reviewers were ticked for the last review. The one that is still available stays ticked.
Assert-SessionFixture (!$controls.Participants.Children[0].IsChecked -and $controls.Participants.Children[1].IsChecked -and
    $controls.PreviewSession.IsEnabled) 'New review forgot the chosen reviewer or kept a held one.'

$history = @([pscustomobject]@{ id = 'saved-room'; title = 'Saved review'; state = 'Paused' })
Stage-SessionReply status ([pscustomobject]@{ ok = $true; agents = @(); history = $history })
$controls.ReviewTabs.SelectedItem = $controls.HistoryTab
Complete-PoeRoundtableRequest
Update-FixtureLayout
$controls.SessionHistory.SelectedIndex = 0
$synthesis = [pscustomobject]@{
    author = 'Codex'; kind = 'Synthesis'; text = 'The boundary case needs coverage.'
    disagreements = @('Claude Code and Codex disagree on severity.')
}
Stage-SessionReply get (New-SessionFixtureRoom Paused 7 @('resume','cancel') @($assessment,$synthesis) 'saved-room')
Click-SessionFixture $controls.OpenSession
Complete-PoeRoundtableRequest
$roundtable.NextStep = 0
Complete-PoeRoundtableRequest
Assert-SessionFixture (!$roundtable.Active -and $sessionFixture.Requests[-1].op -ceq 'get' -and
    $sessionFixture.Requests[-1].id -ceq 'saved-room' -and $controls.ReviewTabs.SelectedItem -eq $controls.RoundtableTab -and
    $controls.SessionMessageText.Text -like '*Codex*Synthesis*Remaining disagreements*disagree on severity*') 'History did not reopen the attributed synthesis without dispatching.'

# Reasons are plain language. A code that reaches the window is never shown.
$unknown = "Claude's turn ended without a confirmed result, so this review stopped and that reviewer was held. Nothing in this review will be sent again. Only cancel is available."
foreach ($case in @(
    @{ Reason = 'peer.turnUnknown'; Actions = @('cancel'); Expected = 'Paused · Only cancel is available.' }
    @{ Reason = 'peer.hostStopped'; Actions = @('resume','steer','cancel'); Expected = 'Paused · Resume to continue, or cancel.' }
    @{ Reason = $unknown; Actions = @('cancel'); Expected = "Paused · $unknown" }
)) {
    Stage-SessionReply get (New-SessionFixtureRoom Paused 8 $case.Actions @($assessment) 'saved-room' -Reason $case.Reason)
    Click-SessionFixture $controls.OpenSession
    Complete-PoeRoundtableRequest
    Assert-SessionFixture ($controls.SessionStatus.Text -ceq $case.Expected -and $controls.SessionStatus.Text -notlike '*peer.*' -and
        ($controls.ResumeSession.Visibility -eq 'Visible') -eq ($case.Actions -contains 'resume')) "The window showed $($case.Reason) without plain language."
}

# Closing during a turn keeps the window until the turn settles and the host has stopped. Nothing new is sent.
Stage-SessionReply get (New-SessionFixtureRoom Paused 9 @('resume','steer','cancel') @($assessment) 'saved-room')
Click-SessionFixture $controls.OpenSession
Complete-PoeRoundtableRequest
Stage-SessionReply resume (New-SessionFixtureRoom Running 10 @('step','pause','cancel') @($assessment) 'saved-room')
Click-SessionFixture $controls.ResumeSession
Complete-PoeRoundtableRequest
Stage-SessionReply step (New-SessionFixtureRoom Running 11 @('step','pause','cancel') @($assessment,$synthesis) 'saved-room')
$roundtable.NextStep = 0
Complete-PoeRoundtableRequest
$sent = $sessionFixture.Requests.Count
$sessionFixture.HostRunning = $true
Assert-SessionFixture ($sessionFixture.Requests[-1].op -eq 'step' -and $null -ne $roundtable.Request) 'The close fixture did not start a turn.'
$window.Close()
Assert-SessionFixture (!$sessionFixture.Closed -and $roundtable.Closing -and !$roundtable.Active -and !$sessionFixture.StdinClosed -and
    $controls.SessionStatus.Text -ceq 'Finishing the current turn before closing. Nothing new will be sent.' -and
    !$controls.PauseSession.IsEnabled -and !$controls.CancelSession.IsEnabled) 'Closing during a turn did not wait for it or left controls enabled.'
Complete-PoeRoundtableRequest
$roundtable.NextStep = 0
Complete-PoeRoundtableRequest
Assert-SessionFixture ($sessionFixture.StdinClosed -and !$sessionFixture.Closed -and $sessionFixture.Requests.Count -eq $sent -and
    !$roundtable.Active -and $controls.SessionStatus.Text -ceq 'Saving the review before closing…') 'The window dispatched again or did not end host input after the turn settled.'
Complete-PoeRoundtableRequest
Assert-SessionFixture (!$sessionFixture.Closed) 'The window closed before the host stopped.'
$sessionFixture.HostRunning = $false
Complete-PoeRoundtableRequest
Assert-SessionFixture ($sessionFixture.Closed -and $sessionFixture.Requests.Count -eq $sent) 'The window did not close once the host stopped.'

# The busy retry is bounded. This reuses the closed fixture's state with a zero retry window.
$roundtable.Disconnected = $false
$roundtable.Closing = $false
$roundtableRetryMilliseconds = 0
Stage-SessionReply status 'busy'
Send-PoeRoundtableRequest @{ op = 'status' }
Complete-PoeRoundtableRequest
Assert-SessionFixture ($roundtable.Disconnected -and $null -eq $roundtable.Request -and
    $controls.SessionStatus.Text -like 'Another Poe Desktop window is still using private history*') 'A busy host was retried without a bound.'

'Poe Desktop session layout and interaction checks passed.'
