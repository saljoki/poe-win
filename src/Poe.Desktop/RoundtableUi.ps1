#Requires -Version 7.4

. (Join-Path $PSScriptRoot 'RoundtableTransport.ps1')

foreach ($name in @(
    'RoundtableTab', 'HistoryTab', 'SessionHeading', 'SessionStatus', 'NewSession', 'SessionSetup',
    'ParticipantStatus', 'Participants', 'RefreshParticipants', 'PreviewSession', 'SessionApproval',
    'ApprovalRecipients', 'ApprovalBrief', 'ApprovalLimits', 'ApprovalContext', 'ApproveSession',
    'BackToParticipants', 'StartSession', 'SessionResults', 'PauseSession', 'ResumeSession',
    'CancelSession', 'SteerPanel', 'SteerText', 'SteerSession', 'SessionMessages', 'SessionMessageText',
    'HistoryStatus', 'SessionHistory', 'RefreshHistory', 'OpenSession'
)) {
    $control = $window.FindName($name)
    if ($null -eq $control) { throw "Poe Desktop layout is missing the $name control." }
    $controls[$name] = $control
}

$roundtable = [pscustomobject]@{
    Process = $null
    Pending = $null
    ErrorDrain = $null
    Disconnected = $false
    Request = $null
    Loaded = $false
    Generation = 0
    Preview = $null
    Room = $null
    Active = $false
    NextStep = 0L
    Queued = ''
    Status = ''
    HistoryStatus = ''
}
$roundtablePoll = [Windows.Threading.DispatcherTimer]::new()
$roundtablePoll.Interval = [TimeSpan]::FromMilliseconds(100)

function Update-PoeRoundtable {
    $op = if ($null -ne $roundtable.Request) { $roundtable.Request.Op }
    $idle = !$op
    $room = $roundtable.Room
    $actions = if ($null -ne $room) { $room.actions }
    $controllable = $idle -or $op -eq 'step'
    $online = !$roundtable.Disconnected
    $setup = $null -eq $room -and $null -eq $roundtable.Preview
    $approval = $null -ne $roundtable.Preview
    $hasBrief = $null -ne $state.Source -and $controls.BriefText.Text.Length -gt 0

    $controls.SessionHeading.Text = if ($room) { [string]$room.title } else { 'Review session' }
    $controls.SessionSetup.Visibility = if ($setup) { 'Visible' } else { 'Collapsed' }
    $controls.SessionApproval.Visibility = if ($approval) { 'Visible' } else { 'Collapsed' }
    $controls.SessionResults.Visibility = if ($room) { 'Visible' } else { 'Collapsed' }
    $controls.NewSession.Visibility = $controls.SessionResults.Visibility
    $controls.NewSession.IsEnabled = $idle -and !$roundtable.Active

    $controls.Participants.IsEnabled = $idle -and $online
    $eligible = @($controls.Participants.Children | Where-Object IsEnabled -EQ $true)
    $participants = @($controls.Participants.Children | Where-Object { $_.IsEnabled -and $_.IsChecked })
    $controls.RefreshParticipants.IsEnabled = $idle -and $online
    $controls.PreviewSession.IsEnabled = $idle -and $online -and $setup -and $hasBrief -and $participants.Count -eq 2
    $controls.BackToParticipants.IsEnabled = $idle
    $controls.ApproveSession.IsEnabled = $idle -and $online
    $controls.StartSession.IsEnabled = $idle -and $online -and $approval -and $controls.ApproveSession.IsChecked

    $controls.PauseSession.Visibility = if ($actions -contains 'pause') { 'Visible' } else { 'Collapsed' }
    $controls.ResumeSession.Visibility = if ($actions -contains 'resume') { 'Visible' } else { 'Collapsed' }
    $controls.CancelSession.Visibility = if ($actions -contains 'cancel') { 'Visible' } else { 'Collapsed' }
    $controls.SteerPanel.Visibility = if ($actions -contains 'steer') { 'Visible' } else { 'Collapsed' }
    $controls.PauseSession.IsEnabled = $online -and $controllable -and !$roundtable.Queued
    $controls.CancelSession.IsEnabled = $online -and $controllable -and $roundtable.Queued -ne 'cancel'
    $controls.ResumeSession.IsEnabled = $online -and $idle
    $controls.SteerPanel.IsEnabled = $online -and $idle
    $controls.SteerSession.IsEnabled = ![string]::IsNullOrWhiteSpace($controls.SteerText.Text)

    $controls.OpenSession.IsEnabled = $idle -and $online -and !$roundtable.Active -and $null -ne $controls.SessionHistory.SelectedItem
    $controls.RefreshHistory.IsEnabled = $idle -and $online
    $controls.HistoryStatus.Text = $roundtable.HistoryStatus
    $controls.SessionStatus.Text = if ($roundtable.Status) { $roundtable.Status }
        elseif ($room) { (@([string]$room.state, [string]$room.reason) | Where-Object { $_ }) -join ' · ' }
        elseif ($approval) { 'Review the full brief and sharing terms before starting.' }
        elseif (!$hasBrief) { 'Load a Git scope to prepare a review brief.' }
        elseif ($eligible.Count -ge 2) { 'Choose two eligible participants to review this snapshot.' }
        else { '' }
}

