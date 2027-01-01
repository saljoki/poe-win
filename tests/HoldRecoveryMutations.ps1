# #176: targeted mutation evidence for the owner's verified release of usage and sign-in account holds. Each mutation
# removes or weakens one guard in a scratch copy of src and tests; at least one named suite must then fail, and the first
# failing assertion is reported. Suites: the Alpha store checks, the hold recovery host checks, the Alpha host checks, the
# desktop roundtable checks and the portable seat runtime checks. Requires PowerShell 7 and the .NET 10 SDK. Offline: fixture
# seats, temporary A02 seat hold records and local SQLite only; no provider client is started. -Only runs the named mutations.
param([string[]] $Only = @())
$ErrorActionPreference = 'Stop'
$repo = (Get-Item -LiteralPath $PSScriptRoot).Parent.FullName
$head = git -C $repo rev-parse HEAD
$changed = @(git -C $repo status --porcelain -- src tests).Count
Write-Output "Hold recovery mutations on $([Runtime.InteropServices.RuntimeInformation]::OSDescription), SDK $(dotnet --version), HEAD $head, $changed changed paths under src and tests"

$S = [pscustomobject]@{ Project = 'tests/Poe.Collaboration.Store.Tests'; Args = @('--alpha-only') }
$I = [pscustomobject]@{ Project = 'tests/Poe.Collaboration.Integration.Tests'; Args = @('--alpha-holds') }
$H = [pscustomobject]@{ Project = 'tests/Poe.Collaboration.Integration.Tests'; Args = @('--alpha-host') }
$R = [pscustomobject]@{ Project = 'tests/Poe.Runtime.Windows.Collaboration.Tests'; Args = @() }
$D = [pscustomobject]@{ Project = 'tests/Poe.Collaboration.Integration.Tests'; Args = @('--desktop-roundtable') }
$store = 'src/Poe.Collaboration.Store/AlphaHoldPersistence.cs'
$index = 'src/Poe.Collaboration.Store/AlphaPersistence.cs'
$recovery = 'src/PoeWin/AlphaHoldRecovery.cs'
$rooms = 'src/PoeWin/AlphaRooms.cs'
$routes = 'src/PoeWin/AlphaRoomsEndpoints.cs'
$desktop = 'src/PoeWin/DesktopRoundtable.cs'
$a02 = 'src/Poe.Runtime.Windows.Collaboration/SeatUsageHoldFile.cs'
function M($name, $file, $from, $to, $suites, $occurrence = 1, $count = 1) {
    [pscustomobject]@{ Name = $name; File = $file; From = $from; To = $to; Suites = $suites; Occurrence = $occurrence; Count = $count; At = -1 }
}
$mutations = @(
    # Store guards (A03)
    M 'foreign owner reaches the hold' $store 'WHERE h.room=$1 AND h.seq=$2 AND o.owner=$3' 'WHERE h.room=$1 AND h.seq=$2 AND $3 IS NOT NULL' @($S)
    M 'another account or provider releases' $store 'Require(hold.AccountId == accountOf(request.AccountKey), ErrorCode.Denied);' '' @($S, $I)
    M 'hold reason not matched' $store 'Require(hold.Reason == request.Reason, ErrorCode.Denied);' '' @($S, $I)
    M 'Unknown on the account ignored' $store 'Require(outstanding.All(h => h.Reason != AlphaHoldReason.Unknown), ErrorCode.Denied);' '' @($S, $I)
    M 'a second current hold ignored' $store 'Require(outstanding is [var only] && only.RoomId == hold.RoomId && only.Sequence == hold.Sequence, ErrorCode.StaleVersion);' '' @($S)
    M 'early reset accepted' $store 'reset > hold.HeldUtc && reset <= now' 'reset <= now' @($S, $I)
    M 'future reset accepted' $store 'reset > hold.HeldUtc && reset <= now' 'reset > hold.HeldUtc' @($S, $I)
    M 'sign-in confirmation not required' $store 'Require(request.SignInConfirmed, ErrorCode.Denied);' '' @($S, $I)
    M 'usage released without A02 clearance evidence' $store 'Require(evidence.ReadyObservedUtc is null && evidence.SeatHoldClearedUtc is' 'Require(true || evidence.ReadyObservedUtc is null && evidence.SeatHoldClearedUtc is' @($S)
    M 'sign-in released without a Ready observation' $store 'Require(evidence.SeatHoldClearedUtc is null && evidence.ReadyObservedUtc is' 'Require(true || evidence.SeatHoldClearedUtc is null && evidence.ReadyObservedUtc is' @($S)
    M 'stale Ready observation accepted' $store 'now - ready <= AlphaReadyWindow' 'now - ready <= TimeSpan.MaxValue' @($S)
    M 'releases ignored' $store 'const string AlphaUnreleased = "NOT EXISTS(SELECT 1 FROM alpha_releases r WHERE r.room=h.room AND r.hold=h.seq)";' 'const string AlphaUnreleased = "1";' @($S, $I)
    M 'release masks the whole account' $store 'r.room=h.room AND r.hold=h.seq' 'r.account=h.account' @($S, $I)
    M 'unexplained legacy holds ignored' $store 'SELECT EXISTS(SELECT 1 FROM alpha_quarantine x WHERE' 'SELECT 0 AND EXISTS(SELECT 1 FROM alpha_quarantine x WHERE' @($S)
    M 'hold settlement not indexed' $index 'q.Execute("INSERT OR IGNORE INTO alpha_holds VALUES($1,$2,$3,$4,$5,$6)", config.RoomId, entry.Sequence, seat, account,' 'if (entry.Sequence < 0) q.Execute("INSERT OR IGNORE INTO alpha_holds VALUES($1,$2,$3,$4,$5,$6)", config.RoomId, entry.Sequence, seat, account,' @($S, $I)
    # Host guards (A01)
    M 'unenrolled account key accepted' $recovery 'if (group.Length == 0) throw new ContractException(ErrorCode.NotFound);' '' @($I)
    M 'unended A02 launch cleared' $recovery 'if (seats.Usage == "unended") return (Unended, ErrorCode.Denied);' '' @($I)
    M 'A02 hold not cleared' $recovery 'try { seat.ClearUsageHold(new SeatHoldClearance(seat.Key, reset, UnendedLaunchesReviewed: false, cleared)); }' 'try { }' @($I)
    M 'route clears with a launch review' $recovery 'SeatUsageHoldFile.ClearWithoutUnendedLaunches(holdDirectory, Key, clearance, clock);' 'SeatUsageHoldFile.Clear(holdDirectory, Key, clearance with { UnendedLaunchesReviewed = true }, clock);' @($I)
    M 'A02 hold not read again' $recovery 'if (Read(seat) is not { Held: false, Pending.Count: 0 }) throw new ContractException(ErrorCode.Unavailable);' '' @($I)
    M 'sign-in released without Ready' $recovery 'if (seats.Statuses.Any(s => s!.Availability != NativeSeatAvailability.Ready)) return (NotReady, ErrorCode.InvalidState);' '' @($I)
    # Codex review of #199, B1: the list and the route decide from every seat on the key
    M 'only the first seat observed' $recovery 'foreach (var seat in group)' 'foreach (var seat in group.Take(1))' @($I)
    M 'seat Unknown ignored for a usage hold' $recovery 'if (seats.Statuses.Any(s => s?.Availability == NativeSeatAvailability.Unknown)) return (SeatUnknown, ErrorCode.InvalidState);' '' @($I)
    M 'unreadable seat status ignored for a usage hold' $recovery 'if (seats.Statuses.Any(s => s is null)) return (SeatUnavailable, ErrorCode.Unavailable);' '' @($I) 1 2
    M 'list ignores the seat decision' $recovery ': SeatBlocked(hold.Reason, seats)?.Reason;' ': null;' @($I)
    M 'store write abandoned after the A02 clearance' $recovery 'var release = await rooms.ReleaseHoldAsync(owner, key, request, evidence, CancellationToken.None);' 'var release = await rooms.ReleaseHoldAsync(owner, key, request, evidence, ct);' @($I)
    M 'legacy provider holds ignored' $recovery 'return [.. Group(seat.Key.Id).Select(s => providerOf(s.AgentId)).OfType<Guid>().Prepend(providerId)' 'return [.. Enumerable.Empty<Guid>()' @($I)
    M 'legacy holds not shared across the key' $recovery 'return [.. Group(seat.Key.Id).Select(s => providerOf(s.AgentId)).OfType<Guid>().Prepend(providerId)' 'return [.. Enumerable.Empty<Guid>().Prepend(providerId)' @($I)
    M 'released past a legacy hold' $recovery 'if (!(await LegacyHoldsAsync(group, ct)).IsEmpty) throw new ContractException(ErrorCode.Denied);' '' @($I)
    M 'native account keyed by provider GUID' $recovery 'Seat(agentId) is { } seat ? AlphaAccounts.FromHoldKey(seat.Key.Id) : providerId;' 'providerId;' @($I)
    M 'Start admits an unready seat' $rooms 'await RequireReadyAsync(room.Participants, ct);' '' @($I) 1 2
    M 'a turn is dispatched with an unready seat' $rooms 'await RequireReadyAsync(room.Participants, ct);' '' @($H) 2 2
    M 'Start checks only the recorded accounts' $rooms 'if (inventory.TryGetValue(participant.AgentId, out var entry) && await HoldAsync(entry, ct) is not null)' 'if (participant.AgentId == Guid.Empty && inventory.TryGetValue(participant.AgentId, out var entry) && await HoldAsync(entry, ct) is not null)' @($I)
    M 'unready seat selectable' $rooms 'bool eligible = native is null or NativeSeatAvailability.Ready &&' 'bool eligible = true &&' @($I)
    # Desktop roundtable: the owner's sign-in confirmation
    M 'desktop confirms for any reviewer' $store 'Require(hold.AccountId == accountOf(request.AccountKey), ErrorCode.Denied);' '' @($D)
    M 'desktop hold keyed as an Alpha account' $desktop 'HasUnsuccessfulSettlement, AlphaAccounts.FromDesktopHoldKey);' 'HasUnsuccessfulSettlement);' @($D)
    M 'desktop confirms without Ready' $desktop 'if (status.Availability != NativeSeatAvailability.Ready) throw new ContractException(ErrorCode.InvalidState);' '' @($D)
    M 'desktop offers a release before Ready' $desktop 'signIn && native?.Availability == NativeSeatAvailability.Ready &&' 'signIn &&' @($D)
    M 'desktop offers a release the clock forbids' $desktop 'if (only.HeldUtc <= clock.GetUtcNow()) releasable = only;' 'if (only.HeldUtc != default) releasable = only;' @($D)
    M 'desktop confirmation open to another caller' $desktop 'RequireOwner(caller);' '' @($D) 2 9
    # Seat runtime (A02): the route's clearance refuses any unended launch under the lock of its write
    M 'A02 erases a launch it was not asked to review' $a02 'if (!reviewed && r.Pending.Length != 0)' 'if (!reviewed && r.Pending.Length < 0)' @($R, $I)
    # Route (A01): only inside the operator-certificate group, with its Origin check
    M 'route outside the operator filter' $routes 'MapAccountHolds(group, host);' 'MapAccountHolds(endpoints.MapGroup(Prefix), host);' @($I)
    M 'Origin not checked' $routes 'request.Headers.Origin[0] != origin.GetLeftPart(UriPartial.Authority) ||' 'false ||' @($I)
)
# A search text that the source has outgrown is found here, for every mutation, and not after the suites of those before it.
foreach ($m in $mutations) {
    $original = [IO.File]::ReadAllText((Join-Path $repo $m.File))
    $at = -1; $found = 0
    for ($next = $original.IndexOf($m.From, [StringComparison]::Ordinal); $next -ge 0; $next = $original.IndexOf($m.From, $next + 1, [StringComparison]::Ordinal)) {
        $found++
        if ($found -eq $m.Occurrence) { $at = $next }
    }
    if ($found -ne $m.Count -or $at -lt 0) { throw "$($m.Name): expected $($m.Count) matches in $($m.File), found $found" }
    $m.At = $at
}
if ($Only.Count) {
    # pwsh -File passes a comma list as one string.
    $Only = @($Only | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    $unknown = @($Only | Where-Object { $mutations.Name -notcontains $_ })
    if ($unknown.Count) { throw "Unknown mutations: $($unknown -join ', ')" }
    $mutations = @($mutations | Where-Object { $Only -contains $_.Name })
}

function Invoke-Suite($work, $suite) {
    $PSNativeCommandUseErrorActionPreference = $false
    $output = & dotnet run --project (Join-Path $work $suite.Project) -c Release -- @($suite.Args) 2>&1 | ForEach-Object { "$_" }
    if ($output -match 'error CS\d+') { throw "Does not compile: $(@($output -match 'error CS\d+')[0])" }
    $failure = @($output | Where-Object { $_ -match '^FAIL |Unhandled exception\.' } | Select-Object -First 1)
    [pscustomobject]@{ Passed = ($LASTEXITCODE -eq 0); Failure = if ($failure.Count) { $failure[0] } else { "exit $LASTEXITCODE" } }
}

$work = [IO.Directory]::CreateTempSubdirectory('poe-hold-mutations-').FullName
try {
    foreach ($part in 'src', 'tests') {
        $source = Join-Path $repo $part
        Get-ChildItem -LiteralPath $source -Recurse -File | Where-Object { $_.FullName.Substring($source.Length) -notmatch '[\\/](bin|obj)[\\/]' } | ForEach-Object {
            $target = Join-Path (Join-Path $work $part) $_.FullName.Substring($source.Length)
            New-Item -ItemType Directory -Force -Path (Split-Path $target) | Out-Null
            Copy-Item -LiteralPath $_.FullName -Destination $target
        }
    }
    foreach ($suite in $S, $I, $H, $D, $R) {
        $baseline = Invoke-Suite $work $suite
        if (-not $baseline.Passed) { throw "Baseline $($suite.Project) failed: $($baseline.Failure)" }
        Write-Output "baseline $($suite.Project) $($suite.Args -join ' ') passed"
    }
    $results = foreach ($m in $mutations) {
        $path = Join-Path $work $m.File
        $original = [IO.File]::ReadAllText($path)
        [IO.File]::WriteAllText($path, $original.Substring(0, $m.At) + $m.To + $original.Substring($m.At + $m.From.Length))
        try {
            $evidence = $null
            foreach ($suite in $m.Suites) {
                $run = Invoke-Suite $work $suite
                if (-not $run.Passed) { $evidence = "$(Split-Path $suite.Project -Leaf): $($run.Failure)"; break }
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
