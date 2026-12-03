### Rooms live pilot specification

#### Goal

A Roundtable room on Windows whose two participants are the official Claude and Codex command-line clients, each signed in to the owner's own subscription, read-only, non-sensitive rooms only. Everything is built and verified with stand-in executables. With no seat configured, the host behaves exactly as it does at `f8a2f9d`.

#### Decisions already made

These are settled. Do not redesign them; raise a problem on the PR if one cannot be met.

1. **Identity is per seat.** Each provider seat runs under its own dedicated local Windows account: non-administrator, separate from the overnight Author and Reviewer accounts, from the Rooms host account and from the operator. The threat model's per-(room, agent) identity cannot hold a subscription login, because a login must never be copied between accounts. The pilot therefore keeps one active room per host. Record this in `docs/collaboration/security.md` as an accepted pilot limitation, with its mitigations (items 6 and 7).
2. **The host never holds a seat's credentials.** Follow the overnight broker's existing pattern for running a worker under another account and talking to it over an authenticated named pipe (`AgentBroker.cs`, `install/Enable-Overnight.ps1`). Do not store a password, and do not introduce a second mechanism unless the existing one cannot meet a requirement here; if so, explain why in the PR.
3. **The client's login stays where the vendor put it.** The operator signs in interactively inside the seat account. Nothing reads, copies, exports or injects login material. No API-key route exists: strip `ANTHROPIC_API_KEY`, `ANTHROPIC_AUTH_TOKEN`, `OPENAI_API_KEY`, `GITHUB_TOKEN` and `GH_TOKEN` from the child environment, as `SubscriptionCli` does.
4. **The executable is pinned.** Enrolment records the absolute path and SHA-256 of the file that is started and, when that file is an interpreter, of the script it is given. Both are checked before every launch. A mismatch returns `Denied` with `runtime.executable_changed`. `.cmd`, `.bat` and `.ps1` shims are refused.
5. **Arguments are fixed.** Exactly `NativeInvocation.Arguments(family)`. Add a model argument only if the official documentation for the pinned version documents one. The request cannot influence the command line.
6. **No tools, no persistence.** The fixed arguments already disable tools, hooks, MCP servers and session persistence. Verify each flag against the pinned version's documentation and cite it.
7. **Private scratch.** Each turn gets a new empty working directory owned by the seat, with `TEMP` and `TMP` pointing into it, deleted afterwards. No repository or project file is mounted.
8. **One prompt renderer.** Standard input is `RoomPrompt.Render(request)`. Output is read with `NativeTranscript.CaptureAsync`, bounded as it is today.
9. **Containment.** The client is started suspended, assigned to a Job Object, attested, then resumed. The job has kill-on-close and no breakaway. Limits are read back from the kernel before the first byte of the prompt is written; if they cannot be confirmed the turn is `Denied`. Starting values: 16 active processes, 1 GiB per process, 2 GiB per job, each configurable up to a hard maximum of double that. The operator drill measures the real figures.
10. **Attestation before the first instruction.** Effective SID equals the enrolled SID; the token is not elevated; the executable hash matches; the job is assigned; no handle to host state is inherited. Any failure returns `Denied` with `runtime.attestation_failed` and nothing is sent.
11. **Stopping.** Cancellation and the deadline terminate the job. If the process tree cannot be confirmed gone, return `Unknown` with `runtime.cleanup_unverified`, never `Cancelled` or `TimedOut`.
12. **Outbound network is not restricted in the pilot.** Rooms are non-sensitive, the client has no tools, and the Rooms API cannot be reached without the operator's client certificate. Record this as an accepted pilot risk in `security.md`. Do not build an egress filter.
13. **No retries, no fallback.** `AuthRequired` and `UsageLimited` pause the room as they do today. Paid API fallback stays off.

#### PR 3a: runtime and adapter

Paths: `src/Poe.Runtime.Windows.Collaboration`, `src/Poe.Providers`, their test projects, `docs/collaboration/windows-runtime.md`, `providers.md`, `security.md`.

- A launcher that implements decisions 2 to 11 for an enrolled seat. `WindowsTurnLauncher` keeps refusing when no seat is enrolled.
- Live execution profiles `native.claude` and `native.codex` in `NativeAdapter`, reachable only with an enabled, permitted registration and never with `paidFallback`.
- Portable tests (run on Linux and Windows): enrolment validation; each attestation refusal; shim refusal; hash mismatch; the exact argument vector for both families; the environment allow-list and the stripped variables; every status mapping including `runtime.cleanup_unverified`; refusal with no enrolment.
- Windows tests on a disposable `windows-2025` runner, using a stand-in executable that emits the same transcript shapes as the fixtures and is enrolled by its hash:
  - a turn completes for both families through the real launcher under a real second account;
  - cancellation and deadline kill the whole tree, including a descendant the stand-in starts;
  - the job limits read back from the kernel match the configuration;
  - a seat cannot read the other seat's profile, the Rooms data directory, `pilot.json` or the server certificate's private key;
  - a seat process cannot obtain a response from the Rooms API;
  - the process count and peak memory of the stand-in are printed.

#### PR 3b: host, enrolment and operator drill

Paths: `src/PoeWin/Program.cs`, `install/`, `tests/Poe.Collaboration.Integration.Tests`, the Rooms workflow, `docs/collaboration/release.md`, `README.md`.

- `rooms\pilot.json` gains an optional `Seats` array, at most two entries. Each entry: `Family` (`claude` or `codex`), `AgentId`, `ProviderId`, `ModelId`, `AccountSid`, `Executable`, `ExecutableSha256`, optional `ScriptSha256`, and `OperatorConsentUtc`. A seat without `OperatorConsentUtc` is refused at startup. Unknown members are already refused.
- With `Seats` absent or empty the host registers the two synthetic participants exactly as today, and all existing host checks pass unchanged.
- `PilotPolicy` permits a live profile only for an enrolled seat, in a non-sensitive Roundtable room, with the structured-response capability only. Add a direct test per condition, as for the synthetic policy.
- `install/Enable-RoomSeats.ps1`: creates the seat accounts and their ACLs, writes nothing secret, and prints the interactive sign-in steps for the operator. It must be safe to re-run and must refuse to touch the overnight accounts.
- Windows integration check: a full room over HTTPS with two stand-in seats reaches `Completed`; stopping the host mid-turn leaves the room paused; restart recovers it without replaying the turn.
- `tests/Poe.Collaboration.Integration.Tests/LivePilotDrill.ps1`, for the operator to run on his own machine. It is not run in CI.
  - Without `-Consent` it only checks: seat accounts exist and are not administrators, executable hashes match, and the client reports its version.
  - With `-Consent` it runs one room with a fixed, harmless brief written in the script, and records to a local evidence file outside Git: OS build, client versions and hashes, seat SIDs, peak process count and memory per turn, each turn's status, diagnostic code and reported usage, the room's final state, and the names (not contents) of any files the client left in the seat profile.
  - `release.md` tells the operator to repeat it after sign-out and after a reboot on Windows 11 Pro.

#### Out of scope

Shared tools, memory, channels, additional providers, the Ubuntu runtime, paid API fallback, more than one active room, write access to any workspace, any change to overnight jobs.

#### Gates that belong to the owner, not the builder

- Confirming that each vendor's current terms permit this use of the command-line client on his subscription.
- Creating the seat accounts on his machine and signing in.
- Running `LivePilotDrill.ps1 -Consent` and deciding whether to keep the pilot enabled.

Ship with every one of these still closed.
