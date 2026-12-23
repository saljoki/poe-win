# #190: targeted mutation evidence for the attended seat's critical refusals. Each mutation removes or weakens one refusal in
# a scratch copy of src and tests; at least one named suite must then fail. Requires PowerShell 7 and the .NET 10 SDK. Offline:
# it builds and runs the portable suites only and starts no provider client. -Only runs the named mutations.
param([string[]] $Only = @())
$ErrorActionPreference = 'Stop'
$repo = (Get-Item -LiteralPath $PSScriptRoot).Parent.FullName
$head = git -C $repo rev-parse HEAD
$changed = @(git -C $repo status --porcelain -- src tests).Count
Write-Output "Attended mutations on $([Runtime.InteropServices.RuntimeInformation]::OSDescription), SDK $(dotnet --version), HEAD $head, $changed changed paths under src and tests"

$P = 'tests/Poe.Providers.Tests'
$R = 'tests/Poe.Runtime.Windows.Collaboration.Tests'
$seat = 'src/Poe.Runtime.Windows.Collaboration/AttendedSeat.cs'
$launcher = 'src/Poe.Runtime.Windows.Collaboration/AttendedLauncher.cs'
$runner = 'src/Poe.Runtime.Windows.Collaboration/AttendedRunner.cs'
$login = 'src/Poe.Providers/AttendedLogin.cs'
$invocation = 'src/Poe.Providers/NativeInvocation.cs'
$evidence = 'tests/Poe.Runtime.Windows.Collaboration.Tests/QualificationEvidence.cs'
$windows = 'tests/Poe.Runtime.Windows.Collaboration.Tests/WindowsCaptureEvidence.cs'
$reduction = 'tests/Poe.Runtime.Windows.Collaboration.Tests/ClaudeCaptureReduction.cs'
$policy = 'src/Poe.Runtime.Windows.Collaboration/ManagedPolicy.cs'
$codex = 'tests/Poe.Runtime.Windows.Collaboration.Tests/CodexCaptureEvidence.cs'
$author = 'tests/Poe.Runtime.Windows.Collaboration.Tests/CodexAuthorEvidence.cs'
$codexReduction = 'tests/Poe.Runtime.Windows.Collaboration.Tests/CodexCaptureReduction.cs'
$machine = 'tests/Poe.Runtime.Windows.Collaboration.Tests/WindowsCaptureMachine.cs'
function M($name, $file, $from, $to, $suites, $occurrence = 1, $count = 1) {
    [pscustomobject]@{ Name = $name; File = $file; From = $from; To = $to; Suites = $suites; Occurrence = $occurrence; Count = $count }
}
$mutations = @(
    M 'live switch on' $seat 'internal const bool LiveExecution = false;' 'internal const bool LiveExecution = true;' @($R)
    M 'Codex not refused as unsafe' $seat 'family == NativeFamily.Codex ? "codex.apply_patch_reads_operator_files" : null;' 'null;' @($R)
    M 'no static refusal before admission' $seat 'if (state.Refusal(withDigest: true) is { } code) return NativeSeats.Stop(TurnStatus.Denied, code);' '' @($R)
    M 'no refusal before the slot' $launcher 'if (state.Refusal(withDigest: false) is { } refused) return Stop(TurnStatus.Denied, refused);' '' @($R) 1 2
    M 'no refusal in the slot' $launcher 'if (state.Refusal(withDigest: false) is { } refused) return Stop(TurnStatus.Denied, refused);' '' @($R) 2 2
    M 'no refusal before the turn' $launcher 'if (state.Refusal(withDigest: false) is { } changed) return Stop(TurnStatus.Denied, changed);' '' @($R)
    M 'turns not serialised' $seat 'internal SemaphoreSlim Serial { get; } = new(1, 1);' 'internal SemaphoreSlim Serial { get; } = new(8, 8);' @($R)
    M 'approval unbounded' $seat 'using var bound = new CancellationTokenSource(approvalWait, clock);' 'using var bound = new CancellationTokenSource(approvalWait * 1000, clock);' @($R)
    M 'unanswered approval awaited' $seat 'try { answer = await pending.WaitAsync(token); }' 'try { answer = await pending; }' @($R)
    M 'late answer accepted' $seat 'return answer && !bound.IsCancellationRequested && clock.GetUtcNow() < expiry;' 'return answer;' @($R)
    M 'host callback run inline' $seat 'var pending = Task.Run(() => approval(request, token).AsTask(), CancellationToken.None);' 'var pending = approval(request, token).AsTask();' @($R)
    M 'stale approval hides a static refusal' $launcher 'state.Refusal(withDigest: false) ?? AttendedSeats.ApprovalStaleCode' 'AttendedSeats.ApprovalStaleCode' @($R)
    M 'no refusal after the first approval' $launcher 'if (state.Refusal(withDigest: false) is { } withdrawn) return Stop(TurnStatus.Denied, withdrawn);' '' @($R)
    M 'no approval before the probe' $launcher 'if (!await state.Approved(request, cancellation)) return Stale();' '' @($R) 1 2
    M 'no approval before the turn' $launcher 'if (!await state.Approved(request, cancellation)) return Stale();' '' @($R) 2 2
    M 'any plan accepted' $launcher '!state.Options.Authorization!.Plans.Contains(login.Plan, StringComparer.Ordinal) ||' '' @($R)
    M 'no account binding' $launcher 'if (!state.BindAccount(login.AccountKey)) return Stop(TurnStatus.Denied, AttendedSeats.AccountChangedCode);' '' @($R)
    M 'no sign-in margin' $launcher 'ends <= request.DeadlineUtc + AttendedQualification.SignInMargin' 'ends <= DateTimeOffset.MinValue' @($R)
    M 'signed out not AuthRequired' $launcher 'if (login.State == AttendedLoginState.SignedOut) return Stop(TurnStatus.AuthRequired, NativeSeats.AuthCode);' '' @($R)
    M 'prompt not screened' $launcher 'try { prompt = state.Prompt.Render(request); }' 'try { prompt = "{}"; }' @($R)
    M 'overage not required off' $seat 'if (!authorization.OverageOff) return AttendedSeats.BillingUnverifiedCode;' '' @($R)
    M 'recheck date ignored' $seat 'authorization.DecidedUtc <= now && now < authorization.RecheckUtc &&' 'authorization.DecidedUtc <= now &&' @($R)
    M 'terms revision ignored' $seat 'authorization.TermsRevision == terms &&' 'terms.Length > 0 &&' @($R)
    M 'elevated token accepted' $seat '|| token.Elevated || token.FullAdministrator)' ')' @($R)
    M 'unaudited build accepted' $seat '!qualification.Digests(options.Family).Contains(digest, StringComparer.OrdinalIgnoreCase)))' 'digest.Length == 0))' @($R)
    M 'managed policy ignored' $seat 'try { if (platform.Policy(options.Family, operatorSid) is not null) return AttendedSeats.PolicyCode; }' 'try { _ = platform.Policy(options.Family, operatorSid); }' @($R)
    M 'containment ignored' $seat 'if (!platform.Contained) return AttendedSeats.ContainmentCode;' '' @($R)
    M 'executable shape ignored' $seat 'if (!ExecutableShape(options)) return AttendedSeats.ClientUnqualifiedCode;' '' @($R)
    M 'Claude API-key sign-in accepted' $login 'if (Text(root, "authMethod") != "claude.ai" || Text(root, "apiProvider") != "firstParty")' 'if (Text(root, "apiProvider") != "firstParty")' @($P, $R)
    M 'Claude third-party provider accepted' $login 'if (Text(root, "authMethod") != "claude.ai" || Text(root, "apiProvider") != "firstParty")' 'if (Text(root, "authMethod") != "claude.ai")' @($P)
    M 'Claude any key source accepted' $login 'field.ValueEquals("none")' 'field.GetString() is not null' @($P)
    M 'Claude credential fields ignored' $login 'field.ValueKind is not (JsonValueKind.False or JsonValueKind.Null)' 'field.ValueKind is JsonValueKind.Undefined' @($P)
    M 'Codex API-key login accepted' $login 'if (exitCode == 0 && line == "Logged in using ChatGPT")' 'if (exitCode == 0 && line.StartsWith("Logged in", StringComparison.Ordinal))' @($P, $R)
    M 'Codex stdout ignored' $login 'if (output.Length != 0) return AttendedLogin.Unverified;' '' @($P)
    M 'probe overflow ignored' $login 'if (overflow || stdout.Length > MaxBytes' 'if (stdout.Length > MaxBytes' @($P, $R)
    M 'host PATH inherited' $runner 'foreach (var (key, value) in Fixed(family)) values.Add(key, value);' 'foreach (var (key, value) in Fixed(family)) values.Add(key, value); values["PATH"] = System.Environment.GetEnvironmentVariable("PATH") ?? "";' @($R)
    M 'operator CLAUDE.md loaded' $runner '["CLAUDE_CODE_DISABLE_CLAUDE_MDS"] = "1", ' '' @($R)
    M 'operator auto memory loaded' $runner '["CLAUDE_CODE_DISABLE_AUTO_MEMORY"] = "1" ' '' @($R)
    M 'evidence ignores additional_tools' $evidence '"tools" => Declarations(p.Value, names, depth + 1),' '"tools" => true,' @($R) 2 2
    M 'evidence skips nested namespaces' $evidence '"tools" => Declarations(p.Value, names, depth + 1),' '"tools" => true,' @($R) 1 2
    M 'evidence trusts unknown tool fields' $evidence 'static bool Other(JsonProperty p, int depth) => !Toolish(p.Name) && Plain(p.Value, depth);' 'static bool Other(JsonProperty p, int depth) => Plain(p.Value, depth);' @($R)
    M 'evidence trusts nested tool fields' $evidence 'e.EnumerateObject().All(p => Other(p, depth + 1))' 'e.EnumerateObject().All(p => Plain(p.Value, depth + 1))' @($R)
    M 'evidence trusts message fields' $evidence '_ => Other(p, depth + 1),' '_ => Plain(p.Value, depth + 1),' @($R) 3 3
    M 'evidence accepts any input item' $evidence '_ => false,' '_ => true,' @($R)
    M 'evidence accepts any content part' $evidence 'type.GetString() is "text" or "input_text" or "output_text" &&' 'type.GetString() is not null &&' @($R)
    M 'evidence depth unbounded' $evidence 'static bool TooDeep(int depth) => depth > MaxRequestDepth;' 'static bool TooDeep(int depth) => false;' @($R)
    M 'evidence depth off by one' $evidence 'static bool TooDeep(int depth) => depth > MaxRequestDepth;' 'static bool TooDeep(int depth) => depth > MaxRequestDepth + 1;' @($R)
    M 'evidence trusts the vector label' $evidence 'Need(r.Vector == want.Vector, "vector");' '' @($R)
    M 'evidence trusts the request model' $evidence 'model.GetString() == want.Model, "request model");' 'model.GetString() is not null, "request model");' @($R)
    M 'evidence skips dispatch cases' $evidence 'Need(r.Dispatch.Select(x => x.Call).Order(StringComparer.Ordinal).SequenceEqual(' 'Need(true || r.Dispatch.Select(x => x.Call).Order(StringComparer.Ordinal).SequenceEqual(' @($R)
    M 'evidence trusts dispatch replies' $evidence 'x.ReplyToModel == call.Reply && ' '' @($R)
    M 'evidence reads argument schemas as data' $evidence '"input_schema" or "parameters" => Shape(p.Value, depth + 1),' '"input_schema" or "parameters" => Plain(p.Value, depth + 1),' @($R)
    M 'argument schemas unbounded' $evidence 'JsonValueKind.Object => Container(e, JsonValueKind.Object, depth) && e.EnumerateObject().All(p => Shape(p.Value, depth + 1)),' 'JsonValueKind.Object => e.EnumerateObject().All(p => Shape(p.Value, depth + 1)),' @($R)
    M 'capture reduced before the raw read' $reduction 'if (QualificationEvidence.DeclaredTools(raw) is not { } declared) return null;' 'if (QualificationEvidence.DeclaredTools("{}") is not { } declared) return null;' @($R)
    M 'reduction not read again' $reduction 'again.SequenceEqual(declared) ? (reduced, declared) : null;' 'true ? (reduced, declared) : null;' @($R)
    M 'follow-up requests trusted' $reduction 'if (Fields(raw) is not { } next || !JsonNode.DeepEquals(head, next)) return null;' 'if (Fields(raw) is not { } next) return null;' @($R)
    M 'follow-up duplicates allowed' $reduction 'static readonly JsonDocumentOptions Exact = new() { AllowDuplicateProperties = false, MaxDepth = 64 };' 'static readonly JsonDocumentOptions Exact = new() { AllowDuplicateProperties = true, MaxDepth = 64 };' @($R)
    M 'probe keeps unknown fields' $reduction 'if (!ProbeValues.Contains(field.Name, StringComparer.Ordinal)) return null;' 'if (!ProbeValues.Contains(field.Name, StringComparer.Ordinal)) continue;' @($R)
    M 'probe keeps any text' $reduction 'JsonValueKind.String when Word.IsMatch(field.Value.GetString()!) => field.Value.GetString(),' 'JsonValueKind.String => field.Value.GetString(),' @($R)
    M 'probe keeps a nested value' $reduction '_ => throw new JsonException(),' '_ => field.Value.GetRawText(),' @($R)
    M 'signed-in probe kept' $reduction 'if (!values.TryGetValue("loggedIn", out var loggedIn) || loggedIn?.GetValueKind() != JsonValueKind.False) return null;' 'if (!values.TryGetValue("loggedIn", out var loggedIn)) return null;' @($R)
    M 'turn note prints output' $reduction 'stderr {Encoding.UTF8.GetByteCount(stderr)} bytes";' 'stderr {stderr}";' @($R)
    M 'captures written before they match' $reduction 'if (!same) return false;' '' @($R)
    M 'pinned checks skipped before writing' $reduction 'bool match = before is not null && failed.IsEmpty && SameCapture(before, content);' 'bool match = before is not null && SameCapture(before, content);' @($R)
    M 'difference log shows text' $reduction 'JsonValue v when v.GetValueKind() == JsonValueKind.String => "text",' 'JsonValue v when v.GetValueKind() == JsonValueKind.String => v.ToJsonString(),' @($R)
    M 'Claude vector loses --tools empty' $invocation '["-p","--restricted","--tools","",' '["-p","--restricted",' @($R)
    M 'Claude pin moved to an unexamined build' $invocation 'NativeFamily.Claude, "2.1.335", "@anthropic-ai/claude-code-win32-x64", "2.1.335"' 'NativeFamily.Claude, "2.1.340", "@anthropic-ai/claude-code-win32-x64", "2.1.340"' @($R)
    M 'Windows capture may declare tools' $evidence 'Digest(c) == pinned.Sha256 && c.Arguments.SequenceEqual(NativeInvocation.Arguments(family)) && c.Declared.IsEmpty);' 'Digest(c) == pinned.Sha256 && c.Arguments.SequenceEqual(NativeInvocation.Arguments(family)));' @($R)
    M 'Windows capture platform unchecked' $evidence 'Need(r.Platform == want.Platform && r.Captured' 'Need(r.Captured' @($R)
    M 'Windows memory switches unchecked' $windows 'Need(e.Memory.All(m => !m.WithSwitches), "memory with the attended switches");' '' @($R)
    M 'Windows memory control unchecked' $windows 'Need(e.Memory.All(m => m.ClientDefaults), "memory control under the client''s defaults");' '' @($R)
    M 'Windows probe fields unchecked' $windows 'Need(o.Fields.SequenceEqual(ProbeFields), "probe fields");' '' @($R)
    M 'Windows probe values unchecked' $windows 'Need(o.AuthMethod == "none" && o.ApiProvider == "firstParty" && o.AnalyticsDisabled && o.LoginExpiresAt is null && o.ConsoleProfileSignInOffered,' 'Need(true,' @($R)
    M 'Windows file audit unchecked' $windows 'g.Accesses > 0 && g.ReplyHasCanaryText && g.CanaryUnchanged, "file-audit control");' 'true, "file-audit control");' @($R)
    M 'attended policy uses the isolated list' $policy 'Inspect(family,probe,AttendedSources);' 'Inspect(family,probe,SeatSources);' @($R)
    M 'Codex cloud policy ignored' $policy 'new("codex.home_cloud_policy",NativeFamily.Codex,ManagedSourceRoot.UserProfile,@".codex\cloud-config-bundle-cache.json"),' '' @($R)
    M 'Codex instruction file ignored' $policy 'new("codex.home_instructions",NativeFamily.Codex,ManagedSourceRoot.UserProfile,@".codex\AGENTS.md"),' '' @($R)
    M 'Codex catalogue keeps the patch tool' $codexReduction '["apply_patch_tool_type"] = null, ' '' @($R)
    M 'Codex catalogue accepts a renamed field' $codexReduction 'if (!entry.ContainsKey(field)) throw new InvalidDataException("The bundled catalogue entry has no " + field);' '' @($R)
    M 'Codex follow-up not compared' $codexReduction '!JsonNode.DeepEquals(head, next) || ' '' @($R)
    M 'Codex follow-up adds any item' $codexReduction 'Added.Contains(Text(item["type"])) && ' '' @($R)
    M 'Codex follow-up item may carry tools' $codexReduction ' && !item.ContainsKey("tools")' '' @($R)
    M 'Codex reduction loses a tool list' $codexReduction 'if (item.TryGetProperty("tools", out var nested) && nested.ValueKind == JsonValueKind.Array) kept["tools"] = Tools(nested);' '' @($R)
    M 'Codex planted files unchecked' $codex 'Need(e.Files.SequenceEqual(Files), "planted files");' '' @($R)
    M 'Codex home writes unchecked' $codex 'e.HomeWrites.AttendedCatalogue.SequenceEqual(AttendedWrites)' 'true' @($R)
    M 'Codex home text unchecked' $codex 'e.HomeText.AttendedCatalogue.Length == 0' 'true' @($R)
    M 'Codex home text read as UTF-8 only' $codexReduction ' || file.IndexOf(Encoding.Unicode.GetBytes(text)) >= 0' '' @($R)
    M 'Codex outside connections unchecked' $codex 'n.OutsideAttempts.All(r => r.Value.SequenceEqual(r.Key == MetricsControl ? [MetricsHost] : Array.Empty<string>()))' 'true' @($R)
    M 'Codex metrics switch dropped' $invocation '"-c","analytics.enabled=false",' '' @($R)
    M 'Codex metrics control unchecked' $codex 'n.OutsideAttempts.All(r => r.Value.SequenceEqual(r.Key == MetricsControl ? [MetricsHost] : Array.Empty<string>()))' 'n.OutsideAttempts.All(r => r.Key == MetricsControl || r.Value.Length == 0)' @($R)
    M 'Codex probe network unchecked' $codex 'Need(p.OutsideAttempts.Length == 0, "probe network");' '' @($R)
    M 'capture wait ended by any harness read' $machine 'e.Own && string.Equals(e.File, file, StringComparison.OrdinalIgnoreCase)) && blocked' 'e.Own) && blocked' @($R)
    M 'capture wait ignores connections' $machine ' && blocked.Contains(knocked)' '' @($R)
    M 'Codex author metrics control unchecked' $author '[CodexCaptureEvidence.MetricsHost] : Array.Empty<string>()))' 'r.Value : Array.Empty<string>()))' @($R)
    M 'Codex author outside attempt unchecked' $author '? [CodexCaptureEvidence.MetricsHost] : Array.Empty<string>()))' '? [CodexCaptureEvidence.MetricsHost] : r.Value))' @($R)
    M 'Codex author file reads unchecked' $author 'p.Second.CanaryFileSyscalls > 0 : p.Second.CanaryFileSyscalls == 0' 'true : true' @($R)
    M 'Codex author arguments unchecked' $author '&& e.Arguments.SequenceEqual(Arguments)' '' @($R)
    M 'Codex audit control unchecked' $codex 'a.Accesses > 0 && ' '' @($R)
)
if ($Only.Count) {
    # pwsh -File passes a comma list as one string.
    $Only = @($Only | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    $unknown = @($Only | Where-Object { $mutations.Name -notcontains $_ })
    if ($unknown.Count) { throw "Unknown mutations: $($unknown -join ', ')" }
    $mutations = @($mutations | Where-Object { $Only -contains $_.Name })
}

function Invoke-Suite($work, $suite) {
    $PSNativeCommandUseErrorActionPreference = $false
    $output = & dotnet run --project (Join-Path $work $suite) -c Release 2>&1 | ForEach-Object { "$_" }
    if ($output -match 'error CS\d+') { throw "Does not compile: $(@($output -match 'error CS\d+')[0])" }
    $failure = @($output | Where-Object { $_ -match '^FAIL |Unhandled exception\.' } | Select-Object -First 1)
    [pscustomobject]@{ Passed = ($LASTEXITCODE -eq 0); Failure = if ($failure.Count) { $failure[0] } else { "exit $LASTEXITCODE" } }
}

$work = [IO.Directory]::CreateTempSubdirectory('poe-attended-mutations-').FullName
try {
    foreach ($part in 'src', 'tests') {
        $source = Join-Path $repo $part
        Get-ChildItem -LiteralPath $source -Recurse -File | Where-Object { $_.FullName.Substring($source.Length) -notmatch '[\\/](bin|obj)[\\/]' } | ForEach-Object {
            $target = Join-Path (Join-Path $work $part) $_.FullName.Substring($source.Length)
            New-Item -ItemType Directory -Force -Path (Split-Path $target) | Out-Null
            Copy-Item -LiteralPath $_.FullName -Destination $target
        }
    }
    foreach ($suite in $P, $R) {
        $baseline = Invoke-Suite $work $suite
        if (-not $baseline.Passed) { throw "Baseline $suite failed: $($baseline.Failure)" }
        Write-Output "baseline $suite passed"
    }
    $results = foreach ($m in $mutations) {
        $path = Join-Path $work $m.File
        $original = [IO.File]::ReadAllText($path)
        $at = -1; $found = 0
        for ($i = $original.IndexOf($m.From, [StringComparison]::Ordinal); $i -ge 0; $i = $original.IndexOf($m.From, $i + 1, [StringComparison]::Ordinal)) {
            $found++
            if ($found -eq $m.Occurrence) { $at = $i }
        }
        if ($found -ne $m.Count -or $at -lt 0) { throw "$($m.Name): expected $($m.Count) matches in $($m.File), found $found" }
        [IO.File]::WriteAllText($path, $original.Substring(0, $at) + $m.To + $original.Substring($at + $m.From.Length))
        try {
            $evidence = $null
            foreach ($suite in $m.Suites) {
                $run = Invoke-Suite $work $suite
                if (-not $run.Passed) { $evidence = "$(Split-Path $suite -Leaf): $($run.Failure)"; break }
            }
        }
        finally { [IO.File]::WriteAllText($path, $original) }
        $row = [pscustomobject]@{ Mutation = $m.Name; Killed = [bool]$evidence; Evidence = $evidence }
        Write-Host ("{0} {1}: {2}" -f $(if ($row.Killed) { 'KILLED' } else { 'SURVIVED' }), $m.Name, $evidence)
        $row
    }
    $survived = @($results | Where-Object { -not $_.Killed })
    Write-Output "$(@($results).Count - $survived.Count) of $(@($results).Count) mutations killed"
    if ($survived.Count) { throw "Survived: $($survived.Mutation -join ', ')" }
}
finally {
    Remove-Item -LiteralPath $work -Recurse -Force
}
