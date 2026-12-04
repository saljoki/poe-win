# Windows Rooms pilot

The first host uses the frozen v1 contract and Amendment 1. It connects the Rooms HTTP API and browser to the serial engine, SQLite store and two distinct synthetic provider registrations. The pilot admits non-sensitive Roundtable rooms, gives both seats independent first turns, permits peer debate and records a final synthesis. An operator controls start, pause and cancellation. There are no provider accounts, tools, workspace writes, paid fallbacks or outbound messaging in this configuration.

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
