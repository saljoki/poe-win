# Operator-created Roundtable rooms

This opt-in profile exercises the local collaboration host with synthetic agents. Opening the dashboard and starting the host do not create a conversation. The operator chooses the participants and starts the work. Use non-sensitive test data only. No CLI subscription, Azure account or provider credential is needed.

## Start on a disposable Windows installation

1. Follow [the Rooms setup](release.md#enable-on-a-disposable-machine) through the protected directory and certificate steps. Stop any existing Rooms host first. Preserve the previous configuration and a private backup of the **whole** stopped data directory.
2. Replace the placeholders below with the distinct 64-hex SHA-256 certificate pins. Put the configuration in the protected `rooms\pilot.json` under the installation root. Only the enrolled browser has the operator certificate. Omit `Seats`. Leave all other feature switches off.
3. Run the installed `PoeWin.exe rooms` as the host account. Open `https://127.0.0.1:8741/collaboration/` with the enrolled browser. Do not bypass TLS warnings. With the Alpha dashboard installed (#177), verify that the workspace says **synthetic** before continuing. A missing dashboard or API is a failed integration check.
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

Use the enrolled operator's same-origin HTTPS connection. The base path is `/api/v2/collaboration`. Each JSON request and response uses the local dashboard envelope `{"schemaVersion":1,"data":...}`. The envelope version is independent of the endpoint path. The browser never supplies an owner ID, provider executable, credential or policy grant. For a hold release, the authenticated operator supplies only an attestation: the time the provider's limit was seen to reset, or a confirmation that the seat account signed in again. The host resolves the seat from its own enrollment and verifies all evidence itself. It clears the seat hold, reads it back and reads the seat's status. See [hold release](alpha-room-recovery.md#release-a-usage-or-sign-in-hold).

| Request | Result or request data |
| --- | --- |
| GET /availability | Synthetic execution, supported modes and the reason native execution is disabled |
| GET /agents | Agent IDs, provider and model, display name, enrollment, eligibility, authorization and quota status |
| GET /rooms | Operator's room views |
| POST /rooms | New UUID `idempotencyKey`, `title`, `brief`, `mode` set to `roundtable`, `participants` and `deadlineMinutes` |
| GET /rooms/{id} | Current revision, state and reason, roster, brief, deadline, update time, synthesis and disagreements |
| GET /rooms/{id}/messages?after=0&limit=100 | Ordered public messages. Continue from `nextAfter` until null. Sequence numbers can have gaps. |
| POST /rooms/{id}/{command} | UUID `idempotencyKey`, current `expectedRevision`, and `text` only for `edit-brief` or `steer` |
| GET /account-holds | Enrolled native seat accounts, their current holds and earlier releases. Empty in the synthetic profile. The dashboard's [Account holds](alpha-ui.md#account-holds) section uses it |
| POST /account-holds/release | UUID `idempotencyKey`, `accountKey`, `roomId`, `sequence`, `reason`, and `limitResetObservedUtc` or `signInConfirmed` |

Use JSON with the exact origin and `X-Poe-Operator: 1` for every POST. Requests are bounded to 65,536 bytes. Choose two or three distinct eligible IDs from the catalog. Each participant supplies `agentId` and a nonblank `role` of at most 128 UTF-8 bytes. Keep the title within 256 UTF-8 bytes and the brief and each steering message within 4,096 UTF-8 bytes. The deadline is 1–60 minutes from start. A draft has no active deadline. Commands are `edit-brief`, `start`, `steer`, `pause`, `resume` and `cancel`.

Choose agents only when the server reports `selectable` and the agent is enrolled, eligible and authorized with quota available. Use the returned `allowedActions` for the controls. The action `editBrief` maps to the URL suffix `edit-brief`. Always read the latest state after an uncertain response. A revision can advance during a turn.

A pause between turns or a confirmed stop that returns a turn to the queue can allow resume. Once a turn has a final unsuccessful settlement, an active room can only be cancelled. A settled quota limit, sign-in failure or unknown outcome holds the affected account across cancellation and host restart. The catalog reports `usageHeld`, `authRequired` or `peer.turnUnknown`, and the host refuses to start or create a room that uses that account. Fixture seats have no seat hold record, so the synthetic profile cannot release their holds. Only enrolled native seats can be released, through the [verified procedure](alpha-room-recovery.md#release-a-usage-or-sign-in-hold). Unknown is never released there.

Keep a request's key and original data together until the response arrives. If a response is lost, retry that exact request. A changed command needs a new key and a fresh revision. On HTTP 409 refresh the room and ask the operator before acting again. On authentication loss, malformed data or an unavailable host, clear protected views. Render returned text as plain text. A missing endpoint means the feature is unavailable.

## Activation gates

Only one room may run at a time. Conversation context comes from this room and operator input. Tools, cross-room recall, native session resume, paid fallback and remote workers are outside this profile.

A synthetic run cannot establish eligibility for the two-provider preview. Before any native activation, require separate review of the A02 adapter and its host binding, pinned clients, managed tool denial, account isolation, provider permission, a durable quota hold outside the restore set, and the owner's signed-in pilot under #63 and #64. A status check must never launch a provider. Antigravity also needs independent third-seat approval and billing controls. No host switch here authorizes those steps.
