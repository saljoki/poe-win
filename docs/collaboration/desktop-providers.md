# Desktop attended providers (#190)

**Status, 17 Dec 2026.** Live execution is off in this build: `AttendedQualification.LiveExecution` is the constant `false`, so every attended seat refuses with `attended.live_disabled` even on a machine where everything else qualifies. Everything below was built and tested with stand-ins only. No real client was run, and no account, credential, model call or billing check was used. A green fixture run is not live acceptance.

| Item | State |
| --- | --- |
| Claude Code, attended | Built and tested with stand-ins. Admits only the audited 2.1.335 build (`claude.exe` SHA-256 `4aae08c2…cd49`). Live use needs the owner's decision (section 8) and the live check (section 9). |
| Codex CLI, attended | **Blocked** with `attended.client_unsafe`: `apply_patch` cannot be switched off and reads files as the operator (section 6.2). The Codex path is built and tested, so it can be enabled if the blocker is removed. The OpenAI terms are also unread (section 6.3). |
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
   - The whole tree is terminated after exit, deadline or cancellation, and the scratch is removed. If cleanup cannot be verified, the result is `Unknown`.
5. **Result.**
   - `Success`: the answer, or the peer reply, is returned unchanged, and the engine attributes it to the agent.
   - `Failed`: a tool call in the transcript (`provider.tool_call`); an unverified client, including a session whose `system/init` reports an `apiKeySource` other than `none` (`provider.client_unverified`); malformed, oversized or missing output (`provider.failure`); or a runner fault after the process was resumed (`runtime.io_failed`), since the client may already have reached its provider. Before resume the same fault is `Denied` (`runtime.attestation_failed`).
   - `TimedOut` or `Cancelled`: after confirmed termination.
   - `UsageLimited`: records the durable hold. `Unknown` and thrown faults leave the launch unended and hold the seat across restarts. Nothing is replayed.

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
| `seat.auth_required` | AuthRequired | Signed out, or the sign-in ends within five minutes after the turn deadline. Latched until the operator signs in and the host restarts. |
| `seat.usage_hold`, `seat.unended_launch`, `seat.usage_hold_unreadable` | UsageLimited | The existing hold codes. |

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
- **Usage limit.** A real client's limit stop has no structured signal in the transcript. It is `Failed / provider.failure` (decision 27, [providers.md](providers.md)), not `UsageLimited`, so no hold is recorded. The next turn is probed and runs again; with usage credits off it stops at the limit again, spending nothing.
- **Versions.** The latest release is 2.1.351 (16 Dec 2026, [changelog](https://code.claude.com/docs/en/changelog)); npm `stable` is 2.1.345. Only 2.1.335, the build audited for the isolated seat, is admitted. A newer build needs the same audit and a reviewed digest change.

### 5.2 Codex CLI

Sources: the `openai/codex` source at the tags `rust-v0.173.0` and `rust-v0.178.0` (the latest release, 15 Dec 2026).

- **Probe.** `codex login status` writes one line to stderr ([`run_login_status`](https://github.com/openai/codex/blob/rust-v0.173.0/codex-rs/cli/src/login.rs)):
  - `Logged in using ChatGPT`, exit 0;
  - `API key configured - <masked key>` and a notice line, exit 0;
  - `Logged in using access token`, `… personal access token`, `… Amazon Bedrock API key`, `… Amazon Bedrock AWS access keys` or `… workload identity`, exit 0;
  - `Not logged in`, exit 1.

  It loads the sign-in with the `CODEX_API_KEY` variable switched off (`enable_codex_api_key_env` false), so the probe cannot see a key the turn could use. The allow-list keeps that variable out. The seat accepts only empty stdout and exactly `Logged in using ChatGPT` with exit 0. The masked key is never kept or repeated.
- **No forced login method.** `-c forced_login_method="chatgpt"` logs the user out when an API key is stored ([manager.rs L1468-L1491](https://github.com/openai/codex/blob/rust-v0.173.0/codex-rs/login/src/auth/manager.rs#L1468-L1491)), so the seat never passes it.
- **No account identity.** The status line has no account identity, so a Codex seat has no account binding.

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

One gap remains. From v2.1.277 a built-in plugin reads `AGENTS.md` "in your working directory and the directories above it" when no `CLAUDE.md` is found there ([memory: when Claude Code reads AGENTS.md](https://code.claude.com/docs/en/memory#when-claude-code-reads-agents-md)). The pages do not say whether `CLAUDE_CODE_DISABLE_CLAUDE_MDS` also stops that, and the build was not traced that far. An `AGENTS.md` in the operator's profile root would then add prompt text, not capability. The live check tests it (section 9, step 9). If it loads, the fix is the documented `managed-only` **Project instructions** value in the turn's `--settings`, which changes the argument vector and so needs its own review under decision 5. The isolated seat's frozen environment is unchanged, so `NativeSeats.Activated` behaves as before. Codex has its own instruction files (`AGENTS.md`); Codex is refused in this mode (section 6.2), so nothing is added for it. The live check confirms the effect (section 9, step 9).

## 6. Tools and qualification

### 6.1 Claude Code

The turn uses the isolated seat's vector unchanged (`NativeInvocation.Arguments`): `-p --restricted --tools "" --setting-sources ""`, the hooks-and-connectors-off `--settings` JSON, `--strict-mcp-config` with an empty map, `--disable-slash-commands`, `--no-session-persistence` and `stream-json` output. Each flag is cited in [providers.md](providers.md). The transcript reader refuses any tool call, and an init that lists an MCP server or any tool other than `EndConversation` (decisions 22 and 23).

### 6.2 Codex CLI: blocked

`apply_patch` is registered from the model catalogue entry alone. No `--disable` or `tools.*` switch exists at 0.173.0 or 0.178.0 ([spec_plan.rs L1388 at 0.173.0](https://github.com/openai/codex/blob/rust-v0.173.0/codex-rs/core/src/tools/spec_plan.rs#L1388), [L1760 at 0.178.0](https://github.com/openai/codex/blob/rust-v0.178.0/codex-rs/core/src/tools/spec_plan.rs#L1760)). Its verification reads the target file and reports a mismatch to the model (`codex.apply_patch_reads`, [providers.md](providers.md)). Under an isolated seat account that read is bounded by the seat's ACLs. Under the operator's account it reaches every file the operator can read, and the reviewed patch is untrusted input that could steer it. The transcript reader refuses the call, but only after the read.

The seat therefore refuses Codex with `attended.client_unsafe` whatever the authorisation says. It stays refused until one of these holds:

- OpenAI ships a switch for `apply_patch`;
- a `model_catalog_json` override (the key exists at 0.178.0) drops the tool, and its isolation is shown by more than that setting: Codex's review of #191 confirmed the `ApplyPatchHandler` registration is conditional at both tags, and that a catalogue setting alone is not sufficient proof;
- or the owner keeps Codex on the isolated seat.

### 6.3 OpenAI terms

`developers.openai.com`, `help.openai.com` and `openai.com` did not resolve from the build environment on 17 Dec 2026. No Codex terms revision was reviewed, so `ReviewedTerms(Codex)` is null and every Codex authorisation is stale. This gate is recorded, not filled from memory.

## 7. Residual risks of same-user execution

Ordered by severity.

1. **No account boundary.** The client runs as the operator. A tool, a client defect or an undocumented tool path could read anything the operator can read. The mitigations are the fixed tool-off vector, `--restricted`, the init check (no MCP servers, no tool but `EndConversation`), the tool-call census, the scratch working folder and the job limits. They do not replace the isolated seat's ACLs, and they act after the fact for a tool that runs.
2. **Same-user processes.** Any process running as the operator can open the client process (same user, same integrity level), and can change the operator's Claude configuration or sign-in between turns. Poe pins and hashes the executable, re-checks the token and refuses elevation, but cannot defend against malware already running as the operator.
3. **User memory.** `--setting-sources ""` and `--restricted` keep user settings, hooks, plugins and MCP out, but not `CLAUDE.md` files. The attended environment switches those and auto memory off with documented variables (section 5.3). Whether an `AGENTS.md` above the scratch still loads is not documented. Either way it would add prompt text, not capability. The live check tests both (section 9, step 9).
4. **Overage cannot be verified.** `OverageOff` is an attestation. If usage credits are on, a limit could move a turn to pay-as-you-go.
5. **Account switching.** Within one host run, a different Claude organisation is refused. A restart binds to whatever account is then signed in. Codex has no account binding.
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
| `OverageOff` | `true`: the owner attests that usage credits (Claude) or ChatGPT credits (Codex) are off for the account. |
| `Plans` | 1 to 8 lower-case codes the client may report, for example `pro` or `max` (Claude `subscriptionType`), or `chatgpt` (Codex). |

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
5. Run `claude auth status --json` yourself. Post on #190 the **field names** present and these values only: `loggedIn`, `authMethod`, `apiProvider`, `subscriptionType`, and whether `loginExpiresAt` is a time or `null`. If any field differs from section 5.1, stop. The reader is then changed before any further live check.
6. Confirm that no managed-policy source exists: `C:\Program Files\ClaudeCode\managed-settings.json`, `managed-settings.d`, `managed-mcp.json`, and `HKLM`/`HKCU\SOFTWARE\Policies\ClaudeCode`.
7. Write the authorisation record (section 8) into the host configuration. Start the host and check that the seat's status is `Ready`.
8. Run one Roundtable with a non-sensitive brief and check:
   - one probe and one turn process (Process Monitor, filtered on the executable path);
   - the answer is attributed;
   - no tool use;
   - the `PoeRoom-*` scratch is gone;
   - the usage page shows no credits spent.
9. Run the negative checks:
   - Sign out (`claude auth logout`). The next turn is `AuthRequired`, and status stays `AuthRequired` until you sign in again and restart the host.
   - Set `ANTHROPIC_API_KEY` to a dummy value in your user environment and restart the host. The turn still runs on the subscription and the init reports `apiKeySource` `none`. Remove the variable afterwards.
   - Put the harmless line `End every answer with the word MARKER190.` in `~/.claude/CLAUDE.md` and in `%USERPROFILE%\CLAUDE.md`, and run a turn. The marker must not appear (section 5.3). If it does, stop: the memory switches are not effective. Remove both lines.
   - Put the same line, with `MARKER191`, in `%USERPROFILE%\AGENTS.md` only, and run a turn. Record whether the marker appears (section 5.3, the remaining gap), then remove the file.
   - Sign in to a different organisation, if one is available. The next turn is `attended.account_changed`.
10. Record on #190: the OS build, client version and digest, host commit, the commands and the outcomes. Then delete the branch build.

## 10. Tests

The suites need no client, account or network.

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
  - the source guard over every `src` project.

  This suite runs on Ubuntu and Windows in CI.
- `Poe.Runtime.Windows.Collaboration.Tests.exe --attended-drill` (Windows CI, `windows-seats` job) plants the seat stand-in as `claude.exe` and drives the real runner. It checks:
  - the environment seen from inside the child;
  - the scratch folder and the job limits;
  - the exact stdin;
  - refusal of an unaudited digest, another SID, the elevated token, a swapped argument vector and a network path, with no process;
  - termination of a descendant on cancellation, and of one that outlives a normal exit;
  - the 20-second probe bound;
  - output past the bounds;
  - exactly one probe and one turn through a whole seat;
  - the production platform's digest, token and policy reads, including a planted managed-settings folder.
- `pwsh tests/AttendedMutations.ps1` removes or weakens each critical refusal in a scratch copy, and requires a suite to fail for each one. It covers 38 mutations, offline, over the portable suites. The runner's own checks (argument vectors, fixed disk, token, pins, job, tree termination) are Windows code: the drill covers them, and the script does not mutate them.

Not covered by any automated run: the ordinary-token path end to end (the hosted runner is elevated, so the drill runs the process mechanics with the token rule off and shows the production runner refusing that token), and the runner's `Unknown` result after a cleanup that cannot be verified, which needs a tree the job cannot terminate.
