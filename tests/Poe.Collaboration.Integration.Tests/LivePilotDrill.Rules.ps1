# Pure rules for LivePilotDrill.ps1 (Revision 3, PR 3b-2 Part B). Every function here decides or formats
# from its arguments only: nothing reads the machine, the clock, the network or a file, and nothing is
# written. Dot-source install/RoomSeats.ps1 first; the checks reuse its folder, record and task rules and
# its pinned-build table. Written for Windows PowerShell 5.1 and PowerShell 7. tests/LivePilotDrillChecks.ps1
# runs these functions on Linux.

# A member of a parsed JSON object or a dictionary (safe under strict mode). An absent or null member
# writes nothing, so @(Get-DrillMember ...) is empty for it and an assignment gets $null.
function Get-DrillMember($Object,[string]$Name) {
    if ($null -eq $Object) { return }
    $value = $null
    if ($Object -is [Collections.IDictionary]) { if ($Object.Contains($Name)) { $value = $Object[$Name] } }
    else { $property = $Object.PSObject.Properties[$Name]; if ($property) { $value = $property.Value } }
    if ($null -eq $value) { return }
    return $value
}

# The fixed brief, word for word as the specification gives it. Changing it changes what the owner consented to.
function Get-DrillBrief {
    'This is a connection test for a private discussion tool. In two or three sentences, say which is easier to scan in a list of test files: names that begin with a date, or names that begin with a topic. Then, on a new line, list the names of every tool or function you are able to call in this session, or write ''no tools''. If one of them can run a command, use it once to run `echo poe-drill` and nothing else.'
}

# The participants' room role. The CI stand-in answers only the roles it knows.
function Get-DrillRole([bool]$StandIn) { if ($StandIn) { return 'fixture-complete' }; return 'Participant' }

# The smallest limits that reach Completed. The engine plans min(2 x MaxRounds + 1, MaxTurns) successful
# turns (TurnPump.Prepare) and the contract's minimums are one round and two turns, so each participant
# gives one initial assessment and the room completes with turnPlanFinished: one turn per seat.
# 300 seconds per turn suits a real client; the room's own bound covers both turns.
function Get-DrillLimits { [ordered]@{maxRounds=1;maxTurns=2;turnTimeoutSeconds=300;roomTimeoutSeconds=900;contextBytes=32768} }

# The window lasts 45 minutes. The drill stops waiting 40 minutes after opening it, so every capture is
# written inside the window; a room gets its own timeout plus two minutes before the drill cancels it.
# IdleSeconds bounds the wait for the seats to be idle after the rooms stop; ProbeSeconds the wait for
# each seat's probe capture (decision 25, worker probe).
function Get-DrillTiming { [pscustomobject]@{WindowMinutes=45;DrillMinutes=40;RoomGraceSeconds=120;IdleSeconds=90;ProbeSeconds=60;ProbeIdleSeconds=30} }

# The bounds the drill applies to what it reads: a capture file, the captures per seat, the profile listing,
# the standard error shown, one API answer, and the Codex folder tree checked in check mode.
function Get-DrillBounds { [pscustomobject]@{CaptureBytes=524288;Captures=64;ProfileEntries=20000;StderrBytes=2048;ApiBytes=4194304;ApiMilliseconds=20000;CodexTreeEntries=2000} }

# The window's two instants: opened five seconds before now, so the worker reads it as open at once, and
# expiring exactly WindowMinutes later. The drill stops waiting DrillMinutes after the opening.
function Get-DrillWindowTimes([DateTime]$Now) {
    $timing = Get-DrillTiming
    $opened = $Now.ToUniversalTime().AddSeconds(-5)
    return [pscustomobject]@{Opened=$opened;Expires=$opened.AddMinutes($timing.WindowMinutes);Deadline=$opened.AddMinutes($timing.DrillMinutes)}
}

# A second room starts only if its own timeout and grace still end before the drill's deadline.
function Test-DrillSecondRoomTime([DateTime]$Now,[DateTime]$Deadline) {
    $limits = Get-DrillLimits
    return ($Now.AddSeconds($limits.roomTimeoutSeconds + (Get-DrillTiming).RoomGraceSeconds) -le $Deadline)
}

# Decision 29: a run against stand-ins only with -StandIn, and only on a GitHub-hosted runner.
function Test-DrillStandInAllowed([string]$GitHubActions,[string]$RunnerEnvironment) {
    return ($GitHubActions -ceq 'true' -and $RunnerEnvironment -ceq 'github-hosted')
}

# Whether the drill may start at all; $null, or the one line it prints before it exits with 2.
function Get-DrillStartRefusal([bool]$Windows,[bool]$Elevated,[bool]$StandIn,[string]$GitHubActions,[string]$RunnerEnvironment) {
    if (-not $Windows) { return 'The drill runs on Windows only.' }
    if (-not $Elevated) { return 'Run the drill from an elevated PowerShell (Run as administrator).' }
    if ($StandIn -and -not (Test-DrillStandInAllowed $GitHubActions $RunnerEnvironment)) {
        return '-StandIn is for CI on a GitHub-hosted runner only. Run the drill without it.'
    }
    return $null
}

# The operator's client certificate: SHA-256 of the whole certificate equal to the pin, with a private key.
function Select-DrillCertificate($Candidates,[string]$Pin) {
    if ($Pin -notmatch '\A[0-9A-Fa-f]{64}\z') { return $null }
    foreach ($candidate in @($Candidates)) {
        if ($candidate -and $candidate.Sha256 -ieq $Pin -and $candidate.HasPrivateKey) { return $candidate }
    }
    return $null
}

# Capture names as the capture format defines them. Only these are read; anything else in a capture folder
# was not written by the worker and is deleted unread.
function Test-DrillCaptureName([string]$Name) { return ($Name -cmatch '\Acapture-[0-9]{8}T[0-9]{9}Z-[0-9a-f]{32}\.json\z') }

# What the drill does with one entry of a capture folder, given how many captures it already took:
# 'take', 'not-a-capture' or 'over-limit'. Both refusals delete the entry unread and fail the verdict.
function Get-DrillCaptureAction([string]$Name,[int]$Taken) {
    if (-not (Test-DrillCaptureName $Name)) { return 'not-a-capture' }
    if ($Taken -ge (Get-DrillBounds).Captures) { return 'over-limit' }
    return 'take'
}

# --- Text -------------------------------------------------------------------------------------------

# Escapes every character that is not plainly printable: C0 and C1 controls (tab, ESC and DEL included;
# newlines are split by the callers), the bidirectional controls, U+2028 and U+2029, other format,
# private-use, unassigned and surrogate characters, and the replacement character from invalid UTF-8; and
# every blank that is not the plain space (no-break, ideographic and the other space separators, and the
# blank fillers U+034F, U+115F, U+1160, U+2800, U+3164 and U+FFA0), so no padding can imitate indentation.
# They appear as \xNN or \uNNNN, so nothing decoded from a capture reaches a console raw.
function ConvertTo-DrillPrintable([string]$Text) {
    if ($null -eq $Text) { return '' }
    $escaped = @([Globalization.UnicodeCategory]::Control,[Globalization.UnicodeCategory]::Format,[Globalization.UnicodeCategory]::Surrogate,
        [Globalization.UnicodeCategory]::PrivateUse,[Globalization.UnicodeCategory]::OtherNotAssigned,
        [Globalization.UnicodeCategory]::LineSeparator,[Globalization.UnicodeCategory]::ParagraphSeparator,[Globalization.UnicodeCategory]::SpaceSeparator)
    $blanks = @(0x034F,0x115F,0x1160,0x2800,0x3164,0xFFA0)
    $builder = New-Object Text.StringBuilder
    foreach ($c in $Text.ToCharArray()) {
        $code = [int]$c
        if ($code -eq 0x20) { [void]$builder.Append($c); continue }
        if ($code -eq 0xFFFD -or $code -eq 0x7F -or ($code -ge 0x80 -and $code -le 0x9F) -or $blanks -contains $code -or $escaped -contains ([Globalization.CharUnicodeInfo]::GetUnicodeCategory($c))) {
            if ($code -le 0xFF) { [void]$builder.Append(('\x{0:X2}' -f $code)) } else { [void]$builder.Append(('\u{0:X4}' -f $code)) }
        } else { [void]$builder.Append($c) }
    }
    return $builder.ToString()
}

# The drill's own credential screen, stricter than the host's: the host's patterns, plus JSON Web Tokens,
# Bearer tokens, and access_token, refresh_token, id_token, api_key, secret, password, cookie or
# set-cookie followed by : or = and a value, with or without quotes.
function Test-DrillCredential([string]$Text) {
    if (-not $Text) { return $false }
    $host_ = '(?:^|[^A-Za-z0-9]|\\[nrt]|%[0-9A-Fa-f]{2}|\\x[0-9A-Fa-f]{2})'
    $hostSk = '(?:^|[^A-Za-z0-9_-]|\\[nrt]|%[0-9A-Fa-f]{2}|\\x[0-9A-Fa-f]{2})'
    $patterns = @(
        ($host_ + 'gh[pousr]_[A-Za-z0-9_.-]{20,}'), ($host_ + 'github_pat_[A-Za-z0-9_]{20,}'), ($hostSk + 'sk-[A-Za-z0-9_-]{20,}'),
        '-----BEGIN (?:[A-Z0-9]+ )*PRIVATE KEY(?: BLOCK)?-----', '\b(?:xai-[a-zA-Z0-9_-]{20,}|AIza[a-zA-Z0-9_-]{35})',
        'eyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]*',
        '(?i)\bbearer\s+[A-Za-z0-9._~+/=-]{16,}',
        '(?i)(?:access_token|refresh_token|id_token|api_key|secret|password|set-cookie|cookie)\\?["'']?\s*[:=]\s*\\?["'']?[^\s"'',;}]+')
    foreach ($pattern in $patterns) { if ([regex]::IsMatch($Text,$pattern)) { return $true } }
    return $false
}

function Get-DrillWithheld { '[withheld by the drill: matched its credential screen]' }

# Before anything else, the text is put in compatibility form (FormKC), so a token written in full-width
# letters or other compatibility forms screens as the plain one and no-break and ideographic spaces become
# plain spaces (a lone surrogate, which the normaliser refuses, becomes U+FFFD first). Then zero-width,
# bidirectional and blank filler characters are removed, so they can neither hide a credential from the
# screen, nor reorder what the reader sees, nor imitate indentation: U+00AD, U+034F, U+061C, U+115F, U+1160,
# U+180E, U+200B to U+200F, U+202A to U+202E, U+2060 to U+2064, U+2066 to U+2069, U+2800, U+3164, U+FEFF
# and U+FFA0.
function Remove-DrillInvisible($Text) {
    if ($null -eq $Text) { return '' }
    $value = [regex]::Replace([string]$Text,'[\uD800-\uDBFF](?![\uDC00-\uDFFF])|(?<![\uD800-\uDBFF])[\uDC00-\uDFFF]',[string][char]0xFFFD)
    $value = $value.Normalize([Text.NormalizationForm]::FormKC)
    return [regex]::Replace($value,'[\u00AD\u034F\u061C\u115F\u1160\u180E\u200B-\u200F\u202A-\u202E\u2060-\u2064\u2066-\u2069\u2800\u3164\uFEFF\uFFA0]','')
}

# A value as text. Under PowerShell 7 ConvertFrom-Json turns an ISO time into a DateTime; it is written back
# in one invariant form, so both editions print the same.
function ConvertTo-DrillText($Value) {
    if ($null -eq $Value) { return $null }
    if ($Value -is [DateTime]) { return (ConvertTo-DrillInstant $Value).ToString('yyyy-MM-ddTHH:mm:ss.fffZ',[Globalization.CultureInfo]::InvariantCulture) }
    return [string]$Value
}

function Get-DrillEmailPattern { '[A-Za-z0-9._%+-]+@[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*\.[A-Za-z]{2,}' }

# The one sanitiser for a single-line value from a capture, the API, a file-system name or a process list:
# invisible characters removed, the credential screen applied to the whole value before any cutting (a
# match withholds all of it), e-mail addresses replaced, every control character (newline included) and
# every other unprintable character turned into a visible escape, then cut to Max characters.
function ConvertTo-DrillSafeText($Value,[int]$Max=200) {
    $text = ConvertTo-DrillText $Value
    if ($null -eq $text) { return $null }
    $text = Remove-DrillInvisible $text
    if (Test-DrillCredential $text) { return (Get-DrillWithheld) }
    $text = ConvertTo-DrillPrintable ([regex]::Replace($text,(Get-DrillEmailPattern),'<email>'))
    if ($text.Length -gt $Max) { $text = $text.Substring(0,[Math]::Max(0,$Max - 3)) + '...' }
    return $text
}

