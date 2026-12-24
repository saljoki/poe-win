using System.Collections.Immutable;
using System.Net;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Poe.Collaboration.Web;
using Poe.Collaboration.Web.Features.Memory;
using Poe.Contracts;
using Poe.Memory;
using Poe.Memory.Personal;
using Poe.Policy;

var tests = new (string Name, Func<Task> Run)[]
{
    ("FeatureDisabledByDefaultFailsClosedAndTouchesNoDisk", () => { FeatureDisabledByDefaultFailsClosedAndTouchesNoDisk(); return Task.CompletedTask; }),
    ("OperatorConsentRequiredAndRevocationRevokesDisclosures", () => { OperatorConsentRequiredAndRevocationRevokesDisclosures(); return Task.CompletedTask; }),
    ("CrossOperatorIsolationAndSystemCallerRefused", () => { CrossOperatorIsolationAndSystemCallerRefused(); return Task.CompletedTask; }),
    ("ZeroPersonalToProjectBleedAndC14Interop", () => { ZeroPersonalToProjectBleedAndC14Interop(); return Task.CompletedTask; }),
    ("NoImplicitConnectedAccountIngestionOrUnapprovedProvenance", () => { NoImplicitConnectedAccountIngestionOrUnapprovedProvenance(); return Task.CompletedTask; }),
    ("CrudSearchOptimisticConcurrencyTombstoneAndIdempotency", () => { CrudSearchOptimisticConcurrencyTombstoneAndIdempotency(); return Task.CompletedTask; }),
    ("RetentionValidityAndExactExpireCount", () => { RetentionValidityAndExactExpireCount(); return Task.CompletedTask; }),
    ("CredentialScreeningAccuracyAndFullNoteDefenseInDepth", () => { CredentialScreeningAccuracyAndFullNoteDefenseInDepth(); return Task.CompletedTask; }),
    ("ConflictingNotes3WayAtomicResolutionIdempotencyAndSqlPushdown", () => { ConflictingNotes3WayAtomicResolutionIdempotencyAndSqlPushdown(); return Task.CompletedTask; }),
    ("ProviderDisclosureKindsExpiryAndInstantRevocation", () => { ProviderDisclosureKindsExpiryAndInstantRevocation(); return Task.CompletedTask; }),
    ("C28PolicyEnforcementAndPostLoopBudgetInvariantWithManyConflicts", () => { C28PolicyEnforcementAndPostLoopBudgetInvariantWithManyConflicts(); return Task.CompletedTask; }),
    ("ExportExcludesRetiredAndOtherOwners", () => { ExportExcludesRetiredAndOtherOwners(); return Task.CompletedTask; }),
    ("PrivateStorageGuardSymlinksPermissionsAndProjectAliasing", () => { PrivateStorageGuardSymlinksPermissionsAndProjectAliasing(); return Task.CompletedTask; }),
    ("SecureDeleteWipesNoteBytesOnDeleteExpireAndEdit", () => { SecureDeleteWipesNoteBytesOnDeleteExpireAndEdit(); return Task.CompletedTask; }),
    ("ForgottenTextLeavesNoOlderCopyOrIndexTerm", () => { ForgottenTextLeavesNoOlderCopyOrIndexTerm(); return Task.CompletedTask; }),
    ("OwedWipeOutlastsACrashARefusalAndAReader", () => { OwedWipeOutlastsACrashARefusalAndAReader(); return Task.CompletedTask; }),
    ("AnExpiredNoteIsNotErasedUntilASweepRemovesIt", () => { AnExpiredNoteIsNotErasedUntilASweepRemovesIt(); return Task.CompletedTask; }),
    ("OnlyForgettingTextRewritesTheFile", () => { OnlyForgettingTextRewritesTheFile(); return Task.CompletedTask; }),
    ("EndToEndHttpWithRealPersonalStoreAndC14ProjectMemory", EndToEndHttpWithRealPersonalStoreAndC14ProjectMemoryAsync),
};

int passed = 0;
foreach (var (name, run) in tests)
{
    try
    {
        await run();
        Console.WriteLine($"PASS {name}");
        passed++;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"FAIL {name}: {ex}");
        return 1;
    }
}

Console.WriteLine($"ALL {passed}/{tests.Length} Poe.Memory.Personal.Tests PASSED");
return 0;

static void Assert(bool condition, string message)
{
    if (!condition) throw new Exception("Assertion failed: " + message);
}

static void AssertContractError(ErrorCode expected, Action action, string context)
{
    try
    {
        action();
    }
    catch (ContractException ex) when (ex.Code == expected)
    {
        return;
    }
    catch (Exception ex)
    {
        throw new Exception($"{context}: expected ContractException({expected}), got {ex.GetType().Name}: {ex.Message}");
    }
    throw new Exception($"{context}: expected ContractException({expected}), but succeeded.");
}

static DateTimeOffset FixedClock(int year = 2026, int month = 6, int day = 1) =>
    new(year, month, day, 12, 0, 0, TimeSpan.Zero);

static PersonalProvenance DirectProvenance(Caller op, DateTimeOffset now) =>
    new(PersonalProvenanceKind.OperatorDirect, op.ActorId, now, ExplicitOperatorApproval: true);

static PersonalNoteProposal MakeProposal(
    Caller op,
    DateTimeOffset now,
    string title,
    string body,
    string? topicKey = null,
    PersonalNoteKind kind = PersonalNoteKind.Note,
    Classification classification = Classification.Private,
    PersonalDisclosureMode disclosureMode = PersonalDisclosureMode.LocalOnly,
    ImmutableArray<Guid> allowedProviders = default,
    Guid? noteId = null,
    int validDays = 30,
    int retainDays = 90)
{
    var today = DateOnly.FromDateTime(now.UtcDateTime);
    return new PersonalNoteProposal(
        NoteId: noteId ?? Guid.NewGuid(),
        Kind: kind,
        Title: title,
        Body: body,
        Classification: classification,
        ValidUntil: today.AddDays(validDays),
        RetainUntil: today.AddDays(retainDays),
        Provenance: DirectProvenance(op, now),
        TopicKey: topicKey,
        DisclosureMode: disclosureMode,
        AllowedProviderIds: allowedProviders);
}

static (CapabilityPolicyEngine Engine, InMemoryGrantAuthority Grants, AgentPolicyPin Pin, string Digest, Guid ProjectId, Guid RoomId, Guid TurnId, string PolicyVersion)
    CreatePolicyFixture(
        Caller op,
        Guid providerId,
        DateTimeOffset now,
        PolicyProfile profile = PolicyProfile.V2BoundedExtension,
        bool grantPersonalMemory = true,
        Guid? grantOwnerOverride = null,
        string resourceId = "personal.default")
{
    var projectId = Guid.NewGuid();
    var roomId = Guid.NewGuid();
    var turnId = Guid.NewGuid();
    var agentId = Guid.NewGuid();
    const string policyVersion = "v2.c29.test";

    var grants = new InMemoryGrantAuthority();
    var options = new PolicyEngineOptions(
        Profile: profile,
        ActivePolicyVersion: policyVersion,
        ApproverActorId: op.ActorId,
        Principals: [new PrincipalBinding(op, PrincipalRole.Operator, [projectId], CanApproveActions: true)],
        Destinations: []);

    var engine = new CapabilityPolicyEngine(options, grants, new FixedTimeProvider(now));

    var pin = new AgentPolicyPin(
        AgentId: agentId,
        ProviderId: providerId,
        ProviderAccountRef: null,
        ModelId: "fixture-model",
        ExecutionProfile: "fixture.synthetic",
        AdvertisedCapabilities: PolicyCapabilities.Canonical([PolicyCapabilities.MemoryPersonalRead, PolicyCapabilities.MemoryProjectRead]),
        EnrollmentRevision: 1,
        Enabled: true,
        Entitlement: Entitlement.Permitted,
        Terms: TermsAttestation.Permitted,
        Billing: BillingMode.Fixture,
        PaidApiExplicitOptIn: false,
        Isolation: IsolationTier.PerPairEgressFiltered,
        HasFilesystemQuota: true,
        AcceptedRisks: []);
    string digest = pin.ComputeIdentityDigest();

    if (grantPersonalMemory)
    {
        Guid ownerAgent = grantOwnerOverride ?? agentId;
        grants.Issue(
            scope: new GrantScope(roomId, turnId, ownerAgent),
            capabilities: [PolicyCapabilities.MemoryPersonalRead],
            resources: [new Poe.Policy.ResourceScope(ResourceKind.MemoryPersonal, resourceId, ResourceEffect.Read, null, ownerAgent)],
            policyVersion: policyVersion,
            expiresUtc: now.AddHours(1));
    }

    return (engine, grants, pin, digest, projectId, roomId, turnId, policyVersion);
}

