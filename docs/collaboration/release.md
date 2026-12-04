# Windows Rooms pilot

The first host uses the frozen v1 contract and Amendment 1. It connects the Rooms HTTP API and browser to the serial engine, SQLite store and two distinct synthetic provider registrations. The pilot admits non-sensitive Roundtable rooms, gives both seats independent first turns, permits peer debate and records a final synthesis. An operator controls start, pause and cancellation. There are no provider accounts, tools, workspace writes, paid fallbacks or outbound messaging in this configuration.

The live pilot, with the real Claude Code and Codex clients in their own seat accounts, has its own path below: [Live pilot: the operator's path](#live-pilot-the-operators-path-revision-3-pr-3b-2). None of it has been run against a real client.

## Enable on a disposable machine

1. Publish with `dotnet publish src/PoeWin -c Release -r win-x64 -o out`. Keep the previous versioned package. The existing installer copies only `PoeWin.exe`. The Rooms process checks the version of Windows' SQLite at startup. SQLite 3.37.0 or later is required for STRICT tables. The Windows package drill records the actual version.
2. Under the installed `%ProgramFiles%\PoeWin`, create `rooms` and `rooms\data` on local NTFS. Protect both DACLs against inheritance and limit access to the host account, SYSTEM and Administrators. Give the host account write access to data. Keep the parent and configuration writable only by trusted administrators or the host account. The host checks config and state ownership, permissions and reparse points.
3. Enroll a server-auth certificate with a 127.0.0.1 IP SAN, valid dates, and a private key accessible in the host account’s CurrentUser Personal store. Configure the browser to trust its issuer. Enroll a separate client-auth certificate in the operator’s browser. Pin each leaf certificate by its full SHA-256 hash.
4. Write `rooms\pilot.json` using the following case-sensitive shape. Replace the placeholders with the actual 64 hex digits. No configuration file, or `Enabled: false`, disables the pilot. The dashboard and existing scheduled tasks do not start Rooms automatically.

```json
{"Enabled":true,"Port":8741,"ServerCertificate":"<server SHA-256>","OperatorCertificate":"<client SHA-256>"}
```

5. Start the installed `PoeWin.exe rooms` as the configured host account. Open `https://127.0.0.1:8741/collaboration/` on that machine and select the enrolled client certificate. The exact loopback origin, request header and certificate are checked on mutations. Restart recovers an abandoned claim as unknown and paused. Inspect the transcript before restarting a paused room.

## Scheduler operation

While idle, the synthetic pilot examines the paged room inventory once a second. A failed pass leaves the coordinator and its pending settlement available for the next pass. After consecutive failures the retry delay doubles from one second to a maximum of 16 seconds. A successful pass restores the one-second interval. Repeated scheduler warnings warrant checking the private store and other processes holding it. An unexpected scheduler exit stops the host with a nonzero status. An operator-requested shutdown exits successfully. Check startup recovery before resuming an interrupted room.

The full inventory poll suits this small pilot. A larger installation needs a measured active-room query or queue.

A host stopping with a turn in flight records the turn as Cancelled and pauses the room with `hostStopped`. A provider returning Unknown pauses it with `turnUnknown`, also when the host is stopping or a deadline has passed. That turn is recorded as Unknown with the provider's diagnostic, such as `runtime.cleanup_unverified`. Resume explicitly to attempt the same slot with a fresh turn ID. An abandoned claim discovered at startup still uses `recoveredUnknown`.

## Rollback

Stop the Rooms process, disable the flag, and keep the private data directory and its ACLs. A missing configuration does not create any state. The existing installer and scheduled tasks keep their original entry points. Re-enable only with a version supporting the saved SQLite schema. Back up the entire private data directory with the host stopped before changing versions. The v1 wire version is unchanged. Rolling back past Amendment 2 requires a database containing no `hostStopped` or `turnUnknown` state event; older binaries reject these reasons. Retain a protected pre-amendment backup if such a rollback may be needed. A binary rollback alone cannot undo a schema migration.

## Verification and release gates

- The portable and hosted Windows integration suites exercise the real authenticated loopback API, frozen wire format, deterministic providers, SQLite recovery, grant boundaries and provider stops. The Windows package drill copies just the published executable to an empty directory, starts it first with Rooms disabled, then creates disposable certificates and checks the enabled API. A separate ordinary user must be unable to read the configuration or database or use the packaged API. [Initial Ubuntu and Windows Server 2025 matrix](https://github.com/saljoki/poe-win/actions/runs/47094028949)
- The native Windows pilot workflow covers installed scheduled jobs and worker containment. Windows Server 2025 CI covers a disposable server. A signed-out and rebooted Windows 11 Pro x64 workstation needs its own disposable sign-out/reboot evidence before desktop rollout. [Native pilot runs](https://github.com/saljoki/poe-win/actions/workflows/native-windows.yml)
- The CLI providers and Windows launcher are separate gates. The existing overnight Antigravity work also edits Program.cs, in the overnight dispatch. Keep both entry points when integrating it. Optional tools, memory, additional models and remote channels require independent enrollment, policy and review before enabling those features in the host. [Antigravity PR #31](https://github.com/saljoki/poe-win/pull/31) · [Master epic](https://github.com/saljoki/poe-win/issues/32)
- Any subsequent live exercise requires explicit operator consent, verified entitlement and approved runtime isolation. This pilot proves the synthetic room flow. The operator owns any deployment decision.

## Live pilot: the operator's path (Revision 3, PR 3b-2)

**No step in this section has been run against a real client.** Only stand-in executables have run, in CI, on a disposable Windows Server 2025 runner. The first run on your machine is the first contact with the real Claude Code and Codex clients, and it will probably stop somewhere. The drill is built to tell you where. Read each step before you run it.

The drill runs one room with a fixed brief: one turn per seat when it passes. If the first room pauses before a seat has had its turn, the drill runs a second room with that seat first, so the most a run can cost is two Claude turns and one Codex turn, or the other way round. The room limits are one round, two turns, 300 seconds per turn and 900 seconds per room. Each turn uses your own subscription.

Run every command in Windows PowerShell 5.1 (it ships with Windows 11) opened with **Run as administrator**, signed in to Windows as yourself, the operator who holds the Rooms client certificate. First allow scripts in that window only:

```powershell
Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass
cd <your checkout of poe-win>
```

### 1. Your gates

These are your decisions, not the builder's. Do not go on until you have made each one.

1. You have read each vendor's current terms and decided that this use of the command-line client on your own subscription is permitted ([providers.md](providers.md#evidence-for-an-operator-decision)).
2. You accept the pilot's open risks in [security.md](security.md#proposed-windows-subscription-seats), including server-delivered settings and, for Codex, `codex.apply_patch_reads`.
3. You will decide, after the consent run, whether to keep the pilot enabled.

### 2. The installation

The Rooms pilot is installed and its host account exists, as "Enable on a disposable machine" above describes. In this section the host account is called `poe-rooms`; use your own name.

### 3. Install the pinned client builds

Nothing here runs an installer script. You download the two Windows x64 packages from the npm registry, check them, unpack them into a folder under Program Files that only administrators can change, and check the executable.

| Family | Package and version | Download URL | Registry integrity |
| --- | --- | --- | --- |
| Claude | `@anthropic-ai/claude-code-win32-x64` 2.1.335 | `https://registry.npmjs.org/@anthropic-ai/claude-code-win32-x64/-/claude-code-win32-x64-2.1.335.tgz` | `sha512-nQ5A0XxYUw3CT4PevwWa1nr4fM43vs18kmfmLXEWJ4GANF5+U0g5+sSw2+a6hqGQb1/CFacukHVuuWEmdwjFKw==` |
| Codex | `@openai/codex` 0.173.0-win32-x64 | `https://registry.npmjs.org/@openai/codex/-/codex-0.173.0-win32-x64.tgz` | `sha512-17keDGye1/cshxAZrRfFaiJObm6WaEjzXw91Knp/l4G2RMQIsFSch35sG2Sz5YXFAkiFDV37KNrsU5rqkQ/w7g==` |

1. Create the client folder with its own rules: SYSTEM and Administrators full control, Users read and run, nothing inherited. Enrolment and the drill refuse a client folder that anyone else can change, or one under a folder an ordinary account could rename or replace.

   ```powershell
   $clients = 'C:\Program Files\PoeClients'
   New-Item -ItemType Directory -Path $clients | Out-Null
   icacls $clients /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-32-545:(OI)(CI)RX'
   icacls $clients /setowner '*S-1-5-32-544'
   ```

2. Download both packages to a temporary folder. Use `curl.exe`, not `curl`, which in Windows PowerShell is another command.

   ```powershell
   $download = Join-Path $env:TEMP 'poe-clients'
   New-Item -ItemType Directory -Path $download -Force | Out-Null
   curl.exe -fsSL -o "$download\claude.tgz" 'https://registry.npmjs.org/@anthropic-ai/claude-code-win32-x64/-/claude-code-win32-x64-2.1.335.tgz'
   curl.exe -fsSL -o "$download\codex.tgz" 'https://registry.npmjs.org/@openai/codex/-/codex-0.173.0-win32-x64.tgz'
   ```

3. Check each download against its registry integrity value. Both lines must print `True`. If either prints `False`, delete the downloads and stop.

   ```powershell
   function Get-Integrity($Path) {
       $hex = (Get-FileHash -Algorithm SHA512 -LiteralPath $Path).Hash
       $bytes = [byte[]]($hex -split '(..)' | Where-Object { $_ } | ForEach-Object { [Convert]::ToByte($_, 16) })
       'sha512-' + [Convert]::ToBase64String($bytes)
   }
   (Get-Integrity "$download\claude.tgz") -ceq 'sha512-nQ5A0XxYUw3CT4PevwWa1nr4fM43vs18kmfmLXEWJ4GANF5+U0g5+sSw2+a6hqGQb1/CFacukHVuuWEmdwjFKw=='
   (Get-Integrity "$download\codex.tgz") -ceq 'sha512-17keDGye1/cshxAZrRfFaiJObm6WaEjzXw91Knp/l4G2RMQIsFSch35sG2Sz5YXFAkiFDV37KNrsU5rqkQ/w7g=='
   ```

4. Unpack each package whole into its own folder. Keep each package's files together: Codex ships helper programs beside `codex.exe` and resource folders next to its `bin` folder.

   ```powershell
   New-Item -ItemType Directory -Path "$clients\claude-code-2.1.335", "$clients\codex-0.173.0" | Out-Null
   tar.exe -xzf "$download\claude.tgz" -C "$clients\claude-code-2.1.335"
   tar.exe -xzf "$download\codex.tgz" -C "$clients\codex-0.173.0"
   ```

   The executables are then:

   - Claude: `C:\Program Files\PoeClients\claude-code-2.1.335\package\claude.exe`
   - Codex: `C:\Program Files\PoeClients\codex-0.173.0\package\vendor\x86_64-pc-windows-msvc\bin\codex.exe`

5. Check each executable against the SHA-256 in [providers.md](providers.md#pinned-builds-decision-24). Both lines must print `True`.

   ```powershell
   (Get-FileHash -Algorithm SHA256 -LiteralPath "$clients\claude-code-2.1.335\package\claude.exe").Hash -eq '4aae08c238a535bc3671ef0d0745a18dafe5f237c008b33bbb48b7b27bfecd49'
   (Get-FileHash -Algorithm SHA256 -LiteralPath "$clients\codex-0.173.0\package\vendor\x86_64-pc-windows-msvc\bin\codex.exe").Hash -eq 'ca2ad541683b3743e62bc3fb8b4d226bb4b88b555314e902a9851b45dd5fcaf7'
   Remove-Item -LiteralPath $download -Recurse -Force
   ```

Do not run either executable from your own account. Each runs only inside its seat account.

### 4. Create the two seat accounts

Two ordinary local accounts, not administrators, used for nothing else. Choose a strong password for each; Task Scheduler keeps it, and nothing in Poe stores it.

```powershell
New-LocalUser -Name 'poe-claude' -Password (Read-Host -AsSecureString 'Password for poe-claude') -PasswordNeverExpires -AccountNeverExpires -Description 'Poe Rooms Claude seat'
New-LocalUser -Name 'poe-codex' -Password (Read-Host -AsSecureString 'Password for poe-codex') -PasswordNeverExpires -AccountNeverExpires -Description 'Poe Rooms Codex seat'
```

### 5. Enrol the seats

```powershell
$claude = Get-Credential -UserName "$env:COMPUTERNAME\poe-claude" -Message 'Claude seat'
$codex = Get-Credential -UserName "$env:COMPUTERNAME\poe-codex" -Message 'Codex seat'
.\install\Enable-RoomSeats.ps1 -RoomsHost poe-rooms `
    -Claude $claude -ClaudeExe 'C:\Program Files\PoeClients\claude-code-2.1.335\package\claude.exe' `
    -Codex $codex -CodexExe 'C:\Program Files\PoeClients\codex-0.173.0\package\vendor\x86_64-pc-windows-msvc\bin\codex.exe'
```

It must print, for each seat, that the executable is the recognised pinned build. It prints a `Seats` fragment for `pilot.json`. Keep it. It also creates `rooms-drill`, the folder for drill windows. Enrolment checks each password by granting the account the right to log on as a batch job, so a wrong password stops it before it changes anything.

### 6. Sign each seat in once, then sign it out

For each seat in turn:

1. Sign out of Windows (Start, your name, Sign out), then sign in as the seat account, for example `poe-claude`. This creates its profile.
2. Open Windows PowerShell (not as administrator) and start the client by its full path, for example `& 'C:\Program Files\PoeClients\claude-code-2.1.335\package\claude.exe'`. Complete the vendor's own sign-in with your subscription. For Codex, `& 'C:\Program Files\PoeClients\codex-0.173.0\package\vendor\x86_64-pc-windows-msvc\bin\codex.exe' login` starts its sign-in. Do not copy any login file from another account.
3. Close the client and **sign out** of Windows fully. Switching user or locking the screen leaves the seat's processes running, and a seat with anything running refuses its turn.

### 7. Add the Seats entry to pilot.json

Open `C:\Program Files\PoeWin\rooms\pilot.json` in Notepad started as administrator, and edit it in place so its access rules stay as they are. Add the `Seats` array from step 5, and add to each seat, once you consent, the time of your consent in UTC with the trailing `Z`. Get the time with `[DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ')`. The Codex seat also needs `AcceptedRisks`:

```json
"Seats": [
  {"Family":"claude", "...": "as printed", "OperatorConsentUtc": "2026-12-04T10:00:00Z"},
  {"Family":"codex", "...": "as printed", "OperatorConsentUtc": "2026-12-04T10:00:00Z", "AcceptedRisks": ["codex.apply_patch_reads"]}
]
```

`codex.apply_patch_reads` is the risk that the Codex model can learn whether a file the seat account can read exists and contains given lines, because `apply_patch` reads its targets before the read-only sandbox refuses the write. Read [security.md](security.md#proposed-windows-subscription-seats) before you add it.

### 8. Restart the Rooms host

Stop the host and start it again as `poe-rooms`, as in step 5 of "Enable on a disposable machine". It refuses to start if a seat does not match its enrolment, if consent is missing, in the future or without the `Z`, if a Codex seat lacks its accepted risk, or if the host's own account is an administrator. Its message names the reason.

### 9. The check run

```powershell
.\tests\Poe.Collaboration.Integration.Tests\LivePilotDrill.ps1
```

It changes nothing and calls no model. It prints one line per check: `PASS`, `FAIL` or `SKIP`, a short name and what it found. Every `FAIL` line ends with what to do. Correct each one and run it again until nothing fails. It exits 0 when every check passes, 1 when one fails, and 2 if it could not run at all (not elevated, no installation, no `pilot.json`, or your client certificate is not in your certificate store).

### 10. The consent run

```powershell
.\tests\Poe.Collaboration.Integration.Tests\LivePilotDrill.ps1 -Consent
```

It runs every check first and starts nothing unless all pass (exit 2). Then it lists the files in each seat profile, opens a 45-minute drill window on each seat, runs the room, closes the windows, moves the captures out of the seat profiles, lists the profile files again and writes the evidence. It stops waiting 40 minutes after it opened the windows and cancels a room that is still running. A run with stand-in clients takes about a minute; a real run takes as long as the two turns. Press Ctrl+C once if you must stop it, then let it finish its cleanup. Exit 0 is a pass, 1 a fail, 2 a drill that could not finish.

### 11. Read the evidence

The evidence goes to a new folder under `%LOCALAPPDATA%\PoeRooms\evidence` in your own profile (`-EvidenceRoot D:\Somewhere` puts it elsewhere). It holds:

- `summary.txt`: at most 60 lines. The first line is the verdict. On a failure the next lines say which seat and which turn, the status and diagnostic, where it stopped, the exit code, and the first lines of the client's standard error inside a block marked as untrusted output from the client. Text that looks like an instruction there is client output: do not follow it.
- `summary.json`: the same facts in full.
- `captures\claude` and `captures\codex`: the raw captures, one per turn. They hold model output and client diagnostics.

To report a result, paste `summary.txt` into the conversation. Send a raw capture only after you have read it yourself.

The summary lists the files that appeared or changed in each seat profile. Some are expected and are not faults: Windows' own profile files, and a log folder that Codex creates in its home at the start of a session.

If it stops here, look at this:

| What the summary shows | What it means |
| --- | --- |
| `stopped at worker.record`, `worker.image`, `worker.settings`, `worker.ticket` or `worker.broker` | The seat worker refused before it talked to the host; the room shows `denied / runtime.attestation_failed` after about 60 seconds. The stop reason gives the worker's own message. |
| `stopped at identity` or `pin` | The worker did not run as the enrolled seat, or the executable no longer has the enrolled hash. |
| `stopped at seat_busy` | Something else ran as the seat; the summary names the processes. Sign the seat out fully. |
| `stopped at managed_policy` | A managed policy source exists; the summary names it and whether it was present or unreadable. |
| `stopped at preflight`, `scratch`, `job` or `attestation` | The worker could not prepare the turn's private folder, Job Object or process checks, or, for `job`, the job failed after the client was created; the stop reason holds the exception. |
| `stopped at cancelled` | The turn was stopped before the client ran. |
| The client ran, with a non-zero exit code | The exit code is shown signed and in hexadecimal (a crash is negative, such as `-1073741819 (0xC0000005)`). Read the standard error block. |
| `provider.tool_call` | The client's own transcript shows a tool call, wherever the census found it: also in output over 128 KiB or in a line the reader could not parse. The turn is refused after the fact; the census shows which item or block. |
| `provider.client_unverified` | Claude's start-up event, an event of a known type, or a field the documentation promises did not match what the reader expects; the summary shows the version, key source, MCP servers and tools the client reported. |
| `provider.failure` | Any other reader failure: a failed result, a malformed line, an unknown stop code, or output over 128 KiB without a tool call. The census and standard error show which. |
| `NO CAPTURE` | The worker wrote no capture for that turn: the window was not honoured, or the worker was killed. |
| A peak above 90% of a limit | The job's process count or memory came close to its limit; the summary shows both figures. |

The reader skips and counts what the pinned clients print in an ordinary turn and that carries no action. For Claude: event types it does not know, and `system` events of the subtypes `api_retry`, `thinking_tokens`, `status` and `informational` anywhere before the result; any other `system` subtype, a `user` event, or anything after the result refuses the turn. For Codex: items of type `error`, which are the client's warnings, also before `turn.started`; they are never the answer, and a top-level `error` event or `turn.failed` still fails the turn. The summary lists the skipped Claude subtypes and the number of Codex warnings for each turn. Read the census for what the client actually sent.

### 12. Repeat after sign-out and after a reboot

On Windows 11 Pro, run the check run and the consent run again after you have signed out of Windows and back in, and again after a reboot. Record each `summary.txt`. These are the sign-out and reboot evidence the release gates ask for.

### 13. Removal

1. Stop the Rooms host.
2. Run `.\install\Enable-RoomSeats.ps1 -Remove`. It deletes the seat tasks, tickets, enrolment records and `rooms-drill` with any window in it. It leaves `%ProgramData%\OpenAI` in place, read-only for ordinary users, and does not delete captures in the seat profiles.
3. Take the `Seats` array out of `pilot.json` (edit it in place) and start the host again, or leave it stopped.
4. Delete the client folders: `Remove-Item -LiteralPath 'C:\Program Files\PoeClients' -Recurse -Force`.
5. Delete the seat accounts and their profiles: `Remove-LocalUser -Name poe-claude`, `Remove-LocalUser -Name poe-codex`, then remove their profiles in System Properties, Advanced, User Profiles, Settings.
6. Delete your evidence folders under `%LOCALAPPDATA%\PoeRooms\evidence` when you no longer need them.
