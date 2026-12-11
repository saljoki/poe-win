using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Poe.Contracts;
using Poe.Providers.Grok;

// The operator enrollment record, the host-owned references and the seat factories. No account, credential or CLI is
// used: the pin and the evidence are synthetic.
internal static class Enrollment
{
    const string Decision = "https://github.com/saljoki/poe-win/issues/114#issuecomment-7508029456";
    const string Policy = "https://github.com/saljoki/poe-win/pull/136#pullrequestreview-6222226234";
    const string Runtime = "https://github.com/saljoki/poe-win/pull/126#pullrequestreview-7000000002";
    const string Recorded = "2026-12-08T12:00:00+00:00";

    static string P(string run, string model, int before, int after) =>
        "{\"runUtc\":\"" + run + "\",\"reportedModel\":\"" + model + "\",\"weeklyPoolBefore\":" + before + ",\"weeklyPoolAfter\":" + after + "}";
    const string Model = "grok-build-test";
    static readonly string Good = P("2026-12-08T18:00:00+00:00", Model, 80, 74);

    static string Json(string? pilot = null, string? extra = null) =>
        "{\"schemaVersion\":2,\"recordedUtc\":\"" + Recorded + "\",\"permissionDecision\":\"" + Decision + "\"," +
        "\"plan\":\"supergrok\",\"loginMethod\":\"grok-login\",\"extraUsageCredits\":false,\"autoTopUp\":false,\"prepaidCreditBalanceCents\":0,\"additionalUsageLimitCents\":0,\"apiKeyConfigured\":false," +
        "\"clientVersion\":\"VERSION\",\"clientSha256\":\"SHA256\",\"policyReview\":\"" + Policy + "\",\"runtimeReview\":\"" + Runtime + "\"," +
        "\"pilot\":" + (pilot ?? "null") + (extra ?? "") + "}";

    // Replaces one member's value in a record: field is the JSON name, value the raw JSON text.
    static string Set(string json, string field, string value)
    {
        int start = json.IndexOf("\"" + field + "\":", StringComparison.Ordinal);
        if (start < 0) throw new InvalidOperationException("no member " + field);
        start += field.Length + 3;
        int end = json[start] == '{' ? json.IndexOf('}', start) + 1 : json.IndexOfAny([',', '}'], start);
        return json[..start] + value + json[end..];
    }

