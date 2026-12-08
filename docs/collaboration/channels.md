# Private Rooms over Telegram and WhatsApp

C12 provides an optional creator-only bridge into `IRoomService` v1. C22 mounts it on one independent transport worker per enrolled account, with protected durable receipts, grant checks, credential screening and a narrow read-connector contract. A host that does not compose `ChannelHost` has no remote Rooms surface, and every route is off until the operator enables it. This package contains no network client, webhook listener, credential loader, model call, shell or externally reachable endpoint: the transport is an interface that C27 supplies, and the tests use in-memory fakes. The existing Telegram notifications and WhatsApp/Claude conversation keep their own accounts, configuration and state, and are unchanged. [Issue #44](https://github.com/saljoki/poe-win/issues/44) · [Issue #119](https://github.com/saljoki/poe-win/issues/119) · [Frozen contract](contracts.md) · [v2 contract](../specs/rooms-v2-contract.md)

## Mounted workers and the owner gate (C22)

`ChannelHost.Create(configuration, mounts, rooms, reservedLanes)` builds one `ChannelWorker` per `ChannelMount(route, transport, policy)`. Each route reports `Started`, `Disabled` or `Refused` with a fixed reason and a hashed destination ID, never an address.

| Condition | Result |
|---|---|
| Host feature `channels.telegram` or `channels.whatsapp` not enabled in the C26 `HostConfiguration` | `Disabled` (`feature-off`). The transport and store are never touched |
| The account is one of the host's reserved lanes (the alert bot, the WhatsApp Claude chat agent) | `Refused` (`reserved-lane`). The Rooms worker never polls an existing lane |
| A second route for the same channel and account | `Refused` (`duplicate-account`) |
| `transport.Live` is true and `channels.live` is not enabled | `Refused` (`live-not-approved`) |
| The store or bridge cannot open (relative, linked, foreign, held by another worker) | `Refused` (`open-failed`). Other routes still start |

**Owner gate for a live pilot.** Nothing in this PR is live. A real Telegram or WhatsApp delivery needs all of: a reviewed C27 transport implementing `IChannelTransport` with `Live = true`; a separately enrolled bot or agent account for Rooms (never the alert bot token or the chat agent key); the owner enabling the channel feature **and** `channels.live`; a protected receipt directory and store path; an active enrollment (`ChannelPolicy.Enabled`); channel grants and, for anything outbound, an egress grant. The live feature never enables a channel by itself. Disable by turning off either feature, revoking the grants or disabling the enrollment; the next command is refused.

Each worker runs `RunAsync` on its own task. A failed poll, a malformed or oversized batch (more than 64 events), a hung transport (abandoned at the poll timeout, 60 seconds by default), a send outage, a store fault or a room-service fault is recorded as a fixed audit code and contained in that worker. It never blocks another channel or the room service, and no exception escapes `HandleAsync` or `RunAsync` except the caller's own cancellation. Stop `RunAsync`, then dispose; a worker with an outstanding delivery keeps its lease until the delivery settles.

### Events

The transport returns `InboundEvent(bytes, verified)`. `verified` is the transport's own authentication of the account, sender and direct conversation, never a field of the event. The worker:

1. refuses everything while the enrollment is disabled, before parsing;
2. refuses an unverified event and a foreign sender **before** any durable step, so a forged copy cannot use up a real event's ID;
3. leaves ordinary text alone: only the exact `/room ` prefix is for Rooms. It is not claimed, answered, forwarded or audited;
4. refuses a command containing credential-like text (the host's `SecretScan.Matches` plus built-in Telegram bot token, GitHub, OpenAI-style, xAI, Google, Meta access-token, bearer and private-key patterns). A screen that throws counts as a match;
5. claims the event in the store (SHA-256 of channel, account, creator and provider message ID). A second delivery of the same event is `Duplicate` forever, across restarts and even if the C12 journal is reset. The bridge's own five-minute journal still applies underneath;
6. passes it to the C12 bridge and records the outcome.

A refused or duplicate event gets no acknowledgement from the worker. Delivery stays at most once: a crash after the claim leaves the outcome unknown, and the operator checks local history before sending a fresh command.

### Grants

`ChannelPolicy.Access(destinationId, room)` returns the host's current `ChannelGrant(GrantId, DestinationId, RoomId, Operations, Revision, ExpiresUtc)`. A command is refused unless the grant names this destination and room, includes the operation, has a revision of at least 1 and a UTC expiry in the future. Two pins make a stale grant fail:

- **Per command.** Every check within one command must see the same grant ID and revision. A grant revised between the bridge's checks refuses the command.
- **Per selection.** After `select`, other operations need the exact grant the selection was made under. A revised, reissued or replaced grant needs a fresh `/room select`.

Anything outbound with room data (`status`, `show`) also needs a live, room-wide C26 `Grant` from `ChannelPolicy.EgressGrants(room)` carrying `network.egress` and `ResourceScope(Destination, destinationId, Export)`. A grant for another destination, room, a single agent or turn, an expired grant or one that fails `Validate` is ignored. The egress grant is pinned per command too. `destinationId` is `ChannelWorker.DestinationId(destination)`: `chan-` and 40 hex characters of SHA-256 over the channel, account and creator, so grants and logs never carry a phone number or Telegram ID.

### Consent and screening before anything leaves

`show` content needs, in order: the channel grant and egress grant; the host's `ApproveExport` for that exact message and destination (no callback means no content); and a clean secret screen of the content. Then every outbound text, including status and fixed acknowledgements, is screened again and claimed in the store (`Claimed`, then `Sent` or `Failed`) before one transport attempt. A flagged text is withheld before any receipt or send (`delivery.secret-withheld`). A second attempt for the same event fails closed; an uncertain or failed delivery is never resent. The transport receives only the enrolled creator, never a destination chosen by a command.

There is still no route for starting, resuming, cancelling, publishing, tool use, exporting, approving or listing rooms. A channel cannot forward a credential into a room or out of one.

### Protected store

`ChannelStore` follows the C16 receipt store pattern: SQLite with WAL and `synchronous=FULL`, `application_id` `0x506F6543` (`PoeC`) and `user_version` 1, an owner marker and an exact schema comparison before any write. It refuses a relative path, a linked file or ancestor, a foreign or altered database and an unclaimed file with header IDs. It opens with exclusive locking, so a second worker on the same store cannot claim events. On Unix the file is created owner-only; on Windows it inherits the protected directory ACL that C27 provisions. Triggers keep the audit append-only and make inbound claims, ingress intents and delivery receipts undeletable and final once completed.

| Table | Holds |
|---|---|
| `inbound` | Event digest, channel, claim time and outcome |
| `ingress` | C12 `IngressAudit` (channel, actor, room, post key) and the committed room version. This is the protected local audit store C12 asks for: `FindIngress(postKey)` reconciles an intent against the canonical `postMessage` receipt |
| `deliveries` | Event digest, SHA-256 of the text, and state |
| `audit` | Time, channel, optional room ID and a fixed code |

The store holds no message text, creator address, account name, provider ID or credential. It grows by a small row per command; retention and backup are C27 decisions. Restoring an old copy or deleting it removes replay evidence: treat it like the C12 journal and the C28 policy store.

## Approved read connectors (C22)

`ConnectorRegistry` is the plug-in boundary for external **read** sources. An `IReadConnector` has only `Descriptor` and `ReadAsync(sourceId, limit)`: no send, write, list or account call.

- `ConnectorDescriptor(ConnectorId, Kind, Version, Sources, MaxItems, MaxItemBytes)` names 1–8 exact sources. Broad names (`all`, `any`, `everything`, `account`, `inbox`, `me`, `default`, `global`), path-like names and repeats are refused. At most 20 items of at most 4,096 UTF-8 bytes per read.
- `Register` needs a `ConnectorApproval` naming the connector, the descriptor's `Digest()`, one room, a non-empty approver and a future UTC expiry. A registration is never silently replaced. `Revoke` removes it.
- Each `ReadAsync(room, connector, source)` needs the approval's room, an unexpired approval, an unchanged descriptor, an approved source, and a live room-wide C26 grant carrying `tools.read` and `ResourceScope(Tool, connectorId, Read)`. The checks run again after the read; a revocation during the read releases nothing.
- Output must come from the requested source, within the item count and size, with non-empty IDs and UTC times, or the whole read is `Denied`. Credential-like items are withheld and counted. A slow (10 seconds by default) or failing connector is `Unavailable`.

Items are untrusted content. The registry never interprets them, and the host may post them only as room evidence by an operator action. Choosing and enrolling a real connector is C32 (#128) and needs owner approval.


## Operator commands

Use an explicitly enrolled private conversation. During local enrollment, choose a short alias such as `work` for a room, or copy its UUID from the local dashboard. On the phone, send `/room select work`, then `/room reply What changed?`. Only the exact prefix `/room ` starts a Rooms command. The phone has no inventory or room-name lookup.

| Command | Result |
|---|---|
| `/room select <alias>` or `/room <uuid> select` | Selects a permitted NonSensitive room for this transport account. Selection is local to the current worker and expires when it restarts. |
| `/room status` or `/room <uuid> status` | With separate status-disclosure permission, sends the selected room's UUID, state and current version to the enrolled creator. |
| `/room reply <text>` or `/room <uuid> reply <text>` | Sends an operator question to the selected room's participants through the v1 service. The service supplies the sender from the locally authenticated operator. A stale version needs a fresh operator command. |
| `/room show <sequence>` or `/room <uuid> show <sequence>` | Requests one room-wide message from the selected NonSensitive room. The channel requires a routing grant and independent approval of that exact immutable message for this operator and destination. |

The reply body is literal text. Only the selected room can receive it. Starting, resuming, cancelling, publishing, using a tool, reading a room inventory and agent-to-agent private correspondence are outside the channel's interface. A fresh accepted selection request clears the previous selection before checking the new room. If the alias or grant is invalid, select again before replying. Explicit UUID commands must match the current selection. Wait for the selection acknowledgment when switching rooms. A short command must have a transport timestamp later than the selection. An older selection cannot replace a newer one. If two different selections share a timestamp, send a fresh selection in a later second before using short commands, or use the explicit UUID form. The host must serialize inbound commands from the authenticated conversation in provider order.

C11 can enable fixed command acknowledgments with `acknowledgeCommands: true` when the creator opts in locally. A successful selection receives “Room selected.” and a successful reply receives “Reply posted.” A refusal, stale command or duplicate receives a fixed explanation. A duplicate confirms prior receipt only. No acknowledgment contains room data, quoted input or error details. An approved status or message is the entire response to that command. Unverified or indirect events, other senders, ordinary chat and disabled enrollment receive nothing. A busy worker, audit or transport outage, or uncertain post may also leave the phone without a response. Check the local post receipt before sending new instructions. C11 must rate-limit outbound delivery to the enrolled creator and use the same destination binding for acknowledgments. To provide an optional busy/unknown response for `Unavailable`, C11 must first verify the authenticated direct creator, exact Rooms command prefix and active enrollment independently. A busy bridge can return that result before parsing the event. Use one fixed plain-text response on a separately bounded sender to the enrolled destination. Never echo a transport address, raw error or message, and never resend an uncertain post.

## Routing and disclosure

C11 provides a separate, trusted transport worker for each enrolled account. Provision the account and creator identity independently of the first inbound message. The transport account identifier supplied to the bridge is a stable **nonsecret** routing name. The frozen `Caller` is the locally enrolled operator; a phone number or Telegram ID never becomes a room actor.

Pass only authenticated Telegram Bot API Updates for the enrolled bot. A message must contain ordinary user text from the enrolled creator in a private chat with the same numeric chat ID. Bot senders, groups, indirect/forwarded messages, edited updates, and non-text payloads do not route. For WhatsApp pass a single direct inbound text message from the enrolled account's authenticated API event after the transport independently verifies the creator. The bridge matches the enrolled creator against `from` and consumes the provider message ID and timestamp. Reactions, media, groups and forwarded messages stay outside the bridge. A missing or uncertain transport/creator verification must pass `transportVerified: false`. Never derive that argument from a field or claim in untrusted JSON. C12 parses fixture-compatible message shapes; C11 owns verifying the service, envelope account, authenticity, replay timestamps and private-conversation provenance on the actual transport. Demultiplex prevalidated commands on the trusted receiver or use separate enrolled accounts; do not start a competing poller on an existing chat lane.

Configure `roomAliases` on the local worker for this enrollment. Keys are unique case-sensitive ASCII strings, 1–24 characters, beginning with a lowercase letter and containing only lowercase letters, digits or hyphens. Use a short mnemonic the operator will remember. The bridge snapshots aliases when constructed; drain and replace it when changing the binding. Knowing an alias confers no permission.

The local grant resolver must bind consent to destination, actor, room, operation and, for content, the sequence. Keep that policy outside the chat. For a content export, the second callback `approveExport` additionally inspects the actual message immediately before delivery. It defaults to denial. Require a local operator approval for that exact message ID/content and external destination, apply the host's shared secret and classification policy, and recheck access when sending. Ordinary text may contain credentials even in a NonSensitive room. The returned message must match the requested room and sequence, use room visibility, and have no directed recipients. A missing approval sends nothing. Private and Restricted rooms cannot be remotely selected or exported. Status omits title, participants, content and internal diagnostics.

Telegram and WhatsApp/Meta process the creator's message, account information and timestamps externally before this component receives it. A reply becomes room content available to the room's permitted providers. An approved status or excerpt leaves the host and may be retained, backed up or forwarded by the platform or recipient. Local deletion cannot recall it. Send plain text to the bound destination with rich rendering, link previews, mention expansion and fallback recipients disabled. Keep transport tokens and receipts outside agent accounts and logs.

## Trace a remote reply

The v1 room history identifies a remote reply as an operator question. Configure the host's `recordIngress` callback before granting remote reply permission in a mounted system. Persist each `IngressAudit(Channel, ActorId, RoomId, PostKey)` in the host’s protected local audit store before completing the callback. Upsert idempotently using the room, actor and post key. A failed callback prevents the post. A recorded intent may still be refused or interrupted. Configure the optional `confirmIngress(ingress, version, cancellation)` callback to associate the same audit key with the exact room version returned by a successful post. That version locates the posted message. The callback shares the five-second delivery deadline. C11 callbacks must return their asynchronous tasks promptly and honor cancellation. A confirmation failure, timeout or cancellation preserves the committed result and the write-ahead intent. While a detached callback is pending the worker retains its lease. A duplicate event cannot repeat the post or either callback. For an intent with missing confirmation, an authorized host audit reader can reconcile it against the canonical store’s committed `postMessage` receipt by room, actor and idempotency key. Keep audit access local. The audit callback receives no message text, creator address, raw transport ID or credentials. The standalone fixture can omit the sink. Preserving ingress metadata directly in the shared transcript would require a later contract change.

## Replay and outages

The maximum inbound frame is 32 KiB. A complete command and a disclosed record are each limited to 4,096 UTF-8 bytes; v1 independently validates a posted message's encoded size. Authenticated delivery timestamps may be at most five minutes old and thirty seconds ahead. An accepted event identity binds channel, account, creator and provider message ID. Before selecting, posting or sending, the bridge records its SHA-256 and expiry in the account's local receipt journal. A resent or changed payload with the same unexpired ID cannot select another room or repeat a side effect. The v1 post idempotency key is also derived from that identity. After restart the surviving receipt prevents replay, but the selection is empty. A reply sent before reselection is refused and its event consumed. Send `/room select work`, wait for confirmation if enabled, then send your reply as a new message. Redelivering the original event returns Duplicate. A full window (1,024 unexpired receipts), unreadable/missing established journal, concurrent worker or clock rollback refuses work.

Provision a local, protected directory writable only by the host's operator/service identity. Restrict access to its parents, backups and file handles. The bridge checks directory links, acquires one exclusive per-account lease, flushes the next snapshot to disk, and atomically replaces the previous one. All-receipt deletion or restoration of an old backup destroys replay evidence. Before manual reset, stop the worker and wait more than 330 seconds on a trustworthy clock to expire the entire accepted timestamp window. For an interrupted first initialization the account files are `<account-hash>.json`, `<account-hash>.json.next` and `<account-hash>.json.lock` in the protected receipt directory. The stem is lowercase SHA-256 over the UTF-8 JSON array of the channel enum name and the stable account name. If the snapshot is absent and a lock remains, the bridge refuses to initialize. Stop all workers, verify the local directory/file ownership and account binding, correct the underlying disk/permission problem, and establish from provisioning records whether this was the first initialization. For a confirmed new account with no previously accepted commands, remove that exact `<account-hash>.json.lock` and any incomplete `<account-hash>.json.next`, and restart. For an established account or uncertain history, keep the originals for review; restore a known-current complete journal or follow the manual reset procedure above before removing the account files. Never copy a single lease or receipt file between accounts. Windows hardware power-loss and ACL testing of the deployed storage are C05/C11 integration gates.

Delivery is at most one attempt per accepted event. The receipt precedes all effects, so a crash may leave the result unknown. After failure, inspect the local room history and send a fresh command if needed. Status/content send failure does not roll back a room, schedule provider work or pause local service. The remote worker is independent of the scheduler. It rejects a concurrent delivery as busy and applies a five-second deadline. If the caller times out or cancels before the service or sender finishes, the bridge retains its exclusive lease and refuses further commands and disposal until that operation settles. The actual transport must honor cancellation and use bounded network timeouts. A close or enrollment change requires C11 to stop/drain and dispose the worker. Never give the channel a general room-control, notification-routing or effect-execution interface.

## Checks and integration

Run `dotnet run --project tests/Poe.Collaboration.Channels.Tests -c Release`. The tests exercise both native event shapes through the same public bridge, a temporary receipt journal, a synthetic v1 service and an in-memory sender. The C22 checks drive fake Telegram and WhatsApp transports through `ChannelWorker` and `ChannelHost`: verified creator, replay across restart and journal reset, wrong room, stale grant, delivery outage and hang, secret screening and consent, the ACL drill, store protections, host gates and the connector boundary. They require no accounts, credentials, phone numbers, network, provider or paid service.

C27 (C11's successor for host composition) owns the host reference, the real authenticated `IChannelTransport`, feature configuration, the reserved-lane list, protected directories and ACLs, the local consent UI, grant issue and revocation, and confirmation that the ordinary Claude lane and existing notifications keep their delivery behavior. A real Telegram or WhatsApp delivery requires separate operator consent, reviewed deployment configuration and independent verification. This implementation is new to poe-win and imports no Linux implementation. [Epic #32](https://github.com/saljoki/poe-win/issues/32)
