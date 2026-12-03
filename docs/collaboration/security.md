# Poe Rooms threat model

**Decision for wave 0.** Rooms may run synthetic, offline fixtures on a disposable machine. Live providers, shared tools, paid fallback and publication remain disabled. This document defines what C05 must enforce before C11 can compose a room. No Windows Rooms launcher or wire contract ships in this change.

## Assets and trusted parties

The operator authorizes a room's classification, participants, visibility and policy version. The coordinator owns the room store, approved actions, policy and session bindings. SYSTEM, local administrators, the installed trusted coordinator and the OS are inside this boundary. The model, provider process, peer answers, repository text, tool output, browser requests and IPC frames are untrusted. A compromised administrator or Windows kernel is outside this model.

Publisher credentials, GitHub authority, overnight agent logins, chat tokens, live-session history, operator credentials and other rooms' messages are separate assets. A provider may receive only the authorized visible context for its current turn. Confidential contents the operator submits to an external provider would leave the machine. Start with non-sensitive data and synthetic providers.

| Boundary | Trusted decision and evidence required |
| --- | --- |
| Room → agent | Resolve room, turn, agent, authorized provider, expected SID, allowed data and expiry from protected state. Bind authorization to an immutable policy version and one pending turn. Reject a second claim, stale decision, expired ticket or actor supplied by the model. Anonymous room IDs provide no authority. |
| Agent → peer | The coordinator selects recipients and builds the context snapshot from visibility rules. First assessments stay separate until the engine releases them. A direct message to one agent must stay out of every other agent's context, artifacts, UI feed and diagnostics unless policy authorizes disclosure. |
| Provider → host | Enrollment must reserve a separate ordinary collaboration identity and compare its SID against publisher, supervisor, worker, overnight author/reviewer, operator, chat and live SIDs. Give each active room an independently enforceable OS isolation identity. A shared Windows account with ordinary Modify access to every room fails this requirement, even if the scheduler runs rooms serially. |
| Provider → filesystem | Release only bounded read-only inputs through protected local objects or brokered frames. Keep scratch, where required and approved, private to the room and disposable. Deny provider reads and writes to policy, control, artifacts belonging to other rooms, credentials and store. A later artifact importer receives bounded bytes into trusted storage and verifies a coordinator-calculated hash. It must never open a path chosen by a provider under elevation. |
| Peer text → tools | Treat suggestions, file names, links, “approval” text and apparent role labels as content. The read-only pilot has zero tool and write grants. C07 must independently identify the actor and check effect, scope, expiry and approval against protected state before a future operation. Credentials and publication capability never cross this boundary. |
| Process → network | The offline fixture needs no network. An allowlist in a prompt, a CLI tool switch, an empty credential store and a successful login each prove different things from OS egress enforcement. Live use requires evidence for the exact vendor executable, OS isolation mechanism and approved destinations, plus explicit entitlement for third-party orchestration. Missing support or authorization returns Denied before launch. |
| Pipe → coordinator | Use a fresh first-instance, local-only pipe, locked server ownership, per-turn DACL and kernel-authenticated peer SID. Validate both endpoints before handing over protected context. Match one-use ticket, generation, deadline and turn; reject remote clients and unauthorized local accounts. Bound length before allocation, enforce read deadlines, reject incomplete frames and never dispatch an unrecognized frame. |
| Provider → audit | Accept only the declared visible answer and bounded diagnostics. Persist coordinator-assigned identity, sequence, effective policy, outcome and exit reason. Exclude raw stderr, prompts, credentials and hidden reasoning from operational logs. Keep unknown usage unknown. A provider-reported success never grants new permissions. |

## Process lifetime and recovery

Configure a noninheritable kill-on-close Job Object, prohibit breakaway, attach at creation, and inspect the suspended process before its first instruction. Check the executable identity, effective token, actual room isolation, inherited handles and job membership. Convey a fresh environment by allowlist. Only narrowly scoped pipe handles may cross the boundary. Standard-user status alone does not limit an account to one workspace.

Cancellation, timeout, a broken broker connection or coordinator exit must close the last job handle and retire the entire process tree. Kill-on-close cannot prove a process was inside the job at creation. The drill must observe actual child and grandchild process handles as positive controls, then verify they all signal, including after abrupt supervisor exit. A persisted claim whose completion cannot be proven becomes Unknown/Paused for operator recovery. Never relaunch a turn automatically after an ambiguous stop.

Missing isolation, unsupported OS behavior, an unexpected SID, unreadable policy, or a failed suspended-token check must end the attempt before the provider starts. The launcher must have no unrestricted retry. C11 should verify no process, network request, provider call, charged fallback, result event or grant survives a refused launch.

## Distinct deployment gates

| Gate | Evidence and owner |
| --- | --- |
| Offline Windows primitives | C05's isolated drill tests actual SID-gated file opens and a local pipe against synthetic objects. The default portable fixture covers framing. See [drill procedure and limits](windows-runtime.md). |
| Frozen contract | C01 lands after review. C05 then binds launch, cancellation and typed outcomes to it. C04 uses a fake provider until that boundary is available. |
| Native Rooms integration | C05 and C11 prove per-room token and resource isolation, other-role exclusions, release-safe storage, egress policy and process-tree death against the real launcher. Existing overnight worker results belong to a different identity and application. |
| Independent review | A reviewer other than the C05 builder examines the design, implementation and failure observations at the proposed SHA. Record unresolved gaps and keep the affected functions off. |
| Operator release | C11 records signed-out and post-reboot evidence separately on Windows 11 Pro x64 and verifies provider terms and explicit consent before a non-sensitive pilot. No provider login or deployment is part of this PR. |

## Provenance

The Linux security reference supplies three design constraints used here: privileged code owns policy, the agent has no publisher credential, and untrusted data crosses a narrow boundary as bytes. Rooms uses Windows SID/ACL, pipe and Job Object controls. [Pinned Linux security model](https://github.com/Saljoki/poe/blob/9c4d31946ab816d41e79e4fb67e9a8b33f6e6f05/docs/security.md)

The Windows overnight broker demonstrates local pipe ACLs, client-side server ownership checks and bounded frames. The worker demonstrates create-time job attachment, suspended-token checks and a constructed environment. Their worker SIDs, provider permissions and larger payload limits belong to the existing workflow. [AgentBroker](../../src/PoeWin/AgentBroker.cs) · [WindowsJob](../../src/PoeWin/WindowsJob.cs) · [WorkerPackageToken](../../src/PoeWin/WorkerPackageToken.cs) · [WorkerEnvironment](../../src/PoeWin/WorkerEnvironment.cs)