function Clear-PoeRoundtableApproval {
    $roundtable.Preview = $null
    $controls.ApproveSession.IsChecked = $false
    $controls.ApprovalRecipients.Text = ''
    $controls.ApprovalBrief.Text = ''
    $controls.ApprovalLimits.Text = ''
    $controls.ApprovalContext.Clear()
}

function Reset-PoeRoundtableSelection {
    $roundtable.Generation++
    if ($null -ne $roundtable.Preview -or ($roundtable.Request -and $roundtable.Request.Op -eq 'preview')) {
        Clear-PoeRoundtableApproval
        $roundtable.Status = 'Selection changed. Review the updated sharing terms before starting.'
    }
    Update-PoeRoundtable
}

function Set-PoeRoundtableStatus {
    param($Response)

    Clear-PoeRoundtableApproval
    $selected = $controls.SessionHistory.SelectedItem
    $controls.SessionHistory.ItemsSource = @(foreach ($entry in $Response.history) {
        [pscustomobject]@{ id = [string]$entry.id; title = [string]$entry.title; state = [string]$entry.state }
    })
    if ($null -ne $selected) {
        $sameEntry = $controls.SessionHistory.Items | Where-Object id -CEQ $selected.id | Select-Object -First 1
        $controls.SessionHistory.SelectedItem = $sameEntry
    }
    $roundtable.HistoryStatus = if (!$Response.history.Count) { 'No saved reviews.' }
        elseif ($roundtable.Active) { 'A review is running. Return to Roundtable to manage it.' }
        else { 'Open a saved review to read its responses.' }

    $controls.Participants.Children.Clear()
    foreach ($agent in $Response.agents) {
        $option = [Windows.Controls.CheckBox]::new()
        $option.Tag = [string]$agent.id
        $option.Content = (@([string]$agent.provider, [string]$agent.model, [string]$agent.reason) | Where-Object { $_ }) -join ' · '
        $option.IsEnabled = $agent.ready -eq $true
        $option.Margin = [Windows.Thickness]::new(0,8,0,0)
        $option.add_Checked({ Reset-PoeRoundtableSelection })
        $option.add_Unchecked({ Reset-PoeRoundtableSelection })
        [void]$controls.Participants.Children.Add($option)
    }
    $ready = @($Response.agents | Where-Object ready -EQ $true).Count
    $controls.ParticipantStatus.Text = if (!$Response.agents.Count) {
        'Live participants are disabled in this build. You can still inspect Git changes and the review brief.'
    } elseif ($ready -lt 2) {
        'Two eligible participants are required. Check the status below. Local review is available.'
    } else {
        'Select two participants for independent assessments and peer replies.'
    }
    $roundtable.Loaded = $true
}

function Set-PoeRoundtablePreview {
    param($Preview, $Request)

    if ($Request.Generation -ne $roundtable.Generation) { return }
    if ($Preview.context -cne $controls.BriefText.Text -or $Preview.digest -cnotmatch '\A[0-9a-f]{64}\z' -or
        [string]::IsNullOrWhiteSpace($Preview.brief) -or [string]::IsNullOrWhiteSpace($Preview.sharing) -or
        $Preview.recipients.Count -ne 2 -or $Preview.turns -lt 1 -or $Preview.turnSeconds -lt 1 -or
        $Preview.deadlineMinutes -lt 1 -or $Preview.maxAttempts -lt $Preview.turns) {
        throw 'The review preview could not be verified.'
    }
    $controls.ApprovalRecipients.Text = $Preview.recipients -join "`n"
    $controls.ApprovalBrief.Text = [string]$Preview.brief
    $sharing = if ($Preview.sharing -ceq 'room-only-after-independent-assessments') {
        'Assessments are independent. Peer assessments are shared only within this review, during replies.'
    } else { [string]$Preview.sharing }
    $controls.ApprovalLimits.Text = "$sharing `n$($Preview.turns) turns · $($Preview.turnSeconds)s per turn · $($Preview.deadlineMinutes) min deadline · up to $($Preview.maxAttempts) attempts"
    $controls.ApprovalContext.Text = $Preview.context
    $controls.ApproveSession.IsChecked = $false
    $roundtable.Preview = $Preview
}

