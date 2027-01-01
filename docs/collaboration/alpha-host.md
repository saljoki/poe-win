# Operator-created Roundtable rooms

This opt-in profile exercises the local collaboration host with synthetic agents. Opening the dashboard and starting the host do not create a conversation. The operator chooses the participants and starts the work. Use non-sensitive test data only. No CLI subscription, Azure account or provider credential is needed.

To open the dashboard on a development machine without an installation, start the test host with `--alpha-serve`. See [the dashboard tests](alpha-ui.md#tests).

## Start on a disposable Windows installation

1. Follow [the Rooms setup](release.md#enable-on-a-disposable-machine) through the protected directory and certificate steps. Stop any existing Rooms host first. Preserve the previous configuration and a private backup of the **whole** stopped data directory, made [as the host account](alpha-onboarding.md#h1-upgrade-owner-action-owner-gate).
2. Replace the placeholders below with the distinct 64-hex SHA-256 certificate pins. Put the configuration in the protected `rooms\pilot.json` under the installation root. Only the enrolled browser has the operator certificate. Omit `Seats`. Leave all other feature switches off.
3. Run the installed `PoeWin.exe rooms` as the host account. Open `https://127.0.0.1:8741/collaboration/` with the enrolled browser. Do not bypass TLS warnings. With the Alpha dashboard installed (#177), verify that the workspace says **Practice agents** before continuing. A missing dashboard or API is a failed integration check.
4. Choose two eligible agents, give each a role, and draft a brief such as “Compare a short walkthrough with a checklist for onboarding.” Start Roundtable. Check the individual assessments, attributed peer dialogue and final synthesis. Check disagreements separately. Repeat with three participants. During a running room, try pause, steering, resume and cancellation. Refresh after a state conflict.
5. Stop and restart the host with the same private data and operator identity. Reopen the room and compare the ordered messages, participants, final state and synthesis. If a turn is uncertain, stop and investigate. Do not recreate the request under a new ID to make it run again.

```json
{
  "Enabled": true,
  "Port": 8741,
  "ServerCertificate": "<server certificate SHA-256>",
  "OperatorCertificate": "<operator certificate SHA-256>",
  "ConfigVersion": 2,
  "Features": { "AlphaRoom": true }
}
```

This profile is separate from the one-shot `SyntheticRoom` exercise, the optional `Artifacts` report, the legacy live-seat pilot and project memory maintenance. Removing the opt-in and restarting restores the previous host profile. To disable Rooms entirely, stop it and restore the disabled configuration. Keep the private transcript store separate from any earlier binary that cannot read it. See [rollback](release.md#rollback). Never delete a store to clear a pending turn.

## Dashboard contract

Use the enrolled operator's same-origin HTTPS connection. The base path is `/api/v2/collaboration`. Each JSON request and response uses the local dashboard envelope `{"schemaVersion":1,"data":...}`. The envelope version is independent of the endpoint path. The browser never supplies an owner ID, provider executable, credential or policy grant. For a hold release, the authenticated operator supplies only an attestation: the time the provider's limit was seen to reset, or a confirmation that the seat account signed in again. For an Unknown turn there is none. The host resolves the seat from its own enrollment and verifies all evidence itself. It clears the seat hold, reads it back, reads the seat's status and, for a launch that never ended, confirms that the client is no longer running. See [hold release](alpha-room-recovery.md#release-an-account-hold).

| Request | Result or request data |
| --- | --- |
| GET /availability | Configured execution mode, supported room modes, and native dispatch state |
| GET /agents | Agent IDs, provider and model, display name, enrollment, eligibility, authorization and quota status |
| GET /rooms | Operator's room views |
| POST /rooms | New UUID `idempotencyKey`, `title`, `brief`, `mode` set to `roundtable`, `participants` and `deadlineMinutes` |
| GET /rooms/{id} | Execution type, current revision, state and reason, the reason code of the last refused turn (`refusal`, or null) and of the last failed or timed-out one (`failure`, or null), roster, brief, deadline, update time, synthesis, disagreements and the plan of turns (`turns`) |
| GET /rooms/{id}/messages?after=0&limit=100 | Ordered public messages. Continue from `nextAfter` until null. Sequence numbers can have gaps. |
| POST /rooms/{id}/{command} | UUID `idempotencyKey`, current `expectedRevision`, and `text` only for `edit-brief` or `steer` |
| GET /account-holds | Enrolled native seat accounts, their current holds and earlier releases. Empty in the synthetic profile. The dashboard's [Account holds](alpha-ui.md#account-holds) section uses it |
| POST /account-holds/release | UUID `idempotencyKey`, `accountKey`, `roomId`, `sequence`, `reason`, and `limitResetObservedUtc` for `usageLimited` or `signInConfirmed` for `authRequired`. A hold that only the seat's record has is named as the list shows it: `roomId` `00000000-0000-0000-0000-000000000000` and `sequence` 0. The `release` in its answer is null |

Use JSON with the exact origin and `X-Poe-Operator: 1` for every POST. Requests are bounded to 65,536 bytes. Choose two or three distinct eligible IDs from the catalog. Each participant supplies `agentId` and a nonblank `role` of at most 128 UTF-8 bytes. Keep the title within 256 UTF-8 bytes and the brief and each steering message within 4,096 UTF-8 bytes. The deadline is 1–60 minutes from start. A draft has no active deadline. Commands are `edit-brief`, `start`, `steer`, `pause`, `resume` and `cancel`.

Choose agents only when the server reports `selectable` and the agent is enrolled, eligible and authorized with quota available. Use the returned `allowedActions` for the controls. The action `editBrief` maps to the URL suffix `edit-brief`. Always read the latest state after an uncertain response. A revision can advance during a turn.

A pause between turns or a confirmed stop that returns a turn to the queue can allow resume. Once a turn has a final unsuccessful settlement, an active room can only be cancelled. A settled quota limit, sign-in failure or unknown outcome holds the affected account across cancellation and host restart. The catalog reports `usageHeld`, `authRequired` or `peer.turnUnknown`, and the host refuses to start or create a room that uses that account. A turn that failed pauses the room with `peer.turnFailed`, and one that ran out of its own time with `peer.timedOut`. `failure` then has the code of the provider or of the check that failed the turn, for example `provider.failure` or `reply.sensitive`. It is null if the agent gave none. Neither holds the account by itself, so the same agents can be chosen for a new room once this one is cancelled. Until then the room keeps the host's only slot. A client's usage limit can look like any other error to the host, so `provider.failure` can also mean one. An answer over the size limit has the same code. When policy or the host refuses a turn, the room pauses with `peer.dispatchDenied` and `refusal` says why, for example `policy.budget_exhausted`. A refusal by policy is also in the private `data/policy-decisions.sqlite` (see [the security design](../specs/poe-v2-security.md), section 6, item 4). A `host.*` code comes from the host's own checks: the file has no row for it, and may say that policy permitted the turn. `policy.decision_unrecorded` means that the decision could not be written, so there is no row either; see [troubleshooting](alpha-troubleshooting.md#rooms-that-pause-or-stop). Fixture seats have no seat hold record, so the synthetic profile cannot release their holds. Only enrolled native seats can be released, through the [verified procedure](alpha-room-recovery.md#release-an-account-hold). After an Unknown turn, the host must first confirm that the client is no longer running (owner decision of 1 January 2027, #176). That turn stays Unknown.

Every room view, also in the list and in a command's response, has the room's whole plan in `turns`, in order: five turns with two seats, seven with three. Each turn has its `number`, its `kind` (`assessment`, `peerReply` or `synthesis`), its `agentId` and, for a peer reply, the seat whose assessment it answers (`toAgentId`). Its `state` is `waiting`, `running`, `done` or `stopped`, and at most one turn is `running`. A turn is `stopped` if it ended without an answer, or if the room was paused or cancelled during the turn and its outcome is not known yet. A confirmed stop makes it `waiting` again. Turns that a closed room never reached stay `waiting`. `startedUtc` is the time when the host last claimed the turn, and null while it waits. If a room's stored work does not follow the plan, `turns` still lists the plan and leaves out the work that is not in it. If the plan itself cannot be read, `turns` is empty.

Keep a request's key and original data together until the response arrives. If a response is lost, retry that exact request. A changed command needs a new key and a fresh revision. On HTTP 409 refresh the room and ask the operator before acting again. On authentication loss, malformed data or an unavailable host, clear protected views. Render returned text as plain text. A missing endpoint means the feature is unavailable.

## Native seat composition

Only one room may run at a time. Conversation context comes from this room and operator input. Tools, cross-room recall, native session resume, paid fallback and remote workers are outside this profile.

The protected version 2 configuration can describe a pair of previously enrolled Claude and Codex seats under `Seats` with `Features.AlphaRoom` enabled. Each seat needs its own ordinary Windows account. The host validates the existing enrollment and reuses the #63 and #64 launchers through `NativeSeats.Activated`. The operator supplies the room roles. The Alpha API keeps its loopback operator certificate and request checks, and the v1 history routes remain read-only in Alpha.

With that roster, `/availability` reports `mode: "native"`, `native.state: "disabled"` and `native.reason: "qualificationRequired"`. The seats are visible as unavailable for selection. Production native dispatch is closed pending qualification, including with both seats configured. The offline integration suite uses stand-in brokers and exercises the same enrollment, admission, usage and recovery path.

Runtime readiness comes from the seat's non-launching `StatusAsync` at selection, Start, Resume and dispatch. Before launching, A02 independently checks and records the attempt in the durable seat hold. The host opens existing hold records in `%ProgramData%\PoeWin\seat-holds`. `install\Enable-RoomSeats.ps1` creates that private directory with SYSTEM and Administrators full control, the host SID with modify access, and no seat access. It creates each record only at a seat's first enrollment ([usage hold](alpha-providers.md#2-usage-hold)). The directory must be outside the Rooms data and any restore set. Missing or invalid records keep a seat unavailable. The Alpha store holds the same provider and Windows account after agent or registration IDs change. Prior rooms retain their original account binding and execution type.

If a new seat was unavailable during startup, restart the host after resolving its readiness issue so the registry can enable it. The native per-turn deadline uses the pilot's 720-second limit or the remaining room time, whichever is shorter. On a deadline, pause or cancel, the host waits for A02's bounded cleanup result. An unverified stop holds the account. The native usage ledger reserves 32,768 tokens per attempt under the existing room and provider attempt budgets and settles at the measured usage when fully reported.

Qualification requires review of the A02 adapter and host binding, pinned clients, managed tool denial, account isolation, separately verified provider permission, evidence that the quota hold is outside whole-machine rollback, and the owner's signed-in two-seat pilot under #63 and #64. Windows launch and containment evidence is part of that pilot. The configuration has no way to ask for a third seat, or for a Grok or Antigravity seat: the host refuses to start. Either needs the owner's separate decision and the provider's own runtime gates. [Provider enrollment and operator gates](alpha-providers.md#3-owner-action-list-only-the-owner-can-do-these)

The host can already name a seat of every provider in `NativeSeatProvider`, and a provider without a name stops it. It holds and releases such a seat after a usage limit, and holds it after an unknown ending. After a launch whose end is not confirmed it stays held for now: the launch paths of these two record no processes, so the host has nothing to check. **A sign-in failure of a Grok or Antigravity seat is not covered yet.** The room holds the seat, also across a restart. But these two adapters do not remember the failure, as a Claude or Codex seat does until the host restarts. The seat reports Ready at once, so the owner could release it before anyone has signed in. This must be fixed before a real third seat.

The `--alpha-host` checks run rooms of three providers through this host: Claude or Codex with Grok, Antigravity or both. Scripted clients take the place of the real ones, and only a test hook can add those seats. This is not evidence for a real third seat.
