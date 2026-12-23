# Remote workers (C31)

Status: **off, not routed, tested only with simulated workers.** No Poe host creates this module, and it has no listener, socket or address of its own. [Issue #127](https://github.com/saljoki/poe-win/issues/127) holds the proposed trust boundary, which the owner has not yet approved for a live machine.

Code: `src/Poe.Runtime.Remote/`. Tests: `tests/Poe.Runtime.Remote.Tests/`.

A host can send one text turn to a provider that runs on another machine. The host sees an ordinary `IProviderAdapter`. The worker machine runs its own `IProviderAdapter`, signed in on that machine.

## Trust boundary

Two machines, both run by the same operator, on a private network. Use synthetic or non-sensitive rooms.

| | What it is trusted with | What it is not |
| --- | --- | --- |
| Host | Choosing the work, policy, enrolment, the room's record | Reaching the worker's sign-in, files, shell or tools |
| Worker | Reading the context of a turn it is given, and answering | Anything about another room, another worker or the room's state |
| Network | Nothing | It can delay or drop traffic, which ends as Unknown |

**A compromised worker can read every context it is sent, and it can invent an answer.** It can also lie about usage, run a turn twice in private, or claim that a turn was refused, stopped or failed. Nothing here detects that. Treat a remote answer as untrusted text, like any provider's. What a compromised worker cannot do is answer for another worker, another attempt or another room, answer twice, answer after revocation, or give a code that steers the host.

A compromised host can send any text to the worker's provider within the worker's own ceiling. It cannot ask for a tool, a command, a file or a longer budget, because there is no message for it.

Provider credentials never cross. No message has a field for one, unknown fields are refused, and the host's own credential screen runs on the context before it leaves and on the answer when it arrives. The worker screens its answer first. A screen only finds what it recognises.

## How a turn runs

1. The caller hands each side one end of a stream. The host is the TLS server and the worker is the client. Both must use TLS 1.3, and each accepts only the other's exact certificate. Names, issuers and revocation lists play no part. A certificate outside its dates is refused, and a connection closes when the other side's certificate runs out.
2. The worker offers one agent. The host refuses the connection unless that agent, provider and model are enrolled.
3. For a turn, the host checks the enrolment, connection, capability and context. It then asks its own authority for the live claim token and the policy decision. The decision must grant what the turn needs: `turn.structured` if the turn asks for structured output, `turn.text` if it asks for nothing. Any refusal stops here with nothing recorded or sent.
4. The host records the attempt, then sends one grant. The grant binds the worker, enrolment revision, room, turn, agent, claim token, the SHA-256 of the exact request, budget, issue and expiry times, and a random attempt ID.
5. The worker checks every field itself, records the attempt, then starts its provider. A grant it has seen before is refused, even after a restart and even once the old record has been removed.
6. The host accepts one answer: on the same connection, for the same attempt and grant. It asks its authority again, checks the time, records the outcome, and only then returns the text. If the deadline passes or you cancel before the outcome is recorded, the text is dropped.

A claim is used once. A turn whose stop was confirmed can run again under a new claim. After any other ending, the operator must ask for a new turn. Nothing is retried, moved to another worker or sent to a paid route automatically.

## Enrolment and revocation

1. On each machine, create a certificate with a private key that stays there. `RemoteIdentity.Pin` gives the value to exchange.
2. On the host, `Enroll` records the worker's ID, pin, agents and capabilities and returns a revision. The new revision is off.
3. Give the worker its ID, that revision and the host's pin.
4. `SetEnabled` turns the worker on.

A revision never changes. To change an agent or a certificate, enrol again: the old revision stops counting at once. Only plain text turns can be enrolled.

`Revoke` is one durable step. When it returns, the worker's connection is closed, its open attempts are recorded as Unknown and nothing it sends can be published. A connection that was still being set up can no longer join, and closes at the handshake limit at the latest. The revision cannot be switched back on, and its certificate cannot be enrolled again. If the record cannot be written, `Revoke` fails: the connection is closed all the same, but the worker may reconnect, so fix the disk and revoke again. Turning a worker off has the same immediate effect but can be undone. If the feature itself is off, these calls are refused, so turn it on to revoke; nothing can connect until the caller supplies a stream.

**Restoring an older copy of the host's database brings back a worker revoked since then.** After any restore, check `Workers()` and revoke again.

Revocation does not reach into the worker. It closes the connection, and a sound worker then stops its provider. A compromised one keeps what it has already read.

## What the operator sees

Every `remote.` code is fixed text. A `provider.` code comes from the worker's provider and is shown once it has been screened, up to 128 characters. `RemoteHost.Attempts()` lists the host's records, `RemoteWorker.Runs()` the worker's, and `RunLinkAsync` and `RunAsync` return why a connection ended.

| Result | Code | Meaning | Next step |
| --- | --- | --- | --- |
| Denied | `remote.disabled`, `remote.host_stopped` | The feature is off, or the host is stopping. | Nothing ran. |
| Denied | `remote.worker_offline` | No current connection from that worker. | Check why its connection ended. |
| Denied | `remote.worker_disabled`, `remote.worker_revoked` | The enrolment does not count. | Enable it, or enrol a new certificate. |
| Denied | `remote.agent_refused`, `remote.capability_refused` | The worker is not enrolled for this agent, model or capability, or does not offer it. | Correct the enrolment. |
| Denied | `remote.policy_denied`, `remote.claim_missing`, `remote.request_sensitive` | The host's own checks refused. | Nothing was sent. |
| Denied | `remote.claim_used`, `remote.turn_used` | This claim or turn has had its attempt. | Ask for a new turn. |
| Denied | `remote.busy`, `remote.history_full` | A limit was reached on either side. | See [Limits](#limits). If `Attempts()` lists the turn, the worker refused it and the turn is spent: ask for a new one. Otherwise wait and try again. |
| Denied | `remote.grant_mismatch`, `remote.grant_expired`, `remote.request_mismatch`, `remote.budget_refused`, `remote.clock_skew` | The worker refused the grant and did not start. | Compare the two machines' enrolment, ceiling and clocks. |
| Denied | `remote.store_unavailable` | The attempt could not be recorded, so it was not started. | Fix the disk. |
| Denied | `remote.authority_changed` | The turn ran, but the claim or policy changed meanwhile. The answer was dropped. | Decide whether to ask again. |
| Cancelled | none | You cancelled and the provider confirmed that it stopped. | The turn may be resumed. |
| Failed | `remote.finished_late` | You cancelled but the provider finished anyway. The answer was dropped. | The turn is spent. |
| Failed | `remote.result_sensitive`, `remote.result_too_large`, `remote.budget_exceeded` | The answer broke a rule and was dropped. | Read the worker's record. |
| Failed, Denied, UsageLimited, AuthRequired | `provider.…` | The provider itself ended the turn this way. | Fix the cause on the worker's machine. |
| TimedOut | `remote.deadline` | The time ran out before the turn was sent, or before its answer could be recorded, and the worker confirmed that its run had ended. | Ask for a new turn. |
| **Unknown** | `remote.link_closed`, `remote.link_replaced`, `remote.peer_timeout`, `remote.write_timeout`, `remote.dispatch_uncertain`, `remote.host_stopped` | The connection was lost, or the host stopped, with work open. | Look at the worker's own record. |
| **Unknown** | `remote.stop_unconfirmed` | A stop was asked for and not confirmed. | Check that the provider has really ended. |
| **Unknown** | `remote.worker_revoked`, `remote.worker_disabled`, `remote.worker_changed` | The enrolment ended with work open. | |
| **Unknown** | `provider.diagnostic`, `provider.…` | The provider failed, or gave an answer that broke the contract. | Read the worker's record. |
| **Unknown** | `remote.grant_replayed` | The worker had already seen this attempt, claim or turn. | Check whether an old backup of the host was restored. |
| **Unknown** | `remote.recovered_unknown` | The host stopped without settling this attempt. | |
| **Unknown** | `remote.result_refused`, `remote.frame_…`, `remote.version_unsupported` | The worker broke the protocol. | Treat the worker as suspect. |
| **Unknown** | `remote.store_unavailable` | The outcome could not be recorded, so it was not published. | Fix the disk, then restart the host. Until then the attempt keeps its place. |
| **Unknown** | `remote.internal` | A fault in this module. | Report it. |

An Unknown pauses a v1 room, as it does for any seat. It is never retried.

A worker's own diagnostic passes only if it starts with `provider.` or is one of a few fixed codes. Anything else becomes `provider.diagnostic`, because some codes steer a host: `attended.approval_stale`, for example, puts a turn back in the queue. The original code stays in the worker's record.

If a connection never forms, `remote.peer_unverified` means the certificate is not the pinned, enabled one or is out of date. `remote.enrollment_mismatch` means the two sides disagree about the ID or revision. `remote.provider_unavailable` means the worker's own provider is off or did not answer. `remote.connections_full` means the host is at its limit. `remote.handshake_timeout` and `remote.handshake_failed` cover any other failure to connect. The refused side often sees only `remote.link_closed`.

## Limits

| Limit | Default | At the limit |
| --- | --- | --- |
| Connections, unfinished handshakes included | 4 | The new one is closed at once. |
| Open attempts: per worker, in total | 1, 4 | Denied, `remote.busy` |
| Records kept on each side | 1024 | The oldest ended, expired record goes. If there is none, `remote.history_full`. |
| One encoded result | 64 KiB | Failed at the worker. The host closes the connection if one arrives. |
| Handshake, one write, one whole frame | 10 s, 10 s, 30 s | The connection closes. |
| Confirming a stop | 15 s | Unknown |
| Clock difference | 30 s | Refused, if the host's clock is ahead by more. |
| Agents per worker, enrolment revisions | 8, 256 | The enrolment is refused. |

There is one connection per worker and agent, and the newest wins. A provider that ignores a stop keeps its place on the worker until it ends. The v1 adapter has no way to be told a token limit, so the output limit is checked against the usage the provider reports afterwards, and not at all if it reports none.

Both databases need an absolute path in a directory that only the running account can use, and each is held by one process at a time. On Linux the module checks the directory's mode. On Windows it does not check the access rules, so the host must.

## Simulated, not proven

The tests play both machines in one process, over an in-memory stream, with certificates made for the run and a synthetic provider. TLS, SQLite and the v1 room service are real. A crash is simulated by copying the database at that moment and opening the copy.

Not shown by any test here:

- a real network, two operating systems, two clocks, sleep, or a firewall;
- Windows: TLS there uses a different implementation. The suite was developed on Linux and has not been seen to pass on Windows yet. It needs Windows 11, Windows Server 2022 or later for TLS 1.3;
- a real process being killed, or power loss;
- any real provider, model or sign-in;
- the desktop's own claim, grant and usage stores. The tests ask the real C28 policy engine for the grants the desktop issues, but most use a stand-in for it;
- that TLS sessions are never resumed, that no address in a certificate is fetched, and that a commit reaches the disk. These are settings, and no test would notice if one were changed.

## Before live use

The host integration would need to:

- create the stream, inside whatever listener and firewall rules the owner approves;
- answer `IRemoteTurnAuthority` from protected state. A v1 room has no claim token but claims each turn ID once, so the turn ID can serve. A peer room has its own token;
- treat `RemoteHost.Recovered` like its own recovered claims;
- keep its room store's own claim check. This module forgets a claim once its record leaves history;
- not count the turn's own usage reservation in the second policy answer, or a turn near its budget would be withheld;
- protect both certificates' keys and both databases, and replace a certificate before it runs out, because work open at that moment becomes Unknown.

Then the owner would authorise one test on two disposable machines, with synthetic turns and no provider sign-in:

1. Enrol the worker. Confirm that a wrong certificate on either side is refused.
2. Run a turn. Compare the two records.
3. Pull the network cable at the grant, during the run and at the result. Expect Unknown, within about 30 seconds, and one run at most.
4. Kill each process, then restart each machine, with work open. Expect Unknown once and no second run.
5. Revoke during a run. Expect the connection to drop at once and the late answer to be withheld.
6. Set the host's clock more than 30 seconds ahead. Expect a refusal. Then set the worker's ahead. Expect an earlier deadline, or a refusal if the grant has already expired there.
7. Capture the traffic. Expect TLS 1.3 and no readable content.

Only after that, and with the trust boundary approved, would a real provider be considered.

## Running the tests

```sh
dotnet restore tests/Poe.Runtime.Remote.Tests --locked-mode
dotnet run --project tests/Poe.Runtime.Remote.Tests -c Release --no-restore
```

One run takes about 12 seconds on Linux. The Rooms integration workflow runs it with every other `Poe.*.Tests` project. It needs no network, account or administrator right.