    internal static async Task Run(Action<bool, string> check)
    {
        byte[] bytes = Encoding.ASCII.GetBytes("synthetic grok build 1.0.92");
        var pin = new GrokClientPin("1.0.92", Convert.ToHexStringLower(SHA256.HashData(bytes)), Model);
        var approvals = new GrokApprovals(Decision, DateTimeOffset.Parse("2026-12-08T06:17:32Z"), Policy, Runtime);
        var now = DateTimeOffset.Parse("2026-12-09T00:00:00Z");
        string Fill(string json) => json.Replace("VERSION", pin.Version).Replace("SHA256", pin.Sha256);
        GrokEnrollmentRecord Rec(string json) => GrokEnrollmentRecord.Parse(Encoding.UTF8.GetBytes(Fill(json)));
        GrokSeatItems Pilot(string json, GrokClientPin? against = null, GrokApprovals? with = null) =>
            Rec(json).ReviewedPilot(against ?? pin, with ?? approvals, now).Items;
        GrokEnrollment Routine(string json, GrokClientPin? against = null, GrokApprovals? with = null) =>
            Rec(json).ReviewedRoutine(against ?? pin, with ?? approvals, now);

        // ---- Host-owned references: the current state keeps the native route off ----
        var current = GrokApprovals.Current;
        check(current.OwnerDecision == Decision && current.DecisionUtc == new DateTimeOffset(2026, 12, 8, 6, 17, 32, TimeSpan.Zero) &&
              current.DecisionUtc.Value.Offset == TimeSpan.Zero && current.PolicyReview == Policy && current.RuntimeReview is null,
            "approvals: Current binds the exact owner decision and its created_at, the C28 approval, and no C27 runtime review");
        var underCurrent = Pilot(Json(), with: current);
        check(underCurrent.PermissionEstablished && underCurrent.SubscriptionLoginVerified && underCurrent.NoPaidRouteVerified && !underCurrent.ContainmentVerified,
            "approvals: a record bound to the current decision establishes permission, but with no C27 review containment stays off");
        check(GrokClientPin.Pinned is null && GrokAdapter.VerifiedClientVersion is null && Rec(Json()).ReviewedPilot(GrokClientPin.Pinned, current, now).Items.VerifiedClientVersion is null,
            "approvals: no client is pinned, so VerifiedClientVersion stays null");

        // ---- Complete evidence ----
        var full = Pilot(Json());
        check(full is { PermissionEstablished: true, SubscriptionLoginVerified: true, NoPaidRouteVerified: true, ContainmentVerified: true } &&
              full.VerifiedClientVersion == "1.0.92", "enrollment: complete evidence establishes every item for the pilot");
        var routine = Routine(Json(Good));
        check(routine is { PermissionEstablished: true, SubscriptionLoginVerified: true, NoPaidRouteVerified: true, ContainmentVerified: true } &&
              routine.VerifiedClientVersion == "1.0.92", "enrollment: complete evidence and a clean pilot establish every item for routine use");
        check(Fill(Json(Good)).Length <= GrokEnrollmentRecord.MaxBytes, "enrollment: a complete record with pilot evidence fits in 4 KiB");

        // ---- Permission ----
        foreach (var (link, name) in new[] {
            ("https://github.com/saljoki/poe-win/issues/114#issuecomment-7491039505", "an ordinary comment on #114"),
            ("https://github.com/saljoki/poe-win/issues/115#issuecomment-7473403159", "the Antigravity decision on #115"),
            ("https://github.com/saljoki/poe/issues/114#issuecomment-7508029456", "the same comment number in another repository"),
            (Decision + "/", "the decision link with a trailing slash"), ("", "an empty link") })
            check(!Pilot(Set(Json(), "permissionDecision", "\"" + link + "\"")).PermissionEstablished, "permission: " + name + " is not the owner's decision");
        check(!Pilot(Json(), with: approvals with { OwnerDecision = null }).PermissionEstablished, "permission: with no host-owned decision nothing is permission");
        check(!Pilot(Json(), with: approvals with { DecisionUtc = null }).PermissionEstablished, "permission: a decision with no recorded time cannot date the record");

        // ---- Dating ----
        var early = Pilot(Json().Replace(Recorded, "2026-12-08T06:17:31+00:00"));
        check(!early.PermissionEstablished && !early.NoPaidRouteVerified, "dating: a record one second before the owner's decision is refused");
        check(Pilot(Json().Replace(Recorded, "2026-12-08T06:17:32+00:00")).PermissionEstablished, "dating: a record at the decision's own second is accepted");
        var future = Pilot(Json().Replace(Recorded, "2026-12-09T00:00:01+00:00"));
        check(!future.PermissionEstablished && !future.NoPaidRouteVerified && future.SubscriptionLoginVerified, "dating: a record dated after now is refused");
        var yearOne = Pilot(Json().Replace(Recorded, "0001-01-01T00:00:00+00:00"));
        check(!yearOne.PermissionEstablished && !yearOne.NoPaidRouteVerified, "dating: a default (year 1) record is refused");

        // ---- Plan, login and paid routes ----
        foreach (var plan in new[] { "supergrok-heavy", "x-premium", "free", "SuperGrok", "" })
        {
            var e = Pilot(Set(Json(), "plan", "\"" + plan + "\""));
            check(!e.SubscriptionLoginVerified && !e.NoPaidRouteVerified, "plan: \"" + plan + "\" is not an accepted subscription");
        }
        check(Pilot(Set(Json(), "plan", "\"x-premium-plus\"")) is { SubscriptionLoginVerified: true, NoPaidRouteVerified: true }, "plan: X Premium+ is accepted");
        foreach (var login in new[] { "api-key", "xai-api-key", "oauth", "Grok-Login", "" })
        {
            var e = Pilot(Set(Json(), "loginMethod", "\"" + login + "\""));
            check(!e.SubscriptionLoginVerified && !e.NoPaidRouteVerified, "login: \"" + login + "\" is refused; only grok-login is the subscription");
        }
        var keyed = Pilot(Set(Json(), "apiKeyConfigured", "true"));
        check(!keyed.SubscriptionLoginVerified && !keyed.NoPaidRouteVerified, "paid route: a configured API key refuses the subscription login and the no-paid-route item");
        var credits = Pilot(Set(Json(), "extraUsageCredits", "true"));
        check(credits.SubscriptionLoginVerified && !credits.NoPaidRouteVerified, "paid route: Extra Usage Credits on is a paid route");
        var topUp = Pilot(Set(Json(), "autoTopUp", "true"));
        check(topUp.SubscriptionLoginVerified && !topUp.NoPaidRouteVerified, "paid route: Auto Top Up on is a paid route");

        // ---- Client ----
        check(Rec(Json()).ReviewedPilot(null, approvals, now).Items.VerifiedClientVersion is null, "client: with no pin nothing is verified");
        check(Pilot(Json(), pin with { Version = "1.0.93" }).VerifiedClientVersion is null, "client: a recorded version other than the pin is not verified");
        check(Pilot(Set(Json(), "clientSha256", "\"" + new string('a', 64) + "\"")).VerifiedClientVersion is null, "client: a recorded hash other than the pin is not verified");
        check(Pilot(Set(Json(), "clientSha256", "\"" + pin.Sha256.ToUpperInvariant() + "\"")).VerifiedClientVersion is null, "client: the hash is compared exactly (lower-case hex)");
        foreach (var (bad, name) in new[] { (pin with { Version = "1.0.92-beta" }, "a pre-release version"), (pin with { Version = "" }, "an empty version"),
            (pin with { Sha256 = pin.Sha256.ToUpperInvariant() }, "an upper-case hash"), (pin with { Sha256 = pin.Sha256[..63] }, "a short hash"),
            (pin with { Model = "" }, "an empty model"), (pin with { Model = "Grok Build" }, "a model with spaces") })
        {
            string json = Fill(Json()).Replace("\"" + pin.Version + "\"", "\"" + bad.Version + "\"").Replace(pin.Sha256, bad.Sha256);
            check(GrokEnrollmentRecord.Parse(Encoding.UTF8.GetBytes(json)).ReviewedPilot(bad, approvals, now).Items.VerifiedClientVersion is null,
                "client: a malformed pin (" + name + ") verifies nothing, even against a matching record");
        }

        // ---- Containment: each review for its own role only ----
        check(!Pilot(Set(Json(), "policyReview", "null")).ContainmentVerified, "containment: needs the C28 review link");
        check(!Pilot(Set(Json(), "runtimeReview", "null")).ContainmentVerified, "containment: needs the C27 runtime review link");
        check(!Pilot(Set(Json(), "policyReview", "\"https://github.com/saljoki/poe-win/pull/135#pullrequestreview-6221553963\"")).ContainmentVerified,
            "containment: an unrelated review is not the C28 approval");
        check(!Pilot(Set(Json(), "runtimeReview", "\"https://example.com/review\"")).ContainmentVerified, "containment: an unrelated link is not the C27 approval");
        check(!Pilot(Set(Json(), "runtimeReview", "\"" + Policy + "\"")).ContainmentVerified, "containment: the C28 review cannot stand in for the C27 runtime approval");
        check(!Pilot(Set(Json(), "policyReview", "\"" + Runtime + "\"")).ContainmentVerified, "containment: the C27 review cannot stand in for the C28 approval");
        check(!Pilot(Set(Set(Json(), "policyReview", "\"" + Runtime + "\""), "runtimeReview", "\"" + Policy + "\"")).ContainmentVerified,
            "containment: swapped roles are refused");
        check(!Pilot(Set(Json(), "runtimeReview", "\"" + Policy + "\""), with: approvals with { RuntimeReview = Policy }).ContainmentVerified,
            "containment: one review never satisfies both roles, even if the host references were misconfigured that way");
        check(!Pilot(Json(), with: approvals with { PolicyReview = null }).ContainmentVerified && !Pilot(Json(), with: approvals with { RuntimeReview = null }).ContainmentVerified,
            "containment: a role with no host-owned approval is never established");
        check(!Pilot(Set(Json(), "runtimeReview", "null"), with: approvals with { RuntimeReview = null }).ContainmentVerified &&
              !Pilot(Set(Json(), "policyReview", "null"), with: approvals with { PolicyReview = null }).ContainmentVerified,
            "containment: an absent review in the record never matches an absent host approval");

        // ---- Pilot versus routine ----
        check(Pilot(Json()).NoPaidRouteVerified && !Routine(Json()).NoPaidRouteVerified, "pilot: with no pilot evidence only the first pilot is admitted, never routine use");
        check(Routine(Json(Good)).NoPaidRouteVerified && !Pilot(Json(Good)).NoPaidRouteVerified, "pilot: a clean pilot admits routine use and closes the pilot admission");
        check(Routine(Json(P("2026-12-08T18:00:00+00:00", Model, 80, 80))).NoPaidRouteVerified, "pilot: a pool reading that did not move is clean");
        foreach (var (pilot, name) in new[] {
            (P("2026-12-08T11:59:59+00:00", Model, 80, 74), "a run before the record"),
            (P("2026-12-09T00:00:01+00:00", Model, 80, 74), "a run after now"),
            (P("0001-01-01T00:00:00+00:00", Model, 80, 74), "a run dated year 1"),
            (P("2026-12-08T18:00:00+00:00", Model, 150, 100), "a pool reading above 100%"),
            (P("2026-12-08T18:00:00+00:00", Model, 10, 0), "a pool spent to zero"),
            (P("2026-12-08T18:00:00+00:00", Model, 0, 0), "an empty pool before the run"),
            (P("2026-12-08T18:00:00+00:00", Model, 50, 60), "a pool that rose (top-up or reset)"),
            (P("2026-12-08T18:00:00+00:00", Model, -5, -10), "negative readings"),
            (P("2026-12-08T18:00:00+00:00", "grok-4", 80, 74), "a model other than the pin's") })
            check(!Routine(Json(pilot)).NoPaidRouteVerified, "pilot: routine use refused for " + name);
        check(!Rec(Json(Good)).ReviewedRoutine(null, approvals, now).NoPaidRouteVerified, "pilot: with no pin a pilot's model cannot be checked, so routine stays off");

        var eligibility = Rec(Json()).ReviewedPilot(pin, approvals, now);
        check(eligibility.Eligible && !Rec(Json(Good)).ReviewedPilot(pin, approvals, now).Eligible, "pilot: eligible once; with pilot evidence no second pilot is authorised");
        foreach (var (items, name) in new[] { (Forge.Enrollment(false, true, true, "1.0.92", true), "permission"),
            (Forge.Enrollment(true, false, true, "1.0.92", true), "subscription login"), (Forge.Enrollment(true, true, false, "1.0.92", true), "no paid route"),
            (Forge.Enrollment(true, true, true, null, true), "a verified client"), (Forge.Enrollment(true, true, true, "1.0.92", false), "containment") })
            check(!Forge.Pilot(items).Eligible, "pilot: eligibility needs " + name);
        check(!Rec(Json()).ReviewedPilot(GrokClientPin.Pinned, current, now).Eligible, "pilot: under the current references no pilot is eligible");

        // ---- Types: an enrollment is not forgeable outside the package; pilot and routine do not mix ----
        const BindingFlags Static = BindingFlags.NonPublic | BindingFlags.Static;
        check(typeof(GrokEnrollment).GetConstructors().Length == 0 && typeof(GrokEnrollment).GetProperties().All(p => p.SetMethod is null) &&
              typeof(GrokPilotEligibility).GetConstructors().Length == 0,
            "types: GrokEnrollment and GrokPilotEligibility have no public constructor or setter; only evaluation produces them");
        check(!typeof(GrokEnrollment).IsAssignableFrom(typeof(GrokPilotEligibility)) &&
              typeof(GrokAdapter).GetMethod("ForWindowsSeat", Static)!.GetParameters().Single(p => p.Name == "enrollment").ParameterType == typeof(GrokEnrollment) &&
              typeof(GrokAdapter).GetMethod("ForPilotSeat", Static)!.GetParameters().Single(p => p.Name == "eligibility").ParameterType == typeof(GrokPilotEligibility),
            "types: pilot eligibility is its own type; the routine factory takes only a routine enrollment");

        // ---- Strict parsing ----
        string padded = Fill(Json(Good))[..^1];
        padded += new string(' ', GrokEnrollmentRecord.MaxBytes + 1 - padded.Length - 1) + "}";
        foreach (var (json, name) in new[] {
            (Json(extra: ",\"apiKey\":\"x\""), "an unknown member (such as a key)"),
            (Json().Replace("\"autoTopUp\":false", "\"autoTopUp\":false,\"autoTopUp\":true"), "a duplicate member"),
            (Json().Replace("\"plan\":\"supergrok\",", ""), "a missing plan"),
            (Json().Replace("\"extraUsageCredits\":false,", ""), "a missing extraUsageCredits (no default to off)"),
            (Json().Replace("\"autoTopUp\":false,", ""), "a missing autoTopUp (no default to off)"),
            (Json().Replace("\"apiKeyConfigured\":false,", ""), "a missing apiKeyConfigured (no default to none)"),
            (Json().Replace(",\"pilot\":null", ""), "a missing pilot member"),
            (Set(Json(), "plan", "null"), "a null plan"),
            (Json(Good).Replace("\"weeklyPoolAfter\":74", ""), "an incomplete pilot"),
            (Json().Replace("\"schemaVersion\":2", "\"schemaVersion\":3"), "a future schema version"),
            (Json().Replace("\"schemaVersion\":2", "\"schemaVersion\":1"), "a version 1 record (no prepaid balance or limit)"),
            (Json().Replace(Recorded, "2026-12-08T17:00:00+05:00"), "a non-UTC record timestamp"),
            (Json(Good.Replace("+00:00", "+01:00")), "a non-UTC pilot timestamp"),
            ("null", "a null document") })
            check(Refused(Fill(json)), "record: " + name + " is refused");
        check(padded.Length == GrokEnrollmentRecord.MaxBytes + 1 && Refused(padded) && !Refused(padded.Remove(padded.Length - 2, 1)),
            "record: a valid record padded past 4096 bytes is refused; the same record at 4096 bytes parses");

        // ---- Loading the operator file ----
        string dir = Directory.CreateTempSubdirectory("poe-grok-enrollment-").FullName;
        try
        {
            string file = Path.Combine(dir, "grok-enrollment.json");
            File.WriteAllText(file, Fill(Json(Good)));
            check(GrokEnrollmentRecord.Load(file).ReviewedRoutine(pin, approvals, now).NoPaidRouteVerified, "load: the operator file loads through the protected reader");
            string big = Path.Combine(dir, "big.json");
            File.WriteAllText(big, padded);
            check(LoadRefused(big), "load: a file over 4096 bytes is refused");
            check(LoadRefused(Path.Combine(dir, "missing.json")), "load: a missing file is refused");
            if (!OperatingSystem.IsWindows())
            {
                string link = Path.Combine(dir, "linked.json");
                File.CreateSymbolicLink(link, file);
                check(LoadRefused(link), "load: a linked file is refused (regular files only)");
            }
        }
        finally { Directory.Delete(dir, true); }

        // ---- Seat factories ----
        var agentId = Guid.Parse("00000000-0000-4000-8000-0000000000d1");
        var native = new AgentRegistration(agentId, Guid.Parse("00000000-0000-4000-8000-0000000000d2"), "grok-build", [Capability.StructuredResponse],
            GrokAdapter.NativeProfile, true, Entitlement.Permitted);
        Guid pilotRoom = Guid.Parse("00000000-0000-4000-8000-0000000000d3"), otherRoom = Guid.Parse("00000000-0000-4000-8000-0000000000d4");
        GrokRoomPolicy? Both(Guid id) => id == pilotRoom || id == otherRoom ? new(id, true, true) : null;
        TurnRequest Turn(Guid inRoom) => new(inRoom, Guid.NewGuid(), agentId, 1, TurnPurpose.InitialAssessment, RoomMode.Roundtable, "critic",
            new([], false, null), DateTimeOffset.UtcNow.AddMinutes(5), []);
        var launcher = new FakeLauncher();

        var currentRoutine = GrokAdapter.ForWindowsSeat(native, Rec(Json(Good)).ReviewedRoutine(GrokClientPin.Pinned, current, now), Both, launcher, null, new TestHold());
        var currentPilot = GrokAdapter.ForPilotSeat(native, Rec(Json()).ReviewedPilot(GrokClientPin.Pinned, current, now), pilotRoom, Both, launcher, null, new TestHold());
        check((await currentRoutine.InvokeAsync(Turn(pilotRoom), default)).Status == TurnStatus.Denied && !(await currentRoutine.DiscoverAsync(default)).Enabled &&
              (await currentPilot.InvokeAsync(Turn(pilotRoom), default)).DiagnosticCode == "grok.client-not-verified" &&
              await currentPilot.HealthAsync(default) == ProviderHealth.Denied && launcher.Calls == 0,
            "seat: under the current references neither the routine nor the pilot seat takes a turn");

        var pilotSeat = GrokAdapter.ForPilotSeat(native, eligibility, pilotRoom, Both, launcher, null, new TestHold());
        var bound = (Func<Guid, GrokRoomPolicy?>)typeof(GrokAdapter).GetField("roomPolicy", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(pilotSeat)!;
        check(bound(pilotRoom)?.RoomId == pilotRoom && bound(otherRoom) is null, "seat: the pilot seat serves only its one pilot room, even where another room is approved");
        check(Throws<ContractException>(() => GrokAdapter.ForPilotSeat(native, eligibility, Guid.Empty, Both, launcher, null, new TestHold())) &&
              Throws<ArgumentNullException>(() => GrokAdapter.ForPilotSeat(native, null!, pilotRoom, Both, launcher, null, new TestHold())),
            "seat: the pilot seat needs eligibility and a named room");
    }

    static bool Refused(string json)
    {
        try { GrokEnrollmentRecord.Parse(Encoding.UTF8.GetBytes(json)); return false; }
        catch (InvalidDataException) { return true; }
    }

    static bool LoadRefused(string path)
    {
        try { GrokEnrollmentRecord.Load(path); return false; }
        catch (Exception e) when (e is InvalidDataException or IOException) { return true; }
    }

    static bool Throws<T>(Action action) where T : Exception
    {
        try { action(); return false; }
        catch (T) { return true; }
    }
}

// The existing checks evaluate each record as if a reviewer had bound exactly that record; the review binding itself is
// checked separately (Acceptance).
internal static class Reviewed
{
    internal static GrokPilotEligibility ReviewedPilot(this GrokEnrollmentRecord record, GrokClientPin? pin, GrokApprovals approvals, DateTimeOffset now) =>
        record.EvaluatePilot(pin, approvals with { EnrollmentRecordSha256 = record.Sha256 }, now);
    internal static GrokEnrollment ReviewedRoutine(this GrokEnrollmentRecord record, GrokClientPin? pin, GrokApprovals approvals, DateTimeOffset now) =>
        record.EvaluateRoutine(pin, approvals with { EnrollmentRecordSha256 = record.Sha256 }, now);
}

// Builds enrollment items and pilot eligibility through their private constructors, for the refusal checks only: a friend
// assembly has no constructor or factory to do this (checked in Acceptance).
internal static class Forge
{
    internal static GrokEnrollment Enrollment(bool permission, bool subscription, bool noPaidRoute, string? client, bool containment) =>
        (GrokEnrollment)typeof(GrokEnrollment).GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance).Single()
            .Invoke([permission, subscription, noPaidRoute, client, containment]);
    internal static GrokPilotEligibility Pilot(GrokEnrollment items) =>
        (GrokPilotEligibility)typeof(GrokPilotEligibility).GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance).Single().Invoke([items.Items]);
}

