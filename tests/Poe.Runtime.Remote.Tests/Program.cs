using Poe.Runtime.Remote.Tests;

// Offline checks of the remote worker module (#127). Both machines are simulated in this process, over in-memory streams with
// certificates made for the run. An argument runs only the checks whose names contain it.
var checks = new (string Name, Func<Task> Run)[]
{
    ("OffByDefault", IdentityChecks.OffByDefault),
    ("RoundTrip", IdentityChecks.RoundTrip),
    ("EachSidePinsTheOther", IdentityChecks.EachSidePinsTheOther),
    ("CertificateRunsOut", IdentityChecks.CertificateRunsOut),
    ("WorkerNeedsItsProvider", IdentityChecks.WorkerNeedsItsProvider),
    ("EnrollmentRules", IdentityChecks.EnrollmentRules),
    ("ProtocolVersion", IdentityChecks.ProtocolVersion),
    ("MalformedFrames", IdentityChecks.MalformedFrames),
    ("NoFrameCanCarryACredential", IdentityChecks.NoFrameCanCarryACredential),
    ("WorkerChecksEveryField", GrantChecks.WorkerChecksEveryField),
    ("AuthorityDecides", GrantChecks.AuthorityDecides),
    ("PolicyEngineDecides", GrantChecks.PolicyEngineDecides),
    ("CapabilityMatching", GrantChecks.CapabilityMatching),
    ("RoomsStayApart", GrantChecks.RoomsStayApart),
    ("OneClaimRunsOnce", FencingChecks.OneClaimRunsOnce),
    ("TwoWorkersRace", FencingChecks.TwoWorkersRace),
    ("RefusedResults", FencingChecks.RefusedResults),
    ("WorkerRefusesReplay", FencingChecks.WorkerRefusesReplay),
    ("Revocation", FencingChecks.Revocation),
    ("RevocationRacesResult", FencingChecks.RevocationRacesResult),
    ("CancelAcknowledged", InterruptionChecks.CancelAcknowledged),
    ("CancelNotAcknowledged", InterruptionChecks.CancelNotAcknowledged),
    ("FinishedAfterCancel", InterruptionChecks.FinishedAfterCancel),
    ("Deadlines", InterruptionChecks.Deadlines),
    ("ProviderFaults", InterruptionChecks.ProviderFaults),
    ("CallerEndsAConnection", InterruptionChecks.CallerEndsAConnection),
    ("DisconnectThroughoutASession", InterruptionChecks.DisconnectThroughoutASession),
    ("AlteredTransport", InterruptionChecks.AlteredTransport),
    ("SlowPeers", InterruptionChecks.SlowPeers),
    ("HostRestartAtEveryStep", RestartChecks.HostRestartAtEveryStep),
    ("WorkerRestartAtEveryStep", RestartChecks.WorkerRestartAtEveryStep),
    ("DatabaseProtection", RestartChecks.DatabaseProtection),
    ("InFlightAndConnectionLimits", ResourceChecks.InFlightAndConnectionLimits),
    ("HistoryIsBounded", ResourceChecks.HistoryIsBounded),
    ("ResultsAreScreenedAndBounded", ResourceChecks.ResultsAreScreenedAndBounded),
    ("RoomServiceUsesARemoteSeat", ResourceChecks.RoomServiceUsesARemoteSeat),
};

int passed = 0;
var chosen = checks.Where(check => args.Length == 0 || args.Any(check.Name.Contains)).ToArray();
foreach (var (name, run) in chosen)
{
    try
    {
        await run();
        Console.WriteLine($"PASS {name}");
        passed++;
    }
    catch (Exception e)
    {
        Console.Error.WriteLine($"FAIL {name}: {e}");
        return 1;
    }
}
if (passed == 0) return 1;
Console.WriteLine($"ALL {passed}/{chosen.Length} Poe.Runtime.Remote.Tests PASSED");
return 0;
