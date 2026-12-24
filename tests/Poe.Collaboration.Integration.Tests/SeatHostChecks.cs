using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Poe.Collaboration.Engine;
using Poe.Contracts;
using Poe.Providers;
using Poe.Runtime.Windows.Collaboration;

// Revision 2, PR 3b-1: the host's Seats configuration, its startup refusals and PilotPolicy.
internal static class SeatHostChecks
{
    const string HostSid = "S-1-5-21-1111-2222-3333-1050", ClaudeSid = "S-1-5-21-1111-2222-3333-1061", CodexSid = "S-1-5-21-1111-2222-3333-1062";
    const string Install = @"C:\Program Files\PoeWin";
    static readonly string Image = Install + @"\" + new string('c', 64) + @"\PoeWin.exe";
    static readonly DateTimeOffset Consent = DateTimeOffset.UtcNow.AddMinutes(-10);

    static void Check(bool value, string name)
    {
        if (!value) throw new InvalidOperationException("FAIL " + name);
        Console.WriteLine("PASS " + name);
    }

    static void Refuses(Action action, string name, string? message = null)
    {
        try { action(); }
        catch (InvalidDataException e) when (message is null || e.Message.Contains(message, StringComparison.Ordinal)) { Check(true, name); return; }
        catch (Exception e) { throw new InvalidOperationException($"FAIL {name}: refused for another reason ({e.GetType().Name}: {e.Message})"); }
        throw new InvalidOperationException("FAIL accepted: " + name);
    }

    internal static RoomsPilot.SeatOptions Entry(string family) => new(family, Guid.NewGuid(), Guid.NewGuid(), family + "-stand-in",
        family == "claude" ? ClaudeSid : CodexSid, @"C:\Program Files\Stand-in\" + family + ".exe", new string(family == "claude" ? 'a' : 'b', 64),
        null, Consent, family == "codex" ? [SeatRisks.CodexApplyPatchReads] : null);

    static SeatEnrollment Record(RoomsPilot.SeatOptions entry) => new(entry.Family, entry.AgentId, entry.ProviderId, entry.ModelId,
        entry.AccountSid, HostSid, entry.Executable, entry.ExecutableSha256, null, entry.ScriptSha256, Image, Consent.AddMinutes(-1));

    static RoomsPilot.Options Config(params RoomsPilot.SeatOptions[] seats) =>
        new(true, 8741, new string('1', 64), new string('2', 64), seats);

    static readonly HostTokenEntry[] OrdinaryGroups = [.. new[] { "S-1-5-21-1111-2222-3333-513", "S-1-1-0", "S-1-5-32-545", "S-1-5-4", "S-1-5-11" }.Select(g => new HostTokenEntry(g, 0x7))];
    static readonly HostTokenEntry[] OrdinaryPrivileges = [new("SeChangeNotifyPrivilege", 0x3), new("SeShutdownPrivilege", 0), new("SeUndockPrivilege", 0),
        new("SeIncreaseWorkingSetPrivilege", 0), new("SeTimeZonePrivilege", 0)];
    static readonly HostTokenFacts Ordinary = new(OrdinaryGroups, OrdinaryPrivileges);
    static HostTokenFacts WithGroup(string sid, uint attributes = 0x7) => new([.. OrdinaryGroups, new(sid, attributes)], OrdinaryPrivileges);

    internal static IReadOnlyList<SeatActivation> Plan(RoomsPilot.Options options, Func<RoomsPilot.SeatOptions, SeatEnrollment>? record = null,
        string? image = null, string host = HostSid, Func<HostTokenFacts>? groups = null) =>
        RoomsPilot.PlanSeats(options, host, image ?? Image, Install,
            directory => (record ?? Record)(options.Seats!.Single(s => directory == Install + @"\rooms-seat-" + s.Family)), TimeProvider.System, groups ?? (() => Ordinary));

    internal static async Task Run(X509Certificate2 server, X509Certificate2 peer)
    {
        Configuration();
        Refusals();
        await Composition(server, peer);
        await Policy(server, peer);
    }

