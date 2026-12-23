# Agent inventory

C13 provides a private, durable inventory for the Windows host. An operator can enroll an existing host-approved identity, inspect its current provider capabilities, entitlement and health, and enable or disable its use. Enrollment starts disabled. Multiple agent IDs may share a provider, model and execution profile. Each agent needs its own enrollment ID. The inventory uses the adapter's discovery and health probes. It never starts a provider turn.

## Host composition

Supply an authenticated operator ID, a dedicated open SQLite connection to an operator-private database, a resolver for immutable host enrollment IDs, and the host credential detector. The caller owns the connection and file lifetime. C27 must open and protect the database, journal and containing directory before constructing the inventory. Give each inventory instance its own connection. The database rejects a different operator, a foreign application ID, an unknown format, and an unmarked database that already contains tables.

The resolver returns a trusted registration and its existing adapter. The browser cannot supply either object. A binding identifies one agent, provider, model, execution profile and maximum set of advertised capabilities. Those fields must stay fixed for the lifetime of the enrollment. A changed identity or ceiling makes an existing entry stale. Supply a distinct, previously unused agent and enrollment ID to register its replacement. Entitlement, provider availability and the operator's enabled setting can change. The host must return an absent or denied enrollment immediately after revocation. A disabled or explicitly denied host binding stops discovery and health probes. The registry checks the binding before discovery, before health and after health returns. Revocation aborts the pending enrollment, enable or roster operation. An enabled host binding with unknown entitlement can be staged as a disabled entry. Enabling it or admitting it to a roster requires current permission. Inspecting an entry the host has revoked returns its disabled status with an empty capability set from host metadata alone.

SQLite persists opaque enrollment, agent, provider and operator IDs, a SHA-256 fingerprint of the binding, revision numbers, enabled bits and an ordered change log. The database stores no raw model/profile strings, credentials, adapter options or room roles. The inventory checks the host's credential detector before accepting display metadata. It discovers display information afresh using the matching host binding. Unexpected adapter errors produce a bounded unavailable response. An opaque ID identifies an entry and confers no authority.

## Operations

- Enroll using the existing host enrollment ID. Duplicate IDs fail without appending an audit entry.
- List inventory entries using a bounded page size and the last returned agent ID as the exclusive cursor. Inspect an entry to discover capabilities and health. An adapter may report fewer capabilities than its host-approved ceiling. An expanded or mismatched report is refused.
- Change an entry using its current revision. Enabling requires current host and provider permission, enabled status from both, and ready health. Disabling works when the enrollment is offline or revoked. A successful change increments the revision and appends exactly one actor-attributed audit event in the same transaction. Repeating the current setting with the current revision adds no event. The change log pages by increasing sequence.
- Prepare an in-process roster with an opaque room ID, roles, expected registration revisions and requested capabilities. Every participant must be distinct, enabled, healthy and currently permitted for the requested capabilities. The registry checks the host binding again after asynchronous probes and the final persisted revisions together. A role belongs only to this room's provisional selection. Preparing another room with the same agent changes no existing selection.

## Compatibility and integration

The default participation limit is two. The constructor accepts two to eight, the contract's `RoomSpec.MaxSeats`, and refuses any other limit. The Alpha and synthetic rooms use three. The desktop Roundtable uses two. The existing v1 Room API still enforces its two-seat contract. The host consumes the local roster in process.

The limit counts the seats in one roster. It does not count enrolled agents and is never stored. An inventory with more than eight agents opens as before, keeps every agent enrolled, and can offer any of them to a room of up to eight.

The [v2 contract](../specs/rooms-v2-contract.md) also defines `AgentDescriptor` and `IAgentRegistry`. No product code uses them, so the inventory does not implement them. The Alpha and synthetic rooms build C28's `AgentPolicyPin` instead. It has the same identity digest, and also carries the terms, billing and isolation that policy needs. The host makes the pin from the observed registration, the entry's current revision, and its own capability codes and account reference. The inventory does not hold those last two. Before each turn, policy compares the pin's digest and revision with those recorded when the room was admitted.

C15 owns scheduling. Before dispatch C28/C27 must authenticate the caller and reauthorize the exact principal, project, room, turn, identity, capabilities and current approvals. An inventory revision captures operator changes. Entitlement, health and room-specific grants must be checked again at dispatch. No native enrollment, paid fallback, model call, host route or UI control is activated by this component.

Run the offline suite with `dotnet run --project tests/Poe.AgentRegistry.Tests -c Release`. It uses a temporary database, existing synthetic adapters and deterministic provider doubles.
