# Poe Alpha 0.1 on Windows: troubleshooting

This page is the companion to [alpha-onboarding.md](alpha-onboarding.md). Find the message you see, then do what the fix says. If nothing here matches, stop, keep the machine as it is, and post `summary.txt` from `collect-evidence` (not raw logs or captures) on the release issue.

**General rules**

- Never fix a refusal by loosening access rules, turning off a check, copying sign-in files between accounts or adding an API key. The refusals are deliberate.
- The host's messages appear in its own window, which closes at once when the host refuses to start. Onboarding C5 shows how to keep the message on screen.
- Run checks again after each fix: `dotnet run --project tests\Poe.Alpha.Onboarding.Tests -c Release -- preflight`.
- Nothing on this page has been exercised by the builder on Windows. Treat each fix as an **OWNER GATE**: confirm that it worked, and note what you did.

## Package and installer

| You see | What it means | Fix |
| --- | --- | --- |
| `Candidate archive SHA-256 mismatch.` (AlphaReleaseVerify) | The ZIP is not the reviewed candidate, you copied the hash for another version, or you built it with another SDK or PowerShell version. | Do not install. Delete the ZIP. Copy the ZIP SHA-256 from the release issue, never from the `.sha256` file beside the ZIP, then build it again with the versions named there (onboarding B1). Delete the `.sha256` file too, or the build refuses to replace it. |
| `Candidate manifest does not match the expected revision, version and runtime.` | The ZIP is for another revision or version. | Check that the revision (40 characters) and the version you typed match the release issue. Otherwise, stop. |
| `Candidate executable SHA-256 mismatch.` or `Missing candidate file ...` | The ZIP is damaged or was altered. | Delete it and its `.sha256` file, and build it again (onboarding B1). Report the problem if it repeats. |
| `Verification requires a new extraction directory.` | The destination folder already exists. | Choose a new folder. Never extract over an earlier version, because that version is your rollback target. |
| `#Requires -Version 7.4` or a parse error from the verifier | You ran it in Windows PowerShell 5.1. | Run B1 in `pwsh` (PowerShell 7.4 or later). Run the installer (B2) in elevated Windows PowerShell 5.1. |
| `NOT TRUSTED manifest.revision` or `manifest.version` (verify-package) | The extracted folder is not the one you verified for this revision or version. | Use the folder that `AlphaReleaseVerify.ps1` created in B1, with the same revision and version. |
| `NOT TRUSTED payload.hash`, `payload.extra`, `package.required` or `package.link` | The folder changed after verification: the executable was replaced, a file was added to `payload`, an installer script is missing, or a link appeared. | Do not install. Delete the folder and run B1 again into a new folder. |
| `NOT TRUSTED files.required` | `release.json` has no per-file `files` list. Every #180 candidate writes one, so the folder or its manifest was altered. | Do not install. Verify the trusted ZIP again into a new folder. |
| `NOT TRUSTED files.*` (other) | A file is changed, missing or not on the list. This includes the installer scripts. | As above. |
| `A parameter cannot be found that matches parameter name 'ExpectedSha256'` | That installer is older than #180. | Install that version only from its original trusted ZIP, freshly verified (onboarding B2 and H2). |
| `NOT TRUSTED manifest.*` (other) | `release.json` was edited or is not a candidate manifest. | As above. |
| `Use x64 Windows PowerShell.` | You used 32-bit PowerShell. | Open **Windows PowerShell** (not "(x86)") as administrator. |
| `Framework-dependent payload refused` | The payload holds `PoeWin.dll`. | Use the verified candidate's `payload` folder only. |
| `Unrecognized installation at C:\Program Files\PoeWin` | Something else, or an early untagged pilot, is installed there. | Use a fresh disposable VM. On a machine you must keep, see README "untagged pilot" before removing anything. |
| `Worker identity is unrecognized` or `Recorded worker account is missing` | The `PoeWinWorker` account was changed or deleted outside the installer. | Do not recreate the account by hand. Restore the VM snapshot, or run `Uninstall.ps1` and install again. |
| `Refusing an administrator worker.` | Someone added `PoeWinWorker` to Administrators. | Remove it from Administrators, then run the installer again. |
| `Refused to modify unowned scheduled task: ...` | An older Poe task exists. | Inspect the task's action in Task Scheduler and delete only old Poe tasks. Then install again. |
| `install.trusted FAIL` in preflight | The installed `PoeWin.exe` is not the one you verified. | Run the verified folder's `install\Install.ps1` again with `-Payload <folder>\payload`. |

