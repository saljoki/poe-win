#Requires -Version 7.4

. (Join-Path $PSScriptRoot 'RoundtableTransport.ps1')

foreach ($name in @(
    'RoundtableTab', 'HistoryTab', 'SessionHeading', 'SessionStatus', 'NewSession', 'SessionSetup',
    'ParticipantStatus', 'Participants', 'EnrollmentOptions', 'RefreshParticipants', 'PreviewSession', 'SessionApproval',
    'ApprovalRecipients', 'ApprovalBrief', 'ApprovalLimits', 'ApprovalContext', 'ApproveSession',
    'BackToParticipants', 'StartSession', 'SessionResults', 'PauseSession', 'ResumeSession',
    'CancelSession', 'SteerPanel', 'SteerText', 'SteerSession', 'SteerNote', 'SessionMessages', 'SessionMessageText',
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
    Closing = $false
    CloseBy = 0L
}
# A host that is still settling a closed window's turn answers busy. Reconnect within the longest turn and recapture.
$roundtableRetryMilliseconds = 120000
$roundtablePoll = [Windows.Threading.DispatcherTimer]::new()
$roundtablePoll.Interval = [TimeSpan]::FromMilliseconds(100)

function Update-PoeRoundtable {
    $op = if ($null -ne $roundtable.Request) { $roundtable.Request.Op }
    $idle = !$op
    $room = $roundtable.Room
    $actions = if ($null -ne $room) { $room.actions }
    $controllable = $idle -or $op -eq 'step'
    $online = !$roundtable.Disconnected -and !$roundtable.Closing
    $setup = $null -eq $room -and $null -eq $roundtable.Preview
    $approval = $null -ne $roundtable.Preview
    $hasBrief = $null -ne $state.Source -and $controls.BriefText.Text.Length -gt 0

    $controls.SessionHeading.Text = if ($room) { [string]$room.title } else { 'Review session' }
    $controls.SessionSetup.Visibility = if ($setup) { 'Visible' } else { 'Collapsed' }
    $controls.SessionApproval.Visibility = if ($approval) { 'Visible' } else { 'Collapsed' }
    $controls.SessionResults.Visibility = if ($room) { 'Visible' } else { 'Collapsed' }
    $controls.NewSession.Visibility = $controls.SessionResults.Visibility
    $controls.NewSession.IsEnabled = $idle -and $online -and !$roundtable.Active

    $controls.Participants.IsEnabled = $idle -and $online
    $controls.EnrollmentOptions.IsEnabled = $idle -and $online -and $setup -and !$roundtable.Active
    $eligible = @($controls.Participants.Children | Where-Object IsEnabled -EQ $true)
    $participants = @($controls.Participants.Children | Where-Object { $_.IsEnabled -and $_.IsChecked })
    $controls.RefreshParticipants.IsEnabled = $idle -and $online
    $controls.PreviewSession.IsEnabled = $idle -and $online -and $setup -and $hasBrief -and $participants.Count -in 1, 2
    $controls.BackToParticipants.IsEnabled = $idle -and !$roundtable.Closing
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
        elseif ($room) { (@([string]$room.state, (Get-PoeRoundtableReason $room)) | Where-Object { $_ }) -join ' · ' }
        elseif ($approval) { 'Review the full brief and sharing terms before starting.' }
        elseif (!$hasBrief) { 'Load a Git scope to prepare a review brief.' }
        elseif ($eligible.Count -ge 2) { 'Choose one or two participants to review this snapshot.' }
        elseif ($eligible.Count) { 'Select the available participant to review this snapshot.' }
        else { '' }
}

function Get-PoeRoundtableReason {
    param($Room)

    $reason = [string]$Room.reason
    # The host sends plain text. Never show an internal reason code if one arrives anyway.
    if ($reason -cmatch '\A[a-z][A-Za-z]*\.[A-Za-z_.]+\z') {
        $reason = if ($Room.actions -contains 'resume') { 'Resume to continue, or cancel.' }
            elseif ($Room.actions -contains 'cancel') { 'Only cancel is available.' }
            else { '' }
    }
    $reason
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

function Select-PoeReviewerExecutable {
    param([string]$Provider)
    $name = if ($Provider -ceq 'Claude') { 'claude.exe' } else { 'codex.exe' }
    $picker = [Microsoft.Win32.OpenFileDialog]::new()
    $picker.Title = "Locate $name on this PC"
    $picker.Filter = "$name|$name"
    $picker.CheckFileExists = $true
    $picker.DereferenceLinks = $false
    if ($picker.ShowDialog($window) -eq $true) { $picker.FileName }
}

function Set-PoeEnrollmentOptions {
    param($Response)
    $panel = $controls.EnrollmentOptions
    $panel.Children.Clear()
    $hasNotices = if ($Response -is [System.Dynamic.ExpandoObject]) { $Response.ContainsKey('providerNotices') }
        else { $null -ne $Response.PSObject.Properties['providerNotices'] }
    if (!$hasNotices) { return }
    foreach ($notice in $Response.providerNotices) {
        if ($notice.provider -cnotin 'Claude','Codex') { continue }
        $row = [Windows.Controls.DockPanel]::new()
        $row.Margin = [Windows.Thickness]::new(0,12,0,0)
        if ($notice.canEnroll -eq $true) {
            $choose = [Windows.Controls.Button]::new()
            $choose.Style = $window.FindResource('Action')
            $choose.Tag = [string]$notice.provider
            $choose.Content = 'Locate ' + $choose.Tag + '…'
            $choose.Margin = [Windows.Thickness]::new(14,0,0,0)
            [Windows.Controls.DockPanel]::SetDock($choose, 'Right')
            $choose.add_Click({
                $provider = [string]$this.Tag
                $path = Select-PoeReviewerExecutable $provider
                if ($path) {
                    # Never send an approval, account identity, secret or Git context when locating a client.
                    Send-PoeRoundtableRequest @{ op = 'enroll'; provider = $provider; executable = $path } 'Saving the local path…'
                }
            })
            [void]$row.Children.Add($choose)
        }
        $label = [Windows.Controls.TextBlock]::new()
        $label.TextWrapping = 'Wrap'
        $label.Text = [string]$notice.provider + ' · ' + [string]$notice.note
        [void]$row.Children.Add($label)
        [void]$panel.Children.Add($row)
    }
}

function Add-PoeHoldRelease {
    param($Agent)

    $hold = $Agent.release
    $provider = [string]$Agent.provider
    # Only a release that this window can explain gets a button.
    $button, $explanation = switch -CaseSensitive ([string]$hold.op) {
        'confirmSignIn' { "I have signed in to $provider", 'Confirm after you have signed in outside Poe. Poe checks the sign-in before it sends a turn.' }
        'releaseUsage' { "My $provider limit has reset", "Choose this only after your plan's page shows that the limit has reset. Poe takes the moment you choose it as the time of the reset." }
        'releaseUnknown' { "Release $provider", 'Poe has checked that the program is no longer running. Its last turn will not be sent again, but it may have used part of your plan.' }
    }
    if (!$button) { return }
    $row = [Windows.Controls.DockPanel]::new()
    $row.Margin = [Windows.Thickness]::new(0,12,0,0)
    $confirm = [Windows.Controls.Button]::new()
    $confirm.Style = $window.FindResource('Action')
    # The host releases only the hold shown here, for this reviewer.
    $confirm.Tag = @{ op = [string]$hold.op; agents = @([string]$Agent.id); id = [string]$hold.id; version = [long]$hold.version }
    $confirm.Content = $button
    # The click acts at once, so a screen reader says with the button what it does.
    [Windows.Automation.AutomationProperties]::SetHelpText($confirm, $explanation)
    $confirm.Margin = [Windows.Thickness]::new(14,0,0,0)
    [Windows.Controls.DockPanel]::SetDock($confirm, 'Right')
    $confirm.add_Click({ Send-PoeRoundtableRequest $this.Tag 'Releasing the hold…' })
    [void]$row.Children.Add($confirm)
    $label = [Windows.Controls.TextBlock]::new()
    $label.TextWrapping = 'Wrap'
    $label.Text = "$provider · $explanation"
    [void]$row.Children.Add($label)
    [void]$controls.EnrollmentOptions.Children.Add($row)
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

    Set-PoeEnrollmentOptions $Response
    $chosen = @($controls.Participants.Children | Where-Object IsChecked -EQ $true | ForEach-Object Tag)
    $controls.Participants.Children.Clear()
    foreach ($agent in $Response.agents) {
        $option = [Windows.Controls.CheckBox]::new()
        $option.Tag = [string]$agent.id
        $label = [Windows.Controls.TextBlock]::new()
        $label.TextWrapping = 'Wrap'
        $label.Text = (@([string]$agent.provider, [string]$agent.model) | Where-Object { $_ }) -join ' · '
        if ($agent.ready -ne $true -or $agent.note) {
            $note = [string]$agent.note
            $label.Text += "`n" + $(if ($note) { $note } else { 'Not available right now. Check availability again later.' })
        }
        $option.Content = $label
        [Windows.Automation.AutomationProperties]::SetName($option, $label.Text)
        $option.IsEnabled = $agent.ready -eq $true
        $option.IsChecked = $option.IsEnabled -and $chosen -ccontains $option.Tag
        $option.Margin = [Windows.Thickness]::new(0,8,0,0)
        $option.add_Checked({ Reset-PoeRoundtableSelection })
        $option.add_Unchecked({ Reset-PoeRoundtableSelection })
        [void]$controls.Participants.Children.Add($option)
        if ($agent.held -eq $true -and $agent.release) { Add-PoeHoldRelease $agent }
    }
    $ready = @($Response.agents | Where-Object ready -EQ $true).Count
    $held = @($Response.agents | Where-Object held -EQ $true).Count
    $controls.ParticipantStatus.Text = if (!$Response.agents.Count) {
        'Live participants are disabled in this build. You can still inspect Git changes and the review brief.'
    } elseif ($held) {
        'A reviewer is held. Its note below explains why and what you can do. Local review is available.'
    } elseif (!$ready) {
        'No participant is available right now. Check the status below. Local review is available.'
    } elseif ($ready -eq 1) {
        'One participant is available. It assesses the snapshot, then checks its own findings. There is no independent second opinion.'
    } else {
        'Select two participants for independent assessments and peer replies, or one for a single review.'
    }
    $roundtable.Loaded = $true
}

function Set-PoeRoundtablePreview {
    param($Preview, $Request)

    if ($Request.Generation -ne $roundtable.Generation) { return }
    if ($Preview.context -cne $controls.BriefText.Text -or $Preview.digest -cnotmatch '\A[0-9a-f]{64}\z' -or
        [string]::IsNullOrWhiteSpace($Preview.brief) -or [string]::IsNullOrWhiteSpace($Preview.sharing) -or
        $Preview.recipients.Count -ne $Request.Body.agents.Count -or $Preview.turns -lt 1 -or $Preview.turnSeconds -lt 1 -or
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
    $roundtable.Active = ($roundtable.Active -or $Op -in 'start','resume') -and !$roundtable.Closing -and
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
    param([switch]$Busy)

    Close-PoeRoundtableExchange
    $roundtable.Request = $null
    $roundtable.Active = $false
    $roundtable.Queued = ''
    Clear-PoeRoundtableApproval
    $roundtable.Status = if ($Busy) {
        'Another Poe Desktop window is still using private history. Close it, then reopen Poe. Local Git review is still available.'
    } else { 'Review host unavailable. Local Git review is still available.' }
    $roundtable.HistoryStatus = 'Private history is unavailable. Reopen Poe to reconnect.'
    $controls.ParticipantStatus.Text = 'Check the Poe Desktop installation and reopen the app.'
}

function Send-PoeRoundtableRequest {
    param([System.Collections.IDictionary]$Request, [string]$Status)

    if ($null -ne $roundtable.Request -or $roundtable.Disconnected) { return }
    if ($roundtable.Closing -and $Request.op -notin 'pause','cancel') { return }
    $roundtable.Request = [pscustomobject]@{
        Op = $Request.op; Generation = $roundtable.Generation; Body = $Request; RetryAt = 0L; RetryUntil = 0L
    }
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
    if ($roundtable.Closing -and $Op -notin 'pause','cancel') { return }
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

function Request-PoeRoundtableClose {
    # True when the window can close now. A second close detaches, as before, and the next launch retries.
    if ($roundtable.Closing -or !(Test-PoeRoundtableHostRunning)) { return $true }
    $roundtable.Closing = $true
    $roundtable.Active = $false
    $roundtable.Status = if ($null -ne $roundtable.Request) {
        'Finishing the current turn before closing. Nothing new will be sent.'
    } else { 'Saving the review before closing…' }
    Update-PoeRoundtable
    $false
}

function Complete-PoeRoundtableClose {
    if (!$roundtable.CloseBy) {
        Stop-PoeRoundtableHost
        $roundtable.CloseBy = [Environment]::TickCount64 + 15000
        $roundtable.Status = 'Saving the review before closing…'
        Update-PoeRoundtable
        return
    }
    if ((Test-PoeRoundtableHostRunning) -and [Environment]::TickCount64 -lt $roundtable.CloseBy) { return }
    Close-PoeRoundtableExchange
    $window.Close()
}

function Complete-PoeRoundtableRequest {
    $request = $roundtable.Request
    if ($null -eq $request) {
        if ($roundtable.Closing) { Complete-PoeRoundtableClose }
        elseif ($roundtable.Active -and [Environment]::TickCount64 -ge $roundtable.NextStep) {
            Invoke-PoeRoundtableAction 'step'
        }
        return
    }
    try {
        if ($request.RetryAt) {
            if ([Environment]::TickCount64 -lt $request.RetryAt) { return }
            $request.RetryAt = 0L
            Start-PoeRoundtableExchange $request.Body
            return
        }
        $response = Receive-PoeRoundtableExchange
        if ($null -eq $response) { return }
        if ($response -is [string]) {
            # The busy host read nothing, so the same request is sent again once that host has exited.
            Reset-PoeRoundtableHost
            $now = [Environment]::TickCount64
            if (!$request.RetryUntil) { $request.RetryUntil = $now + $roundtableRetryMilliseconds }
            if ($now -ge $request.RetryUntil) { Set-PoeRoundtableFailure -Busy }
            else {
                $request.RetryAt = $now + 1000
                $roundtable.Status = 'Another Poe Desktop window is finishing a review turn. Poe will reconnect when it stops.'
                $roundtable.HistoryStatus = 'Waiting for private history to become available…'
            }
            Update-PoeRoundtable
            return
        }
        $roundtable.Request = $null
        $roundtable.Pending = $null
        if ($request.Op -ne 'preview' -or $request.Generation -eq $roundtable.Generation) {
            $roundtable.Status = ''
        }
        if ($response.ok -eq $true) {
            switch ($request.Op) {
                'status' { Set-PoeRoundtableStatus $response }
                'enroll' {
                    Set-PoeRoundtableStatus $response
                    $roundtable.Status = 'Path saved. Reopen Poe to check availability. No sign-in or billing check was run.'
                }
                'confirmSignIn' {
                    Set-PoeRoundtableStatus $response
                    $roundtable.Status = 'Your confirmation is saved. Poe has not checked the sign-in yet. It checks before the next turn.'
                }
                'releaseUsage' {
                    Set-PoeRoundtableStatus $response
                    $roundtable.Status = 'The hold for the usage limit is released. Poe cannot see the limit itself. If it has not reset, the next turn will stop.'
                }
                'releaseUnknown' {
                    Set-PoeRoundtableStatus $response
                    $roundtable.Status = 'The hold is released. Poe will not send the turn again.'
                }
                'preview' { Set-PoeRoundtablePreview $response.preview $request }
                default { Set-PoeRoundtableRoom $response.room $request.Op }
            }
        } else {
            $roundtable.Active = $false
            $roundtable.Status = if ($request.Op -in 'confirmSignIn','releaseUsage','releaseUnknown') {
                'The reviewer is still held. Choose Check availability to see what to do.'
            } else { [string]$response.error }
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
    # The last review can have left a reviewer on hold, with a release that the setup must show.
    Send-PoeRoundtableRequest @{ op = 'status' } 'Checking availability…'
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
$window.add_Closing({
    param($sender, $eventArgs)
    if (!(Request-PoeRoundtableClose)) { $eventArgs.Cancel = $true }
})
$window.add_Closed({
    $roundtablePoll.Stop()
    Close-PoeRoundtableExchange
})
$roundtablePoll.Start()
Update-PoeRoundtable