internal sealed class TestHold : IGrokUsageHold
{
    public bool Held, FailRead, FailBegin, FailEnd, LoseAdmitAckOnce, FailQuotaEnd;
    public readonly Dictionary<Guid, Guid> Pending = [];
    // Runs inside the admission transaction, before its decision: models another turn's result committing meanwhile.
    public Action? BeforeAdmit;
    public GrokUsageHoldState Read() => FailRead ? throw new IOException("store unreadable") : new(Held, [.. Pending.Select(p => new GrokPendingLaunch(p.Key, p.Value))]);
    public GrokUsageAdmission TryBegin(Guid owner, Guid launch)
    {
        BeforeAdmit?.Invoke();
        if (FailBegin) throw new IOException("store unwritable");
        if (Held) return GrokUsageAdmission.Held;
        if (Pending.Values.Any(o => o != owner)) return GrokUsageAdmission.ForeignLaunch;
        Pending[launch] = owner;
        // Committed, but the acknowledgement is lost on its way back to the adapter.
        if (LoseAdmitAckOnce) { LoseAdmitAckOnce = false; throw new IOException("commit acknowledgement lost"); }
        return GrokUsageAdmission.Admitted;
    }
    public void End(Guid launch, bool usageLimited) { if (FailEnd || FailQuotaEnd && usageLimited) throw new IOException("store unwritable"); Pending.Remove(launch); Held |= usageLimited; }
    // The host's recovery after operator review: clears the hold and every unended launch.
    public void Recover() { Held = false; Pending.Clear(); FailEnd = false; }
}