## Port

The Rooms host listens on `127.0.0.1` only, on the port in `pilot.json` (8741 in the guide).

| You see | What it means | Fix |
| --- | --- | --- |
| `rooms.port WARN` (in use) while the host is **stopped** | Another program uses the port, or an old host is still running. | Check with `Get-NetTCPConnection -LocalPort <your port> -State Listen \| Select OwningProcess` and then `Get-Process -Id <id>`. If it is an old `PoeWin.exe rooms`, stop it (onboarding C5). Otherwise choose another port from 1024 to 65535, change `Port` in `pilot.json` (keep its owner) and open the new address. |
| The host window shows an address-in-use error at start | Another program uses the port. | Find it, or choose another port, as above. |
| `Unavailable` as the only reason when the host does not start | Another process holds `rooms\data\rooms.lock`: a host that still runs, or the backup or restore commands (onboarding H1 and H2). | Stop the old host (onboarding C5), or wait until the commands are done. Then start the host again. |
| `Rooms requires a loopback port and two distinct SHA-256 certificate pins.` | `Port` is below 1024 or above 65535, or the pins are wrong. | See the configuration section below. |
| The browser cannot connect | The host is not running, or it stopped at sign-out or reboot. | Start it again (C5). The host does not start by itself. |

No firewall rule is needed, because loopback traffic does not leave the machine. Do not open the port to the network.

## Permissions and the configuration file

