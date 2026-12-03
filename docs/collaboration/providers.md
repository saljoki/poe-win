# Rooms provider eligibility and native adapter fixtures

**Release decision, 2026-12-03.** Both live registrations remain disabled. The default provider for Rooms development is synthetic. No real model invocation, account check, credential extraction or billing check was performed. The operator must establish that the proposed use is permitted for the specific product, account, credential mode and deployment before the launcher can mark a registration eligible.

## Evidence for an operator decision

| Provider and mode | First-party evidence | Decision for this release |
| --- | --- | --- |
| Claude Code with a personal subscription | Anthropic describes subscription OAuth as intended for ordinary use of its native applications. Its guidance directs developers building products that interact with Claude toward API keys or supported cloud providers and prohibits offering Claude.ai login or routing personal-plan requests on behalf of users. [Claude Code legal and compliance](https://code.claude.com/docs/en/legal-and-compliance) | A personal login establishes ownership of a session. Permission for this unattended, multi-provider orchestration remains unverified. Leave the adapter off. Never ask for, copy or forward the user's Claude OAuth credential. |
| Claude Code unattended execution | Print mode can load hooks and MCP configuration from the current directory and personal profile without an interactive trust prompt. The documented bare mode skips discovery, bypasses OAuth/keychain access and still supplies tools unless restricted. [Claude Code headless guide](https://code.claude.com/docs/en/headless) | Bare mode cannot establish a keychain-backed subscription-only design. Never switch to a billable API or third-party provider to get the process to start. |
| Codex CLI with ChatGPT sign-in | OpenAI distinguishes ChatGPT sign-in from separately billed API keys and recommends API-key authentication for programmatic CLI workflows. Enterprise admins can authorize Codex access tokens for trusted non-interactive workloads under enterprise controls. [Codex authentication](https://developers.openai.com/codex/auth/) | There is no recorded consumer-plan entitlement for this Windows Rooms integration. A separately approved qualifying enterprise workflow needs its own scoped review. A working CLI, plan name or successful login cannot supply that approval. |
| Codex CLI unattended execution | The non-interactive CLI supports machine-readable event streams with agent-message, tool, error and usage events. Some events carry reasoning or command details. [Codex non-interactive mode](https://developers.openai.com/codex/noninteractive/) | Enable only an identified official client and version after its event stream, tool restrictions and Windows process boundary have passed a disposable non-sensitive pilot. |

Before changing an entitlement, record reviewer, decision date, source URL and applicable policy revision, account category, credential type, exact permitted workflow, CLI version, allowed model, classification, expiry/recheck trigger and operator consent. Record only nonsecret evidence and safe identifiers. Any ambiguity, expired approval or changed scope disables the registration. Paid API use requires an explicit, separate enrollment with a budget and a fresh approval under the applicable agreement. Usage limits, loss of authentication and a failing CLI stop the turn.

## Offline acceptance harness

Run from the repository root using .NET 10.

```sh
dotnet run --project tests/Poe.Providers.Tests -c Release
```

The standalone executable launches only itself, in an empty per-call directory with an isolated test home and synthetic inputs. It passes a multiline Unicode prompt through stdin, terminates input explicitly, captures both pipes concurrently and reaps its process. It has no external executable selector, provider dependencies, network calls or project references. The fake clients check the text-only/structured-output switches, disabled tools, ephemeral sessions and prompt transport as separate command-line arguments. These checks do not validate a live binary or its effective permissions. The readiness byte and machine-readable auth/limit codes are fixture controls. Live clients must use the verified protocol and error metadata for their pinned version.

| Observation exercised | Expected outcome |
| --- | --- |
| Claude-style final JSON and Codex-style JSON Lines with a terminal event | Return the designated visible answer. Each provider's measured input and output counts are independent. Missing counts remain unknown. |
| Missing terminal output, malformed JSON/UTF-8, an unexpected tool event or a nonzero exit after apparent success | Refuse the result. Never publish a partial answer or treat startup diagnostics as model output. |
| Oversized stdout or stderr | Drain the streams with bounded retained buffers and fail. Fixture caps are 128 KiB stdout, 4 KiB stderr and 64 KiB UTF-8 for visible text. Preserve process-level deadline and cancellation. |
| Explicit auth or quota stop, arbitrary failing exit containing quota-like text | Distinguish recognized provider stops from generic failure. Free-form model content cannot set the stop state. Return safe codes without raw diagnostics. |
| Synthetic secret seeded in the parent test environment and emitted in stderr | Child rejects leaked credential variables. No observation contains the diagnostic canary, raw stderr or a native session handle. |
| Caller cancellation and elapsed deadline | Both stop a live waiting fixture and reap it. Their reported outcomes differ. Whole-tree cleanup across broker death remains a C05 native gate. |
| Disabled or unverified registration, requested tools, native session resume or automatic paid fallback | Refuse before starting a process. No provider switch or retry. |

## Bind to C01 and C05

The fixture corpus precedes contract freeze. Once C01 lands, route it through the actual C04 adapter and C05 trusted launcher. Replace the fixture observations with the reviewed turn and status types. Resolve provider, model, execution profile and effective capabilities from a trusted registration. The room's assigned role and purpose describe a task; they never select account authority. Require explicit entitlement, a current policy, an unexpired deadline and a capability subset before creating a process. The first pilot grants zero tools and repository writes. Unknown capability discovery, unavailable containment or ambiguous billing refuses the turn.

Use a fresh process and a bounded room-specific context each time. If a future release permits session resume, bind opaque session references to room, agent and profile in protected state and keep them out of the transcript. Verify real native error and usage fields with approved synthetic or redacted evidence. Treat intermediate and reasoning events as private. Test in a disposable Windows environment and confirm descendant cleanup, denied protected-file access and actual network/tool isolation. Those tests, independent review and an operator-approved pilot are still outstanding.

The existing overnight code supplied the separation between broker, CLI and provider stops. The pinned Linux wrappers also separate prompt transport from runner-owned diagnostics. These references describe existing deployments with their own credentials and policies. [Windows overnight CLI](../../src/PoeWin/SubscriptionCli.cs) · [Windows broker](../../src/PoeWin/AgentBroker.cs) · [Pinned Linux wrapper](https://github.com/Saljoki/poe/blob/9c4d31946ab816d41e79e4fb67e9a8b33f6e6f05/lib/agents.sh)
