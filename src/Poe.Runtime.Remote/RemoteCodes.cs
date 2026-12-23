using System.Collections.Frozen;

namespace Poe.Runtime.Remote;

/// <summary>Every code this module gives. They are fixed text. The one kind that is not from here is a provider's own provider.*
/// code, which passes once it has been screened; no exception or path is ever part of one.</summary>
public static class RemoteCodes
{
    // Refused before the attempt was recorded. Nothing was sent.
    public const string Disabled = "remote.disabled", HostStopped = "remote.host_stopped", WorkerOffline = "remote.worker_offline",
        AgentRefused = "remote.agent_refused", ClaimMissing = "remote.claim_missing", PolicyDenied = "remote.policy_denied",
        RequestSensitive = "remote.request_sensitive", ClaimUsed = "remote.claim_used", TurnUsed = "remote.turn_used",
        WorkerDisabled = "remote.worker_disabled", StoreUnavailable = "remote.store_unavailable";

    // Refused by the host before recording, or by the worker before starting its provider.
    public const string CapabilityRefused = "remote.capability_refused", Busy = "remote.busy", HistoryFull = "remote.history_full",
        GrantMismatch = "remote.grant_mismatch", RequestMismatch = "remote.request_mismatch", GrantExpired = "remote.grant_expired",
        GrantReplayed = "remote.grant_replayed", BudgetRefused = "remote.budget_refused", ClockSkew = "remote.clock_skew";

    // How a recorded attempt ended.
    public const string WorkerRevoked = "remote.worker_revoked", WorkerChanged = "remote.worker_changed", RecoveredUnknown = "remote.recovered_unknown",
        DispatchUncertain = "remote.dispatch_uncertain", StopUnconfirmed = "remote.stop_unconfirmed", FinishedLate = "remote.finished_late",
        Deadline = "remote.deadline", BudgetExceeded = "remote.budget_exceeded", ResultSensitive = "remote.result_sensitive",
        ResultTooLarge = "remote.result_too_large", AuthorityChanged = "remote.authority_changed", Internal = "remote.internal";

    // Why a connection ended.
    public const string ConnectionsFull = "remote.connections_full", HandshakeFailed = "remote.handshake_failed",
        HandshakeTimeout = "remote.handshake_timeout", PeerUnverified = "remote.peer_unverified", EnrollmentMismatch = "remote.enrollment_mismatch",
        ProviderUnavailable = "remote.provider_unavailable", VersionUnsupported = "remote.version_unsupported",
        FrameInvalid = "remote.frame_invalid", FrameTooLarge = "remote.frame_too_large", PeerTimeout = "remote.peer_timeout",
        WriteTimeout = "remote.write_timeout", ResultRefused = "remote.result_refused", LinkReplaced = "remote.link_replaced",
        LinkClosed = "remote.link_closed", WorkerStopped = "remote.worker_stopped";

    // The code hosts already use for an adapter outcome they could not read (Amendment 3).
    public const string ProviderDiagnostic = "provider.diagnostic";

    // What a worker may say when it refuses a grant. All but GrantReplayed mean the provider was not started.
    internal static readonly FrozenSet<string> Refusals = FrozenSet.ToFrozenSet(
        [CapabilityRefused, Busy, HistoryFull, GrantMismatch, RequestMismatch, GrantExpired, GrantReplayed, BudgetRefused, ClockSkew, StoreUnavailable],
        StringComparer.Ordinal);

    // The only remote.* codes a worker may attach to a result. The host decides every other one itself.
    static readonly FrozenSet<string> WorkerOutcomes = FrozenSet.ToFrozenSet(
        [StopUnconfirmed, FinishedLate, Deadline, BudgetExceeded, ResultSensitive, ResultTooLarge, StoreUnavailable], StringComparer.Ordinal);

    // A worker's diagnostic is evidence, never control. Some codes steer a host: attended.approval_stale puts a turn back
    // in the queue, engine.* and peer.* are the coordinator's own. Only provider.* and the fixed set above pass.
    internal static string? Evidence(string? code) =>
        code is null || code.StartsWith("provider.", StringComparison.Ordinal) || WorkerOutcomes.Contains(code) ? code : ProviderDiagnostic;
}