| You see | What it means | Fix |
| --- | --- | --- |
| `Rooms configuration requires a private owner and DACL.` | `rooms` or `pilot.json` is owned by your own account, inherits rules from `Program Files`, or grants access to an account other than the host, SYSTEM or Administrators. | Repeat onboarding C2 for the folder. For the file, run `icacls '<path>\pilot.json' /setowner '*S-1-5-32-544'`. Check with `icacls` that only SYSTEM, Administrators and `poe-rooms` appear. |
| `Linked Rooms configuration` or `Linked Rooms configuration directory.` | `rooms` or `pilot.json` is a link or junction. | Delete the link and create a real folder and file. |
| `Access to the path '...\rooms\data' is denied.` | The host could not create `rooms\data`. | Check that C2 gave `poe-rooms` the `(AD)` right on `rooms`. If you created `data` yourself, it must be owned by a trusted account, and only trusted accounts may have access, with write access for `poe-rooms`. |
| `'0xEF' is an invalid start of a value.`, `Duplicate property ...` or another JSON error, or `rooms.config FAIL` with `pilot.json is not valid JSON, or repeats a member.` | The JSON is malformed, repeats a member or starts with a byte-order mark. | Write it again with `[IO.File]::WriteAllText` (onboarding C4), not `Set-Content -Encoding UTF8` and not Notepad's "UTF-8 with BOM". |
| `The JSON property '...' could not be mapped to any .NET member ...`, or `rooms.config FAIL` with `pilot.json has a member the host does not know` | The file has a misspelt member. Names are case-sensitive: `Enabled`, `Port`, `ServerCertificate`, `OperatorCertificate`. | Correct the spelling. |
| `Rooms Features requires ConfigVersion 2.` or `Unsupported Rooms feature combination` | `Features` was used without `"ConfigVersion": 2`, or with switches this host does not accept. | Use only `SyntheticRoom` (optionally with `Artifacts`, `Tools`, `LiveSessions`, `SavedSessions`, `Connectors`, `Engineering` and `PersonalMemory`), or `Channels` or `ProjectMemory` alone. With seats configured the only switch that can be on is `AlphaRoom`. |
| `Unsupported Rooms feature combination. AlphaRoom must be enabled alone.` or `rooms.config FAIL` naming AlphaRoom | Another switch is on next to `AlphaRoom`. | Turn every other switch off, or remove it. |
| `Alpha native Rooms requires a Claude and a Codex seat with distinct local accounts and native identifiers.` or `rooms.config FAIL` naming AlphaRoom and Seats | `Seats` next to `AlphaRoom` is not exactly one Claude and one Codex seat, or the two share a Windows account or use a synthetic agent's ID. | Remove `Seats`. Real seats in Alpha rooms are not ready (onboarding Part F): the host shows a correct pair, but does not let you use it. |
| The host refuses `AlphaRoom` as an unknown member, or refuses to start | The installed build predates A01 (#184). | Restore the previous `pilot.json`. Use `AlphaRoom` only with a candidate that includes #184. |
| A room is created when the host starts while `AlphaRoom` is on | Unexpected: the Alpha profile never creates a room by itself. | Stop and report it, together with the evidence summary. |
| `Rooms pilot disabled.` and the host exits | `pilot.json` is missing, or `"Enabled": false`. | Expected when Rooms is off. |
| `os.elevated FAIL`, with `install.present`, `rooms.config` and `rooms.port` on `SKIP` | Preflight was not elevated, so it could not read the installation or `pilot.json`. | Run it from a **Run as administrator** window. |
| The drill says it is run from a folder that other accounts can change (exit 2) | The checkout is in a shared folder such as `C:\src`. | Clone it under `C:\Users\<you>`. |

## Certificates and the browser

| You see | What it means | Fix |
| --- | --- | --- |
| `STOP cert.mismatch` from `trust-certificate` or `check-certificate` | The exported file is not the certificate whose SHA-256 you wrote down in the host session. It may have been replaced in `C:\Users\Public`, or the value was mistyped. | Nothing was trusted. Do not import the file by any other means. Compare your written value digit by digit. If it was mistyped, run the check again. Otherwise, follow the mismatch steps in onboarding C3: delete the file and the host certificate, report it and start C3 again. |
| `STOP cert.format` or `cert.file` | The file is not a single certificate, or it is a link. | Delete it and export it again in the host session. |
| `cert.server-trust FAIL` in preflight | The certificate the host pins is not in your Trusted Root store, or you trusted a different one. | Repeat the checked import in C3. Remove any other `Poe Rooms local server` entry from your Trusted Root store (`certmgr.msc`). |
| `Rooms server certificate with SHA-256 pin ... and a private key was not found in CurrentUser/My.` | The server certificate was created in the wrong account's store, or the pin is wrong. | Create it in the window that runs **as `poe-rooms`** (C3). The pin is the value that you wrote down there. Never take it from the exported `.cer`. |
| `Rooms requires a valid pinned server-auth certificate for 127.0.0.1.` | The certificate lacks the `127.0.0.1` address or Server Authentication, has expired or has no private key. | Create a new certificate with the exact C3 command and update `ServerCertificate`. |
| The browser warns that the connection is not private | You did not trust the server certificate in your own account. | Repeat the checked import in C3 with `trust-certificate`. Do not import the file by hand, and do not click through the warning. |
| The browser does not offer a certificate, or the host rejects the connection | The operator certificate is missing from your store, lacks Client Authentication, or does not match `OperatorCertificate`. | Run preflight. `cert.operator` says which. Create the certificate again in a **non-elevated** window and update the pin. |
| The certificate has expired after 90 days | Expected. | Create new certificates (C3), update both pins and restart the host. In the Alpha profile, see the next row first. |
| An Alpha host stops with `Unauthorized` after a new operator certificate | Its rooms and account holds belong to the operator certificate with which they were made. | This version cannot hand them over. If the old operator certificate is still valid, first put its pin back in `OperatorCertificate` and start the host: nothing is lost. Copy the results that you want to keep, cancel open rooms, [release](alpha-room-recovery.md#release-an-account-hold) what can be released and stop the host. Then set the new pin and back up the `data` folder ([H1](alpha-onboarding.md#h1-upgrade-owner-action-owner-gate), step 2). In the same `poe-rooms` window, remove every file in it, never only some of them, and start the host. The old rooms are then only in the backup, and Poe opens that only with the old certificate, so no longer once it has expired. Each seat's own hold record is outside that folder, so a usage limit or a lost turn still holds its account until you [release it](alpha-room-recovery.md#release-an-account-hold). A sign-in hold was only in the old folder: sign the seat in again before you start a room. |

## Sign-in and authentication (seats)

| You see | What it means | Fix |
| --- | --- | --- |
| `seat_busy` in the drill summary | Something still runs as a seat account. You switched user or locked the screen instead of signing out. | Sign in as the seat and **Sign out** from Start. Or restart the VM, then start the host again. |
| `stopped at identity` or `pin`; `clients.* FAIL` in preflight | The client is not the pinned build. The client may have updated itself, or the wrong file was unpacked. | Delete the client folder and repeat release.md step 3. Never run a client from your own account. |
| `NO PROBE CAPTURE` | The installation is older than the checkout, or a seat task cannot start (wrong password, disabled task). | Install from this checkout (B2), then enrol again (release.md step 5). |
| The client asks you to sign in during a turn, or the room shows `AuthRequired` | The seat's vendor sign-in has expired or was signed out. | Sign in to Windows as that seat, start the client by its full path, sign in with **your subscription**, then sign out of Windows fully. |
| The client offers an API key, a cloud project or "log in with API key" | Wrong sign-in route. | Choose the subscription or browser sign-in only. If the client gives no other choice, stop and report it. |
| The host refuses with a consent or accepted-risk message | `OperatorConsentUtc` is missing, lies in the future or lacks the `Z`. Or the Codex seat lacks `codex.apply_patch_reads`. | Print the time with the command in release.md step 7. Add the risk only after reading it. |
| The host says its account is an administrator | `poe-rooms` is in Administrators. | Remove it from Administrators. |

## A paid route or a purchase prompt appears

Stop at once and do not accept. Then:

1. Cancel the room in the dashboard, or [press Ctrl+C in the host window](release.md#stopping-the-host).
2. Run preflight. `env.routes WARN` lists any API-key, cloud-route or proxy **variable names** set for your account or the machine, without their values. Remove them in System Properties, Environment Variables, both user and system, then sign the seats out and back in.
3. For Antigravity, check that **AI Credit Overages** is **Never** and that **Use AI Credits** is off, then run `PoeWin.exe rooms-provider antigravity enrollment-check <seat profile directory>` as the seat account again ([google.md](google.md#3-enrollment-check-and-record)).
4. Compare your usage and credit pages with the values you noted before. Report any change on the release issue.

## Quotas and usage limits

| You see | What it means | Fix |
| --- | --- | --- |
| A turn ends with a usage-limit message, or a room pauses after a limit | Your subscription quota for that client is used up. | Stop the pilot. Note the time and the vendor's reset time. Do not switch to an API key or buy credits to continue. Run again after the reset. |
| Antigravity seat shows `UsageLimited` in every room | The usage hold is working: after a limit, the seat launches nothing until the host releases it. | Expected. Only release it once the quota has reset and you have reviewed the hold. Do not release it during the pilot. |
| Usage pages show more use than the turns you ran | Something else used the subscription, or a turn ran twice. | Stop. Keep `summary.txt` and the usage screenshots, and report them. |

## Rooms that pause or stop

The dashboards write most reasons out. For `hostStopped` the two-seat page says `Host stopped during the turn`, and Alpha says `the host stopped; check the transcript before resuming`. For `turnUnknown` the two-seat page says `Provider reported an unknown turn outcome`. Alpha says `a turn outcome is unknown`, also for `recoveredUnknown`.

| You see | What it means | Fix |
| --- | --- | --- |
| A room paused with `hostStopped` | The host stopped while the room was running. | Read the transcript, then resume. A turn that was cancelled is tried again with a fresh turn. If an Alpha room offers no Resume, read the reason on the dashboard. An agent that `is not ready`, or `Usage hold on` or `An unknown outcome holds` an agent: the room may only be waiting for it. A hold you can [release](alpha-room-recovery.md#release-an-account-hold). `The time limit ran out`, or a turn that `was interrupted and left no answer`: cancel the room. The second happens when the agent's answer came after the stop or the database was busy. |
| `Rooms host stop was not clean` in the host window | The host could not finish a turn or write a pause in time. | Leave the window open until it closes by itself, then start the host again and read the transcript. See [release.md: Stopping the host](release.md#stopping-the-host). |
| A room paused with `turnUnknown` or `recoveredUnknown` | Poe could not confirm how a turn ended, for example because the host window was closed, you signed out or Windows restarted during the turn. | Read the transcript and the drill summary before resuming. Do not resume on a guess. An Alpha room can then only be cancelled, and its agent's account is held until you [release it](alpha-room-recovery.md#release-an-account-hold). |
| A room stopped because an agent `failed to write its turn` | The agent's client ended with an error, or the host refused its answer. `Failed because` gives the reason. `the provider gave an error, or no answer that the host can keep` can also be a usage limit, because Poe cannot always tell one from another error, or an answer over the 16 KiB limit. | Read the finished turns, then cancel the room. If the reason can be a usage limit, check your usage with the provider first. If it can be a long answer, ask for a shorter one in the brief. **Same brief again** then fills the form for a new room with the same agents. |
| A room stopped because an agent `did not finish its turn in time` | One turn ran out of its own time. The room still had time left. | Cancel the room, then use **Same brief again**. If it happens again, make the brief shorter or narrower. |
| A room paused with "Refused because: Policy decision unrecorded" | The host could not write its record of the decision, so it refused the turn. | Cancel the room and stop the host. Check that the disk is not full and that no other program has `rooms\data\policy-decisions.sqlite` open. Then start the host again. |
| The host exits with a message that starts with `policy-decisions.sqlite` | The record of policy decisions was altered, is damaged or belongs to something else. | The folder admits only `poe-rooms`, so an administrator's window is refused. In a window of that account (the first two commands of onboarding C3), move `rooms\data\policy-decisions.sqlite`, and any `-wal` and `-shm` file beside it, to a folder in its profile and keep them. The next start creates a new file. Your rooms are in other files and stay as they are. |
| Repeated scheduler warnings in the host window | Another process holds the database, or the store has a problem. | Stop the host, check that no other `PoeWin.exe rooms` runs, then start it again. |
| `Rooms requires SQLite 3.37.0 or later for STRICT tables.` | Windows' built-in SQLite is too old. | Update Windows 11. The guide needs a current Windows 11 Pro. |

## Rollback

| You see | What it means | Fix |
| --- | --- | --- |
| After rollback, the host refuses `ConfigVersion` or `Features` | Older versions do not know these members. | Remove both from `pilot.json` (keep its owner). |
| After rollback, the database refuses `hostStopped` or `turnUnknown` | The newer version recorded reasons that the older one cannot read. | Stop the host. Restore the `rooms\data` backup taken before the upgrade (onboarding H2, step 4), then start again. A program rollback alone cannot undo this. |
| The installer refuses the older package | It is from an earlier installer generation (framework-dependent). | Roll back only to single-file packages of this generation. Otherwise restore the VM snapshot. |
| `Rooms seat ... does not match its enrolment record or this host. Re-run Enable-RoomSeats.ps1.` after a rollback or upgrade | The seat records name the previous program, so the host does not start. | Enrol the seats again (release.md step 5). |

## The checking tool itself

| You see | What it means | Fix |
| --- | --- | --- |
| `Could not run: ...` and exit 2 | Wrong options, or the evidence folder already exists. | Check the command against the guide. `collect-evidence` never overwrites, so choose a new `--out` or leave it out. |
| `Evidence still names this user or machine; nothing was written.` | A detail would have included your user or machine name. | Nothing was written. Report the check ID (not the text) on the release issue. |
| `dotnet` not found | The .NET SDK is not installed. | Install the x64 .NET 10 SDK, in the version that the release issue names (onboarding B1). |
