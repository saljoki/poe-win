# Antigravity as a Rooms participant (C17C)

[Issue #115](https://github.com/saljoki/poe-win/issues/115) · [Master epic #32](https://github.com/saljoki/poe-win/issues/32) · builder Claude, reviewer Codex.

This package makes the official Antigravity CLI a Rooms participant alongside Claude and Codex, under the owner's existing Google AI subscription. **The live route is off.** The owner has decided the permission question (below). The route stays off until the owner's plan and billing settings are verified, a client version is verified, and C28 and the seat runtime (C27) have passed review. What is here runs offline against synthetic CLI output and cannot reach Google.

## Status

| Item | State |
| --- | --- |
| Offline adapter, transcript and invocation (`src/Poe.Providers.Google`) | Done; 493 checks in `tests/Poe.Providers.Google.Tests` (204 before the acceptance tooling, 130 before the enrollment follow-up) |
| One protocol implementation | **Done in the stacked PR:** the overnight adapter (`PoeWin.AntigravityCli`) uses `AntigravityStream` and `AntigravityInvocation`. The parity suite runs both hosts on 60 scenarios |
| Permission for this use under the Antigravity terms | **Owner decision, 2026-12-07: permitted for personal use** (below) |
| Owner's plan, login method and credit settings | Not verified; needs the operator at enrollment |
| Operator pin tooling (`AntigravityPinCandidate`) | **Done.** Inspects an installed `agy.exe` and produces a candidate for review: path, SHA-256, SHA-512, version, match with Google's updater manifest, Authenticode signer. It never produces a pin (below, Client pin) |
| Enrollment tooling (`AntigravityEnrollmentCheck`) | **Done.** A read-only check of the seat profile, effective credit settings, account environment and tool restrictions, and a draft record from the operator's attestations (below, Enrollment check) |
| Billing attestation | **Mechanism done; none reviewed.** What the client cannot prove (plan, sign-in method, AI Credit Overages) is the operator's attestation in the enrollment record, and counts only once a reviewer binds that exact record's SHA-256 in `AntigravityApprovals.Current.EnrollmentRecordSha256` (null) |
| Usage-limit hold | **Done.** After a usage-limit stop the seat launches nothing, in any room, until the host releases it after the quota resets |
| Client pinning (`AntigravityClientPin`) | **Mechanism done; no pin yet.** A pin holds `agy --version`, the SHA-256 of `agy.exe` and the SHA-512 from Google's CLI auto-updater manifest. The executable is checked against it before every launch, so a background self-update fails closed until re-verified. `Pinned` stays null until an operator verifies an install and the pin is reviewed |
| Enrollment record (`AntigravityEnrollmentRecord`) | **Done.** The operator's evidence (owner decision, plan, login method, `useG1Credits`, credit overages, client identity, C28/C27 approvals, pilot) in a strict 4 KiB operator file, dated between the owner's decision and now. The decision and each approval must equal the host-owned reference for its own role (`AntigravityApprovals`, changed only by a reviewed commit; no C27 runtime approval yet, so containment stays off). Two separate results: `EvaluatePilot` gives `AntigravityPilotEligibility` (its own type) for the one operator pilot, only while no pilot evidence exists; `EvaluateRoutine` gives `AntigravityRoutineEnrollment`, the only thing `ForWindowsSeat` takes, and needs a pilot that reported the pinned model, ran between the record and now, and spent no credits. Both grants have private constructors and come only from evaluating a record, so the composition root (a friend assembly) cannot build either, and nothing it can read from pilot eligibility is accepted by the routine factory. `AntigravityEnrollment` is only a read-only view of the items; no seat factory accepts one |
| Per-launch seam for C27 (`AntigravityLaunch.Prepare`) | **Done.** Pin, then profile, then a fresh empty turn directory; returns a disposable plan or a refusal code. The plan holds the checked executable open (write and delete sharing denied, enforced on Windows) until disposed. `Confirm()` repeats every check (executable, profile, empty turn directory) immediately before process creation and never succeeds after disposal; `ApplyEnvironment` sets the child's profile variables to the checked home and refuses after disposal |
| Seat runtime and host wiring (C27), policy (C28), 3+ participant rooms (C26/C13) | C28 approved at `c676935` (#136). C27 has a contained launcher for the [drill's stand-in only](windows-runtime.md#grok-and-antigravity-seats-114-164); the Alpha host runs that stand-in in a [three-provider room](alpha-host.md#native-seat-composition), in tests only. Host wiring for a real client is not started: the exact interface is below (C27 interface) and on [#126](https://github.com/saljoki/poe-win/issues/126) |
| Operator pilot | Not run. Runbook below (Pilot runbook) |
| Gemini Developer API | Not implemented. A separate route that needs owner approval, a credential and a budget |

## First-party evidence (checked 2026-12-07)

**Terms.** The [Antigravity terms](https://antigravity.google/terms), Section 6:

- **Permitted:** running the unmodified harness through supported interfaces, explicitly including headless use of the CLI and calling it as a tool or subagent from another harness. Wrapping it in a third-party interface is also permitted.
- **Prohibited:**
  - using its credentials outside the official runtime;
  - modifying or bypassing the runtime;
  - repurposing the harness as a raw model proxy for an external agent loop or inference backend;
  - sharing, pooling or reselling an individual entitlement.
- **Enforcement:** suspension of Antigravity access, with an appeal path.
- **Business accounts:** an administrator's terms apply.
- **Interactions:**
  - Google records them and uses them to improve its products and models.
  - People at Google may review them.
  - An opt-out exists, but Google still uses the data to provide the service.

**Headless protocol.** The [headless reference](https://antigravity.google/docs/cli/headless/) covers:

- **Authentication:** cached credentials from an earlier interactive sign-in. It describes no API-key method. Without credentials the run exits with "authentication required".
- **Formats:** `stream-json` input and output.
- **Resuming:** `--continue` / `--conversation`, which this adapter never passes.
- **Events:**
  - `init`: `cwd`, `tools`, `permission_mode`, and `model` when overridden;
  - `step_update`: `step_type`, `tool_name`, `tool_info`, `subagent_info`, `usage`;
  - `result`: `status`, `response`, `error`, `usage` with input, output, thinking, cache-read and total tokens, cumulative for the session.
- **Exit codes:** 0, 1 and 2.
- **Undocumented flags:** the page documents neither `--settings` nor `--disable-slash-commands`. The overnight vector uses both, and its `provider-check` is how an install confirms that the CLI accepts them.

**Billing routes.** From [Settings](https://antigravity.google/docs/settings), [Plans](https://antigravity.google/docs/plans/), [CLI AI credits](https://antigravity.google/docs/cli/credits) and [Pay As You Go](https://antigravity.google/docs/pay-as-you-go/):

| Route | What it does | How this package refuses it |
| --- | --- | --- |
| `useG1Credits` (CLI setting, default off) | Spends purchased AI credits after the plan quota runs out | `--settings` sets it to false. The profile check refuses the profile if it holds any other value. |
| "AI Credit Overages" (account setting, Never/Always) | The app's overage choice. It is not the CLI's setting | Not readable offline. The operator verifies it at enrollment (`NoPaidRouteVerified`) |
| Pay As You Go: a Google Cloud project chosen at **login** | Bills every token to a Cloud billing account | Not visible in `settings.json`. The operator verifies the login method at enrollment (`SubscriptionLoginVerified`) |
| `modelProvider: "gemini"` with `GEMINI_API_KEY` | Gemini API key billing | The profile check refuses `modelProvider`. The environment allow-list drops `GEMINI_API_KEY` and `GOOGLE_API_KEY` |
| `gcp`, `customModelsConfig` settings | Cloud and custom model routes | Refused by the profile check (deny by default) |
| `GOOGLE_APPLICATION_CREDENTIALS`, `GOOGLE_CLOUD_PROJECT`, `GEMINI_HOME` | Cloud credentials and project; a moved configuration and credential scope | Dropped by the environment allow-list |
| Workspace accounts | No Antigravity plan | The operator uses a personal plan |

A usage-limit stop returns `UsageLimited` once, from a single launch. Nothing retries it through another route. The seat then holds (below, Billing safeguards).

## Billing safeguards (fail closed)

First-party sources, rechecked 2026-12-08:
- [Plans](https://antigravity.google/docs/plans/): Pro and Ultra may spend purchased or promotional AI credits above the baseline quota, "consumed at standard Gemini Enterprise consumption pricing". Once a model's baseline quota runs out, credit use "is controlled by the AI Credit Overages user setting": **Never** waits for the quota to refresh, **Always** spends credits. Quota usage is shown on the app's Settings page.
- [CLI AI credits](https://antigravity.google/docs/cli/credits): the CLI's own switch is `useG1Credits` in `settings.json` (or "Use AI Credits" in `/config`); off restricts fallback billing. The statusline shows the credit balance, `/credits` opens credit usage and `/usage` shows per-model quotas.
- [Settings](https://antigravity.google/docs/settings): `useG1Credits` is off by default; `modelProvider: "gemini"` sends requests to the Gemini API with `GEMINI_API_KEY`; `gcp` is saved by the "Use a Google Cloud project" sign-in; `customModelsConfig` applies only with an API key. No managed or system settings file is documented.
- [Installation and auth](https://antigravity.google/docs/cli/install): sign-in is the personal Google account (browser OAuth), a Google Cloud project (Gemini Enterprise or pay as you go), a Gemini API key, or ADC (`AGY_ADC_AUTH=true`); credentials live in the OS keyring (Windows Credential Manager). Variables it names: `GEMINI_API_KEY`, `GOOGLE_GEMINI_BASE_URL`, `AGY_ADC_AUTH`, `GOOGLE_CLOUD_QUOTA_PROJECT`, `GOOGLE_CLOUD_LOCATION`, `GOOGLE_GENAI_USE_VERTEXAI`, `GOOGLE_GENAI_USE_ENTERPRISE`, `GOOGLE_CLOUD_PROJECT`.

What the client can prove, and what it cannot:

| Item | Proof | If not proven |
| --- | --- | --- |
| CLI credit fallback (`useG1Credits`) | Read from the profile before every turn and forced false on the command line | The profile check refuses the launch |
| API-key, Cloud project, custom model, ADC routes in settings | Deny-by-default profile check (`gcp`, `modelProvider`, `customModelsConfig`, `enableAdc`) | Refused |
| API-key, ADC, endpoint and project variables | Dropped from every child; the enrollment check fails while the seat account defines any | Refused |
| Account **AI Credit Overages** | Not readable offline (an account setting) | Operator attestation `creditOverages: "never"`, reviewed |
| Sign-in method (personal Google account, not a Cloud project) | Not readable (the keyring is never read); a `gcp` entry disproves it | Operator attestation `loginMethod: "google-account"`, reviewed |
| Plan (Pro or Ultra, personal) | Not readable | Operator attestation, reviewed |
| Remaining quota and credit balance | Not readable without starting the CLI; the turn's own `usage` is reported only when it reconciles | **Unknown** stays unknown: never assumed to be zero or plenty |

**Reviewed attestation.** The enrollment record is the operator's attestation. `NoPaidRouteVerified` is true only when the exact bytes parsed from the operator file hash to `AntigravityApprovals.Current.EnrollmentRecordSha256`, set by a reviewed commit after a reviewer has compared the record with the operator's evidence (screenshots of the account's Plan and AI Credit Overages pages, the enrollment check output). A record changed in code after parsing, or built in code, is never the reviewed one. Adding pilot evidence changes the digest, so routine use needs a second review, and that review closes pilot eligibility at the same time.

**Usage-limit hold.** The seat factories require the host's durable store (`IAntigravityUsageHold`: `Read()`, `TryBegin(owner, launch)`, `End(launch, usageLimited)`); there is no default for the native route, and only the fixture route keeps it in memory. Every launch is admitted by `TryBegin`, which in one store transaction refuses while a hold or another owner's unended launch is recorded, and otherwise records the launch as begun, before anything starts; after admission, cancellation and the deadline are checked again and the timeout is built from the time remaining then. A launch is recorded as ended once its ending is certain; a usage-limit stop's end also records the hold, even when the turn was cancelled or its deadline passed first (the caller then still gets `Cancelled` or `TimedOut`). An `Unknown` turn, or a launcher that throws, may have left the client running: that launch stays unended and holds the seat, as it does for Claude and Codex. If `TryBegin` refuses or fails nothing is launched; a failure also latches the adapter (the hold check, `TryBegin`, `End`, and every read and write of the local latch run under one lock per adapter — the provider call does not — so admission and a failed `End` are always ordered, so a concurrent turn can never be admitted after another turn's admission became uncertain; admitted turns still run concurrently), because the store may have committed the admission and lost only its acknowledgement (a reconstructed adapter then sees that unended launch as foreign) (`antigravity.usage-hold-unavailable`). While the store records a hold, or a launch that is not one of this adapter's own in flight (an earlier adapter's launch whose end was never recorded: a failed write or a crash), or cannot be read, every turn in every room returns `UsageLimited` (`antigravity.usage-hold`) without launching and `HealthAsync` reports `UsageLimited`. A failed `End` also latches the current instance. So a hold that could not be recorded keeps the seat blocked across reconstruction and restart. Only the host clears the hold and unended launches, after the operator has reviewed them and the plan's quota has reset. A sign-in stop does not hold.

## Permission: owner decision

A Rooms turn sends the room's context, rendered by the same `RoomPrompt` as Claude and Codex, to the unmodified CLI in headless mode with every tool denied, then returns its answer to the room. That fits "calling it as a tool or subagent from another harness". It can also be read as using the harness as "a raw model proxy for an external agent loop", because tools are off and Poe's engine drives the discussion. The terms do not define either phrase.

**Decision (owner, 2026-12-07):** the use is permitted for the owner's personal use. It is treated like the existing Claude Code and Codex subscription CLIs in Rooms and overnight: one person's own subscription, used by their own local orchestration, with the unmodified official client.

**Scope of the decision:**
- It covers the owner's personal account only. It does not cover sharing the seat, other users' rooms or a business account, which falls under an administrator's terms.
- It also covers the merged overnight author and reviewer.

**Residual risk, accepted by the owner:**
- Google's §6 wording is specific to Antigravity and has no exact counterpart in the Anthropic or OpenAI terms.
- Google could read the use differently. The stated consequence is suspension of Antigravity access, with an appeal path and no effect on the wider Google account.

At enrollment, `PermissionEstablished` records this decision. Written word from Google ([antigravity-support@google.com](mailto:antigravity-support@google.com)) remains optional supporting evidence.

## One implementation for overnight and Rooms

Both hosts use the same code:

| Piece | Where it lives | Overnight (`PoeWin.AntigravityCli`) | Rooms |
| --- | --- | --- | --- |
| Profile and workspace checks | `src/PoeWin/AntigravityProfile.cs`, `OperatorFile.cs` | Compiled in | Compiled in through linked files |
| Model, `--settings` document, vector, environment allow-list, stdin event | `AntigravityInvocation` | Used directly | Used directly |
| Stream reader and stop classification | `AntigravityStream` | Wrapped: a setup stop defers the provider and keeps the spec's attempts; sign-in and quota stops defer; a turn stop fails the turn | `AntigravityTranscript` maps it to a v1 `TurnResult` |

Each host has only its own outcome mapping:

| Situation | Overnight | Rooms |
| --- | --- | --- |
| Session started, no result | Failed turn (`InvalidDataException`) | `Unknown` |
| Answer over 16 KiB | Allowed up to 8 MiB | Contract limit applies |
| Output bound | 64 MiB | 1 MiB |

Rules that now apply to both:
- `init` must list no tools.
- A session that started and ended without a result is never a provider stop, whatever stderr says, because it may already have run.
- A sign-in or quota stop that the result reports decides, also when more output follows it. Overnight, that defers the provider instead of failing the attempt.
- A last line that was cut off says nothing. Overnight, that changes only the reason of the setup stop or failed turn.

The overnight suite (`tests/PoeWin.Tests`) covers the first two rules. Its checks for them fail against the earlier overnight reader. The parity scenarios cover the other two.

**Parity:** `tests/Poe.Providers.Google.Tests` runs the overnight adapter, through reflection, against a stub CLI that accepts only the shared vector. The Rooms transcript must agree on all 60 scenarios.

**Compiled, not copied, in this package's own namespace.** `AntigravityProfile.cs` and `OperatorFile.cs` are the overnight sources, compiled into `Poe.Providers.Google.Reused` by a build step that rewrites only the file-scoped `namespace PoeWin;` line (the build fails unless each file declares exactly that line once). This package therefore defines no internal `PoeWin.*` type, so the C27 composition root can reference it together with the Grok package, or compile the overnight files itself, without CS0433/CS0436.

**Overnight regression guard.** Apart from the rules above, the overnight path is unchanged. The suite pins the shared vector, `--settings` document, stdin event and environment allow-list byte for byte as on `main` at `a35bc5c`, checks that the overnight assembly still defines its own `PoeWin.AntigravityProfile` and `PoeWin.OperatorFile`, and runs the overnight and reused profile checks on the same profiles (clean, credits on, Cloud project, ADC on and off, hooks, legacy settings, skills), which must decide identically.

## The turn

- **Invocation (`AntigravityInvocation`):**
  - Vector: `--input-format stream-json --output-format stream-json --disable-slash-commands --model gemini-4-neon-high --settings {…}`.
  - Settings: `agentMode ""` (the approval-required default), `toolPermission strict`, `allowNonWorkspaceAccess false`, `useG1Credits false`, `historySize 0`.
  - Denied: `command`, `unsandboxed`, `read_file`, `write_file`, `read_url`, `execute_url` and `mcp`.
  - Never passed: `--continue`, `--conversation`, `--agent`, `--dangerously-skip-permissions`.
  - Stdin: one user event, then closed.
  - Environment: only the profile paths, OS paths and locale.
- **Before launch:** `CheckProfile(home, workspace)` runs the overnight profile and workspace checks. It refuses with a fixed code that names the refused entry when that name is plain.
- **Transcript (`AntigravityTranscript.CaptureAsync`):** stdout is bounded to 1 MiB. stderr is kept only as a 4 KiB tail, searched for sign-in and quota text, and never returned. Outcomes:

| CLI behaviour | TurnResult |
| --- | --- |
| `init` confirms the pinned model, the turn directory and `strict`; text-only steps; `SUCCESS` with a non-empty answer within 16 KiB; exit 0 | Success, with usage when `total_tokens` reconciles the counters, otherwise null |
| Sign-in or quota stop in the result, whatever follows it | AuthRequired / UsageLimited |
| Sign-in or quota stop on stderr, when no session has started, or beside a failed result or a non-zero exit after a result | AuthRequired / UsageLimited |
| Mismatch before init (model, directory, permissions, a tool list that is missing, malformed or not empty, malformed output, non-UTF-8, unknown event, no result) | Failed `antigravity.setup.*`. Nothing reached the model |
| Tool, subagent or tool-info activity after init | Failed `provider.tool_call`, whatever stderr says. The CLI is ended there and nothing after it is read. If it was at its quota, the next turn meets that and holds the seat then. Nothing is paid for, because paid credits are switched off at launch |
| Malformed output or extra data after the result, whatever stderr says; any other error result, or a non-zero exit after a result | Failed `antigravity.turn.*` |
| A last line without its newline | It counts if it is a complete record. If it cannot be read, it was cut off, and the turn ends as if it had not been written. After a result it is extra data like any other |
| Session started, no result (whatever stderr says) | **Unknown** `antigravity.no-result` |

Diagnostic codes are fixed strings. Neither the CLI's error text nor its native conversation ID reaches the result. The public `AntigravityReading` keeps the error text internal: it can be classified, but it is not a public member and is not in `ToString`. A stop carries only a fixed code.

A turn that is cancelled or runs out of time is still read to its end. The launcher ends the CLI at once, which ends both pipes, and the transcript reads what they still hold, whether or not it had been read before the stop. The table above is then applied once, to all of it. Two results are returned. After `UsageLimited` the adapter records the hold. After `Unknown` it leaves the launch unended, so the seat stays held until the operator has recovered it. Anything else ends as cancelled. So does a turn that the CLI had not ended itself: when it still ran, had reported no result, and its output was neither broken nor seen to end before the stop, the session could have gone on, whatever stderr says. A line that only the stop cut short does not count as broken. An answer from a CLI that had not exited is no quota stop either. The launcher bounds the wait: a process whose end it cannot establish is Unknown (`runtime.cleanup_unverified`), as for the other seats.

- **Usage.** The reference does not say whether input includes cache reads or whether output includes thinking. Its own streaming example includes both: input 10,418 plus output 589 gives total 11,007, with thinking 551 and cache-read 8,113 already counted. So each way of counting is tried against `total_tokens`, and usage is reported only when every reading that reconciles gives the same result. The contract's input includes cache reads, and thinking counts as output. That example gives input 10,418 and output 589. A reading that counts thinking inside output needs thinking no larger than output, and one that counts cache reads inside input needs cache-read no larger than input. A counter that is present but invalid makes usage unknown, and a missing optional counter is zero. A failed result reports its usage whether or not it carries an error detail.

## Adapter (`AntigravityAdapter`)

- **No fixed role.** The room assigns a role per turn, and the prompt carries it as data. Each turn is a fresh session.
- **Turns accepted:** v1 Roundtable turns only, text only. Requests for tools, streaming, another mode or another agent are refused.
- **Room policy:** each room must be marked non-sensitive and approved for export to this provider. A room message holding a credential is refused by the shared prompt renderer before anything reaches the CLI.
- **Routes:**
  - **Public constructor:** the fixture route only.
  - **`ForWindowsSeat` (internal, for C27):** always the native route; it takes no route argument, so a seat launcher cannot be paired with the fixture route. Any other route and profile pairing is refused as `provider.unsupported`. It takes only an `AntigravityRoutineEnrollment` from `EvaluateRoutine`, never pilot eligibility or an `AntigravityEnrollment`, and requires every item: permission established, subscription login verified, no paid route, a verified client version matching the adapter's, and containment verified. Until then it reports the first missing item and is discovered disabled. `VerifiedClientVersion` is null, so no configuration alone can enable it.
  - **Gemini API:** not a route of this adapter. It belongs to a separate package with owner approval, an API credential and a budget.
- **Stops and deadlines:**
  - A usage-limit or sign-in stop comes back from one launch, with no retry.
  - Cancellation returns Cancelled and the deadline returns TimedOut; both apply before launch and in flight.
  - An Unknown from the launcher is kept even if cancellation fired meanwhile.

## C27 interface

Everything C27 calls is in `Poe.Providers.Google`. `Poe.Runtime.Windows.Collaboration` is a friend assembly, so it reaches the `internal` members named here. It must not call any other internal member: the overloads that take a pin or approval references exist only for the offline checks, which include the disposable seat drill.

1. **Feature code.** Off by default. While it is off, no Antigravity registration exists and none of the calls below is made, except the operator commands (item 7), which only a person runs.
2. **Evidence**, once per host start and again before each pilot or routine seat is built:
   - `var record = AntigravityEnrollmentRecord.Load(<protected operator path>);`, a strict parse of at most 4 KiB through the regular-file reader;
   - routine use: `AntigravityRoutineEnrollment routine = record.EvaluateRoutine(trustedUtcNow);` (check `routine.Permitted`);
   - the one pilot: `AntigravityPilotEligibility pilot = record.EvaluatePilot(trustedUtcNow);` (check `pilot.Eligible`);
   - both calls use the compiled-in `AntigravityClientPin.Pinned` and `AntigravityApprovals.Current`. C27 never constructs, modifies or serialises a record, and never supplies a pin or approvals.
3. **Registration.** An `AgentRegistration` with:
   - its own agent and provider identity;
   - `ExecutionProfile = AntigravityAdapter.NativeProfile` (`native.antigravity`);
   - `ModelId = AntigravityInvocation.Model`;
   - `Capabilities = [StructuredResponse]`;
   - `PolicyStatus` from C28;
   - `Enabled = true` only when the feature code is on. Discovery still reports it disabled until every gate passes.
4. **Adapter**, `IProviderAdapter`:
   - routine: `AntigravityAdapter.ForWindowsSeat(registration, routine, roomPolicy, launcher, clock, usageHold)`;
   - pilot: `AntigravityAdapter.ForPilotSeat(registration, pilot, pilotRoomId, roomPolicy, launcher, clock, usageHold)`. Record the pilot grant durably and consume it once;
   - `roomPolicy` is `Func<Guid, AntigravityRoomPolicy?>` from C28's room classification. Return null for any room that is not non-sensitive and approved for export to Google;
   - `usageHold` is the seat's `IAntigravityUsageHold`, backed by durable host storage that survives restarts (required; null is refused).
5. **Launcher** (`ITurnLauncher`), for each turn:
   1. Create a fresh, empty turn directory under the seat account's protected ACLs.
   2. Call `using var plan = AntigravityLaunch.Prepare(executable, seatHome, turnDirectory, RoomPrompt.Render(request), out var refusal);`. On null, return `Denied` with `refusal` as the diagnostic code and launch nothing.
   3. Build `ProcessStartInfo(plan.Executable)` with `plan.Arguments`, `plan.WorkingDirectory` and redirected stdio. Call `plan.ApplyEnvironment(start.Environment)`.
   4. Call `plan.Confirm()` immediately before `Process.Start`. A non-null result refuses as in step 2.
   5. Start the process, write `plan.StdinLine` and a newline, close stdin, then dispose the plan.
   6. Return `await AntigravityTranscript.CaptureAsync(stdout, stderr, exit, turnDirectory, cancellation)`. `exit` is the CLI's own exit code. When the turn is stopped, look at the process once more, end its tree at once, and give null if it still ran: the capture ends only when the pipes and `exit` do.
   7. Clean up the process tree. Return `Unknown` (`runtime.cleanup_unverified`) when you cannot establish that the process ended.
6. **Usage hold store (required).** Implement `IAntigravityUsageHold` over durable storage outside any restorable volume: `TryBegin` must decide and record atomically (one transaction) and `End` must be durable, each before returning, throwing otherwise; `Read` returns the hold and every launch begun but not ended, and throws if it cannot read them. At start-up, unended launches from an earlier process stay in the store and keep the seat held: show them to the operator, and clear them (with the hold) only on the operator's explicit recovery after the plan's quota has reset.
7. **Operator commands** (read-only), mounted as `PoeWin.exe rooms-provider antigravity <command>`. The public `AntigravityOperatorCommands.Run(args, output, error)` holds the arguments, messages and exit codes, and calls:
   - `AntigravityPinCandidate.Inspect(path, versionOutput, manifestBytes, now).ToJson()`;
   - `AntigravityEnrollmentCheck.Inspect(seatHome, seatAccountVariables).ToJson()`;
   - `AntigravityEnrollmentCheck.DraftRecord(...)`;
   - `AntigravityEnrollmentRecord.Load(path).Sha256`.
8. **Executable path.** Pass the executable as a fully qualified, canonical path with no junction or symlink anywhere above it (for example `C:\Users\<seat>\AppData\Local\agy\bin\agy.exe`). The pin check, `Prepare` and `Confirm()` refuse anything else with `antigravity.client-path`, and re-check the route after opening the file; launch exactly `plan.Executable`.
9. **Reviewed constants** change only in reviewed commits in this package: `AntigravityClientPin.Pinned`, `AntigravityApprovals.Current` (`RuntimeReview` after C27's seat review, then `EnrollmentRecordSha256`).

Other packages:
- **C28 (policy):** the provider terms and entitlement gate; non-sensitive rooms only; no paid fallback.
- **C26/C13 (contracts and registry):**
  - v1 rooms have exactly two participants. Alpha Rooms take two or three. The three-peer check here drives the adapters directly over one shared context; the integration checks (`--alpha-host`) run three providers through the Alpha host.
  - A capability/model descriptor waits for v2.
  - Antigravity registers as its own provider identity with the pinned model and no fixed role.

## Operator runbook

Run these commands from the installed `PoeWin.exe`. They need no checkout and no .NET SDK. None of them starts the CLI, opens a credential or changes a file. The reviewed pin and approvals are compiled into the exe: after a PR changes one, install a build of that `main` before the next step.

In an administrator's window, print where it is installed. The seat account may run that file but cannot read `state`:

```powershell
$version = [IO.File]::ReadAllText('C:\Program Files\PoeWin\state\version')
"C:\Program Files\PoeWin\$version\PoeWin.exe"
```

In each window you use, set `$poe` to that path, and set it again after you install another build: the old version folder stays, with the old pin and approvals. Then run:

```powershell
& $poe rooms-provider antigravity <command> …
```

`enrollment-check` and `draft-record` run **as the seat account**, because they examine the profile and the variables of the account that runs them:
- Sign in as that account, or open its window with `runas /user:<seat> powershell`. Do not add `/env`: it carries your own variables into the window, and the commands refuse them.
- A `runas` window starts in a folder that the account cannot write to. Change to its profile directory first.
- Type the seat's profile directory in full, for example `C:\Users\<seat>`. The commands refuse a directory that is not the running account's own. Do not type `$env:USERPROFILE`: in the administrator's window it names the administrator's directory, which the commands would accept and could report as clean.
- Both commands print the directory they examine on standard error. Check that it is the seat's, and leave that line out of the PR: it holds the account's name.

`pin-candidate` and `record-sha256` can run as the administrator. A file name without a folder is looked for in the window's current folder.

| Exit code | Meaning |
| --- | --- |
| 0 | Done: the candidate is ready for review, no finding failed, or the record or digest was printed |
| 1 | Refused or failed. The JSON gives the fixed codes. If there is no JSON, one short line gives the reason, without a path or content |
| 2 | Wrong arguments. The usage is printed and nothing is read |

### 1. Dedicated account and official sign-in

1. Create a dedicated local Windows account for the seat. No other user's files, keys or repositories belong in it.
2. Confirm that the account's environment (System Properties > Environment Variables, user and system) defines none of the following:
   - `GEMINI_*`, `GOOGLE_*`, `AGY_*` or `ANTIGRAVITY_*`;
   - `HTTP_PROXY`, `HTTPS_PROXY` or `ALL_PROXY`.
3. Install the official CLI as that account from Google's [installation page](https://antigravity.google/docs/cli/install), from the **stable release channel only** (no preview or nightly builds). The pin candidate must match Google's stable updater manifest (`windows_amd64.json`).
4. Sign in interactively with `agy`, choosing the **personal Google account** browser sign-in. Do not choose "Use a Google Cloud project", an API key or ADC. Do not copy tokens or keyring entries from anywhere else.
5. In the account's Antigravity app or web settings, set **Models > AI Credit Overages** to **Never**.
6. Leave **Use AI Credits** (`useG1Credits`) off.
7. Keep screenshots of the plan page and the overages setting. They hold no credential: crop out the e-mail address if you prefer.

### 2. Pin candidate

1. As the seat account, run `agy --version > version.txt`.
2. Save Google's updater manifest for Windows x64 (`…/manifests/windows_amd64.json`, the file the CLI's updater reads) as `manifest.json`.
3. Run `pin-candidate <full path to agy.exe> version.txt manifest.json`. The exit code is 0 only when the candidate is ready for review.

The candidate refuses with a fixed code in each of these cases:
- the path is relative, not canonical, on a network share or reached through a link;
- the file is missing, in use, closed to your account or not a regular file;
- the file is empty;
- the version output is not exactly one version;
- the manifest is malformed, or its version or SHA-512 does not match;
- the Authenticode signature is missing or does not verify (checked offline);
- the signer is not **Google LLC**.

The signer, its subject and thumbprint, and whether the signature is timestamped are read from the same WinVerifyTrust verification, of the same held handle whose hashes the candidate records, before that verification is closed. The timestamp is recorded for the reviewer, not required: Google publishes no signing policy for agy.exe.

Google's pages do not name the signer. A third-party analysis ([Origin](https://www.originhq.com/research/a-morning-reversing-antigravity)) reports a valid Google LLC signature and describes the manifest as `{version, url, sha512}`. Both are for the reviewer to confirm on the real file. If the manifest's SHA-512 turns out to cover an installer or archive rather than `agy.exe`, every candidate is refused and the route stays off until this package is changed in a reviewed PR.

Open a PR in this package that sets `AntigravityClientPin.Pinned` to the candidate's `pinSource` line, with the candidate JSON in the body. The JSON holds the full path of the executable, and so the seat account's name. You may blank that path in the PR: the pin does not use it. The reviewer re-checks the hashes against the manifest and the signer. The pin is effective only once that PR merges and a build that contains it is installed. Nothing reads a candidate at runtime.

The CLI updates itself in the background. After any update, the launch check refuses with `antigravity.client-unrecognised` until this step is repeated.

### 3. Enrollment check and record

1. Install a build that contains the pin. As the seat account, run `enrollment-check <seat profile directory>`. Every finding must be `pass` or `attest`.

   | Finding | Meaning |
   | --- | --- |
   | `client.pin` | A reviewed pin is compiled into this build. The installed `agy.exe` is not examined here: every launch checks it against the pin |
   | `profile.settings` | The deny-by-default profile rules; a failure names the refused entry |
   | `settings.credits` | `useG1Credits` absent or false; no `gcp`, `modelProvider` or `customModelsConfig` |
   | `environment` | Forbidden variable names, never their values |
   | `tools` | Strict permissions and every tool family denied per turn |
   | `billing.plan`, `billing.login-method`, `billing.overages`, `managed-config` | The client cannot prove these, so the operator attests them in the record |

2. Wait until C27's seat runtime review is approved and bound as `AntigravityApprovals.Current.RuntimeReview`, then install a build that contains it. Until then `draft-record` gives no record, because that record could never be accepted.
3. As the seat account, run `draft-record <seat profile directory> google-ai-pro google-account never > record.json` (or `google-ai-ultra`). Use PowerShell 7 (`pwsh`) for this step: Windows PowerShell 5.1 saves `>` output as UTF-16, which the record check refuses.
4. As the administrator, copy that file to the protected operator directory. Do not edit it, except to add the pilot evidence (step 4).
5. Run `record-sha256 <record>` on the copy.
6. Open a PR that sets `AntigravityApprovals.Current.EnrollmentRecordSha256` to that digest. Put the record, the enrollment check output and the screenshots from step 1 in the PR body.
7. The reviewer confirms that the attestations match the evidence. Only then does `EvaluatePilot` report `Eligible`.

### 4. Pilot runbook (disposable, non-sensitive, three agents)

**Preconditions:**
- the reviewed pin, `RuntimeReview` and the record digest are all on `main`;
- the C27 feature code is on for this seat only;
- `EvaluatePilot(now).Eligible` is true.

**Room:**
- a new disposable room, classified non-sensitive and approved for export to Google, with no repository, files or tools;
- participants: Claude, Codex and Antigravity, with roles assigned by the room (for example architect, implementer, reviewer);
- a synthetic brief such as "compare two cache eviction policies for a toy key-value store";
- two rounds.

**Before the first turn,** record in the agy app or CLI:
- the AI credit balance (`/credits` or the statusline);
- the per-model quota (`/usage` or the Settings page);
- the plan page.

**Evidence to capture:**

| Evidence | Source | Proves |
| --- | --- | --- |
| Model identity | `init.model` equals `gemini-4-neon-high` (otherwise the transcript refuses `antigravity.setup.init-model`) and the turn's diagnostic record | The pinned model answered |
| Empty tool list, `strict` permission | `init` (otherwise `antigravity.setup.*`) | Tool-free turn |
| Subscription sign-in | The account page shows the personal plan; no `gcp` entry appeared in `settings.json`; `enrollment-check` still passes afterwards | No Cloud or API route |
| Reported usage | Each turn's `TurnResult.Usage`, or null when it did not reconcile | Usage is reported, never invented |
| No unintended spend | AI credit balance after equals before; quota fell within the plan | Nothing was billed beyond the plan |
| Peer collaboration | Antigravity's second-round prompt holds Claude's and Codex's answers, and all three answered | A native peer, not a fixed role |

**Stop conditions.** Stop the room and turn the feature code off at once if any of these happens:
- the credit balance falls by any amount;
- any turn returns `UsageLimited`. The seat holds: do not release it during the pilot;
- `AuthRequired`;
- any `antigravity.setup.*` or `provider.tool_call` result;
- an `Unknown` result;
- a profile or workspace refusal from `Confirm()`;
- a CLI self-update (`antigravity.client-unrecognised`);
- any prompt for a Cloud project, an API key or a purchase.

**After a clean pilot:**
1. In the record, replace `"pilot":null` with `"pilot":{"runUtc":"…Z","reportedModel":"gemini-4-neon-high","creditsBefore":N,"creditsAfter":N}`. Save it as UTF-8 without a byte order mark. A second `pilot` beside the first is refused.
2. Run `record-sha256`.
3. Open the review PR that replaces the digest.

Once that merges, `EvaluateRoutine` admits routine use, and the old pre-pilot record (with its pilot eligibility) no longer matches.

**Rollback** (any stop, or the owner's decision):
1. Turn the C27 feature code off.
2. Revert the digest (and, if the client is in doubt, the pin) in a reviewed PR. With either one null the route is off whatever the operator file says.
3. Sign the seat account out with `agy` `/logout`, which clears the keyring entry.
4. Delete the disposable room.
5. If any credit was spent, set AI Credit Overages back to Never and raise it on #115 before any further use.

## Tests

`dotnet run --project tests/Poe.Providers.Google.Tests -c Release` (.NET 10; CI discovers it with the other `Poe.*.Tests`). There are 493 checks on Linux (Windows skips the symlink checks and adds the real Authenticode checks):

- parity with the overnight adapter on 60 scenarios, plus the vector and settings;
- Rooms transcript decisions, usage and leak checks;
- invocation, settings and environment;
- profile refusals for every paid setting, MCP and hooks files, and a non-empty turn directory;
- adapter refusals, the native enrollment gates and the Gemini API refusal;
- single-launch stops, the usage-limit hold, cancellation, the deadline and Unknown;
- three peers over one shared context, without a room host;
- client pinning (self-update, manifest hash, links), the enrollment record (every item, pilot credits, strict parsing), the C27 handoff (pilot eligibility can never supply a routine seat, checked over every friend-visible member) and the per-launch plan's order and refusals;
- the executable path (fully qualified, canonical, no linked ancestor; relative, non-canonical and linked paths refused), the build step's namespace guard run through MSBuild on bad input, case-insensitive variable names, the record and manifest size bounds;
- the reviewed-pin mechanism (no public call takes a pin or approvals, the pin and approvals types' own members included), the operator pin candidate, real Authenticode on Windows, the enrollment check and draft record, the reviewed billing attestation, and the overnight regression guard;
- the operator commands: arguments, exit codes, unusable files, another account's profile or variables, a build without both reviews, and that nothing is changed, no value or credential is printed, and no one-line failure message holds a path. A candidate that is ready for review is shown with a synthetic signature only: the real one can be shown only on Windows, with Google's build.

`tests/Poe.Collaboration.Integration.Tests` checks the same commands through `PoeWin`. To try a change to them without publishing the exe, add `-- <command> …` to the command above.

No account, credential, network or real CLI is used.
