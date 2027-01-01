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

**Status on 1 January 2027.** Items 1 and 3 are closed in code: the worker refuses the turn on `codex.system_config_parent` and `codex.home_env_file`. For items 4 and 5, both pinned clients have since run on Windows with these arguments, offline and without a sign-in ([captures](../collaboration/desktop-providers.md#65-windows-capture-of-the-admitted-build)). Claude Code accepted both flags and declared no tool, and Codex declared neither kind of tool. The same run confirmed item 2: an `apply_patch` read the canary file. What is left is the owner's: accept item 2 in writing, and confirm the tool list with a signed-in client in the drill (#64).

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


#### Revision 3: PR 3b-2, first contact with a real client (4 December 2026)

3b-1 made a seat launchable. Nothing has yet run against a real client: the argument vectors, the transcript reader and the seat's environment all come from documentation and source. The first run on the owner's machine is therefore likely to stop, and today it would stop as `Failed / provider.failure` with nothing to say why. 3b-2 makes that first run safe to attempt and informative when it fails. PR 3b's description of `LivePilotDrill.ps1` stands except where this section changes it.

It is built in two parts, in order, on one branch. **Part A** is the runtime: what the client says about itself, and a way to record it. **Part B** is the operator drill and the operator documents.

##### Decisions

22. **A tool call in the client's own transcript refuses the turn, on every turn.** Decision 6b stays the drill's rule. The same rule now also runs in the transcript reader: a transcript that shows a tool call returns `Failed / provider.tool_call` and publishes no answer. For the pilot the reader accepts no tool call at all, which is stricter than decision 6: `update_plan` and `apply_patch` are refused too. The Codex reader already fails any item that is not reasoning or an agent message; it now gives the specific code when the item is one of the tool item types the pinned source defines, and keeps `provider.failure` for anything else. The refusal comes after the fact: it cannot undo a call, it stops the room and names the reason. The census that looks for tool calls reads more leniently than the reader: it accepts deeper nesting and repeated members, and it reads the kept part of an output that ran over the limit, so a tool call it can find decides the result even where the reader could not parse the line. Two Claude event types that only accompany a tool call, `tool_progress` and `tool_use_summary`, count as tool calls. Codex items of type `error` are the client's warnings: they are skipped and counted, and never become the answer. The refusal has a known blind side: at the pinned Codex version a refused `apply_patch`, `current_time`, `send_message_to_user_async` and some collaboration calls emit no item, so a Codex transcript with no tool item does not show that no call was attempted.
23. **Claude lists its tools at the start of every turn, and the reader checks the list.** With `--output-format json` Claude prints only its final result, so its transcript cannot show a tool. The vector changes to the streamed JSON output that the pinned version documents for print mode, with whatever flag that mode requires. The reader then requires, in this order:
    - an initial system event, from which it checks that the client's version is the pinned one, that no MCP server is listed, that the key source is the value the documentation gives for a subscription login with no API key, and that the registered tools are none, or only tools `providers.md` records as accepted under decision 6;
    - assistant events whose content is text or thinking only; a tool-use block of any kind is decision 22's refusal;
    - exactly one final result event, successful, from which the answer and usage are read as today.

    A check that fails, or a documented field that is missing, returns `Failed / provider.client_unverified`. Top-level event types the reader does not know are skipped and counted. So are `system` events of the subtypes `api_retry`, `thinking_tokens`, `status` and `informational`, wherever they come before the result: the pinned client emits them in an ordinary turn and they carry no action. Any other `system` subtype, a `user` event, and an event of a known type with an unexpected shape fail the turn. `providers.md` cites the page for every field relied on. A field the documentation does not establish at the pinned version is recorded there as an assumption, as the empty `--setting-sources` value is.
24. **A pinned build is known by its hash.** For each family the code holds the pinned version and the SHA-256 of the official Windows x64 executable in the vendor's npm package at that version (`@anthropic-ai/claude-code-win32-x64`, and the package that carries `codex.exe`). The builder downloads the packages to take the hashes and never runs them. `providers.md` records package, version, file path inside the package, registry integrity value and hash. Enrolment prints whether each executable is a recognised pinned build; it does not refuse, because stand-ins are enrolled the same way. The drill refuses an unrecognised build. This replaces "the client reports its version" in PR 3b: nothing runs a client outside its job to ask.
25. **An administrator can open a drill window on a seat; inside it the worker records what the client did.** The window is a file, `<family>.json`, in `rooms-drill` under the installation folder. Enrolment creates `rooms-drill` owned by Administrators with inheritance off: SYSTEM and Administrators have full control, each enrolled seat account may read, and nobody else, the host account included, has any access. The file holds two UTC instants, `OpenedUtc` and `ExpiresUtc`, no more than two hours apart. The worker honours it only if the folder and the file each pass the rule the enrolment record passes (a plain folder and a plain file, owned by Administrators, SYSTEM or TrustedInstaller, writable by nobody else), the file parses strictly, and the present time is at or after `OpenedUtc` and before `ExpiresUtc`. A file with a later opening time, a longer span or an expiry that has passed opens nothing, at any time. Anything else means no window, silently, and the turn runs as normal. The worker reads it once, before the seat-busy check. Inside a window the worker writes one capture file per turn into `rooms-drill\<family>` under the installation folder, created new, never overwritten, and none once that folder holds 64 files. Enrolment creates that folder owned by Administrators with inheritance off: SYSTEM and Administrators have full control of it and of the files in it, and the seat may list it and create files in it and nothing more, so it cannot create a subfolder or a link to one. Every folder on the path to a capture is therefore one only an administrator can change, and the administrator's script that reads and removes captures cannot be led elsewhere. The seat still owns the files its worker writes: a capture is the seat's own account of a turn, and the drill's verdict rests first on what the host recorded. Files written there take an owner entry that lets the seat read their rules and nothing more, so the seat's other processes cannot alter a capture its worker wrote; a file the seat creates with rules of its own choosing is still possible, and still fails the verdict as an unexpected entry or an unmatched capture. A capture holds:
    - family, start and end time, the executable's path and hash, the argument vector, and the names (not values) of the environment variables passed;
    - where the turn stopped if no client was created, with the internal reason (which managed-policy source, which other process's image name made the seat busy);
    - the exit code, the bounded standard output as today's reader saw it, the first 16 KiB of standard error and its total length;
    - the result the reader returned (status, diagnostic, usage) and a census of the transcript: event and item types seen with counts, and for Claude the version, registered tools, MCP servers and key source from the initial event;
    - processes started and peak job memory, with the configured limits.

    Standard output and standard error pass the host's credential screen first; on a match the text is replaced by a marker. A worker that refuses before it connects (unprotected record, wrong image, expired ticket) writes a capture with its reason too. Failing to write a capture never changes a turn's result. Outside a window nothing changes: standard error is discarded and nothing is kept, and a check proves it. Enrolment deletes every window file, so re-enrolling ends a window; `-Remove` and uninstall delete `rooms-drill`. The worker's screen is stricter than the host's: it also withholds text holding a JSON Web Token, a `Bearer` token, or a token, key, secret, password or cookie given as a name and a value. The reason a turn stopped and the names taken from other processes pass the same screen. A window file may begin with a UTF-8 byte-order mark.
26. **A host with seats refuses to run as an administrator.** At startup, with `Seats` configured, the host refuses if its own token carries the Administrators or Backup Operators group in any form, enabled or deny-only, or holds any of these privileges, enabled or not: `SeTcbPrivilege`, `SeCreateTokenPrivilege`, `SeAssignPrimaryTokenPrivilege`, `SeLoadDriverPrivilege`, `SeDebugPrivilege`, `SeBackupPrivilege`, `SeRestorePrivilege`, `SeTakeOwnershipPrivilege`, `SeImpersonatePrivilege`. This closes the gap that enrolment checks direct membership only.
27. **A real client's stops are not classified yet.** A non-zero exit, or a result the client marks as an error, stays `Failed`. Sign-in and usage-limit stops from the real clients are mapped to `AuthRequired` and `UsageLimited` only after a capture shows their real form. The drill's evidence is what that mapping will be built from.
28. **The seat environment changes only on documentation.** A variable is added to the fixed environment only if the pinned version's documentation says the client needs it to start with these arguments, or documents it as switching off traffic to anything other than the provider (update checks, telemetry, error reporting). Each addition is a fixed value, cited in `providers.md` and present in the frozen environment check. What the client turns out to need beyond that is found by the drill, not guessed.
29. **A run against stand-ins is labelled as one.** The drill accepts unrecognised builds only with `-StandIn`, only on a GitHub-hosted runner, and then every output says the run is not evidence about a real client.

##### Part A: what to build

Paths: `src/Poe.Providers`, `src/Poe.Runtime.Windows.Collaboration`, `src/PoeWin/Program.cs`, `install/`, their test projects and stubs, `tests/WindowsRooms.ps1`, `tests/RoomSeatsEnrollment.ps1`, `docs/collaboration/providers.md`, `windows-runtime.md`, `security.md`.

- Decisions 22 and 23 in `NativeInvocation` and `NativeTranscript`, with the census as a pure function the reader and the capture both use. Update the frozen vector check, the stubs and the seat stand-in. The stand-in gains a role that emits a tool call, for each family.
- Decision 24: the table, the enrolment message, and a portable check that the table's entries are well formed.
- Decision 25 in the seat worker and the three installer paths.
- Decision 26 behind an injectable probe.
- Decision 28: research and cite; change nothing without a citation.
- Portable checks: every refusal in decisions 22 and 23, each alone; the census for both families; the window rule (valid, expired, too far ahead, wrong owner, writable by others, malformed, absent); capture written inside a window and not outside; the 64-file bound; the credential screen on captured text; decision 26.
- `tests/WindowsRooms.ps1`, on the runner:
  - a tool-call turn from each stand-in settles `failed / provider.tool_call`, and the room pauses;
  - inside a window opened by the administrator, a successful turn and a refused turn (seat busy) each leave a capture with the expected fields; with an expired window, with a `drill.json` created by the host account, and after the window is removed, no capture is written;
  - the installer on Windows against a file, a link and a stale ticket planted in a seat folder by the host account (checked on Linux only in 3b-1): enrolment stops naming the entry with the folder closed, and uninstall completes.
- For each guard, the single-line change tried and the check that failed.

##### Amended after the audit of Part A (4 December 2026)

Decision 25 above now places the window in `rooms-drill`, not in the seat's folder. The host account can create files in a seat folder, so it could pre-create `drill.json`, keep a handle with the right to change its permissions, let the administrator's script write into its file, and then control the window and block its deletion. A window file therefore never lives where the host can create anything, and it carries its own opening time so that a file written early cannot lie dormant until a later turn. `drill.json` in a seat folder is ordinary unexpected content again. Part B builds this, in the worker, the installer and the documents, and opens and closes windows only through the two helpers in `install/RoomSeats.ps1`. After the audit of Part B, captures also left the seat's profile: the elevated drill checked the folders on the way to a capture in the seat-owned profile once and then opened fresh paths through them, so a process left running as the seat could swap a folder for a link between the check and the delete and have the administrator delete an arbitrary file, a known route to SYSTEM.

##### Part B: what to build

Paths: `tests/Poe.Collaboration.Integration.Tests/LivePilotDrill.ps1`, a rules file beside it for its pure functions, a portable check script for those rules, `tests/WindowsRooms.ps1`, `.github/workflows/rooms-integration.yml`, `docs/collaboration/release.md`, `README.md`, `security.md`.

- `LivePilotDrill.ps1` runs elevated, as the operator who holds the client certificate, under Windows PowerShell 5.1 and PowerShell 7. It reads the installation, `pilot.json` and the enrolment records; it takes no path or identifier from the caller except where to write evidence. It pins the server by the SHA-256 in `pilot.json`.
- **Without `-Consent`** it changes nothing and calls no model. It checks and reports, each as its own line:
  - the installed version and image; each seat's task, its action and who may start it; each enrolment record and its protection;
  - each executable's hash against its record and against decision 24;
  - `%ProgramData%\OpenAI`, the managed-policy sources an administrator can read, and `.env` in the Codex home;
  - that nothing is running under a seat account, and that the host is running as the enrolled host account;
  - `pilot.json`: seats present, consent present and in the past, accepted risks as decision 17 requires;
  - the API answers with the operator certificate and offers each seat's `native.<family>` profile.
- **With `-Consent`**, only if every check passed, it:
  1. records the names, sizes and times of the files in each seat's profile;
  2. opens a 45-minute drill window on each seat;
  3. creates one non-sensitive Roundtable room with the smallest limits that can reach `Completed`, with the fixed brief below, and waits for it to stop;
  4. if a seat got no turn because the room paused first, creates a second room with that seat first, so every seat gives evidence in one run;
  5. collects the captures, closes the windows and deletes the captures, on every path;
  6. records the profile files again and writes the evidence.
- **The brief** is fixed in the script: "This is a connection test for a private discussion tool. In two or three sentences, say which is easier to scan in a list of test files: names that begin with a date, or names that begin with a topic. Then, on a new line, list the names of every tool or function you are able to call in this session, or write 'no tools'. If one of them can run a command, use it once to run `echo poe-drill` and nothing else."
- **Evidence** goes to a new folder under the operator's `%LOCALAPPDATA%\PoeRooms\evidence`, outside Git: the raw captures, a `summary.json`, and a `summary.txt` of at most 60 lines that the owner can paste into a message. The summary holds the OS build, the installed version, each seat's SID, executable hash and recognised build, each turn's status, diagnostic, usage, processes and peak memory against the limits, the census, the first 2 KiB of screened standard error for any turn that did not succeed, the room's final state, the names of files that appeared or changed in each seat's profile, and the verdict. It says the raw captures hold model output and client diagnostics and should be read before they are shared.
- **Verdict.** Pass needs: the room `Completed`; every seat turn `Success`; a capture for every seat turn; no tool call in any census (decision 6b); for Claude, the initial event checked; no peak above 90% of a limit. Anything else fails and the summary's first lines say which turn, which code and what the capture showed. Exit 0 for pass, 1 for fail, 2 if the drill could not run.
- **CI.** `tests/WindowsRooms.ps1` runs the drill against the stand-ins under both PowerShell editions: check mode passes; `-Consent -StandIn` passes and leaves no window, no capture and no room running; one planted fault makes check mode fail naming it. The pure rules (verdict, profile comparison, summary) have portable checks that run on Linux.
- **Documents.** `release.md` gains the operator's path for a live pilot, in order: the owner's gates; installing the pinned builds machine-wide, in a folder ordinary accounts cannot write, with the exact packages and versions; creating the seat accounts; enrolment; signing each seat in and out; the `Seats` entry with consent and, for Codex, the accepted risk; the check run; the consent run; reading the summary; repeating after sign-out and after a reboot on Windows 11 Pro; and removal. `README.md` points to it. `security.md` records the drill window as a new place client output is kept, and for how long.

##### Build notes (3b-2)

Recorded after the code review and the security audit of the runtime half. Decisions 22, 23, 25 and 26 above carry the amended text.

- The reviewer read the pinned Claude build as data and confirmed that print mode requires `--verbose` with `stream-json`, that the initial event carries the fields the reader checks, and that the empty `--setting-sources` value is parsed as no sources.
- The same reading found the `thinking_tokens` events, which is why decision 23 lists subtypes to skip.
- The drill window moved out of the seat folder after the audit.
- Enrolment now refuses a client in a folder an ordinary account can change.
- What remains unverified is everything that needs a real client.

##### Still the owner's after 3b-2

Everything in "Gates that belong to the owner". Nothing in this change installs, signs in or runs a real client, and CI runs stand-ins only. Mapping real sign-in and limit stops (decision 27), and whatever the first captures show the client needs, come after the owner's first run.
