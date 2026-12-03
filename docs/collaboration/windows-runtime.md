# Windows collaboration boundary drill

The wave-0 drill exercises fixed OS primitives with synthetic files. Its only input is the choice between portable checks and the disposable Windows checks. It has no reference to the existing host, a provider, C01 or a Rooms runtime. Its length-prefixed fixture is a test input for the later launcher integration.

## Run the portable corpus

With .NET 10 installed, run from the repository root.

```sh
dotnet run --project tests/Poe.Runtime.Windows.Collaboration.Tests -c Release
```

The corpus accepts one-byte and exactly 64 KiB payloads in short reads. It rejects zero, negative, over-limit and maximum signed length fields before consuming a payload, rejects truncated headers and bodies and stops a cancelled read. The limit here bounds fixture payload bytes. C01 controls the size and representation of the public turn contract. Portable results do not exercise Windows access tokens, named pipes or Job Objects.

## Run the native primitives

Use an offline disposable x64 Windows workgroup VM with .NET 10 and an elevated account. Take a VM snapshot first. Run the following command in that VM only.

```powershell
dotnet run --project tests/Poe.Runtime.Windows.Collaboration.Tests -c Release -- --disposable-windows
```

The drill refuses domain-joined machines and domain controllers. It creates two randomly named local standard accounts with temporary random passwords. Windows logon tokens impersonate them for the fixed file and pipe probes. Their SIDs must differ; neither token may belong to Administrators. A fresh, protected `PoeC05-fixture-<GUID>` directory under Program Files contains five synthetic canaries. The drill creates no service, scheduled task, provider installation, subscription or firewall rule.

Each identity must read its own packet, be denied write access to it, and be denied read and write access to the other room, publisher, control and ledger canaries. A missing file, timeout or generic I/O failure fails the test. The privileged side verifies all contents after the checks. A first-instance local pipe denies the other SID before it can send data and accepts a bounded frame from the authorized SID, confirmed by server-side impersonation. The Network SID is denied in the test DACL. There is no remote-origin or egress test in this drill.

Normal return and exceptions clean up the five fixed file names, the directory and the two newly created accounts. Cleanup checks a per-run ownership marker before deleting an account. It never recursively deletes unknown files. If the VM loses power or the fixture is killed before cleanup, revert the disposable VM snapshot. Never reuse it as a deployment machine.

Record the commit, Windows edition/build and each PASS or FAIL line. A green primitive drill verifies rights under those OS tokens. It does not verify the identity of a future provider process, isolation of the account's ordinary profile, cross-room session history, child cancellation or sign-out/reboot.

## Handoff after C01

1. Rebase the C05 feature branch onto the reviewed C01 contract and reference only the Contracts project. Reuse the frame and SID corpus against the implementation. C11 owns host entry points, build references and hosted CI wiring.
2. Add native launcher tests with a fixed offline fake provider. Attest its token and job before resume; prove a refused launch never reaches the fixture's first operation. Exercise missing policy, absent network containment, wrong roles, reparse points, bad tickets, replay, missing credentials and malformed frames. The coordinator must refuse a wrong pipe server as well as a wrong client.
3. Have the fixed provider start a benign child that starts a grandchild. Pin their OS handles before cancellation, timeout and abrupt broker termination. Require all of them to exit. Show no fallback call and a single durable terminal or Unknown/Paused outcome during recovery.
4. Exercise a second room and existing Poe roles on the installed boundary. Demonstrate that the real provider process cannot read another room, open protected control files or reach an unapproved network destination. A necessary vendor network exception requires independently reviewed containment and documented entitlement. Keep live use disabled where either is unavailable.
5. Attach independent security review at the tested revision. Hand the integration run to C11; separately attach an operator-approved Windows 11 sign-out/reboot report. A workflow's hosted Windows Server result belongs in the native fixture row only.

See the [threat model](security.md), [C05 acceptance criteria](https://github.com/Saljoki/poe-win/issues/37), and [contract-freeze gate](https://github.com/Saljoki/poe-win/issues/33).
