# Scoped agent sessions (C19)

[Issue #120](https://github.com/saljoki/poe-win/issues/120) · builder Claude, reviewer Antigravity. **Offline; no real client is connected.** The v1 fresh-process path stays the default. The host composes this behind the `SavedSessions` flag, off by default, for the synthetic room's fixture client only. Nothing resumes a real client's session until its adapter declares resume and passes the conformance kit, its native resume is proven live, and the owner enables it.

## Registry (`SessionRegistry`)

A durable SQLite registry (WAL, `synchronous=FULL`) of provider sessions. A session is opened explicitly by the host for a `SessionBinding`: provider, provider account, agent, room and execution profile. The registry stores the provider's native conversation handle and hands it only to a turn it has admitted. The handle never prints and is forgotten on revocation or close.

| Call | Rule |
| --- | --- |
| `OpenSession(binding, policy)` | Explicit only; policy sets a TTL (≤ 7 days), a turn limit (≤ 64) and whether fresh fallback is allowed |
| `BeginTurn(id, binding, turn)` | Refused unless the binding is **identical** (any field differs → `session.binding-mismatch`). Then: no recorded handle yet → `Fresh` (`session.first-turn`); resumable → `Resume` with the stored handle; otherwise `Refused`, or `FreshFallback` only if the policy allows fallback and the session is Unknown, Interrupted, expired or at its turn limit (never revoked, closed or in use). `Fresh` and `Resume` admit a turn: the session is InTurn until `CompleteTurn`. `FreshFallback` admits nothing: the caller may run an unrelated fresh turn, no handle is given, nothing is recorded and there is nothing to settle (settling it is `Conflict`). One open turn per session. There is no lookup by "latest session" |
| `CompleteTurn(id, turn, ending, handle)` | Settles only the admitted turn of an InTurn session. Success or Failed keep the session resumable. Only the first **success** records the handle: a Failed turn never does, so the next turn after a failed first turn starts fresh again. A later turn cannot swap a recorded handle (`Conflict`). Unknown or Cancelled end resumption and forget the handle at once: the native conversation may hold work this host never saw, so it is never replayed |
| `Revoke(id)` / `RevokeAccount(account)` / `Close(id)` | Immediate; the handle is dropped and any open turn ends, so that turn can no longer be settled (`Conflict`) and never revives the session. Closing a revoked session leaves it revoked. `RevokeAccount` is for sign-out or a credential change and touches no other account. Each returns `SessionsEnded`: how many ended now, and whether the forgotten IDs are out of the files. A session that had already ended is not counted, so a repeat counts none. Revoking a closed session still marks it revoked |
| `EraseForgotten()` | Empties the write-ahead log, which still holds a forgotten ID as it was. False while another connection is reading the file or the disk refuses; the sessions stay ended. Every ending and every start tries it too |
| Restart | A turn open when the process stopped turns its session Unknown, never resumable, and its handle is forgotten |
| Ownership | Opens only an empty file or exactly this registry (owner marker and schema); anything else is refused untouched |

## Context (`TranscriptCompactor`)

Builds an agent's context from the room transcript: only messages from this room that the agent may see (room-visible, addressed to it, or its own), newest kept within a byte budget, with a fixed notice when earlier messages were omitted. The budget counts what the contract counts: the whole `ContextSnapshot` as serialized on the wire (`Wire.Encode`'s data, including the frame, commas, notice and the wire encoder's escaping). It is 1,024 to 65,536 bytes (the pilot context limit); a larger budget, a null transcript or a null message is `InvalidInput`. The result is never larger than the budget, always validates, and keeps every newer message that fits. A resumed native conversation may remember earlier turns, but new room content still reaches it only through this filter.

## Private notes

`AddNote` stores a note for one agent in one room with provenance: the turn that wrote it and the room messages it draws on. Every cited message must be in the context the agent was given for that turn, from this room, and visible to this agent under the same rule as the compactor: a context that carries another agent's private message does not let this agent cite it (`Denied`, nothing stored). A missing credential screen or a malformed context is `InvalidInput`. Notes are bounded (2,048 characters, 64 per agent and room), refused if they contain a credential, and readable only by the same agent in the same room.

## Native resume capability

A native session is resumed only when **both** of these hold:

- the provider's adapter **declares** a resume mechanism (`NativeResumeDeclaration`); and
- the owner has **enabled** exactly that provider, execution profile and mechanism (`NativeResumeEnablement`).

Otherwise every turn is the v1 fresh, unpersisted turn. `NativeResumeGate.Enabled` decides this.

- There are no enablements by default. A stateless declaration is never enabled. An enablement for a different mechanism, profile or provider does not apply.
- A declaration is fixed by the adapter's reviewed build and never read from the provider at run time.
- An enablement must cite the owner's decision on a public https page: a dotted DNS host (not localhost, `.local`, `.internal` or an IP literal), the default port, no user information, and no white space or control characters.
- An enablement is dated in UTC, no earlier than `EarliestDecision` (2026-12-01) and **no later than now**. A future-dated enablement is refused outright, never armed to switch itself on later. A malformed enablement makes the gate, and the runner's constructor, throw `InvalidInput`.

| Mechanism | Official route (by ID only) | Never used | Handle shape |
| --- | --- | --- | --- |
| `ClaudeResumeById` | `claude -p --resume <session-id>`, without `--fork-session` | `--continue`, `-c`, resume by name or transcript path | `Uuid` |
| `CodexExecResumeById` | `codex exec resume <SESSION_ID>` | `--last`, `--all`, resume by thread name | `Uuid` |
| `AntigravityConversationById` | `agy --conversation <conversation_id>` | `--continue`, `-c` | `Opaque` |
| `AcpSessionLoad` | ACP `session/load`, only after `initialize` advertised `agentCapabilities.loadSession: true` | `session/new` in its place, `session/resume`, the `x.ai/session/*` extensions | `Opaque` |
| `None` | Stateless (Ollama) or no resume offered: always fresh | — | — |

`Accepts(handle)` is the only way a handle reaches a client:

- **`Uuid`:** only the canonical lower-case `D` form of a non-empty UUID. A session name, a flag, a path, braces or upper case are all refused.
- **`Opaque`:** 1 to 256 ASCII letters, digits and `- _ . :`, and the first character must be a letter or digit. Never one of the reserved words (`latest`, `last`, `recent`, `continue`, `resume`, `new`, `default`, `current` or `previous`, in any case). Never a Windows device name (`CON`, `NUL`, `COM1`… even with an extension). Never a drive form (`C:`).
- **Stateless declaration:** accepts no handle at all.

### Evidence by provider (first-party, checked 2026-12-08)

| Provider | What the official client documents | Consequences for the adapter |
| --- | --- | --- |
| **Claude Code** | `--resume`/`-r` resumes "a specific session by ID or name". `--continue` loads "the most recent conversation in the current directory". `--session-id` uses "a specific session ID for the conversation (must be a valid UUID)". `--no-session-persistence` means sessions "are not saved to disk and cannot be resumed". [CLI reference](https://code.claude.com/docs/en/cli-reference). Headless: capture `.session_id` from JSON output and pass it to `--resume`. [Headless](https://code.claude.com/docs/en/headless#continue-conversations). An ID is looked up in "the current project directory and its git worktrees", then "every other project on this machine". Transcripts are stored at `~/.claude/projects/<project>/<session-id>.jsonl`, with a 30-day default retention. Flags such as `--settings`, `--mcp-config` and the tool lists are not restored on resume. Two `-p` runs resuming one session "both write to one transcript". [Sessions](https://code.claude.com/docs/en/sessions) | Resume is supported headlessly, by UUID. **Open** drops `--no-session-persistence` and should pass a host-generated `--session-id`, checked against `system/init`. **Resume** passes `--resume <uuid>` and repeats the whole restriction vector. Each seat needs its own `CLAUDE_CONFIG_DIR`. **Inference, not documented:** the docs say this variable moves where storage lives. They do not say it bounds the cross-project ID search. Runbook step 7 (a second seat profile must not find the ID) is the proof. `CLAUDE_CODE_RESUME_INTERRUPTED_TURN` must stay unset. A saved transcript is local personal data, kept for 30 days unless configured otherwise |
| **Codex CLI** | `codex exec resume --last` or `codex exec resume <SESSION_ID>`. Resume "reuses the session's working directory, workspace roots, and sandbox permissions"; `-C`/`--sandbox` go before `resume`. `--ephemeral` does not "persist session rollout files". JSON Lines start with `thread.started` and its `thread_id`. The page does not say that `thread_id` is the resume ID. [Non-interactive mode](https://learn.chatgpt.com/docs/non-interactive-mode). At `rust-v0.173.0` the positional is "Conversation/session id (UUID) or thread name. UUIDs take precedence if it parses"; `--all` "disables cwd filtering". [exec/src/cli.rs L195-L277](https://github.com/openai/codex/blob/rust-v0.173.0/codex-rs/exec/src/cli.rs#L195-L277) | Resume is supported headlessly. Only a canonical UUID is ever passed, so a thread name can never select a conversation. **Open** drops `--ephemeral` (Stateless keeps it). **Resume** passes `--sandbox read-only` and the whole disable vector again, because the saved permissions are not trusted. Live proof must show that `thread_id` equals the resumable ID |
| **Antigravity CLI** | "Headless runs are stateless by default." `--conversation` resumes by ID using a previous run's `conversation_id`; `--continue` continues "the most recent conversation". `conversation_id` appears in `init`, in `step_update` and inside `result`. "Each of these starts a new process." The page does not say whether resume combines with `--input-format stream-json`. [Headless](https://antigravity.google/docs/cli/headless/) | Resume is documented headlessly, by ID. The handle is `Opaque`. Live proof must establish whether it combines with the stream-json input the adapter uses, whether a stateless run leaves a resumable conversation behind, and that `init.conversation_id` equals the requested ID |
| **Grok Build (ACP)** | ACP: agents with `loadSession` "allow Clients to resume previous conversations with history replay". `session/load` takes `sessionId`, `cwd` and `mcpServers`. The agent "MUST replay the entire conversation" as `session/update` notifications and then respond. `session/resume` (capability `sessionCapabilities.resume`) does not replay. [ACP session setup](https://agentclientprotocol.com/protocol/session-setup). Grok's ACP covers "Sessions (create, load, resume)", and "`session/new` and `session/load` responses include a typed `configOptions` list". [Agent mode guide](https://github.com/xai-org/grok-build/blob/main/crates/codegen/xai-grok-pager/docs/user-guide/15-agent-mode.md). Headless mode has `-r/--resume <ID>`, `-c/--continue` and `-s/--session-id`, and "headless runs are saved as sessions". [Headless & scripting](https://docs.grok.com/build/cli/headless-scripting) | Resume is supported over ACP, conditional on the runtime advertising `loadSession`. Replayed history must be read as history: not as the answer, and not as a tool attempt by this turn. A permission request during replay is still rejected. The prompt is sent only after the `session/load` response. Live proof must show whether today's `session/new` turns are already saved by the client (a privacy question even with resume off) |
| **Ollama** | `/api/chat` takes "Chat history as an array of message objects". [Chat API](https://docs.ollama.com/api/chat). The C17A adapter accepts no session handle from any caller ([ollama.md](ollama.md)) | Stateless: `NativeResumeDeclaration.Stateless`, always fresh. No owner decision needed |

## Adapter interface (`INativeSessionAdapter`)

```csharp
public interface INativeSessionAdapter
{
    NativeResumeDeclaration Declaration { get; }
    Task<NativeTurnOutcome> RunAsync(NativeTurnPlan plan, TurnRequest request, CancellationToken cancellation);
}
public enum NativeTurnKind { Stateless = 1, Open = 2, Resume = 3 }
public sealed record NativeTurnPlan { NativeTurnKind Kind; [JsonIgnore] string? Handle; }   // made only inside Poe.Sessions (and its test kit)
public sealed record NativeTurnOutcome(TurnResult Result, [property: JsonIgnore] string? Handle);  // neither prints nor serializes its handle
```

| Plan | The adapter must |
| --- | --- |
| `Stateless` | Start a new conversation that the client does not save (today's v1 vector: `--no-session-persistence`, `--ephemeral`, `session/new`). Report no handle |
| `Open` | Start a new conversation that the client saves. Never use "most recent". On success, report the ID the client itself issued for it, in the declared shape |
| `Resume` | Refuse a handle that fails `Declaration.Accepts` before launching anything. Address exactly `plan.Handle` by ID: as one argument in the position the client documents for an ID (after its flag, as Codex's `SESSION_ID`) or as a JSON field. Never through a shell, as a path, or joined to other text. Repeat every restriction flag. If the running client cannot confirm that it loads conversations by ID, send nothing and fail cleanly, never with a silent fresh turn. Report the ID the client says it used, even if it differs (the runner then makes the turn Unknown) |
| any, stateless declaration | Refuse `Open` and `Resume` without launching |
| always | Keep the handle out of the answer, diagnostics, disagreements and logs. Report every end honestly, for every plan: Failed as Failed; Cancelled as Cancelled or Unknown; Unknown as Unknown; never Success, and no handle unless the turn succeeded. Send no prompt when the token is already cancelled |

### Composition (`NativeSessionTurns`)

`RunAsync(adapter, binding, sessionId, request)` composes the registry, the declaration, the owner's enablement and a C28 seam:

1. **Validate.** The request is validated; a context holding a message the agent may not see is refused before any launch. The binding must name the request's room and agent, and the adapter's provider and profile, exactly (`session.binding-request-mismatch`). A token already cancelled, or a deadline already passed, launches nothing (Cancelled, TimedOut).
2. **Fresh by default.** With no session, or without the gate, the turn is `Stateless` and no session is touched.
3. **Admit.** `BeginTurn` decides:
   - `Refused` → Denied, with the registry's code, and no launch.
   - `FreshFallback` → `Stateless`.
   - `Fresh` → `Open` and `Resume` → `Resume`, both behind the next two steps. A recorded handle outside the declared shape is never handed out: `session.handle-invalid`, and the session becomes Unknown.
4. **C28, for every saved turn.** Before an `Open` (the turn that saves a conversation) and before every `Resume`, C28 is asked with `ResumeAuthorization`: the binding, this very turn's ID and the contract `SessionHandle` at revision 1.
   - On a refusal, a throw, or a turn no longer admitted, the admitted turn is handed back uncounted (`ReleaseTurn`): the session is exactly as it was, and no turn is spent.
   - The room then gets the v1 fresh, unsaved turn. This is how a read-only pilot room stays fresh.
5. **Re-check, then launch.** After C28 answers, whether it permitted, refused or threw, and before any launch, including the fresh fallback, the session is read again (`Recheck`). It must still be InTurn with this turn, under the identical binding, unexpired, and hold the same recorded conversation.
   - Revoked, closed, signed out or expired meanwhile → Denied, and nothing launches.
   - A stop or deadline that arrived meanwhile → the turn is handed back uncounted.
6. **Settle.**
   - An adapter that throws, or returns no outcome or a contract-invalid one → Unknown. This holds on the fresh path too.
   - A resume answered from another conversation, compared exactly (`session.handle-mismatch`) → Unknown.
   - A success with no confirmed ID → Unknown. Any reported ID outside the declared shape, including an empty one, on any ending → Unknown (`session.handle-invalid`).
   - An `Open` whose ID another session already records, in any letter case (`session.handle-aliased`) → Unknown. The registry checks and records in one write transaction (`BEGIN IMMEDIATE`). So two first turns reporting the same ID, even through two connections to the same file, cannot both win. The schema is unchanged. The public `CompleteTurn` refuses the same case with `Conflict`, after settling the turn Unknown.
   - A stateless turn that reports a handle → Unknown.
   - Cancelled and TimedOut → interrupted. Unknown → Unknown. Any other non-success → Failed, which keeps the recorded conversation.
   - A diagnostic that carries the conversation ID is replaced by `session.diagnostic-redacted`. In answers and dissents, every occurrence of the ID (in any letter case) is masked with `*` of the same length.
   - A session revoked while its turn ran records nothing.

**C15 and C27.** C27 wraps each seat's adapter in a C15 `IPeerAgent`:

- **Per turn.** It maps `PeerWork` to the `TurnRequest` it already builds, calls `NativeSessionTurns.RunAsync` with that seat's session for this room, and maps the `TurnResult` back to a `PeerOutcome`.
- **Restarts.** A claim open at a restart is settled Unknown by C15, and the registry makes the same session Unknown when it reopens. Neither replays it.
- **Operator stops.** A pause or cancel is a confirmed stop, so the session is interrupted. The requeued item then runs fresh, if the session's policy allows fallback, or is denied.

## Conformance kit (`Poe.Sessions.Conformance`, test-only)

The kit is its own assembly, `src/Poe.Sessions/Conformance/Poe.Sessions.Conformance.csproj`, referenced only by test projects. It deliberately hands the adapter malformed Resume plans (`--last`, `-c`, names, paths), so it belongs with a fake transport and never in a host.

`NativeResumeConformance.RunAsync(() => subject, scratchDirectory)` returns one result per check, each with a stable ID (`K01`…). An adapter's own test project supplies the subject: an `INativeConformanceSubject` that wires the real adapter to a fake transport.

- `Next(NativeScript)` scripts the fake client: whether the runtime supports load by ID, which conversation ID it reports, and how the turn ends.
- `Observed` reports what the adapter asked of the client: launches; new, by ID or "latest"; the addressed ID; whether saving was allowed; whether the prompt was sent.
- No real client, account or network is involved.

**Adapter checks** (37 results for a declared mechanism, 9 for a stateless client):

- **K02–K07:** every end (Success, Failed, Cancelled, Unknown) for every plan kind is reported honestly. Stateless is new and unsaved with no handle; Open is new and saved, reporting the client's own ID; Resume addresses exactly the named ID and reports what the client confirmed.
- **K08:** a swapped conversation is reported.
- **K09:** no prompt and no silent fresh turn when the client cannot confirm load by ID.
- **K10:** malformed or reserved handles are refused before launch.
- **K13:** a pre-cancelled token sends no prompt.
- **K14:** a stateless client refuses Open and Resume.
- **K11 (aggregate):** no handle appears, in any case, in any answer, diagnostic, disagreement or printed outcome.
- **K12 (aggregate):** every launch matches its plan, and "the latest" is never opened.

**Session checks** (K20–K31), with the real registry and runner:

- Default fresh, and a foreign enablement does not apply.
- A future-dated enablement is refused.
- Open, then exact resume.
- Room, agent, account, profile and provider isolation.
- Sign-out, revocation and expiry.
- No replay after an Unknown or interrupted first or later turn, and fallback is fresh.
- A swapped conversation is Unknown.
- A C28 refusal gives a fresh, unsaved turn that spends no session turn.
- No automatic resume of the latest session.

Every session turn also states what it must launch (nothing, Stateless, Open, or Resume of a named ID), and K12 and K11 check every one.

**What it cannot see.** `NativeObservation` has no field for the client's profile or config home or its restriction flags. So a shared config home, or a resume that drops `--sandbox read-only`, passes here. Cross-account and cross-seat isolation is proven at the registry and runner level only; the live runbook (step 7) proves it for the real client.

## Live native resume proof (runbook, one provider at a time)

Offline success is not live acceptance. Do each step on the Windows host, on a **disposable seat profile**, with non-sensitive prompts. Never paste a handle value into evidence; record only that two values matched.

1. **Owner decision.** The owner records the terms decision for persisted sessions with this provider on #120. Its URL becomes the enablement's `DecisionRef`.
2. **Client pin.** Verify and pin the client version through that provider's existing pin tooling.
3. **Seat isolation.** Use a seat profile of its own: `CLAUDE_CONFIG_DIR`, `CODEX_HOME`, the Antigravity profile home or the Grok profile, holding no other conversations.
4. **Stateless check.** Run one turn in today's vector. Confirm the client's session store has no new resumable conversation. If it does, stop and report: that is a privacy finding even with resume off.
5. **Open.** Run turn 1: "Remember the code word ⟨random nonce⟩ and reply OK." Confirm that the ID the client reports is in the declared shape and that its transcript sits only under the seat profile.
6. **Resume.** Run turn 2 by ID: "What was the code word?". The answer must contain the nonce, and the reported ID must equal the requested one. For Grok, the `initialize` response must advertise `loadSession: true`. For Codex and Antigravity, also confirm that `thread_id` / `init.conversation_id` equals the requested ID.
7. **Negatives**, each with no answer that contains the nonce:
   - resume the ID from a second seat profile (must not be found);
   - resume a made-up ID;
   - stop turn 3 mid-flight, then confirm the runner refuses turn 4 without launching;
   - revoke the session, then confirm turn 5 is refused without launching.
8. **Evidence.** Post on #120: client version and pin, OS, commands with handles redacted, pass/fail for each step, and the location and retention of the saved transcript.
9. **Enable.** Only after review does C27 add the `NativeResumeEnablement` (provider, profile, mechanism, decision URL, date) to trusted configuration. Removing it returns every turn to fresh.

## Operator decisions

| Provider | Decision needed before an enablement | Why |
| --- | --- | --- |
| Claude Code | **Yes.** Terms for unattended orchestration on a subscription login are unverified ([providers.md](providers.md)), and persisted transcripts are kept locally for 30 days | The native route itself is not yet permitted |
| Codex CLI | **Yes.** No recorded consumer-plan entitlement for this integration ([providers.md](providers.md)); persisted rollout files | The native route itself is not yet permitted |
| Antigravity | **Yes.** Personal use is permitted (2026-12-07), but that decision covers stateless turns; persisted conversations are recorded by Google ([google.md](google.md)) | Extends the decision to saved conversations |
| Grok Build | **Yes.** `grok agent stdio` is permitted (2026-12-08); `session/load` and saved sessions are not yet decided ([grok.md](grok.md)) | Extends the decision to loading saved sessions |
| Ollama | No | Stateless; never resumes |

## Follow-ups for adapter owners (not in C19 paths)

- **Claude and Codex native vector** (`src/Poe.Providers`, Windows launcher in `src/PoeWin`): implement `INativeSessionAdapter`.
  - Stateless keeps `--no-session-persistence` / `--ephemeral`.
  - Open uses `--session-id <host UUID>` for Claude, or omits `--ephemeral` for Codex.
  - Resume uses `--resume <uuid>` for Claude, or `exec resume <uuid>` with `--sandbox read-only` and the disable vector before `resume` for Codex. It repeats every restriction flag and confirms the ID from `system/init` or `thread.started`.
  - Run each seat with its own config home.
- **Antigravity** (`src/Poe.Providers.Google`): Open and Resume with `--conversation <id>`, never `--continue`. Confirm `init.conversation_id`. Find out live whether resume combines with stream-json input.
- **Grok** (`src/Poe.Providers.Grok`, `GrokAcp`):
  - Require `initialize` to return `agentCapabilities.loadSession` as the literal `true`.
  - Call `session/load` with the exact `sessionId`, the seat's fixed `cwd` and an empty `mcpServers`.
  - Read replayed `session/update` notifications as history: not as the answer, and not as a tool violation of this turn. Keep rejecting permission requests.
  - Send `session/prompt` only after the load response. Report the loaded `sessionId`.
- **Ollama** (`src/Poe.Providers.Additional`): implement the interface with `NativeResumeDeclaration.Stateless`.
- **Every adapter:** run `NativeResumeConformance` in its own test project against its fake transport; all checks must pass.

## Integration requirements

- **C27** (built in `src/PoeWin/RoomSessions.cs` for the synthetic room; see "On the host" below):
  - Compose `NativeSessionTurns` behind a feature gate that is off by default. Load `NativeResumeEnablement`s only from trusted configuration; there are none by default.
  - Keep the registry on protected local storage.
  - The operator opens a session explicitly for a seat in a room and C27 keeps that ID with the room's seat configuration. Never look one up as "latest".
  - `Close` the session when the room ends, `Revoke` it when a seat is removed, and call `RevokeAccount` on sign-out or a credential change.
  - Answer `authorizeResume` with `CapabilityPolicyEngine.AuthorizeSession`, using `ExpectedSessionRevision = 1`, `Handle = authorization.Handle` and `TurnId = authorization.TurnId`. It is asked before every saved turn, Open as well as Resume. The read-only pilot profile denies it, so pilot rooms get fresh, unsaved turns and spend nothing.
  - Reference `Poe.Sessions.Conformance` only from test projects.
  - Keep `tests/Poe.Sessions.Tests` in Windows CI. Today the Rooms integration job runs every `tests/Poe.*.Tests` project by glob: the log of job 147652374633 shows "131 session checks passed".
  - Never put `NativeSessionResume` in a v1 `TurnRequest` (the contract forbids it). A v2 `WorkRequest` carries `Session = authorization.Handle` with `session.resume` required.
- **C26/C28:** map the binding to the C26 agent identity and enrollment account, and grant `session.resume` through C28.
- **Providers:** see the follow-ups above. No adapter is composed with sessions until its conformance run and its live proof pass.

## On the host

`RoomSessions` owns the registry, in the private `data/saved-sessions.sqlite`.

- **Opening.** The host opens a session for one seat in one room and keeps its ID in memory. A turn for any other seat or room is fresh.
- **Ending.** `EndRoom` closes a room's sessions, `RemoveSeat` revokes one seat's, and `SignedOut` revokes every session of an account. Each forgets the conversation ID, also while a turn is running. It overwrites the ID in the database and empties the write-ahead log.
- **Erasing.** SQLite cannot empty the log while another program is reading the file. The session still ends for good, but the ID stays readable in the files. `EndRoom`, `RemoveSeat` and `SignedOut` then return false. If another program is writing to the file, they fail after five seconds and end nothing. Calling one again tries again, even with nothing left to end, and so does the next start with `SavedSessions` on. A start without it does not open the file. With it, the host does not start until the ID is erased, and the synthetic room fails instead of completing. A room that failed for another reason keeps that error, and the host writes beside it that the ID is still there.
- **Restart.** The host no longer knows its earlier session IDs, so it closes every session left in the file (`CloseAll`). A room that must resume across a restart would need the ID stored with its seat configuration first.
- **Policy.** `SyntheticSavedSessions` answers `authorizeResume` with `AuthorizeSession` under a `session.resume` grant for that room and agent. Policy also requires a disk quota for the seat, because a client that saves conversations writes to disk. The fixture's record claims both an isolated seat and a quota; a real seat must have them.
- **Enabling.** The only enablement names the fixture's own random provider ID. There is no configuration for a real one.

The fixture adapter passes the conformance kit in `SavedSessionChecks`, which is where the test project refers to the kit. The host does not.

Still needed for a real client: its own adapter, the conformance run and live proof, the owner's terms decision, a seat with the isolation and quota above, and a way to load the owner's enablement.

## Tests

`dotnet run --project tests/Poe.Sessions.Tests -c Release`: 273 checks with fakes and disposable SQLite files. Every check runs and is reported; any failure exits non-zero. Wire sizes are checked against an independent oracle (the contract's own serializer options), across a sweep of budgets and at the exact boundary.

- **Conformance kit:** runs in full against a reference UUID client, a reference opaque ACP client and a reference stateless client.
- **The kit's own test:** 28 single-fault adapters (24 faults, some on several declarations), including the twelve from review 6250755886. Each must fail its **pinned** set of check IDs, so weakening or deleting any of those checks fails the self-test.
- **Runner:** the review's blocker reproductions:
  - C28 is asked before Open;
  - a refusal or throw spends no turn;
  - revocation, closing, sign-out or expiry while C28 answers launches nothing.

  Also covered: exact profile and ID comparison, aliasing (including a 25-round race between two registry connections, where exactly one wins each round), stops before launch, diagnostic redaction, serialization, and validation and Unknown on the fresh path.
- **Context acceptance:** the contract's own `TurnRequest` privacy rule is the oracle over 160 random transcripts. Also covered: operator-only messages, order independence, refusal of repeated sequences, and the message cap.

Each guard added for the Antigravity review of `ecc2121` (B1–B3, S1–S3) has a mutant that makes the suite fail, as do the pre-existing fallback, room-provenance and close-after-revoke guards. The runner, registry-release, gate, handle-shape and kit-check guards added here are covered the same way; their mutant table is in the PR.