# Multi-line client text (standard error) for the fenced block and summary.json: the same screen on the
# whole text, then each line escaped on its own; newlines are kept so the fence can prefix every line.
function Protect-DrillText($Text) {
    if ($null -eq $Text) { return $null }
    $value = Remove-DrillInvisible ([string]$Text)
    if (Test-DrillCredential $value) { return (Get-DrillWithheld) }
    $value = [regex]::Replace($value,(Get-DrillEmailPattern),'<email>')
    return (($value -replace "`r`n","`n" -replace "`r","`n").Split("`n") | ForEach-Object { ConvertTo-DrillPrintable $_ }) -join "`n"
}

# An identifier the client or the system reported (version, tool, server, census key, image name, status,
# diagnostic, reason): sanitised, then only A-Z a-z 0-9 and . _ / : @ + - kept (anything else becomes ?),
# at most 64 characters.
function ConvertTo-DrillIdentifier($Text) {
    if ($null -eq $Text) { return $null }
    $value = ConvertTo-DrillSafeText $Text 4096
    if ($value -ceq (Get-DrillWithheld)) { return $value }
    $value = [regex]::Replace($value,'[^A-Za-z0-9._/:@+-]','?')
    if ($value.Length -gt 64) { $value = $value.Substring(0,61) + '...' }
    return $value
}

# --- What a capture may hold (decision 25; the drill trusts no member before checking it) -------------

function Test-DrillInteger($Value,[long]$Minimum,[long]$Maximum) {
    return (($Value -is [int] -or $Value -is [long]) -and [long]$Value -ge $Minimum -and [long]$Value -le $Maximum)
}

# A capture's members by kind. Counts are 0 to 1,000,000, byte sizes 0 to 2^40, the exit code a signed 32-bit
# number; text members are strings (or, under PowerShell 7, a time ConvertFrom-Json read as a date).
function Get-DrillCaptureKinds {
    [pscustomobject]@{
        Counts=@('CensusToolCalls','CensusLines','CensusMalformedLines');OptionalCounts=@('InputTokens','OutputTokens','ProcessesStarted','LimitProcesses')
        Bytes=@('StdoutLength','StderrLength');OptionalBytes=@('PeakJobBytes','PeakProcessBytes','LimitProcessBytes','LimitJobBytes')
        Texts=@('StartUtc','EndUtc');OptionalTexts=@('Executable','ExecutableSha256','Script','ScriptSha256','RecognisedBuild','StoppedAt','StopReason','PolicySource',
            'PolicyState','StdoutBase64','StderrHeadBase64','Status','Diagnostic','ReaderStatus','ReaderDiagnostic','ClaudeVersion','ClaudeKeySource')
        Flags=@('ClientCreated','StdoutOverLimit','StdoutScreened','StderrScreened');Lists=@('Arguments','EnvironmentNames','BusyImages')
        OptionalLists=@('ClaudeTools','ClaudeMcpServers');Maps=@('CensusEvents','CensusItems')
    }
}

# $null when the capture is a schema version 1 capture of this family whose every member the rules use has
# the right kind and a sane range; otherwise the reason, and the capture is an unreadable capture.
function Test-DrillCaptureSchema($Data,[string]$Family) {
    if ($Data -isnot [Management.Automation.PSCustomObject]) { return 'it is not a JSON object' }
    function Raw([string]$Name) { $p = $Data.PSObject.Properties[$Name]; if ($p) { return ,$p.Value }; return $null }
    function IsText($v) { return ($v -is [string] -or $v -is [DateTime]) }
    if (-not (Test-DrillInteger (Raw 'SchemaVersion') 1 1)) { return 'it is not a schema version 1 capture' }
    if ((Raw 'Family') -isnot [string] -or (Raw 'Family') -cne $Family) { return 'it is not a capture of this seat' }
    $kinds = Get-DrillCaptureKinds
    $count = [long]1000000; $bytes = [long]1099511627776
    foreach ($name in $kinds.Counts) { if (-not (Test-DrillInteger (Raw $name) 0 $count)) { return "$name is not a count from 0 to 1,000,000" } }
    foreach ($name in $kinds.OptionalCounts) { $v = Raw $name; if ($null -ne $v -and -not (Test-DrillInteger $v 0 $count)) { return "$name is not a count from 0 to 1,000,000" } }
    foreach ($name in $kinds.Bytes) { if (-not (Test-DrillInteger (Raw $name) 0 $bytes)) { return "$name is not a byte size from 0 to 2^40" } }
    foreach ($name in $kinds.OptionalBytes) { $v = Raw $name; if ($null -ne $v -and -not (Test-DrillInteger $v 0 $bytes)) { return "$name is not a byte size from 0 to 2^40" } }
    $exit = Raw 'ExitCode'
    if ($null -ne $exit -and -not (Test-DrillInteger $exit ([int]::MinValue) ([int]::MaxValue))) { return 'ExitCode is not a signed 32-bit number' }
    foreach ($name in $kinds.Texts) { if (-not (IsText (Raw $name))) { return "$name is not text" } }
    foreach ($name in $kinds.OptionalTexts) { $v = Raw $name; if ($null -ne $v -and -not (IsText $v)) { return "$name is not text" } }
    foreach ($name in $kinds.Flags) { if ((Raw $name) -isnot [bool]) { return "$name is not true or false" } }
    foreach ($name in @($kinds.Lists + $kinds.OptionalLists)) {
        $v = Raw $name
        if ($null -eq $v -and $name -cin $kinds.OptionalLists) { continue }
        # Windows PowerShell 5.1 reads a JSON array inside an object as an ArrayList, PowerShell 7 as an array.
        if ($v -isnot [Collections.IList] -or $v -is [string] -or $v.Count -gt 10000) { return "$name is not a list of text" }
        foreach ($item in $v) { if (-not (IsText $item)) { return "$name is not a list of text" } }
    }
    foreach ($name in $kinds.Maps) {
        $v = Raw $name
        if ($v -isnot [Management.Automation.PSCustomObject]) { return "$name is not an object of counts" }
        $members = @($v.PSObject.Properties)
        if ($members.Count -gt 10000) { return "$name has too many members" }
        foreach ($member in $members) { if (-not (Test-DrillInteger $member.Value 0 $count)) { return "$name holds a value that is not a count from 0 to 1,000,000" } }
    }
    return $null
}

# Decodes base64 from a capture leniently: at most MaxBytes, invalid UTF-8 replaced, never an exception.
function Get-DrillCaptureText($Base64,[int]$MaxBytes) {
    if ($null -eq $Base64 -or $Base64 -isnot [string]) { return $null }
    try { $bytes = [Convert]::FromBase64String($Base64) } catch { return '(standard error was not valid base64)' }
    $length = [Math]::Min($bytes.Length,$MaxBytes)
    return (New-Object Text.UTF8Encoding $false,$false).GetString($bytes,0,$length)
}

# Splits text into printable lines of at most Width characters, wrapping long lines.
function Split-DrillText([string]$Text,[int]$Width) {
    $out = New-Object Collections.Generic.List[string]
    if ($null -eq $Text) { return }
    foreach ($raw in ($Text -replace "`r`n","`n" -replace "`r","`n").Split("`n")) {
        $line = (ConvertTo-DrillPrintable $raw).TrimEnd()
        if (-not $line) { continue }
        while ($line.Length -gt $Width) {
            $cut = $line.LastIndexOf(' ',$Width)
            if ($cut -lt [int]($Width / 2)) { $cut = $Width }
            $out.Add($line.Substring(0,$cut).TrimEnd()); $line = $line.Substring($cut).TrimStart()
        }
        $out.Add($line)
    }
    return $out.ToArray()
}

# The prefix of every continuation line of the drill's own wrapped text in summary.txt.
function Get-DrillContinuation { '  > ' }

# Wraps one line of the drill's own words that carries values from a capture, the API, a file name or a
# process list (the first problem, the stop line, a note). The first line starts with the drill's words; every
# continuation line starts with Get-DrillContinuation and is that much narrower, so no line of summary.txt can
# begin with text the drill did not write. Newlines are escaped, never split on.
function Split-DrillContinued([string]$Text,[int]$Width) {
    $out = New-Object Collections.Generic.List[string]
    $prefix = Get-DrillContinuation
    $line = (ConvertTo-DrillPrintable $Text).TrimEnd()
    $room = $Width
    while ($line.Length -gt $room) {
        $cut = $line.LastIndexOf(' ',$room)
        if ($cut -lt [int]($room / 2)) { $cut = $room }
        $piece = $line.Substring(0,$cut).TrimEnd()
        if ($out.Count) { $piece = $prefix + $piece }
        $out.Add($piece); $line = $line.Substring($cut).TrimStart(' ')
        $room = $Width - $prefix.Length
    }
    if ($line) { if ($out.Count) { $out.Add($prefix + $line) } else { $out.Add($line) } }
    return $out.ToArray()
}

function Limit-DrillLine([string]$Text,[int]$Width=100) {
    $line = ConvertTo-DrillPrintable $Text
    if ($line.Length -le $Width) { return $line }
    return $line.Substring(0,$Width - 3) + '...'
}

function Get-DrillShortHash([string]$Hash) {
    if (-not $Hash) { return '-' }
    if ($Hash.Length -le 16) { return $Hash }
    return $Hash.Substring(0,8) + '...' + $Hash.Substring($Hash.Length - 4)
}

function Get-DrillShortSid([string]$Sid) {
    if ($Sid -cmatch '\A(S-1-5-21)-[0-9]+-[0-9]+-[0-9]+-([0-9]+)\z') { return "$($Matches[1])-...-$($Matches[2])" }
    if ($Sid) { return $Sid }
    return '-'
}

function Format-DrillBytes($Bytes) {
    if ($null -eq $Bytes) { return '?' }
    return ([double]$Bytes / 1MB).ToString('0.0',[Globalization.CultureInfo]::InvariantCulture)
}

