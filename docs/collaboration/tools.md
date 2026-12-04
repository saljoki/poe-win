# Shared room tools

The first live Rooms pilot grants zero external tools. The C07 assembly references `Poe.Contracts` v1 and provides an in-memory read gateway. It exposes no process, filesystem reader, listener, account, credential or effect executor. C11 can connect a synthetic `McpPeer` to a `ReadGateway` backed by `FixtureCatalog`. Run `dotnet run --project tests/Poe.Tools.Mcp.Tests -c Release` to exercise that configuration.

| Tool | Argument | Data available |
| --- | --- | --- |
| `fixture_read` | `path` | Literal relative path from the bound project's synthetic file map. |
| `fixture_search` | `query` | Text matches within that project, up to twenty file names in ordinal order. |
| `room_message` | `id` | Same-room broadcasts or directed messages visible to the bound agent. Private and missing IDs produce the same result. |
| `room_evidence` | `id` | Synthetic evidence identified by room and UUID. |

## MCP compatibility

The in-memory peer pins MCP **2025-06-18** to reproduce the existing client/server handshake and tools acceptance fixtures. It supports initialize, the initialized notification, ping, tools/list, tools/call, optional request metadata, cursor-based discovery, correlated error replies and cancellation notifications. Unknown notifications have no response. Both the cancellation notification and the cancelled request finish silently. Cancellation ends only the matching waiter. Other waiters can still collect the original read. Later protocol revisions, including 2025-11-25, require a separate compatibility check. No native Claude Code or Codex binary is pinned or tested for Rooms, so their negotiated revisions are unverified. Record the executable version and negotiated revision from each explicitly approved disposable pilot before enabling it. [MCP 2025-06-18](https://modelcontextprotocol.io/specification/2025-06-18) · [MCP 2025-11-25](https://modelcontextprotocol.io/specification/2025-11-25)

Frames are limited to 8 KiB. The gateway accepts exactly one named nonempty string, at most **256 UTF-8 bytes** with no control characters. The tool schema documents the byte limit because JSON Schema's maxLength counts characters. Metadata and notification content grant no authority. The output ceiling of 4 KiB includes the truncation notice. Returned text is untrusted data. Audits include actor, room, an allowlisted tool name or a fixed placeholder, and an outcome code.

## Authorization, budget and replay

The verified host supplies a distinct gateway and immutable actor, room, project, provider, agent, turn and policy binding for each turn. Its grant callback must return the current authenticated binding, classification, capabilities and explicit tool allowlist. Dispatch and every delivery, including cached results, require a current grant. A temporary revocation during a read withholds the output. When the same grant returns, the host can collect the original outcome without another execution. Revoke the binding at turn closure and release its gateway and receipts. These in-memory read receipts do not survive a process restart.

For an MCP tools/call the gateway constructs the canonical v1 ToolRequest with its bound room, agent, turn, effect Read, exact tool and named text arguments. It temporarily uses the fixed operation namespace `4c72a3f5-1f06-4cae-b638-9235eb74197d` as the idempotency key, computes `ToolRequest.ComputeDigest()`, takes the first 16 SHA-256 bytes in network order, then sets UUID version 8 and the RFC variant. It inserts that UUID into the final request and computes the complete digest for receipt comparison. JSON-RPC IDs, metadata and JSON member order are absent from the derivation. Changed arguments give a distinct logical operation. A direct host call with a reused key and different canonical digest conflicts.

A gateway permits up to 32 unique reads and retains at most 32 receipts. The same turn permits at most 128 delivery attempts, including retries. After reaching the unique-read limit, an identical replay can still collect the original result within the delivery limit. Concurrent identical operations share a deadline and execution. The five-second deadline bounds the response even if a synthetic reader delays cancellation. A failed or timed-out operation keeps its receipt for this turn. A repeat of the same call returns that failure even if the reader has recovered. A new turn starts with a fresh gateway and can try the read again. A late result cannot replace timeout. An actual runtime must also terminate the underlying reader; application cancellation alone cannot establish containment. Fixed schemas, the room policy, a protected provider boundary, authentication and the transport/host gate must all be independently enabled before any real reader can be composed.

## Future approval binding

C07 compares the frozen `ActionDecision` with a canonical write `ToolRequest`, verifies the host's actor, room, project, provider, agent, turn and policy binding, authenticated decider, exact post-decision room version and expiry. This comparison reserves nothing. C02 owns atomic `ClaimApprovedActionAsync`, consume-once settlement and Unknown recovery. C05 owns rechecking current policy and entitlement. C11 must not wire an approval, filesystem or write route on the strength of these fixtures. No write executes even when the synthetic approval matches. [Contract](contracts.md) · [C07 issue](https://github.com/saljoki/poe-win/issues/39)
