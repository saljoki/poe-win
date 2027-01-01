# #176: targeted mutation evidence for the owner's verified release of usage, sign-in and Unknown account holds. Each mutation
# removes or weakens one guard in a scratch copy of src and tests; at least one named suite must then fail, and the first
# failing assertion is reported. Suites: the Alpha store checks, the hold recovery host checks, the Alpha host checks, the
# desktop roundtable checks and the portable seat runtime checks. Requires PowerShell 7 and the .NET 10 SDK. Offline: fixture
# seats, temporary A02 seat hold records, fixture process lists and local SQLite only; no provider client is started. -Only runs
# the named mutations.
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
$launches = 'src/Poe.Runtime.Windows.Collaboration/SeatLaunches.cs'
$launcher = 'src/Poe.Runtime.Windows.Collaboration/WindowsTurnLauncher.cs'
$broker = 'src/Poe.Runtime.Windows.Collaboration/SeatBroker.cs'
$watch = 'src/Poe.Runtime.Windows.Collaboration/SeatJobWatch.cs'
$ending = 'src/Poe.Runtime.Windows.Collaboration/SeatEnding.cs'
$contract = 'src/Poe.Collaboration.Engine/Peer/AlphaHolds.cs'
function M($name, $file, $from, $to, $suites, $occurrence = 1, $count = 1) {
    [pscustomobject]@{ Name = $name; File = $file; From = $from; To = $to; Suites = $suites; Occurrence = $occurrence; Count = $count; At = -1 }
}
$mutations = @(
    # Store guards (A03)
    M 'foreign owner reaches the hold' $store 'WHERE h.room=$1 AND h.seq=$2 AND o.owner=$3' 'WHERE h.room=$1 AND h.seq=$2 AND $3 IS NOT NULL' @($S)
    M 'another account or provider releases' $store 'Require(hold.AccountId == accountOf(request.AccountKey), ErrorCode.Denied);' '' @($S, $I)
    M 'hold reason not matched' $store 'Require(hold.Reason == request.Reason, ErrorCode.Denied);' '' @($S, $I)
    M 'Unknown on the account ignored' $store 'Require(outstanding.All(h => h.Reason != AlphaHoldReason.Unknown || h == hold), ErrorCode.Denied);' '' @($S, $I)
    M 'a second current hold ignored' $store 'Require(outstanding is [var only] && only.RoomId == hold.RoomId && only.Sequence == hold.Sequence, ErrorCode.StaleVersion);' '' @($S)
    M 'early reset accepted' $store 'reset > hold.HeldUtc && reset <= now' 'reset <= now' @($S, $I)
    M 'future reset accepted' $store 'reset > hold.HeldUtc && reset <= now' 'reset > hold.HeldUtc' @($S, $I)
    M 'sign-in confirmation not required' $store 'else Require(request.SignInConfirmed, ErrorCode.Denied);' '' @($S, $I)
    M 'usage released without A02 clearance evidence' $store 'AlphaHoldReason.UsageLimited => evidence is' 'AlphaHoldReason.UsageLimited => true || evidence is' @($S)
    M 'sign-in released without a Ready observation' $store 'AlphaHoldReason.AuthRequired => evidence is' 'AlphaHoldReason.AuthRequired => true || evidence is' @($S)
    M 'stale Ready observation accepted' $store 'now - ready <= AlphaReadyWindow' 'now - ready <= TimeSpan.MaxValue' @($S)
    M 'Unknown released without an ended client' $store 'AlphaHoldReason.Unknown => evidence is' 'AlphaHoldReason.Unknown => true || evidence is' @($S)
    M 'stale client check accepted' $store 'now - ended <= AlphaReadyWindow' 'now - ended <= TimeSpan.MaxValue' @($S)
    M 'future client check accepted' $store 'ended <= now && now - ended' 'now - ended' @($S)
    M 'an earlier clock keeps an Unknown hold' $store 'ended <= now && now - ended' 'ended >= hold.HeldUtc && ended <= now && now - ended' @($S)
    M 'other evidence accepted for Unknown' $store 'evidence is { SeatHoldClearedUtc: null, ReadyObservedUtc: null, ClientEndedUtc' 'evidence is { ClientEndedUtc' @($S)
    M 'an ended client accepted beside a clearance' $store 'evidence is { ReadyObservedUtc: null, ClientEndedUtc: null, SeatHoldClearedUtc' 'evidence is { ReadyObservedUtc: null, SeatHoldClearedUtc' @($S)
    M 'an ended client accepted beside Ready' $store 'evidence is { SeatHoldClearedUtc: null, ClientEndedUtc: null, ReadyObservedUtc' 'evidence is { SeatHoldClearedUtc: null, ReadyObservedUtc' @($S)
    M 'sign-in confirmation accepted for Unknown' $store 'if (hold.Reason == AlphaHoldReason.Unknown) Require(!request.SignInConfirmed);' 'if (hold.Reason == AlphaHoldReason.Unknown) { }' @($S)
    M 'reset time accepted for another hold' $store 'Require(request.LimitResetObservedUtc is null);' '' @($S)
    M 'saved requests get another digest' $contract 'DateTimeOffset? LimitResetObservedUtc = null, bool SignInConfirmed = false);' 'DateTimeOffset? LimitResetObservedUtc = null, bool SignInConfirmed = false, bool ClientEnded = false);' @($S)
    M 'releases ignored' $store 'const string AlphaUnreleased = "NOT EXISTS(SELECT 1 FROM alpha_releases r WHERE r.room=h.room AND r.hold=h.seq)";' 'const string AlphaUnreleased = "1";' @($S, $I)
    M 'release masks the whole account' $store 'r.room=h.room AND r.hold=h.seq' 'r.account=h.account' @($S, $I)
    M 'unexplained legacy holds ignored' $store 'SELECT EXISTS(SELECT 1 FROM alpha_quarantine x WHERE' 'SELECT 0 AND EXISTS(SELECT 1 FROM alpha_quarantine x WHERE' @($S)
    M 'hold settlement not indexed' $index 'q.Execute("INSERT OR IGNORE INTO alpha_holds VALUES($1,$2,$3,$4,$5,$6)", config.RoomId, entry.Sequence, seat, account,' 'if (entry.Sequence < 0) q.Execute("INSERT OR IGNORE INTO alpha_holds VALUES($1,$2,$3,$4,$5,$6)", config.RoomId, entry.Sequence, seat, account,' @($S, $I)
    # Host guards (A01)
    M 'unenrolled account key accepted' $recovery 'if (group.Length == 0) throw new ContractException(ErrorCode.NotFound);' '' @($I)
    M 'a hold offered while a client may still run' $recovery 'if (!seats.Ended) return (ClientUnconfirmed, ErrorCode.InvalidState);' '' @($I)
    M 'A02 hold not cleared' $recovery 'try { seat.ClearUsageHold(new SeatHoldClearance(seat.Key, reset, UnendedLaunchesReviewed: false, cleared)); }' 'try { }' @($I)
    M 'route clears with a launch review' $recovery 'SeatUsageHoldFile.ClearWithoutUnendedLaunches(holdDirectory, Key, clearance, clock);' 'SeatUsageHoldFile.Clear(holdDirectory, Key, clearance with { UnendedLaunchesReviewed = true }, clock);' @($I)
    M 'A02 hold not read again' $recovery 'if ((await ObserveAsync(group, CancellationToken.None)).Usage != "clear") throw new ContractException(ErrorCode.Unavailable);' '' @($I)
    M 'sign-in released without Ready' $recovery 'if (hold.Reason == AlphaHoldReason.AuthRequired && statuses.Any(s => s!.Availability != NativeSeatAvailability.Ready)) return (NotReady, ErrorCode.InvalidState);' '' @($I)
    M 'usage release waits for Ready' $recovery 'if (hold.Reason == AlphaHoldReason.AuthRequired && statuses.Any' 'if (statuses.Any' @($I)
    # Codex review of #199, B1: the list and the route decide from every seat on the key
    M 'only the first seat observed' $recovery 'foreach (var seat in group)' 'foreach (var seat in group.Take(1))' @($I)
    M 'seat Unknown ignored for a usage hold' $recovery 'if (statuses.Any(s => s!.Availability == NativeSeatAvailability.Unknown)) return (SeatUnknown, ErrorCode.InvalidState);' '' @($I)
    M 'unreadable seat status ignored' $recovery 'if (seats.Statuses.Any(s => s is null)) return (SeatUnavailable, ErrorCode.Unavailable);' 'seats = seats with { Statuses = [.. seats.Statuses.Where(s => s is not null)] };' @($I)
    M 'list ignores the seat decision' $recovery 'stored ?? SeatBlocked(h, seats)?.Reason)' 'stored)' @($I)
    M 'store write abandoned after the A02 clearance' $recovery 'var release = await rooms.ReleaseHoldAsync(owner, key, request, evidence, CancellationToken.None);' 'var release = await rooms.ReleaseHoldAsync(owner, key, request, evidence, ct);' @($I)
    M 'legacy provider holds ignored' $recovery 'return [.. Group(seat.Key.Id).Select(s => providerOf(s.AgentId)).OfType<Guid>().Prepend(providerId)' 'return [.. Enumerable.Empty<Guid>()' @($I)
    M 'legacy holds not shared across the key' $recovery 'return [.. Group(seat.Key.Id).Select(s => providerOf(s.AgentId)).OfType<Guid>().Prepend(providerId)' 'return [.. Enumerable.Empty<Guid>().Prepend(providerId)' @($I)
    M 'released past a legacy hold' $recovery 'if (!(await LegacyHoldsAsync(group, ct)).IsEmpty) throw new ContractException(ErrorCode.Denied);' '' @($I)
    M 'native account keyed by provider GUID' $recovery 'Seat(agentId) is { } seat ? accountOf(seat.Key.Id) : providerId;' 'providerId;' @($I)
    M 'another caller releases' $recovery 'RequireOwner(caller);' '' @($I) 3 3
    M 'another caller sees what can be released' $recovery 'RequireOwner(caller);' '' @($I) 2 3
    # Unknown, and the launches that a hold's release ends first: only on this host's own confirmation that the client has ended
    M 'an unqualified seat is released' $recovery 'if (seats.Statuses.Any(s => s?.Code == AlphaNativeSeat.QualificationRequired))' 'if (seats.Statuses.Length < 0)' @($I)
    M 'unreadable A02 record taken as a running client' $recovery 'if (seats.Usage == "unreadable") return (Unreadable, ErrorCode.Unavailable);' '' @($I)
    M 'Unknown waits for the seat and the clock' $recovery 'if (hold.Reason == AlphaHoldReason.Unknown) return null;' '' @($I)
    M 'client not looked for' $recovery ', group[0].LaunchesEnded(before));' ', true);' @($I)
    M 'a launch of this run taken as an earlier one' $recovery 'var before = earlier[group[0].Key.Id];' 'var before = Pending(group[0]);' @($I)
    M 'A02 launches left pending' $recovery 'if (observed.Usage == "unended")' 'if (observed.Usage.Length == 0)' @($I) 1 2
    M 'A02 refusal to end the launches ignored' $recovery 'if (!ended) throw new ContractException(ErrorCode.InvalidState);' '' @($I)
    M 'A02 launches not read again' $recovery 'if (observed.Usage == "unended") throw new ContractException(ErrorCode.Unavailable);' '' @($I)
    M 'release abandoned once the launches are ended' $recovery 'observed = await ObserveAsync(group, CancellationToken.None);' 'observed = await ObserveAsync(group, ct);' @($I)
    M 'seat not asked again once its launches are ended' $recovery 'if (SeatBlocked(hold, observed) is { } still) throw new ContractException(still.Code);' '' @($I)
    M 'a leftover launch keeps a hold of another kind' $recovery 'seats.Statuses.Where(s => seats.Usage != "unended" || s!.Availability != NativeSeatAvailability.Unknown).ToArray()' 'seats.Statuses.ToArray()' @($I)
    M 'two Unknown holds shown as ordinary ones' $recovery '(h.Sequence == 0 || holds.Length != 1)' 'h.Sequence == 0' @($I)
    M 'one of two other holds offered' $recovery 'holds.Length != 1 ? Multiple : null' 'null' @($I)
    M 'unexplained Unknown offered' $recovery '(h.Sequence == 0 || holds.Length != 1)' 'holds.Length != 1' @($I)
    M 'legacy Unknown not shown as Unknown' $recovery 'legacy.Any(h => h.Reason == AlphaHoldReason.Unknown) ||' '' @($I)
    # A hold that only the A02 record has
    M 'running turn listed as a hold' $recovery 'seats.Usage == "unended" && seats.Left && stored.IsEmpty' 'seats.Usage == "unended" && stored.IsEmpty' @($I)
    M 'lost turn listed twice' $recovery 'seats.Usage == "unended" && seats.Left && stored.IsEmpty' 'seats.Usage == "unended" && seats.Left' @($I)
    M 'stored limit listed twice' $recovery 'stored.Any(h => h.Reason == AlphaHoldReason.UsageLimited) ? null : ' '' @($I)
    M 'hold in the A02 record not listed' $recovery 'if (SeatOnly(holds.AddRange(legacy), seats) is { } only)' 'if (SeatOnly(holds.AddRange(legacy), seats) is { Sequence: < 0 } only)' @($I)
    M 'A02 hold offered past a legacy hold' $recovery 'legacy.IsEmpty ? SeatBlocked(only, seats)?.Reason : Legacy' 'SeatBlocked(only, seats)?.Reason' @($I)
    M 'A02 hold released as another kind' $recovery 'if (request.Reason != hold.Reason) throw new ContractException(ErrorCode.Denied);' '' @($I)
    M 'A02 limit released with a local time' $recovery 'request.LimitResetObservedUtc is { Offset.Ticks: not 0 }' 'false' @($I)
    M 'A02 limit released without a reset time' $recovery 'request.SignInConfirmed || request.LimitResetObservedUtc is not null != (hold.Reason == AlphaHoldReason.UsageLimited)' 'request.SignInConfirmed' @($I)
    M 'a blocked hold hides one that can be released' $recovery 'holds.Where(h => h.Blocked is null).Concat(holds).FirstOrDefault()' 'holds.FirstOrDefault()' @($I)
    M 'Start admits an unready seat' $rooms 'await RequireReadyAsync(room.Participants, ct);' '' @($I) 1 2
    M 'a turn is dispatched with an unready seat' $rooms 'await RequireReadyAsync(room.Participants, ct);' '' @($H) 2 2
    M 'Start checks only the recorded accounts' $rooms 'if (inventory.TryGetValue(participant.AgentId, out var entry) && await HoldAsync(entry, ct) is not null)' 'if (participant.AgentId == Guid.Empty && inventory.TryGetValue(participant.AgentId, out var entry) && await HoldAsync(entry, ct) is not null)' @($I)
    M 'unready seat selectable' $rooms 'bool eligible = native is null or NativeSeatAvailability.Ready &&' 'bool eligible = true &&' @($I)
    # Desktop roundtable: the same releases, from the desktop window
    M 'desktop confirms for any reviewer' $store 'Require(hold.AccountId == accountOf(request.AccountKey), ErrorCode.Denied);' '' @($D)
    M 'desktop hold keyed as an Alpha account' $desktop 'HasUnsuccessfulSettlement, AlphaAccounts.FromDesktopHoldKey);' 'HasUnsuccessfulSettlement);' @($D)
    M 'desktop confirms without Ready' $recovery 'if (hold.Reason == AlphaHoldReason.AuthRequired && statuses.Any(s => s!.Availability != NativeSeatAvailability.Ready)) return (NotReady, ErrorCode.InvalidState);' '' @($D)
    M 'reviewer not ready at its first start stays off' $desktop 'registry.List(owner, null, RoomApi.MaxPageSize).FirstOrDefault(a => a.AgentId == agentId) ??' '' @($D)
    M 'reviewer first seen on hold stays off after its release' $desktop 'await InitializeRegistryAsync(CancellationToken.None);' '' @($D)
    M 'desktop offers a release before Ready' $desktop 'if (blocked is null) releasable = current;' 'if (blocked is null || current is not null) releasable = current;' @($D)
    M 'desktop offers a release the clock forbids' $recovery 'return hold.HeldUtc > clock.GetUtcNow() ? (ClockBehind, ErrorCode.InvalidState) : null;' 'return null;' @($D)
    M 'desktop offers a limit release the clock forbids' $recovery 'return hold.HeldUtc > clock.GetUtcNow() ?' 'return hold.Reason == AlphaHoldReason.AuthRequired && hold.HeldUtc > clock.GetUtcNow() ?' @($D)
    M 'time of a limit in the A02 record ignored' $recovery 'InSeat(AlphaHoldReason.UsageLimited, noted)' 'InSeat(AlphaHoldReason.UsageLimited, DateTimeOffset.UnixEpoch)' @($D)
    M 'desktop hides why a hold stays' $desktop 'else if (blocked != AlphaHoldRecovery.NotReady) diagnostic = blocked;' '' @($D)
    M 'desktop looks for the holds of an Alpha account' $desktop '_ => null, AlphaAccounts.FromDesktopHoldKey);' '_ => null);' @($D)
    M 'desktop releases past a changed enrollment' $desktop 'clock, e.Processes, seats[e.Seat.AgentId].StatusAsync)' 'clock, e.Processes)' @($D)
    M 'desktop limit released without a reset time' $desktop 'reason == AlphaHoldReason.UsageLimited ? clock.GetUtcNow() : null' 'null' @($D)
    M 'desktop confirms a sign-in for every hold' $desktop 'reason == AlphaHoldReason.AuthRequired), ct);' 'true), ct);' @($D)
    M 'desktop confirmation open to another caller' $desktop 'RequireOwner(caller);' '' @($D) 2 9
    # Seat runtime (A02): the route's clearance refuses any unended launch under the lock of its write
    M 'A02 erases a launch it was not asked to review' $a02 'if (!reviewed && r.Pending.Length != 0)' 'if (!reviewed && r.Pending.Length < 0)' @($R, $I)
    # Seat runtime: the worker of every turn is recorded before it has the turn
    M 'production seat does not hand over its recorder' $launcher 'ForActivatedSeat(activation,clock,recorder,request)' 'ForActivatedSeat(activation,clock,null,request)' @($R)
    # Seat runtime: what counts as an ended client, decided again under the lock that removes the launches
    M 'A02 ends a launch begun after the host opened' $a02 'r.Pending.All(p => earlier.Contains(p.Launch)) && r.Processes' 'r.Processes' @($R, $I)
    M 'A02 ends launches without the check' $a02 'if (!Ended(r, earlier, probe)) return false;' '' @($R, $I)
    M 'a launch without a process list taken as ended' $a02 'r.Processes is { } processes &&' '(r.Processes ?? []) is var processes &&' @($R, $I)
    M 'a launch path that records nothing starts a list' $a02 'Processes = r.Pending.Length == 0 ? recording ? [] : null : recording ? r.Processes : null' 'Processes = r.Pending.Length == 0 ? [] : recording ? r.Processes : null' @($R, $H)
    M 'a launch path that records nothing joins a list' $a02 ': recording ? r.Processes : null' ': r.Processes' @($I)
    M 'ended launches take the usage hold with them' $a02 'Write(r with { Pending = [], Processes = null });' 'Write(r with { Pending = [], Processes = null, Held = false, HeldUtc = null });' @($R, $I)
    M 'empty process list trusted' $launches 'running.Count != 0 && !running.Any' '!running.Any' @($R, $I)
    M 'failed process list trusted' $launches 'when (error is not OutOfMemoryException) { return false; }' 'when (error is not OutOfMemoryException) { return true; }' @($R, $I)
    M 'client left behind by its worker not seen' $launches 'q.Pid == p.ParentPid && q.Before?.Contains(p.Pid) != true && !running.Any(r => r.Pid == q.Pid)' 'false' @($R)
    M 'child of another program taken for the client' $launches 'q.Before?.Contains(p.Pid) != true && !running.Any(r => r.Pid == q.Pid)' 'q.Before?.Contains(p.Pid) != true' @($R)
    M 'an older program under the same number taken for a child' $launches 'q.Before?.Contains(p.Pid) != true && ' '' @($R)
    M 'a new helper of the client taken for an older program' $launches 'p.ParentPid == parent && earlier.Contains(p)' 'p.ParentPid == parent && !pids.Contains(p.Pid)' @($R)
    M 'process name not compared' $launches 'q.Pid == p.Pid && string.Equals(q.Name, p.Name, StringComparison.OrdinalIgnoreCase)' 'q.Pid == p.Pid' @($R, $I)
    M 'this host taken for the client under its number' $launches 'p.Pid != Environment.ProcessId' 'p.Pid != 0' @($R)
    M 'a process of the job not told' $watch 'if (!told.IsSupersetOf(now)) joined(now);' '' @($R)
    M 'a number that comes back to the job not told' $watch 'told = [.. now];' 'told.UnionWith(now);' @($R)
    M 'a failed look ends the turn' $watch 'when (e is not OutOfMemoryException) { }' 'when (e is OutOfMemoryException) { }' @($R)
    M 'reported processes not recorded' $broker 'try { recorder?.Joined(processes); processes=[]; }' 'try { processes=[]; }' @($R)
    M 'a refused report forgotten' $broker 'try { recorder?.Joined(processes); processes=[]; }' 'try { var once=processes; processes=[]; recorder?.Joined(once); }' @($R)
    M 'a refused report waits for the next one' $broker 'await Task.WhenAny(next,Task.Delay(RecordAgain,CancellationToken.None))!=next)Record();' 'false)Record();' @($R)
    M 'a refused report lost with its worker' $broker 'finally { Record(); }' 'finally { }' @($R)
    M 'an empty count taken as proof' $watch 'left.Count == 0 && job.Active() == 0' 'job.Active() == 0' @($R)
    M 'an end proven although the job still counts' $watch 'left.Count == 0 && job.Active() == 0' 'left.Count == 0' @($R)
    M 'a process forgotten when its job forgets it' $watch 'if (process is { Ended: true })' 'if (process is { Ended: true } || process is not null && !job.Processes().Contains(pid))' @($R)
    M 'a process that could not be opened forgotten' $watch 'else left.Remove(pid); }' 'else left.Remove(pid); } catch (Win32Exception) when (left.Remove(pid)) { }' @($R)
    M 'processes not ended by their own handle' $watch 'foreach (var process in left.Values) process!.Terminate();' '' @($R)
    M 'no look at the job once the client has exited' $ending '            _ = exited();
' '' @($R)
    M 'an unproven job left running' $watch 'try { job.Terminate(); } catch (Win32Exception e) { Refused(e); }' '' @($R)
    M 'what is left of a tree not told' $watch 'Tell(); // Before' '// Before' @($R)
    M 'a wait for the tree without an end' $watch 'if (clock.GetElapsedTime(since) >= Grace)' 'if (clock.GetElapsedTime(since) >= 9 * Grace)' @($R)
    M 'a refused report costs the turn its answer' $broker 'catch(Exception e) when(e is not OutOfMemoryException) { }' 'catch(OutOfMemoryException) { }' @($R)
    M 'processes recorded for a launch that another host began' $a02 '!r.Pending.Any(p => begun.Contains(p.Launch)) || r.Processes' 'r.Processes' @($R)
    M 'a started process that is not listed accepted' $a02 'if (started && added.Length == 0) throw' 'if (false) throw' @($R)
    M 'a full record refuses every further process' $a02 'if (!Fits(next)) next = r with { Processes = [.. next.Processes.Where(p => SeatLaunches.Shows(running, p))] };' '' @($R)
    M 'a record written that cannot be read again' $a02 'if (!Fits(record)) throw new InvalidDataException("The usage hold record has no room.");' '' @($R)
    # Route (A01): only inside the operator-certificate group, with its Origin check
    M 'route outside the operator filter' $routes 'MapAccountHolds(group, host);' 'MapAccountHolds(endpoints.MapGroup(Prefix), host);' @($I)
    M 'sign-in answer accepted for Unknown' $routes 'reason != AlphaHoldReason.AuthRequired && input.SignInConfirmed is not null' 'reason == AlphaHoldReason.UsageLimited && input.SignInConfirmed is not null' @($I)
    M 'reset time accepted for Unknown' $routes 'reason != AlphaHoldReason.UsageLimited && input.LimitResetObservedUtc is not null' 'false' @($I)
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