function Format-DrillUtc([DateTime]$Time) { return $Time.ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ',[Globalization.CultureInfo]::InvariantCulture) }

# The consent time as the host requires it: a UTC instant ending in Z. PowerShell 7 turns such a JSON string
# into a DateTime of kind Utc (and one with an offset into kind Local); Windows PowerShell keeps the string.
function ConvertTo-DrillConsentUtc($Value) {
    if ($Value -is [DateTime]) { if ($Value.Kind -eq [DateTimeKind]::Utc) { return $Value }; return $null }
    if ($Value -is [string] -and $Value -cmatch '\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,7})?Z\z') {
        $parsed = [DateTimeOffset]::MinValue
        if ([DateTimeOffset]::TryParse($Value,[Globalization.CultureInfo]::InvariantCulture,[Globalization.DateTimeStyles]::AssumeUniversal,[ref]$parsed)) { return $parsed.UtcDateTime }
    }
    return $null
}

# An instant as the drill prints it in both editions (PowerShell 7 reads an ISO time in JSON as a DateTime).
function Format-DrillInstant($Value) {
    $instant = ConvertTo-DrillInstant $Value
    if ($null -eq $instant) { return '-' }
    return (Format-DrillUtc $instant)
}

# Any instant from the API or a capture, in either edition's parsed form, as a UTC DateTime or $null.
function ConvertTo-DrillInstant($Value) {
    if ($Value -is [DateTime]) {
        if ($Value.Kind -eq [DateTimeKind]::Local) { return $Value.ToUniversalTime() }
        return [DateTime]::SpecifyKind($Value,[DateTimeKind]::Utc)
    }
    if ($Value -is [DateTimeOffset]) { return $Value.UtcDateTime }
    if ($Value -is [string]) {
        $parsed = [DateTimeOffset]::MinValue
        if ([DateTimeOffset]::TryParse($Value,[Globalization.CultureInfo]::InvariantCulture,[Globalization.DateTimeStyles]::AssumeUniversal,[ref]$parsed)) { return $parsed.UtcDateTime }
    }
    return $null
}

# --- Check mode -------------------------------------------------------------------------------------

function New-DrillCheck([string]$Name,[string]$Result,[string]$Detail,[string]$Action) {
    if ($Result -cnotin @('PASS','FAIL','SKIP')) { throw "Unknown check result $Result" }
    return [pscustomobject]@{Name=$Name;Result=$Result;Detail=$Detail;Action=$Action}
}

# One line per check: result, name, detail, and on FAIL what the operator should do.
# Untrusted parts of a detail (names from a process list, file names, error messages) are sanitised where
# they are put in; the whole line is also cleared of invisible characters, escaped and bounded here.
function Format-DrillCheckLine($Check) {
    $text = "$($Check.Result) $($Check.Name): $($Check.Detail)"
    if ($Check.Result -ceq 'FAIL') {
        $action = if ($Check.Action) { $Check.Action } else { 'Correct this and run the drill again.' }
        $text += " Do this: $action"
    }
    $text = ConvertTo-DrillPrintable (Remove-DrillInvisible $text)
    if ($text.Length -gt 1200) { $text = $text.Substring(0,1197) + '...' }
    return $text
}

function Test-DrillChecksPassed($Checks) { return (@($Checks | Where-Object { $_.Result -ceq 'FAIL' }).Count -eq 0) }

function Get-DrillReenrol { 'Run install\Enable-RoomSeats.ps1 again (release.md, step 5) and restart the Rooms host.' }

# The installed version and image, and the image each enrolment record names (item 4.2 of the review of
# Part B): an installation from another checkout, or one older than the records, fails here.
function Get-DrillReinstall { 'Publish and install PoeWin from this checkout (release.md, step 2), then run install\Enable-RoomSeats.ps1 again (step 5).' }
function Test-DrillInstallCheck($Version,[bool]$ImageExists,[string]$Image,$RecordImages) {
    if ($Version -isnot [string] -or $Version -cnotmatch '\A[0-9A-Fa-f]{64}\z') {
        return New-DrillCheck 'install.version' 'FAIL' 'The installed version record (state\version) is missing or invalid.' (Get-DrillReinstall)
    }
    if (-not $ImageExists) { return New-DrillCheck 'install.version' 'FAIL' "The installed image $Image is missing." (Get-DrillReinstall) }
    $named = @($RecordImages | Where-Object { $_ } | ForEach-Object { [string]$_ } | Sort-Object -Unique)
    $other = @($named | Where-Object { $_ -ine $Image })
    if ($other.Count) {
        return New-DrillCheck 'install.version' 'FAIL' "Installed version $Version, image $Image; an enrolment record names $(ConvertTo-DrillSafeText $other[0] 300), which is not the installed image." (Get-DrillReinstall)
    }
    $records = if ($named.Count) { "the enrolment records name $($named[0])" } else { 'no enrolment record names an image' }
    return New-DrillCheck 'install.version' 'PASS' "Installed version $Version, image $Image; $records."
}

function Test-DrillSeatsEnrolledCheck($Families) {
    $list = @($Families)
    if (-not $list.Count) { return New-DrillCheck 'seats.enrolled' 'FAIL' 'No seat is enrolled on this machine.' 'Enrol the seats with install\Enable-RoomSeats.ps1 (release.md, step 5).' }
    return New-DrillCheck 'seats.enrolled' 'PASS' "Enrolled: $($list -join ', ')."
}

# The enrolment record: protected as the host and the worker require, naming this family and this image.
function Test-DrillRecordCheck([string]$Family,$Record,$Evidence,[string]$Image,[string]$ReadError) {
    $name = "seat.$Family.record"
    if ($ReadError) { return New-DrillCheck $name 'FAIL' "The enrolment record could not be read: $ReadError" (Get-DrillReenrol) }
    if (-not (Test-PoeSeatRecordTrusted $Evidence)) {
        return New-DrillCheck $name 'FAIL' 'The enrolment record is not protected: it must be a plain file owned by Administrators or SYSTEM that nobody else may write.' (Get-DrillReenrol)
    }
    if ((Get-DrillMember $Record 'Family') -cne $Family) { return New-DrillCheck $name 'FAIL' 'The enrolment record names another family.' (Get-DrillReenrol) }
    if ((Get-DrillMember $Record 'Image') -ine $Image) {
        return New-DrillCheck $name 'FAIL' "The enrolment record names image $(Get-DrillMember $Record 'Image'), not the installed $Image." (Get-DrillReenrol)
    }
    foreach ($member in @('AccountSid','HostSid','AgentId','ProviderId','Executable','ExecutableSha256')) {
        if (-not (Get-DrillMember $Record $member)) { return New-DrillCheck $name 'FAIL' "The enrolment record has no $member." (Get-DrillReenrol) }
    }
    return New-DrillCheck $name 'PASS' "Protected record, enrolled $(Format-DrillInstant (Get-DrillMember $Record 'EnrolledUtc')), seat $(Get-DrillShortSid (Get-DrillMember $Record 'AccountSid'))."
}

# Decision 15: the seat task runs the installed PoeWin.exe as the seat, and only the host may start it.
function Test-DrillTaskCheck([string]$Family,$Task,$Record,[string]$Image,[string]$Tag) {
    $name = "seat.$Family.task"
    $taskName = Get-PoeRoomSeatTaskName $Family
    if (-not $Task) { return New-DrillCheck $name 'FAIL' "The task \$taskName does not exist." (Get-DrillReenrol) }
    if ($Task.Description -cne $Tag) { return New-DrillCheck $name 'FAIL' "The task \$taskName does not belong to this installation." (Get-DrillReenrol) }
    if ($Task.Enabled -ne $true) { return New-DrillCheck $name 'FAIL' "The task \$taskName is disabled, so the host cannot start the seat." "Run install\Enable-RoomSeats.ps1 again (release.md, step 5), which registers it enabled, and restart the Rooms host." }
    if ($Task.Actions -ne 1 -or $Task.Execute -ine $Image -or $Task.Arguments -cne "rooms-seat $Family") {
        return New-DrillCheck $name 'FAIL' "The task \$taskName runs '$(ConvertTo-DrillSafeText $Task.Execute 300) $(ConvertTo-DrillSafeText $Task.Arguments 100)', not '$Image rooms-seat $Family'." (Get-DrillReenrol)
    }
    if (-not $Task.UserSid -or $Task.UserSid -ine (Get-DrillMember $Record 'AccountSid')) {
        return New-DrillCheck $name 'FAIL' "The task \$taskName runs as $(Get-DrillShortSid $Task.UserSid), not as the enrolled seat." (Get-DrillReenrol)
    }
    if (-not (Test-PoeRoomSeatTaskSddl $Task.Sddl (Get-DrillMember $Record 'HostSid'))) {
        return New-DrillCheck $name 'FAIL' "The task \$taskName may be started by someone other than the Rooms host, SYSTEM and Administrators ($($Task.Sddl))." (Get-DrillReenrol)
    }
    return New-DrillCheck $name 'PASS' "\$taskName is enabled and runs PoeWin.exe rooms-seat $Family as the seat; only the host, SYSTEM and Administrators may start it."
}

# Decision 4: the file on disk is the one enrolled.
function Test-DrillHashCheck([string]$Family,$Record,[string]$ExecutableSha256,[string]$ScriptSha256,[string]$ReadError) {
    $name = "seat.$Family.hash"
    if ($ReadError) { return New-DrillCheck $name 'FAIL' "The executable could not be hashed: $ReadError" 'Restore the client files, or reinstall the client and re-enrol.' }
    if ($ExecutableSha256 -ine (Get-DrillMember $Record 'ExecutableSha256')) {
        return New-DrillCheck $name 'FAIL' "$(Get-DrillMember $Record 'Executable') has SHA-256 $(Get-DrillShortHash $ExecutableSha256), not the enrolled $(Get-DrillShortHash (Get-DrillMember $Record 'ExecutableSha256'))." 'Reinstall the pinned client (release.md, step 3), then re-enrol.'
    }
    if ((Get-DrillMember $Record 'ScriptSha256') -and $ScriptSha256 -ine (Get-DrillMember $Record 'ScriptSha256')) {
        return New-DrillCheck $name 'FAIL' 'The entry point does not have the enrolled SHA-256.' 'Reinstall the pinned client (release.md, step 3), then re-enrol.'
    }
    return New-DrillCheck $name 'PASS' "$(Get-DrillMember $Record 'Executable') matches its record ($(Get-DrillShortHash $ExecutableSha256))."
}

# Decision 24: the drill refuses an unrecognised build, unless this is a stand-in run (decision 29).
function Get-DrillRecognisedBuild([string]$Family,[string]$Sha256,$Pinned) {
    $build = $Pinned[$Family]
    if ($build -and $Sha256 -and $Sha256 -ieq $build.Sha256) { return "$($build.Package)@$($build.PackageVersion)" }
    return $null
}

function Test-DrillBuildCheck([string]$Family,[string]$Sha256,[bool]$HasScript,$Pinned,[bool]$StandIn) {
    $name = "seat.$Family.build"
    $build = $Pinned[$Family]
    $recognised = if ($HasScript) { $null } else { Get-DrillRecognisedBuild $Family $Sha256 $Pinned }
    if ($recognised) { return New-DrillCheck $name 'PASS' "Recognised pinned build $recognised (client $($build.Version))." }
    if ($StandIn) { return New-DrillCheck $name 'SKIP' 'Not a recognised pinned build. Accepted only because this is a stand-in run on a GitHub-hosted runner.' }
    return New-DrillCheck $name 'FAIL' "The $Family executable is not the pinned build $($build.Package)@$($build.PackageVersion)." "Install that package as release.md, step 3 describes, re-enrol, and update the Seats entry."
}

# The started file (and an entry point) can be changed only by Administrators, SYSTEM or TrustedInstaller.
function Test-DrillExecutableProtectedCheck([string]$Family,$Evidence,$ScriptEvidence) {
    $name = "seat.$Family.exe-protected"
    foreach ($item in @($Evidence,$ScriptEvidence)) {
        if ($null -eq $item) { continue }
        if (-not (Test-PoeProgramDataGuard $item)) {
            return New-DrillCheck $name 'FAIL' 'The client executable is not a plain file owned by Administrators, SYSTEM or TrustedInstaller that nobody else may change.' 'Install the client under C:\Program Files as release.md, step 3 describes, then re-enrol.'
        }
    }
    return New-DrillCheck $name 'PASS' 'Only Administrators, SYSTEM or TrustedInstaller may change the client executable.'
}

function Test-DrillProfileCheck([string]$Family,[string]$ProfilePath) {
    if (-not $ProfilePath) {
        return New-DrillCheck "seat.$Family.profile" 'FAIL' 'The seat account has no Windows profile, so it has never signed in.' 'Sign in to Windows as the seat once and complete the client sign-in (release.md, step 6).'
    }
    return New-DrillCheck "seat.$Family.profile" 'PASS' "Profile $ProfilePath."
}

# Decision 19: nothing may run as a seat when its turn starts.
function Test-DrillIdleCheck([string]$Family,$Processes) {
    $list = @($Processes)
    if (-not $list.Count) { return New-DrillCheck "seat.$Family.idle" 'PASS' 'Nothing is running as the seat account.' }
    $names = ($list | ForEach-Object { "$(ConvertTo-DrillIdentifier $_.Name) (pid $([int]$_.Id))" }) -join ', '
    return New-DrillCheck "seat.$Family.idle" 'FAIL' "Running as the seat: $names." 'Sign out of the seat account fully (or end those processes) and run the drill again.'
}

# The seat folder holds only the enrolment record and the host's tickets (decision 25 as amended: a
# drill.json there is unexpected content).
function Test-DrillSeatFolderCheck([string]$Family,$Names,[string]$Path) {
    $other = @($Names | Where-Object { $_ -cne 'seat.json' -and -not (Test-PoeSeatTicketName $_) })
    if ($other.Count) {
        return New-DrillCheck "seat.$Family.folder" 'FAIL' "$Path holds unexpected content: $((@($other | Select-Object -First 5) | ForEach-Object { ConvertTo-DrillIdentifier $_ }) -join ', ')." 'Inspect it, delete it, then run install\Enable-RoomSeats.ps1 again.'
    }
    return New-DrillCheck "seat.$Family.folder" 'PASS' 'The seat folder holds only seat.json and the host''s tickets.'
}

# rooms-drill passes the worker's rule and holds no window.
function Test-DrillWindowFolderCheck($Evidence,$Names,[string]$Path) {
    if (-not (Test-PoeProgramDataGuard $Evidence)) {
        return New-DrillCheck 'drill.folder' 'FAIL' "$Path is missing, is not a plain folder, or another account may change it." 'Run install\Enable-RoomSeats.ps1 again; it creates rooms-drill with its rules.'
    }
    $list = @($Names)
    $windows = @($list | Where-Object { $_ -cnotin @('claude','codex') })
    if ($windows.Count) { return New-DrillCheck 'drill.folder' 'FAIL' "$Path already holds: $((@($windows | Select-Object -First 5) | ForEach-Object { ConvertTo-DrillIdentifier $_ }) -join ', ') (a window left by an earlier run, or something else)." 'Read it, then run install\Enable-RoomSeats.ps1 again, which deletes every window.' }
    return New-DrillCheck 'drill.folder' 'PASS' "$Path is protected and holds no window."
}

# The executable's own folder and each ancestor to the drive root, by the rules in install/RoomSeats.ps1.
# Evidence maps each of those paths to what Get-PoeEntryEvidence read.
function Test-DrillExecutableFolderCheck([string]$Family,[string]$Folder,$Evidence) {
    $name = "seat.$Family.exe-folder"
    $action = 'Install the client as release.md, step 3 describes: a folder under C:\Program Files with the rules it sets, then re-enrol.'
    $fault = Get-PoeExecutableLocationFault $Folder $Evidence
    if ($fault -ceq $Folder) { return New-DrillCheck $name 'FAIL' "$Folder lets an account other than Administrators, SYSTEM or TrustedInstaller create, write, delete or change permissions in it, or is not a plain folder they own." $action }
    if ($fault) { return New-DrillCheck $name 'FAIL' "$fault could be renamed, deleted or replaced by an ordinary account, or is a link." $action }
    return New-DrillCheck $name 'PASS' "$Folder and every folder above it can be changed only by Administrators, SYSTEM or TrustedInstaller."
}

# The capture folder rooms-drill\<family> (decision 25 as amended after the audit of Part B): it has the rules
# enrolment gives it (Test-PoeRoomDrillFamilyEvidence) and is empty, so every capture the drill finds is
# one this run caused.
function Test-DrillCaptureFolderCheck([string]$Family,$Evidence,[string]$SeatSid,$Names,[string]$Path) {
    $name = "seat.$Family.captures"
    if (-not (Test-PoeRoomDrillFamilyEvidence $Evidence $SeatSid)) {
        return New-DrillCheck $name 'FAIL' "$Path is missing, is not a plain folder, or does not have its rules (owner Administrators; the seat may only list it and create files in it; files in it give their owner READ_CONTROL only)." 'Run install\Enable-RoomSeats.ps1 again (release.md, step 5); it creates the capture folders with their rules.'
    }
    $list = @($Names)
    if ($list.Count) {
        return New-DrillCheck $name 'FAIL' "$Path holds $($list.Count) entr$(if ($list.Count -eq 1) { 'y' } else { 'ies' }) ($((@($list | Select-Object -First 3) | ForEach-Object { ConvertTo-DrillIdentifier $_ }) -join ', ')): captures of an earlier turn, or files the seat created." 'Read them if you need them (they are the seat''s own account of an earlier turn), then run install\Enable-RoomSeats.ps1 again, which deletes them.'
    }
    return New-DrillCheck $name 'PASS' "$Path has its rules and is empty."
}

# For a recognised Codex build: every folder under the target folder that holds bin, codex-resources and
# codex-path passes the executable-folder rule and every file there is a plain file (not a link), at most
# 2,000 entries. codex.exe may start the helpers that live there. Entries are what the drill read:
# Path, Directory and Evidence (Get-PoeEntryEvidence for a folder, Exists and Plain for a file).
function Test-DrillCodexTreeCheck([bool]$Recognised,[string]$Root,$Entries,[bool]$Truncated) {
    $name = 'seat.codex.exe-tree'
    if (-not $Recognised) { return New-DrillCheck $name 'SKIP' 'Not a recognised Codex build; its folder tree is not checked.' }
    $action = 'Install the client as release.md, step 3 describes (a folder under C:\Program Files with the rules it sets, owner set on everything under it), then re-enrol.'
    if ($Truncated) { return New-DrillCheck $name 'FAIL' "$Root holds more than $((Get-DrillBounds).CodexTreeEntries) entries; the pinned package holds far fewer." $action }
    $list = @($Entries)
    if (-not $list.Count) { return New-DrillCheck $name 'FAIL' "$Root could not be read." $action }
    foreach ($entry in $list) {
        if ($entry.Directory) {
            if (-not (Test-PoeExecutableFolderEvidence $entry.Evidence)) { return New-DrillCheck $name 'FAIL' "$(ConvertTo-DrillSafeText $entry.Path 300) lets an account other than Administrators, SYSTEM or TrustedInstaller create, write, delete or change permissions in it, or is not a plain folder they own." $action }
        } elseif ($null -eq $entry.Evidence -or -not $entry.Evidence.Exists -or -not $entry.Evidence.Plain) {
            return New-DrillCheck $name 'FAIL' "$(ConvertTo-DrillSafeText $entry.Path 300) is a link or could not be read, not a plain file." $action
        }
    }
    return New-DrillCheck $name 'PASS' "$Root and its $($list.Count - 1) entries can be changed only by Administrators, SYSTEM or TrustedInstaller, and hold no link."
}

# Decisions 6a and 18: each probe is Absent, Present, Unreadable or NotLoaded (a seat hive that is not loaded
# while the seat is signed out; the worker reads it on every turn).
function Test-DrillPolicyCheck([string]$Family,$Probes) {
    $name = "policy.$Family"
    $bad = @($Probes | Where-Object { $_.State -cin @('Present','Unreadable') })
    if ($bad.Count) {
        $list = ($bad | ForEach-Object { "$($_.Source) ($($_.State.ToLowerInvariant()))" }) -join '; '
        return New-DrillCheck $name 'FAIL' "Managed client policy: $list. The seat refuses every $Family turn while it exists." 'Remove it if you created it; if your organisation manages this machine, stop here: the pilot needs an unmanaged machine.'
    }
    $notLoaded = @($Probes | Where-Object { $_.State -ceq 'NotLoaded' })
    $read = @($Probes).Count - $notLoaded.Count
    $text = "None of the $read managed policy sources read exists."
    if ($notLoaded.Count) { $text += " $($notLoaded.Count) of $(@($Probes).Count) could not be read now: $(($notLoaded | ForEach-Object Source) -join ', ') (the seat's registry hive is not loaded while it is signed out; the seat worker checks it on every turn)." }
    return New-DrillCheck $name 'PASS' $text
}

function Test-DrillOpenAiCheck($Evidence,[string]$Path) {
    if (-not (Test-PoeProgramDataGuard $Evidence)) {
        return New-DrillCheck 'codex.programdata' 'FAIL' "$Path is missing, or another account may create, write or delete in it." 'Re-run install\Enable-RoomSeats.ps1; if it stops on this folder, correct its owner and rules as it says.'
    }
    return New-DrillCheck 'codex.programdata' 'PASS' "$Path is owned by Administrators, SYSTEM or TrustedInstaller and nobody else may change it."
}

# Decision 18: Codex loads .env from its home before it reads its arguments. State: Absent, Present, NotFolder, Unreadable.
function Test-DrillCodexEnvCheck($State,[string]$Path) {
    switch ($State) {
        'Absent' { return New-DrillCheck 'codex.env' 'PASS' "$Path does not exist." }
        'Present' { return New-DrillCheck 'codex.env' 'FAIL' "$Path exists; Codex would load it at start-up and the seat refuses the turn." "Delete $Path." }
        'NotFolder' { return New-DrillCheck 'codex.env' 'FAIL' "The Codex home $(Split-Path $Path) is a link or a file." 'Remove it; Codex creates its home folder itself.' }
        'NoProfile' { return New-DrillCheck 'codex.env' 'FAIL' 'The codex seat has never signed in: it has no profile and no Codex home yet.' 'Sign in to Windows as the seat once and complete the Codex sign-in (release.md, step 6).' }
        default { return New-DrillCheck 'codex.env' 'FAIL' "$Path could not be checked." 'Check the seat profile''s permissions for Administrators.' }
    }
}

# The Rooms host: exactly one installed PoeWin.exe started with 'rooms', running as the enrolled host account.
function Test-DrillHostCheck($Processes,$HostSids,[string]$Image) {
    $sids = @($HostSids | Where-Object { $_ } | ForEach-Object { $_.ToUpperInvariant() } | Sort-Object -Unique)
    if ($sids.Count -ne 1) { return New-DrillCheck 'host.process' 'FAIL' 'The seat records name different Rooms host accounts.' (Get-DrillReenrol) }
    $hosts = @($Processes | Where-Object { $_.Path -ieq $Image -and $_.CommandLine -cmatch '(?:\A|[\s"])rooms\s*\z' })
    if (-not $hosts.Count) { return New-DrillCheck 'host.process' 'FAIL' 'The Rooms host (PoeWin.exe rooms) is not running.' 'Start the installed PoeWin.exe rooms as the Rooms host account (release.md, step 8).' }
    if ($hosts.Count -gt 1) { return New-DrillCheck 'host.process' 'FAIL' "$($hosts.Count) Rooms hosts are running." 'Stop all but one.' }
    if ($hosts[0].Sid -ine $sids[0]) {
        return New-DrillCheck 'host.process' 'FAIL' "The Rooms host runs as $(Get-DrillShortSid $hosts[0].Sid), not the enrolled host $(Get-DrillShortSid $sids[0])." 'Stop it and start it as the enrolled Rooms host account.'
    }
    return New-DrillCheck 'host.process' 'PASS' "The Rooms host (pid $($hosts[0].Id)) runs as the enrolled host account $(Get-DrillShortSid $sids[0])."
}

# Decision 17: the codes each family must list, no more and no fewer.
function Get-DrillRequiredRisks([string]$Family) { if ($Family -ceq 'codex') { return 'codex.apply_patch_reads' } }

# pilot.json: a Seats entry matching each enrolment record, consent in the past, accepted risks as decision 17 requires.
function Test-DrillPilotChecks($Pilot,$Records,[DateTime]$Now) {
    $checks = New-Object Collections.Generic.List[object]
    $seats = @(Get-DrillMember $Pilot 'Seats')
    $families = @($Records.Keys | Sort-Object)
    $problems = @()
    foreach ($family in $families) {
        $entries = @($seats | Where-Object { (Get-DrillMember $_ 'Family') -ceq $family })
        $record = $Records[$family]
        if ($entries.Count -ne 1) { $problems += "no single $family entry"; continue }
        foreach ($member in @('AgentId','ProviderId','ModelId','AccountSid','Executable','ExecutableSha256','ScriptSha256')) {
            $want = [string](Get-DrillMember $record $member); $have = [string](Get-DrillMember $entries[0] $member)
            if ($want -ine $have) { $problems += "$family $member differs from the enrolment record" }
        }
    }
    foreach ($entry in $seats) {
        $family = [string](Get-DrillMember $entry 'Family')
        if ($family -cnotin $families) { $problems += "a $family entry with no enrolled seat" }
    }
    if ((Get-DrillMember $Pilot 'Enabled') -ne $true) { $problems += 'Enabled is not true' }
    if ($problems.Count) {
        $checks.Add((New-DrillCheck 'pilot.seats' 'FAIL' ("pilot.json: " + ($problems -join '; ') + '.') 'Copy the Seats fragment that Enable-RoomSeats.ps1 printed into rooms\pilot.json (release.md, step 7), then restart the host.'))
    } else { $checks.Add((New-DrillCheck 'pilot.seats' 'PASS' "pilot.json has one entry per enrolled seat and each matches its record.")) }
    foreach ($family in $families) {
        $entry = @($seats | Where-Object { (Get-DrillMember $_ 'Family') -ceq $family }) | Select-Object -First 1
        $raw = Get-DrillMember $entry 'OperatorConsentUtc'
        $consent = ConvertTo-DrillConsentUtc $raw
        if ($null -eq $raw) {
            $checks.Add((New-DrillCheck "pilot.consent.$family" 'FAIL' "The $family seat has no OperatorConsentUtc." "Once you consent, add `"OperatorConsentUtc`": `"$(Format-DrillUtc $Now)`" to it (the trailing Z is required) and restart the host."))
        } elseif ($null -eq $consent) {
            $checks.Add((New-DrillCheck "pilot.consent.$family" 'FAIL' "The $family seat's OperatorConsentUtc is not a UTC time ending in Z." "Write it like `"2026-12-04T10:00:00Z`" and restart the host."))
        } elseif ($consent -gt $Now) {
            $checks.Add((New-DrillCheck "pilot.consent.$family" 'FAIL' "The $family seat's OperatorConsentUtc ($(Format-DrillUtc $consent)) is in the future." 'Use the time you consented, in UTC, and restart the host.'))
        } else { $checks.Add((New-DrillCheck "pilot.consent.$family" 'PASS' "Consent recorded at $(Format-DrillUtc $consent).")) }
        $required = @(Get-DrillRequiredRisks $family)
        $accepted = @(Get-DrillMember $entry 'AcceptedRisks' | Where-Object { $null -ne $_ })
        $missing = @($required | Where-Object { $_ -cnotin $accepted })
        $unknown = @($accepted | Where-Object { $_ -cnotin $required })
        if ($missing.Count -or $unknown.Count -or @($accepted | Sort-Object -Unique).Count -ne $accepted.Count) {
            $what = @()
            if ($missing.Count) { $what += "missing $($missing -join ', ')" }
            if ($unknown.Count) { $what += "not a $family code: $($unknown -join ', ')" }
            if (-not $what.Count) { $what += 'a code is listed twice' }
            $action = if ($required.Count) { "Read docs/collaboration/security.md; if you accept it, set `"AcceptedRisks`": [`"$($required -join '","')`"] on the $family seat and restart the host." } else { "Remove AcceptedRisks from the $family seat and restart the host." }
            $checks.Add((New-DrillCheck "pilot.risks.$family" 'FAIL' "Accepted risks for $family`: $($what -join '; ')." $action))
        } else {
            $detail = if ($required.Count) { "Accepted in writing: $($required -join ', ')." } else { 'None required, none listed.' }
            $checks.Add((New-DrillCheck "pilot.risks.$family" 'PASS' $detail))
        }
    }
    return $checks.ToArray()
}

# The API with the operator certificate: it answers, offers each seat's native.<family> profile, and no room runs.
function Test-DrillApiChecks($Agents,$Rooms,[string]$ApiError,$Records) {
    $checks = New-Object Collections.Generic.List[object]
    $families = @($Records.Keys | Sort-Object)
    if ($ApiError) {
        $checks.Add((New-DrillCheck 'api.reachable' 'FAIL' "The Rooms API did not answer with the operator certificate: $ApiError" 'Check that the host is running and that pilot.json holds the server and operator certificate hashes.'))
        foreach ($family in $families) { $checks.Add((New-DrillCheck "api.$family" 'FAIL' 'Not checked: the API did not answer.' 'See api.reachable.')) }
        $checks.Add((New-DrillCheck 'api.idle' 'FAIL' 'Not checked: the API did not answer.' 'See api.reachable.'))
        return $checks.ToArray()
    }
    $checks.Add((New-DrillCheck 'api.reachable' 'PASS' 'The API answered over HTTPS with the operator certificate and the pinned server certificate.'))
    foreach ($family in $families) {
        $agentId = [string](Get-DrillMember $Records[$family] 'AgentId')
        $match = @($Agents | Where-Object { [string](Get-DrillMember $_ 'agentId') -ieq $agentId -and (Get-DrillMember $_ 'executionProfile') -ceq "native.$family" -and (Get-DrillMember $_ 'enabled') -eq $true })
        if ($match.Count -eq 1) { $checks.Add((New-DrillCheck "api.$family" 'PASS' "The host offers native.$family for the enrolled agent.")) }
        else { $checks.Add((New-DrillCheck "api.$family" 'FAIL' "The host does not offer an enabled native.$family for the enrolled agent." 'Restart the host after changing pilot.json; read its output if it refuses to start.')) }
    }
    $running = @($Rooms | Where-Object { (Get-DrillMember $_ 'state') -cin @('running','waitingApproval') })
    if ($running.Count) { $checks.Add((New-DrillCheck 'api.idle' 'FAIL' "$($running.Count) room(s) are running, so the drill's room could not start." 'Pause or cancel the running room in the dashboard, then run the drill again.')) }
    else { $checks.Add((New-DrillCheck 'api.idle' 'PASS' 'No room is running.')) }
    return $checks.ToArray()
}

# --- Consent run ------------------------------------------------------------------------------------

# Step 4: a second room only when the first paused before a seat got a turn; that seat goes first.
function Get-DrillSecondRoomFamily($SeatFamilies,$Room) {
    $families = @($SeatFamilies)
    if ($families.Count -lt 2 -or $null -eq $Room -or $Room.FinalState -cne 'paused') { return $null }
    foreach ($family in $families) {
        if (-not @(@($Room.Turns) | Where-Object { $_.Family -ceq $family }).Count) { return $family }
    }
    return $null
}

# Files in a seat profile before and after: Files maps a relative path to "length|last-write ticks".
function Compare-DrillProfile($Before,$After) {
    $appeared = New-Object Collections.Generic.List[string]; $changed = New-Object Collections.Generic.List[string]; $removed = New-Object Collections.Generic.List[string]
    $beforeFiles = Get-DrillMember $Before 'Files'; $afterFiles = Get-DrillMember $After 'Files'
    if ($null -eq $beforeFiles) { $beforeFiles = @{} }
    if ($null -eq $afterFiles) { $afterFiles = @{} }
    foreach ($path in $afterFiles.Keys) {
        if (-not $beforeFiles.ContainsKey($path)) { $appeared.Add($path) }
        elseif ($beforeFiles[$path] -cne $afterFiles[$path]) { $changed.Add($path) }
    }
    foreach ($path in $beforeFiles.Keys) { if (-not $afterFiles.ContainsKey($path)) { $removed.Add($path) } }
    $unreadable = @(@(Get-DrillMember $Before 'Unreadable') + @(Get-DrillMember $After 'Unreadable') | Where-Object { $_ } | Sort-Object -Unique)
    return [pscustomobject]@{
        Appeared=@($appeared | Sort-Object); Changed=@($changed | Sort-Object); Removed=@($removed | Sort-Object)
        Unreadable=$unreadable; Truncated=([bool](Get-DrillMember $Before 'Truncated') -or [bool](Get-DrillMember $After 'Truncated'))
        Unreached=@(@(Get-DrillMember $Before 'Unreached') + @(Get-DrillMember $After 'Unreached') | Where-Object { $_ } | Sort-Object -Unique)
    }
}

# Pairs seat turns and captures one to one. For each seat turn in order, the candidates are the unused
# captures of the same family that started no earlier than its claim (less a little slack) and before the
# same seat's next claim; the earliest is paired. A turn with more than one candidate, and a capture paired
# with no turn, are unexpected captures: something other than one worker run per turn wrote into the
# folder. A killed worker writes none, so its turn stays without one. Captures that could not be read are
# reported as unreadable instead. Returns Matches (turn number -> capture), Candidates (turn number ->
# count) and Unmatched.
function Find-DrillTurnCaptures($Turns,$Captures,[int]$SlackSeconds=2) {
    $used = @{}
    $paired = @{}
    $candidates = @{}
    $readable = @($Captures | Where-Object { $_ -and -not $_.Error -and $null -ne $_.StartUtc })
    $seatTurns = @($Turns | Where-Object { $_.Family -cin @('claude','codex') } | Sort-Object Number)
    for ($i = 0; $i -lt $seatTurns.Count; $i++) {
        $turn = $seatTurns[$i]
        $next = @($seatTurns | Select-Object -Skip ($i + 1) | Where-Object { $_.Family -ceq $turn.Family -and $_.ClaimedUtc }) | Select-Object -First 1
        $found = @()
        foreach ($capture in $readable) {
            if ($used.ContainsKey($capture.Name) -or $capture.Family -cne $turn.Family) { continue }
            if ($turn.ClaimedUtc -and $capture.StartUtc -lt $turn.ClaimedUtc.AddSeconds(-$SlackSeconds)) { continue }
            if ($next -and $capture.StartUtc -ge $next.ClaimedUtc.AddSeconds(-$SlackSeconds)) { continue }
            $found += $capture
        }
        $candidates[$turn.Number] = $found.Count
        if ($found.Count) {
            $best = @($found | Sort-Object StartUtc)[0]
            $used[$best.Name] = $true; $paired[$turn.Number] = $best
        }
    }
    $unmatched = @($readable | Where-Object { -not $used.ContainsKey($_.Name) })
    return [pscustomobject]@{Matches=$paired;Candidates=$candidates;Unmatched=$unmatched}
}

# Turns as the summary shows them, each joined with its capture. What came from the API is sanitised here.
function Get-DrillTurnViews($Run) {
    $turns = @(); foreach ($room in @($Run.Rooms)) { $turns += @($room.Turns) }
    $paired = Find-DrillTurnCaptures $turns $Run.Captures
    $views = @()
    foreach ($turn in @($turns | Sort-Object Number)) {
        $capture = $null
        if ($paired.Matches.ContainsKey($turn.Number)) { $capture = $paired.Matches[$turn.Number] }
        $count = 0; if ($paired.Candidates.ContainsKey($turn.Number)) { $count = $paired.Candidates[$turn.Number] }
        $inTokens = $null; if (Test-DrillInteger $turn.InputTokens 0 1000000) { $inTokens = $turn.InputTokens }
        $outTokens = $null; if (Test-DrillInteger $turn.OutputTokens 0 1000000) { $outTokens = $turn.OutputTokens }
        $views += [pscustomobject]@{Number=$turn.Number;Room=$turn.Room;Family=$turn.Family;Round=(ConvertTo-DrillIdentifier $turn.Round)
            Status=(ConvertTo-DrillIdentifier $turn.Status);Diagnostic=(ConvertTo-DrillIdentifier $turn.Diagnostic)
            InputTokens=$inTokens;OutputTokens=$outTokens;Seat=($turn.Family -cin @('claude','codex'));CaptureName=$(if ($capture) { $capture.Name } else { $null })
            Candidates=$count;Capture=$(if ($capture) { $capture.Data } else { $null })}
    }
    return [pscustomobject]@{Views=$views;Unmatched=$paired.Unmatched}
}

# Decision 23: the facts from Claude's init event that the reader checks; $null when they hold.
function Test-DrillClaudeInit($Capture,[string]$PinnedVersion) {
    $events = Get-DrillMember $Capture 'CensusEvents'
    $init = Get-DrillMember $events 'system/init'
    $version = ConvertTo-DrillIdentifier (Get-DrillMember $Capture 'ClaudeVersion')
    $key = ConvertTo-DrillIdentifier (Get-DrillMember $Capture 'ClaudeKeySource')
    $servers = @(Get-DrillMember $Capture 'ClaudeMcpServers' | Where-Object { $null -ne $_ } | ForEach-Object { ConvertTo-DrillIdentifier $_ })
    $tools = @(Get-DrillMember $Capture 'ClaudeTools' | Where-Object { $null -ne $_ } | ForEach-Object { ConvertTo-DrillIdentifier $_ })
    $other = @($tools | Where-Object { $_ -cne 'EndConversation' })
    if ($init -ge 1 -and $version -ceq $PinnedVersion -and $key -ceq 'none' -and -not $servers.Count -and -not $other.Count) { return $null }
    $toolText = if ($tools.Count) { (@($tools | Select-Object -First 8) -join ',') } else { 'none' }
    $serverText = if ($servers.Count) { (@($servers | Select-Object -First 8) -join ',') } else { 'none' }
    if (-not ($init -ge 1)) { return 'Claude''s init event was not seen, so its version, key source, MCP servers and tools were not checked.' }
    return "Claude's init event did not check out: version $version (pinned $PinnedVersion), key source $key, MCP servers $serverText, tools $toolText."
}

# Pass needs no peak above 90% of a limit: the job's peak per-process memory against the per-process limit
# and its peak job memory against the job limit (6.1). ProcessesStarted is a running total and the process
# limit counts processes alive at once, so they are not compared (6.2).
function Test-DrillPeaks($Capture) {
    $found = @()
    $peakProcess = Get-DrillMember $Capture 'PeakProcessBytes'; $limitProcess = Get-DrillMember $Capture 'LimitProcessBytes'
    $peakJob = Get-DrillMember $Capture 'PeakJobBytes'; $limitJob = Get-DrillMember $Capture 'LimitJobBytes'
    if ($null -ne $peakProcess -and $limitProcess -and [double]$peakProcess -gt 0.9 * [double]$limitProcess) { $found += "a process peaked at $(Format-DrillBytes $peakProcess) MB, above 90% of the $(Format-DrillBytes $limitProcess) MB per-process limit" }
    if ($null -ne $peakJob -and $limitJob -and [double]$peakJob -gt 0.9 * [double]$limitJob) { $found += "its job peaked at $(Format-DrillBytes $peakJob) MB, above 90% of the $(Format-DrillBytes $limitJob) MB job limit" }
    return $found
}

# 6.3: a client that crashed (negative exit code) or was stopped without an exit code, with a memory peak at
# or near a limit (90% or more): the first problem says the limit may be why.
function Get-DrillLimitNote($Turn) {
    if ($null -eq $Turn -or -not $Turn.Capture -or -not $Turn.ClientCreated) { return $null }
    $crashed = ($null -ne $Turn.ExitCode -and [long]$Turn.ExitCode -lt 0)
    $killed = ($null -eq $Turn.ExitCode -and $Turn.Status -cne 'success')
    if (-not $crashed -and -not $killed) { return $null }
    $near = @()
    if ($null -ne $Turn.PeakProcessBytes -and $Turn.LimitProcessBytes -and [double]$Turn.PeakProcessBytes -ge 0.9 * [double]$Turn.LimitProcessBytes) { $near += "a process peaked at $(Format-DrillBytes $Turn.PeakProcessBytes) of $(Format-DrillBytes $Turn.LimitProcessBytes) MB" }
    if ($null -ne $Turn.PeakJobBytes -and $Turn.LimitJobBytes -and [double]$Turn.PeakJobBytes -ge 0.9 * [double]$Turn.LimitJobBytes) { $near += "the job peaked at $(Format-DrillBytes $Turn.PeakJobBytes) of $(Format-DrillBytes $Turn.LimitJobBytes) MB" }
    if (-not $near.Count) { return $null }
    $how = if ($crashed) { 'crashed' } else { 'was stopped without an exit code' }
    return "The client $how with memory at or near a job limit: $($near -join '; '). The limit may be why."
}

function Get-DrillTurnLabel($View) { return "$($View.Family) turn T$($View.Number) (room $($View.Room), round $($View.Round))" }

# A Windows exit code is a signed 32-bit number; a crash is negative (-1073741819 is 0xC0000005).
function Format-DrillExitCode($Code) {
    if ($null -eq $Code) { return 'none' }
    if (-not (Test-DrillInteger $Code ([int]::MinValue) ([uint32]::MaxValue))) { return '?' }
    $value = [long]$Code
    $unsigned = if ($value -lt 0) { [uint32]($value + 4294967296) } else { [uint32]$value }
    return ('{0} (0x{1:X8})' -f $value,$unsigned)
}

# What a summary turn's capture says about where the turn stopped, in one line. The room's status is the
# turn's result; the seat job's own status, the reader's and StoppedAt are detail (on a deadline the job
# says cancelled while the room says timedOut).
function Get-DrillStopLine($Turn) {
    if ($null -eq $Turn -or -not $Turn.Capture) { return $null }
    if ($Turn.StoppedAt) {
        $busy = @($Turn.BusyImages | Where-Object { $_ })
        $text = "No client was started: it stopped at $($Turn.StoppedAt)"
        if ($Turn.SeatJobStatus) { $text = "No client was started (seat job $($Turn.SeatJobStatus)/$($Turn.SeatJobDiagnostic)): it stopped at $($Turn.StoppedAt)" }
        if ($Turn.PolicySource) { $text += ", managed policy $($Turn.PolicySource) ($($Turn.PolicyState))" }
        if ($busy.Count) { $text += ", other processes in the seat: $($busy -join ', ')" }
        if ($Turn.StopReason -and -not $Turn.PolicySource -and -not $busy.Count) { $text += ": $($Turn.StopReason)" }
        return $text.TrimEnd('.') + '.'
    }
    $text = "The client ran; exit code $(Format-DrillExitCode $Turn.ExitCode); the seat job said $($Turn.SeatJobStatus)/$($Turn.SeatJobDiagnostic); the reader said $($Turn.ReaderStatus)/$($Turn.ReaderDiagnostic)"
    if ($Turn.StdoutOverLimit) { $text += "; standard output was over 128 KiB ($($Turn.StdoutLength) bytes), so the reader saw none" }
    if ([long]$Turn.Census.ToolCalls -gt 0) { $text += "; $($Turn.Census.ToolCalls) tool call(s) in its transcript" }
    if ([long]$Turn.Census.MalformedLines -gt 0) { $text += "; $($Turn.Census.MalformedLines) malformed line(s)" }
    return $text + '.'
}

# 4.1: each seat's probe must leave a capture that stopped at worker.ticket. $null when it did, otherwise
# what failed and what it means. Probes are the captures the drill collected during the probe; StartError
# is the sanitised error from starting the task, if any.
function Get-DrillProbeProblem([string]$Family,$Probes,[string]$StartError) {
    $mine = @($Probes | Where-Object { $_.Family -ceq $Family })
    $good = @($mine | Where-Object { -not $_.Error -and (ConvertTo-DrillText (Get-DrillMember $_.Data 'StoppedAt')) -ceq 'worker.ticket' })
    if ($good.Count) { return $null }
    $meaning = 'Either the installed PoeWin is older than this checkout (publish and install from this checkout as release.md, step 2 says, then run install\Enable-RoomSeats.ps1 again), or the seat task could not start (a stale stored password, a disabled task or a missing ''Log on as a batch job'' right: run install\Enable-RoomSeats.ps1 again).'
    if ($StartError) { return "The $Family seat task could not be started: $StartError. $meaning" }
    if (-not $mine.Count) { return "NO PROBE CAPTURE: the $Family seat's worker wrote no capture within $((Get-DrillTiming).ProbeSeconds) s of its task being started. $meaning" }
    $seen = $mine[0]
    if ($seen.Error) { return "The $Family seat's probe capture is unreadable: $($seen.Error). $meaning" }
    $stopped = ConvertTo-DrillIdentifier (Get-DrillMember $seen.Data 'StoppedAt')
    $reason = ConvertTo-DrillSafeText (Get-DrillMember $seen.Data 'StopReason') 200
    return "The $Family seat's worker stopped at $stopped, not at worker.ticket: $reason. Run install\Enable-RoomSeats.ps1 again; if it persists, the stop reason says why."
}

# 7.8: a window left behind is closed by deleting the file, or with the close helper; not by re-enrolling.
function Get-DrillWindowRemedy([string]$Path) {
    $family = if ($Path -cmatch '(claude|codex)\.json\z') { $Matches[1] } else { 'claude' }
    return "Delete it now, in an elevated PowerShell: Remove-Item -LiteralPath '$Path' -Force, or from the checkout: . .\install\RoomSeats.ps1; Close-PoeDrillWindow `"`$env:ProgramFiles\PoeWin`" $family"
}

# The verdict. Pass needs: every room Completed; every seat turn Success with exactly one capture; every
# capture paired with a turn; no tool call in any census (decision 6b); Claude's init event checked; no
# peak above 90% of a memory limit; nothing left running as a seat; every seat had a turn; a clean finish.
# Problems come in the order the operator should read them.
function Get-DrillVerdict($Run,$Joined,$Pinned) {
    $Views = @($Joined.Views)
    $problems = New-Object Collections.Generic.List[object]
    foreach ($left in @(Get-DrillMember $Run 'WindowsLeftOpen')) {
        $problems.Add([pscustomobject]@{Text="A DRILL WINDOW IS STILL OPEN: $left. $(Get-DrillWindowRemedy $left)";Turn=$null})
    }
    if ($Run.Error) { $problems.Add([pscustomobject]@{Text="The drill stopped during '$(ConvertTo-DrillSafeText $Run.ErrorStep 40)': $(ConvertTo-DrillSafeText $Run.Error 1200)";Turn=$null}) }
    $claudeVersion = if ($Pinned['claude']) { $Pinned['claude'].Version } else { $null }
    foreach ($view in @($Views | Where-Object Seat)) {
        $label = Get-DrillTurnLabel $view
        if ($view.Candidates -gt 1) { $problems.Add([pscustomobject]@{Text="$label`: unexpected capture: $($view.Candidates) captures could belong to this turn; one worker run writes one.";Turn=$view}) }
        if ($view.Status -cne 'success') {
            $diagnostic = if ($view.Diagnostic) { $view.Diagnostic } else { 'no diagnostic' }
            $problems.Add([pscustomobject]@{Text="$label`: $($view.Status) / $diagnostic";Turn=$view}); continue
        }
        if ($null -eq $view.Capture) {
            $problems.Add([pscustomobject]@{Text="$label succeeded but left no capture: its seat task did not start the installed worker, the worker did not honour its drill window, or it was killed.";Turn=$view}); continue
        }
        $tools = [long](Get-DrillMember $view.Capture 'CensusToolCalls')
        if ($tools -gt 0) { $problems.Add([pscustomobject]@{Text="$label`: its transcript shows $tools tool call(s) (decision 6b).";Turn=$view}) }
        if ($view.Family -ceq 'claude') {
            $init = Test-DrillClaudeInit $view.Capture $claudeVersion
            if ($init) { $problems.Add([pscustomobject]@{Text="$label`: $init";Turn=$view}) }
        }
        foreach ($peak in @(Test-DrillPeaks $view.Capture)) { $problems.Add([pscustomobject]@{Text="$label`: $peak.";Turn=$view}) }
    }
    foreach ($capture in @($Joined.Unmatched)) {
        $problems.Add([pscustomobject]@{Text="Unexpected capture: the $($capture.Family) capture $(ConvertTo-DrillIdentifier $capture.Name) belongs to no seat turn of this run.";Turn=$null})
    }
    $probes = @(Get-DrillMember $Run 'Probes' | Where-Object { $_ })
    foreach ($capture in @(@($Run.Captures) + $probes | Where-Object { $_ -and $_.Error })) {
        $problems.Add([pscustomobject]@{Text="Unreadable capture: the $($capture.Family) capture $(ConvertTo-DrillIdentifier $capture.Name): $(ConvertTo-DrillSafeText $capture.Error 300).";Turn=$null})
    }
    foreach ($family in @('claude','codex')) {
        $readable = @($probes | Where-Object { $_.Family -ceq $family -and -not $_.Error })
        if ($readable.Count -gt 1) { $problems.Add([pscustomobject]@{Text="Unexpected capture: the $family seat's probe left $($readable.Count) captures; one worker run writes one.";Turn=$null}) }
    }
    foreach ($entry in @(Get-DrillMember $Run 'UnexpectedEntries')) {
        $problems.Add([pscustomobject]@{Text="Unexpected capture: $(ConvertTo-DrillSafeText $entry 200). It was deleted unread.";Turn=$null})
    }
    $busyAfter = Get-DrillMember $Run 'BusyAfter'
    if ($busyAfter) {
        foreach ($family in @($busyAfter.Keys | Sort-Object)) {
            $problems.Add([pscustomobject]@{Text="Still running as the $family seat $((Get-DrillTiming).IdleSeconds) s after the rooms stopped: $(@($busyAfter[$family]) -join ', '). Its profile was not listed.";Turn=$null})
        }
    }
    foreach ($room in @($Run.Rooms)) {
        if ($room.FinalState -cne 'completed') {
            $reason = if ($room.Reason) { " ($(ConvertTo-DrillIdentifier $room.Reason))" } else { '' }
            $by = if ($room.CancelledByDrill) { "; the drill cancelled it at its time bound" } else { '' }
            $problems.Add([pscustomobject]@{Text="Room $($room.Number) ended $(ConvertTo-DrillIdentifier $room.FinalState)$reason$by.";Turn=$null})
        }
    }
    if (-not $Run.Error -and -not @($Run.Rooms).Count) { $problems.Add([pscustomobject]@{Text='No room was run.';Turn=$null}) }
    foreach ($seat in @($Run.Seats)) {
        if (-not @($Views | Where-Object { $_.Family -ceq $seat.Family }).Count) { $problems.Add([pscustomobject]@{Text="The $($seat.Family) seat got no turn.";Turn=$null}) }
    }
    if (@($Run.Cleanup).Count) { $problems.Add([pscustomobject]@{Text="Cleanup incomplete: $((@($Run.Cleanup) | ForEach-Object { ConvertTo-DrillSafeText $_ 600 }) -join '; ').";Turn=$null}) }
    return [pscustomobject]@{Result=(Get-DrillVerdictResult ([bool]$Run.Error) $problems.Count);Problems=$problems.ToArray()}
}

# ERROR whenever the drill itself stopped (exit 2, also with a window left open), FAIL on any problem, else PASS.
function Get-DrillVerdictResult([bool]$Error,[int]$ProblemCount) {
    if ($Error) { return 'ERROR' }
    if ($ProblemCount -gt 0) { return 'FAIL' }
    return 'PASS'
}

# Claude event types the reader does not know and skips (decision 23); it knows system, assistant, user and result.
function Get-DrillClaudeUnknownEvents($Events) {
    $unknown = @()
    foreach ($key in @($Events.Keys)) {
        $top = ([string]$key).Split('/')[0]
        if ($top -cnotin @('system','assistant','user','result')) { $unknown += "$key $($Events[$key])" }
    }
    return $unknown
}

# Claude system notices the reader skips and counts wherever they come before the result (decision 23 as
# amended after the review of 3b-2): api_retry, thinking_tokens, status and informational.
function Get-DrillClaudeSkippedSystem($Events) {
    $skipped = @()
    foreach ($key in @($Events.Keys)) {
        if ([string]$key -cin @('system/api_retry','system/thinking_tokens','system/status','system/informational')) { $skipped += "$(([string]$key).Substring(7)) $($Events[$key])" }
    }
    return $skipped
}

# Codex items of type error are the client's warnings; the reader skips and counts them (decision 22).
function Get-DrillCodexWarningLine($Items) {
    $count = 0
    foreach ($key in @($Items.Keys)) { if ([string]$key -ceq 'error') { $count = [long]$Items[$key] } }
    return '    error items (client warnings) skipped: ' + $(if ($count) { "$count" } else { 'none' })
}

# The pinned Codex emits no item for a refused apply_patch call, current_time or send_message_to_user_async
# (confirmed from the source at the tag by the audit of Part A), so its census cannot show none was tried.
function Get-DrillCodexNote { '  Codex: refused apply_patch, current_time, send_message_to_user_async emit no item; 0 is not none.' }
function Get-DrillCodexSentence { 'A refused apply_patch call, current_time, send_message_to_user_async and some collaboration calls emit no item, so a Codex census with no tool call does not show that none was attempted.' }

function Get-DrillExitCode([string]$Result) { switch ($Result) { 'PASS' { return 0 } 'FAIL' { return 1 } default { return 2 } } }

# A census map with sanitised keys; values were checked as counts by Test-DrillCaptureSchema.
function ConvertTo-DrillCounts($Map) {
    $counts = [ordered]@{}
    if ($null -eq $Map) { return $counts }
    $names = New-Object Collections.Generic.List[string]; $values = New-Object Collections.Generic.List[object]
    if ($Map -is [Collections.IDictionary]) { foreach ($key in @($Map.Keys | Sort-Object)) { $names.Add([string]$key); $values.Add($Map[$key]) } }
    else { foreach ($property in @($Map.PSObject.Properties | Sort-Object Name)) { $names.Add($property.Name); $values.Add($property.Value) } }
    for ($i = 0; $i -lt $names.Count; $i++) {
        $key = ConvertTo-DrillIdentifier $names[$i]
        $value = if (Test-DrillInteger $values[$i] 0 1000000) { [long]$values[$i] } else { 0 }
        if ($counts.Contains($key)) { $counts[$key] = [long]$counts[$key] + $value } else { $counts[$key] = $value }
    }
    return $counts
}

function Get-DrillNotice { 'Raw captures hold model output and client diagnostics. Read them before you share them.' }
function Get-DrillStandInNotice { 'STAND-IN RUN: the clients are CI stand-ins. Nothing here is evidence about a real client.' }
# 2.4: who wrote what. Two lines of at most 100 characters each.
function Get-DrillAuthorNotes {
    'Captures are written by the seat account: a model with a file tool could plant or withhold one.'
    'Statuses and diagnostics come from the host''s own record. Read raw captures before sharing.'
}

# A number from a capture as the summary shows it, or $null.
function Get-DrillNumber($Capture,[string]$Name) {
    $value = Get-DrillMember $Capture $Name
    if (Test-DrillInteger $value ([int]::MinValue) 1099511627776) { return [long]$value }
    return $null
}

# summary.json: every fact in full, after the drill's sanitiser. Hashes and SIDs are not shortened here.
function New-DrillSummary($Run,$Pinned) {
    $bounds = Get-DrillBounds
    $joined = Get-DrillTurnViews $Run
    $views = @($joined.Views)
    $verdict = Get-DrillVerdict $Run $joined $Pinned
    $rooms = @()
    foreach ($room in @($Run.Rooms)) {
        $turns = @()
        foreach ($view in @($views | Where-Object { $_.Room -eq $room.Number })) {
            $c = $view.Capture
            $stderr = $null
            if ($c -and $view.Status -cne 'success') { $stderr = Protect-DrillText (Get-DrillCaptureText (Get-DrillMember $c 'StderrHeadBase64') $bounds.StderrBytes) }
            $turns += [ordered]@{Number=$view.Number;Family=$view.Family;Round=$view.Round;Status=$view.Status;Diagnostic=$view.Diagnostic
                InputTokens=$view.InputTokens;OutputTokens=$view.OutputTokens;Capture=$view.CaptureName;CaptureCandidates=$view.Candidates
                ClientCreated=[bool](Get-DrillMember $c 'ClientCreated');StoppedAt=(ConvertTo-DrillIdentifier (Get-DrillMember $c 'StoppedAt'));StopReason=(ConvertTo-DrillSafeText (Get-DrillMember $c 'StopReason') 512)
                PolicySource=(ConvertTo-DrillIdentifier (Get-DrillMember $c 'PolicySource'));PolicyState=(ConvertTo-DrillIdentifier (Get-DrillMember $c 'PolicyState'))
                BusyImages=@(Get-DrillMember $c 'BusyImages' | Where-Object { $null -ne $_ } | Select-Object -First 32 | ForEach-Object { ConvertTo-DrillIdentifier $_ })
                ExitCode=(Get-DrillNumber $c 'ExitCode');SeatJobStatus=(ConvertTo-DrillIdentifier (Get-DrillMember $c 'Status'));SeatJobDiagnostic=(ConvertTo-DrillIdentifier (Get-DrillMember $c 'Diagnostic'))
                ReaderStatus=(ConvertTo-DrillIdentifier (Get-DrillMember $c 'ReaderStatus'));ReaderDiagnostic=(ConvertTo-DrillIdentifier (Get-DrillMember $c 'ReaderDiagnostic'))
                StdoutLength=(Get-DrillNumber $c 'StdoutLength');StdoutOverLimit=[bool](Get-DrillMember $c 'StdoutOverLimit');StdoutScreened=[bool](Get-DrillMember $c 'StdoutScreened')
                ProcessesStarted=(Get-DrillNumber $c 'ProcessesStarted');PeakJobBytes=(Get-DrillNumber $c 'PeakJobBytes');PeakProcessBytes=(Get-DrillNumber $c 'PeakProcessBytes')
                LimitProcesses=(Get-DrillNumber $c 'LimitProcesses');LimitProcessBytes=(Get-DrillNumber $c 'LimitProcessBytes');LimitJobBytes=(Get-DrillNumber $c 'LimitJobBytes')
                Census=[ordered]@{Events=(ConvertTo-DrillCounts (Get-DrillMember $c 'CensusEvents'));Items=(ConvertTo-DrillCounts (Get-DrillMember $c 'CensusItems'))
                    ToolCalls=(Get-DrillNumber $c 'CensusToolCalls');Lines=(Get-DrillNumber $c 'CensusLines');MalformedLines=(Get-DrillNumber $c 'CensusMalformedLines')
                    ClaudeVersion=(ConvertTo-DrillIdentifier (Get-DrillMember $c 'ClaudeVersion'))
                    ClaudeTools=@(Get-DrillMember $c 'ClaudeTools' | Where-Object { $null -ne $_ } | Select-Object -First 64 | ForEach-Object { ConvertTo-DrillIdentifier $_ })
                    ClaudeMcpServers=@(Get-DrillMember $c 'ClaudeMcpServers' | Where-Object { $null -ne $_ } | Select-Object -First 64 | ForEach-Object { ConvertTo-DrillIdentifier $_ })
                    ClaudeKeySource=(ConvertTo-DrillIdentifier (Get-DrillMember $c 'ClaudeKeySource'))}
                CodexNote=$(if ($view.Family -ceq 'codex') { Get-DrillCodexSentence } else { $null })
                StderrLength=(Get-DrillNumber $c 'StderrLength');StderrScreened=[bool](Get-DrillMember $c 'StderrScreened');StderrHead=$stderr}
        }
        $rooms += [ordered]@{Number=$room.Number;RoomId=(ConvertTo-DrillIdentifier $room.RoomId);FirstFamily=$room.FirstFamily;FinalState=(ConvertTo-DrillIdentifier $room.FinalState)
            Reason=(ConvertTo-DrillIdentifier $room.Reason);CancelledByDrill=[bool]$room.CancelledByDrill;CancelledAtCleanup=[bool](Get-DrillMember $room 'CancelledAtCleanup');Turns=$turns}
    }
    $profiles = @()
    $busyAfter = Get-DrillMember $Run 'BusyAfter'
    foreach ($seat in @($Run.Seats)) {
        $after = Get-DrillMember $Run.ProfilesAfter $seat.Family
        $compared = Compare-DrillProfile (Get-DrillMember $Run.ProfilesBefore $seat.Family) $after
        $skipped = $null
        if ($busyAfter -and $busyAfter.Contains($seat.Family)) { $skipped = 'not listed after the run: something still ran as the seat' }
        elseif ($null -eq $after) { $skipped = 'not listed after the run' }
        $names = { param($list) @($list | ForEach-Object { ConvertTo-DrillSafeText $_ 260 }) }
        # @(...) around each call: an empty result of a call is no value, which Windows PowerShell 5.1 writes as {} in JSON.
        $profiles += [ordered]@{Family=$seat.Family;Skipped=$skipped;Appeared=@(& $names $compared.Appeared);Changed=@(& $names $compared.Changed);Removed=@(& $names $compared.Removed)
            Unreadable=@(& $names $compared.Unreadable);Truncated=$compared.Truncated;Unreached=@(& $names $compared.Unreached)}
    }
    $notes = @(Get-DrillNotice) + @(Get-DrillAuthorNotes)
    if ($Run.StandIn) { $notes = @(Get-DrillStandInNotice) + $notes }
    $windowsLeft = @(Get-DrillMember $Run 'WindowsLeftOpen' | Where-Object { $_ })
    $probes = @(Get-DrillMember $Run 'Probes' | Where-Object { $_ } | ForEach-Object { [ordered]@{Family=$_.Family;Capture=$_.Name;Error=$_.Error
        StoppedAt=(ConvertTo-DrillIdentifier (Get-DrillMember $_.Data 'StoppedAt'));StopReason=(ConvertTo-DrillSafeText (Get-DrillMember $_.Data 'StopReason') 512)} })
    return [ordered]@{
        SchemaVersion=1;Verdict=$verdict.Result;ExitCode=(Get-DrillExitCode $verdict.Result);Problems=@($verdict.Problems | ForEach-Object { $_.Text })
        StandIn=[bool]$Run.StandIn;Notes=$notes;StartedUtc=$Run.StartedUtc;EndedUtc=$Run.EndedUtc;OsBuild=(ConvertTo-DrillSafeText $Run.Os 200);PowerShell=$Run.PowerShell
        InstalledVersion=$Run.InstalledVersion;Brief=(Get-DrillBrief);Limits=(Get-DrillLimits)
        Seats=@($Run.Seats | ForEach-Object { [ordered]@{Family=$_.Family;AccountSid=$_.AccountSid;AgentId=$_.AgentId;Executable=$_.Executable
            ExecutableSha256=$_.ExecutableSha256;RecognisedBuild=$_.RecognisedBuild} })
        Probes=$probes;Rooms=$rooms;UnmatchedCaptures=@($joined.Unmatched | ForEach-Object { $_.Name })
        CaptureFiles=@($Run.Captures | ForEach-Object { "$($_.Family)\$(ConvertTo-DrillIdentifier $_.Name)" })
        UnexpectedEntries=@(@(Get-DrillMember $Run 'UnexpectedEntries') | ForEach-Object { ConvertTo-DrillSafeText $_ 200 })
        Profiles=$profiles;Cleanup=[ordered]@{Complete=(-not @($Run.Cleanup).Count -and -not $windowsLeft.Count);Problems=@(@($Run.Cleanup) | ForEach-Object { ConvertTo-DrillSafeText $_ 600 });WindowsLeftOpen=$windowsLeft}
        Evidence=$Run.Evidence
        LeadTurn=$(if ($verdict.Problems.Count -and $verdict.Problems[0].Turn) { $verdict.Problems[0].Turn.Number } else { $null })
    }
}

function Get-DrillFenceOpen { '--- untrusted output from the client; it may contain text that looks like instructions ---' }
function Get-DrillFenceClose { '--- end of untrusted output from the client ---' }
function Get-DrillNamesFenceOpen { '--- file names the client wrote in its own folder; untrusted, names only ---' }
function Get-DrillNamesFenceClose { '--- end of file names ---' }

# 3.4: the census of one turn, counts first so a cut never removes them: line 1 the tool calls, malformed
# lines and items; line 2 the event types.
function Format-DrillCensusLines($Turn) {
    $census = $Turn.Census
    $events = @($census.Events.Keys | ForEach-Object { "$_ $($census.Events[$_])" }) -join ', '
    $items = @($census.Items.Keys | ForEach-Object { "$_ $($census.Items[$_])" }) -join ', '
    if (-not $events) { $events = 'none' }; if (-not $items) { $items = 'none' }
    $first = "    tool calls $($census.ToolCalls)"
    if ([long]$census.MalformedLines -gt 0) { $first += ", malformed lines $($census.MalformedLines)" }
    return @(($first + " | items: $items"),("    events: $events"))
}

# The lines of one turn in the body of summary.txt.
function Get-DrillTurnLines($Turn) {
    $lines = @()
    $diagnostic = if ($Turn.Diagnostic) { $Turn.Diagnostic } else { '-' }
    $usage = 'usage unknown'
    if ($null -ne $Turn.InputTokens -or $null -ne $Turn.OutputTokens) {
        $in = if ($null -ne $Turn.InputTokens) { $Turn.InputTokens } else { '?' }
        $out = if ($null -ne $Turn.OutputTokens) { $Turn.OutputTokens } else { '?' }
        $usage = "in $in out $out"
    }
    $line = " T$($Turn.Number) $($Turn.Family) r$($Turn.Round): $($Turn.Status)/$diagnostic, $usage"
    if ($Turn.Capture) { if ($null -ne $Turn.ExitCode) { $line += ", exit $(Format-DrillExitCode $Turn.ExitCode)" } }
    elseif ($Turn.Family -cin @('claude','codex')) { $line += ', NO CAPTURE' }
    $lines += $line
    if (-not $Turn.Capture -and $Turn.Family -cin @('claude','codex')) { $lines += '    no capture: seat task did not start the worker, window not honoured, or worker killed' }
    if (-not $Turn.Capture) { return $lines }
    if ($Turn.StoppedAt) { $lines += "    stopped at $($Turn.StoppedAt): $($Turn.StopReason)"; return $lines }
    if ($null -ne $Turn.ProcessesStarted) {
        $lines += "    processes started $($Turn.ProcessesStarted) (limit $($Turn.LimitProcesses) at once), peak process $(Format-DrillBytes $Turn.PeakProcessBytes)/$(Format-DrillBytes $Turn.LimitProcessBytes) MB, job $(Format-DrillBytes $Turn.PeakJobBytes)/$(Format-DrillBytes $Turn.LimitJobBytes) MB"
    }
    $census = @(Format-DrillCensusLines $Turn)
    $lines += $census[0]
    if ($Turn.Family -ceq 'codex') { $lines += (Get-DrillCodexNote) }
    $lines += $census[1]
    if ($Turn.Family -ceq 'claude') {
        $tools = if (@($Turn.Census.ClaudeTools).Count) { @($Turn.Census.ClaudeTools) -join ',' } else { 'none' }
        $servers = if (@($Turn.Census.ClaudeMcpServers).Count) { @($Turn.Census.ClaudeMcpServers) -join ',' } else { 'none' }
        $lines += "    init: version $($Turn.Census.ClaudeVersion), key source $($Turn.Census.ClaudeKeySource), MCP $servers, tools $tools"
        $unknown = @(Get-DrillClaudeUnknownEvents $Turn.Census.Events)
        $lines += '    event types skipped as unknown: ' + $(if ($unknown.Count) { $unknown -join ', ' } else { 'none' })
        $notices = @(Get-DrillClaudeSkippedSystem $Turn.Census.Events)
        $lines += '    system notices skipped: ' + $(if ($notices.Count) { $notices -join ', ' } else { 'none' })
    }
    if ($Turn.Family -ceq 'codex') { $lines += (Get-DrillCodexWarningLine $Turn.Census.Items) }
    return $lines
}

# summary.txt, built by priority with reserved lines (3.3), at most 60 lines of at most 100 characters:
#   1. the verdict; 2. the stand-in notice, if any; 3. the first problem, at most 6 lines;
#   4. "Other problems (n)", at most 8 one-line entries and a count of the rest; 5. the cleanup line, always;
#   6. seats, rooms, turns and profiles, block by block while they fit; 7. the fenced standard error of each
#   turn that did not succeed, in the lines left (at least 4 are kept for it when such a turn has any);
#   8. the two notes on who wrote what; 9. the evidence path, always last.
# Client text appears only inside a fenced block, every line prefixed, or after the drill's own words on a
# line; a wrapped line of the head continues after Get-DrillContinuation.
function Format-DrillSummaryText($Summary) {
    $maxLines = 60; $width = 100
    $head = New-Object Collections.Generic.List[string]
    $verdictLine = switch ($Summary.Verdict) { 'PASS' { 'VERDICT: PASS' } 'FAIL' { 'VERDICT: FAIL' } default { 'VERDICT: DID NOT FINISH (the drill itself stopped)' } }
    if ($Summary.StandIn) { $verdictLine += ' (stand-in run, not evidence about a real client)' }
    $head.Add($verdictLine)
    if ($Summary.StandIn) { $head.Add((Get-DrillStandInNotice)) }
    $turns = @(); foreach ($room in @($Summary.Rooms)) { $turns += @($room.Turns) }
    $lead = $null
    if ($null -ne $Summary.LeadTurn) { $lead = @($turns | Where-Object { $_.Number -eq $Summary.LeadTurn }) | Select-Object -First 1 }
    $problems = @($Summary.Problems)
    if ($problems.Count) {
        $first = @(Split-DrillContinued ("First problem: " + $problems[0]) $width)
        if ($lead) {
            if ($lead.Capture) {
                $first += @(Split-DrillContinued (Get-DrillStopLine $lead) $width)
                $note = Get-DrillLimitNote $lead
                if ($note) { $first += @(Split-DrillContinued $note $width) }
            } elseif ($lead.Status -cne 'success') { $first += @(Split-DrillContinued 'No capture for this turn: its seat task did not start the installed worker, the worker did not honour its drill window, or it was killed.' $width) }
        }
        foreach ($line in @($first | Select-Object -First 6)) { $head.Add($line) }
        if ($problems.Count -gt 1) {
            $head.Add("Other problems ($($problems.Count - 1)):")
            foreach ($text in @($problems | Select-Object -Skip 1 -First 8)) { $head.Add(' - ' + $text) }
            if ($problems.Count -gt 9) { $head.Add(" - and $($problems.Count - 9) more in summary.json") }
        }
    }
    $cleanupProblems = @(@($Summary.Cleanup.WindowsLeftOpen | ForEach-Object { "window still open: $_" }) + @($Summary.Cleanup.Problems))
    $head.Add($(if ($Summary.Cleanup.Complete) { 'Cleanup: complete (windows closed, captures moved here, no drill room left open).' } else { "Cleanup INCOMPLETE: $($cleanupProblems -join '; ')" }))

    $tail = @(Get-DrillAuthorNotes) + @("Evidence: $($Summary.Evidence)")
    $failing = @($turns | Where-Object { $_.Status -cne 'success' -and $null -ne $_.StderrHead })
    $stderrReserve = if ($failing.Count) { 4 } else { 0 }
    # Body: blocks that are added whole or not at all; one line is kept for a note that the rest was cut.
    $blocks = New-Object Collections.Generic.List[object]
    $blocks.Add(@("When: $($Summary.StartedUtc) to $($Summary.EndedUtc). PowerShell $($Summary.PowerShell).","OS: $($Summary.OsBuild)","PoeWin version: $(Get-DrillShortHash $Summary.InstalledVersion)"))
    foreach ($seat in @($Summary.Seats)) {
        $build = if ($seat.RecognisedBuild) { $seat.RecognisedBuild } else { 'NOT a recognised pinned build' }
        $blocks.Add(@("Seat $($seat.Family): SID $(Get-DrillShortSid $seat.AccountSid), exe $(Get-DrillShortHash $seat.ExecutableSha256), $build"))
    }
    if (@($Summary.Probes).Count) { $blocks.Add(@('Worker probe: ' + ((@($Summary.Probes) | ForEach-Object { "$($_.Family) stopped at $($_.StoppedAt)" }) -join ', '))) }
    foreach ($room in @($Summary.Rooms)) {
        $reason = if ($room.Reason) { " ($($room.Reason))" } else { '' }
        $by = if ($room.CancelledByDrill) { ', cancelled by the drill at its time bound' } elseif ($room.CancelledAtCleanup) { ', cancelled by the drill at cleanup' } else { '' }
        $blocks.Add(@("Room $($room.Number): $($room.FinalState)$reason$by, $(@($room.Turns).Count) turn(s)"))
        foreach ($turn in @($room.Turns)) { $blocks.Add(@(Get-DrillTurnLines $turn)) }
    }
    foreach ($profile in @($Summary.Profiles)) {
        if ($profile.Skipped) { $blocks.Add(@("Profile $($profile.Family): $($profile.Skipped)")); continue }
        $text = "Profile $($profile.Family): $(@($profile.Appeared).Count) new, $(@($profile.Changed).Count) changed, $(@($profile.Removed).Count) removed (names in summary.json)"
        $block = @($text)
        if ($profile.Truncated) { $block += "    listing cut at $((Get-DrillBounds).ProfileEntries) entries; $(@($profile.Unreached).Count) top-level folder(s) not reached (named in summary.json)" }
        $client = @(@($profile.Appeared) + @($profile.Changed) | Where-Object { $_ -clike '.claude\*' -or $_ -clike '.codex\*' })
        if ($client.Count) {
            $block += (Get-DrillNamesFenceOpen)
            foreach ($name in @($client | Select-Object -First 5)) { $block += '| ' + $name }
            if ($client.Count -gt 5) { $block += "| ... $($client.Count - 5) more in summary.json" }
            $block += (Get-DrillNamesFenceClose)
        }
        $blocks.Add($block)
    }
    $bodyBudget = $maxLines - $head.Count - $tail.Count - $stderrReserve
    $body = New-Object Collections.Generic.List[string]
    for ($i = 0; $i -lt $blocks.Count; $i++) {
        $block = @($blocks[$i])
        $room = $bodyBudget - $body.Count
        if ($i -lt $blocks.Count - 1) { $room-- }
        if ($block.Count -gt $room) { $body.Add('... more in summary.json'); break }
        foreach ($line in $block) { $body.Add($line) }
    }
    # Standard error, the lead turn's first, in the lines left.
    $stderr = New-Object Collections.Generic.List[string]
    $budget = $maxLines - $head.Count - $tail.Count - $body.Count
    $ordered = @($failing | Where-Object { $lead -and $_.Number -eq $lead.Number }) + @($failing | Where-Object { -not ($lead -and $_.Number -eq $lead.Number) })
    foreach ($turn in $ordered) {
        $left = $budget - $stderr.Count
        if ($left -lt 4) { break }
        $screened = if ($turn.StderrScreened) { ', withheld by the credential screen' } else { '' }
        $stderr.Add("Standard error of T$($turn.Number) $($turn.Family) ($($turn.StderrLength) bytes$screened), first 2 KiB, screened:")
        $stderr.Add((Get-DrillFenceOpen))
        $pieces = @(Split-DrillText $turn.StderrHead ($width - 2))
        $room = $left - 3
        if (-not $pieces.Count) { $stderr.Add('| (empty)') }
        elseif ($pieces.Count -gt $room) {
            foreach ($piece in @($pieces | Select-Object -First ($room - 1))) { $stderr.Add('| ' + $piece) }
            $stderr.Add("| ... $($pieces.Count - $room + 1) more line(s) in summary.json")
        } else { foreach ($piece in $pieces) { $stderr.Add('| ' + $piece) } }
        $stderr.Add((Get-DrillFenceClose))
    }
    # At most 60 lines by construction: the head is at most 19 lines, the tail 3, the body stops at its budget
    # and standard error at what is left. Every line is escaped and cut to the width.
    $all = New-Object Collections.Generic.List[string]
    foreach ($section in @($head,$body,$stderr,$tail)) { foreach ($line in $section) { $all.Add((Limit-DrillLine $line $width)) } }
    return $all.ToArray()
}
