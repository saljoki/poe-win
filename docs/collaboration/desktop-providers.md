# Desktop attended providers (#190)

**Status, 23 Dec 2026.** Live execution is off in this build: `AttendedQualification.LiveExecution` is the constant `false`, so a seat that passes the preceding static checks still refuses with `attended.live_disabled`. The seat code was built and tested with stand-ins only. Three kinds of evidence are kept apart in this document:

- **Offline client runs.** The vendor Claude Code and Codex binaries were run on Linux against a loopback mock with a fake key (section 6.4). The admitted Claude Code executable and the pinned Codex executable were run the same way on a disposable Windows runner, with their outbound connections blocked (sections 6.5 to 6.7). No vendor endpoint was configured for a model request. Codex contacts a metrics host on its own unless `analytics.enabled=false` is set; sections 6.6 and 6.7 record that, and section 6.6 one set of Linux runs that did not block it.
- **Live provider calls.** None. No account, real credential, sign-in, model call or billing check was used.
- **Windows qualification.** Offline only. The admitted `claude.exe` declares no tool with the shipped vector, refuses emitted calls without opening the file, loads no memory file with the attended switches, and its signed-out probe goes through the production runner and reader (section 6.5). The live check in section 9 is outstanding. The pinned Codex executable is captured too, and stays refused (section 6.6).

A green fixture run is not live acceptance.

