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

#### Revision 1 (4 December 2026)

The review of PR 3a (#67) found that decisions 5 and 6 could not both be attested for the pinned clients. Codex registers `view_image`, `update_plan` and, for some models, `apply_patch` whatever flags are passed, and "exactly `NativeInvocation.Arguments`" forbade the one flag that removes `view_image`. Claude Code's managed settings outrank the command line, so `disableAllHooks` passed with `--settings` cannot switch off a managed hook. Decisions 5 and 6 are replaced by the text below, and 6a and 6b are added. Every other decision stands.

5. **Arguments are fixed per pinned client version.** `NativeInvocation.Arguments(family)` is the whole command line. Nothing in a request, a registration or a seat entry can alter it. It may contain any flag that the pinned version documents. Codex gains `--disable view_image`. `providers.md` cites the source for every flag at the pinned version.
6. **The requirement is on effects, not on the tool list.** Inside a turn the client must have no way to run a program, write outside its scratch directory, read outside the seat's own profile and scratch, or open a connection other than to its provider. A built-in tool that can do none of those is accepted: Codex `update_plan`, and Codex `apply_patch` under `--sandbox read-only`. Every other tool is disabled by a fixed argument or does not exist in the pinned version. `providers.md` lists, for each family, every tool the pinned client registers under the fixed arguments and the rule that accepts or disables it.
6a. **No managed policy on the machine.** Before a Claude seat's client is created, the seat worker attests that none of these exists:
   - `%ProgramFiles%\ClaudeCode\managed-settings.json`
   - `%ProgramFiles%\ClaudeCode\managed-settings.d`, present at all, even empty
   - `%ProgramFiles%\ClaudeCode\managed-mcp.json`
   - the registry key `HKLM\SOFTWARE\Policies\ClaudeCode`, in the 64-bit and the 32-bit view
   - the registry key `HKCU\SOFTWARE\Policies\ClaudeCode` in the seat's own hive

   Any of them present returns `Denied / runtime.client_policy_unverified` and nothing is started. So does a source that cannot be read for any reason other than not existing. The check runs in the seat worker, under the seat's own account, after the executable pin check and before the process is created, on every turn. It applies to the Claude family whatever the executable is, the stand-in included. Check Anthropic's managed-settings documentation for any further machine-local managed source, add it to the list and cite the page. Settings delivered from Anthropic's servers cannot be checked locally. Record that in `security.md` as an accepted pilot risk: the seat uses a personal subscription, and a hook, if one ran, would run inside the job as the seat.

   For Codex, establish whether the pinned version reads an administrator-managed configuration on Windows that `--ignore-user-config` does not suppress. If it does, apply the same rule to its sources. If it does not, cite where that is established.
6b. **The operator drill fails on an unaccepted tool call.** `LivePilotDrill.ps1` fails if a client's own transcript shows any tool call outside the accepted list in decision 6. That script belongs to PR 3b.

##### PR 3a-r1: what to build

Paths: `src/Poe.Providers`, `src/Poe.Runtime.Windows.Collaboration`, their test projects, `docs/collaboration/providers.md`, `windows-runtime.md`, `security.md`.

- The door stays closed. `WindowsTurnLauncher.ForEnrolledSeat` keeps returning `Denied / runtime.client_policy_unverified` for every non-fixture seat, and the adapter keeps reporting such a seat as unavailable. Making an enrolled seat launchable belongs to PR 3b, once the host can provision and activate a seat. This change makes each revised decision true and tested, so that 3b only has to connect them.
- Decision 5: the Codex argument vector, its frozen test, the stub and the seat stand-in.
- Decision 6: the tool table in `providers.md`, each row checked against the pinned version's source or documentation.
- Decision 6a: the attestation as a pure rule over an injectable probe, a Windows probe for the files and registry keys, and the call in the seat worker. A distinct internal reason for each source, so the drill can tell them apart, behind the one public diagnostic.
- Portable tests: each source present alone gives the refusal; none present passes; an unreadable source gives the refusal; the Codex family skips the Claude sources; the refusal comes before any process is created.
- Windows drill, in the existing seat boundary drill: with a policy key planted in the disposable seat's own hive, and separately with a `managed-settings.d` directory planted under Program Files, the Claude stand-in is refused before a child starts and the Codex stand-in is unaffected. The drill removes what it planted on every path. It refuses to run if a managed source is already present before it plants anything, and never deletes one it did not create.
- The three gaps from the #67 review:
  - `WindowsTurnLauncher.LaunchAsync` returns before the broker call on a non-Windows host, so its result mapping never runs in the portable suite: keeping `Unknown` over cancellation, turning a late success into `Cancelled`, and turning it into `TimedOut`. Let the portable suite reach those lines.
  - `SeatBroker.ExecuteTurnAsync`: the rule that keeps `Unknown` when the deadline fired, and the stop-before-launch return.
  - `NativeAdapter`: removing `!pendingClientPolicy` from `Enabled` passes every check today. Add the check that fails.
- For each guard added or newly covered, record in the PR the single-line change that was tried and the test that failed.

##### Revision 1, build notes (4 December 2026)

Recorded by the spec owner after the build. The decisions above stand.

- The builder found more tools registered under the old vector than `view_image`. Decision 6 is met by switching off everything a fixed argument can switch off at the pinned version, not only the one flag named above. `NativeInvocation.cs` is the vector and `providers.md` holds the evidence for each argument and the tool table.
- Codex `update_plan` is off by default at the pinned version. The sentence above that it is registered whatever flags are passed was wrong. It remains accepted under decision 6 if a later version turns it on.
- Codex reads administrator-managed configuration on Windows that `--ignore-user-config` does not suppress, so decision 6a applies to it: `%ProgramData%\OpenAI\Codex` and `HKLM\SOFTWARE\Policies\OpenAI\Codex`.
- Rows the builder could not establish are marked unverified in `providers.md`. No argument has been run against a real client. A mistyped `--disable` key stops the client at start, and with `--strict-config` so does an unknown Codex `-c` key. A key that exists but does less than believed, and an ignored Claude `--settings` key, would leave a tool on without any error. The operator drill in PR 3b therefore has to confirm the tool list from the client's own transcript (decision 6b) before a seat is enabled.
- The overnight author's Codex arguments in `src/PoeWin/SubscriptionCli.cs` are a separate vector and are unchanged here.

##### Revision 1, open before a seat is enabled

From the independent security audit of the build. None of these is reachable while `ForEnrolledSeat` refuses, and each has to be closed or accepted in writing by the owner before that changes.

1. **Codex system configuration can be planted.** Ordinary users can create `%ProgramData%\OpenAI\Codex` by default, so another local account can add it after the worker's check and before Codex reads it. A `config.toml` there can start a program as the Codex seat. Seat provisioning in PR 3b creates `%ProgramData%\OpenAI` owned by Administrators with no create rights for other users, and the worker attests that folder's owner and access rules, not only that `Codex` is absent.
2. **Codex `apply_patch` reads before it is refused.** Writes are rejected under the read-only sandbox, but the tool reads each target first and returns the failure text, so the model can test whether a file the seat can read exists and contains given lines. No fixed argument removes the tool at the pinned version. This breaks the third effect in decision 6.
3. **Codex loads `.env` from its home at start-up,** before the command line is parsed, and no argument prevents it. The file is in the seat's own profile.
4. **Claude's empty `--setting-sources` value is undocumented.** The vector now also passes the documented `--restricted`. Neither has been run against a real client.
5. **Rows still unverified in `providers.md`:** Codex skill tools reached other than through cloud skills, and the Guardian reviewer tools.

