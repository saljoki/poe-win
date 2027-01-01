# Windows collaboration boundary drill

C05 consumes the frozen Rooms contract v1 at `a38bc70`. The production-facing `WindowsTurnLauncher` provides explicit Denied, TimedOut and Cancelled outcomes. Its only route to a provider process is a seat activated by the Rooms host with the operator's consent and the family's accepted risks ([Rooms seats in the host](#rooms-seats-in-the-host-revision-2-pr-3b-1)); every other route refuses. `RoomPipeFrame.ReadAsync<T>` checks the four-byte little-endian size against `Wire.MaxFrameBytes` before allocating, reads under cancellation and validates the envelope using `Wire.Decode<T>`. The caller must authenticate the OS peer before invoking the reader. [Rooms contract](contracts.md) · [Threat model](security.md)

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

The broker hashes the pinned image. It then checks that no managed client policy source exists for the seat's family, as [providers.md](providers.md#managed-policy-attestation-decision-6a) lists. That check runs in the worker under the seat account, after the pin check and before the scratch directory exists, on every turn. Any source present, or one it cannot inspect, returns `Denied / runtime.client_policy_unverified` and nothing is started. The broker then creates the process suspended in a non-breakaway kill-on-close job, reads the process identity and job limits from Windows, then resumes it. The result is parsed by the shared bounded transcript reader. Cancellation closes the turn only when the job is empty. The broker then removes the turn's folder. A process that has ended can hold it a moment longer as its current directory, and a scanner can hold a new file. So while something else still has an entry open, the broker tries again for up to two seconds, each time from the start and with the same identity check. That fits into the ten seconds the coordinator waits after a stop, also after Grok's six. Any other failure, or a folder that stays in use, leaves the cleanup unproven. Loss of cleanup proof returns `Unknown/runtime.cleanup_unverified`, and the caller discards any answer. Since Revision 2 (PR 3b-1) the host can run this broker for an enrolled seat; see [Rooms seats in the host](#rooms-seats-in-the-host-revision-2-pr-3b-1). No vendor client has been installed, signed in or run.

The runtime preserves an unverified cleanup, and any other `Unknown`, when cancellation or a deadline occurs. It also keeps a usage limit that the client had reported. After a stop the job looks at a Claude or Codex process once more before it ends the tree: a client that had exited by itself is read as usual. From one that the stop ended, only a usage limit counts. Every process of the job is opened as soon as it appears. Poe looks about every 30 ms, until it ends the tree, so it does not see a process that both starts and is ended by the client within that time. To end the tree, each one is terminated and waited for through its own handle, and the job is listed again until nothing new is in it. Only then is the cleanup verified, within five seconds. Otherwise the job is terminated as a whole. The job's own count is not enough: once a job has been terminated it is 0 at once, while a process may still be ending (seen on Windows Server 2025, #176). Grok and Antigravity stop their tree the same way, and have their own rules for the result, [below](#grok-and-antigravity-seats-114-164). The job, the seat's worker and the host's launcher all pass both endings on unchanged, so that whoever admitted the launch can hold the seat. After a limit the seat (or the Grok or Antigravity adapter) then tells its own caller `Cancelled` or `TimedOut`, and the room settles the turn as it does any other late result. Every other late result, a success included, is replaced on the way. Since Amendment 3 the room engine keeps an adapter's `Unknown` at durable settlement, with its diagnostic, and pauses the room. Revision 2 (PR 3b-1) connects seats to rooms. `tests/WindowsRooms.ps1` checks the persisted turn after the host is killed mid-turn (`Unknown/recoveredUnknown`) and after the seat worker is killed with the host alive (`Unknown/runtime.cleanup_unverified`); an expired turn is covered by the portable checks only. Enrolment checks that each seat SID is an enabled local account that is not a direct member of Administrators and differs from the operator, the Rooms host and each overnight role.

The disposable Windows drill requires a standalone Windows Server 2025 x64 runner. Publish the boundary test project, its nested SeatFixture project, and PoeWin as single-file self-contained win-x64 executables. Copy only their executable payloads into the same administrator-owned Program Files directory, and run the following commands elevated on that disposable machine:

```powershell
.\Poe.Runtime.Windows.Collaboration.Tests.exe --seat-scratch
.\Poe.Runtime.Windows.Collaboration.Tests.exe --seat-boundary
.\Poe.Runtime.Windows.Collaboration.Tests.exe --disposable-windows
```

The first verifies private scratch identity and cleanup, with read-only entries and with entries that something still holds for a moment or for good. The second exercises both enrolled stand-ins, and the third checks the original Windows controls. When a turn's cleanup is not proven, the second and the attended drill print the step that failed and its Win32 code, without a path. Neither goes to the room or over the seat's pipe. Both drills also hold the folder of two turns open until the turn has ended, for each of the four stand-ins and the attended one: in the first the client answers, the second is cancelled. Both must be `Unknown/runtime.cleanup_unverified` without an answer, and the step and code must be reported.

In `--seat-boundary`, one turn of the Claude and of the Codex stand-in reports a usage limit and keeps running until it is cancelled. The launcher must return `UsageLimited`.

Every turn of these two stand-ins writes its worker into a seat hold record before the turn is sent. Two more turns are lost. In both the record must name the client and its descendant too, and the turn must be `Unknown` ([release after an Unknown turn](alpha-room-recovery.md#release-an-account-hold)).

- In the first only the worker is killed. The launch must not count as ended while the worker runs, and must once it has gone. Both client processes must end with it.
- In the second Windows cannot finish ending the descendant, because the drill debugs it and holds back its last event. The launch must not count as ended after the worker and the client have gone. Once the descendant has gone too, it must.

`--seat-boundary` refuses to start if any managed client policy source already exists. After the existing turns it plants one Claude source at a time: first the key `SOFTWARE\Policies\ClaudeCode` in the Claude seat's own hive, loaded for the drill, then the directory `%ProgramFiles%\ClaudeCode\managed-settings.d`. With each plant in place the Claude stand-in must be refused with `runtime.client_policy_unverified` before any child or job exists, and the worker must report the matching internal reason over the drill's metrics pipe. The Codex stand-in must complete. The drill creates each entry exclusively, creates `ClaudeCode` only if it was absent, removes only what it created, and checks that no managed source remains. That removal runs when the drill finishes or fails normally; a drill process that is killed cannot run it. The plants then stay: the key `HKEY_USERS\<Claude seat SID>\SOFTWARE\Policies\ClaudeCode` in the disposable Claude seat's hive, and the directory `%ProgramFiles%\ClaudeCode\managed-settings.d` (with `%ProgramFiles%\ClaudeCode` if the drill created it). Every Claude seat on the machine is refused while the directory exists, and the next drill run refuses at its precondition until an administrator removes it. The key makes that seat refuse. It lives in the hive of that run's disposable account, which the next run does not reuse, so the next run's precondition does not see it; an administrator removes it with the leftover account or by reverting the snapshot. These plants ran on a hosted `windows-2025` runner in the `windows-seats` job of run [47276004846](https://github.com/saljoki/poe-win/actions/runs/47276004846), with 88 PASS lines for `--seat-boundary`. Since Revision 2 the drill also creates `%ProgramData%\OpenAI` with the decision 18 rules when it is absent, and removes it afterwards. Native evidence and exact commands are recorded in the runtime PR. This exercise does not establish vendor entitlement or Windows 11 Pro sign-out/reboot behavior.

## Room tools in a seat (#118)

Built for the read-only pilot in [tools.md](tools.md#native-read-only-tool-pilot-runbook), and switched off. `SeatTools.LiveApproved` is a constant `false`: until the owner approves the pilot and a reviewed change sets it, only a stand-in gets tools, in the drill or in the host's offline checks. An activated seat refuses a turn that allows `ReadOnlyTools` with `runtime.containment_unverified`, its adapter does not offer them, and the live worker refuses the request itself.

A turn with tools differs from any other turn in these places:

1. The launcher opens the turn's tools (`WithRoomTools`) and checks them before it asks the seat for anything. If they do not open, the turn is `Denied / runtime.tools_unavailable`.
2. After the request, the host sends one more frame over the authenticated pipe: the broker's loopback URL, the turn's token and the granted tools. The token is in no ticket, file, argument or log.
3. The worker builds the seat's plain launch, adds the tools and runs `ToolMount.Check` on the exact arguments and environment, just before it creates the job and the client. Any difference is `Denied / runtime.tools_refused`, and no client starts. The worker does this itself because only it knows that environment.
4. The transcript reader accepts calls to the granted tools of the server `poe`, and still refuses every other call.
5. The launcher closes the tools before it returns the result, so a token repeated in an answer opens nothing. If closing fails, the answer is withheld as `Failed / runtime.tools_not_closed`. An unverified cleanup stays `Unknown`, and a usage limit stays `UsageLimited`; neither carries an answer.

`--seat-boundary` runs a `tools` turn for each family. The stand-in, in its seat account, checks its launch, reads one message through the real broker over loopback and reports the call in its transcript. The drill then checks that the message was read once, that it reached the answer and that the token is dead. The rest is in the portable checks. No real client has been given a tool.

The host's side, which decides what a turn may read and when that stops, is [the pilot rooms](tools.md#the-pilot-rooms). What remains for going live is listed there.

## Grok and Antigravity seats (#114, #164)

Step 5 of the "C27 interface" in [grok.md](grok.md#c27-interface) and [google.md](google.md#c27-interface): the launcher that runs one contained turn of either client. **Only the drill's stand-in can use it.** `ContainedTurnLauncher` admits the fixture profile and nothing else, `NativeSeats` still refuses every Grok and Antigravity turn, the runtime itself holds no client for it, and neither package has a client pin, so its own check refuses any real executable.

The turn runs inside the same boundary as a Claude or Codex turn: the pipe and its checks, the seat's own ordinary token, no other process in the seat's account, a fresh private folder, a suspended start in the limited kill-on-close job, attestation before resume, and proof that the whole tree has ended. The differences:

- **Launch.** The client's own package checks the executable against its compiled-in pin, the seat's profile and the empty turn folder, and supplies the arguments and the environment. It checks again immediately before the process is created. A refusal keeps the package's code, such as `grok.client-unrecognised`.
- **Managed policy.** The checks of decisions 6a and 18 cover Claude and Codex sources only, so they do not run here. The profile check takes their place.
- **Conversation.** Grok talks over standard input and output for the whole turn. Antigravity gets one line, then end of input.
- **End.** An Antigravity answer counts once the client has exited. Grok has three seconds after its answer to finish by itself, because it keeps its own sign-in up to date. A child that outlives the client does not hold up the turn: after three seconds the tree is ended and the answer kept.
- **Refused tool call.** Antigravity is ended within about two seconds, and nothing it says after the call is read. A usage limit among that is not seen: the next turn meets it and holds the seat then. Nothing is paid for, because paid credits are switched off at launch. Grok is asked to stop and has five seconds to confirm. If it does not, the turn is `Unknown / provider.tool_call`.
- **Cancellation and deadline.** Grok is asked to stop and has five seconds to confirm. If it does not, the turn is `Unknown / grok.cancel-unconfirmed`, even though its processes are gone, because what it used is not known. Antigravity has no such request and is ended at once. Either way, what the client had said before the stop is read to the end of its pipes, even if nobody had read it yet, for up to three seconds after its processes are gone. A usage limit holds the seat. From Grok it does so also when it answers a setup call or follows a refused tool call ([grok.md](grok.md#the-turn-grokacp)). From Antigravity it counts in the result, whatever follows that. On standard error it counts beside a failed result or a non-zero exit after a result, and before a session has started once the client has exited, ended its output or broken the protocol. After that the model can influence what the client writes, so standard error never turns broken output or a refused tool call into a usage limit. `Unknown / antigravity.no-result` is kept if the client had exited, or had been seen to end its output, without a result. A session that only the stop ended is cancelled ([google.md](google.md#the-turn)).

`--seat-boundary` runs both stand-ins, each behind its own adapter: a changed executable, a wrong account, a complete turn, one that leaves a child behind, a refused tool call, a cancellation, a folder that stays in use, a deadline and, for Grok, a refused tool call and a cancellation that it ignores. The portable checks run the same turns over real pipes without the account and the job. They also run a table of endings against the moment of the stop: already read, unread, the client gone, or gone with a child holding its pipes. The endings are an answer, no answer, a turn that fails, a usage limit in each place where one can be reported, a forbidden request or a tool call before one of these, malformed output, an answer that cannot be decoded and a last line that was cut off. Each row checks the result and whether the next room may start the client. The integration checks use the scripted clients once more, for the [three-provider room](alpha-host.md#native-seat-composition).

Still needed before a real client can run: a reviewed client pin, the runtime review each package names, an adapter that remembers a sign-in failure until the host restarts ([alpha-host.md](alpha-host.md#native-seat-composition)), a launch path that records its processes, without which an account stays held after an Unknown turn ([alpha-room-recovery.md](alpha-room-recovery.md#release-an-account-hold)), an enrolment and seat task (`Enable-RoomSeats.ps1`, `rooms-seat` and `SeatActivation` know Claude and Codex only) and an owner-approved pilot. The pilot must also show that the client works with these few environment variables, with no `PATH` among them, and while the top level of its profile folder is held against renames.

## Rooms seats in the host (Revision 2, PR 3b-1)

The Rooms host stays the ordinary account that runs `PoeWin.exe rooms`. It holds no seat password. For each seat in `pilot.json` it builds a `SeatActivation`: the validated seat with `OperatorConsentUtc`, the family's accepted risks and the activation settings (task name, ticket folder, installed `PoeWin.exe`, host SID). `WindowsTurnLauncher.ForActivatedSeat` is the only public route to a launch. `ForEnrolledSeat` alone still refuses with `runtime.client_policy_unverified`.

A turn runs like this:

1. The host creates a one-use pipe, writes `ticket.json` (pipe name and expiry) into `%ProgramFiles%\PoeWin\rooms-seat-<family>` and runs `schtasks /Run /TN \PoeRooms-Seat-<Family>`.
2. Task Scheduler starts the installed `PoeWin.exe rooms-seat <family>` as the seat account with the password it keeps.
3. The worker finds its seat folder from its own image path, not its working directory (the task runs in the system directory). It refuses a `seat.json` that is not owned by Administrators, SYSTEM or TrustedInstaller or that anyone else may write, then reads it, checks that it names this family, that its own image is the enrolled one and that the record's task, folder and host fit this installation, and reads the ticket. It then validates the seat with the enrolment time in place of consent, checks the pipe name, and checks that it runs as the seat's SID and is not an administrator.
4. The worker adds one entry to its own process DACL: `PROCESS_QUERY_LIMITED_INFORMATION` for the host SID. It then connects and sends one ready byte.
5. The host checks the client SID by impersonation, then opens the client process with only `PROCESS_QUERY_LIMITED_INFORMATION` and reads its path with `QueryFullProcessImageNameW`. The path must equal the installed, versioned `PoeWin.exe`. One 60-second bound covers starting the task, the connection and the worker's ready byte. A worker that does not connect and send its ready byte within it, did not grant the right, or has a different image gives `Denied / runtime.attestation_failed`; the host's own cancellation or the turn's deadline in that time is still reported as cancelled or timed out. In the Alpha profile the host then writes the worker's process number and image name into the seat's [hold record](alpha-providers.md#2-usage-hold), and refuses the turn with the same code if it cannot. Nothing is sent before all this. The check proves the image path at that moment only, not that the process runs unmodified code, and every refusal by the worker before it connects looks the same to the host after 60 seconds ([residual risks](security.md#proposed-windows-subscription-seats)).
6. The worker runs the turn through `SeatJob` with the production rules (`fixture:false`): pin check, then the seat-busy check of decision 19, then the managed-policy sources of decision 6a plus the two of decision 18, then scratch, job, attestation and resume as before. Nothing waits between the policy checks and the client's creation. While the client runs, and once more if the end of the job cannot be confirmed, the worker sends the host the numbers of the processes in the client's job each time there is a new one. In the Alpha profile the host adds them to the hold record. The turn's result is the last thing the worker sends.

Decision 18 adds `codex.system_config_parent` (`%ProgramData%\OpenAI` must be a plain folder owned by Administrators, SYSTEM or TrustedInstaller that grants nobody else a create, write, delete or permission right, inherit-only entries included) and `codex.home_env_file` (`%USERPROFILE%\.codex\.env` must not exist). Both give `runtime.client_policy_unverified`. Decision 19 lists every process with its owner (Terminal Services list, then the process token where the list has no owner) and refuses with `runtime.seat_busy` if anything runs as the seat other than the worker and a `conhost.exe` whose parent is the worker. A process that is still there after 3 seconds, or a list that cannot be read, refuses. A process whose owner the worker cannot establish is not counted as the seat's, so this catches left-over processes, not a hostile one. `%ProgramData%\OpenAI` stays, read-only for ordinary users, after `-Remove` and uninstall.

`install\Enable-RoomSeats.ps1` takes the seat credentials and the host account name. Before any change it checks: that neither seat task belongs to another installation or is running; the installed version and its `PoeWin.exe`; that the host and each seat are enabled local accounts of this machine and not direct members of Administrators; each executable and entry point (a plain local file: `<family>.exe`, or `node.exe` with a `.js`, `.cjs` or `.mjs` entry point); that host, seats, operator and every other role are distinct accounts, also from a seat that an earlier run enrolled and from every seat with a usage hold record; that no other PoeWin task runs as a seat account; when Codex is enrolled, the `%ProgramData%\OpenAI` folder; and that `%ProgramData%\PoeWin`, its `seat-holds` folder and each file in it, if they exist, have the expected owner and access rules. It does not check the seat passwords there. Its first change is batch logon for every seat, which is where Windows first tests each password, so a wrong password stops enrolment before any folder, record or task is touched, and a right granted earlier in the same run is released. It then creates `%ProgramData%\OpenAI` locked down if absent, and `%ProgramData%\PoeWin\seat-holds` with one usage hold record per seat, which `PoeWin.exe rooms-seat-hold` writes. It checks `%ProgramData%\PoeWin` again at that point, because an ordinary account can create a folder there in the meantime. An existing record is kept. A lost or damaged one is reported and not created again. `-MoveSeatHolds` first moves the records of another host account ([usage hold](alpha-providers.md#2-usage-hold)). For each seat it closes the seat folder to Administrators and SYSTEM, deletes a stale ticket and stops on any other content but `seat.json`, reads an earlier `seat.json` for its identifiers only if Administrators or SYSTEM own it and nobody else may write it, replaces it with a new file (Administrators-owned, read-only for host and seat), opens the folder to the host for its ticket (the host owns the tickets it creates), and registers the task in the system directory with the descriptor `D:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;0x1200a9;;;<host SID>)` and no entry for the seat. It prints the `Seats` fragment without consent or accepted risks; consent is written as `"OperatorConsentUtc": "2026-12-04T10:00:00Z"`, and the host refuses a time without the trailing `Z`. Enrolment checks direct membership of Administrators only. Since Revision 3 (decision 26) the host itself refuses to start with `Seats` configured if its own token carries the Administrators group in any form; see below. Consent and accepted risks are enforced inside the host process, so once enrolment has run any process running as the host account can drive a seat turn.

`-Remove` closes each seat folder, deletes the seat tasks, tickets and records, and releases the batch logon right it granted. Anything else in a seat folder stays in the closed folder and stops removal, which names it. Neither `-Remove` nor `Uninstall.ps1` deletes a usage hold record or its marker. `Uninstall.ps1` refuses, before it changes anything, a seat folder that is a link or holds a subfolder; at removal it closes each folder, deletes every file in it (links removed, never followed) and deletes the folder.

### Evidence on a disposable runner

`tests/WindowsRooms.ps1` runs in the `windows-seats` job of `rooms-integration.yml` on `windows-2025` (Microsoft Windows Server 2025 Datacenter 10.0.26100). The job first runs `--seat-scratch`, `--seat-boundary` and `--disposable-windows` from single-file executables in Program Files. The drill installs the published payload, creates a host, two seat accounts and a stranger, enrols the seat fixture copied as `claude.exe` and `codex.exe`, and starts the host as the host account. Through HTTPS with the operator certificate it observed:

- a room with both stand-in seats reached `Completed` with 7 successful turns;
- with only the Claude seat in `pilot.json` the host offered `native.claude` and the first synthetic participant, and a room with both reached `Completed` with 7 successful turns;
- with the host killed during a held Claude turn, every seat process ended; after a restart the room stayed `Paused` (`recoveredUnknown`, turn `Unknown`) and the turn was not started again;
- with the seat worker killed during a held Claude turn and the host alive, the turn settled `Unknown/runtime.cleanup_unverified`, the room paused, no further turn was claimed and the seat became idle;
- with the host account given write access to the Claude `seat.json`, the worker refused it: the Claude turn was `Denied/runtime.attestation_failed` after 61 seconds and no client started; with the record's rules restored exactly, a room completed again;
- a Codex seat without `codex.apply_patch_reads` stopped the host at startup, before its store;
- a `PING.EXE` left running as the Codex seat gave `runtime.seat_busy`; a planted `.codex\.env` and a `%ProgramData%\OpenAI` that Users may write to each gave `runtime.client_policy_unverified`; in each case the Claude turn succeeded first;
- `schtasks /Run` by a stranger and by either seat account returned "Access is denied" and the task did not run;
- a PowerShell process in the Claude seat that read the ticket and connected was refused with `runtime.attestation_failed` both without and with the query right, and received no frame;
- enrolment refused one account for two seats, the host as a seat and a `cmd.exe` shim without changing a record, and a re-run kept the same seats.

A seat task had these processes during a turn: the worker `PoeWin.exe` (parent: the Task Scheduler service), its `conhost.exe`, the client and the client's `conhost.exe`, all in session 0. Before the client starts only the first two exist, which is what decision 19 admits.

After cleanup Windows kept the two seat profiles loaded for more than 180 seconds, so the drill could not delete those profile folders. It deletes the accounts and reports the folders it left.

Runs: [47276004846](https://github.com/saljoki/poe-win/actions/runs/47276004846) (every scenario passed, profile cleanup failed), [47278786002](https://github.com/saljoki/poe-win/actions/runs/47278786002) (a deliberate mutation that accepted any image: the impostor with the query right received the turn frame and the step failed, as intended), [47280702835](https://github.com/saljoki/poe-win/actions/runs/47280702835) at `3de370a` (every job green: 2, 88 and 145 PASS for the three seat drills and 22 for `WindowsRooms.ps1`; two loaded seat profiles left), [47292261389](https://github.com/saljoki/poe-win/actions/runs/47292261389) at `1b42f45` after the review fixes (every job green: 2, 88 and 145 PASS for the three seat drills and 27 for `WindowsRooms.ps1`; two loaded seat profiles left).

Not run: a real Claude or Codex client, Windows 11 Pro, sign-out, reboot, and a seat with a Node entry point. The installer's handling of a host-planted file, link or read-only file in a seat folder, a stale ticket from another host and an untrusted earlier `seat.json` is checked on Linux only; on the runner only clean seat folders were enrolled, removed and uninstalled. The host's own refusal of an unprotected record at startup has no Windows test.

## Drill windows, tool calls and the host's token (Revision 3, PR 3b-2 Part A)

### Tool calls (decisions 22 and 23)

The reader refuses a turn whose own transcript shows a tool call with `Failed / provider.tool_call`, and a Claude session it cannot verify from the `system/init` event with `Failed / provider.client_unverified`. The rules and their evidence are in [providers.md](providers.md#revision-3-pr-3b-2-part-a). The seat stand-in has a third role, `fixture-tool`, in which it reports a tool call in its own transcript: a `tool_use` block for Claude, a `command_execution` item for Codex. It runs nothing.

### Drill window (decision 25)

Amended after the audit of Part A: the window no longer lives in the seat's folder, where the host account can create files. An administrator opens a drill window on a seat by writing `<family>.json` into `%ProgramFiles%\PoeWin\rooms-drill`, through `Open-PoeDrillWindow` in `install/RoomSeats.ps1`:

```json
{"OpenedUtc":"2026-12-04T10:00:00Z","ExpiresUtc":"2026-12-04T10:45:00Z"}
```

Enrolment creates `rooms-drill` with its final rules in one call, owned by Administrators with inheritance off: SYSTEM and Administrators full control, each enrolled seat read, nobody else any access. A re-run first deletes every `*.json` in it, so re-enrolling ends a window whatever happens next; then applies the rules again so they name the seats enrolled then (nothing but Administrators can create an entry in `rooms-drill`); then empties every capture folder, keeps the one of an enrolled seat whose rules are exactly the ones wanted, removes an empty one whose rules differ and creates it again with its rules in the creating call, and removes the capture folder of a seat no longer enrolled. Rules are never set on an existing capture folder: `Set-Acl` would push inheritable entries through to the files in it, and through a hard link the seat planted there to the file it shares a body with. The helper writes UTF-8 without a byte-order mark. The worker also accepts a file that begins with a UTF-8 byte-order mark, as Windows PowerShell 5.1 writes, and strips it before parsing; a UTF-16 file, or one with two marks, opens nothing.

| Rule | Detail |
| --- | --- |
| Members | Exactly two, `OpenedUtc` and `ExpiresUtc`, each a UTC instant ending in `Z` (fractional seconds allowed), after an optional UTF-8 byte-order mark. A missing, null, extra or duplicate member, another form, another encoding or more than 256 bytes is no window |
| Time | `OpenedUtc` at or before the moment the worker reads it, `ExpiresUtc` after it, and `ExpiresUtc - OpenedUtc` at most two hours. A file with a later opening time, a longer span (even with the present inside its last two hours) or a passed expiry opens nothing, at any time |
| Protection | The folder and the file each pass the rule of the enrolment record: plain (not a link), owned by Administrators, SYSTEM or TrustedInstaller, with no allow entry, inherit-only included, that gives anyone else a create, write, delete or permission right |
| Reading | Once per turn, by the seat worker, as the seat, first of all its checks and before the seat-busy check, with `ReadEntry` for the folder and the file and the bounded reader of `seat.json`. Anything else, an unreadable folder or file included, means no window, silently, and the turn runs as it would without one. The seat folder is not consulted |
| Removal | Enrolment deletes every window, so re-enrolling ends one; `Enable-RoomSeats.ps1 -Remove` and `Uninstall.ps1` delete `rooms-drill` with its capture folders (links removed, never followed; any other subfolder, or one inside a capture folder, refuses before any change). `drill.json` in a seat folder is ordinary unexpected content: enrolment and `-Remove` stop on it, naming it |

Outside a window nothing changes: the worker creates no record, the reader discards standard error as before, and nothing is written. Inside a window the worker writes one capture per turn into `rooms-drill\<family>` under the installation folder (amended after the audit of Part B; `%LOCALAPPDATA%` is no longer used for captures). Enrolment creates that folder with its rules in the creating call, `O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OIIO;RC;;;S-1-3-4)(A;;0x1200a3;;;<seat>)`: owned by Administrators with inheritance off; SYSTEM and Administrators full control, inherited by files; OWNER RIGHTS (S-1-3-4) `READ_CONTROL` only, inherited by files and not applying to the folder; the seat, on the folder only, list, create files, traverse, read attributes, read permissions and synchronize, so it cannot create a subfolder or a link to one. A file created there without rules of its own takes the OWNER RIGHTS entry, which replaces the rights an owner otherwise always has: its owner, the seat, may read its rules and nothing more, so the seat's other processes cannot write, delete, rename or re-rule a capture its worker wrote. The worker still writes through the handle that created the file, which holds the access it asked for. Before it writes, the worker requires `rooms-drill` to pass the window's rule and the family folder to be a plain folder owned by Administrators, SYSTEM or TrustedInstaller whose only allow entries are SYSTEM, Administrators, exactly one OWNER RIGHTS entry granting `READ_CONTROL` to files only, and exactly one entry for the worker's own account on the folder only, holding list and create files and nothing beyond the rights above (`DrillCapture.FolderSafe`); otherwise it writes nothing and the turn is unchanged. The installer and the drill check the folder by the same rule (`Test-PoeRoomDrillFamilyEvidence`). Each capture is a new file named `capture-<yyyyMMdd>T<HHmmssfff>Z-<32 hex>.json`, created with create-new and never overwritten; none is written once the folder holds 64 entries. A capture is written after the job ends and before the result goes to the host. For a turn the broker ends without running the job (the host stopped it before the launch, for example), it is written just after. A worker that refuses before it connects (an unprotected record, a wrong image, an expired ticket) writes one when it refuses. A worker killed mid-turn leaves no capture. Failing to write a capture never changes the turn's result. Code: [DrillCapture.cs](../../src/Poe.Runtime.Windows.Collaboration/DrillCapture.cs), `SeatWorker.ServeAsync` and `SeatJob.WriteCapture`.

Captures pass a screen stricter than the host's (`CaptureScreen.Withholds`, used only here). It withholds text that the host's credential screen matches (`RoomPrompt.ContainsCredential`, the predicate given to `rooms-seat`), and also text holding:

- a JSON Web Token: `eyJ` followed by two more dot-separated base64url parts;
- `Bearer` followed by a token of 20 or more characters;
- one of the names `access_token`, `refresh_token`, `id_token`, `api_key`, `apikey`, `secret`, `password`, `authorization`, `cookie` or `set-cookie`, in any case, with or without quotes, followed by `:` or `=` and a value of 8 or more characters.

Prose that names a password without giving one passes. A pattern that takes longer than two seconds to decide withholds. Standard output and the standard error head pass the screen before anything is kept: a match replaces those bytes with the marker text `[withheld by Poe: matched the capture credential screen]` and sets the matching `...Screened` member. Each string the census took from the client (event and item type names, version, tool and server names, key source), `StopReason`, `PolicySource`, `PolicyState` and each name in `BusyImages` pass it one by one and are replaced by the same marker on a match. The screen runs on a lossy UTF-8 reading of the bytes. What it still does not remove is in [security.md](security.md).

### Capture file, schema version 1

One JSON object, UTF-8, no nesting except the two count maps and the string arrays. Times are UTC, `yyyy-MM-ddTHH:mm:ss.fffZ`. A member that does not apply is `null` (or `0`, `false`, `[]` or `{}` where its type says so).

| Member | Type | Meaning |
| --- | --- | --- |
| `SchemaVersion` | number | `1` |
| `Family` | string | `claude` or `codex` |
| `StartUtc`, `EndUtc` | string | When the worker started and when it wrote the capture |
| `Executable`, `ExecutableSha256` | string or null | The enrolled executable and its pinned hash; null if the worker refused before it read a protected record, and for a `worker.image` refusal |
| `Script`, `ScriptSha256` | string or null | The enrolled Node entry point, if any; null in the same cases |
| `RecognisedBuild` | string or null | `<package>@<version>` of the pinned build whose hash matches (decision 24), or null |
| `Arguments` | string array | The fixed argument vector, `NativeInvocation.Arguments(family)`; empty if the seat was never read |
| `EnvironmentNames` | string array | Names, not values, of the environment variables given to the client; empty if no environment was built |
| `ClientCreated` | boolean | Whether the client process was created (suspended) |
| `StoppedAt` | string or null | Where the turn stopped before the client ran: `worker.record`, `worker.image`, `worker.settings`, `worker.ticket`, `worker.broker` (the worker, before or around the connection), `identity`, `pin`, `seat_busy`, `managed_policy`, `preflight`, `scratch`, `job`, `attestation`, `cancelled`. Null when the client ran |
| `StopReason` | string or null | The internal reason, at most 512 characters, after the screen: the managed-policy source and state, the other processes' image names, or the exception type and message. `job` is also recorded, with the reason, for a failure inside the job after the client was created other than attestation, and when standard input or output did not finish after the exit |
| `PolicySource`, `PolicyState` | string or null | The managed-policy source that refused the turn (its internal reason in providers.md) and `Present` or `Unreadable` |
| `BusyImages` | string array | Image names of the other processes that made the seat busy; empty if the process list could not be read |
| `ExitCode` | number or null | The client's exit code, a signed 32-bit number, negative for a crash (for example `-1073741819` for an access violation); null when the client had not exited by itself before the turn was cancelled or timed out, or was never created |
| `StdoutBase64` | string or null | Standard output as the reader saw it, base64, at most 128 KiB, or the marker after the screen; the empty string when the client was created but its output was never collected; null when no client was created |
| `StdoutLength` | number | Total bytes the client wrote to standard output |
| `StdoutOverLimit` | boolean | Standard output exceeded 128 KiB; exactly the first 128 KiB are kept, the census read them and the reader saw none |
| `StdoutScreened` | boolean | Standard output matched the credential screen and was replaced |
| `StderrHeadBase64` | string or null | The first 16 KiB of standard error, base64, or the marker after the screen; the empty string when the client was created but its output was never collected |
| `StderrLength` | number | Total bytes the client wrote to standard error |
| `StderrScreened` | boolean | The standard error head matched the credential screen and was replaced |
| `Status`, `Diagnostic` | string or null | The seat job's own result: status in camel case (`success`, `failed`, `denied`, `cancelled`, `timedOut`, `unknown`, ...) and diagnostic code. On a turn deadline it reads `cancelled / runtime.cancelled`, while the room records `timedOut / runtime.deadline`. If the client had reported a usage limit by then it reads `usageLimited` |
| `ReaderStatus`, `ReaderDiagnostic` | string or null | What the transcript reader returned, before cleanup or cancellation could replace it; taken from the reader, not from the seat job's result |
| `InputTokens`, `OutputTokens` | number or null | Usage the reader read, from the reader's result |
| `CensusEvents` | object | Event type (`system/init`, `system/thinking_tokens`, `result/success`, `item.completed`, ...) to count. The Claude `system` subtypes the reader skips (`api_retry`, `thinking_tokens`, `status`, `informational`) appear here |
| `CensusItems` | object | Claude content block type, or Codex item type, to count. Codex `error` items, the client's warnings that the reader skips, appear here |
| `CensusToolCalls` | number | Tool calls the census counted (decision 22) |
| `CensusLines`, `CensusMalformedLines` | number | Lines read, and lines that were not a JSON object with a string `type` (the census accepts nesting to depth 64 and repeated members) |
| `ClaudeVersion`, `ClaudeTools`, `ClaudeMcpServers`, `ClaudeKeySource` | string, string array or null | From the first `system/init` event: `claude_code_version`, `tools`, the names in `mcp_servers`, `apiKeySource` |
| `ProcessesStarted`, `PeakJobBytes`, `PeakProcessBytes` | number or null | Processes the job ever held (a running total, not comparable with the limit on processes alive at once), its peak committed memory and the peak committed memory of any one process in it, read from the job's extended limit information when the job was empty |
| `LimitProcesses`, `LimitProcessBytes`, `LimitJobBytes` | number or null | The configured job limits: active processes, bytes per process, bytes for the whole job |

Captures stay in `rooms-drill\<family>` until the operator drill moves them into its evidence folder, or enrolment, `-Remove` or uninstall deletes them ([security.md](security.md#proposed-windows-subscription-seats)). The drill and the installer delete every entry there, whatever its name, through a handle opened on the entry itself with `FILE_OPEN_REPARSE_POINT` and `FILE_COMPLETE_IF_OPLOCKED`, asking for `DELETE` only, which the folder's delete-child right grants whatever the entry's own rules say; the entry is removed with POSIX semantics, read-only attribute ignored. If Windows refuses that with access denied (an entry the seat created with rules that leave Administrators out and the read-only attribute set), the entry is opened again the same way with `FILE_OPEN_FOR_BACKUP_INTENT`, asking for `DELETE` and `FILE_WRITE_ATTRIBUTES`, with `SeRestorePrivilege` and `SeBackupPrivilege` enabled for that call only and the token's earlier state restored on every path. Nothing sets an owner or rules on an entry, so a name the seat swaps for a hard link costs at most the removal of a name in the capture folder. An oplock break in progress is a refusal for that entry, not a wait. Every refusal names the entry, says something running as the seat may be holding it, and says to sign the seat out or end its processes and run the script again. The seat cannot create a subfolder or a link to a folder there.

The table above includes what the code review of Part A found missing from it; the operator drill reads captures by these rules.

### The host's own token (decision 26)

With `Seats` configured, the host reads every group in its own token with `GetTokenInformation(TokenGroups)`, deny-only groups included (`WindowsIdentity.Groups` leaves those out), and every privilege with `GetTokenInformation(TokenPrivileges)`, enabled or not. `TOKEN_PRIVILEGES` is a `DWORD` count followed by `LUID_AND_ATTRIBUTES` entries. Each entry is 12 bytes: a `LUID` of a `DWORD` low part and a `LONG` high part, then a `DWORD` of attributes, all 4-byte fields, so the array starts at offset 4 and the entries are 4-byte aligned (winnt.h also wraps the structure in `pshpack4.h`; Microsoft's pages give the fields, not the packing). The code checks `Marshal.SizeOf` is 12 before it reads. Each LUID is named with `LookupPrivilegeNameW` on the local system. [TOKEN_PRIVILEGES](https://learn.microsoft.com/en-us/windows/win32/api/winnt/ns-winnt-token_privileges), [LUID_AND_ATTRIBUTES](https://learn.microsoft.com/en-us/windows/win32/api/winnt/ns-winnt-luid_and_attributes), [LookupPrivilegeNameW](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-lookupprivilegenamew). The host refuses to start if the token carries Administrators (`S-1-5-32-544`) or Backup Operators (`S-1-5-32-551`) in any form, or holds any of `SeTcbPrivilege`, `SeCreateTokenPrivilege`, `SeAssignPrimaryTokenPrivilege`, `SeLoadDriverPrivilege`, `SeDebugPrivilege`, `SeBackupPrivilege`, `SeRestorePrivilege`, `SeTakeOwnershipPrivilege` or `SeImpersonatePrivilege`, or if it cannot read the token. An ordinary account's token holds `SeChangeNotifyPrivilege`, `SeShutdownPrivilege`, `SeUndockPrivilege`, `SeIncreaseWorkingSetPrivilege` and `SeTimeZonePrivilege` and passes; `tests/WindowsRooms.ps1` starts the host as an ordinary account by two kinds of logon. The rule is a pure function behind an injectable probe (`HostTokenRule.Refusal`, `HostToken.Read`, `RoomsPilot.PlanSeats`). With no `Seats` the token is not read.

### Windows checks added by Part A

`tests/WindowsRooms.ps1` also checks, on the runner: a first room without a window leaves no capture; a `fixture-tool` turn from each stand-in settles `failed / provider.tool_call` and pauses the room; inside a Claude window every Claude turn of a completed room leaves one capture with the expected members, and with the window expired, with a `drill.json` written by the host account, and after the window is removed, no capture is written; inside a Codex window the seat-busy turn leaves one capture with `StoppedAt` `seat_busy` and `PING.EXE` in `BusyImages`; inside a Claude window a worker that refuses an enrolment record the host may write leaves one capture with `StoppedAt` `worker.record`; (until the audit of Part B) with a link at `PoeRooms` in the seat profile the room completes and nothing is written through the link, a scenario replaced since by the capture-folder rules below; `-Remove` with a window open deletes it with the rest; and, with a file, a hard link (to a file in the host's profile) and a stale ticket planted in a seat folder by the host account, enrolment deletes the ticket, stops naming the file and the link, and leaves the folder closed to Administrators and SYSTEM, after which, with a file the Codex seat holds open with no sharing in its capture folder, uninstall removes the tasks, the worker and the seat folders and then stops naming that file and saying to run it again; once the holding process has ended, a second run completes and the link's target is unchanged (#77).

Run [47385373127](https://github.com/saljoki/poe-win/actions/runs/47385373127) at `e23d0ae` on Microsoft Windows Server 2025 Datacenter 10.0.26100 (build 26100): every job green; 2, 88 and 145 PASS for `--seat-scratch`, `--seat-boundary` and `--disposable-windows`, and 40 for `WindowsRooms.ps1`. Each stand-in turn inside the job had 2 processes (the stand-in and its console host) and a peak of about 9 MB. The seat-busy capture named `PING.EXE, conhost.exe` (the left-over process and its console host). Two loaded seat profiles were left to the runner, as before. Earlier runs on this branch: [47380541147](https://github.com/saljoki/poe-win/actions/runs/47380541147) (the planting step exceeded `CreateProcessWithLogonW`'s 1024-character command line; `windows-package` also hit issue #76), [47383415171](https://github.com/saljoki/poe-win/actions/runs/47383415171) (the host's certificate import exceeded its 60-second bound before any seat ran).

Not run in Part A: a real client, Windows 11 Pro, sign-out and reboot, a host started from an administrator's token (decision 26 is checked through the injected probe only), a `%LOCALAPPDATA%` outside the seat profile, and a capture whose text matches the credential screen on Windows (checked on Linux only).

## The operator drill (Revision 3, PR 3b-2 Part B)

`tests/Poe.Collaboration.Integration.Tests/LivePilotDrill.ps1` is the operator's drill for the first run against real clients; [release.md](release.md#live-pilot-the-operators-path-revision-3-pr-3b-2) is its guide. Its pure rules are in `LivePilotDrill.Rules.ps1` beside it, with portable checks in `tests/LivePilotDrillChecks.ps1`; the rules for where a client executable may live and the two window helpers are in `install/RoomSeats.ps1`, with checks in `tests/RoomSeatsEnrollment.ps1`. A compiled helper pins the server by the SHA-256 in `pilot.json`, sends the operator's client certificate, lists processes with their owners and reads captures without following links, because Windows PowerShell 5.1 cannot run a script block as a TLS callback on a pool thread.

Two things only Windows PowerShell 5.1 showed on the runner: PowerShell passes `$null` to a C# `string` parameter as an empty string (a GET then tried to send a body), and `foreach (... in @($run.Rooms))` over a generic `List[object]` held in a property failed with "Argument types do not match". The drill now treats an empty body as none and hands its rules plain arrays.

`tests/WindowsRooms.ps1` runs the drill on the runner while the host serves both stand-in seats, under Windows PowerShell 5.1 and PowerShell 7: check mode with `-StandIn` passes (35 PASS, 2 SKIP for the unrecognised builds); `-Consent -StandIn` passes, its `summary.json` has every member the specification lists and says it is a stand-in run, and it leaves no window, capture, running room or seat process; `-Consent` without `-StandIn` exits 2 on the build checks and creates no room; `-StandIn` with `RUNNER_ENVIRONMENT=self-hosted` exits 2 and creates no room; a `.env` planted in the Codex home makes check mode exit 1 with a `FAIL codex.env` line. It also checks that enrolment creates `rooms-drill` readable by the two seats only, that the host account cannot create a file in it, that a `drill.json` the host plants in a seat folder opens no window and stops enrolment as unexpected content, and that `-Remove` and uninstall delete `rooms-drill`. The stand-in folder is created with the rules release.md gives the client folder, so the drill's executable-location check passes.

Run [47410367889](https://github.com/saljoki/poe-win/actions/runs/47410367889) at `8c1d683` on Microsoft Windows Server 2025 Datacenter 10.0.26100.33828: every job green; 53 PASS for `WindowsRooms.ps1`. Each stand-in turn had 2 processes and a peak of about 9 MB against the 16-process and 2048 MB job limits. Earlier runs on this branch: [47399181680](https://github.com/saljoki/poe-win/actions/runs/47399181680) (enrolment under 5.1 failed on a cast of an ACE flag), [47400530617](https://github.com/saljoki/poe-win/actions/runs/47400530617) (the GET body), [47403484653](https://github.com/saljoki/poe-win/actions/runs/47403484653) and [47407116672](https://github.com/saljoki/poe-win/actions/runs/47407116672) (the generic list).

Not run: a real client, Windows 11 Pro, sign-out and reboot, Ctrl+C during a consent run, a window that cannot be closed, a second room (the stand-ins never pause the first), and the drill's time bound.

### After the review and audit of Part B

Captures moved into `rooms-drill\<family>` (above). The drill reads and deletes captures only there, by the names Windows stores, without following a link and without waiting on an oplock: a capture is opened with `FILE_COMPLETE_IF_OPLOCKED`, and an oplock break in progress makes that capture unreadable, recorded as a read error, instead of a wait a seat process could stretch (#77; `tests/DrillCaptureOplock.ps1` checks it on the Windows runner under both editions); anything that is not a capture is deleted unread and fails the verdict. Before any room the consent run starts each seat's task once with no ticket and requires a probe capture that stopped at `worker.ticket` within 60 seconds, so an installed worker older than the checkout, or a task that cannot start, stops the drill (exit 2) before any turn is spent. `tests/WindowsRooms.ps1` now runs `tests/LivePilotDrillChecks.ps1` under Windows PowerShell 5.1 and PowerShell 7; runs every drill scenario from a copy of `install\` and the drill's files in a folder under Program Files that only administrators can change (the drill refuses the runner's own checkout with exit 2); checks the capture folders' rules, that a process running as the seat cannot create a folder or a junction there or delete a file it does not own, and that files of odd names it plants do not stop enrolment, `-Remove` or the drill; checks that re-enrolling ends an open window; and runs three failing consent runs: a `.env` planted after the checks (Windows PowerShell 5.1), a busy Claude seat with a second room and planted files (PowerShell 7), and a seat task whose stored password is stale, which fails the worker probe.
