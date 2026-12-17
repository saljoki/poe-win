#Requires -Version 7.4
# Run on Windows with pwsh -NoProfile -NonInteractive -STA -File tests/Desktop/SessionUi.ps1.
# The fixture loads the same WPF controls without starting the sidecar or opening an interactive window.
. (Join-Path $PSScriptRoot '../../src/Poe.Desktop/Start-PoeDesktop.ps1') -CheckLayout

$roundtablePoll.Stop()
$sessionFixture = [pscustomobject]@{
    Requests = [Collections.Generic.List[System.Collections.IDictionary]]::new()
    Answers = [Collections.Generic.Queue[object]]::new()
    Reply = $null
}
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
    [pscustomobject]@{ ok = $true; preview = [pscustomobject]@{
        digest = 'a' * 64
        context = $controls.BriefText.Text
        brief = 'Find incorrect behavior and missing tests.'
        recipients = @('Claude Code / Reviewer A', 'Codex / Reviewer B')
        sharing = 'room-only-after-independent-assessments'
        turns = 5
        turnSeconds = 45
        deadlineMinutes = 10
        maxAttempts = 8
    } }
}
function New-SessionFixtureRoom {
    param([string]$State, [long]$Version, [string[]]$Actions, [object[]]$Messages = @(), [string]$Id = 'fixture-room')
    [pscustomobject]@{ ok = $true; room = [pscustomobject]@{
        id = $Id; title = 'Fixture review'; state = $State; version = $Version
        reason = ''; actions = $Actions; messages = $Messages
    } }
}

$controls.ScopePicker.SelectedIndex = 0
Click-SessionFixture $controls.LoadContext
Assert-SessionFixture ($state.Pending.Result.AsyncWaitHandle.WaitOne(10000)) 'The session fixture could not load Git changes.'
Complete-PoeLoad
Assert-SessionFixture ($sessionFixture.Requests.Count -eq 0) 'Local review opened the sidecar.'

Stage-SessionReply status ([pscustomobject]@{ ok = $true; agents = @(); history = @() })
$controls.ReviewTabs.SelectedItem = $controls.RoundtableTab
Complete-PoeRoundtableRequest
Assert-SessionFixture ($sessionFixture.Requests[-1].op -eq 'status' -and
    !$controls.PreviewSession.IsEnabled -and $controls.ParticipantStatus.Text -like '*Live participants are disabled*' -and
    $controls.BriefText.Text.Contains('+debugger;')) 'The disabled roster blocked local review or enabled sharing.'

$agents = @(
    [pscustomobject]@{ id = 'claude'; provider = 'Claude Code'; model = 'Fixture'; ready = $true; reason = '' }
    [pscustomobject]@{ id = 'codex'; provider = 'Codex'; model = 'Fixture'; ready = $true; reason = '' }
)
Stage-SessionReply status ([pscustomobject]@{ ok = $true; agents = $agents; history = @() })
Click-SessionFixture $controls.RefreshParticipants
Complete-PoeRoundtableRequest
$controls.Participants.Children[0].IsChecked = $true
Assert-SessionFixture (!$controls.PreviewSession.IsEnabled) 'One participant was sufficient to preview sharing.'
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

'Poe Desktop session layout and interaction checks passed.'
