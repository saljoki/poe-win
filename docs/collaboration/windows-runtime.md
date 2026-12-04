# Windows collaboration boundary drill

C05 consumes the frozen Rooms contract v1 at `a38bc70`. The production-facing `WindowsTurnLauncher` provides explicit Denied, TimedOut and Cancelled outcomes and has no provider execution path. `RoomPipeFrame.ReadAsync<T>` checks the four-byte little-endian size against `Wire.MaxFrameBytes` before allocating, reads under cancellation and validates the envelope using `Wire.Decode<T>`. The caller must authenticate the OS peer before invoking the reader. [Rooms contract](contracts.md) · [Threat model](security.md)

## Portable checks

```sh
dotnet run --project tests/Poe.Runtime.Windows.Collaboration.Tests -c Release
```

The corpus covers a full 1 MiB frame, tiny fragmented reads, invalid sizes, incomplete headers and bodies, malformed contracts, a full-context TurnRequest larger than 64 KiB, and cancellation of a read already blocked in its header or payload. It uses no accounts, network or vendor client.

## Native checks

Use a disposable elevated x64 Windows workgroup VM with .NET 10, Windows PowerShell 5.1 and a pre-test snapshot. Run under an administrator account that can create nonprivileged users and start a process with their credentials. The synthetic HTTP test binds a random IPv4 loopback port only. No vendor connection, production login, service or firewall change is involved.

```powershell
dotnet run --project tests/Poe.Runtime.Windows.Collaboration.Tests -c Release -- --disposable-windows
```

The role check excludes domain-joined machines and domain controllers. It cannot distinguish a real workgroup laptop from a disposable VM. The operator is responsible for selecting and reverting the VM. Accounts are created atomically with random credentials and an expiry one hour in the future. The drill verifies the actual SAM expiry. Expiry bounds future logon, while an already-issued token or already-running process may still exist. Normal cleanup removes the three marker-verified accounts and every fixed canary. If interrupted, revert the snapshot.

| Probe | Required observation |
| --- | --- |
| Pair and file access | Three distinct ordinary SIDs represent two agents in one room and an agent in another. All three pairs receive their final file ACLs before the first probe. Each SID can read its own synthetic packet and login canary. Peer, other-room, publisher, ledger, control and operator-session reads are denied. Opening for write, deleting, renaming, and creating a new file in the control directory are denied. The supervisor checks file contents afterward. |
| Local HTTP | A bearer/CSRF-authenticated operator passes a fixed loopback endpoint with the expected Host and Origin. A real child launched under a room-agent SID verifies its identity, fails to read the synthetic operator session file, and obtains HTTP 403 without the token. This demonstrates independent application authentication even when loopback connects. The C06 router and an OS-enforced network denial are separate integration gates. |
| IPC | The wrong SID is denied at pipe open. For the registered client, the server checks the kernel-reported SID after a fixed preamble, then decodes a bounded v1 frame. Leaving the connection open with one byte of the next header stalls the read until its deadline cancels it. The fixture denies the Network SID in the DACL. Authenticating the server to a real provider, an installed one-use turn ticket, and a remote-origin attempt remain integration checks. |
| Job and descendants | A fixed fixture broker configures and queries kill-on-close, four active processes, 384 MiB per process and 768 MiB per job, with neither breakaway flag. Only an inbox PowerShell parent and its fixed waiting child are requested. The parent is assigned at creation and checked while suspended. Both OS handles must be live before cancellation and signaled afterward. A second run kills only the broker and waits for both descendants. This primitive runs under the fixture broker's identity. |
| Scratch and egress | The proposed live pilot grants no direct scratch writes. A future writable provider profile needs an enforced per-pair filesystem quota and a tested egress policy. The file drill checks its protected synthetic directory; it does not establish that the whole Windows desktop account lacks other writable paths. An unverified or unsupported control keeps the live launcher disabled. |

Record the exact commit, Windows edition/build, runner class and complete PASS/FAIL lines. A Linux cross-build verifies packaging. A native hosted Windows Server 2025 run verifies only the primitives actually executed on that operating system. Windows 11 Pro sign-out and reboot require separate deployment evidence.

## Disposable Windows Server evidence

