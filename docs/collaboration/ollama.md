# Local Ollama enrollment

C17A provides a local-only adapter for a model whose weights and license the operator has approved. The host does not register it. The existing C09 adapter continues to support its synthetic model and fixture transport. [C17A](https://github.com/saljoki/poe-win/issues/113) · [C09 protocol and provider evidence](additional-providers.md)

## Trusted inputs

C27 constructs `EnrolledOllamaProvider` with a C13 registration, the C04 prompt renderer and credential screen, and a host implementation of `IOllamaAuthority`. With no authority or no current installation, the adapter reports denied and sends no request. The profile is `local.ollama` and the v1 pilot permits Roundtable text turns with no tools. C27 must associate each adapter with one enrolled agent. Its room-facing interface is `IProviderAdapter`.

The operator enrolls the installation in trusted storage. Pin the enrollment ID and revision, agent and provider IDs, local model tag, model manifest SHA-256, license text SHA-256, reviewed context window and template token allowance. License approval applies to the exact weight and license pair. Pin the daemon account SID, image hash and process instance (PID plus creation ticks), a distinct client/broker SID, and the SHA-256 of the approved isolation policy. Changing the daemon instance, model, license or effective policy requires fresh verification. Only explicitly tagged local names are accepted. [Ollama local/cloud configuration](https://docs.ollama.com/faq#how-do-i-disable-ollamas-cloud-features) · [Ollama model inventory](https://docs.ollama.com/api/tags)

For every turn, C27 must resolve the authenticated, current engine claim and C28 export grant. `TryReserve` takes identifiers and a request digest only. Compare that digest with the separately loaded authoritative turn **before** atomically reserving the turn and its bounded output quota. Bind the permit to that enrollment revision, room, turn, agent, provider, non-sensitive classification, deadline and canonical request digest. Withhold authorization for private or directed material outside the approved export. A spent, revoked or ambiguous turn stays spent across restarts. A lost reply requires operator reconciliation. No automatic model switch, paid route or retry is configured. [C13 registry](https://github.com/saljoki/poe-win/issues/109) · [C26 contracts](https://github.com/saljoki/poe-win/issues/107) · [C28 policy](https://github.com/saljoki/poe-win/issues/108)

## Connected transport

The native broker owns `IOllamaTurnLease.OpenAsync`. It supplies an already connected private duplex stream and evidence collected from the exact native connection and server process. The adapter compares the listener SID, PID, creation time, image and isolation-policy hashes with the enrollment. It requires effective `OLLAMA_NO_CLOUD=1`, precisely the enrolled broker as an allowed client, empty outbound destination and model-writer sets, and matching independently measured weight-manifest and license hashes. An unknown policy fails closed. The arrays describe effective access, including indirect callers, inherited access and alternate listeners.

C27 must authenticate the native connection, retain the process and model handles, and prevent policy changes, model replacement and other clients (including unapproved local accounts) from acquiring the daemon for the lease lifetime. It must cancel the lease and close the connection on revocation. Configuration copied from a caller, daemon self-report and a loopback address cannot establish these facts. An ordinary reachable Ollama listener on port 11434 does not satisfy the isolation contract. C27 must hold this route closed until a Windows broker can supply the evidence. The current component includes no daemon launcher, port-forwarder or public listener.

The adapter constructs the HTTP handler on the supplied stream. It uses a bodyless `GET /api/tags`, validates the unique tag and installed digest with the C09 inventory parser, rechecks authorization, then sends one nonstreaming `POST /api/chat` over the same stream. The logical loopback origin is fixed. The handler never dials a network destination, connects a second stream, follows a redirect or supplies cookies, default credentials, proxy settings or ambient trace headers. No caller supplies a URL, raw HTTP, admin operation, model pull, tool definition or session handle. Responses are bounded to 32 KiB and the visible answer to 8 KiB. The adapter enforces the shorter of the turn deadline, grant expiry and pilot maximum. Actual 429 after chat reports limited; inventory failure withholds all chat content. [Ollama chat](https://docs.ollama.com/api/chat)

## Verification and pilot gate

The executable tests run the real HTTP client against an in-memory HTTP/1.1 stream. They exercise peer identity, native-policy evidence, quota and grant binding, license and digest replacement, inventory and redirect refusal, a closed connection, timeout and revocation. All model data and identities are synthetic.

```sh
dotnet restore --locked-mode tests/Poe.Providers.Additional.Tests
dotnet run --no-restore -c Release --project tests/Poe.Providers.Additional.Tests
```

Before an operator-approved pilot, C27 needs independent Windows 11 Pro evidence that the broker can authenticate the exact listener and verify its effective environment, enforced egress and client access, deny administrative traffic and prevent replacement throughout the turn. Verify the enrolled Ollama build actually honors the context and truncation options, the local tokenizer's one-token-per-UTF-8-byte upper bound, and the enrolled template reserve. Keep the live route disabled until the host has a reviewed policy grant, durable quota reservation, private connection broker, recorded license approval and this isolation evidence. Offline CI does not establish those native properties.
