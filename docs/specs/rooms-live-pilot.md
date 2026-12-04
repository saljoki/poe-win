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

#### Revision 2: PR 3b as it will be built (4 December 2026)

PR 3b above stands. This section adds what the reviews of #67 and #71 and the security audit of #71 handed to it, and settles the points it left open. It is built in two changes. **3b-1** is everything needed for a room with two stand-in seats to run through the production path on a disposable Windows runner. **3b-2** is the operator drill and the operator documents. This section specifies 3b-1.

##### Decisions

14. **A seat is launchable only through the host's activation.** Nothing reachable from a public API starts a client unless it holds a validated `WindowsSeat` with `OperatorConsentUtc`, the accepted-risk set in decision 17, and the host's activation settings (decision 15). `WindowsTurnLauncher.ForEnrolledSeat(seat)` on its own keeps returning `Denied / runtime.client_policy_unverified`. With no `Seats` in `pilot.json` the host behaves exactly as it does on main.
15. **The Rooms host stays an ordinary account.** It is the dedicated, non-administrator account that already runs `PoeWin.exe rooms`. It holds no seat credential. For each seat, enrolment registers an on-demand scheduled task, `PoeRooms-Seat-Claude` or `PoeRooms-Seat-Codex`, that runs the installed `PoeWin.exe rooms-seat <family>` as the seat account with the credential kept by Task Scheduler, as `Enable-Overnight.ps1` does for the overnight roles. The task's security descriptor lets the host account start it and nobody else except Administrators and SYSTEM. The host writes a ticket naming its pipe into the seat's directory and starts the task. If Task Scheduler cannot give an ordinary account the right to start one task, stop and report it. Do not move the host to SYSTEM or to an administrator to make it work.
16. **The host checks the worker's image without administrator rights.** Today `SeatBroker` reads `Process.MainModule` of the pipe client, which an ordinary account cannot do across accounts. The worker grants the host account `PROCESS_QUERY_LIMITED_INFORMATION` on its own process before it connects, and the host reads the image path with `QueryFullProcessImageNameW` through a handle opened with only that right. The path must equal the installed, versioned `PoeWin.exe`. A worker that did not grant the right is refused with `runtime.attestation_failed`.
17. **Open risks are accepted per seat, in writing, in the configuration.** A seat entry gains an optional `AcceptedRisks` array of codes. Each family has a fixed list of codes that must be present before the host will start with that seat, and a code that is not on the family's list is refused. The lists are:
    - Claude: none.
    - Codex: `codex.apply_patch_reads` (the tool reads its targets before the read-only sandbox refuses the write).

    A missing or unknown code stops the host at startup with a message that names the code. `security.md` describes each code in one sentence. This is how the owner's decision is recorded. The builder does not add a code to any shipped file or default.
18. **Two more sources are attested before a Codex client is created,** in the same rule and with the same public diagnostic as decision 6a:
    - `codex.home_env_file`: `.env` in the seat's Codex home (`%USERPROFILE%\.codex` unless the pinned version resolves it differently) must not exist.
    - `codex.system_config_parent`: `%ProgramData%\OpenAI` must exist, must be a plain directory, must be owned by Administrators, SYSTEM or TrustedInstaller, and must grant no right to create, write, delete or change permissions to anyone else. Only then does the absence of `OpenAI\Codex` mean anything. Enrolment creates that folder with those rules. If the folder already exists with other rules, enrolment stops and tells the operator, and changes nothing.
19. **A seat with anything else running in it is refused.** Before the worker creates the job, it lists the processes running under its own account. Anything other than itself and its own console host returns `Denied / runtime.seat_busy`. This is what refuses a launch into a seat whose last process tree was never confirmed gone (Amendment 3, point 6), and it means the operator must be signed out of the seat accounts while a room runs. Record in the PR which processes a seat task really has on the runner.
20. **Enrolment does not create accounts.** `Enable-RoomSeats.ps1` takes the credentials of accounts the operator created, as `Enable-Overnight.ps1` does. It verifies that each is an enabled local account in this machine's own account database, not an administrator, and different from the Rooms host, the operator, the worker, the overnight author and reviewer, the chat and live accounts and the other seat. This replaces "creates the seat accounts" in PR 3b.
21. **One seat per family, and one seat is enough.** `Seats` holds at most one Claude and one Codex entry. With one entry, the second participant is the first synthetic participant, so a single real seat can be piloted. Agent and provider identifiers must differ from each other and from the synthetic ones.

##### 3b-1: what to build

Paths: `src/PoeWin/Program.cs` (the Rooms part and the new `rooms-seat` entry), `src/Poe.Providers`, `src/Poe.Runtime.Windows.Collaboration`, `install/`, the test projects for those, `tests/Poe.Collaboration.Integration.Tests`, a new `tests/WindowsRooms.ps1`, `.github/workflows/rooms-integration.yml`, `docs/collaboration/windows-runtime.md`, `providers.md`, `security.md`. Not `release.md` or `README.md`: those belong to 3b-2.

