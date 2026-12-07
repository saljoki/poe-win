# Scoped agent sessions (C19)

[Issue #120](https://github.com/saljoki/poe-win/issues/120) · builder Claude, reviewer Antigravity. **Offline and not routed.** The v1 fresh-process path stays the default; nothing resumes a native session until C27 composes this behind a feature gate and a provider's native resume is proven and permitted.

## Registry (`SessionRegistry`)

A durable SQLite registry (WAL, `synchronous=FULL`) of provider sessions. A session is opened explicitly by the host for a `SessionBinding`: provider, provider account, agent, room and execution profile. The registry stores the provider's native conversation handle and hands it only to a turn it has admitted. The handle never prints and is forgotten on revocation or close.

| Call | Rule |
| --- | --- |
| `OpenSession(binding, policy)` | Explicit only; policy sets a TTL (≤ 7 days), a turn limit (≤ 64) and whether fresh fallback is allowed |
| `BeginTurn(id, binding, turn)` | Refused unless the binding is **identical** (any field differs → `session.binding-mismatch`). Then: first turn → Fresh; resumable → Resume with the stored handle; otherwise Refused, or Fresh only if the policy allows fallback and the session was not revoked or in use. One open turn per session. There is no lookup by "latest session" |
| `CompleteTurn(id, turn, ending, handle)` | Settles only the admitted turn. Success or Failed keep the session resumable; the first success records the handle, and a later turn cannot swap it. Unknown or Cancelled end resumption: the native conversation may hold work this host never saw, so it is never replayed |
| `Revoke(id)` / `RevokeAccount(account)` / `Close(id)` | Immediate; the handle is dropped. `RevokeAccount` is for sign-out or a credential change and touches no other account |
| Restart | A turn open when the process stopped turns its session Unknown, never resumable |
| Ownership | Opens only an empty file or exactly this registry (owner marker and schema); anything else is refused untouched |

## Context (`TranscriptCompactor`)

Builds an agent's context from the room transcript: only messages from this room that the agent may see (room-visible, addressed to it, or its own), newest kept within a byte budget, with a fixed notice when earlier messages were omitted. A resumed native conversation may remember earlier turns, but new room content still reaches it only through this filter.

## Private notes

`AddNote` stores a note for one agent in one room with provenance: the turn that wrote it and the room messages it draws on. Every cited message must be in the context the agent was given for that turn. Notes are bounded (2,048 characters, 64 per agent and room), refused if they contain a credential, and readable only by the same agent in the same room.

## Integration requirements

- **C27:** compose behind a feature gate; keep the registry on protected local storage; call `RevokeAccount` on sign-out or credential change; pass `BeginTurn`'s handle only to the launcher of that turn; report each turn's ending honestly (an unverified stop is Unknown).
- **Providers (C17x / native adapters):** native resume is a separate capability per provider, enabled only with first-party terms and a runtime proof that resume stays inside the bound account and profile.
- **C26/C28:** map the binding to C26 agent identity and grant `session.resume` through C28 once #135/#136 merge.

## Tests

`dotnet run --project tests/Poe.Sessions.Tests -c Release`: 33 checks with fakes and disposable SQLite files.
