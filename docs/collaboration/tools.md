# Shared room tools

C07’s pre-freeze fixture exercises a proposed read-only broker for Poe Rooms. The first live Rooms pilot has zero external tool grants. The four tools below exist only in the test executable, using synthetic data in memory. The configuration of the overnight agents stays independent.

## Run the fixtures

With .NET 10, run the following from the repository root.

```sh
dotnet run --project tests/Poe.Tools.Mcp.Tests -c Release
```

The wire fixture exchanges JSON-RPC 2.0 messages entirely in memory. It exercises the MCP 2025-06-18 initialize response, initialized notification, discovery, input schemas, text content, error responses and request correlation. The executable opens no socket, reads no project or room files, launches no subprocess and contacts no provider.

| Fixture tool | Single required argument | Resolved scope |
| --- | --- | --- |
| `fixture_read` | `path` | A literal key inside the caller’s enrolled synthetic project |
| `fixture_search` | `query` | A literal text match limited to the same project, returning at most twenty fixture names |
| `room_message` | `id` | A broadcast or a message addressed to the verified participant in that room |
| `room_evidence` | `id` | Synthetic evidence belonging to that room |

## Authorization and results

The fake host supplies the actor, room, turn, project, provider and policy binding independently of JSON input. Before listing tools, reserving a request or releasing cached data, the broker checks the current binding, non-sensitive classification, provider capability and explicit tool grant. It checks the grant again before delivering a newly completed read. The executor receives only scope and one validated argument. Frame, input and output bounds are measured in UTF-8 bytes. Unknown keys, duplicate properties, a caller-supplied credential or scope, alternate effects, absolute paths and traversal components are refused. A private message and a missing message have the same outward lookup outcome.

An MCP correlation ID belongs to the wire connection. The trusted host supplies an independent idempotency key. Concurrent identical calls share one execution. Different callers, turns or arguments cannot use its receipt. An explicit five-second fixture deadline bounds the returned result even when the harmless synthetic executor delays cancellation. A settled timeout cannot be overwritten by a late result. Tool output is an untrusted text content block. No output parser can turn its text into another call, an approval or a capability. The audit records only the bound actor and room, allowlisted tool identifier and outcome.

## Future effects and handoff

The separate approval fixture models an authenticated operator decision for an exact request. Its binding covers actor, room, project, provider, turn, policy, idempotency key, tool, arguments, effect, post-decision room version and expiry. The tool broker computes the request digest itself. One caller can reserve the decision while a matching grant remains active. Revoked, changed, expired and consumed decisions refuse. Reservation in the fixture is the entire effect. The executable has no writing, publishing or shell tool.

After #33 and the #37 policy review land, C07 must rebase, use the canonical request digest and C02’s protected claim/settlement and Unknown recovery protocol, and bind the verified C03 turn to C05’s approved execution boundary. The in-memory receipt map does not supply process-crash durability. An actual reader needs object-handle protection against link replacement and a bounded streaming result. C05 must also contain or terminate any executor that ignores cancellation. Check the specific provider’s entitlement and tool restrictions before enabling its adapter. C11 owns explicit, feature-gated host wiring. No published service, stdio server or live client compatibility is claimed here. [C07 issue #39](https://github.com/saljoki/poe-win/issues/39) · [Rooms epic #32](https://github.com/saljoki/poe-win/issues/32)