function Set-PoeRoundtableRoom {
    param($Room, [string]$Op)

    if ($null -eq $Room -or !$Room.id -or $Room.version -lt 1) { throw 'The review response is incomplete.' }
    $previous = $roundtable.Room
    $roundtable.Room = $Room
    $roundtable.Active = ($roundtable.Active -or $Op -in 'start','resume') -and
        $Room.state -eq 'Running' -and $Room.actions -contains 'step'
    if ($Op -eq 'get') { $roundtable.Active = $false }
    $roundtable.NextStep = [Environment]::TickCount64 + 750
    Clear-PoeRoundtableApproval

    if (!$previous -or $previous.id -ne $Room.id -or $previous.version -ne $Room.version) {
        $index = $controls.SessionMessages.SelectedIndex
        $latest = !$previous -or $previous.id -ne $Room.id -or $index -ge ($controls.SessionMessages.Items.Count - 1)
        $messages = @(foreach ($item in $Room.messages) {
            [pscustomobject]@{
                Label = "$($item.author) · $($item.kind)"
                Text = [string]$item.text
                Disagreements = [string[]]$item.disagreements
            }
        })
        $controls.SessionMessages.ItemsSource = $messages
        if ($messages.Count) {
            $controls.SessionMessages.SelectedIndex = if ($latest) { $messages.Count - 1 }
                else { [Math]::Max(0, [Math]::Min($index, $messages.Count - 1)) }
        } else {
            $controls.SessionMessageText.Text = 'Responses will appear here as participants finish.'
        }
    }
    if ($Op -in 'get','steer') { $controls.SteerText.Clear() }
    if ($Op -in 'get','start') { $controls.ReviewTabs.SelectedItem = $controls.RoundtableTab }
}

function Set-PoeRoundtableFailure {
    Close-PoeRoundtableExchange
    $roundtable.Request = $null
    $roundtable.Active = $false
    $roundtable.Queued = ''
    Clear-PoeRoundtableApproval
    $roundtable.Status = 'Review host unavailable. Local Git review is still available.'
    $roundtable.HistoryStatus = 'Private history is unavailable. Reopen Poe to reconnect.'
    $controls.ParticipantStatus.Text = 'Check the Poe Desktop installation and reopen the app.'
}

function Send-PoeRoundtableRequest {
    param([System.Collections.IDictionary]$Request, [string]$Status)

    if ($null -ne $roundtable.Request -or $roundtable.Disconnected) { return }
    $roundtable.Request = [pscustomobject]@{ Op = $Request.op; Generation = $roundtable.Generation }
    try {
        Start-PoeRoundtableExchange $Request
        if ($Request.op -eq 'status') {
            $roundtable.HistoryStatus = 'Reading local history…'
        }
        if ($Status) { $roundtable.Status = $Status }
    }
    catch { Set-PoeRoundtableFailure }
    Update-PoeRoundtable
}

function Invoke-PoeRoundtableAction {
    param([string]$Op)

    $room = $roundtable.Room
    if ($null -eq $room -or $room.actions -notcontains $Op -or $roundtable.Disconnected) { return }
    if ($null -ne $roundtable.Request) {
        if ($roundtable.Request.Op -eq 'step' -and $Op -in 'pause','cancel') {
            $roundtable.Queued = $Op
            $roundtable.Active = $false
            $roundtable.Status = if ($Op -eq 'pause') { 'Pausing after the current turn settles…' }
                else { 'Cancelling after the current turn settles…' }
            Update-PoeRoundtable
        }
        return
    }
    if ($Op -in 'pause','cancel') { $roundtable.Active = $false }
    $request = @{ op = $Op; id = $room.id; version = [long]$room.version }
    if ($Op -eq 'steer') {
        if ([string]::IsNullOrWhiteSpace($controls.SteerText.Text)) { return }
        $request.text = $controls.SteerText.Text
    }
    $status = switch ($Op) {
        'step' { 'Running · Waiting for the current turn…' }
        'pause' { 'Pausing the review…' }
        'resume' { 'Checking the saved review before resuming…' }
        'cancel' { 'Cancelling the review…' }
        'steer' { 'Saving follow-up focus…' }
    }
    Send-PoeRoundtableRequest $request $status
}