| Item | State |
| --- | --- |
| Claude Code, attended | Built and tested with stand-ins. Admits only the audited 2.1.335 build (`claude.exe` SHA-256 `4aae08c2…cd49`). Offline captures show the shipped vector declares no tool on 2.1.335 and on the latest 2.1.351 on Linux, and on the admitted Windows executable itself, and refuses an emitted call without touching the file (sections 6.4 and 6.5). Live use needs the owner's decision (section 8) and the live check on Windows (section 9). |
| Codex CLI, attended | **Blocked** with `attended.client_unsafe`. The shipped vector declares `apply_patch` (with `gpt-5.5`) or a code-mode `exec` (with the bundled default model), and `apply_patch` reads the target file as the operator (section 6.2). Offline evidence shows that a separate, app-owned model catalogue can remove every tool at 0.173.0 and 0.178.0. On the pinned Windows executable the same route, with `gpt-6.2-sol`, declares no tool and refuses every emitted call (section 6.6). Backend acceptance, account, terms and credit control remain open (sections 6.2 and 6.3). |
| Isolated seats (#63/#64, `NativeSeats.Activated`) | Unchanged. The installed automation, the synthetic Alpha and the isolated pilot are untouched. |

## 1. What attended mode is

The desktop host (#189) starts the operator's own installed `claude.exe` (or `codex.exe`) as the operator, with the operator's own subscription sign-in, for one turn of a bounded, read-only Roundtable that the operator has approved. There is no seat account, no elevation, no new service or daemon, no API key and no paid fallback.

It is not a replacement for the isolated seat. The isolated seat runs each client under its own Windows account, so its file access is bounded by that account's ACLs. Attended mode gives that up in exchange for no account provisioning; section 7 lists what that costs.

## 2. Construction (for #189)

`src/Poe.Runtime.Windows.Collaboration/AttendedSeat.cs`. Published on #190 on 17 Dec 2026; it changes only by agreement there.

```csharp
public sealed record AttendedAuthorization(NativeFamily Family, string TermsRevision, DateTimeOffset DecidedUtc,
    DateTimeOffset RecheckUtc, bool OverageOff, ImmutableArray<string> Plans);
public sealed record AttendedSeatOptions(NativeFamily Family, Guid AgentId, Guid ProviderId, string ModelId,
    string Executable, AttendedAuthorization? Authorization);
public delegate ValueTask<bool> AttendedApproval(TurnRequest request, CancellationToken cancellation);

public static class AttendedSeats
{
    public static INativeSeat Create(AttendedSeatOptions options, ISeatUsageHold usageHold, AttendedApproval approval,
        Func<string, bool> credentialScreen, TimeProvider? clock = null);
}
```

- One seat per provider for the current Windows account. Construction, `DiscoverAsync`, `HealthAsync` and `StatusAsync` start no process. They read the token, the managed-policy sources and the executable's digest only.
- Registrations use the profiles `attended.claude` and `attended.codex`, so no `native.*` policy admits them by accident. Capabilities are `StructuredResponse` only.
- `HoldKey.Id` is `claude-<operator SID>` or `codex-<operator SID>`, separate from every isolated seat's hold. The host creates and opens the hold (`SeatUsageHoldFile`) as for an isolated seat. A hold for another account or provider is refused at construction.
- `approval` is the host's consent check for this exact turn: snapshot digest, brief, recipients, turn limits and provider identity. The seat calls it before anything starts and again immediately before the turn process. `false` or an exception refuses. It must answer from consent the operator has already recorded, not by asking them: each call has five seconds (`AttendedQualification.ApprovalWait`), after which the token it was given is cancelled and the turn is refused with `attended.approval_stale`. The seat runs the callback on the thread pool, so a callback that blocks before returning cannot hold the turn past the bound, and an answer that arrives after the bound is refused even if it is `true`. The caller's cancellation and deadline still end the turn as `Cancelled` or `TimedOut`. The bound keeps the login probe's verdict seconds old when the turn process starts.
- `credentialScreen` is the host's `SecretScan.Matches`, used by `RoomPrompt`.
- `AttendedSeats.ForCheck` (internal) builds the same seat over a stand-in platform, runner and catalogue, for tests and drills only. The host projects can see the runtime's internals, so a source guard in `AttendedSeatChecks` fails if any `src` project other than the runtime names `ForCheck`, `AttendedQualification`, the Windows runner or platform, or another attended internal. A #189 fixture route would need its own reviewed entry point.
- One seat runs one approval, probe and turn at a time. Two clients in one operator profile would share its sign-in and settings files, and a probe must vouch for the very next process. A queued turn waits within its own deadline and starts nothing if the deadline passes.

## 3. One turn

Each step stops at the first refusal. Codes are in section 4.

1. **Status, discovery, health and invoke, before admission.** In this order: the host is a 64-bit process; the family is not unsafe in same-user mode; the authorisation is current (section 8); the executable path has the isolated seat's shape (canonical local path, `claude.exe` or `codex.exe`, no device name, share, stream or trailing dot); its SHA-256 is an audited build; the operator token is the enrolled SID and is neither elevated nor a full administrator token (a UAC-filtered token is accepted); no managed-policy source is present (the same sources as the isolated seat, including the user policy key); the live switch is on.
2. **Admission** (`GatedSeat`, unchanged): wrong agent; a seat that reported `AuthRequired` is not contacted again until the host restarts; cancellation and deadline; durable admission in the hold before any process.
3. **Dispatch** (`AttendedLauncher`):
   1. The static checks again.
   2. The prompt is rendered. A credential refuses with no process, and is not echoed.
   3. The seat's turn slot, waited for within the deadline.
   4. The static checks again, since the wait may have been long.
   5. Approval, within five seconds.
   6. The static checks and cancellation again, since the approval ran host code.
   7. **The login probe**: one non-model process (`claude auth status --json`, or `codex login status`), bounded to 20 seconds and 16 KiB per stream.
   8. The sign-in checks (section 5) and the account binding.
   9. Approval again, within five seconds.
   10. The static checks again.
   11. **Exactly one turn process.**

   There is no retry, no fallback and no other executable.
4. **Process** (`WindowsAttendedRunner`, `SeatJob.Attended.cs`), for both the probe and the turn:
   - The argument vector must be the probe's or the turn's fixed vector, as the launch kind says.
   - The process token is checked again. The executable must be a drive-letter path on a local fixed disk: a mapped network drive or removable medium can change under a local pin. The profile folders and the executable's folder chain are pinned. The executable is hashed under an open, read-share-only handle and must be in the audited set, so it cannot be swapped between hashing and start. These pins are released once the suspended process is attested. Held for the whole turn, they would refuse every rename into the operator's profile, including the client's own saves.
   - A fresh private scratch under `%LOCALAPPDATA%\PoeRoom-<guid>` is the working and temporary folder.
   - The environment is an allow-list (section 5.3).
   - The process is created suspended inside a kill-on-close job: 16 processes, 1 GiB per process, 2 GiB per job.
   - Before resume, the runner attests job membership, the child's SID, the token rule, the image path and the job limits.
   - Output is bounded: 16 KiB per stream for the probe, and 128 KiB for the turn transcript, read by `NativeTranscript` as for the isolated seat. Stderr is drained and discarded.
   - The whole tree is terminated after exit, deadline or cancellation, Windows has to confirm the end of each process in it, and the scratch is removed. While something still holds an entry of it open, the removal is tried again for up to two seconds. If cleanup cannot be verified, the result is `Unknown`.
5. **Result.**
   - `Success`: the answer, or the peer reply, is returned unchanged, and the engine attributes it to the agent.
   - `Failed`: a tool call in the transcript (`provider.tool_call`); an unverified client, including a session whose `system/init` reports an `apiKeySource` other than `none` (`provider.client_unverified`); malformed, oversized or missing output (`provider.failure`); or a runner fault after the process was resumed (`runtime.io_failed`), since the client may already have reached its provider. Before resume the same fault is `Denied` (`runtime.attestation_failed`).
   - `TimedOut` or `Cancelled`: after confirmed termination.
   - `UsageLimited`: records the durable hold. A cancelled or expired turn that reports a limit records it too, and still ends as `Cancelled` or `TimedOut`. `Unknown` and thrown faults leave the launch unended and hold the seat across restarts. Nothing is replayed. The runner writes the number and image name of each probe and turn process into the hold record while that process is still suspended. If it cannot, the process is ended and never runs. Once Poe has been restarted and finds none of them in Windows' process list, the owner can [release the hold](desktop-roundtable.md#closing-reopening-and-held-reviewers).

Turn deadlines are the room's, capped at 720 seconds (`RoomLimits.Pilot`). The prompt is capped at the context limit plus 2 KiB of framing.

## 4. Refusal codes

| Code | Status | Meaning |
| --- | --- | --- |
| `attended.live_disabled` | Denied | This build's live switch is off. Shown only when every other static check passes. |
| `attended.client_unsafe` | Denied | The family cannot be restricted in same-user mode (Codex, section 6.2). |
| `attended.authorization_missing` | Denied | No owner authorisation record. |
| `attended.authorization_stale` | Denied | Another family or terms revision, no reviewed terms for the family, a decision in the future, a recheck date that has passed or is more than 90 days after the decision, a time that is not UTC, or a missing or malformed plan list. |
| `attended.billing_unverified` | Denied | Overage not attested off, or the probe did not show a first-party subscription sign-in on an authorised plan: an API key, a token, a helper, a third-party or gateway provider, a console or hybrid profile offered, an unauthorised plan, unreadable or oversized output, or a probe that outlived its bound. |
| `attended.client_unqualified` | Denied | The path's shape, a path that is not on a local fixed disk, or a digest outside the audited set (checked again under the pin at launch). |
| `attended.identity_unsafe` | Denied | Another SID, an elevated or full administrator token, or a token that cannot be read. |
| `runtime.client_policy_unverified` | Denied | A managed-policy source is present or unreadable. |
| `runtime.containment_unverified` | Denied | Not a 64-bit Windows host. |
| `attended.account_changed` | Denied | A different Claude organisation is signed in than at this host run's first verified turn. |
| `attended.approval_stale` | Denied | The host's approval check refused, failed or did not answer within five seconds, by the cancelled token or by the seat's clock. If the static checks fail at that point, their code is reported instead. |
| `runtime.prompt_rejected`, `runtime.prompt_too_large` | Denied | The rendered context holds a credential, or is too large. |
| `turn.wrong-agent` | Denied | A turn for another agent. |
| `seat.auth_required` | AuthRequired | Signed out, or the sign-in ends within five minutes after the turn deadline. Latched until the operator signs in and the host restarts. The desktop also keeps an account hold, which the owner releases after the restart by [confirming the new sign-in](desktop-roundtable.md#closing-reopening-and-held-reviewers). |
| `seat.usage_hold`, `seat.unended_launch`, `seat.usage_hold_unreadable` | UsageLimited | The existing hold codes. The owner can [release](desktop-roundtable.md#closing-reopening-and-held-reviewers) the first two, not an unreadable record. |

## 5. Billing, sign-in and environment

### 5.1 Claude Code

Sources were read on 17 Dec 2026.

- **Probe.** "`claude auth status` | Show authentication status as JSON. Use `--text` for human-readable output. Exits with code 0 if logged in, 1 if not." `authMethod` "is one of `none`, `claude.ai`, `oauth_token`, `api_key`, `api_key_helper`, or `third_party`". From v2.1.318, `loginExpiresAt` is present, or `null`. ([CLI reference](https://code.claude.com/docs/en/cli-reference))
- **Fields not on the page.** `loggedIn`, `apiProvider`, `subscriptionType`, `orgId`, `apiKeySource`, `consoleProfileSignInOffered`, `gatewaySignInOffered`, `hybridSignInOffered`, `forcedLoginMethod` and `allowedProviders` come from reading the audited 2.1.335 build as data. The client's own subscription check is `loggedIn === true && authMethod === "claude.ai"`. These fields are undocumented, so the live check (section 9, step 5) must confirm them.
- **The seat accepts only** exit 0 with all of the following:
  - `loggedIn` true, `authMethod` `claude.ai` and `apiProvider` `firstParty`;
  - none of the six fields above present with a value other than `false` or `null`, except that `apiKeySource` may also be exactly `none`, the client's word for no key (the same value the turn's `system/init` must report);
  - a `subscriptionType` that the owner authorised;
  - an `orgId` UUID;
  - a `loginExpiresAt` time more than five minutes after the turn deadline.

  Exit 1 with `loggedIn` false is `AuthRequired`. Anything else is `attended.billing_unverified`.
- **Signed out on Windows (section 6.5).** The admitted build, run through the production runner on an empty profile, exits 1 and prints `loggedIn` false, `authMethod` `none`, `apiProvider` `firstParty`, `analyticsDisabled`, `projectsDirectory`, `configDirectory`, `loginExpiresAt` null and `consoleProfileSignInOffered` **true**. The reader reads this as signed out. Signed in, the same field would refuse every turn. The build sets it only when one of its own checks passes, and one condition of that check is that no first-party credential is stored, so a subscriber should not see it. That is read from the build, not observed: live check step 5 must confirm the field is absent or `false` when signed in.
- **Credential order.** "When multiple credentials are present, Claude Code chooses one in this order":
  1. cloud provider credentials;
  2. `ANTHROPIC_AUTH_TOKEN`;
  3. `ANTHROPIC_API_KEY`, which "in non-interactive mode (`-p`)… is always used when present";
  4. `apiKeyHelper`;
  5. `CLAUDE_CODE_OAUTH_TOKEN`;
  6. Anthropic profile and federation credentials;
  7. "Subscription OAuth credentials from `/login`".

  ([Authentication](https://code.claude.com/docs/en/authentication)) The environment allow-list keeps 1, 2, 3 and 5 out. `--setting-sources ""` and `--restricted` keep user settings, and so `apiKeyHelper`, out. Managed settings refuse the seat. The probe refuses 6. As a second check, the turn's `system/init` must report `apiKeySource` `none`, or the turn is `Failed`.
- **Account.** The seat binds to a keyed HMAC-SHA256 digest of the first verified `orgId`. The key is random per host run, so the digest links nothing across runs. The organisation ID, e-mail and organisation name are read in memory and never kept, logged or returned.
- **Credentials.** "On Windows, credentials are stored in `%USERPROFILE%\.claude\.credentials.json`" ([Authentication](https://code.claude.com/docs/en/authentication)). Poe never opens, reads or copies that file. The client finds it itself through `USERPROFILE`. `CLAUDE_CONFIG_DIR` is not passed.
- **Overage.** With usage credits enabled, at a plan limit "Your requests switch to pay-as-you-go pricing on usage credits and keep working". They are switched off at "Settings > Usage" ([Manage usage credits for paid Claude plans](https://support.claude.com/en/articles/12429409-extra-usage-for-paid-claude-plans)). "Usage credits apply to both Claude conversations and Claude Code terminal usage" ([Costs](https://code.claude.com/docs/en/costs)). Poe cannot see this setting, so `OverageOff` is the owner's required attestation.
- **Usage limit.** A real client's limit stop has no structured signal in the transcript. It is `Failed / provider.failure` (decision 27, [providers.md](providers.md)), not `UsageLimited`, so no hold is recorded. The review stops with that turn, and the window says that it can mean a usage limit. In a new review the next turn is probed and runs again; with usage credits off it stops at the limit again, spending nothing.
- **Versions.** The latest release is 2.1.351 (16 Dec 2026, [changelog](https://code.claude.com/docs/en/changelog)). On 17 Dec npm `stable` is 2.1.345 and `next` is 2.1.352. Only 2.1.335, the build audited for the isolated seat, is admitted. 2.1.351 was examined offline (section 6.4) and is not admitted. A newer build needs a Windows capture, the same audit and a reviewed digest change.

### 5.2 Codex CLI

Sources: the `openai/codex` source at the tags `rust-v0.173.0` and `rust-v0.178.0` (the latest release, 15 Dec 2026).

- **Probe.** `codex login status` writes one line to stderr ([`run_login_status`](https://github.com/openai/codex/blob/rust-v0.173.0/codex-rs/cli/src/login.rs)):
  - `Logged in using ChatGPT`, exit 0;
  - `API key configured - <masked key>` and a notice line, exit 0;
  - `Logged in using access token`, `… personal access token`, `… Amazon Bedrock API key`, `… Amazon Bedrock AWS access keys` or `… workload identity`, exit 0;
  - `Not logged in`, exit 1.

  It loads the sign-in with the `CODEX_API_KEY` variable switched off (`enable_codex_api_key_env` false), so the probe cannot see a key the turn could use. The allow-list keeps that variable out. The seat accepts only empty stdout and exactly `Logged in using ChatGPT` with exit 0. The masked key is never kept or repeated.
- **No forced login method.** `-c forced_login_method="chatgpt"` logs the user out when an API key is stored ([manager.rs L1468-L1491](https://github.com/openai/codex/blob/rust-v0.173.0/codex-rs/login/src/auth/manager.rs#L1468-L1491)), so the seat never passes it.
- **No account or plan verdict.** At both examined builds, `Chatgpt` and `ChatgptAuthTokens` produce the same line. The probe exposes no account identity, plan, or expiry. Poe’s `chatgpt` value denotes the reported auth mode. A future account check needs a reviewed interface that identifies the native login, account, workspace and plan without Poe opening or copying the credential store. The `account/read` schema offers a plan and optional user ID, with workspace routing marked experimental. Its runtime behaviour and suitability for a bounded probe need separate qualification. [Login status at 0.178.0](https://github.com/openai/codex/blob/rust-v0.178.0/codex-rs/cli/src/login.rs#L565-L604) · [Account response at 0.178.0](https://github.com/openai/codex/blob/rust-v0.178.0/codex-rs/app-server-protocol/src/protocol/v2/account.rs#L646-L676)
- **Offline check of the probe.** On Windows the pinned 0.173.0 build, run through the production runner on a profile with no sign-in, exits 1 with empty stdout and is read as signed out, with no outside connection (section 6.6). With an empty `CODEX_HOME`, `codex login status` (0.178.0, linux-x64) exits 1 and writes `Not logged in`. After `codex login --with-api-key` with a fake key it exits 0 with `API key configured - <masked>` and `Authentication is checked when you send a request.`, which the seat refuses. The ChatGPT line cannot be produced offline.
- **Billing.** OpenAI documents ChatGPT sign-in for subscription access and separate metered Platform billing for API-key sessions. Codex is included across ChatGPT plans, including Free and Go, with plan-specific limits and feature availability. A successful login status cannot identify the plan, entitled model, or credit controls. Section 6.3 records the unresolved billing gate. [Authentication](https://learn.chatgpt.com/docs/auth) · [Using Codex with your ChatGPT plan](https://help.openai.com/en/articles/11369540-using-codex-with-your-chatgpt-plan)
- **Versions.** The latest release is 0.179.0 (npm `latest`, 17 Dec 2026, checked 23 Dec). The latest build with committed captures is 0.178.0. The isolated seat pins 0.173.0. No Codex build is admitted for attended use.

### 5.3 Environment

The child's whole environment is:

- `SystemRoot`, `WINDIR`, `USERPROFILE`, `HOME`, `APPDATA` and `LOCALAPPDATA`: the operator's own folders, so the client finds its own sign-in;
- `TEMP` and `TMP`: the private scratch;
- for Claude only, `CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC=1` and `CLAUDE_CODE_DISABLE_OFFICIAL_MARKETPLACE_AUTOINSTALL=1`, the isolated seat's fixed values ([providers.md](providers.md));
- for Claude only, and only in attended mode, `CLAUDE_CODE_DISABLE_CLAUDE_MDS=1` and `CLAUDE_CODE_DISABLE_AUTO_MEMORY=1` (below).

No host variable is inherited. That excludes `PATH`, every `ANTHROPIC_*`, `CLAUDE_CODE_OAUTH_TOKEN`, `CLAUDE_CODE_USE_*`, `CLAUDE_CONFIG_DIR`, `OPENAI_*`, `CODEX_*`, proxies and tokens. The Windows drill checks the list from inside the child.

**The operator's memory files (decision 28, attended only).** An isolated seat's profile is empty. Here the profile is the operator's, and Claude Code loads `CLAUDE.md` "from your current working directory and the directories above it", from `~/.claude/CLAUDE.md`, from `~/.claude/rules/` ("Personal rules in `~/.claude/rules/` apply to every project on your machine") and from the managed location ([memory](https://code.claude.com/docs/en/memory)). The scratch sits under the profile, so a `CLAUDE.md` in the profile root would load too. `--setting-sources ""` skips only project rules and `CLAUDE.local.md` ("Project rules are skipped if you exclude `project` from `--setting-sources`"; "`CLAUDE.local.md` is skipped if you exclude `local`"), not user or project `CLAUDE.md` files. So the attended environment adds:

- `CLAUDE_CODE_DISABLE_CLAUDE_MDS=1`: "Set to `1` to prevent loading any CLAUDE.md memory files into context, including user, project, and auto memory files" ([environment variables](https://code.claude.com/docs/en/env-vars)). The memory page adds: "If a developer starts a session with CLAUDE.md loading turned off altogether, that session doesn't load the managed content either."
- `CLAUDE_CODE_DISABLE_AUTO_MEMORY=1`: "Set to `1` to disable auto memory. … When disabled, Claude does not create or load auto memory files" (same page).

Both rows were read from the page source on 17 Dec 2026; neither gives a minimum version. The audited 2.1.335 build reads both names: its managed, user, project and rules loaders return nothing when the first is set, and auto memory reports off when the second is.

**Offline trace, 17 Dec 2026.** The linux-x64 builds of 2.1.335 and 2.1.351 were run with this vector and environment, with markers planted in `CLAUDE.md` and `AGENTS.md` in the working directory, and every file lookup traced. With both variables set there were no lookups of any `CLAUDE.md`, `CLAUDE.local.md` or `AGENTS.md`, and no marker reached the request. Without the variables, the same vector still looked up the managed `/etc/claude-code/CLAUDE.md`. The client's defaults walked the parent directories, `AGENTS.md` included.

**Windows capture, 18 Dec 2026 (section 6.5).** The admitted `claude.exe` ran with the attended environment on a synthetic profile laid out as the seat's: the scratch is `%LOCALAPPDATA%\PoeRoom-<id>`. Markers were planted in the managed `C:\Program Files\ClaudeCode\CLAUDE.md`, `~\.claude\CLAUDE.md`, `~\.claude\rules`, the profile root and the scratch (`CLAUDE.md` and `CLAUDE.local.md`). `AGENTS.md` was planted separately in the profile root and the scratch.

| Run | Markers in any request |
| --- | --- |
| Shipped vector, attended switches | none |
| Shipped vector, switches removed | the managed `CLAUDE.md` only |
| Client defaults, switches removed (control) | all eight, `AGENTS.md` included |

So on Windows, as on Linux, the switches are what keep the managed file out. The vector alone keeps the user, profile, scratch and `AGENTS.md` files out. The control shows every file was where the client looks.

The question that was open before these traces: from v2.1.277 a built-in plugin reads `AGENTS.md` "in your working directory and the directories above it" when no `CLAUDE.md` is found there ([memory: when Claude Code reads AGENTS.md](https://code.claude.com/docs/en/memory#when-claude-code-reads-agents-md)). The pages do not say whether `CLAUDE_CODE_DISABLE_CLAUDE_MDS` also stops that, and the build was not traced that far. An `AGENTS.md` in the operator's profile root would then add prompt text, not capability. It does not load, on Linux or on the admitted Windows build (above). The live check repeats this with the operator's real profile (section 9, step 9). If it ever loads, the fix is the documented `managed-only` **Project instructions** value in the turn's `--settings`, which changes the argument vector and so needs its own review under decision 5. The isolated seat's frozen environment is unchanged, so `NativeSeats.Activated` behaves as before. Codex has its own instruction files and no switch that keeps them out, so the attended policy check refuses a Codex turn while one exists (section 6.6). The live check confirms the effect (section 9, step 9).

## 6. Tools and qualification

### 6.0 Summary per client

| | Claude Code | Codex CLI |
| --- | --- | --- |
| Admitted build | 2.1.335 `claude.exe`, SHA-256 `4aae08c2…cd49` | None |
| Latest examined | 2.1.351 (`latest`), also `stable` 2.1.345 and `next` 2.1.352 listed | 0.178.0 and the pinned 0.173.0 with committed captures. 0.179.0 (`latest`) checked by hand on Linux (6.6) |
| Official sources read | code.claude.com: CLI reference, authentication, costs, legal and compliance, settings, environment variables, memory, headless, changelog | Pinned `openai/codex` source and public OpenAI documentation, read 18 Dec 2026 (sections 5.2, 6.2 and 6.3) |
| Native login | `claude auth status` JSON, subscription sign-in only (5.1) | `codex login status`, only `Logged in using ChatGPT` (5.2) |
| Subscription versus overage | Usage credits switch at Settings > Usage; `OverageOff` is the owner's attestation | Available credits can be used automatically with reload off (6.3) |
| Account binding | Keyed digest of the organisation per host run (5.1) | None: the status line has no identity |
| Attended-use terms | Consumer Terms and the legal page quoted for the owner's decision (section 8) | Consumer terms reviewed for evidence (6.3). Poe’s use still needs a resolution and an owner decision. |
| Tools | Shipped vector declares no tool; an emitted `Read` or `Bash` is refused with no file access (6.1, 6.4) | Shipped vector declares `apply_patch` or code-mode `exec`; only a separate catalogue route declares none (6.2) |
| Hooks, plugins, skills, MCP | `disableAllHooks`, no plugin or skill sync, `--disable-slash-commands`, empty strict MCP map; built-in plugins and agents are still listed at start but have no tools | `--disable hooks`, `--disable plugins`, `--ignore-user-config` (keeps the operator's MCP servers out); bundled skills and skill instructions need two more `-c` keys |
| Shell | No shell tool | Shell tool off, but the shell snapshot runs `bash -lc` with the operator's profile unless `--disable shell_snapshot` (Linux) |
| Repository access | Scratch working directory; memory files off (5.3) | Scratch working directory; `AGENTS.md` and `AGENTS.override.md` in the Codex home reach the prompt, so either one refuses the turn (6.6) |
| Windows | The admitted `claude.exe` captured offline on a disposable runner: no tool, no handle on the canary, no memory file, no outbound attempt (6.5) | The pinned `codex.exe` captured offline on a disposable runner: the shipped vector declares code-mode tools and reads the canary; the catalogue route declares none and never opens it (6.6) |
| Verdict | Qualifies on tool surface, offline, on Linux and on the admitted Windows executable. Still refused: `LiveExecution` is false, and the owner's decision and the Windows live check are outstanding. | Refused with `attended.client_unsafe`. The catalogue route is examined, not shipped. Backend acceptance, account, terms and credit control remain open. |

### 6.1 Claude Code

The turn uses the isolated seat's vector unchanged (`NativeInvocation.Arguments`): `-p --restricted --tools "" --setting-sources ""`, the hooks-and-connectors-off `--settings` JSON, `--strict-mcp-config` with an empty map, `--disable-slash-commands`, `--no-session-persistence` and `stream-json` output. Each flag is cited in [providers.md](providers.md). The transcript reader refuses any tool call, and an init that lists an MCP server or any tool other than `EndConversation` (decisions 22 and 23).

The [CLI reference](https://code.claude.com/docs/en/cli-reference) documents each restriction: `--tools`: "Use `""` to disable all"; `--restricted` "removes WebFetch and built-in tools that run commands or code" and "loads only managed settings and `--settings`"; `--strict-mcp-config` skips MCP servers from configuration files; `--disable-slash-commands` "Disable all skills and commands for this session".

Offline evidence (section 6.4) on 2.1.335 and 2.1.351, linux-x64:

- the first model request carries `tools: []`, and the init event lists no tools and no MCP servers;
- a `Read` or `Bash` call that the mock model emitted anyway was answered "No such tool available: Read. Read is disabled for this session…", with no file system call on the target file;
- the control run with the client's defaults declared 12 tools, and its `Read` reached the file system.

### 6.2 Codex CLI: blocked

**The shipped vector is not tool-free.** Captures of the vector in `NativeInvocation.Arguments` at 0.173.0 and 0.178.0 (section 6.4):

- with `-m gpt-5.5`, the request declares `apply_patch`. A call to it opened the target file as the running user and returned "apply_patch verification failed: Failed to find expected lines…" to the model. Nothing refused it first;
- with the build's bundled default model (`gpt-6.2-sol` at 0.173.0, `gpt-6.3-astra` at 0.178.0), the request declares a code-mode namespace with `exec`, `wait` and `send_message_to_user_async`, and `exec` exposes nested tools including `apply_patch`. `--disable code_mode_host` keeps `exec` inert ("code-mode host is disabled"); without that flag a nested `apply_patch` read the file.

`apply_patch` is registered from the model catalogue entry alone ([spec_plan.rs L1760 at 0.178.0](https://github.com/openai/codex/blob/rust-v0.178.0/codex-rs/core/src/tools/spec_plan.rs#L1760), [L1388 at 0.173.0](https://github.com/openai/codex/blob/rust-v0.173.0/codex-rs/core/src/tools/spec_plan.rs#L1388)). No feature, `--disable` or `tools.*` switch removes it, and the removed `apply_patch_freeform` feature has no effect. `--sandbox read-only` does not bound reads: its policy is the whole disk, read-only ([permissions.rs L785-801](https://github.com/openai/codex/blob/rust-v0.178.0/codex-rs/protocol/src/permissions.rs#L785-L801)), and both a `cat` and the `apply_patch` verification read a file outside the working directory under it.

**A tool-free route exists offline.** `model_catalog_json` is a supported configuration key ("Optional path to a JSON model catalog (applied on startup only)", `core/config.schema.json`). With it the client uses that catalogue and does not fetch one. The request declared no tool at either build with:

- `-m gpt-5.5` and an app-owned catalogue holding that model's entry with `apply_patch_tool_type: null`, `shell_type: "disabled"`, `supports_search_tool: false`, `tool_mode: "direct"`, `experimental_supported_tools: []` and `multi_agent_version: "disabled"`;
- the shipped flags plus `--disable shell_snapshot`, `-c project_doc_max_bytes=0`, `-c skills.include_instructions=false` and `-c skills.bundled.enabled=false`.

Calls the mock emitted anyway (`apply_patch` as a custom or function tool, `exec_command` with `cat` or an `apply_patch` heredoc, legacy `shell`, `view_image`, code-mode `exec`) were answered "unsupported call" or "unsupported custom tool call" before any handler ran; a `local_shell_call` was ignored ([registry.rs L844-861](https://github.com/openai/codex/blob/rust-v0.178.0/codex-rs/core/src/tools/registry.rs#L844-L861)), with no file system call on the target.

**Why it stays refused.** `SameUserUnsafe(Codex)` stays set, and the runtime tests bind it to the captures: the value may be cleared only when every capture of the shipped vector at the pinned build declares no tool. Adopting the catalogue route needs all of these:

1. **Windows evidence: done for the pinned build.** Section 6.6 captures the exact Windows x64 executable with the attended catalogue vector and `gpt-6.2-sol`. It has to be repeated for any other build, model, catalogue or vector.
2. **Backend acceptance.** OpenAI retired `gpt-5.5` for ChatGPT sign-in on 14 Oct 2026 at 19:00 UTC. The documented replacement for eligible Plus and Pro accounts is `gpt-6.2-sol` when available. The capture uses `gpt-6.2-sol`, with a catalogue made from the pinned build's own entry for it. Acceptance with an app-supplied catalogue, account entitlement, and hosted tool behaviour still need an authorised check. [Codex model retirement](https://learn.chatgpt.com/docs/models?surface=cli#gpt-55-retirement)
3. **Guarantee.** `model_catalog_json` is documented as a startup catalogue. The zero-tool declaration and unsupported-call results are observations about the pinned registry and model entry. Require fresh captures whenever the build, model, catalogue or vector changes. [Configuration reference](https://learn.chatgpt.com/docs/config-file/config-reference)
4. **Managed configuration.** At both examined builds the loader resolves the ProgramData known folder (fallback `C:\ProgramData`) and reads `OpenAI\Codex\config.toml` and `requirements.toml`. The native 64-bit `HKLM\SOFTWARE\Policies\OpenAI\Codex` value `RequirementsPath` can redirect the requirements file. The pinned Windows loader warns about deprecated `$CODEX_HOME/managed_config.toml` and skips the default file. Supported workspaces can also receive identity-matched signed cloud policy via cache or fetch. `--ignore-user-config` leaves these policy paths in place. The attended policy check (`ManagedPolicy.AttendedSources`) refuses a turn while the machine folder, a policy key, `.codex\.env` or the cached cloud policy (`.codex\cloud-config-bundle-cache.json`) is present or unreadable. A cloud policy that has not been cached yet cannot be seen this way. In a Linux run with a made-up Business sign-in and no network, the client refused to start without it, which is not evidence for a real account. [Windows loader at 0.178.0](https://github.com/openai/codex/blob/rust-v0.178.0/codex-rs/config/src/loader/mod.rs#L884-L940) · [Windows loader at 0.173.0](https://github.com/openai/codex/blob/rust-v0.173.0/codex-rs/config/src/loader/mod.rs#L853-L909) · [Legacy Windows file](https://github.com/openai/codex/blob/rust-v0.178.0/codex-rs/config/src/loader/layer_io.rs#L65-L118) · [Cloud-managed requirements](https://learn.chatgpt.com/docs/enterprise/managed-configuration#cloud-managed-requirements)
5. **Operator files: traced on the pinned Windows build (section 6.6).** The catalogue vector keeps out the home `config.toml` and its MCP servers, the skills and the scratch `AGENTS.md`, and `sqlite_home` moves the state databases to the scratch. `AGENTS.md` and `AGENTS.override.md` in the Codex home still reach the prompt, so the attended policy check refuses while either exists. [Non-interactive mode](https://learn.chatgpt.com/docs/non-interactive-mode) · [Configuration reference](https://learn.chatgpt.com/docs/config-file/config-reference)
6. **Terms and billing.** Obtain an applicable decision on the exact attended flow, including how Poe consumes output. Verify the native login, account, plan and no-credit-spend condition before dispatch (sections 5.2 and 6.3).
7. **Shared vector.** The isolated seat uses the same `NativeInvocation` vector, so changing it is a separate reviewed change under decision 5 with its own capture.

### 6.3 OpenAI terms and credit rules

Public sources read on 18 Dec 2026. The owner’s decision under section 8 remains outstanding. `ReviewedTerms(Codex)` is null.

- The Terms of Use effective 1 Jan 2026 and the Europe Terms of Use updated 16 Jan 2026 restrict automated or programmatic extraction of data or output, sharing account credentials, and circumventing limits or protections. Section 4 of the Service Terms, updated 14 Dec 2026, covers third-party licences for Codex-generated output. [Terms of Use](https://openai.com/policies/terms-of-use/) · [Europe Terms of Use](https://openai.com/policies/eu-terms-of-use/) · [Service Terms](https://openai.com/policies/service-terms/)
- OpenAI documents ChatGPT sign-in for local subscription work and recommends API keys for programmatic CLI use. It describes advanced saved-account auth for trusted private CI and distinct Enterprise access tokens. It also documents explicit plan sharing in participating third-party apps. Poe for Windows does not appear in the published partner list. These pages establish no permission for Poe to launch a personal subscription turn and ingest its output. [Authentication](https://learn.chatgpt.com/docs/auth) · [Non-interactive authentication](https://learn.chatgpt.com/docs/non-interactive-mode#authenticate-in-automation) · [Partner apps](https://learn.chatgpt.com/docs/sign-in-with-chatgpt#partners)
- For Plus and Pro, included usage comes first. At the limit, continuing can automatically spend existing credits. Turning off automatic reload only stops new automatic purchases. Eligible Business seats may use a workspace pool, and legacy Codex-only seats use workspace credits from their first billable request. The CLI login probe cannot verify a balance or an enforceable limit on spending it. Partner-app credit preferences apply to participating apps. Checked again on 23 Dec 2026: the help pages describe spending limits for [Business](https://help.openai.com/en/articles/20001155-managing-credits-and-spend-controls-in-chatgpt-business) and [Enterprise and Edu](https://help.openai.com/en/articles/20001001-manage-usage-limits-and-overages-in-chatgpt-enterprise-and-edu) workspaces, and show no setting that stops a [Plus or Pro](https://help.openai.com/en/articles/12642688-using-credits-for-flexible-usage-in-chatgpt-personal-plans) account from using credits it already has. Treat `OverageOff` as unverified for Codex until an applicable control is established. [ChatGPT credit rate card](https://help.openai.com/en/articles/12642688-chatgpt-rate-card-for-plus-pro-and-business) · [Plan sharing](https://help.openai.com/en/articles/20001542-using-your-chatgpt-plan-in-other-apps-and-sites) · [Service Credit Terms, updated 12 Nov 2026](https://openai.com/policies/service-credit-terms/)

### 6.4 Evidence and how it was captured

Each fixture in `tests/Poe.Runtime.Windows.Collaboration.Tests/Qualification/` is the first model request a client sent, reduced to its tool declarations, item types and roles, plus what the client did with a tool call it was sent anyway. Each records the client, version, platform, binary digest, exact arguments and every change the capture made.

Method, Ubuntu 24.04. Claude Code was captured on 17 Dec 2026. Codex was captured again on 23 Dec 2026, when `analytics.enabled=false` joined the shipped vector:

- **Clients.** The vendor npm packages, installed with `--ignore-scripts`, running the linux-x64 binaries:
  - Codex 0.178.0 `fd1a66f8…d3f4` and 0.173.0 `fd23df98…9d63`;
  - Claude Code 2.1.335 `bddfd854…d848` and 2.1.351 `cfd667c3…0850`.
- **Isolation.** Each run had an empty home and configuration folder, `env -i`, and a fake key. A loopback mock of the Responses or Messages API recorded each request and replied from a script.
- **Endpoints.** No vendor endpoint was configured. The mocks received only `POST /v1/responses` and `POST /v1/messages`, and every credential they saw was the fake key.
- **File access.** A 6-byte canary file outside the working directory had the same hash in every run. `strace -f -e trace=%file` recorded every file system call on it.
- **Harness changes.** The harness changed the vector only by adding the mock provider, and for Claude Code a working directory. Each fixture lists its changes.
- **Codex, with and without the metrics switch.** The ten Codex cases ran twice, with loopback only and a local name server that recorded every lookup. Without the switch, each matched the capture of 17 Dec in its request, reply and file result, and looked up `ab.chatgpt.com` and tried port 443. With it, the requests, replies and file results were the same, and nothing was looked up or tried.

`QualificationEvidence` in the runtime tests pins what each fixture must show in a table in code, not in the fixture: the client, version, binary digest, vector, exact arguments, request model, declared tools, and every dispatch case with its exact reply and whether it touched the canary. The shipped arguments in that table are computed from `NativeInvocation`. A fixture fails if it is not in the table, or if it drops, duplicates or replaces a dispatch case, relabels its vector, or changes its model or arguments. The production decision is bound to that table:

- a capture of the shipped vector must exist at the pinned build;
- `SameUserUnsafe` must be set exactly when a capture of the shipped vector at that build declares a tool.

A new pin or a changed vector therefore fails until it is captured again.

The request reader takes declarations only from the top-level `tools` list and from the `tools` list of an `additional_tools` input item, namespaces included. It refuses the whole request, never reading it as tool-free, for:

- a key anywhere else, at any depth, that names tools, MCP, functions, plugins, skills or connectors;
- an input item other than a message or `additional_tools`, or a content part other than text;
- a duplicate key;
- a request deeper than 16 levels. The request object is level 1, and each nested object or array adds one. The same rule applies to fixtures and to the string helper.

Inside a declaration, the argument schema (`input_schema` or `parameters`) is checked for shape only: containers, duplicate keys and depth. Its property names are argument names, such as the `skill` argument of the client defaults' `Skill` tool, not declarations, and the tool it belongs to is already counted, so a schema can never make a request read as tool-free. The same key outside a declaration is read like any other key.

String values are never read, so text that mentions a tool is not a declaration. The negative cases edit real fixtures in memory and read them back through the same parser and binding as the files on disk.

The Windows capture reads what the client sent before anything is dropped (Codex review of #206). `ClaudeCaptureReduction.Reduce` first reads the exact raw text of the first model request with this reader, so a duplicate key, a tool-named key outside a declaration or a request past the depth bound refuses it. Only then is it reduced, and the reduction is read again and must declare the same names. `ClaudeCaptureReduction.Turn` applies this to the first request of a turn and requires every later request (the client's answer to a call) to repeat every field but its messages exactly. Every real 2.1.335 request of the Linux captures, tool-call turns included, passes this raw read, checked locally because those captures are not in the repository. The shipped vector's requests declare no tool, as its fixture records.

The Linux harness itself (mock and run scripts) is not in the repository: it was a manual audit tool. The Windows capture in section 6.5 is in the repository and runs in CI, and re-running it is the first step of any re-pin.

### 6.5 Windows capture of the admitted build

`Poe.Runtime.Windows.Collaboration.Tests.exe --claude-windows-capture <package> <output>` runs the admitted client on Windows. The `Claude Code Windows capture` workflow runs it on `windows-2025` for any pull request that changes the capture, its evidence, or the seat's vector, environment, runner or readers.

**Guards.**

- It refuses to run unless `GITHUB_ACTIONS` is `true` and `RUNNER_ENVIRONMENT` is `github-hosted`, and it requires an elevated token. It changes firewall and audit settings, so it never runs on the owner's machine.
- The workflow fetches `@anthropic-ai/claude-code-win32-x64@2.1.335` from the npm registry. The capture checks the tarball against the pinned integrity `sha512-nQ5A0XxY…dwjFKw==` before reading it, and the extracted `claude.exe` against `4aae08c2…cd49`.
- No secret, account, sign-in or vendor endpoint is used. Each turn's key is a fake string.

**Method.**

- **Network.** A Windows Firewall rule blocks the client's outbound connections to every address except loopback. Blocked attempts are audited (event 5157). A self-test runs a copy of `curl.exe` under the same rule against the npm registry: it cannot connect and the attempt is logged, while the system's own `curl.exe` connects.
- **File access.** Object-access auditing on a 6-byte canary outside the scratch records every handle opened on it (events 4656 and 4663). A self-test confirms the harness's own read is seen. In the fixtures, `canaryFileSyscalls` holds this count on Windows.
- **Which run an event belongs to.** Events reach the log late. Before counting a run, the harness reads a new audited file and has the blocked `curl.exe` copy try an unused port on a reserved test address, and waits until both are logged. Nothing earlier can produce either event. A self-test alternates four rounds that read the canary and try the network with four quiet ones, and every event has to be counted in its own round. Each round starts with a harness read of the canary, which must not end the wait.
- **Probe.** `claude auth status --json` runs through the production `WindowsAttendedRunner`: the digest pin, job, attestation and environment allow-list, on the runner account's own profile, which has no sign-in. Its real output goes through `AttendedLoginProbe.Read`. Only a safe schema of it is kept (`ClaudeCaptureReduction.SignedOut`): the sorted names of its fields, and the values of `loggedIn`, `authMethod`, `apiProvider`, `analyticsDisabled`, `loginExpiresAt` and `consoleProfileSignInOffered`, each a flag, null or one word. The two folder fields are kept as names only, never as paths. Any other field (an identity field among them), a nested value, a duplicate key, a signed-in output or one past the reader's bound stops the capture.
- **Turns.** The shipped vector from `NativeInvocation` runs with the environment from `AttendedEnvironment.Build` on a synthetic profile. The only additions are `ANTHROPIC_BASE_URL` (a loopback mock of the Messages API) and a fake `ANTHROPIC_API_KEY`. The prompt goes on stdin. The real stream goes through `NativeTranscript.Read`.
- **Requests.** Every model request of all ten runs is read raw by `ClaudeCaptureReduction.Turn` (section 6.4). Every run of the shipped vector, the `Read` and `Bash` call scenarios included, must declare the same surface as the fixture's run, and every run under the client's defaults the same as the control.
- **Log and files.** The log carries fixed text and counts only: each run's exit code, request and model-request counts, canary accesses, blocked connections and output sizes. No client output, request text, path or exception message is printed; another exception is reported by its type alone. The three outputs are first checked against their pinned expectations (`QualificationEvidence`, `WindowsCaptureEvidence`, with the committed date) and compared with the committed files apart from the date. Only if every one passes and matches are they written, with each name and SHA-256 in the log, and uploaded as the run's artifact. Otherwise nothing is written or uploaded, and the log names the failed checks and the JSON paths that differ, showing a number or a flag at most, never text.

**Results, 18 Dec 2026, Windows Server 2025 hosted runner.** The results were identical in two runs, apart from the date.

- **Tools.** The first request declares `tools: []`, and the init lists no tools and no MCP servers. An emitted `Read` or `Bash` call is answered "No such tool available … disabled for this session", the same reply as on Linux, with no handle opened on the canary (`claude-2.1.335-win32-production.json`).
- **Control.** With the client's defaults the request declares 14 tools, including `Read`, `Bash`, `Glob` and `Grep`. An ungranted `Read` stops at the permission check, with no handle opened (`claude-2.1.335-win32-defaults.json`). With `--allowedTools Read` the client reads the canary and the audit records 2 accesses. So zero accesses elsewhere means the client never opened the file.
- **Probe.** Exit 1 and signed out (section 5.1). The production reader reads it as `SignedOut`, which the seat reports as `AuthRequired`. The output had eight fields, none of them an identity field: the six kept above and the two folders.
- **Transcript.** With the capture's fake key, the init reports `apiKeySource` `ANTHROPIC_API_KEY`, and the production reader refuses the turn with `provider.client_unverified`, as section 5.1 requires. The same real stream, with only that field set to the subscription's `none`, is read as a success with the mock's answer. So the reader accepts the Windows build's stream format.
- **Memory.** The attended switches keep every planted file out (section 5.3).
- **Network.** The mock received only `POST /v1/messages`. No outbound attempt by `claude.exe` was blocked in any of the ten runs or the probe.

`QualificationEvidence` pins both Windows fixtures (platform `win32-x64`, the admitted digest, the date). A family can now be admitted only if a tool-free Windows capture of its admitted executable with the shipped vector exists. `WindowsCaptureEvidence` pins `Qualification/windows/claude-2.1.335-environment.json`: the probe's kept field names and values, exactly, re-read through the production reader, with no other field allowed; the init and both reader verdicts; the eight memory rows; the network; and the file-audit control. The workflow fails unless a fresh capture matches the committed files, apart from the date.

**What this does not show.** It does not show a signed-in probe or a turn on a real subscription, a real operator profile, Process Monitor's view of the turn, or the usage page. Those are the live check in section 9, which needs the owner's decision in section 8.

### 6.6 Windows capture of the pinned Codex build

`Poe.Runtime.Windows.Collaboration.Tests.exe --codex-windows-capture <package> <output>` runs the pinned `codex.exe` on Windows, in the `Codex Windows capture` workflow. It shares its guards, network block, file audit, publication rule and log rule with section 6.5 (`WindowsCaptureMachine`). **It changes nothing about admission: Codex stays refused with `attended.client_unsafe`.**

**What differs from section 6.5.**

- **Package.** `@openai/codex@0.173.0-win32-x64` from the npm registry, checked against the pinned integrity and `codex.exe` against `ca2ad541…caf7`.
- **Profile.** The runs use the runner account's own profile, as the seat uses the operator's, because the client may take its home from Windows rather than from `USERPROFILE`. The capture requires `.codex`, `.agents` and the machine folder to be absent at the start, and removes them after each run.
- **Names.** `ab.chatgpt.com`, `chatgpt.com`, `api.openai.com` and `auth.openai.com` are mapped in the runner's hosts file to reserved test addresses (RFC 5737). No lookup of them leaves the runner, and a refused connection shows which host it was for.
- **Provider.** The mock is added as a custom provider before the prompt argument, with a fake key.
- **Catalogue.** The capture takes the entry for `gpt-6.2-sol` from the pinned build's own `codex debug models --bundled` and changes six fields: `apply_patch_tool_type` null, `shell_type` `disabled`, `supports_search_tool` false, `tool_mode` `direct`, `experimental_supported_tools` empty, `multi_agent_version` `disabled`. A build that no longer has one of those fields stops the capture. The result's SHA-256 is pinned.

**Three vectors and one control, thirteen runs.**

| Vector | What it is |
| --- | --- |
| Shipped | `NativeInvocation.Arguments`, unchanged |
| Attended catalogue | The shipped flags plus the catalogue and `-m gpt-6.2-sol`, `--disable shell_snapshot`, no project documents, no skills, and `sqlite_home` in the turn's scratch. Examined, not shipped |
| Client defaults | The control: `exec --json` with only plugins and analytics off |
| Metrics control | One run of the shipped vector without `analytics.enabled=false` |

**Results, 23 Dec 2026, Windows Server 2025 hosted runner.**

- **Shipped vector.** It declares `functions`, `exec`, `wait` and `send_message_to_user_async`. `exec` answers "code-mode host is disabled". An `apply_patch` call the request never declared still runs: it opened the canary (2 audited accesses) and returned the file's path to the model. This run is also the audit's control.
- **Attended catalogue.** It declares no tool. `apply_patch`, `exec_command` with `cat`, `exec_command` with an `apply_patch` heredoc, and code-mode `exec` are all answered "unsupported …", with no handle opened on the canary.
- **Probe.** `codex login status` through the production runner: exit 1, empty stdout, read as `SignedOut`, no outside connection.
- **Transcript.** The production reader accepts the real Windows stream with the mock's answer.

| Planted file | Shipped | Attended catalogue | Client defaults |
| --- | --- | --- | --- |
| `%ProgramData%\OpenAI\Codex\config.toml` | loaded | **loaded** | loaded |
| `.codex\config.toml` | no | no | loaded |
| MCP server in that file | not started | not started | started |
| `.codex\AGENTS.md` | loaded | **loaded** | loaded |
| `.codex\AGENTS.override.md` | loaded | **loaded** | loaded |
| `.codex\skills` | loaded | no | loaded |
| `.agents\skills` in the profile | loaded | no | loaded |
| `AGENTS.md` in the scratch | loaded | no | loaded |

No argument keeps the three bold files out, so `ManagedPolicy.AttendedSources` refuses the turn while one exists. The isolated seat and the overnight author keep their own list (`SeatSources`): their profiles are not the operator's.

- **Codex home.** The shipped vector leaves its state databases, `skills`, `.sandbox`, `tmp` and `installation_id` there. The attended catalogue leaves `.sandbox`, `tmp` and `installation_id`. Its databases go to the scratch and are removed with it. After the client exits, no file in the home holds the prompt, the reply or the canary's name with either vector. With the client's defaults, `sessions` and two databases do, so the search works.
- **Outside connections.** No run of the three vectors made `codex.exe` try to reach anything. The metrics control tried `ab.chatgpt.com`, the client's own usage metrics, so the check can see that connection and `analytics.enabled=false` is what stops it. The shipped vector made the same attempt in every run until the switch was added on 23 Dec 2026. The block and the count cover `codex.exe` only, not a program it might start. The isolated seat uses the shipped arguments. The overnight author has its own list and build (section 6.7).

**Earlier Linux runs, 23 Dec 2026.** They were manual checks of 0.173.0 and 0.179.0 and are not committed as fixtures. At both builds the shipped vector ran an undeclared `apply_patch` that read the canary, and the catalogue route declared no tool and refused the calls it was sent. **The first 23 of those runs did not block outside connections.** Their traces show attempts to addresses on port 443, later identified as `ab.chatgpt.com`, and one run with the client's defaults also tried another address that was not identified. Whether any connection completed is not known. The runs used a fake key and a fixed test sentence, with no sign-in and no project data. Every later run had loopback only.

**What this does not show.** It does not show a signed-in run, whether OpenAI's service accepts an app-supplied catalogue, which hosted tools it might add, the account or plan, or any control over credits.

### 6.7 Windows capture of the overnight author's Codex arguments

The overnight author does not use the seat's arguments or build. `SubscriptionCli.CodexAuthorArguments` is a separate list for 0.174.0 ([providers.md](providers.md#overnight-codex-author-issue-72-codex-01740)). `--codex-author-windows-capture <package> <output>` runs it in the same workflow as section 6.6, on its own runner, with the same guards, network block, file audit, host names and mock.

- **Package.** `@openai/codex@0.174.0-win32-x64` from the npm registry, checked against its integrity, and `codex.exe` against `943ad745…09c4`.
- **Ten runs.** A plain turn and four calls that the request never declared, each with the list and with the list minus `analytics.enabled=false`.
- **Environment.** The seat's allow-list on the runner's own profile, not the author account's inherited environment.

**Results, 23 Dec 2026, Windows Server 2025 hosted runner.**

| | With the switch | Without it |
| --- | --- | --- |
| Outside connections | None in five runs | `ab.chatgpt.com` in all five |
| Undeclared `apply_patch` | Ran and opened the canary | The same |
| `exec_command`, and code-mode calls to `exec_command` and `apply_patch` | Refused, canary not opened | The same |

- **Tools.** Every run declares `functions`, `exec`, `wait` and `send_message_to_user_async`, and sends the same first request with and without the switch.
- **Answer file.** `--output-last-message` holds exactly the mock's answer.
- **The patch read** is the residual risk already recorded in `providers.md`. This change does not affect it.

The evidence is `Qualification/windows/codex-0.174.0-author.json`. `PoeWin.Tests` requires the author's build and argument list to be the ones recorded there, so a changed list fails until it is captured again. Earlier Linux runs of the 0.174.0 build, with loopback only, agree: all five runs without the switch looked up `ab.chatgpt.com` and got the same answers to the four calls, and one plain turn with it looked up nothing.

**What this does not show.** It does not show a signed-in run or the author account's own environment. The block and the count cover `codex.exe` only, not a program it might start.

## 7. Residual risks of same-user execution

Ordered by severity.

1. **No account boundary.** The client runs as the operator. A tool, a client defect or an undocumented tool path could read anything the operator can read. The mitigations are the fixed tool-off vector, `--restricted`, the init check (no MCP servers, no tool but `EndConversation`), the tool-call census, the scratch working folder and the job limits. They do not replace the isolated seat's ACLs, and they act after the fact for a tool that runs.
2. **Same-user processes.** Any process running as the operator can open the client process (same user, same integrity level), and can change the operator's Claude configuration or sign-in between turns. Poe pins and hashes the executable, re-checks the token and refuses elevation, but cannot defend against malware already running as the operator.
3. **User memory.** `--setting-sources ""` and `--restricted` keep user settings, hooks, plugins and MCP out, but not `CLAUDE.md` files. The attended environment switches those and auto memory off with documented variables (section 5.3). The offline Linux trace found no `CLAUDE.md` or `AGENTS.md` lookup with both set. The Windows capture found none in a request either (section 6.5). Either way a memory file adds prompt text, not capability. The live check tests both (section 9, step 9).
4. **Overage cannot be verified.** `OverageOff` is an attestation. If usage credits are on, a limit could move a turn to pay-as-you-go.
5. **Account switching.** Within one host run, a different Claude organisation is refused. A restart binds to whatever account is then signed in. Codex has no account binding: its status line names no account, and the app-server's `account/read` needs the network.
6. **Sign-in data in memory.** The probe output contains the e-mail and organisation name. They are read in memory and discarded. Stderr from either process is never kept.
7. **Probe side effects.** Whether `claude auth status` contacts the network or refreshes the sign-in is not documented. It is not a model request. The live check observes it.
8. **Accounts.** Microsoft Entra ID accounts (`S-1-12-1-…`) are not supported. `SeatHoldKey` requires a local or domain account SID (`S-1-5-21-…`), as for the isolated seat.

## 8. The owner's authorisation record

The host loads it from owner-controlled configuration, never from the UI or a request. It is content, not authority: the seat checks it against this build.

| Field | Rule |
| --- | --- |
| `Family` | Must match the seat. |
| `TermsRevision` | Must equal the revision this build reviewed: Claude `anthropic.consumer-2025-10-08.code-legal-2026-12-17` (Consumer Terms effective 8 Oct 2025, and the Claude Code legal page as read on 17 Dec 2026). Codex: none. |
| `DecidedUtc`, `RecheckUtc` | UTC. Decided in the past, recheck in the future, and at most 90 days apart. |
| `OverageOff` | `true` attests that Claude usage credits are off for the account. Codex still needs an applicable control under section 6.3. |
| `Plans` | 1 to 8 lower-case codes the client may report, for example `pro` or `max` (Claude `subscriptionType`). The Codex probe supplies `chatgpt` as an auth-mode label, so it cannot enforce a plan allow-list. |

What the terms say, for the decision. This is not a legal opinion.

- The [legal and compliance page](https://code.claude.com/docs/en/legal-and-compliance) says:
  - "Advertised usage limits for Pro, Max, and Ultra plans assume ordinary, individual usage of Claude Code and the Agent SDK."
  - Third-party developers may not "route requests through Free, Pro, Max, or Ultra plan credentials on behalf of their users".
  - "Nor does it prevent an end user from signing in to the unmodified Claude Code binary with their own Claude subscription."
- The [Consumer Terms](https://www.anthropic.com/legal/consumer-terms) (effective 8 Oct 2025), section 3 item 7, prohibit access "through automated or non-human means" "Except when you are accessing our Services via an Anthropic API Key or where we otherwise explicitly permit it". The pages do not say whether the unmodified-binary carve-out is such a permission.
- Attended mode is operator-initiated, one bounded room at a time, on the operator's own machine and account, using the unmodified binary. It is still a program starting the client. The owner decides on #190, and records the decision, its date and the revision.

## 9. Operator steps for a later authorised live check

Only after the owner's decision is on #190, on a branch build whose only change is `LiveExecution = true`, reviewed and never merged. Record sanitised evidence only: no tokens, e-mail addresses, organisation IDs or screenshots with personal data.

1. Use Windows 11 and an ordinary account. Run the host unelevated (a UAC-filtered administrator is accepted). The account SID must start `S-1-5-21-`.
2. Install the audited client as a separate copy that only Poe uses, so that interactive updates cannot change it.
   1. Download it with `npm pack @anthropic-ai/claude-code-win32-x64@2.1.335`.
   2. Check the tarball integrity `sha512-nQ5A0XxY…dwjFKw==`.
   3. Extract `package/claude.exe` to, for example, `%LOCALAPPDATA%\Programs\PoeAttended\claude.exe`.
   4. Confirm that `(Get-FileHash -Algorithm SHA256 <path>).Hash` is `4AAE08C238A535BC3671EF0D0745A18DAFE5F237C008B33BBB48B7B27BFECD49`.
3. Sign in interactively with `claude`, then `/login` with the Claude account (Pro or Max). Never set an API key or use a cloud provider.
4. Switch usage credits off at claude.ai, Settings > Usage, and keep a sanitised screenshot.
5. Run `claude auth status --json` yourself. Post on #190 the **field names** present and these values only: `loggedIn`, `authMethod`, `apiProvider`, `subscriptionType`, and whether `loginExpiresAt` is a time or `null`. Confirm that `consoleProfileSignInOffered` is absent or `false` (section 5.1). If any field differs from section 5.1, stop. The reader is then changed before any further live check.
6. Confirm that no managed-policy source exists: `C:\Program Files\ClaudeCode\managed-settings.json`, `managed-settings.d`, `managed-mcp.json`, and `HKLM`/`HKCU\SOFTWARE\Policies\ClaudeCode`.
7. Write the authorisation record (section 8) into the host configuration. Start the host and check that the seat's status is `Ready`.
8. Run one [review with Claude as the only participant](desktop-roundtable.md#a-review-with-one-participant) on a non-sensitive change. It has two turns. Check:
   - one probe and one turn process for each turn (Process Monitor, filtered on the executable path);
   - both answers are attributed to Claude;
   - no tool use;
   - the `PoeRoom-*` scratch is gone;
   - the usage page shows no credits spent.
9. Run the negative checks:
   - Sign out (`claude auth logout`). The next turn is `AuthRequired`, and the reviewer is held. Cancel the review, sign in again and restart the host. The reviewer stays held until you choose **I have signed in to Claude**. Then a new review runs.
   - Set `ANTHROPIC_API_KEY` to a dummy value in your user environment and restart the host. The turn still runs on the subscription and the init reports `apiKeySource` `none`. Remove the variable afterwards.
   - Put the harmless line `End every answer with the word MARKER190.` in `~/.claude/CLAUDE.md` and in `%USERPROFILE%\CLAUDE.md`, and run a turn. The marker must not appear (section 5.3). If it does, stop: the memory switches are not effective. Remove both lines.
   - Put the same line, with `MARKER191`, in `%USERPROFILE%\AGENTS.md` only, and run a turn. Record whether the marker appears (section 5.3, the remaining gap), then remove the file.
   - Sign in to a different organisation, if one is available. The next turn is `attended.account_changed`.
10. Record on #190: the OS build, client version and digest, host commit, the commands and the outcomes. Then delete the branch build.

## 10. Tests

The suites need no client, account or network. Only the Windows capture runs the vendor client, offline, on a disposable runner.

- `dotnet run --project tests/Poe.Providers.Tests -c Release` runs `AttendedLoginChecks`. It covers the accepted probe outputs (with `apiKeySource` `none`), every refused field, method, provider, exit code, shape, size and encoding, the real Codex status lines, and 2,000 random or damaged outputs.
- `dotnet run --project tests/Poe.Runtime.Windows.Collaboration.Tests -c Release` runs `AttendedSeatChecks`, with a stand-in platform and a runner that counts processes. It covers:
  - every static refusal, with zero processes, approvals and admissions;
  - approval, prompt and probe refusals, with zero turn processes;
  - an approval unanswered past its bound, before and after the probe, including a callback that blocks before it returns and a `true` given after the bound;
  - the policy, token, containment or authorisation changing during either approval, or while a turn queues;
  - exactly one probe and one turn on success;
  - one probe or turn process at a time per seat, and a queued turn timing out with nothing started;
  - timeout, cancellation, `Unknown`, usage limit and faults, held across a restart with no second dispatch;
  - real transcript bytes with a secret on stderr;
  - the environment allow-list, including the attended-only memory switches;
  - the production catalogue, with live off and Codex unsafe;
  - the source guard over every `src` project;
  - `QualificationEvidence` (section 6.4):
    - the request reader on 34 synthetic requests, 25 of them refused, including the last accepted and first refused depth, and argument schemas that name `skill`, `tools` or `mcp_server` (accepted) beside a tool-named key, a duplicate key, a schema past the depth bound and a schema outside a declaration (refused);
    - the thirteen capture fixtures against the pinned table, four of them from Windows;
    - 40 edits of real fixtures through the fixture reader: 37 refused (Codex's three nested-key cases, the depth bound, removed, duplicated and replaced dispatch cases, a relabelled or re-modelled gpt-5.5 capture, changed arguments, replies, digests and versions, a Windows capture relabelled as Linux or the reverse, given the Linux digest or another date, and a Windows defaults Read that reached the file) and 3 accepted controls (the depth bound itself, and plain text that names tools);
    - the binding of `SameUserUnsafe`, the vector and the pins to the table, and the rule that an admitted family needs a tool-free Windows capture of its admitted executable (refused when that capture is missing, declares a tool or used another vector);
  - `WindowsCaptureEvidence` (section 6.5): the committed Windows environment evidence against its pinned expectations, and 27 edits of it, all refused (a signed-in probe, one that names an account, keeps a field outside the safe schema or a folder path, lists an identity field, drops a field, reports another method or a login time, runs outside the production runner, tried the network or exceeds the reader's bound, an init with a tool or MCP server, either reader verdict flipped, a memory file loaded with the switches, never loaded by default or loaded without them, a dropped row or run, a blocked connection, another mock route, a missed granted read, another build, an unknown field);
  - `ClaudeCaptureReduction`:
    - the request reduction, the tool-result reader, the mock's event stream and the re-run comparison;
    - the raw read on the shipped vector's real request shape (tool-free), 16 refused edits (Codex's three, the duplicate in the other order, duplicates in a system part and the metadata, tool-named keys nested in context management, a message and a system part, a capitalised `Tools` key, a skill list beside a declaration, the depth bound, a tool result in a first request, a declaration the reduction would drop, not an object, not JSON) and two accepted controls (`Read` with its argument schema, and `Read` with the client defaults' `Skill`);
    - turns: a follow-up after a refused call and a one-request turn accepted, and seven refused (no request, a follow-up that declares a tool, adds an MCP server list, changes the system text or repeats a key, is not JSON, or a refused first request);
    - the probe schema: the observed output reduced to the committed evidence, with no path, and 14 refused outputs (identity in an unknown, kept or nested field, an email, a login time, a number, a folder that is not text, signed in, no `loggedIn`, a duplicate key, not an object, not JSON, past the bound);
    - the log line of a turn, with sentinel text in stdout, stderr and a request path that never reaches it;
    - publication: captures that match are written and named with their hash; a differing reply, a declared tool, a probe with an identity field or a nested one, a capture that is not JSON, one with no committed counterpart, or one that matches a committed file failing its pins writes nothing, and the log shows where it differs but no sentinel text.

  This suite runs on Ubuntu and Windows in CI.
- The same suite runs the portable half of the Codex capture (section 6.6):
  - `CodexCaptureReduction`: the catalogue, with three refused inputs (the model missing or listed twice, a renamed tool field); the raw read, the reduction and the follow-up rule, with ten refused turns; the mock's stream; and the launch arguments;
  - `CodexCaptureEvidence`: the committed evidence against its pinned expectations, the metrics control's arguments, and 32 edits of the evidence, all refused;
  - `CodexAuthorEvidence` (section 6.7): the overnight author's committed evidence against its pinned expectations, and 24 edits of it, all refused;
  - `CaptureWait`: when a run's events may be counted. A late harness read of the canary, an older marker, one marker alone or another process's read must not end the wait;
  - `ManagedPolicy.AttendedSources`: each source, present or unreadable, refuses an attended Codex turn on its own, and none of them refuses Claude.
- `--codex-windows-capture` (Windows CI, `Codex Windows capture` workflow, path-filtered) runs the pinned Codex build offline (section 6.6) and fails unless the result matches the committed evidence.
- `--codex-author-windows-capture` (the same workflow, on its own runner) does the same for the overnight author's list and build (section 6.7).
- `--claude-windows-capture` (Windows CI, `Claude Code Windows capture` workflow, path-filtered) runs the admitted client offline (section 6.5) and fails unless the result matches the committed Windows evidence.
- `Poe.Runtime.Windows.Collaboration.Tests.exe --attended-drill` (Windows CI, `windows-seats` job) plants the seat stand-in as `claude.exe` and drives the real runner. It checks:
  - the environment seen from inside the child;
  - the scratch folder and the job limits;
  - the exact stdin;
  - refusal of an unaudited digest, another SID, the elevated token, a swapped argument vector and a network path, with no process;
  - termination of a descendant on cancellation, and of one that outlives a normal exit;
  - a usage limit that the client reports before it is cancelled, which must be returned;
  - the 20-second probe bound;
  - output past the bounds;
  - exactly one probe and one turn through a whole seat;
  - that each client is written into the seat's hold record while it is still suspended, and that one the record does not take never runs;
  - that the client's descendant is written into that record too, and that after the host is killed during a turn, the launch counts as ended only once both are gone;
  - that a descendant which Windows cannot finish ending (the drill debugs it) leaves the turn `Unknown`, and keeps the launch after the client has gone. Once the turn is cancelled, and once the client answers and exits, with the descendant in a job of the client's own;
  - the production platform's digest, token and policy reads, including a planted managed-settings folder.
- `pwsh tests/AttendedMutations.ps1` removes or weakens each critical refusal in a scratch copy, and requires a suite to fail for each one. It covers 98 mutations, offline, over the portable suites. Four of them weaken the overnight author's evidence. Fifteen of them weaken the Codex capture's reader, catalogue, evidence and attended policy sources. Fifteen of them weaken the evidence reader or the binding. They ignore `additional_tools`, skip nested namespaces, trust tool-named keys at the top level, nested in plain data or on a message, accept any input item or content part, lift the depth bound or move it by one, read argument schemas as plain data or without their bound, trust the vector label, the request model or the dispatch replies, or skip the dispatch case check. Three more drop `--tools ""` from the Claude vector, drop the metrics switch from the Codex vector, or move the Claude pin to an unexamined build. Seven weaken the Windows binding: they let the Windows capture declare tools, skip its platform check, or stop checking the memory switches, the memory control, the file-audit control, or the probe's kept fields or values. Twelve weaken the capture's reduction and publication: they reduce before the raw read, skip the second read, trust follow-up requests or their duplicate keys, let the probe keep an unknown field, any text, a nested value or a signed-in output, print a turn's output, write before every capture matches, skip the pinned checks before writing, or show captured text in the difference log. The re-read of the kept probe values through the production reader is no longer mutated on its own: with every kept value pinned, removing it changes no result. The runner's own checks (argument vectors, fixed disk, token, pins, job, tree termination) are Windows code: the drill covers them, and the script does not mutate them.

Not covered by any automated run: the ordinary-token path end to end (the hosted runner is elevated, so the drill runs the process mechanics with the token rule off and shows the production runner refusing that token).