    static void Configuration()
    {
        string dir = Path.Combine(Path.GetTempPath(), "poe-rooms-seats-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "pilot.json");
            var claude = Entry("claude");
            // System.Text.Json writes +00:00; pilot.json takes a consent time only in the Z form.
            string json = JsonSerializer.Serialize(Config(claude)).Replace("+00:00\"", "Z\"", StringComparison.Ordinal);
            File.WriteAllText(path, json + new string(' ', RoomsPilot.MaxConfigurationBytes - Encoding.UTF8.GetByteCount(json)));
            var read = RoomsPilot.ReadOptions(new FileInfo(path));
            Check(new FileInfo(path).Length == 8192 && read.Seats is [{ } seat] && seat.AgentId == claude.AgentId &&
                seat.OperatorConsentUtc == claude.OperatorConsentUtc && seat.AcceptedRisks is null,
                "pilot.json of exactly 8192 bytes with a seat is read");
            File.AppendAllText(path, " ");
            Refuses(() => RoomsPilot.ReadOptions(new FileInfo(path)), "pilot.json over 8192 bytes is refused", "8192");
            foreach (var (name, text) in new[] {
                ("an unknown seat member", json.Replace("\"AccountSid\"", "\"Password\":\"x\",\"AccountSid\"")),
                ("an unknown top-level member", json.Replace("\"Seats\"", "\"Extra\":1,\"Seats\"")) })
            {
                File.WriteAllText(path, text);
                try { RoomsPilot.ReadOptions(new FileInfo(path)); throw new InvalidOperationException("FAIL accepted " + name); }
                catch (JsonException) { Check(true, "pilot.json refuses " + name); }
            }
            string consent = claude.OperatorConsentUtc!.Value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
            string Consent(string form) => JsonSerializer.Serialize(Config(claude)).Replace(
                JsonSerializer.Serialize(claude.OperatorConsentUtc), "\"" + form + "\"", StringComparison.Ordinal);
            File.WriteAllText(path, Consent(consent + "Z"));
            Check(RoomsPilot.ReadOptions(new FileInfo(path)).Seats![0].OperatorConsentUtc == new DateTimeOffset(DateTime.SpecifyKind(DateTime.Parse(consent, System.Globalization.CultureInfo.InvariantCulture), DateTimeKind.Utc)),
                "B1: OperatorConsentUtc ending in Z is accepted as that UTC instant");
            File.WriteAllText(path, Consent(consent + ".5Z"));
            Check(RoomsPilot.ReadOptions(new FileInfo(path)).Seats![0].OperatorConsentUtc is { Offset.Ticks: 0 }, "B1: OperatorConsentUtc with fractional seconds and Z is accepted");
            foreach (var (name, form) in new[] { ("without Z or an offset", consent), ("with a lower-case z", consent + "z"),
                ("with a +05:00 offset", consent + "+05:00"), ("with a +00:00 offset", consent + "+00:00"), ("as a date only", consent[..10] + "Z") })
            {
                File.WriteAllText(path, Consent(form));
                Refuses(() => RoomsPilot.ReadOptions(new FileInfo(path)), "B1: OperatorConsentUtc " + name + " is refused naming the family, the field and the form",
                    "Rooms seat claude has an OperatorConsentUtc that is not a UTC time. Write it as \"OperatorConsentUtc\": \"2026-12-04T10:00:00Z\"; the trailing Z is required.");
            }
            foreach (var (name, text) in new[] { ("absent", "{\"Enabled\":true,\"Port\":8741,\"ServerCertificate\":\"" + new string('1', 64) +
                "\",\"OperatorCertificate\":\"" + new string('2', 64) + "\"}"), ("empty", JsonSerializer.Serialize(Config())) })
            {
                File.WriteAllText(path, text);
                var options = RoomsPilot.ReadOptions(new FileInfo(path));
                Check(RoomsPilot.PlanSeats(options, HostSid, null, Install, _ => throw new InvalidOperationException("record read"), TimeProvider.System,
                    () => throw new InvalidOperationException("token read")).Count == 0,
                    "Seats " + name + " plans no seat and reads no enrolment record or token");
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    static void Refusals()
    {
        var claude = Entry("claude");
        var codex = Entry("codex");
        // Revision 3, decision 26: the host's own token, enabled or deny-only, through an injected probe.
        Check(Plan(Config(claude), groups: () => Ordinary).Count == 1, "decision 26: a host token of ordinary groups and privileges plans the seat");
        Refuses(() => Plan(Config(claude), groups: () => WithGroup("S-1-5-32-544")), "decision 26: a host token that carries Administrators is refused",
            "carries the Administrators group");
        Refuses(() => Plan(Config(codex), groups: () => WithGroup("S-1-5-32-544", 0x10)), "decision 26: a host token that carries Administrators deny-only is refused",
            "carries the Administrators group");
        Refuses(() => Plan(Config(codex), groups: () => WithGroup("S-1-5-32-551", 0x10)), "decision 26: a host token that carries Backup Operators is refused",
            "carries the Backup Operators group");
        Refuses(() => Plan(Config(claude), groups: () => new(OrdinaryGroups, [.. OrdinaryPrivileges, new("SeBackupPrivilege", 0)])),
            "decision 26: a host token that holds a disabled SeBackupPrivilege is refused", "holds SeBackupPrivilege");
        Refuses(() => Plan(Config(claude), groups: () => throw new UnauthorizedAccessException("denied")), "decision 26: a token that cannot be read is refused",
            "could not read the groups and privileges of its own token");
        Refuses(() => Plan(Config(claude), record: _ => throw new InvalidOperationException("record read"), groups: () => WithGroup("S-1-5-32-544")),
            "decision 26: the token is checked before any enrolment record is read", "carries the Administrators group");
        Check(Plan(Config(claude)).Single().Seat.Family == NativeFamily.Claude, "one Claude seat is planned");
        Check(Plan(Config(codex)).Single().AcceptedRisks.SequenceEqual([SeatRisks.CodexApplyPatchReads]), "one Codex seat with its accepted risk is planned");
        var both = Plan(Config(claude, codex));
        Check(both.Count == 2 && both[0].Settings.TaskName == "PoeRooms-Seat-Claude" && both[1].Settings.TaskName == "PoeRooms-Seat-Codex" &&
            both[0].Settings.TicketDirectory == Install + @"\rooms-seat-claude" && both.All(a => a.Settings.BrokerImage == Image && a.Settings.HostSid == HostSid),
            "two seats are planned with their own task, ticket directory, the installed image and the host account");
        var synthetic = RoomsPilot.SyntheticIds;
        foreach (var (name, options, message) in new (string, RoomsPilot.Options, string?)[] {
            ("more than two seats", Config(claude, codex, Entry("claude")), "at most two"),
            ("two Claude seats", Config(claude, Entry("claude")), "one seat per family"),
            ("two Codex seats", Config(codex, Entry("codex")), "one seat per family"),
            ("an unknown family", Config(claude with { Family = "gemini" }), "claude or codex"),
            ("a family in other case", Config(claude with { Family = "Claude" }), "claude or codex"),
            ("a null seat", Config([null!]), null),
            ("a seat without OperatorConsentUtc", Config(claude with { OperatorConsentUtc = null }), "OperatorConsentUtc"),
            ("a seat with default OperatorConsentUtc", Config(claude with { OperatorConsentUtc = default(DateTimeOffset) }), "OperatorConsentUtc"),
            ("a seat with future OperatorConsentUtc", Config(claude with { OperatorConsentUtc = DateTimeOffset.UtcNow.AddMinutes(5) }), "future"),
            ("a seat on the host's own account", Config(claude with { AccountSid = HostSid }), "host's own account"),
            ("a seat on the host's account in other case", Config(claude with { AccountSid = HostSid.ToLowerInvariant() }), "host's own account"),
            ("equal agent and provider", Config(claude with { ProviderId = claude.AgentId }), "identifiers"),
            ("a synthetic agent identifier", Config(claude with { AgentId = synthetic[0].Agent }), "identifiers"),
            ("a synthetic provider identifier", Config(claude with { ProviderId = synthetic[1].Provider }), "identifiers"),
            ("a provider shared between seats", Config(claude, codex with { ProviderId = claude.ProviderId }), "identifiers"),
            ("an agent shared with the other seat's provider", Config(claude, codex with { AgentId = claude.ProviderId }), "identifiers"),
            ("a Codex seat without accepted risks", Config(codex with { AcceptedRisks = null }), SeatRisks.CodexApplyPatchReads),
            ("a Codex seat with an unknown risk", Config(codex with { AcceptedRisks = [SeatRisks.CodexApplyPatchReads, "codex.unknown"] }), "codex.unknown"),
            ("a Claude seat with a Codex risk", Config(claude with { AcceptedRisks = [SeatRisks.CodexApplyPatchReads] }), SeatRisks.CodexApplyPatchReads),
            ("an invalid seat record", Config(claude with { Executable = @"C:\tools\claude.cmd" }), "Invalid Rooms seat record"),
            ("an invalid seat SID", Config(claude with { AccountSid = "S-1-5-18" }), "Invalid Rooms seat record") })
            Refuses(() => Plan(options), "startup refuses " + name, message);
        foreach (var (name, options, message) in new (string, RoomsPilot.Options, string)[] {
            ("a missing accepted risk", Config(codex with { AcceptedRisks = null }), SeatRisks.CodexApplyPatchReads),
            ("an unknown accepted risk", Config(codex with { AcceptedRisks = ["codex.unknown"] }), "codex.unknown"),
            ("a future consent", Config(claude with { OperatorConsentUtc = DateTimeOffset.UtcNow.AddMinutes(5) }), "future"),
            ("a seat on the host's own account", Config(claude with { AccountSid = HostSid }), "host's own account") })
            Refuses(() => Plan(options, _ => throw new InvalidOperationException("enrolment record read")),
                "startup refuses " + name + " before it reads any enrolment record", message);
        foreach (var (name, change) in new (string, Func<SeatEnrollment, SeatEnrollment>)[] {
            ("agent", r => r with { AgentId = Guid.NewGuid() }), ("provider", r => r with { ProviderId = Guid.NewGuid() }),
            ("model", r => r with { ModelId = "other" }), ("account", r => r with { AccountSid = CodexSid }),
            ("executable", r => r with { Executable = @"C:\Other\claude.exe" }), ("executable hash", r => r with { ExecutableSha256 = new string('f', 64) }),
            ("script hash", r => r with { ScriptSha256 = new string('e', 64) }), ("host account", r => r with { HostSid = CodexSid }),
            ("broker image", r => r with { Image = Install + @"\" + new string('d', 64) + @"\PoeWin.exe" }), ("family", r => r with { Family = "codex" }) })
            Refuses(() => Plan(Config(claude), e => change(Record(e))), "startup refuses an enrolment record with another " + name, "enrolment record");
        Refuses(() => Plan(Config(claude), image: @"C:\Temp\PoeWin.exe", record: e => Record(e) with { Image = @"C:\Temp\PoeWin.exe" }),
            "startup refuses a host that is not the installed, versioned PoeWin.exe", "installed, versioned");
    }

    static async Task Composition(X509Certificate2 server, X509Certificate2 peer)
    {
        var claude = Entry("claude");
        var codex = Entry("codex");
        foreach (var (label, seats, expected) in new[] {
            ("no seat", Array.Empty<RoomsPilot.SeatOptions>(), new[] { "fixture.synthetic", "fixture.synthetic" }),
            ("one Claude seat", new[] { claude }, new[] { "native.claude", "fixture.synthetic" }),
            ("one Codex seat", new[] { codex }, new[] { "native.codex", "fixture.synthetic" }),
            ("two seats", new[] { claude, codex }, new[] { "native.claude", "native.codex" }) })
        {
            string data = Integration.PrivateDirectory();
            try
            {
                var options = new RoomsPilot.Options(true, 8741, server.GetCertHashString(HashAlgorithmName.SHA256), peer.GetCertHashString(HashAlgorithmName.SHA256), seats);
                var activations = Plan(options);
                await using var host = await RoomsPilot.BuildAsync(options, server, data, activations);
                var actor = host.Services.GetRequiredService<Caller>();
                var agents = (await host.Services.GetRequiredService<RoomService>().ListAgentsAsync(actor, null, 10, default)).Items;
                var ids = seats.Select(s => s.AgentId).Concat(RoomsPilot.SyntheticIds.Take(2 - seats.Length).Select(i => i.Agent)).ToHashSet();
                Check(agents.Length == 2 && agents.All(a => a.Enabled && ids.Contains(a.AgentId)) &&
                    agents.Select(a => a.ExecutionProfile).Order().SequenceEqual(expected.Order()) &&
                    (seats.Length != 1 || agents.Any(a => a.AgentId == RoomsPilot.SyntheticIds[0].Agent)),
                    "host with " + label + " registers " + string.Join(" and ", expected));
                if (seats.Length > 0)
                {
                    string refusal = "host with " + label + " refuses to compose without activations";
                    try { await using var _ = await RoomsPilot.BuildAsync(options, server, data); throw new InvalidOperationException("FAIL composed unactivated seats"); }
                    catch (InvalidDataException) { Check(true, refusal); }
                    catch (Exception e) when (e.Message != "FAIL composed unactivated seats") { throw new InvalidOperationException($"FAIL {refusal}: {e.GetType().Name}"); }
                }
            }
            finally { Directory.Delete(data, true); }
        }
    }

    // The policy under test is the one BuildAsync registers for a host with one Claude seat (decision 21).
    static async Task Policy(X509Certificate2 server, X509Certificate2 peer)
    {
        var options = new RoomsPilot.Options(true, 8741, server.GetCertHashString(HashAlgorithmName.SHA256), peer.GetCertHashString(HashAlgorithmName.SHA256), [Entry("claude")]);
        string data = Integration.PrivateDirectory();
        try
        {
            await using var host = await RoomsPilot.BuildAsync(options, server, data, Plan(options));
            await Policy(host.Services.GetRequiredService<IRoomPolicy>(), host.Services.GetRequiredService<Caller>(),
                Plan(options).Single().Seat);
        }
        finally { Directory.Delete(data, true); }
    }

    static async Task Policy(IRoomPolicy policy, Caller actor, WindowsSeat claude)
    {
        var synthetic = RoomsPilot.SyntheticIds;
        var room = new Room(Guid.NewGuid(), null, "Policy", RoomMode.Roundtable, RoomState.Running, 1, DateTimeOffset.UtcNow,
            [new(claude.AgentId, "Author"), new(synthetic[0].Agent, "Reviewer")], RoomLimits.Pilot, Classification.NonSensitive,
            RoomsPilot.PolicyVersion, Visibility.Room, [claude.ProviderId, synthetic[0].Provider, synthetic[1].Provider]);
        var agent = new AgentRegistration(claude.AgentId, claude.ProviderId, claude.ModelId, [Capability.StructuredResponse], "native.claude", true, Entitlement.Permitted);
        var syntheticAgent = new AgentRegistration(synthetic[0].Agent, synthetic[0].Provider, "synthetic-v1", [Capability.StructuredResponse], "fixture.synthetic", true, Entitlement.Permitted);
        TurnRequest Turn(AgentRegistration a) => new(room.RoomId, Guid.NewGuid(), a.AgentId, 1, TurnPurpose.InitialAssessment, RoomMode.Roundtable,
            "Author", new([], false, null), DateTimeOffset.UtcNow.AddMinutes(1), [Capability.StructuredResponse]);
        async Task Decision(PolicyDecision expected, string label, Room? r = null, AgentRegistration? a = null, TurnRequest? t = null) =>
            Check(await policy.AuthorizeTurnAsync(actor, r ?? room, a ?? agent, t ?? Turn(a ?? agent), default) == expected, "seat policy " + label);
        await Decision(PolicyDecision.Permitted, "permits native.claude for the enrolled seat's own agent and provider");
        await Decision(PolicyDecision.Permitted, "keeps permitting the synthetic participant in use", a: syntheticAgent);
        await Decision(PolicyDecision.Denied, "refuses the seat with the fixture.synthetic profile", a: agent with { ExecutionProfile = "fixture.synthetic" });
        await Decision(PolicyDecision.Denied, "refuses the seat with the other family's profile", a: agent with { ExecutionProfile = "native.codex" });
        await Decision(PolicyDecision.Denied, "refuses the seat with its fixture profile", a: agent with { ExecutionProfile = "fixture.claude" });
        await Decision(PolicyDecision.Denied, "refuses the seat's agent with another provider", a: agent with { ProviderId = synthetic[1].Provider });
        await Decision(PolicyDecision.Denied, "refuses another agent with the seat's provider", a: agent with { AgentId = synthetic[1].Agent });
        await Decision(PolicyDecision.Denied, "refuses a synthetic identifier with a native profile", a: syntheticAgent with { ExecutionProfile = "native.claude" });
        await Decision(PolicyDecision.Denied, "refuses the synthetic participant not in use",
            a: syntheticAgent with { AgentId = synthetic[1].Agent, ProviderId = synthetic[1].Provider });
        await Decision(PolicyDecision.Denied, "refuses a private room", r: room with { Classification = Classification.Private });
        await Decision(PolicyDecision.Denied, "refuses a restricted room", r: room with { Classification = Classification.Restricted });
        await Decision(PolicyDecision.Denied, "refuses Debate mode", r: room with { Mode = RoomMode.Debate });
        await Decision(PolicyDecision.Denied, "refuses a turn asking for read-only tools",
            t: Turn(agent) with { AllowedCapabilities = [Capability.StructuredResponse, Capability.ReadOnlyTools] });
        await Decision(PolicyDecision.Denied, "refuses a seat registration advertising read-only tools",
            a: agent with { Capabilities = [Capability.StructuredResponse, Capability.ReadOnlyTools] });
        await Decision(PolicyDecision.Denied, "refuses a disabled seat registration", a: agent with { Enabled = false });
        await Decision(PolicyDecision.Denied, "refuses a seat whose provider the room does not allow", r: room with { AllowedProviderIds = [synthetic[0].Provider] });
    }
}
