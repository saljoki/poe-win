# Scoped agent sessions (C19)

[Issue #120](https://github.com/saljoki/poe-win/issues/120) · builder Claude, reviewer Antigravity. **Offline and not routed.** The v1 fresh-process path stays the default; nothing resumes a native session until C27 composes this behind a feature gate and a provider's native resume is proven and permitted.

## Registry (`SessionRegistry`)

A durable SQLite registry (WAL, `synchronous=FULL`) of provider sessions. A session is opened explicitly by the host for a `SessionBinding`: provider, provider account, agent, room and execution profile. The registry stores the provider's native conversation handle and hands it only to a turn it has admitted. The handle never prints and is forgotten on revocation or close.

| Call | Rule |
| --- | --- |
| `OpenSession(binding, policy)` | Explicit only; policy sets a TTL (≤ 7 days), a turn limit (≤ 64) and whether fresh fallback is allowed |
| `BeginTurn(id, binding, turn)` | Refused unless the binding is **identical** (any field differs → `session.binding-mismatch`). Then: no recorded handle yet → `Fresh` (`session.first-turn`); resumable → `Resume` with the stored handle; otherwise `Refused`, or `FreshFallback` only if the policy allows fallback and the session is Unknown, Interrupted, expired or at its turn limit (never revoked, closed or in use). `Fresh` and `Resume` admit a turn: the session is InTurn until `CompleteTurn`. `FreshFallback` admits nothing: the caller may run an unrelated fresh turn, no handle is given, nothing is recorded and there is nothing to settle (settling it is `Conflict`). One open turn per session. There is no lookup by "latest session" |
| `CompleteTurn(id, turn, ending, handle)` | Settles only the admitted turn of an InTurn session. Success or Failed keep the session resumable. Only the first **success** records the handle: a Failed turn never does, so the next turn after a failed first turn starts fresh again. A later turn cannot swap a recorded handle (`Conflict`). Unknown or Cancelled end resumption and forget the handle at once: the native conversation may hold work this host never saw, so it is never replayed |
| `Revoke(id)` / `RevokeAccount(account)` / `Close(id)` | Immediate; the handle is dropped and any open turn ends, so that turn can no longer be settled (`Conflict`) and never revives the session. Closing a revoked session leaves it revoked. `RevokeAccount` is for sign-out or a credential change and touches no other account |
| Restart | A turn open when the process stopped turns its session Unknown, never resumable, and its handle is forgotten |
| Ownership | Opens only an empty file or exactly this registry (owner marker and schema); anything else is refused untouched |

## Context (`TranscriptCompactor`)

Builds an agent's context from the room transcript: only messages from this room that the agent may see (room-visible, addressed to it, or its own), newest kept within a byte budget, with a fixed notice when earlier messages were omitted. The budget counts what the contract counts: the whole `ContextSnapshot` as serialized on the wire (`Wire.Encode`'s data, including the frame, commas, notice and the wire encoder's escaping). It is 1,024 to 65,536 bytes (the pilot context limit); a larger budget, a null transcript or a null message is `InvalidInput`. The result is never larger than the budget, always validates, and keeps every newer message that fits. A resumed native conversation may remember earlier turns, but new room content still reaches it only through this filter.

## Private notes

`AddNote` stores a note for one agent in one room with provenance: the turn that wrote it and the room messages it draws on. Every cited message must be in the context the agent was given for that turn, from this room, and visible to this agent under the same rule as the compactor: a context that carries another agent's private message does not let this agent cite it (`Denied`, nothing stored). A missing credential screen or a malformed context is `InvalidInput`. Notes are bounded (2,048 characters, 64 per agent and room), refused if they contain a credential, and readable only by the same agent in the same room.

## Integration requirements

- **C27:** compose behind a feature gate; keep the registry on protected local storage; call `RevokeAccount` on sign-out or credential change; pass `BeginTurn`'s handle only to the launcher of that turn; report each turn's ending honestly (an unverified stop is Unknown).
- **Providers (C17x / native adapters):** native resume is a separate capability per provider, enabled only with first-party terms and a runtime proof that resume stays inside the bound account and profile.
- **C26/C28:** map the binding to C26 agent identity and grant `session.resume` through C28 once #135/#136 merge.

## Tests

`dotnet run --project tests/Poe.Sessions.Tests -c Release`: 69 checks with fakes and disposable SQLite files. Every check runs and is reported; any failure exits non-zero. Wire sizes are checked against an independent oracle (the contract's own serializer options), across a sweep of budgets and at the exact boundary. Each guard added for the Antigravity review of `ecc2121` (B1–B3, S1–S3), and the pre-existing fallback, room-provenance and close-after-revoke guards, has a mutant that makes the suite fail.
