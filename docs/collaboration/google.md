# Antigravity as a Rooms participant (C17C)

[Issue #115](https://github.com/saljoki/poe-win/issues/115) · [Master epic #32](https://github.com/saljoki/poe-win/issues/32) · builder Claude, reviewer Codex.

This package makes the official Antigravity CLI a Rooms participant alongside Claude and Codex, under the owner's existing Google AI subscription. **The live route is off.** The owner has decided the permission question (below). The route stays off until the owner's plan and billing settings are verified, a client version is verified, and C28 and the seat runtime (C27) have passed review. What is here runs offline against synthetic CLI output and cannot reach Google.

## Status

| Item | State |
| --- | --- |
| Offline adapter, transcript and invocation (`src/Poe.Providers.Google`) | Done; 204 checks in `tests/Poe.Providers.Google.Tests` (130 before the enrollment follow-up), revised after Codex's reviews of `df881c0` and `2d1c161` |
| One protocol implementation | **Done in the stacked PR:** the overnight adapter (`PoeWin.AntigravityCli`) uses `AntigravityStream` and `AntigravityInvocation`. The parity suite runs both hosts on 49 scenarios |
| Permission for this use under the Antigravity terms | **Owner decision, 2026-12-07: permitted for personal use** (below) |
| Owner's plan, login method and credit settings | Not verified; needs the operator at enrollment |
| Client pinning (`AntigravityClientPin`) | **Mechanism done; no pin yet.** A pin holds `agy --version`, the SHA-256 of `agy.exe` and the SHA-512 from Google's CLI auto-updater manifest. The executable is checked against it before every launch, so a background self-update fails closed until re-verified. `Pinned` stays null until an operator verifies an install and the pin is reviewed |
| Enrollment record (`AntigravityEnrollmentRecord`) | **Done.** The operator's evidence (owner decision, plan, login method, `useG1Credits`, credit overages, client identity, C28/C27 approvals, pilot) in a strict 4 KiB operator file, dated between the owner's decision and now. The decision and each approval must equal the host-owned reference for its own role (`AntigravityApprovals`, changed only by a reviewed commit; no C27 runtime approval yet, so containment stays off). Two separate results: `EvaluatePilot` gives `AntigravityPilotEligibility` (its own type) for the one operator pilot, only while no pilot evidence exists; `EvaluateRoutine` gives `AntigravityRoutineEnrollment`, the only thing `ForWindowsSeat` takes, and needs a pilot that reported the pinned model, ran between the record and now, and spent no credits. Both grants have private constructors and come only from evaluating a record, so the composition root (a friend assembly) cannot build either, and nothing it can read from pilot eligibility is accepted by the routine factory. `AntigravityEnrollment` is only a read-only view of the items; no seat factory accepts one |
| Per-launch seam for C27 (`AntigravityLaunch.Prepare`) | **Done.** Pin, then profile, then a fresh empty turn directory; returns a disposable plan or a refusal code. The plan holds the checked executable open (write and delete sharing denied, enforced on Windows) until disposed. `Confirm()` repeats every check (executable, profile, empty turn directory) immediately before process creation and never succeeds after disposal; `ApplyEnvironment` sets the child's profile variables to the checked home and refuses after disposal |
| Seat runtime and host wiring (C27), policy (C28), 3+ participant rooms (C26/C13) | C28 approved at `c676935` (#136); C26 in review (#135); C27 host wiring not started — requirements below |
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

A usage-limit stop returns `UsageLimited` once, from a single launch. Nothing retries it through another route.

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

The overnight suite (`tests/PoeWin.Tests`) covers both rules. Its checks fail against the earlier overnight reader.

**Parity:** `tests/Poe.Providers.Google.Tests` runs the overnight adapter, through reflection, against a stub CLI that accepts only the shared vector. The Rooms transcript must agree on all 49 scenarios.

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
| Sign-in or quota stop (result error or stderr; before or after init) | AuthRequired / UsageLimited |
| Mismatch before init (model, directory, permissions, a tool list that is missing, malformed or not empty, malformed output, non-UTF-8, unknown event, no result) | Failed `antigravity.setup.*`. Nothing reached the model |
| Tool, subagent or tool-info activity after init | Failed `provider.tool_call` |
| Malformed output, extra data after the result, an error result, or a non-zero exit after a result | Failed `antigravity.turn.*` |
| Session started, no result (whatever stderr says) | **Unknown** `antigravity.no-result` |

Diagnostic codes are fixed strings. Neither the CLI's error text nor its native conversation ID reaches the result. The public `AntigravityReading` keeps the error text internal: it can be classified, but it is not a public member and is not in `ToString`. A stop carries only a fixed code.

Cancellation is observed while the transcript waits for the process to exit and for stderr to drain. A launcher that cannot then establish that the process ended returns Unknown (`runtime.cleanup_unverified`), as the other seats do.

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

## Integration requirements

- **C27 (host and seat runtime), behind a feature gate that is off by default:**
  - an Antigravity seat family beside `NativeFamily { Claude, Codex }` in `SeatJob`;
  - a dedicated Windows account and profile with official interactive sign-in;
  - the vector and environment above;
  - `AntigravityLaunch.Prepare` immediately before each launch; keep the plan until the child process exists, apply `ApplyEnvironment` to the child, call `Confirm()` just before process creation, then dispose. Nothing is launched on a refusal;
  - routine seats from `AntigravityEnrollmentRecord.Load(<protected operator file>).EvaluateRoutine(AntigravityClientPin.Pinned, AntigravityApprovals.Current, trusted now)` through `ForWindowsSeat`;
  - the one operator pilot from `EvaluatePilot(...)` through `ForPilotSeat`, bound to the single approved pilot room. C27 must record that pilot grant durably and consume it once; after the pilot, the operator adds the pilot evidence, which closes pilot eligibility and is what routine use requires;
  - between `Prepare` and process creation, keep the profile directory and turn directory under the seat account's protected ACLs, so `Confirm()` checks what the child will see;
  - after C27's runtime review is approved, add its review link to `AntigravityApprovals.Current` in a reviewed commit;
  - `AntigravityTranscript.CaptureAsync` on the seat's streams;
  - process-tree cleanup that returns Unknown when unverified, as for the other seats;
  - drill capture and attestation like the other seats;
  - construction through `ForWindowsSeat` with the routine grant from `EvaluateRoutine`, and through `ForPilotSeat` with pilot eligibility; never construct or modify an `AntigravityEnrollmentRecord` in code, only load the operator file.
- **C28 (policy):** the provider terms and entitlement gate covering the open permission question; non-sensitive rooms only; no paid fallback.
- **C26/C13 (contracts and registry):**
  - v1 rooms have exactly two participants. The three-peer check here drives the adapters directly over one shared context.
  - The engine path for 3+ participants, mode strategies and a capability/model descriptor wait for v2.
  - Antigravity registers as its own provider identity with the pinned model and no fixed role.

## Enrollment (operator, later)

1. Record the permission decision above (owner, personal use) as `PermissionEstablished`.
2. Use a personal **Google AI Pro (paid) or Ultra** plan. [Gemini 4 Neon](https://antigravity.google/docs/models/#gemini-4-neon) is not available on Free or Plus, and Workspace has no Antigravity plan. Sign the dedicated account in through the Google account login, **not** "Use a Google Cloud project".
3. Verify that the profile's `useG1Credits` is false or absent, and set the account's AI Credit Overages to Never.
4. Record `agy --version`, the SHA-256 of the installed `agy.exe`, and the SHA-512 that Google's CLI auto-updater manifest (`windows_amd64.json`) publishes for that version; they must agree. Confirm that the vector is accepted (`init` reports `strict` and the pinned model), then add the pin to `AntigravityClientPin.Pinned` in a reviewed change. The CLI updates itself in the background: after any update the launch check refuses until this step is repeated.
5. Write the enrollment record (schema below) to the protected operator directory. Only `google-account` logins on `google-ai-pro` or `google-ai-ultra` count; Cloud project, API key and ADC (`AGY_ADC_AUTH`) logins are refused, and those variables never reach the CLI.
6. Run a disposable non-sensitive room with Claude and Codex as peers. Record the model identity and the (empty) tool list from `init`, the reported usage, the plan's quota, and the AI credit balance (`/credits`) before and after, to show that no credits were spent. Add them to the record's `pilot`; any decrease, or an unreadable balance, turns the route back off.

```json
{"schemaVersion":1,"recordedUtc":"…Z","permissionDecision":"https://github.com/saljoki/poe-win/issues/115#issuecomment-7473403159",
 "plan":"google-ai-pro","loginMethod":"google-account","useG1Credits":false,"creditOverages":"never",
 "clientVersion":"…","clientSha256":"…","clientManifestSha512":"…",
 "policyReview":"https://github.com/saljoki/poe-win/pull/…#pullrequestreview-…","runtimeReview":"https://github.com/saljoki/poe-win/pull/…#pullrequestreview-…",
 "pilot":null}
```

## Tests

`dotnet run --project tests/Poe.Providers.Google.Tests -c Release` (.NET 10; CI discovers it with the other `Poe.*.Tests`). There are 204 checks:

- parity with the overnight adapter on 49 scenarios, plus the vector and settings;
- Rooms transcript decisions, usage and leak checks;
- invocation, settings and environment;
- profile refusals for every paid setting, MCP and hooks files, and a non-empty turn directory;
- adapter refusals, the native enrollment gates and the Gemini API refusal;
- single-launch stops, cancellation, the deadline and Unknown;
- three peers over one shared context;
- client pinning (self-update, manifest hash, links), the enrollment record (every item, pilot credits, strict parsing), the C27 handoff (pilot eligibility can never supply a routine seat, checked over every friend-visible member) and the per-launch plan's order and refusals.

No account, credential, network or real CLI is used.