static void FeatureDisabledByDefaultFailsClosedAndTouchesNoDisk()
{
    var now = FixedClock();
    var op = new Caller(Guid.NewGuid());
    var providerId = Guid.NewGuid();
    string tempDir = Path.Combine(Path.GetTempPath(), $"poe-c29-disabled-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempDir);
    try
    {
        using var store = PersonalMemoryStore.OpenPrivateDirectory(tempDir, options: null, utcNow: () => now);
        Assert(!store.IsEnabled, "PersonalMemoryStore must be disabled by default");
        Assert(Directory.GetFiles(tempDir).Length == 0, "Disabled store must not create any files on disk");

        var (engine, _, pin, digest, projectId, roomId, turnId, polVer) = CreatePolicyFixture(op, providerId, now);
        var recallReq = new PersonalRecallRequest(op, projectId, roomId, turnId, Classification.Private, polVer,
            pin, digest, 1, [PolicyCapabilities.MemoryPersonalRead], "personal.default", "test", 4096);

        AssertContractError(ErrorCode.Denied, () => store.GetConsent(op), "GetConsent disabled");
        AssertContractError(ErrorCode.Denied, () => store.GrantConsent(op), "GrantConsent disabled");
        AssertContractError(ErrorCode.Denied, () => store.RevokeConsent(op), "RevokeConsent disabled");
        AssertContractError(ErrorCode.Denied, () => store.CreateNote(op, MakeProposal(op, now, "T", "Body")), "CreateNote disabled");
        AssertContractError(ErrorCode.Denied, () => store.UpdateNote(op, new PersonalNoteUpdate(Guid.NewGuid(), 1, "T", "B", Classification.Private, DateOnly.FromDateTime(now.UtcDateTime).AddDays(5), DateOnly.FromDateTime(now.UtcDateTime).AddDays(10))), "UpdateNote disabled");
        AssertContractError(ErrorCode.Denied, () => store.ResolveConflict(op, new ConflictResolutionRequest(Guid.NewGuid(), 1, [new SupersededNoteVersion(Guid.NewGuid(), 1)], "reason")), "ResolveConflict disabled");
        AssertContractError(ErrorCode.Denied, () => store.SearchNotes(op), "SearchNotes disabled");
        AssertContractError(ErrorCode.Denied, () => store.InspectNote(op, Guid.NewGuid()), "InspectNote disabled");
        AssertContractError(ErrorCode.Denied, () => store.DeleteNote(op, Guid.NewGuid(), 1), "DeleteNote disabled");
        AssertContractError(ErrorCode.Denied, () => store.SetProviderDisclosure(op, new(providerId, true, Classification.Private, [PersonalNoteKind.Note], DateOnly.FromDateTime(now.UtcDateTime).AddDays(10))), "SetDisclosure disabled");
        AssertContractError(ErrorCode.Denied, () => store.RevokeProviderDisclosure(op, providerId), "RevokeProviderDisclosure disabled");
        AssertContractError(ErrorCode.Denied, () => store.RevokeAllProviderDisclosures(op), "RevokeAllProviderDisclosures disabled");
        AssertContractError(ErrorCode.Denied, () => store.ListProviderDisclosures(op), "ListProviderDisclosures disabled");
        AssertContractError(ErrorCode.Denied, () => store.RecallForAgent(recallReq, engine), "RecallForAgent disabled");
        AssertContractError(ErrorCode.Denied, () => store.Export(op), "Export disabled");
        AssertContractError(ErrorCode.Denied, () => store.Expire(), "Expire disabled");
    }
    finally
    {
        try { Directory.Delete(tempDir, recursive: true); } catch { }
    }
}

static void OperatorConsentRequiredAndRevocationRevokesDisclosures()
{
    var now = FixedClock();
    var op = new Caller(Guid.NewGuid());
    var providerId = Guid.NewGuid();
    using var store = new PersonalMemoryStore(":memory:", new PersonalMemoryFeatureOptions(Enabled: true), () => now);

    var initial = store.GetConsent(op);
    Assert(!initial.Granted && initial.Revision == 0, "Consent must default to revoked");

    AssertContractError(ErrorCode.Denied,
        () => store.CreateNote(op, MakeProposal(op, now, "Pref", "Dark theme")),
        "Create without consent");

    var granted = store.GrantConsent(op);
    Assert(granted.Granted && granted.Revision == 1, "Consent should be granted rev 1");

    var note = store.CreateNote(op, MakeProposal(op, now, "Theme", "Prefer dark theme for coding",
        disclosureMode: PersonalDisclosureMode.ApprovedProvidersOnly));

    store.SetProviderDisclosure(op, new(providerId, true, Classification.Private, [PersonalNoteKind.Note],
        DateOnly.FromDateTime(now.UtcDateTime).AddDays(30)));

    var (engine, _, pin, digest, projectId, roomId, turnId, polVer) = CreatePolicyFixture(op, providerId, now);
    var recallReq = new PersonalRecallRequest(op, projectId, roomId, turnId, Classification.Private, polVer,
        pin, digest, 1, [PolicyCapabilities.MemoryPersonalRead], "personal.default", "dark theme", 4096);

    var packetBytes = store.RecallForAgent(recallReq, engine);
    var packet = Wire.Decode<PersonalRecallPacket>(packetBytes);
    Assert(packet.Items.Count == 1 && packet.Items[0].NoteId == note.NoteId, "Expected recall while consented");

    // Create two conflicting notes before revoking consent so ResolveConflict-without-consent can be verified too
    var cNote1 = store.CreateNote(op, MakeProposal(op, now, "Theme conflict A", "Conflict option A", topicKey: "pref.theme"));
    var cNote2 = store.CreateNote(op, MakeProposal(op, now, "Theme conflict B", "Conflict option B", topicKey: "pref.theme"));

    // Revoke consent -> writes, conflict resolution, allowing disclosures, AND recall immediately fail closed!
    var revoked = store.RevokeConsent(op);
    Assert(!revoked.Granted && revoked.Revision == 2, "Consent should be revoked rev 2");
    Assert(store.ListProviderDisclosures(op).All(d => !d.Allowed), "RevokeConsent must atomically revoke active provider disclosures");

    AssertContractError(ErrorCode.Denied, () => store.RecallForAgent(recallReq, engine), "Recall after consent revoke");
    AssertContractError(ErrorCode.Denied, () => store.CreateNote(op, MakeProposal(op, now, "T2", "Body2")), "Create after consent revoke");
    AssertContractError(ErrorCode.Denied, () => store.UpdateNote(op, new PersonalNoteUpdate(
        note.NoteId, note.Version, "Updated while revoked", "Should fail",
        Classification.Private, note.ValidUntil, note.RetainUntil)), "UpdateNote after consent revoke");
    Assert(store.InspectNote(op, note.NoteId)!.Version == 1, "Failed UpdateNote must leave version unchanged");
    AssertContractError(ErrorCode.Denied, () => store.ResolveConflict(op, new ConflictResolutionRequest(
        cNote1.NoteId, cNote1.Version, [new SupersededNoteVersion(cNote2.NoteId, cNote2.Version)], "Should fail")),
        "ResolveConflict after consent revoke");
    Assert(store.InspectNote(op, cNote1.NoteId)!.ConflictState == ConflictState.Conflicting, "Failed ResolveConflict must leave conflict state unchanged");
    AssertContractError(ErrorCode.Denied, () => store.SetProviderDisclosure(op, new(providerId, true, Classification.Private,
        [PersonalNoteKind.Note], DateOnly.FromDateTime(now.UtcDateTime).AddDays(30))),
        "SetProviderDisclosure(allowed: true) after consent revoke");

    // Re-granting consent MUST NOT silently re-enable previously allowed providers!
    store.GrantConsent(op);
    AssertContractError(ErrorCode.Denied, () => store.RecallForAgent(recallReq, engine),
        "Re-granting consent must not silently restore revoked provider disclosures");

    // Owner can still inspect, export, and delete own data after revoking consent again
    store.RevokeConsent(op);
    var inspected = store.InspectNote(op, note.NoteId);
    Assert(inspected is not null && inspected.NoteId == note.NoteId, "Owner can still inspect after revoking consent");
    var exported = store.Export(op);
    Assert(exported.Notes.Length == 3 && !exported.Consent.Granted, "Owner can still export after revoking consent");
    store.DeleteNote(op, note.NoteId, note.Version);
    Assert(store.InspectNote(op, note.NoteId) is null, "Owner can delete own note even while consent revoked");
}

static void CrossOperatorIsolationAndSystemCallerRefused()
{
    var now = FixedClock();
    var today = DateOnly.FromDateTime(now.UtcDateTime);
    var opA = new Caller(Guid.NewGuid());
    var opB = new Caller(Guid.NewGuid());
    var providerId = Guid.NewGuid();
    var systemCaller = new Caller(Message.SystemSenderId);

    using var store = new PersonalMemoryStore(":memory:", new PersonalMemoryFeatureOptions(Enabled: true), () => now);
    AssertContractError(ErrorCode.Unauthorized, () => store.GrantConsent(systemCaller), "System caller refused");
    AssertContractError(ErrorCode.Unauthorized, () => store.GrantConsent(new Caller(Guid.Empty)), "Empty caller refused");

    store.GrantConsent(opA);
    store.GrantConsent(opB);
    store.SetProviderDisclosure(opA, new(providerId, true, Classification.Private, [PersonalNoteKind.Note], today.AddDays(30)));
    store.SetProviderDisclosure(opB, new(providerId, true, Classification.Private, [PersonalNoteKind.Note], today.AddDays(30)));

    var noteA = store.CreateNote(opA, MakeProposal(opA, now, "Alpha secret preference", "Only for operator A sharedrecallword",
        topicKey: "pref.alpha", disclosureMode: PersonalDisclosureMode.ApprovedProvidersOnly));

    Assert(store.InspectNote(opB, noteA.NoteId) is null, "Op B cannot inspect Op A note");
    Assert(store.SearchNotes(opB, "Alpha").IsEmpty, "Op B cannot FTS-search Op A note");
    Assert(store.SearchNotes(opB, query: null).IsEmpty, "Op B list-mode SearchNotes(null) must not return Op A notes");
    Assert(store.SearchNotes(opB, query: "").IsEmpty, "Op B list-mode SearchNotes(\"\") must not return Op A notes");
    Assert(store.Export(opB).Notes.IsEmpty, "Op B export cannot contain Op A note");

    // Two-owner RecallForAgent isolation: Op B with full consent/disclosure/grant must NOT recall Op A's ApprovedProvidersOnly note!
    var (engineB, _, pinB, digestB, projB, roomB, turnB, polVerB) = CreatePolicyFixture(opB, providerId, now);
    var packetB = Wire.Decode<PersonalRecallPacket>(store.RecallForAgent(
        new PersonalRecallRequest(opB, projB, roomB, turnB, Classification.Private, polVerB,
            pinB, digestB, 1, [PolicyCapabilities.MemoryPersonalRead], "personal.default", "sharedrecallword", 4096),
        engineB));
    Assert(packetB.Items.Count == 0, "Op B RecallForAgent must never return Op A's note");

    AssertContractError(ErrorCode.Conflict, () => store.DeleteNote(opB, noteA.NoteId, noteA.Version), "Op B cannot delete Op A note");
    AssertContractError(ErrorCode.Conflict, () => store.UpdateNote(opB, new PersonalNoteUpdate(
        noteA.NoteId, noteA.Version, "Hijack", "Hijack", Classification.Private, noteA.ValidUntil, noteA.RetainUntil)),
        "Op B cannot update Op A note");

    // Cross-owner ResolveConflict supersede attack: Op B owns a note on the same topicKey and tries to supersede Op A's note!
    var noteB = store.CreateNote(opB, MakeProposal(opB, now, "Op B note on same topic", "Owned by Op B", topicKey: "pref.alpha"));
    AssertContractError(ErrorCode.Conflict, () => store.ResolveConflict(opB, new ConflictResolutionRequest(
        noteB.NoteId, noteB.Version, [new SupersededNoteVersion(noteA.NoteId, noteA.Version)], "Cross-owner hijack")),
        "Op B cannot supersede Op A's note via ResolveConflict");
    var noteAAfter = store.InspectNote(opA, noteA.NoteId);
    Assert(noteAAfter is not null && noteAAfter.SupersededByNoteId is null && noteAAfter.Version == 1,
        "Op A's note must remain untouched after cross-owner ResolveConflict attempt");
}

static void ZeroPersonalToProjectBleedAndC14Interop()
{
    var now = FixedClock();
    var today = DateOnly.FromDateTime(now.UtcDateTime);
    var op = new Caller(Guid.NewGuid());
    var providerId = Guid.NewGuid();
    var agentId = Guid.NewGuid();
    var agent2Id = Guid.NewGuid();
    var projectId = Guid.NewGuid();
    var roomId = Guid.NewGuid();

    using var projectMemory = new ProjectMemory(":memory:", () => today);
    using var personalStore = new PersonalMemoryStore(":memory:", new PersonalMemoryFeatureOptions(Enabled: true), () => now);
    var coordinator = new ScopedMemoryCoordinator(projectMemory, personalStore);

    personalStore.GrantConsent(op);
    var personalNote = personalStore.CreateNote(op, MakeProposal(
        op, now, "Personal Zebra Note", "zebra_token_shared personal preference never for project",
        disclosureMode: PersonalDisclosureMode.ApprovedProvidersOnly));

    var room = new Room(
        RoomId: roomId,
        ProjectId: projectId,
        Title: "Work Room",
        Mode: RoomMode.Roundtable,
        State: RoomState.Running,
        Version: 1,
        CreatedUtc: now,
        Participants: [new Participant(agentId, "builder"), new Participant(agent2Id, "reviewer")],
        Limits: RoomLimits.Pilot,
        Classification: Classification.Private,
        PolicyVersion: "v2.c29.test",
        Visibility: Visibility.Room,
        AllowedProviderIds: [providerId]);

    var reg = new AgentRegistration(
        AgentId: agentId,
        ProviderId: providerId,
        ModelId: "fixture-model",
        Capabilities: [Capability.StructuredResponse],
        ExecutionProfile: "fixture.synthetic",
        Enabled: true,
        PolicyStatus: Entitlement.Permitted);

    var msg = new Message(
        MessageId: Guid.NewGuid(),
        RoomId: roomId,
        Sequence: 1,
        SenderKind: SenderKind.Operator,
        SenderId: op.ActorId,
        RecipientIds: [],
        Kind: MessageKind.Proposal,
        ReplyTo: null,
        TurnId: null,
        CreatedUtc: now,
        Content: "Project architecture uses zebra_token_shared deterministic pipeline.",
        Artifacts: [],
        Provenance: "operator",
        Visibility: Visibility.Room);

    projectMemory.Observe(room, msg, revision: 1, SourceChannel.Visible, allowProjectSharing: true);
    var opHandle = projectMemory.RegisterOperator(room, op, Classification.Private);
    var agentHandle = projectMemory.RegisterAgent(room, reg, Classification.Private);
    var candidate = new Candidate(
        Note: Guid.NewGuid(),
        Kind: NoteKind.Decision,
        Source: msg.MessageId,
        SourceVersion: 1,
        ExpectedVersion: 0,
        Excerpt: "Project architecture uses zebra_token_shared deterministic pipeline.",
        Provider: providerId,
        ProjectWide: true,
        ValidUntil: today.AddDays(30),
        RetainUntil: today.AddDays(90));
    var approvalToken = projectMemory.Approve(opHandle, candidate);
    projectMemory.Promote(opHandle, approvalToken, candidate);

    // Project scope search returns ONLY project note, never personal note
    var projectResults = coordinator.SearchScope(KnowledgeScope.Project, op, opHandle, "zebra_token_shared");
    Assert(projectResults.Length == 1 && projectResults[0].Scope == KnowledgeScope.Project && projectResults[0].NoteId == candidate.Note,
        "Project search must contain only project note and zero personal bleed");

    // Overlong query on Project scope rejected consistently with Personal scope
    AssertContractError(ErrorCode.InvalidInput,
        () => coordinator.SearchScope(KnowledgeScope.Project, op, opHandle, new string('a', 129)),
        "Project search query > 128 chars rejected");

    // Revoked/invalid project operator handle maps cleanly to Unauthorized
    AssertContractError(ErrorCode.Unauthorized,
        () => coordinator.SearchScope(KnowledgeScope.Project, op, Guid.NewGuid(), "zebra"),
        "Invalid project handle returns Unauthorized");

    // Personal scope search returns ONLY personal note, never project note
    var personalResults = coordinator.SearchScope(KnowledgeScope.Personal, op, query: "zebra_token_shared");
    Assert(personalResults.Length == 1 && personalResults[0].Scope == KnowledgeScope.Personal && personalResults[0].NoteId == personalNote.NoteId,
        "Personal search must contain only personal note and zero project bleed");

    // C14 project ContextForTurn NEVER includes personal note
    var turn = new TurnRequest(
        RoomId: roomId,
        TurnId: Guid.NewGuid(),
        AgentId: agentId,
        Round: 1,
        Purpose: TurnPurpose.InitialAssessment,
        Mode: RoomMode.Roundtable,
        Role: "builder",
        Context: new ContextSnapshot([msg], false, null),
        DeadlineUtc: now.AddMinutes(5),
        AllowedCapabilities: [Capability.StructuredResponse]);
    var projectPacketBytes = coordinator.RecallProjectContext(agentHandle, turn, room, reg, Classification.Private, "zebra_token_shared");
    Assert(projectPacketBytes is not null, "Project packet expected");
    var projectPacket = Wire.Decode<Packet>(projectPacketBytes!);
    Assert(projectPacket.Items.Count == 1 && projectPacket.Items[0].Note == candidate.Note,
        "Project turn context must never include personal notes");

    // Automatic personal -> project sharing and connected-account ingestion fail closed
    AssertContractError(ErrorCode.Denied, () => coordinator.SharePersonalNoteToProject(op, personalNote.NoteId, projectId), "Share personal to project");
    AssertContractError(ErrorCode.Denied, () => coordinator.IngestFromConnectedAccount(op, "gmail", "auto-imported"), "Connected account ingest");
}

static void NoImplicitConnectedAccountIngestionOrUnapprovedProvenance()
{
    var now = FixedClock();
    var today = DateOnly.FromDateTime(now.UtcDateTime);
    var op = new Caller(Guid.NewGuid());
    var otherOp = new Caller(Guid.NewGuid());
    using var store = new PersonalMemoryStore(":memory:", new PersonalMemoryFeatureOptions(Enabled: true), () => now);
    store.GrantConsent(op);

    var extProv = new PersonalProvenance(PersonalProvenanceKind.OperatorDirect, op.ActorId, now, true, ExternalAccountSource: "google-drive");
    AssertContractError(ErrorCode.Denied, () => store.CreateNote(op, new PersonalNoteProposal(
        Guid.NewGuid(), PersonalNoteKind.Note, "Import", "Body", Classification.Private, today.AddDays(5), today.AddDays(10), extProv)),
        "External account source denied");

    var unapproved = new PersonalProvenance(PersonalProvenanceKind.OperatorDirect, op.ActorId, now, ExplicitOperatorApproval: false);
    AssertContractError(ErrorCode.InvalidInput, () => store.CreateNote(op, new PersonalNoteProposal(
        Guid.NewGuid(), PersonalNoteKind.Note, "Auto", "Body", Classification.Private, today.AddDays(5), today.AddDays(10), unapproved)),
        "Unapproved provenance rejected");

    var wrongApprover = new PersonalProvenance(PersonalProvenanceKind.OperatorDirect, otherOp.ActorId, now, ExplicitOperatorApproval: true);
    AssertContractError(ErrorCode.Denied, () => store.CreateNote(op, new PersonalNoteProposal(
        Guid.NewGuid(), PersonalNoteKind.Note, "Forged", "Body", Classification.Private, today.AddDays(5), today.AddDays(10), wrongApprover)),
        "Mismatched approver denied");

    var missingRoomRef = new PersonalProvenance(PersonalProvenanceKind.ApprovedRoomExcerpt, op.ActorId, now, ExplicitOperatorApproval: true);
    AssertContractError(ErrorCode.InvalidInput, () => store.CreateNote(op, new PersonalNoteProposal(
        Guid.NewGuid(), PersonalNoteKind.Decision, "Room", "Body", Classification.Private, today.AddDays(5), today.AddDays(10), missingRoomRef)),
        "Room excerpt without room/message ref rejected");

    var badEnum = new PersonalProvenance((PersonalProvenanceKind)99, op.ActorId, now, ExplicitOperatorApproval: true);
    AssertContractError(ErrorCode.InvalidInput, () => store.CreateNote(op, new PersonalNoteProposal(
        Guid.NewGuid(), PersonalNoteKind.Note, "Bad", "Body", Classification.Private, today.AddDays(5), today.AddDays(10), badEnum)),
        "Unknown provenance enum rejected");

    // LocalOnly note with non-empty AllowedProviderIds rejected
    AssertContractError(ErrorCode.InvalidInput, () => store.CreateNote(op, MakeProposal(
        op, now, "Bad local", "Body", disclosureMode: PersonalDisclosureMode.LocalOnly, allowedProviders: [Guid.NewGuid()])),
        "LocalOnly with non-empty AllowedProviderIds rejected");
}

static void CrudSearchOptimisticConcurrencyTombstoneAndIdempotency()
{
    var now = FixedClock();
    var op = new Caller(Guid.NewGuid());
    using var store = new PersonalMemoryStore(":memory:", new PersonalMemoryFeatureOptions(Enabled: true), () => now);
    store.GrantConsent(op);

    var idemKey = Guid.NewGuid();
    var proposal = MakeProposal(op, now, "Build style", "Always run Release builds with locked restore", topicKey: "pref.build");
    var created1 = store.CreateNote(op, proposal, idemKey);
    var created2 = store.CreateNote(op, proposal, idemKey);
    Assert(created1.NoteId == created2.NoteId && created2.Version == 1, "Idempotent replay must return identical note without duplicate");
    var later = store.CreateNote(op, proposal with { Provenance = proposal.Provenance with { ApprovedUtc = now.AddMinutes(1) } }, idemKey);
    Assert(later.NoteId == created1.NoteId && later.Version == 1 && later.Provenance.ApprovedUtc == created1.Provenance.ApprovedUtc,
        "A retry approved a minute later must return the first note and keep its approval time");

    var alteredProposal = proposal with { Body = "Different body" };
    AssertContractError(ErrorCode.Conflict, () => store.CreateNote(op, alteredProposal, idemKey), "Idempotency key reuse with altered payload");

    var hits = store.SearchNotes(op, "locked restore");
    Assert(hits.Length == 1 && hits[0].NoteId == created1.NoteId, "FTS search should match body");
    var safePunctuation = store.SearchNotes(op, "locked\" OR 1=1 --");
    Assert(safePunctuation.Length == 0 || safePunctuation.All(n => n.OwnerOperatorId == op.ActorId), "FTS query must remain safely quoted");

    var updated = store.UpdateNote(op, new PersonalNoteUpdate(
        created1.NoteId, ExpectedVersion: 1, "Build style v2", "Run Release and check warnings",
        Classification.Private, created1.ValidUntil, created1.RetainUntil, "pref.build"));
    Assert(updated.Version == 2 && updated.Title == "Build style v2", "Update should increment version");

    AssertContractError(ErrorCode.Conflict, () => store.UpdateNote(op, new PersonalNoteUpdate(
        created1.NoteId, ExpectedVersion: 1, "Stale", "Stale",
        Classification.Private, created1.ValidUntil, created1.RetainUntil, "pref.build")),
        "Stale version update must fail");

    AssertContractError(ErrorCode.Conflict, () => store.CreateNote(op, proposal, idemKey), "An update forgets the digest of the text it replaced");

    AssertContractError(ErrorCode.Conflict, () => store.DeleteNote(op, created1.NoteId, expectedVersion: 1), "Stale delete fails");
    store.DeleteNote(op, created1.NoteId, expectedVersion: 2);
    Assert(store.InspectNote(op, created1.NoteId) is null, "Deleted note must disappear from inspect");
    Assert(store.SearchNotes(op, "warnings").IsEmpty, "Deleted note must disappear from FTS search");

    AssertContractError(ErrorCode.Conflict,
        () => store.CreateNote(op, MakeProposal(op, now, "Resurrect", "Attempt", noteId: created1.NoteId)),
        "Tombstoned noteId cannot be resurrected");

    // A receipt that outlived its note would answer NotFound here. SecureDeleteWipes... looks for it in the file.
    var deletedKey = Guid.NewGuid();
    var deleted = MakeProposal(op, now, "Deleted", "Deleted body");
    store.DeleteNote(op, store.CreateNote(op, deleted, deletedKey).NoteId, expectedVersion: 1);
    AssertContractError(ErrorCode.Conflict, () => store.CreateNote(op, deleted, deletedKey), "Deletion forgets the digest of the text");
    var keptKey = Guid.NewGuid();
    var kept = MakeProposal(op, now, "Kept", "Kept body", validDays: 30, retainDays: 60);
    store.CreateNote(op, kept, keptKey);
    store.Expire();
    Assert(store.CreateNote(op, kept, keptKey).Version == 1, "A note that is still there still answers a retry");
}

static void RetentionValidityAndExactExpireCount()
{
    var currentTime = FixedClock(2026, 6, 1);
    var op = new Caller(Guid.NewGuid());
    var providerId = Guid.NewGuid();
    using var store = new PersonalMemoryStore(":memory:", new PersonalMemoryFeatureOptions(Enabled: true), () => currentTime);
    store.GrantConsent(op);
    store.SetProviderDisclosure(op, new(providerId, true, Classification.Private, [PersonalNoteKind.Note],
        DateOnly.FromDateTime(currentTime.UtcDateTime).AddDays(60)));

    // CreateNote with ValidUntil == today or < today must be rejected (kills ValidUntil <= today mutant)
    AssertContractError(ErrorCode.InvalidInput,
        () => store.CreateNote(op, MakeProposal(op, currentTime, "Zero valid", "Expires today", validDays: 0, retainDays: 5)),
        "CreateNote with ValidUntil == today must fail");
    AssertContractError(ErrorCode.InvalidInput,
        () => store.CreateNote(op, MakeProposal(op, currentTime, "Past valid", "Expired yesterday", validDays: -1, retainDays: 5)),
        "CreateNote with ValidUntil < today must fail");

    var note1 = store.CreateNote(op, MakeProposal(op, currentTime, "Short term 1", "Temporary context note one",
        disclosureMode: PersonalDisclosureMode.ApprovedProvidersOnly, validDays: 2, retainDays: 5));
    var note2 = store.CreateNote(op, MakeProposal(op, currentTime, "Short term 2", "Temporary context note two",
        disclosureMode: PersonalDisclosureMode.ApprovedProvidersOnly, validDays: 2, retainDays: 5));
    var longNote = store.CreateNote(op, MakeProposal(op, currentTime, "Long term", "Keep alive", validDays: 30, retainDays: 60));

    currentTime = FixedClock(2026, 6, 4);
    var inspected = store.InspectNote(op, note1.NoteId);
    Assert(inspected is not null && inspected.Stale, "Note past ValidUntil must be marked stale");

    var (engine, _, pin, digest, projectId, roomId, turnId, polVer) = CreatePolicyFixture(op, providerId, currentTime);
    var packet = Wire.Decode<PersonalRecallPacket>(store.RecallForAgent(
        new PersonalRecallRequest(op, projectId, roomId, turnId, Classification.Private, polVer,
            pin, digest, 1, [PolicyCapabilities.MemoryPersonalRead], "personal.default", "Temporary", 4096),
        engine));
    Assert(packet.Items.Count == 0, "Stale notes past ValidUntil must not be recalled");

    // Advance past RetainUntil WITHOUT calling Expire() -> list-mode SearchNotes(null) must already exclude expired rows!
    currentTime = FixedClock(2026, 6, 7);
    var listBeforeExpire = store.SearchNotes(op, query: null);
    Assert(listBeforeExpire.Length == 1 && listBeforeExpire[0].NoteId == longNote.NoteId,
        $"List-mode SearchNotes must hide notes past RetainUntil even before Expire() runs; got {listBeforeExpire.Length}");

    int expiredCount = store.Expire();
    Assert(expiredCount == 2, $"Expected exact Expire() count == 2 (not 2*N), got {expiredCount}");
    Assert(store.InspectNote(op, note1.NoteId) is null && store.InspectNote(op, note2.NoteId) is null, "Expired notes must be removed");
    Assert(store.InspectNote(op, longNote.NoteId) is not null, "Unexpired note must remain");
    AssertContractError(ErrorCode.Conflict,
        () => store.CreateNote(op, MakeProposal(op, currentTime, "Reuse", "Reuse", noteId: note1.NoteId)),
        "Expired tombstoned noteId cannot be recreated");
}

static void CredentialScreeningAccuracyAndFullNoteDefenseInDepth()
{
    var now = FixedClock();
    var today = DateOnly.FromDateTime(now.UtcDateTime);
    var op = new Caller(Guid.NewGuid());
    var providerId = Guid.NewGuid();
    string tempDb = Path.Combine(Path.GetTempPath(), $"poe-c29-cred-{Guid.NewGuid():N}.sqlite");
    try
    {
        using var store = new PersonalMemoryStore(tempDb, new PersonalMemoryFeatureOptions(Enabled: true), () => now);
        store.GrantConsent(op);
        store.SetProviderDisclosure(op, new(providerId, true, Classification.Private, [PersonalNoteKind.Note], today.AddDays(30)));

        // Harmless engineering terminology without assignment delimiter MUST be allowed (no false positive!)
        var benign = store.CreateNote(op, MakeProposal(op, now, "Auth checklist", "Rotate api_key weekly and review refresh_token rotation policy."));
        Assert(benign.Version == 1, "Benign discussion of api_key/refresh_token without value assignment must be allowed");

        string[] secrets =
        [
            "ghp_1234567890abcdef1234567890abcdef1234",
            "X_ghp_1234567890abcdef1234567890abcdef1234",
            "ghp_\u200B1234567890abcdef1234567890abcdef1234",
            "glpat-1234567890abcdef1234",
            "hf_1234567890abcdefghij1234",
            "npm_1234567890abcdefghij1234",
            "sk_live_1234567890abcdef1234",
            "sk-ant-api03-1234567890abcdef1234567890",
            "ASIA1234567890ABCDEF",
            "xoxb-1234567890-abcdef123456",
            "-----BEGIN RSA PRIVATE KEY-----\nMIIE...",
            "access_token = supersecretvalue12345",
            "api_key: supersecretvalue12345",
            "password: supersecretpassword",
            "token=mysecretvalue12345",
            "Bearer abcdef1234567890",
            "Authorization: Bearer abcdef1234567890",
            "AIzaSyD-123456789012345678901234567890123"
        ];
        foreach (var secret in secrets)
        {
            AssertContractError(ErrorCode.Denied,
                () => store.CreateNote(op, MakeProposal(op, now, "Note", $"Do not store {secret}")),
                $"Secret body rejected: {secret[..Math.Min(12, secret.Length)]}");
        }

        // UpdateNote must reject credentials in title/body (kills UpdateNote RejectCredentials mutant)
        AssertContractError(ErrorCode.Denied, () => store.UpdateNote(op, new PersonalNoteUpdate(
            benign.NoteId, benign.Version, "Auth checklist", "Leaked ghp_1234567890abcdef1234567890abcdef1234",
            Classification.Private, benign.ValidUntil, benign.RetainUntil)),
            "UpdateNote must reject credential-shaped body");

        // ResolveConflict must reject credentials in Reason and UpdatedWinningBody (kills ResolveConflict RejectCredentials mutant)
        var cf1 = store.CreateNote(op, MakeProposal(op, now, "Cred conflict 1", "Option one", topicKey: "pref.credtest"));
        var cf2 = store.CreateNote(op, MakeProposal(op, now, "Cred conflict 2", "Option two", topicKey: "pref.credtest"));
        AssertContractError(ErrorCode.Denied, () => store.ResolveConflict(op, new ConflictResolutionRequest(
            cf1.NoteId, cf1.Version, [new SupersededNoteVersion(cf2.NoteId, cf2.Version)],
            "Reason with ghp_1234567890abcdef1234567890abcdef1234")),
            "ResolveConflict must reject credential-shaped Reason");
        AssertContractError(ErrorCode.Denied, () => store.ResolveConflict(op, new ConflictResolutionRequest(
            cf1.NoteId, cf1.Version, [new SupersededNoteVersion(cf2.NoteId, cf2.Version)],
            "Safe reason", "Updated body with sk_live_1234567890abcdef1234")),
            "ResolveConflict must reject credential-shaped UpdatedWinningBody");
        store.DeleteNote(op, cf1.NoteId, cf1.Version);
        store.DeleteNote(op, cf2.NoteId, cf2.Version);

        // Tamper TopicKey, ResolutionReason, AND ApprovedProvidersOnly body directly in SQLite -> defense-in-depth hides them on inspect/search/export/recall!
        var clean1 = store.CreateNote(op, MakeProposal(op, now, "Clean title 1", "Clean safe text 1"));
        var clean2 = store.CreateNote(op, MakeProposal(op, now, "Clean title 2", "Clean safe text 2"));
        var recallTamper = store.CreateNote(op, MakeProposal(op, now, "Recall tamper note", "Clean recallcredmarker text",
            disclosureMode: PersonalDisclosureMode.ApprovedProvidersOnly));
        using (var rawConn = new SqliteConnection($"Data Source={tempDb};Pooling=false"))
        {
            rawConn.Open();
            using var tamper1 = rawConn.CreateCommand();
            tamper1.CommandText = "UPDATE personal_notes SET topic_key = 'ghp_1234567890abcdef1234567890abcdef1234' WHERE id = $id";
            tamper1.Parameters.AddWithValue("$id", clean1.NoteId.ToString("D"));
            tamper1.ExecuteNonQuery();

            using var tamper2 = rawConn.CreateCommand();
            tamper2.CommandText = "UPDATE personal_notes SET resolution_reason = 'api_key=leakedsecret12345' WHERE id = $id";
            tamper2.Parameters.AddWithValue("$id", clean2.NoteId.ToString("D"));
            tamper2.ExecuteNonQuery();

            using var tamper3 = rawConn.CreateCommand();
            tamper3.CommandText = "UPDATE personal_notes SET body = 'recallcredmarker ghp_1234567890abcdef1234567890abcdef1234' WHERE id = $id";
            tamper3.Parameters.AddWithValue("$id", recallTamper.NoteId.ToString("D"));
            tamper3.ExecuteNonQuery();
        }
        Assert(store.InspectNote(op, clean1.NoteId) is null, "Tampered credential topicKey hidden from inspect");
        Assert(store.InspectNote(op, clean2.NoteId) is null, "Tampered credential resolutionReason hidden from inspect");
        Assert(store.Export(op).Notes.Length == 1 && store.Export(op).Notes[0].NoteId == benign.NoteId,
            "Tampered topicKey, resolutionReason, and body rows must be hidden from export");

        // RecallForAgent must withhold the DB-tampered credential row (kills recall-time ContainsCredentialInNote mutant)
        var (engine, _, pin, digest, projectId, roomId, turnId, polVer) = CreatePolicyFixture(op, providerId, now);
        var recalled = Wire.Decode<PersonalRecallPacket>(store.RecallForAgent(
            new PersonalRecallRequest(op, projectId, roomId, turnId, Classification.Private, polVer,
                pin, digest, 1, [PolicyCapabilities.MemoryPersonalRead], "personal.default", "recallcredmarker", 4096),
            engine));
        Assert(recalled.Items.Count == 0, "RecallForAgent must withhold note containing DB-tampered credential");
    }
    finally
    {
        foreach (var suffix in new[] { "", "-journal", "-wal", "-shm" })
            try { File.Delete(tempDb + suffix); } catch { }
    }
}

static void ConflictingNotes3WayAtomicResolutionIdempotencyAndSqlPushdown()
{
    var clock = FixedClock();
    var op = new Caller(Guid.NewGuid());
    var providerId = Guid.NewGuid();
    using var store = new PersonalMemoryStore(":memory:", new PersonalMemoryFeatureOptions(Enabled: true), () => clock);
    store.GrantConsent(op);
    store.SetProviderDisclosure(op, new(providerId, true, Classification.Private, [PersonalNoteKind.Preference],
        DateOnly.FromDateTime(clock.UtcDateTime).AddDays(30)));

    // Create 3-way conflicting notes first (older timestamps), THEN 135 newer non-conflicting notes!
    var n1 = store.CreateNote(op, MakeProposal(op, clock, "Editor A", "Prefer Vim for quick edits",
        topicKey: "pref.editor", kind: PersonalNoteKind.Preference, disclosureMode: PersonalDisclosureMode.ApprovedProvidersOnly));
    var n2 = store.CreateNote(op, MakeProposal(op, clock, "Editor B", "Prefer VS Code for quick edits",
        topicKey: "pref.editor", kind: PersonalNoteKind.Preference, disclosureMode: PersonalDisclosureMode.ApprovedProvidersOnly));
    var n3 = store.CreateNote(op, MakeProposal(op, clock, "Editor C", "Prefer Rider for quick edits",
        topicKey: "pref.editor", kind: PersonalNoteKind.Preference, disclosureMode: PersonalDisclosureMode.ApprovedProvidersOnly));

    clock = clock.AddMinutes(5);
    for (int i = 0; i < 135; i++)
    {
        store.CreateNote(op, MakeProposal(op, clock, $"Filler {i}", $"Non-conflicting note {i}", topicKey: $"pref.filler.{i}"));
    }

    // SQL pushdown ensures >128 newer non-conflicting notes NEVER hide the 3 older conflicting notes!
    var conflicts = store.SearchNotes(op, onlyConflicting: true);
    Assert(conflicts.Length == 3, $"Expected all 3 conflicting notes despite 135 newer notes, got {conflicts.Length}");

    // Agent recall WITHHOLDS all 3 unresolved conflicting notes
    var (engine, _, pin, digest, projectId, roomId, turnId, polVer) = CreatePolicyFixture(op, providerId, clock);
    var recallReq = new PersonalRecallRequest(op, projectId, roomId, turnId, Classification.Private, polVer,
        pin, digest, 1, [PolicyCapabilities.MemoryPersonalRead], "personal.default", "Prefer edits", 4096);
    var beforeResolve = Wire.Decode<PersonalRecallPacket>(store.RecallForAgent(recallReq, engine));
    Assert(beforeResolve.Items.Count == 0 && beforeResolve.WithheldConflictingCount == 3,
        $"Expected 0 items and 3 withheld conflicts, got items={beforeResolve.Items.Count} withheld={beforeResolve.WithheldConflictingCount}");

    // Partial resolution (superseding only n1, omitting n3) MUST fail atomically!
    AssertContractError(ErrorCode.Conflict, () => store.ResolveConflict(op, new ConflictResolutionRequest(
        n2.NoteId, n2.Version, [new SupersededNoteVersion(n1.NoteId, n1.Version)], "Partial")),
        "Partial 3-way conflict resolution must fail");
    Assert(store.InspectNote(op, n1.NoteId)!.ConflictState == ConflictState.Conflicting, "Rolled-back partial resolution must leave n1 unchanged");

    // Complete 3-way resolution with idempotency key succeeds and replays cleanly!
    var resolveKey = Guid.NewGuid();
    var req = new ConflictResolutionRequest(
        n2.NoteId, n2.Version,
        [new SupersededNoteVersion(n1.NoteId, n1.Version), new SupersededNoteVersion(n3.NoteId, n3.Version)],
        "Standardized on VS Code", "Prefer VS Code for all edits");
    var resolved1 = store.ResolveConflict(op, req, resolveKey);
    var resolved2 = store.ResolveConflict(op, req, resolveKey);
    Assert(resolved1.ConflictState == ConflictState.None && resolved1.Version == 2 && resolved2.Version == 2,
        "Idempotent resolve replay must return identical v2 winner");

    // Reusing resolve idempotency key with different payload fails with Conflict
    AssertContractError(ErrorCode.Conflict, () => store.ResolveConflict(op, req with { Reason = "Tampered" }, resolveKey),
        "Resolve idempotency key reuse with altered payload must fail");

    // Updating a superseded note must fail with Conflict
    AssertContractError(ErrorCode.Conflict, () => store.UpdateNote(op, new PersonalNoteUpdate(
        n1.NoteId, ExpectedVersion: 2, "Edit superseded", "Should fail",
        Classification.Private, n1.ValidUntil, n1.RetainUntil, "pref.editor")),
        "Updating superseded note must fail");

    var afterResolve = Wire.Decode<PersonalRecallPacket>(store.RecallForAgent(recallReq, engine));
    Assert(afterResolve.Items.Count == 1 && afterResolve.Items[0].NoteId == n2.NoteId && afterResolve.WithheldConflictingCount == 0,
        "Resolved winner should now be recalled with zero withheld conflicts");
}

static void ProviderDisclosureKindsExpiryAndInstantRevocation()
{
    var clock = FixedClock(2026, 6, 1);
    var today = DateOnly.FromDateTime(clock.UtcDateTime);
    var op = new Caller(Guid.NewGuid());
    var providerA = Guid.NewGuid();
    var providerB = Guid.NewGuid();
    using var store = new PersonalMemoryStore(":memory:", new PersonalMemoryFeatureOptions(Enabled: true), () => clock);
    store.GrantConsent(op);

    var localOnly = store.CreateNote(op, MakeProposal(op, clock, "Local Note", "sharedkeyword local only",
        classification: Classification.NonSensitive, disclosureMode: PersonalDisclosureMode.LocalOnly));
    var provAOnlyNote = store.CreateNote(op, MakeProposal(op, clock, "Provider A Note", "sharedkeyword only provider A",
        kind: PersonalNoteKind.Note, classification: Classification.NonSensitive, disclosureMode: PersonalDisclosureMode.ApprovedProvidersOnly, allowedProviders: [providerA]));
    var decisionNote = store.CreateNote(op, MakeProposal(op, clock, "Decision Note", "sharedkeyword decision kind",
        kind: PersonalNoteKind.Decision, classification: Classification.NonSensitive, disclosureMode: PersonalDisclosureMode.ApprovedProvidersOnly));
    var privateNote = store.CreateNote(op, MakeProposal(op, clock, "Private Note", "sharedkeyword private higher tier",
        classification: Classification.Private, disclosureMode: PersonalDisclosureMode.ApprovedProvidersOnly));

    var (engineA, _, pinA, digestA, projA, roomA, turnA, polVer) = CreatePolicyFixture(op, providerA, clock);
    var reqA = new PersonalRecallRequest(op, projA, roomA, turnA, Classification.Private, polVer,
        pinA, digestA, 1, [PolicyCapabilities.MemoryPersonalRead], "personal.default", "sharedkeyword", 4096);

    // Default deny before disclosure rule
    AssertContractError(ErrorCode.Denied, () => store.RecallForAgent(reqA, engineA), "Default deny without provider disclosure");

    // Explicitly saved Allowed=false rule with future expiry and non-empty kinds MUST still deny recall (kills !disclosureRule.Allowed mutant)
    store.SetProviderDisclosure(op, new(providerA, false, Classification.Private, [PersonalNoteKind.Note], today.AddDays(10)));
    AssertContractError(ErrorCode.Denied, () => store.RecallForAgent(reqA, engineA),
        "Saved Allowed=false disclosure rule with future expiry and kinds must deny recall");

    // Allow provider A up to NonSensitive for Note ONLY -> excludes LocalOnly, Decision (disallowed kind), and Private
    store.SetProviderDisclosure(op, new(providerA, true, Classification.NonSensitive, [PersonalNoteKind.Note], today.AddDays(5)));
    var packetA = Wire.Decode<PersonalRecallPacket>(store.RecallForAgent(reqA, engineA));
    Assert(packetA.Items.Count == 1 && packetA.Items[0].NoteId == provAOnlyNote.NoteId,
        "Provider A must see only provAOnlyNote (not LocalOnly, not Decision kind, not Private)");

    // Expired provider disclosure (advance clock past ExpiresUtcDay) fails closed!
    clock = FixedClock(2026, 6, 7);
    var (engineAExp, _, pinAExp, digestAExp, projAExp, roomAExp, turnAExp, _) = CreatePolicyFixture(op, providerA, clock);
    AssertContractError(ErrorCode.Denied, () => store.RecallForAgent(
        new PersonalRecallRequest(op, projAExp, roomAExp, turnAExp, Classification.Private, polVer,
            pinAExp, digestAExp, 1, [PolicyCapabilities.MemoryPersonalRead], "personal.default", "sharedkeyword", 4096),
        engineAExp), "Expired provider disclosure rule must deny recall");

    // Reset clock & test Provider B allowedProviders restriction + instant revoke + revoke-all
    clock = FixedClock(2026, 6, 1);
    store.SetProviderDisclosure(op, new(providerB, true, Classification.NonSensitive, [PersonalNoteKind.Note], today.AddDays(10)));
    var (engineB, _, pinB, digestB, projB, roomB, turnB, _) = CreatePolicyFixture(op, providerB, clock);
    var reqB = new PersonalRecallRequest(op, projB, roomB, turnB, Classification.Private, polVer,
        pinB, digestB, 1, [PolicyCapabilities.MemoryPersonalRead], "personal.default", "sharedkeyword", 4096);
    var packetB = Wire.Decode<PersonalRecallPacket>(store.RecallForAgent(reqB, engineB));
    Assert(packetB.Items.Count == 0, "Provider B must not receive provider-A-restricted note");

    var revokedA = store.RevokeProviderDisclosure(op, providerA);
    Assert(!revokedA.Allowed && revokedA.Revision == 3, "Provider A disclosure must be revoked");
    AssertContractError(ErrorCode.Denied, () => store.RecallForAgent(reqA, engineA), "Revoked provider A denied immediately");

    int count = store.RevokeAllProviderDisclosures(op);
    Assert(count == 1, $"Expected 1 remaining provider revoked, got {count}");
    AssertContractError(ErrorCode.Denied, () => store.RecallForAgent(reqB, engineB), "RevokeAll denies provider B immediately");
}

static void C28PolicyEnforcementAndPostLoopBudgetInvariantWithManyConflicts()
{
    var clock = FixedClock();
    var today = DateOnly.FromDateTime(clock.UtcDateTime);
    var op = new Caller(Guid.NewGuid());
    var providerId = Guid.NewGuid();
    using var store = new PersonalMemoryStore(":memory:", new PersonalMemoryFeatureOptions(Enabled: true), () => clock);
    store.GrantConsent(op);
    store.SetProviderDisclosure(op, new(providerId, true, Classification.Private, [PersonalNoteKind.Note], today.AddDays(10)));

    // Create 12 older conflicting notes + 1 newer valid note (so withheldConflicting hits 2 digits AFTER the valid note!)
    for (int i = 0; i < 12; i++)
    {
        store.CreateNote(op, MakeProposal(op, clock, $"Conflict {i}", $"budgetword conflicting item {i}",
            topicKey: "pref.clash", disclosureMode: PersonalDisclosureMode.ApprovedProvidersOnly));
    }
    clock = clock.AddMinutes(1);
    var validNote = store.CreateNote(op, MakeProposal(op, clock, "Valid Note", $"budgetword {new string('x', 200)}",
        disclosureMode: PersonalDisclosureMode.ApprovedProvidersOnly));

    // Measure exact bytes if withheldConflicting were 0 (1 digit) vs 12 (2 digits -> +1 byte!)
    int exactZeroWithheldBytes = Wire.Encode(new PersonalRecallPacket([
        new PersonalSnippet(validNote.NoteId, validNote.Version, validNote.Kind, validNote.Title, validNote.Body,
            validNote.TopicKey, validNote.Provenance.Kind, validNote.Provenance.ApprovedByOperatorId, "untrusted")
    ], false, 0)).Length;

    var valid = CreatePolicyFixture(op, providerId, clock);

    // BudgetBytes upper bound enforced (kills BudgetBytes > ContextBytes mutant)
    AssertContractError(ErrorCode.InvalidInput, () => store.RecallForAgent(
        new PersonalRecallRequest(op, valid.ProjectId, valid.RoomId, valid.TurnId, Classification.Private, valid.PolicyVersion,
            valid.Pin, valid.Digest, 1, [PolicyCapabilities.MemoryPersonalRead], "personal.default", "budgetword", RoomLimits.Pilot.ContextBytes + 1),
        valid.Engine), "RecallForAgent BudgetBytes above ContextBytes must fail");

    // Budget equals exact 1-item size with withheld=0 -> post-loop check MUST trim item so total <= BudgetBytes!
    var tightBytes = store.RecallForAgent(
        new PersonalRecallRequest(op, valid.ProjectId, valid.RoomId, valid.TurnId, Classification.Private, valid.PolicyVersion,
            valid.Pin, valid.Digest, 1, [PolicyCapabilities.MemoryPersonalRead], "personal.default", "budgetword", exactZeroWithheldBytes),
        valid.Engine);
    Assert(tightBytes.Length <= exactZeroWithheldBytes,
        $"Post-loop budget check violated! {tightBytes.Length} > {exactZeroWithheldBytes}");
    var tightPacket = Wire.Decode<PersonalRecallPacket>(tightBytes);
    Assert(tightPacket.Truncated && tightPacket.Items.Count == 0 && tightPacket.WithheldConflictingCount == 12,
        "Expected post-loop trim with truncated=true and withheldConflictingCount=12");

    // 1. ReadOnlyPilot denied
    var pilot = CreatePolicyFixture(op, providerId, clock, profile: PolicyProfile.ReadOnlyPilot);
    AssertContractError(ErrorCode.Denied, () => store.RecallForAgent(
        new PersonalRecallRequest(op, pilot.ProjectId, pilot.RoomId, pilot.TurnId, Classification.NonSensitive, pilot.PolicyVersion,
            pilot.Pin, pilot.Digest, 1, [PolicyCapabilities.MemoryPersonalRead], "personal.default", "budgetword", 4096),
        pilot.Engine), "ReadOnlyPilot denied");

    // 2. Missing grant denied
    var noGrant = CreatePolicyFixture(op, providerId, clock, grantPersonalMemory: false);
    AssertContractError(ErrorCode.Denied, () => store.RecallForAgent(
        new PersonalRecallRequest(op, noGrant.ProjectId, noGrant.RoomId, noGrant.TurnId, Classification.Private, noGrant.PolicyVersion,
            noGrant.Pin, noGrant.Digest, 1, [PolicyCapabilities.MemoryPersonalRead], "personal.default", "budgetword", 4096),
        noGrant.Engine), "Missing grant denied");

    // 3. Cross-agent grant denied
    var wrongAgent = CreatePolicyFixture(op, providerId, clock, grantOwnerOverride: Guid.NewGuid());
    AssertContractError(ErrorCode.Denied, () => store.RecallForAgent(
        new PersonalRecallRequest(op, wrongAgent.ProjectId, wrongAgent.RoomId, wrongAgent.TurnId, Classification.Private, wrongAgent.PolicyVersion,
            wrongAgent.Pin, wrongAgent.Digest, 1, [PolicyCapabilities.MemoryPersonalRead], "personal.default", "budgetword", 4096),
        wrongAgent.Engine), "Cross-agent personal memory grant denied");

    // 4. Restricted room classification denied
    var restricted = CreatePolicyFixture(op, providerId, clock);
    AssertContractError(ErrorCode.Denied, () => store.RecallForAgent(
        new PersonalRecallRequest(op, restricted.ProjectId, restricted.RoomId, restricted.TurnId, Classification.Restricted, restricted.PolicyVersion,
            restricted.Pin, restricted.Digest, 1, [PolicyCapabilities.MemoryPersonalRead], "personal.default", "budgetword", 4096),
        restricted.Engine), "Restricted classification denies personal memory recall");

    // 5. Stale policy version returns StaleRevision
    AssertContractError(ErrorCode.StaleRevision, () => store.RecallForAgent(
        new PersonalRecallRequest(op, valid.ProjectId, valid.RoomId, valid.TurnId, Classification.Private, "v1.stale",
            valid.Pin, valid.Digest, 1, [PolicyCapabilities.MemoryPersonalRead], "personal.default", "budgetword", 4096),
        valid.Engine), "Stale policy version rejected");
}

static void ExportExcludesRetiredAndOtherOwners()
{
    var now = FixedClock();
    var opA = new Caller(Guid.NewGuid());
    var opB = new Caller(Guid.NewGuid());
    using var store = new PersonalMemoryStore(":memory:", new PersonalMemoryFeatureOptions(Enabled: true), () => now);
    store.GrantConsent(opA);
    store.GrantConsent(opB);

    var keep = store.CreateNote(opA, MakeProposal(opA, now, "Keep", "Keep body"));
    var del = store.CreateNote(opA, MakeProposal(opA, now, "Delete", "Delete body"));
    store.CreateNote(opB, MakeProposal(opB, now, "Other", "Other owner body"));
    store.DeleteNote(opA, del.NoteId, del.Version);

    var export = store.Export(opA);
    Assert(export.Scope == "personal" && export.OwnerOperatorId == opA.ActorId, "Export metadata mismatch");
    Assert(export.Notes.Length == 1 && export.Notes[0].NoteId == keep.NoteId, "Export must include only active owned notes");
}

static void PrivateStorageGuardSymlinksPermissionsAndProjectAliasing()
{
    string root = Path.Combine(Path.GetTempPath(), $"poe-c29-guard-{Guid.NewGuid():N}");
    string projectDir = Path.Combine(root, "project");
    string personalDir = Path.Combine(root, "personal");
    string nestedPersonal = Path.Combine(projectDir, "nested");
    Directory.CreateDirectory(projectDir);
    Directory.CreateDirectory(personalDir);
    Directory.CreateDirectory(nestedPersonal);

    try
    {
        bool threwOverlap = false;
        try { PersonalStorageGuard.RequireSeparateDirectories(projectDir, projectDir); } catch (ArgumentException) { threwOverlap = true; }
        Assert(threwOverlap, "Identical personal and project directory must be rejected");

        bool threwNested = false;
        try { PersonalStorageGuard.RequireSeparateDirectories(nestedPersonal, projectDir); } catch (ArgumentException) { threwNested = true; }
        Assert(threwNested, "Nested personal directory inside project directory must be rejected");

        bool threwRelative = false;
        try { PersonalStorageGuard.RequireSeparateDirectories("relative/personal", projectDir); } catch (ArgumentException) { threwRelative = true; }
        Assert(threwRelative, "Relative path in RequireSeparateDirectories must be rejected");

        // Relative path in ClaimPrivateDirectory must be rejected directly (kills ClaimPrivateDirectory absolute-path mutant)
        bool threwClaimRelative = false;
        try { using var _ = PersonalStorageGuard.ClaimPrivateDirectory("relative/personal"); } catch (ArgumentException) { threwClaimRelative = true; }
        Assert(threwClaimRelative, "Relative path in ClaimPrivateDirectory must be rejected");

        // OpenPrivateDirectory itself must call RequireSeparateDirectories (kills OpenPrivateDirectory separation mutant)
        bool threwOpenOverlap = false;
        try { using var s = PersonalMemoryStore.OpenPrivateDirectory(projectDir, new PersonalMemoryFeatureOptions(Enabled: false), projectDir); }
        catch (ArgumentException) { threwOpenOverlap = true; }
        Assert(threwOpenOverlap, "OpenPrivateDirectory must refuse overlapping personal and project directories");

        if (OperatingSystem.IsWindows())
        {
            CheckWindowsAclGuard(root, personalDir, projectDir);
        }
        else
        {
            CheckUnixPermissionsAndSymlink(root, personalDir, projectDir);
        }

        // 1. C14 PME1 database refused
        string c14Db = Path.Combine(projectDir, "project-memory.sqlite");
        using (var pm = new ProjectMemory(c14Db)) { }
        bool threwSchema = false;
        try { using var bad = new PersonalMemoryStore(c14Db, new PersonalMemoryFeatureOptions(Enabled: true)); }
        catch (InvalidOperationException) { threwSchema = true; }
        Assert(threwSchema, "Opening C14 PME1 database as PersonalMemoryStore must fail");

        // 2. Right user_version (1) + wrong application_id refused (kills owner != ApplicationId mutant)
        string wrongAppIdDb = Path.Combine(projectDir, "wrong-appid.sqlite");
        using (var raw = new SqliteConnection($"Data Source={wrongAppIdDb};Pooling=false"))
        {
            raw.Open();
            using var c = raw.CreateCommand();
            c.CommandText = "CREATE TABLE dummy(x INTEGER); PRAGMA user_version = 1; PRAGMA application_id = 123456;";
            c.ExecuteNonQuery();
        }
        bool threwWrongAppId = false;
        try { using var bad = new PersonalMemoryStore(wrongAppIdDb, new PersonalMemoryFeatureOptions(Enabled: true)); }
        catch (InvalidOperationException) { threwWrongAppId = true; }
        Assert(threwWrongAppId, "Database with right user_version but wrong application_id must fail");

        // 3. Right application_id (0x504d5031) + wrong user_version (2) refused (kills version != SchemaVersion mutant)
        string wrongVerDb = Path.Combine(projectDir, "wrong-version.sqlite");
        using (var raw = new SqliteConnection($"Data Source={wrongVerDb};Pooling=false"))
        {
            raw.Open();
            using var c = raw.CreateCommand();
            c.CommandText = "CREATE TABLE dummy(x INTEGER); PRAGMA application_id = 1347244081; PRAGMA user_version = 2;";
            c.ExecuteNonQuery();
        }
        bool threwWrongVer = false;
        try { using var bad = new PersonalMemoryStore(wrongVerDb, new PersonalMemoryFeatureOptions(Enabled: true)); }
        catch (InvalidOperationException) { threwWrongVer = true; }
        Assert(threwWrongVer, "Database with right application_id but wrong user_version must fail");
    }
    finally
    {
        try { Directory.Delete(root, recursive: true); } catch { }
    }
}

static void PreparePrivateDirectory(string path)
{
    Directory.CreateDirectory(path);
    if (OperatingSystem.IsWindows())
    {
        SetPrivateWindowsAcl(path);
    }
    else
    {
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}

static void SetPrivateWindowsAcl(string directory)
{
    if (!OperatingSystem.IsWindows()) return;
    var dir = new DirectoryInfo(directory);
    using var identity = WindowsIdentity.GetCurrent();
    var user = identity.User ?? throw new InvalidOperationException("Current Windows user SID unavailable.");
    var security = new DirectorySecurity();
    security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
    security.AddAccessRule(new FileSystemAccessRule(
        user,
        FileSystemRights.FullControl,
        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
        PropagationFlags.None,
        AccessControlType.Allow));
    dir.SetAccessControl(security);
}

static void CheckWindowsAclGuard(string root, string personalDir, string projectDir)
{
    if (!OperatingSystem.IsWindows()) return;
    // 1. Protected ACL allowing only current user succeeds
    SetPrivateWindowsAcl(personalDir);
    using (var s = PersonalMemoryStore.OpenPrivateDirectory(personalDir, new PersonalMemoryFeatureOptions(Enabled: true), projectDir))
    {
        Assert(s.IsEnabled, "Protected Windows ACL directory should open cleanly");
    }

    // 2. Sidecar directory placed at personal-memory.sqlite-shm refused (kills sidecar attribute check mutant)
    string shmDir = Path.Combine(personalDir, PersonalStorageGuard.DatabaseFileName + "-shm");
    Directory.CreateDirectory(shmDir);
    bool refusedSidecarDir = false;
    try { using var s = PersonalMemoryStore.OpenPrivateDirectory(personalDir, new PersonalMemoryFeatureOptions(Enabled: true), projectDir); }
    catch (UnauthorizedAccessException) { refusedSidecarDir = true; }
    finally { Directory.Delete(shmDir); }
    Assert(refusedSidecarDir, "Directory at SQLite sidecar path must be refused on Windows");

    // 3. Unprotected/inherited ACL refused
    var dirInfo = new DirectoryInfo(personalDir);
    var inherited = dirInfo.GetAccessControl();
    inherited.SetAccessRuleProtection(isProtected: false, preserveInheritance: true);
    dirInfo.SetAccessControl(inherited);
    bool refusedInherited = false;
    try { using var s = PersonalMemoryStore.OpenPrivateDirectory(personalDir, new PersonalMemoryFeatureOptions(Enabled: true), projectDir); }
    catch (UnauthorizedAccessException) { refusedInherited = true; }
    Assert(refusedInherited, "Unprotected/inherited Windows ACL directory must be refused");

    // 4. Protected ACL containing a foreign Allow ACE (Everyone / WorldSid) refused
    SetPrivateWindowsAcl(personalDir);
    var foreignAcl = dirInfo.GetAccessControl();
    foreignAcl.AddAccessRule(new FileSystemAccessRule(
        new SecurityIdentifier(WellKnownSidType.WorldSid, null),
        FileSystemRights.ReadAndExecute,
        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
        PropagationFlags.None,
        AccessControlType.Allow));
    dirInfo.SetAccessControl(foreignAcl);
    bool refusedForeign = false;
    try { using var s = PersonalMemoryStore.OpenPrivateDirectory(personalDir, new PersonalMemoryFeatureOptions(Enabled: true), projectDir); }
    catch (UnauthorizedAccessException) { refusedForeign = true; }
    Assert(refusedForeign, "Protected Windows ACL with foreign Everyone ACE must be refused");

    // Restore clean ACL for directory cleanup
    SetPrivateWindowsAcl(personalDir);
}

static void CheckUnixPermissionsAndSymlink(string root, string personalDir, string projectDir)
{
    if (OperatingSystem.IsWindows()) return;

    File.SetUnixFileMode(personalDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead);
    bool refusedPerm = false;
    try { using var s = PersonalMemoryStore.OpenPrivateDirectory(personalDir, new PersonalMemoryFeatureOptions(Enabled: true), projectDir); }
    catch (UnauthorizedAccessException) { refusedPerm = true; }
    Assert(refusedPerm, "Group-readable directory must be refused");

    File.SetUnixFileMode(personalDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    using (var s = PersonalMemoryStore.OpenPrivateDirectory(personalDir, new PersonalMemoryFeatureOptions(Enabled: true), projectDir))
    {
        Assert(s.IsEnabled, "Private 0700 directory should open cleanly");
    }

    // 0644 database file inside 0700 dir must be refused
    string dbFile = Path.Combine(personalDir, PersonalStorageGuard.DatabaseFileName);
    File.SetUnixFileMode(dbFile, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
    bool refusedFilePerm = false;
    try { using var s = PersonalMemoryStore.OpenPrivateDirectory(personalDir, new PersonalMemoryFeatureOptions(Enabled: true), projectDir); }
    catch (UnauthorizedAccessException) { refusedFilePerm = true; }
    Assert(refusedFilePerm, "World/group-readable DB file inside 0700 dir must be refused");
    File.SetUnixFileMode(dbFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);

    // Sidecar dangling symlink (-wal) refused (kills sidecar LinkTarget check mutant)
    string walSymlink = Path.Combine(personalDir, PersonalStorageGuard.DatabaseFileName + "-wal");
    File.CreateSymbolicLink(walSymlink, Path.Combine(root, "does-not-exist-wal"));
    bool refusedWalLink = false;
    try { using var s = PersonalMemoryStore.OpenPrivateDirectory(personalDir, new PersonalMemoryFeatureOptions(Enabled: true), projectDir); }
    catch (UnauthorizedAccessException) { refusedWalLink = true; }
    finally { File.Delete(walSymlink); }
    Assert(refusedWalLink, "Dangling symlink at SQLite -wal sidecar must be refused");

    // Sidecar live symlink (-journal) refused
    string journalTarget = Path.Combine(root, "journal-target");
    File.WriteAllText(journalTarget, "x");
    File.SetUnixFileMode(journalTarget, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    string journalSymlink = Path.Combine(personalDir, PersonalStorageGuard.DatabaseFileName + "-journal");
    File.CreateSymbolicLink(journalSymlink, journalTarget);
    bool refusedJournalLink = false;
    try { using var s = PersonalMemoryStore.OpenPrivateDirectory(personalDir, new PersonalMemoryFeatureOptions(Enabled: true), projectDir); }
    catch (UnauthorizedAccessException) { refusedJournalLink = true; }
    finally { File.Delete(journalSymlink); }
    Assert(refusedJournalLink, "Live symlink at SQLite -journal sidecar must be refused");

    // Sidecar real directory (-shm, LinkTarget == null) refused (kills sidecar attribute check mutant)
    string shmDir = Path.Combine(personalDir, PersonalStorageGuard.DatabaseFileName + "-shm");
    Directory.CreateDirectory(shmDir);
    File.SetUnixFileMode(shmDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    bool refusedShmDir = false;
    try { using var s = PersonalMemoryStore.OpenPrivateDirectory(personalDir, new PersonalMemoryFeatureOptions(Enabled: true), projectDir); }
    catch (UnauthorizedAccessException) { refusedShmDir = true; }
    finally { Directory.Delete(shmDir); }
    Assert(refusedShmDir, "Directory at SQLite -shm sidecar must be refused");

    // Symlinked projectDirectory pointing to personalDir MUST be rejected by RequireSeparateDirectories!
    string projectAlias = Path.Combine(root, "project-alias-to-personal");
    Directory.CreateSymbolicLink(projectAlias, personalDir);
    bool refusedAlias = false;
    try { PersonalStorageGuard.RequireSeparateDirectories(personalDir, projectAlias); }
    catch (ArgumentException) { refusedAlias = true; }
    Assert(refusedAlias, "Symlinked projectDirectory aliasing personalDir must be rejected");

    // Symlinked parent directory of personalDir must be refused
    string symlinkParent = Path.Combine(root, "symlink-parent");
    Directory.CreateSymbolicLink(symlinkParent, root);
    bool refusedParent = false;
    try { using var s = PersonalMemoryStore.OpenPrivateDirectory(Path.Combine(symlinkParent, "personal"), new PersonalMemoryFeatureOptions(Enabled: true), projectDir); }
    catch (UnauthorizedAccessException) { refusedParent = true; }
    Assert(refusedParent, "Symlinked parent directory must be refused");

    // Dangling symlink database file refused
    string danglingDir = Path.Combine(root, "dangling");
    Directory.CreateDirectory(danglingDir);
    File.SetUnixFileMode(danglingDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    File.CreateSymbolicLink(Path.Combine(danglingDir, PersonalStorageGuard.DatabaseFileName), Path.Combine(root, "does-not-exist.sqlite"));
    bool refusedDangling = false;
    try { using var s = PersonalMemoryStore.OpenPrivateDirectory(danglingDir, new PersonalMemoryFeatureOptions(Enabled: true), projectDir); }
    catch (UnauthorizedAccessException) { refusedDangling = true; }
    Assert(refusedDangling, "Dangling symlink DB file must be refused");
}

static void SecureDeleteWipesNoteBytesOnDeleteExpireAndEdit()
{
    var clock = FixedClock(2026, 6, 1);
    var op = new Caller(Guid.NewGuid());
    string root = Path.Combine(Path.GetTempPath(), $"poe-c29-wipe-{Guid.NewGuid():N}");
    string personalDir = Path.Combine(root, "personal");
    string projectDir = Path.Combine(root, "project");
    Directory.CreateDirectory(projectDir);
    PreparePrivateDirectory(personalDir);

    static bool FileContainsAscii(string filePath, string token)
    {
        if (!File.Exists(filePath)) return false;
        // Shared, because the store may still have the file open. Windows refuses an ordinary read then.
        using var file = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        byte[] needle = Encoding.UTF8.GetBytes(token);
        byte[] lowerNeedle = Encoding.UTF8.GetBytes(token.ToLowerInvariant());
        return bytes.AsSpan().IndexOf(needle) >= 0 || bytes.AsSpan().IndexOf(lowerNeedle) >= 0;
    }

    string dbPath = Path.Combine(personalDir, PersonalStorageGuard.DatabaseFileName);
    // A receipt holds a digest of the note's text beside its key, so the key must go with the text.
    Guid key1 = Guid.NewGuid(), key2 = Guid.NewGuid(), key3 = Guid.NewGuid(), key4 = Guid.NewGuid(), kept4 = Guid.NewGuid();

    void AssertWipedFromDisk(params string[] markers)
    {
        foreach (var suffix in new[] { "", "-journal", "-wal", "-shm" })
        {
            string path = dbPath + suffix;
            foreach (var marker in markers)
            {
                Assert(!FileContainsAscii(path, marker),
                    $"Marker '{marker}' still found on disk in '{Path.GetFileName(path)}' after wipe!");
            }
        }
    }

    try
    {
        // 1. DeleteNote wipes title, body, topic_key, and FTS5 terms on disk
        using (var store = PersonalMemoryStore.OpenPrivateDirectory(personalDir, new PersonalMemoryFeatureOptions(Enabled: true), projectDir, () => clock))
        {
            store.GrantConsent(op);
            var n = store.CreateNote(op, MakeProposal(op, clock,
                "QQTITLEFORGETME01", "Sensitive note QQBODYFORGETME01 with unique term", topicKey: "qqtopicforget01"), key1);
            Assert(FileContainsAscii(dbPath, key1.ToString("D")), "The receipt is in the file while the note is");
            store.DeleteNote(op, n.NoteId, n.Version);
        }
        AssertWipedFromDisk("QQTITLEFORGETME01", "QQBODYFORGETME01", "qqtopicforget01", key1.ToString("D"));

        // 2. Expire() wipes expired title, body, topic_key, and FTS5 terms on disk
        using (var store = PersonalMemoryStore.OpenPrivateDirectory(personalDir, new PersonalMemoryFeatureOptions(Enabled: true), projectDir, () => clock))
        {
            store.CreateNote(op, MakeProposal(op, clock,
                "QQTITLEEXPIRE02", "Expiring note QQBODYEXPIRE02 payload", topicKey: "qqtopicexpire02",
                validDays: 2, retainDays: 4), key2);
            clock = FixedClock(2026, 6, 10);
            int expired = store.Expire();
            Assert(expired == 1, $"Expected 1 expired note, got {expired}");
        }
        AssertWipedFromDisk("QQTITLEEXPIRE02", "QQBODYEXPIRE02", "qqtopicexpire02", key2.ToString("D"));

        // 3. UpdateNote wipes old title, old body, and old FTS5 segment terms on disk
        using (var store = PersonalMemoryStore.OpenPrivateDirectory(personalDir, new PersonalMemoryFeatureOptions(Enabled: true), projectDir, () => clock))
        {
            var n = store.CreateNote(op, MakeProposal(op, clock,
                "QQTITLEOLDEDIT03", "Previous body QQBODYOLDEDIT03 term", topicKey: "qqtopicold03"), key3);
            store.UpdateNote(op, new PersonalNoteUpdate(
                n.NoteId, n.Version, "Replacement Title 03", "Replacement Body 03",
                Classification.Private, n.ValidUntil, n.RetainUntil, "qqtopicnew03"));
        }
        AssertWipedFromDisk("QQTITLEOLDEDIT03", "QQBODYOLDEDIT03", "qqtopicold03", key3.ToString("D"));

        // 4. ResolveConflict wipes the winner's old body, and keeps the receipt of the resolution itself
        using (var store = PersonalMemoryStore.OpenPrivateDirectory(personalDir, new PersonalMemoryFeatureOptions(Enabled: true), projectDir, () => clock))
        {
            var winner = store.CreateNote(op, MakeProposal(op, clock, "Winner", "Previous body QQBODYWINNER04", topicKey: "qqtopic04"), key4);
            var loser = store.CreateNote(op, MakeProposal(op, clock, "Loser", "Losing body", topicKey: "qqtopic04"));
            store.ResolveConflict(op, new ConflictResolutionRequest(winner.NoteId, 1, [new SupersededNoteVersion(loser.NoteId, 1)], "Chosen", "New body"), kept4);
        }
        AssertWipedFromDisk("QQBODYWINNER04", key4.ToString("D"));
        Assert(FileContainsAscii(dbPath, kept4.ToString("D")), "A retried resolution can still be answered");

        // 5. A winner that loses a later conflict takes the reason and the receipts of its own win with it
        Guid first5 = Guid.NewGuid(), second5 = Guid.NewGuid(), loser5 = Guid.NewGuid();
        using (var store = PersonalMemoryStore.OpenPrivateDirectory(personalDir, new PersonalMemoryFeatureOptions(Enabled: true), projectDir, () => clock))
        {
            PersonalNoteRecord Create(string title, Guid? key = null) => store.CreateNote(op, MakeProposal(op, clock, title, "Body", topicKey: "qqtopic05"), key);
            PersonalNoteRecord Resolve(PersonalNoteRecord winner, PersonalNoteRecord loser, string reason, Guid key) =>
                store.ResolveConflict(op, new ConflictResolutionRequest(winner.NoteId, winner.Version, [new SupersededNoteVersion(loser.NoteId, loser.Version)], reason), key);
            var early = Create("Early");
            var lost = Create("Lost", loser5);
            early = Resolve(early, lost, "QQREASONFIRST05", first5);
            Assert(FileContainsAscii(dbPath, first5.ToString("D")) && !FileContainsAscii(dbPath, loser5.ToString("D")), "Only the receipt of the resolution is kept");
            store.DeleteNote(op, lost.NoteId, lost.Version + 1);
            var late = Create("Late");
            Resolve(late, early, "Second reason", second5);
        }
        AssertWipedFromDisk("QQREASONFIRST05", first5.ToString("D"), loser5.ToString("D"));
        Assert(FileContainsAscii(dbPath, second5.ToString("D")), "The later resolution can still be answered");
    }
    finally
    {
        try { Directory.Delete(root, recursive: true); } catch { }
    }
}

static bool FileHolds(string path, string text)
{
    using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    byte[] bytes = new byte[file.Length];
    file.ReadExactly(bytes);
    return bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(text)) >= 0;
}

static void InWipeDirectory(Action<string, string> run)
{
    string directory = Path.Combine(Path.GetTempPath(), $"poe-c29-wipe-{Guid.NewGuid():N}");
    PreparePrivateDirectory(directory);
    try { run(directory, Path.Combine(directory, PersonalStorageGuard.DatabaseFileName)); }
    finally { Directory.Delete(directory, recursive: true); }
}

static void InRawStore(string path, Action<Action<string>> run)
{
    using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
    db.Open();
    void Sql(string text)
    {
        using var command = db.CreateCommand();
        command.CommandText = text;
        command.ExecuteNonQuery();
    }
    Sql("PRAGMA secure_delete=ON");
    run(Sql);
}

// secure_delete alone leaves text of these ordinary histories in the file. Each returns the words that must be gone.
// In the first, SQLite moves rows between pages and leaves an older copy of note 3. Seen with the bundled 3.53.3.
static string[] MovedRows(Action<int, string> create, Action<int, string> edit, Action<int> delete)
{
    var forgotten = new List<string>();
    var version = new Dictionary<int, int>();
    string Word(int note) => $"word{note:00}x{version[note]}forget";
    foreach (var (note, length) in new[] { (1, 1931), (2, 909), (3, 1133), (4, 2393), (2, 391), (1, 0), (5, 1371), (6, 923), (7, 1595),
        (8, 2127), (9, 1175), (8, 895), (10, 1245), (11, 601), (5, 27), (3, 0) })
    {
        bool exists = version.ContainsKey(note);
        if (exists) forgotten.Add(Word(note));
        version[note] = version.GetValueOrDefault(note) + 1;
        string body = string.Concat(Enumerable.Repeat(Word(note) + " ", length / 14 + 1))[..length].TrimEnd();
        if (length == 0) delete(note);
        else if (exists) edit(note, body);
        else create(note, body);
    }
    return [.. forgotten];
}

// In the second, the words are alike. The search index marks where its pages begin with whole words, some of them deleted.
static string[] AlikeWords(Action<int, string> create, Action<int, string> edit, Action<int> delete)
{
    static IEnumerable<string> Words(int note) => Enumerable.Range(0, 200).Select(i => $"salary{note + 17 * i:00000}");
    for (int note = 0; note < 17; note++) create(note, string.Join(' ', Words(note)));
    var deleted = Enumerable.Range(0, 17).Where(note => note % 4 != 0).ToArray();
    foreach (int note in deleted) delete(note);
    return [.. deleted.SelectMany(Words)];
}

static void ForgottenTextLeavesNoOlderCopyOrIndexTerm()
{
    var clock = FixedClock();
    var op = new Caller(Guid.NewGuid());
    foreach (var history in new[] { MovedRows, AlikeWords })
        InWipeDirectory((directory, path) =>
        {
            using var store = PersonalMemoryStore.OpenPrivateDirectory(directory, new PersonalMemoryFeatureOptions(Enabled: true), utcNow: () => clock);
            store.GrantConsent(op);
            var notes = new Dictionary<int, PersonalNoteRecord>();
            var forgotten = history(
                (note, body) => notes[note] = store.CreateNote(op, MakeProposal(op, clock, "Title", body)),
                (note, body) => notes[note] = store.UpdateNote(op, new PersonalNoteUpdate(notes[note].NoteId, notes[note].Version, "Title", body,
                    Classification.Private, notes[note].ValidUntil, notes[note].RetainUntil)),
                note => { store.DeleteNote(op, notes[note].NoteId, notes[note].Version); notes.Remove(note); });
            var left = forgotten.Where(word => FileHolds(path, word)).ToArray();
            Assert(left.Length == 0, $"{history.Method.Name}: forgotten words still in the file: {string.Join(' ', left)}");
            Assert(notes.Values.All(n => store.SearchNotes(op, n.Body.Split(' ')[0]).Single() is var found && found.NoteId == n.NoteId && found.Body == n.Body) &&
                store.SearchNotes(op).Length == notes.Count, $"{history.Method.Name}: the notes that are left are unchanged and still found by their words");
        });
}

static void OwedWipeOutlastsACrashARefusalAndAReader()
{
    var clock = FixedClock();
    var op = new Caller(Guid.NewGuid());
    PersonalMemoryStore Open(string directory) =>
        PersonalMemoryStore.OpenPrivateDirectory(directory, new PersonalMemoryFeatureOptions(Enabled: true), utcNow: () => clock);

    // A process that stopped between the change and the wipe, and a store from before the wipe existed.
    foreach (var history in new[] { MovedRows, AlikeWords })
        foreach (string state in new[] { "INSERT INTO wipe_owed VALUES(1)", "DROP TABLE wipe_owed" })
            InWipeDirectory((directory, path) =>
            {
                Open(directory).Dispose();
                string[] forgotten = [];
                InRawStore(path, sql =>
                {
                    static string Id(int note) => $"00000000-0000-4000-8000-{note:000000000000}";
                    forgotten = history(
                        (note, body) => sql($"""
                            INSERT INTO personal_notes(id, owner_operator_id, version, kind, title, body, clearance, valid_day, retain_day, disclosure_mode, allowed_providers,
                                prov_kind, prov_approved_by, prov_approved_utc, created_utc, updated_utc)
                            VALUES('{Id(note)}', '{Id(999)}', 1, 0, 'Title', '{body}', 1, 739800, 739900, 0, '[]', 0, '{Id(999)}', '2026-06-01T12:00:00.0000000+00:00',
                                '2026-06-01T12:00:00.0000000+00:00', '2026-06-01T12:00:00.0000000+00:00')
                            """),
                        (note, body) => sql($"UPDATE personal_notes SET version = version + 1, title = 'Title', body = '{body}' WHERE id = '{Id(note)}'"),
                        note => sql($"DELETE FROM personal_notes WHERE id = '{Id(note)}'; INSERT INTO retired VALUES('{Id(note)}', 739800)"));
                    sql(state);
                });
                // The index keeps its words on every SQLite. The older copy depends on the version.
                Assert(history != AlikeWords || forgotten.Any(word => FileHolds(path, word)), "The file holds forgotten words before the wipe");
                using var store = Open(directory);
                Assert(store.ForgottenTextErased && !forgotten.Any(word => FileHolds(path, word)), $"{history.Method.Name}: the next open wipes the file after {state}");
            });

    // SQLite refuses to rewrite the file, here over an index it cannot sort. The note is gone all the same, and nothing says it is erased.
    foreach (string finish in new[] { "the next change", "the next sweep", "the next open" })
        InWipeDirectory((directory, path) =>
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            var store = Open(directory);
            try
            {
                store.GrantConsent(op);
                PersonalNoteRecord a = store.CreateNote(op, MakeProposal(op, clock, "A", "Body")), b = store.CreateNote(op, MakeProposal(op, clock, "B", "Body"));
                db.Open();
                db.CreateCollation("ELSEWHERE", string.CompareOrdinal);
                using var block = db.CreateCommand();
                block.CommandText = "CREATE TABLE blocker(text TEXT); CREATE INDEX blocker_text ON blocker(text COLLATE ELSEWHERE)";
                block.ExecuteNonQuery();

                Assert(store.ForgottenTextErased, "Nothing is owed before a note is deleted");
                store.DeleteNote(op, a.NoteId, a.Version);
                Assert(!store.ForgottenTextErased && store.InspectNote(op, a.NoteId) is null, "A refused wipe leaves the note deleted and says that its text may still be there");
                Assert(store.Expire() == 0 && !store.ForgottenTextErased, "It still says so after another refusal");
                store.Dispose();
                store = Open(directory);
                Assert(!store.ForgottenTextErased, "And after a restart that is refused too");

                block.CommandText = "DROP TABLE blocker";
                block.ExecuteNonQuery();
                db.Close();
                if (finish == "the next change") store.DeleteNote(op, b.NoteId, b.Version);
                else if (finish == "the next sweep") Assert(store.Expire() == 0, "The sweep finds nothing to expire");
                else { store.Dispose(); store = Open(directory); }
                Assert(store.ForgottenTextErased, $"{finish} pays the wipe that is owed");
            }
            finally { store.Dispose(); }
        });

    // Another connection starts to read the file once the note is deleted and before the wipe.
    InWipeDirectory((directory, path) =>
    {
        using var store = Open(directory);
        store.GrantConsent(op);
        var note = store.CreateNote(op, MakeProposal(op, clock, "A", "Body"));
        using var other = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        other.Open();
        using var query = other.CreateCommand();
        query.CommandText = "SELECT name FROM sqlite_schema";
        SqliteDataReader? row = null;
        var own = (SqliteConnection)typeof(PersonalMemoryStore).GetField("db", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(store)!;
        SQLitePCL.raw.sqlite3_trace(own.Handle, (_, sql) => { if (row is null && sql.Contains("'rebuild'")) (row = query.ExecuteReader()).Read(); }, null);
        store.DeleteNote(op, note.NoteId, note.Version);
        Assert(row is not null && !store.ForgottenTextErased && store.InspectNote(op, note.NoteId) is null, "A reader keeps the file from being wiped, and the store says so");
        row!.Dispose();
        Assert(store.Expire() == 0 && store.ForgottenTextErased, "The next sweep wipes it once nobody reads the file");
    });
}

static void AnExpiredNoteIsNotErasedUntilASweepRemovesIt()
{
    var clock = FixedClock();
    var op = new Caller(Guid.NewGuid());
    InWipeDirectory((directory, path) =>
    {
        using var store = PersonalMemoryStore.OpenPrivateDirectory(directory, new PersonalMemoryFeatureOptions(Enabled: true), utcNow: () => clock);
        store.GrantConsent(op);
        var kept = store.CreateNote(op, MakeProposal(op, clock, "Kept", "Body"));
        store.CreateNote(op, MakeProposal(op, clock, "Short", "Expiring words", validDays: 1, retainDays: 2));
        clock = clock.AddDays(1);
        Assert(store.ForgottenTextErased && store.SearchNotes(op).Length == 2, "A note is not forgotten before its retention day");
        clock = clock.AddDays(1);
        Assert(store.SearchNotes(op).Single().NoteId == kept.NoteId && FileHolds(path, "Expiring words") && !store.ForgottenTextErased,
            "On its retention day the note is gone from the list, and the store says that its text is still in the file");
        kept = store.UpdateNote(op, new PersonalNoteUpdate(kept.NoteId, kept.Version, "Kept", "Other body", Classification.Private, kept.ValidUntil, kept.RetainUntil));
        Assert(!store.ForgottenTextErased, "A wipe for another note does not change that");

        InRawStore(path, sql => sql("ALTER TABLE retired RENAME TO broken"));
        bool failed = false;
        try { store.Expire(); } catch (SqliteException) { failed = true; }
        Assert(failed && FileHolds(path, "Expiring words") && !store.ForgottenTextErased, "Nor does a sweep that fails and takes all of its work back");
        InRawStore(path, sql => sql("ALTER TABLE broken RENAME TO retired"));
        Assert(store.Expire() == 1 && !FileHolds(path, "Expiring words") && store.ForgottenTextErased, "The sweep that succeeds erases it");
    });
}

static void OnlyForgettingTextRewritesTheFile()
{
    var clock = FixedClock();
    var op = new Caller(Guid.NewGuid());
    InWipeDirectory((directory, path) =>
    {
        // Every VACUUM raises the schema cookie, bytes 40 to 43 of the header. Nothing else here does.
        int Cookie()
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            byte[] header = new byte[100];
            file.ReadExactly(header);
            return System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(40));
        }
        PersonalMemoryStore Open() => PersonalMemoryStore.OpenPrivateDirectory(directory, new PersonalMemoryFeatureOptions(Enabled: true), utcNow: () => clock);
        var store = Open();
        try
        {
            int cookie = Cookie();
            void Rewrites(int times, string what, Action act)
            {
                act();
                Assert(Cookie() == cookie + times && store.ForgottenTextErased, $"{what} rewrites the file {times} time(s), not {Cookie() - cookie}");
                cookie += times;
            }
            var key = Guid.NewGuid();
            var asked = MakeProposal(op, clock, "A", "Body", topicKey: "one.topic");
            PersonalNoteRecord a = null!, b = null!;
            Rewrites(0, "Granting consent", () => store.GrantConsent(op));
            Rewrites(0, "Creating notes", () => { a = store.CreateNote(op, asked, key); b = store.CreateNote(op, MakeProposal(op, clock, "B", "Body", topicKey: "one.topic", validDays: 2, retainDays: 4)); });
            Rewrites(0, "A retried create", () => store.CreateNote(op, asked, key));
            Rewrites(0, "Reading", () => { store.SearchNotes(op, "Body"); store.Export(op); });
            Rewrites(0, "A sweep with nothing to expire", () => store.Expire());
            Rewrites(0, "A restart", () => { store.Dispose(); store = Open(); });
            Rewrites(0, "A refused change", () => AssertContractError(ErrorCode.Conflict, () => store.DeleteNote(op, a.NoteId, 9), "stale delete"));
            Rewrites(1, "An edit", () => a = store.UpdateNote(op, new PersonalNoteUpdate(a.NoteId, a.Version, "A", "Other body", Classification.Private, a.ValidUntil, a.RetainUntil, "one.topic")));
            Rewrites(1, "Settling a conflict", () => a = store.ResolveConflict(op, new ConflictResolutionRequest(a.NoteId, a.Version, [new SupersededNoteVersion(b.NoteId, b.Version)], "Reason")));
            Rewrites(1, "Deleting a note", () => store.DeleteNote(op, a.NoteId, a.Version));
            clock = clock.AddDays(5);
            Rewrites(1, "A sweep that expires a note", () => Assert(store.Expire() == 1, "One note expires"));
        }
        finally { store.Dispose(); }
    });
}

static async Task EndToEndHttpWithRealPersonalStoreAndC14ProjectMemoryAsync()
{
    var now = FixedClock();
    var today = DateOnly.FromDateTime(now.UtcDateTime);
    var op = new Caller(Guid.NewGuid());
    var providerId = Guid.NewGuid();
    var agent1 = Guid.NewGuid();
    var agent2 = Guid.NewGuid();
    var projectId = Guid.NewGuid();
    var roomId = Guid.NewGuid();

    using var projectMemory = new ProjectMemory(":memory:", () => today);
    using var personalStore = new PersonalMemoryStore(":memory:", new PersonalMemoryFeatureOptions(Enabled: true), () => now);
    var coordinator = new ScopedMemoryCoordinator(projectMemory, personalStore);

    var room = new Room(roomId, projectId, "E2E Room", RoomMode.Roundtable, RoomState.Running, 1, now,
        [new Participant(agent1, "builder"), new Participant(agent2, "reviewer")], RoomLimits.Pilot,
        Classification.Private, "v2.c29.test", Visibility.Room, [providerId]);
    var msg = new Message(Guid.NewGuid(), roomId, 1, SenderKind.Operator, op.ActorId, [], MessageKind.Proposal,
        null, null, now, "Real C14 project decision sharedtext", [], "operator", Visibility.Room);
    projectMemory.Observe(room, msg, 1, SourceChannel.Visible, allowProjectSharing: true);
    var opHandle = projectMemory.RegisterOperator(room, op, Classification.Private);
    var cand = new Candidate(Guid.NewGuid(), NoteKind.Decision, msg.MessageId, 1, 0,
        "Real C14 project decision sharedtext", providerId, true, today.AddDays(30), today.AddDays(60));
    projectMemory.Promote(opHandle, projectMemory.Approve(opHandle, cand), cand);

    var adapter = new RealMemoryServiceAdapter(personalStore, coordinator, opHandle, () => now);

    // Reserve free loopback port then host real MemoryEndpoints
    Uri origin;
    {
        var probe = WebApplication.CreateSlimBuilder();
        probe.Logging.ClearProviders();
        probe.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var probeApp = probe.Build();
        await probeApp.StartAsync();
        var addr = probeApp.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        origin = new Uri(addr.EndsWith('/') ? addr : addr + "/");
        await probeApp.StopAsync();
    }

    var builder = WebApplication.CreateSlimBuilder();
    builder.Logging.ClearProviders();
    builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, origin.Port));
    await using var app = builder.Build();
    app.MapMemoryFeature(origin, adapter, _ => ValueTask.FromResult<Caller?>(op), new MemoryFeatureOptions(Enabled: true));
    await app.StartAsync();

    using var client = new HttpClient { BaseAddress = origin };
    HttpRequestMessage Req(HttpMethod method, string path, object? data = null)
    {
        var r = new HttpRequestMessage(method, MemoryEndpoints.MemoryApiPrefix + path);
        if (method != HttpMethod.Get)
        {
            r.Headers.Add("Origin", origin.GetLeftPart(UriPartial.Authority));
            r.Headers.Add("X-Poe-Operator", "1");
        }
        if (data is not null)
            r.Content = new StringContent(JsonSerializer.Serialize(new { schemaVersion = 1, data }), Encoding.UTF8, "application/json");
        return r;
    }

    // Grant consent -> create personal note with sharedtext -> verify Project search returns ONLY C14 note and Personal returns ONLY personal note!
    Assert((await client.SendAsync(Req(HttpMethod.Post, "/consent", new { idempotencyKey = Guid.NewGuid().ToString("D"), granted = true }))).StatusCode == HttpStatusCode.OK, "E2E consent grant");

    var pNoteId = Guid.NewGuid();
    var createResp = await client.SendAsync(Req(HttpMethod.Post, "/notes", new
    {
        idempotencyKey = Guid.NewGuid().ToString("D"),
        noteId = pNoteId.ToString("D"),
        scope = "personal",
        kind = "note",
        title = "E2E Personal",
        body = "Personal private sharedtext",
        topicKey = "pref.e2e",
        classification = "private",
        validUntil = "2026-07-01",
        retainUntil = "2026-08-01",
        disclosureMode = "localOnly",
        allowedProviderIds = Array.Empty<string>(),
        provenanceKind = "operatorDirect",
        explicitOperatorApproval = true,
        sourceRoomId = (string?)null,
        sourceMessageId = (string?)null,
        externalAccountSource = (string?)null
    }));
    Assert(createResp.StatusCode == HttpStatusCode.Created, $"E2E create failed: {createResp.StatusCode}");

    string projBody = await (await client.GetAsync(MemoryEndpoints.MemoryApiPrefix + "/notes?scope=project&q=sharedtext")).Content.ReadAsStringAsync();
    Assert(projBody.Contains(cand.Note.ToString("D"), StringComparison.Ordinal) && !projBody.Contains(pNoteId.ToString("D"), StringComparison.Ordinal),
        "E2E Project scope must return C14 note and zero personal bleed");

    string persBody = await (await client.GetAsync(MemoryEndpoints.MemoryApiPrefix + "/notes?scope=personal&q=sharedtext")).Content.ReadAsStringAsync();
    Assert(persBody.Contains(pNoteId.ToString("D"), StringComparison.Ordinal) && !persBody.Contains(cand.Note.ToString("D"), StringComparison.Ordinal),
        "E2E Personal scope must return personal note and zero project bleed");

    // Delete via HTTP with confirmation -> verify tombstoned in real SQLite store!
    var delReq = Req(HttpMethod.Delete, $"/notes/{pNoteId:D}?expectedVersion=1");
    delReq.Headers.Add("X-Poe-Confirm-Delete", "1");
    Assert((await client.SendAsync(delReq)).StatusCode == HttpStatusCode.OK, "E2E delete failed");
    Assert(personalStore.InspectNote(op, pNoteId) is null, "Deleted note must be absent from SQLite store");

    await app.StopAsync();
}

sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}

sealed class RealMemoryServiceAdapter(
    PersonalMemoryStore store,
    ScopedMemoryCoordinator coordinator,
    Guid projectOperatorHandle,
    Func<DateTimeOffset> utcNow) : IMemoryManagementService
{
    static MemoryNoteDto Map(PersonalNoteRecord r) => new(
        r.NoteId, "personal", r.Version, r.Kind.ToString().ToLowerInvariant(), r.Title, r.Body, r.TopicKey,
        char.ToLowerInvariant(r.Classification.ToString()[0]) + r.Classification.ToString()[1..],
        r.ValidUntil.ToString("yyyy-MM-dd"), r.RetainUntil.ToString("yyyy-MM-dd"),
        char.ToLowerInvariant(r.DisclosureMode.ToString()[0]) + r.DisclosureMode.ToString()[1..],
        r.AllowedProviderIds,
        new MemoryProvenanceDto(char.ToLowerInvariant(r.Provenance.Kind.ToString()[0]) + r.Provenance.Kind.ToString()[1..],
            r.Provenance.ApprovedByOperatorId, r.Provenance.ApprovedUtc, r.Provenance.ExplicitOperatorApproval,
            r.Provenance.SourceRoomId, r.Provenance.SourceMessageId),
        r.ConflictState.ToString().ToLowerInvariant(), r.ConflictingNoteIds, r.SupersededByNoteId, r.ResolutionReason,
        r.Stale, r.CreatedUtc, r.UpdatedUtc);

    static MemoryDisclosureDto MapDisclosure(ProviderDisclosureRule r) => new(
        r.ProviderId, r.Allowed,
        char.ToLowerInvariant(r.MaxClassification.ToString()[0]) + r.MaxClassification.ToString()[1..],
        r.AllowedKinds.Select(k => k.ToString().ToLowerInvariant()).ToImmutableArray(),
        r.ExpiresUtcDay.ToString("yyyy-MM-dd"), r.Revision, r.UpdatedUtc);

    static MemoryConsentDto MapConsent(PersonalConsentState c) => new(c.OperatorId, c.Granted, c.Revision, c.UpdatedUtc);
    static Classification ParseClass(string v) => Enum.Parse<Classification>(v, ignoreCase: true);
    static PersonalNoteKind ParseKind(string v) => Enum.Parse<PersonalNoteKind>(v, ignoreCase: true);
    static PersonalDisclosureMode ParseMode(string v) => Enum.Parse<PersonalDisclosureMode>(v, ignoreCase: true);
    static PersonalProvenanceKind ParseProv(string v) => Enum.Parse<PersonalProvenanceKind>(v, ignoreCase: true);

    public Task<MemoryStateDto> GetStateAsync(Caller caller, CancellationToken ct) =>
        Task.FromResult(new MemoryStateDto(store.IsEnabled, MapConsent(store.GetConsent(caller)), ["personal", "project"],
            store.SearchNotes(caller, onlyConflicting: true).Length,
            store.ListProviderDisclosures(caller).Select(MapDisclosure).ToImmutableArray()));

    public Task<MemoryConsentDto> SetConsentAsync(Caller caller, MemoryConsentUpdateRequest req, CancellationToken ct) =>
        Task.FromResult(MapConsent(req.Granted ? store.GrantConsent(caller) : store.RevokeConsent(caller)));

    public Task<ImmutableArray<MemoryNoteDto>> SearchNotesAsync(Caller caller, string scope, string? query, bool conflictsOnly, CancellationToken ct)
    {
        if (scope == "personal")
            return Task.FromResult(store.SearchNotes(caller, query, conflictsOnly).Select(Map).ToImmutableArray());

        var rows = coordinator.SearchScope(KnowledgeScope.Project, caller, projectOperatorHandle, query, conflictsOnly);
        var now = utcNow();
        return Task.FromResult(rows.Select(r => new MemoryNoteDto(
            r.NoteId, "project", r.Version, r.Kind, r.Title, r.Text, null, "private", "2026-07-01", "2026-08-01",
            "localOnly", [], new MemoryProvenanceDto("approvedDecision", caller.ActorId, now, true),
            "none", [], null, null, r.Stale, now, now)).ToImmutableArray());
    }

    public Task<MemoryNoteDto?> InspectNoteAsync(Caller caller, string scope, Guid noteId, CancellationToken ct) =>
        Task.FromResult(scope == "personal" ? (store.InspectNote(caller, noteId) is { } n ? Map(n) : null) : null);

    public Task<MemoryNoteDto> CreateNoteAsync(Caller caller, MemoryCreateNoteRequest req, CancellationToken ct) =>
        Task.FromResult(Map(store.CreateNote(caller, new PersonalNoteProposal(
            req.NoteId, ParseKind(req.Kind), req.Title, req.Body, ParseClass(req.Classification),
            DateOnly.ParseExact(req.ValidUntil, "yyyy-MM-dd"), DateOnly.ParseExact(req.RetainUntil, "yyyy-MM-dd"),
            new PersonalProvenance(ParseProv(req.ProvenanceKind), caller.ActorId, utcNow(), req.ExplicitOperatorApproval, req.SourceRoomId, req.SourceMessageId, req.ExternalAccountSource),
            req.TopicKey, ParseMode(req.DisclosureMode), req.AllowedProviderIds), req.IdempotencyKey)));

    public Task<MemoryNoteDto> UpdateNoteAsync(Caller caller, Guid noteId, MemoryUpdateNoteRequest req, CancellationToken ct) =>
        Task.FromResult(Map(store.UpdateNote(caller, new PersonalNoteUpdate(
            noteId, req.ExpectedVersion, req.Title, req.Body, ParseClass(req.Classification),
            DateOnly.ParseExact(req.ValidUntil, "yyyy-MM-dd"), DateOnly.ParseExact(req.RetainUntil, "yyyy-MM-dd"),
            req.TopicKey, ParseMode(req.DisclosureMode), req.AllowedProviderIds))));

    public Task<MemoryDeleteResultDto> DeleteNoteAsync(Caller caller, Guid noteId, long expectedVersion, CancellationToken ct)
    {
        store.DeleteNote(caller, noteId, expectedVersion);
        return Task.FromResult(new MemoryDeleteResultDto(noteId, true));
    }

    public Task<MemoryNoteDto> ResolveConflictAsync(Caller caller, Guid winningNoteId, MemoryResolveConflictRequest req, CancellationToken ct) =>
        Task.FromResult(Map(store.ResolveConflict(caller, new ConflictResolutionRequest(
            winningNoteId, req.WinningExpectedVersion,
            req.SupersededNotes.Select(s => new SupersededNoteVersion(s.NoteId, s.ExpectedVersion)).ToImmutableArray(),
            req.Reason, req.UpdatedWinningBody), req.IdempotencyKey)));

    public Task<ImmutableArray<MemoryDisclosureDto>> ListDisclosuresAsync(Caller caller, CancellationToken ct) =>
        Task.FromResult(store.ListProviderDisclosures(caller).Select(MapDisclosure).ToImmutableArray());

    public Task<MemoryDisclosureDto> SetDisclosureAsync(Caller caller, MemoryDisclosureUpdateRequest req, CancellationToken ct) =>
        Task.FromResult(MapDisclosure(store.SetProviderDisclosure(caller, new ProviderDisclosureSettingRequest(
            req.ProviderId, req.Allowed, ParseClass(req.MaxClassification),
            req.AllowedKinds.Select(ParseKind).ToImmutableArray(),
            DateOnly.ParseExact(req.ExpiresUtcDay, "yyyy-MM-dd")))));

    public Task<MemoryDisclosureDto> RevokeDisclosureAsync(Caller caller, Guid providerId, MemoryRevokeRequest req, CancellationToken ct) =>
        Task.FromResult(MapDisclosure(store.RevokeProviderDisclosure(caller, providerId)));

    public Task<MemoryRevokeAllResultDto> RevokeAllDisclosuresAsync(Caller caller, MemoryRevokeRequest req, CancellationToken ct) =>
        Task.FromResult(new MemoryRevokeAllResultDto(store.RevokeAllProviderDisclosures(caller)));

    public Task<MemoryExportDto> ExportAsync(Caller caller, MemoryExportRequest req, CancellationToken ct)
    {
        var exp = store.Export(caller);
        return Task.FromResult(new MemoryExportDto(exp.SchemaVersion, exp.Scope, exp.OwnerOperatorId, MapConsent(exp.Consent),
            exp.ExportedUtc, exp.Notes.Select(Map).ToImmutableArray(), exp.ProviderDisclosures.Select(MapDisclosure).ToImmutableArray()));
    }
}
