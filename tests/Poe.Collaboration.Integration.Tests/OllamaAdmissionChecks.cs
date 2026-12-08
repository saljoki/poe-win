using System.Security.Cryptography;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Poe.Collaboration.Store;
using Poe.Contracts;
using Poe.Policy;
using Poe.Providers.Additional;
using Poe.Usage;
using PoeWin;

internal static class OllamaAdmissionChecks
{
    static void Check(bool pass, string name)
    {
        if (!pass) throw new InvalidOperationException("FAIL " + name);
        Console.WriteLine("PASS " + name);
    }

    static void Write<T>(string path, T value)
    {
        var options = new FileStreamOptions { Access = FileAccess.Write, Mode = FileMode.Create };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var file = new FileStream(path, options);
        JsonSerializer.Serialize(file, value, OllamaTurnAdmission.RecordFormat);
    }

    internal static void Run()
    {
        foreach (var context in new[] { "room", "directed", "credential", "role", "notice", "revoke-during-reservation" })
        {
            var root = Integration.PrivateDirectory();
            var policies = Integration.PrivateDirectory();
            try { Verify(root, policies, context); }
            finally { Directory.Delete(root, true); Directory.Delete(policies, true); }
        }
    }

    static void Verify(string root, string policies, string context)
    {
        using var rooms = new SqliteRoomStore(root);
        SqliteConnection Open(string name)
        {
            var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(root, name), Pooling = false }.ToString());
            db.Open();
            return db;
        }
        using var policyDb = Open("ollama-policy.sqlite");
        using var usageDb = Open("usage.sqlite");
        var grants = new SqliteGrantAuthority(policyDb);
        var usage = new UsageLedger(usageDb);
        var agent = new AgentRegistration(Guid.NewGuid(), Guid.NewGuid(), LocalProvider.Model, [], "local.ollama", true, Entitlement.Permitted);
        var project = Guid.NewGuid();
        var fx = new FixturePolicyService(grantAuthority: grants, projectId: project, boundAgentId: agent.AgentId);
        var now = fx.Clock.GetUtcNow();
        const string screened = "-----BEGIN PRIVATE KEY-----";
        var role = context == "role" ? screened : "author";
        var input = new CreateRoom(Guid.NewGuid(), project, "offline", RoomMode.Roundtable,
            [new(agent.AgentId, role), new(Guid.NewGuid(), "critic")], RoomLimits.Pilot, Classification.NonSensitive);
        var proposed = new Room(Guid.NewGuid(), project, input.Title, input.Mode, RoomState.Draft, 1, now, input.Participants,
            input.Limits, input.Classification, fx.Engine.ActivePolicyVersion, Visibility.Room, [agent.ProviderId]);
        var room = rooms.CreateAsync(fx.Operator, input, proposed, default).Result;
        void Append(string op, EventWrite item)
        {
            var cmd = new RoomCommand(room.Version, Guid.NewGuid());
            room = rooms.AppendAsync(room.RoomId, room.Version, new(fx.Operator.ActorId, cmd.IdempotencyKey, op,
                Convert.ToHexStringLower(SHA256.HashData(Wire.Encode(cmd)))), [item], default).Result;
        }
        Append("post", new MessageWrite(Guid.NewGuid(), SenderKind.Operator, fx.Operator.ActorId, [], MessageKind.Proposal,
            null, null, "offline brief", [], "fixture", Visibility.Room));
        Append("start", new StateWrite(RoomState.Running, RoomReasons.OperatorStart));
        var message = new Message(Guid.NewGuid(), room.RoomId, 1, SenderKind.Operator, fx.Operator.ActorId,
            context == "directed" ? [agent.AgentId] : [], MessageKind.Proposal, null, null, now,
            context == "credential" ? screened : "fixture report", [], "fixture",
            context == "directed" ? Visibility.Recipients : Visibility.Room);
        var turn = new TurnRequest(room.RoomId, Guid.NewGuid(), agent.AgentId, 1, TurnPurpose.InitialAssessment,
            RoomMode.Roundtable, role, new([message], context == "notice", context == "notice" ? screened : null), now.AddMinutes(10), []);
        string digest = OllamaPermit.Digest(turn);
        var pin = FixturePolicyService.CreateSyntheticPin(agentId: agent.AgentId, providerId: agent.ProviderId, modelId: agent.ModelId,
            executionProfile: agent.ExecutionProfile, advertised: [PolicyCapabilities.NetworkEgress]);
        var installation = new OllamaInstallation(Guid.NewGuid(), 1, agent, new("S-1-5-21-1-2-3-1001", 12, 123, new('d', 64)),
            "S-1-5-21-1-2-3-1002", new('e', 64), new('a', 64), new('b', 64), 81920, 512);
        var config = new OllamaEnrollmentRecord(1, installation, pin);
        var runtime = new RuntimeCapabilityAdvertisement("fixture.local", 1, [PolicyCapabilities.NetworkEgress]);
        OllamaTurnAdmission Admission(UsageLedger ledger, bool enabled = true, bool egress = true) => new(rooms, fx.Engine, ledger,
            policies, fx.Coordinator, fx.Operator.ActorId, turn, runtime, egress ? [PolicyCapabilities.NetworkEgress] : [], enabled, fx.Clock);
        var gate = Admission(usage);
        OllamaAdmission? Inspect() => gate.Inspect(agent.AgentId, turn.TurnId, digest);
        var enrollmentPath = Path.Combine(policies, agent.AgentId.ToString("N") + ".enrollment.json");
        var approvalPath = Path.Combine(policies, turn.TurnId.ToString("N") + ".approval.json");
        Check(Inspect() == null, "absent operator Ollama records refuse inspection");
        Write(enrollmentPath, config);
        var grant = grants.Issue(new(room.RoomId, turn.TurnId, agent.AgentId), [PolicyCapabilities.NetworkEgress],
            [new(ResourceKind.Destination, OllamaTurnAdmission.Destination, ResourceEffect.Export)], room.PolicyVersion, now.AddMinutes(15));
        long rev = grants.CurrentRevision(room.RoomId, agent.AgentId);
        OllamaTurnConsent Consent(Room target) => new(1, target.Version, 17,
            fx.Approve(OllamaTurnAdmission.Subject(config, target, digest, turn.TurnId, 17, rev), TimeSpan.FromMinutes(5)));
        Write(approvalPath, Consent(room with { Version = room.Version + 1 }));
        Check(Inspect() == null, "approval and managed-egress grant cannot manufacture an unclaimed turn");
        room = rooms.ClaimAsync(turn, room.Version, default).Result.Room;
        var consent = Consent(room);
        Write(approvalPath, new { unknown = "unrecognized record" });
        Check(Inspect() == null, "an invalid approval file supplies no grant");
        Write(approvalPath, consent);
        if (context is "directed" or "credential" or "role" or "notice")
        {
            usage.SetBudget(project, BudgetDimension.Room, room.RoomId, installation.ContextTokens);
            usage.SetBudget(project, BudgetDimension.Provider, agent.ProviderId, installation.ContextTokens);
            var purported = new OllamaAdmission(installation, new(installation.EnrollmentId, installation.Revision, room.RoomId,
                turn.TurnId, agent.AgentId, agent.ProviderId, digest, room.Classification, consent.OutputTokens, consent.Decision.ExpiresUtc),
                new(project, room.RoomId, agent.ProviderId), rev, installation.ContextTokens);
            bool refusedInspection = Inspect() is null;
            bool refusedReservation = !gate.ReserveFixtureDispatch(purported);
            var roomUsage = usage.Totals(project, BudgetDimension.Room, room.RoomId);
            var providerUsage = usage.Totals(project, BudgetDimension.Provider, agent.ProviderId);
            Check(refusedInspection && refusedReservation && roomUsage.OpenReservations == 0 && roomUsage.BudgetConsumed == 0 &&
                providerUsage.OpenReservations == 0 && providerUsage.BudgetConsumed == 0,
                $"an approved but nonexportable {context} refuses inspection and reservation with zero room and provider charge");
            return;
        }
        var admitted = Inspect() ?? throw new InvalidOperationException("FAIL eligible synthetic Ollama admission");
        Check(Admission(usage, enabled: false).Inspect(agent.AgentId, turn.TurnId, digest) == null &&
            Admission(usage, egress: false).Inspect(agent.AgentId, turn.TurnId, digest) == null,
            "a disabled exercise or missing configured egress capability refuses the approved fixture");
        var absentRuntime = new OllamaTurnAdmission(rooms, fx.Engine, usage, policies, fx.Coordinator, fx.Operator.ActorId,
            turn, null!, [PolicyCapabilities.NetworkEgress], true, fx.Clock);
        Check(absentRuntime.Inspect(agent.AgentId, turn.TurnId, digest) == null, "missing runtime evidence cannot fall back to the enrollment ceiling");
        if (OperatingSystem.IsWindows())
        {
            var file = new FileInfo(approvalPath);
            var widened = file.GetAccessControl(AccessControlSections.Access);
            var originalDacl = widened.GetSecurityDescriptorBinaryForm();
            widened.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                FileSystemRights.Read, AccessControlType.Allow));
            file.SetAccessControl(widened);
            try { Check(Inspect() == null, "shared Ollama approval file refuses before admission"); }
            finally
            {
                // SetAccessControl persists modified sections; a fresh, unmodified FileSecurity does not restore the DACL.
                var restore = file.GetAccessControl(AccessControlSections.Access);
                restore.SetSecurityDescriptorBinaryForm(originalDacl, AccessControlSections.Access);
                file.SetAccessControl(restore);
            }
        }
        else
        {
            var original = File.GetUnixFileMode(approvalPath);
            File.SetUnixFileMode(approvalPath, original | UnixFileMode.GroupRead);
            try { Check(Inspect() == null, "shared Ollama approval file refuses before admission"); }
            finally { File.SetUnixFileMode(approvalPath, original); }
        }
        Check(Inspect() is not null, "restoring the private approval permissions restores eligibility before the later checks");
        Check(admitted.Permit.OutputTokens == 17 && admitted.Permit.ExpiresUtc == consent.Decision.ExpiresUtc &&
            admitted.Ceiling == installation.ContextTokens, "protected claim, C28 approval and exact quota ceiling produce eligible synthetic admission");
        Check(gate.Inspect(agent.AgentId, turn.TurnId, new string('0', 64)) == null &&
            gate.Inspect(Guid.NewGuid(), turn.TurnId, digest) == null && gate.Inspect(agent.AgentId, Guid.NewGuid(), digest) == null,
            "selectors cannot replace the authoritative agent, turn or encoded request");
        Check(!gate.ReserveFixtureDispatch(admitted), "missing C30 caps withhold dispatch");
        usage.SetBudget(project, BudgetDimension.Room, room.RoomId, admitted.Ceiling);
        usage.SetBudget(project, BudgetDimension.Provider, agent.ProviderId, admitted.Ceiling - 1);
        Check(!gate.ReserveFixtureDispatch(admitted), "provider budget one token below the total context ceiling refuses");
        usage.SetBudget(project, BudgetDimension.Provider, agent.ProviderId, admitted.Ceiling);
        Write(approvalPath, consent with { OutputTokens = 18 });
        Check(Inspect() == null && !gate.ReserveFixtureDispatch(admitted), "increasing the approved output independently invalidates disclosure");
        Write(approvalPath, consent with { Decision = consent.Decision with { DecidedBy = fx.Coordinator.ActorId } });
        Check(Inspect() == null, "the host coordinator cannot impersonate the approving operator");
        Write(approvalPath, consent);
        Write(enrollmentPath, config with { PolicyPin = pin with { Isolation = IsolationTier.ReadOnlyPilotSeat } });
        Check(Inspect() == null, "a pilot seat cannot issue a managed local dispatch");
        Write(enrollmentPath, config with { Installation = installation with { LicenseSha256 = new('c', 64) } });
        Check(Inspect() == null, "replacing the reviewed license invalidates the approval before spending quota");
        foreach (var billing in new[] { BillingMode.Subscription, BillingMode.ExplicitPaidApi })
        {
            Write(enrollmentPath, config with { PolicyPin = pin with { Billing = billing } });
            Check(Inspect() == null, $"the {billing} billing mode cannot enable local inference");
        }
        Write(enrollmentPath, config);
        var scope = admitted.Scope;
        Check(usage.Totals(project, BudgetDimension.Room, scope.Room).OpenReservations == 0, "all failed inspections and quota checks spend nothing");
        if (context == "revoke-during-reservation")
        {
            // Revoke in the other real database after the C30 INSERT and before the admission handle can return.
            usageDb.CreateFunction("revoke_ollama_fixture", () => grants.RevokeGrant(grant.GrantId));
            using var hook = usageDb.CreateCommand();
            hook.CommandText = "CREATE TEMP TRIGGER revoke_fixture AFTER INSERT ON turns BEGIN SELECT revoke_ollama_fixture(); END";
            hook.ExecuteNonQuery();
            Check(!gate.ReserveFixtureDispatch(admitted) && usage.Totals(project, BudgetDimension.Room, scope.Room).OpenReservations == 1,
                "revocation during the quota write withholds dispatch and preserves the single charge");
            return;
        }
        Check(gate.ReserveFixtureDispatch(admitted) && !gate.ReserveFixtureDispatch(admitted),
            "one durable C30 reservation covers the fixture turn and refuses replay");
        using (var secondDb = Open("usage.sqlite"))
        {
            var restarted = new UsageLedger(secondDb);
            Check(!Admission(restarted).ReserveFixtureDispatch(admitted) &&
                restarted.Totals(project, BudgetDimension.Provider, scope.Provider).BudgetConsumed == admitted.Ceiling,
                "a fresh connection and authority preserve the single full-context charge");
        }
        grants.RevokeGrant(grant.GrantId);
        Check(Inspect() == null && !gate.IsCurrent(admitted), "revoked durable egress grant invalidates the inspected Ollama claim");
        grants.Issue(new(room.RoomId, turn.TurnId, agent.AgentId), [PolicyCapabilities.NetworkEgress],
            [new(ResourceKind.Destination, OllamaTurnAdmission.Destination, ResourceEffect.Export)], room.PolicyVersion, now.AddMinutes(15));
        Check(Inspect() == null, "reissuing the managed-egress grant cannot revive an earlier operator approval");
    }
}