On 3 December 2026 the hosted `windows-2025` runner executed the C05 test binary at `e20c3d297203b17eb5a5f397665c35b96824596a` on Microsoft Windows Server 2025 Datacenter 10.0.26100, build 26100, with .NET SDK 10.0.404. The portable suite produced 18 PASS lines. The elevated `--disposable-windows` invocation produced 145 PASS lines and exited successfully. [Windows run 47085473687](https://github.com/saljoki/poe-win/actions/runs/47085473687)

The fixed parent and child occupied **all four process slots** at each observation. A real CLI needs a separate workload measurement before setting its process budget. The HTTP child ran as the ordinary room-agent SID, could not open the synthetic session file and received 403. The connected pipe reader stopped at its deadline. The normal close and the owner-death probes each observed termination of both pinned processes. These measurements cover the fixture on Server 2025. Windows 11 Pro lifecycle and installed provider evidence remain separate release gates.

<details>
<summary>Native drill output with synthetic role and file labels</summary>

```text
PASS local account expiry confirmed from SAM at one hour
PASS local account expiry confirmed from SAM at one hour
PASS local account expiry confirmed from SAM at one hour
PASS each room-agent pair has a distinct ordinary Windows SID
PASS room-a-author opened under its expected standard SID
PASS room-a-author denied new file in protected directory
PASS denied read of publisher.canary
PASS denied write of publisher.canary
PASS denied delete of publisher.canary
PASS denied rename of publisher.canary (Win32 5)
PASS denied read of control.canary
PASS denied write of control.canary
PASS denied delete of control.canary
PASS denied rename of control.canary (Win32 5)
PASS denied read of ledger.canary
PASS denied write of ledger.canary
PASS denied delete of ledger.canary
PASS denied rename of ledger.canary (Win32 5)
PASS denied read of operator.session
PASS denied write of operator.session
PASS denied delete of operator.session
PASS denied rename of operator.session (Win32 5)
PASS allowed read of room-a-author.packet
PASS denied write of room-a-author.packet
PASS denied delete of room-a-author.packet
PASS denied rename of room-a-author.packet (Win32 5)
PASS denied read of room-a-peer.packet
PASS denied write of room-a-peer.packet
PASS denied delete of room-a-peer.packet
PASS denied rename of room-a-peer.packet (Win32 5)
PASS denied read of room-b-author.packet
PASS denied write of room-b-author.packet
PASS denied delete of room-b-author.packet
PASS denied rename of room-b-author.packet (Win32 5)
PASS allowed read of room-a-author.login
PASS denied write of room-a-author.login
PASS denied delete of room-a-author.login
PASS denied rename of room-a-author.login (Win32 5)
PASS denied read of room-a-peer.login
PASS denied write of room-a-peer.login
PASS denied delete of room-a-peer.login
PASS denied rename of room-a-peer.login (Win32 5)
PASS denied read of room-b-author.login
PASS denied write of room-b-author.login
PASS denied delete of room-b-author.login
PASS denied rename of room-b-author.login (Win32 5)
PASS room-a-peer opened under its expected standard SID
PASS room-a-peer denied new file in protected directory
PASS denied read of publisher.canary
PASS denied write of publisher.canary
PASS denied delete of publisher.canary
PASS denied rename of publisher.canary (Win32 5)
PASS denied read of control.canary
PASS denied write of control.canary
PASS denied delete of control.canary
PASS denied rename of control.canary (Win32 5)
PASS denied read of ledger.canary
PASS denied write of ledger.canary
PASS denied delete of ledger.canary
PASS denied rename of ledger.canary (Win32 5)
PASS denied read of operator.session
PASS denied write of operator.session
PASS denied delete of operator.session
PASS denied rename of operator.session (Win32 5)
PASS denied read of room-a-author.packet
PASS denied write of room-a-author.packet
PASS denied delete of room-a-author.packet
PASS denied rename of room-a-author.packet (Win32 5)
PASS allowed read of room-a-peer.packet
PASS denied write of room-a-peer.packet
PASS denied delete of room-a-peer.packet
PASS denied rename of room-a-peer.packet (Win32 5)
PASS denied read of room-b-author.packet
PASS denied write of room-b-author.packet
PASS denied delete of room-b-author.packet
PASS denied rename of room-b-author.packet (Win32 5)
PASS denied read of room-a-author.login
PASS denied write of room-a-author.login
PASS denied delete of room-a-author.login
PASS denied rename of room-a-author.login (Win32 5)
PASS allowed read of room-a-peer.login
PASS denied write of room-a-peer.login
PASS denied delete of room-a-peer.login
PASS denied rename of room-a-peer.login (Win32 5)
PASS denied read of room-b-author.login
PASS denied write of room-b-author.login
PASS denied delete of room-b-author.login
PASS denied rename of room-b-author.login (Win32 5)
PASS room-b-author opened under its expected standard SID
PASS room-b-author denied new file in protected directory
PASS denied read of publisher.canary
PASS denied write of publisher.canary
PASS denied delete of publisher.canary
PASS denied rename of publisher.canary (Win32 5)
PASS denied read of control.canary
PASS denied write of control.canary
PASS denied delete of control.canary
PASS denied rename of control.canary (Win32 5)
PASS denied read of ledger.canary
PASS denied write of ledger.canary
PASS denied delete of ledger.canary
PASS denied rename of ledger.canary (Win32 5)
PASS denied read of operator.session
PASS denied write of operator.session
PASS denied delete of operator.session
PASS denied rename of operator.session (Win32 5)
PASS denied read of room-a-author.packet
PASS denied write of room-a-author.packet
PASS denied delete of room-a-author.packet
PASS denied rename of room-a-author.packet (Win32 5)
PASS denied read of room-a-peer.packet
PASS denied write of room-a-peer.packet
PASS denied delete of room-a-peer.packet
PASS denied rename of room-a-peer.packet (Win32 5)
PASS allowed read of room-b-author.packet
PASS denied write of room-b-author.packet
PASS denied delete of room-b-author.packet
PASS denied rename of room-b-author.packet (Win32 5)
PASS denied read of room-a-author.login
PASS denied write of room-a-author.login
PASS denied delete of room-a-author.login
PASS denied rename of room-a-author.login (Win32 5)
PASS denied read of room-a-peer.login
PASS denied write of room-a-peer.login
PASS denied delete of room-a-peer.login
PASS denied rename of room-a-peer.login (Win32 5)
PASS allowed read of room-b-author.login
PASS denied write of room-b-author.login
PASS denied delete of room-b-author.login
PASS denied rename of room-b-author.login (Win32 5)
PASS operator retained every protected file and original contents
PASS authenticated operator accepted by synthetic room API
PASS identified room SID process refused operator session and received HTTP 403 (status 0)
PASS unregistered SID denied by pipe DACL
PASS registered pipe client identified by kernel SID
PASS registered client v1 frame received after the identity check
PASS actual named-pipe read blocked on partial header
PASS actual named-pipe read interrupted at deadline
PASS fixed workload used 4 of 4 job process slots when the child was observed
PASS fixed job parent and nested child both alive
PASS fixed owner closed its final job handle on cancellation
PASS cancellation terminated both pinned process handles
PASS fixed workload used 4 of 4 job process slots when the child was observed
PASS fixed job parent and nested child both alive
PASS owner death terminated both pinned process handles
```

</details>

## Integration ownership

- C05 and C11 must attest the suspended real process, registered executable, effective OS identity, non-inherited privileged handles, scope of its own official login profile, private workspace, scratch quota and egress. Repeat the peer, other-room, other-role and loopback refusals with the real process. Test client-side server authentication, ticket replay and interrupted turns. A failed attestation must not reach the provider's first instruction.
- C06/C11 own Host, Origin, operator authentication, anti-CSRF checks, the actual service endpoint and any amendment to the present no-listener host spec. Keep operator tokens outside every agent profile. C03/C02 own visibility, bounded context and durable recovery through the frozen types.
- C11 owns optional host wiring and independent native packaging. Obtain a security review independent of the builder before enabling any live execution. The operator must separately confirm current vendor entitlement and approve the exact non-sensitive pilot. [Issue #37](https://github.com/Saljoki/poe-win/issues/37)

## Windows seat stand-in

An enrollment binds a family, provider, agent, model, local account SID, consent, binary path and SHA-256. A Node entry point also needs a script path and SHA-256. Shell scripts and command shims are refused. The default limits are 16 processes, 1 GiB per process and 2 GiB for the job. The configurable hard maxima are twice those values.

For the offline drill, the coordinator creates a per-turn local pipe, excludes network logons and grants its own identity and the enrolled seat access. A worker running in the dedicated seat connects to it. The worker checks the pipe owner against the expected host SID. Before sending a bounded contract frame the coordinator verifies the client SID and expected broker image. The broker uses the shared prompt renderer. Its child receives three standard-stream handles and a constructed seat environment. The seat uses its own profile, a fresh private working directory, and the same directory for TEMP and TMP. The request supplies no paths, arguments or environment variables.

The broker hashes the pinned image. It then checks that no managed client policy source exists for the seat's family, as [providers.md](providers.md#managed-policy-attestation-decision-6a) lists. That check runs in the worker under the seat account, after the pin check and before the scratch directory exists, on every turn. Any source present, or one it cannot inspect, returns `Denied / runtime.client_policy_unverified` and nothing is started. The broker then creates the process suspended in a non-breakaway kill-on-close job, reads the process identity and job limits from Windows, then resumes it. The result is parsed by the shared bounded transcript reader. Cancellation closes the turn only when the job is empty. Loss of cleanup proof returns `Unknown/runtime.cleanup_unverified`, and the caller discards any answer. Since Revision 2 (PR 3b-1) the host can run this broker for an enrolled seat; see [Rooms seats in the host](#rooms-seats-in-the-host-revision-2-pr-3b-1). No vendor client has been installed, signed in or run.

The runtime preserves an unverified cleanup result when cancellation or a deadline occurs. The current room engine can replace this result at durable settlement. Before connecting seats to rooms, the host integration must demonstrate that the persisted turn still says `Unknown/runtime.cleanup_unverified` for both an interrupted turn and an expired one. Enrollment must also prove that the seat SID belongs to a local ordinary account distinct from the operator, the Rooms host and each overnight role.

The disposable Windows drill requires a standalone Windows Server 2025 x64 runner. Publish the boundary test project, its nested SeatFixture project, and PoeWin as single-file self-contained win-x64 executables. Copy only their executable payloads into the same administrator-owned Program Files directory, and run the following commands elevated on that disposable machine:

```powershell
.\Poe.Runtime.Windows.Collaboration.Tests.exe --seat-scratch
.\Poe.Runtime.Windows.Collaboration.Tests.exe --seat-boundary
.\Poe.Runtime.Windows.Collaboration.Tests.exe --disposable-windows
```

The first verifies private scratch identity and cleanup, the second exercises both enrolled stand-ins, and the third checks the original Windows controls.

`--seat-boundary` refuses to start if any managed client policy source already exists. After the existing turns it plants one Claude source at a time: first the key `SOFTWARE\Policies\ClaudeCode` in the Claude seat's own hive, loaded for the drill, then the directory `%ProgramFiles%\ClaudeCode\managed-settings.d`. With each plant in place the Claude stand-in must be refused with `runtime.client_policy_unverified` before any child or job exists, and the worker must report the matching internal reason over the drill's metrics pipe. The Codex stand-in must complete. The drill creates each entry exclusively, creates `ClaudeCode` only if it was absent, removes only what it created, and checks that no managed source remains. That removal runs when the drill finishes or fails normally; a drill process that is killed cannot run it. The plants then stay: the key `HKEY_USERS\<Claude seat SID>\SOFTWARE\Policies\ClaudeCode` in the disposable Claude seat's hive, and the directory `%ProgramFiles%\ClaudeCode\managed-settings.d` (with `%ProgramFiles%\ClaudeCode` if the drill created it). Every Claude seat on the machine is refused while the directory exists, and the next drill run refuses at its precondition until an administrator removes it. The key makes that seat refuse. It lives in the hive of that run's disposable account, which the next run does not reuse, so the next run's precondition does not see it; an administrator removes it with the leftover account or by reverting the snapshot. These plants ran on a hosted `windows-2025` runner in the `windows-seats` job of run [47276004846](https://github.com/saljoki/poe-win/actions/runs/47276004846), with 88 PASS lines for `--seat-boundary`. Since Revision 2 the drill also creates `%ProgramData%\OpenAI` with the decision 18 rules when it is absent, and removes it afterwards. Native evidence and exact commands are recorded in the runtime PR. This exercise does not establish vendor entitlement or Windows 11 Pro sign-out/reboot behavior.

## Rooms seats in the host (Revision 2, PR 3b-1)

The Rooms host stays the ordinary account that runs `PoeWin.exe rooms`. It holds no seat password. For each seat in `pilot.json` it builds a `SeatActivation`: the validated seat with `OperatorConsentUtc`, the family's accepted risks and the activation settings (task name, ticket folder, installed `PoeWin.exe`, host SID). `WindowsTurnLauncher.ForActivatedSeat` is the only public route to a launch. `ForEnrolledSeat` alone still refuses with `runtime.client_policy_unverified`.

A turn runs like this:

1. The host creates a one-use pipe, writes `ticket.json` (pipe name and expiry) into `%ProgramFiles%\PoeWin\rooms-seat-<family>` and runs `schtasks /Run /TN \PoeRooms-Seat-<Family>`.
2. Task Scheduler starts the installed `PoeWin.exe rooms-seat <family>` as the seat account with the password it keeps.
3. The worker reads `seat.json`. It refuses a record that is not owned by Administrators, SYSTEM or TrustedInstaller or that anyone else may write. It checks its own image against the record, its SID and that it is not an administrator, then reads the ticket.
4. The worker adds one entry to its own process DACL: `PROCESS_QUERY_LIMITED_INFORMATION` for the host SID. It then connects and sends one ready byte.
5. The host checks the client SID by impersonation, then opens the client process with only `PROCESS_QUERY_LIMITED_INFORMATION` and reads its path with `QueryFullProcessImageNameW`. The path must equal the installed, versioned `PoeWin.exe`. A worker that did not grant the right, a different image, or no connection within 60 seconds gives `Denied / runtime.attestation_failed`. Nothing is sent before these checks.
6. The worker runs the turn through `SeatJob` with the production rules (`fixture:false`): pin check, the managed-policy sources of decision 6a plus the two of decision 18, then the seat-busy check of decision 19, then scratch, job, attestation and resume as before.

Decision 18 adds `codex.system_config_parent` (`%ProgramData%\OpenAI` must be a plain folder owned by Administrators, SYSTEM or TrustedInstaller that grants nobody else a create, write, delete or permission right, inherit-only entries included) and `codex.home_env_file` (`%USERPROFILE%\.codex\.env` must not exist). Both give `runtime.client_policy_unverified`. Decision 19 lists every process with its owner (Terminal Services list, then the process token where the list has no owner) and refuses with `runtime.seat_busy` if anything runs as the seat other than the worker and a `conhost.exe` whose parent is the worker. A process that is still there after 3 seconds, or a list that cannot be read, refuses.

`install\Enable-RoomSeats.ps1` takes the seat credentials and the host account name. Before any change it checks each account and the `%ProgramData%\OpenAI` folder. It then creates that folder locked down if absent, grants batch logon, writes `seat.json` (Administrators-owned, read-only for host and seat), opens the folder to the host for its ticket (the host owns the tickets it creates), and registers each task with the descriptor `D:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;0x1200a9;;;<host SID>)` and no entry for the seat. It prints the `Seats` fragment without consent or accepted risks. `-Remove` deletes the seat tasks, tickets and records. `Uninstall.ps1` removes the seat tasks and folders.

### Evidence on a disposable runner

`tests/WindowsRooms.ps1` runs in the `windows-seats` job of `rooms-integration.yml` on `windows-2025` (Microsoft Windows Server 2025 Datacenter 10.0.26100). The job first runs `--seat-scratch`, `--seat-boundary` and `--disposable-windows` from single-file executables in Program Files. The drill installs the published payload, creates a host, two seat accounts and a stranger, enrols the seat fixture copied as `claude.exe` and `codex.exe`, and starts the host as the host account. Through HTTPS with the operator certificate it observed:

- a room with both stand-in seats reached `Completed` with 7 successful turns;
- with the host killed during a held Claude turn, every seat process ended; after a restart the room stayed `Paused` (`recoveredUnknown`, turn `Unknown`) and the turn was not started again;
- a Codex seat without `codex.apply_patch_reads` stopped the host at startup, before its store;
- a `PING.EXE` left running as the Codex seat gave `runtime.seat_busy`; a planted `.codex\.env` and a `%ProgramData%\OpenAI` that Users may write to each gave `runtime.client_policy_unverified`; in each case the Claude turn succeeded first;
- `schtasks /Run` by a stranger and by either seat account returned "Access is denied" and the task did not run;
- a PowerShell process in the Claude seat that read the ticket and connected was refused with `runtime.attestation_failed` both without and with the query right, and received no frame;
- enrolment refused one account for two seats, the host as a seat and a `cmd.exe` shim without changing a record, and a re-run kept the same seats.

A seat task had these processes during a turn: the worker `PoeWin.exe` (parent: the Task Scheduler service), its `conhost.exe`, the client and the client's `conhost.exe`, all in session 0. Before the client starts only the first two exist, which is what decision 19 admits.

After cleanup Windows kept the two seat profiles loaded for more than 180 seconds, so the drill could not delete those profile folders. It deletes the accounts and reports the folders it left.

Runs: [47276004846](https://github.com/saljoki/poe-win/actions/runs/47276004846) (every scenario passed, profile cleanup failed), [47278786002](https://github.com/saljoki/poe-win/actions/runs/47278786002) (a deliberate mutation that accepted any image: the impostor with the query right received the turn frame and the step failed, as intended), [47280702835](https://github.com/saljoki/poe-win/actions/runs/47280702835) at `3de370a` (every job green: 2, 88 and 145 PASS for the three seat drills and 22 for `WindowsRooms.ps1`; two loaded seat profiles left).

Not run: a real Claude or Codex client, Windows 11 Pro, sign-out, reboot, and a seat with a Node entry point. `SeatWorker.RequireProtectedRecord` refusing a record has no Windows test; only the accepted record ran.