function Complete-PoeRoundtableRequest {
    if ($null -eq $roundtable.Request) {
        if ($roundtable.Active -and [Environment]::TickCount64 -ge $roundtable.NextStep) {
            Invoke-PoeRoundtableAction 'step'
        }
        return
    }
    try {
        $response = Receive-PoeRoundtableExchange
        if ($null -eq $response) { return }
        $request = $roundtable.Request
        $roundtable.Request = $null
        $roundtable.Pending = $null
        if ($request.Op -ne 'preview' -or $request.Generation -eq $roundtable.Generation) {
            $roundtable.Status = ''
        }
        if ($response.ok -eq $true) {
            switch ($request.Op) {
                'status' { Set-PoeRoundtableStatus $response }
                'preview' { Set-PoeRoundtablePreview $response.preview $request }
                default { Set-PoeRoundtableRoom $response.room $request.Op }
            }
        } else {
            $roundtable.Active = $false
            $roundtable.Status = [string]$response.error
            if ($request.Op -in 'preview','start') { Clear-PoeRoundtableApproval }
            if ($request.Op -in 'status','get') { $roundtable.HistoryStatus = $roundtable.Status }
        }
        if ($roundtable.Queued) {
            $operation = $roundtable.Queued
            $roundtable.Queued = ''
            Invoke-PoeRoundtableAction $operation
        }
    }
    catch { Set-PoeRoundtableFailure }
    Update-PoeRoundtable
}

$controls.PreviewSession.add_Click({
    if (!$controls.PreviewSession.IsEnabled) { return }
    $agents = @($controls.Participants.Children | Where-Object { $_.IsEnabled -and $_.IsChecked } | ForEach-Object Tag)
    Send-PoeRoundtableRequest @{
        op = 'preview'
        repository = $state.Repository
        scope = $state.Source.Scope
        focus = $controls.FocusInput.Text
        context = $controls.BriefText.Text
        agents = $agents
    } 'Checking the snapshot and participants…'
})
$controls.BackToParticipants.add_Click({
    Clear-PoeRoundtableApproval
    $roundtable.Status = ''
    Update-PoeRoundtable
})
$controls.ApproveSession.add_Checked({ Update-PoeRoundtable })
$controls.ApproveSession.add_Unchecked({ Update-PoeRoundtable })
$controls.StartSession.add_Click({
    if (!$controls.StartSession.IsEnabled) { return }
    Send-PoeRoundtableRequest @{ op = 'start'; digest = $roundtable.Preview.digest } 'Verifying the approved review…'
})
$controls.PauseSession.add_Click({ Invoke-PoeRoundtableAction 'pause' })
$controls.ResumeSession.add_Click({ Invoke-PoeRoundtableAction 'resume' })
$controls.CancelSession.add_Click({ Invoke-PoeRoundtableAction 'cancel' })
$controls.SteerSession.add_Click({ Invoke-PoeRoundtableAction 'steer' })
$controls.SteerText.add_TextChanged({ Update-PoeRoundtable })
$controls.SessionMessages.add_SelectionChanged({
    $entry = $controls.SessionMessages.SelectedItem
    $controls.SessionMessageText.Text = if ($entry) {
        @($entry.Label, '', $entry.Text
            if ($entry.Disagreements.Count) {
                ''
                'Remaining disagreements'
                $entry.Disagreements | ForEach-Object { "• $_" }
            }) -join "`n"
    } else { '' }
})
$controls.NewSession.add_Click({
    if (!$controls.NewSession.IsEnabled) { return }
    $roundtable.Room = $null
    $roundtable.Status = ''
    $controls.SessionMessages.ItemsSource = $null
    $controls.SteerText.Clear()
    Update-PoeRoundtable
})
$controls.RefreshParticipants.add_Click({ Send-PoeRoundtableRequest @{ op = 'status' } 'Checking availability…' })
$controls.RefreshHistory.add_Click({ Send-PoeRoundtableRequest @{ op = 'status' } })
$controls.SessionHistory.add_SelectionChanged({ Update-PoeRoundtable })
$controls.OpenSession.add_Click({
    if (!$controls.OpenSession.IsEnabled) { return }
    $roundtable.HistoryStatus = 'Opening saved review…'
    Send-PoeRoundtableRequest @{ op = 'get'; id = $controls.SessionHistory.SelectedItem.id }
})
$controls.ReviewTabs.add_SelectionChanged({
    param($sender, $eventArgs)
    if ($eventArgs.OriginalSource -ne $controls.ReviewTabs) { return }
    if ($sender.SelectedItem -eq $controls.HistoryTab -or
        ($sender.SelectedItem -eq $controls.RoundtableTab -and !$roundtable.Loaded)) {
        Send-PoeRoundtableRequest @{ op = 'status' }
    }
})
$roundtablePoll.add_Tick({ Complete-PoeRoundtableRequest })
$window.add_Closed({
    $roundtablePoll.Stop()
    Close-PoeRoundtableExchange
})
$roundtablePoll.Start()
Update-PoeRoundtable