- **Configuration.** `pilot.json` accepts `Seats` as in PR 3b plus `AcceptedRisks`. The size limit rises to 8192 bytes. Startup refuses: more than one seat per family, a missing or future `OperatorConsentUtc`, an invalid seat record, a seat account equal to the host's own, duplicate or synthetic identifiers, and the accepted-risk cases in decision 17. Each refusal has a direct test.
- **Policy.** `PilotPolicy` permits `native.<family>` only for an enrolled seat's own agent and provider, in a non-sensitive Roundtable room, with the structured-response capability only, and keeps permitting the synthetic profile only for the synthetic identifiers. One direct test per condition.
- **Host side of a turn.** The activation in decision 15: ticket, task start, pipe, the image check in decision 16, then the existing request and stop protocol. The ticket directory is writable by the host and readable by the seat. The seat's enrolment record in that directory is written by enrolment, readable by host and seat, and writable by neither.
- **Worker side.** `PoeWin.exe rooms-seat <family>` reads the enrolment record and the ticket, checks its own identity as `ServeFixtureAsync` does, grants the query right in decision 16, and runs the turn through `SeatJob` with the production validation (`fixture:false`). The checks in decisions 18 and 19 run where decision 6a runs. The fixture path used by the boundary drill keeps working unchanged.
- **Enrolment.** `install/Enable-RoomSeats.ps1` as in PR 3b and decisions 15, 18 and 20. It is safe to re-run, refuses to touch any overnight, chat or live account or task, tags its tasks like the other installers, and has a `-Remove` switch that deletes the seat tasks, tickets and enrolment records and nothing else. It prints the `Seats` fragment for `pilot.json` without `OperatorConsentUtc` and without any accepted risk, and the sign-in steps. `Uninstall.ps1` removes the seat tasks and directories.
- **Windows integration check,** `tests/WindowsRooms.ps1`, run in CI on a disposable `windows-2025` runner against the published payload. It creates disposable local accounts for the host and two seats, installs, enrols two stand-in seats (the seat fixture executable copied as `claude.exe` and `codex.exe` and pinned by hash) with `Enable-RoomSeats.ps1`, starts the host **as the ordinary host account**, and through the HTTPS API with the operator certificate:
  - a room with the two stand-in seats reaches `Completed`;
  - stopping the host mid-turn leaves the room paused, and a restart recovers it without replaying the turn;
  - a Codex seat without `codex.apply_patch_reads` stops the host at startup;
  - a planted `.env` in the Codex seat's home, and a `%ProgramData%\OpenAI` that another account may write to, each refuse the Codex turn while the Claude seat still completes;
  - a second process left running in a seat refuses that seat's turn with `runtime.seat_busy`;
  - an account other than the host cannot start a seat task, and a process in the seat account that is not the installed `PoeWin.exe` cannot pass the image check;
  - it removes every account, task, folder and certificate it created, on every path it controls, and refuses to run on a machine that already has a `PoeWin` installation or a managed source.
- **CI.** `rooms-integration.yml` gains a Windows job that runs the three existing seat drills (`--seat-scratch`, `--seat-boundary`, `--disposable-windows`) from the published executables, as the temporary `checks/` branches did, and `tests/WindowsRooms.ps1`.
- **Portable tests** for everything that can run on Linux: configuration refusals, the policy conditions, the accepted-risk rule, the two new attestation sources through the injectable probe, the seat-busy rule through an injectable process list, the access-rule decision for `%ProgramData%\OpenAI` as a pure function over owner and rules, and that no public API reaches the launch path without the three things in decision 14.
- For each guard, record the single-line change that was tried and the check that failed, as in Revision 1.

##### Build notes (3b-1)

Recorded after review of #73. Decisions 14 to 21 are unchanged.

- The worker validates its seat with the enrolment time in place of `OperatorConsentUtc`, because only the host reads `pilot.json`. The host refuses a consent time that is not a UTC instant ending in `Z`.
- Worker and host both refuse an enrolment record that anyone other than Administrators, SYSTEM or TrustedInstaller may write.
- The seat-busy check (decision 19) runs before the managed-policy checks (decisions 6a and 18), and nothing waits between those and the client's creation.
- The worker's ready byte is read inside the 60-second connect bound, so a silent worker is `Denied / runtime.attestation_failed` before anything is sent.
- The seat task's working directory is the Windows system directory, not the host-writable ticket folder.
- The limits that remain (what the image check and the seat-busy rule do not cover, consent enforced in the host process, `%ProgramData%\OpenAI` left in place, one diagnostic for every early worker refusal, direct Administrators membership only) are recorded in `security.md`.

##### Still closed after 3b-1

The owner's gates above. No real client is installed, signed in or run by this change. `LivePilotDrill.ps1`, decision 6b's transcript check, the operator's steps in `release.md` and `README.md`, and the question of what else a real client needs in its environment all belong to 3b-2.

