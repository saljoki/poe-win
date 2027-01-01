# Poe Alpha 0.1 on Windows: owner's onboarding guide

This guide takes you, the owner, from an empty Windows 11 Pro machine to a working Poe Rooms installation, then to the two-seat preview with the real Claude Code and Codex clients, and optionally to a third seat. It also covers stopping, upgrading, rolling back and removing Poe. Problems and fixes are in [alpha-troubleshooting.md](alpha-troubleshooting.md).

> **Status (24 Dec 2026, main `96615f5`).** The builder has run none of these steps on Windows. They were written from the scripts and the code on `main`, which has included A06 (#180) and A01 (#184) since 13 December 2026. The checking tool's offline tests run in CI on Linux and on windows-2025. The preflight's reading of `Features`, and what this guide says about it, are checked in the Rooms integration tests, which require it to accept and refuse what the host in the same commit does. Every step marked **OWNER GATE** is yours to run and record. Nothing in this guide is a production deployment. Release is not authorised by this guide: the owner decides, step by step.

## How to read this guide

Each step is labelled with who does it:

- **Owner action**: only you can do this step. These steps involve signing in, choosing passwords, accepting vendor terms or risks, deciding something, or running a live test.
- **Automatic**: a Poe script does this when you run it. Nothing to decide, but read what it prints.
- **OWNER GATE**: a check that has not been run on a real machine. Run it, keep the evidence and stop if it fails.

Run every command in **Windows PowerShell 5.1** (it comes with Windows 11), opened with **Run as administrator**, unless the step says otherwise. Allow scripts in that window only:

```powershell
Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass
```

Nothing in this guide creates an online account, a cloud resource, an API key or a payment method. Poe never asks for, stores or prints your passwords or vendor sign-in tokens. If anything asks you for an API key, a cloud project or a purchase, stop (see [Troubleshooting: paid route](alpha-troubleshooting.md#a-paid-route-or-a-purchase-prompt-appears)).

## What exists today and what is still coming

| Part | On main today | Still coming (do not attempt yet) |
| --- | --- | --- |
| Install, upgrade, rollback, uninstall of `PoeWin.exe` | Yes (`install\Install.ps1`, `install\Uninstall.ps1`), and the candidate build with `AlphaReleaseVerify.ps1` (A06 [#180](https://github.com/saljoki/poe-win/pull/180)) | |
| Rooms host with the legacy synthetic pilot and the startup exercise | Yes (`PoeWin.exe rooms`) | |
| Operator-created rooms with synthetic agents (`AlphaRoom` profile) | Yes (A01 [#184](https://github.com/saljoki/poe-win/pull/184)), with the Alpha dashboard | |
| Two real seats, check run and consent run | Yes, as the live pilot drill (#63/#64). **Never run against a real client** | |
| Operator-created rooms with **real** seats, with history and control | No | The qualification of the seats (A02 #175), plus everything in Part E |
| Third seat (Antigravity) | Tooling only (#164). Pin, enrolment digest and runtime review are all empty, so it stays off | Reviewed pin and record PRs, C27 runtime wiring |

## Part A. Before you start

### A1. The machine (Owner action)

1. A **disposable Windows 11 Pro x64** virtual machine on NTFS. Take a snapshot before you start, so that you can go back. Do not use your everyday workstation.
2. Keep it on a network you control. It needs internet access only to download the pinned clients and for the clients to reach their vendors.
3. Sign in as yourself with an administrator account. In this guide that account is called **the operator**.
4. Install the **x64 .NET 10 SDK** and **PowerShell 7.4 or later** from Microsoft. Poe itself needs neither. The package verifier needs PowerShell 7, and the checking tool needs the SDK. To build the package you need the exact versions that the release issue names (B1). The installer and the drills still run in the built-in Windows PowerShell 5.1.
5. Put the Poe checkout in your own profile, for example `C:\Users\<you>\poe-win`. Never put it in a folder that other accounts can change, such as `C:\src`. The elevated scripts refuse to run from such a folder.

### A2. Your decisions (Owner action, OWNER GATE)

Do not go on until you have made each of these decisions. Write down the date.

1. You have read each vendor's current terms and decided that using its command-line client on your own subscription is permitted. See [providers.md](providers.md#evidence-for-an-operator-decision).
2. You accept the open risks in [security.md](security.md#proposed-windows-subscription-seats). They include server-delivered settings and, for Codex, `codex.apply_patch_reads`.
3. You will use only **non-sensitive, made-up** briefs. Do not use client data, production data or anything private.
4. You know how much each turn uses from your subscriptions, and you will check your usage pages before and after (Part E5).

### A3. Run the preflight check (Automatic, read-only)

From the checkout:

```powershell
cd $env:USERPROFILE\poe-win
dotnet run --project tests\Poe.Alpha.Onboarding.Tests -c Release -- preflight
```

The check changes nothing, starts nothing and prints no password, token, certificate key or configuration value. Each line starts with one of these statuses:

| Status | Meaning |
| --- | --- |
| `PASS` | Fine. |
| `FAIL` | Fix it before going on. The line says how. |
| `WARN` | Read the line. For example, a port in use is expected while the Rooms host runs. |
| `OWNER` | A step in this guide that you have not done yet. |
| `SKIP` | Not applicable yet, or not checked without an elevated window. |

Run it again at the end of each part. On an empty machine, expect `OWNER` lines for the installation, the Rooms configuration and the clients. Exit code 0 means nothing failed, 1 means something failed and 2 means the check could not run.

## Part B. Get a trusted package, then install

The package format and its verifier come from A06 ([#180](https://github.com/saljoki/poe-win/pull/180), [acceptance guide](alpha-release-acceptance.md)). This guide adds no trust format of its own.

A package is a ZIP named for its version, and its `.sha256` file sits beside it. Inside the ZIP are:

- `release.json`, which records the version, the source revision and the SHA-256 of `payload/PoeWin.exe`;
- `payload/PoeWin.exe`;
- the `install` scripts;
- the documentation.

The package is trusted only when the following values match the reviewed release evidence on the release issue:

- the ZIP's SHA-256;
- the 40-character revision;
- the version (`0.1-preview` or `0.1-alpha`).

Never copy these values from the package or the `.sha256` file beside it.

### B1. Verify the package (Owner action, PowerShell 7, not elevated)

`AlphaReleaseVerify.ps1` needs **PowerShell 7.4 or later** (`pwsh`). It runs as yourself and does not need administrator rights. Use the checkout at the reviewed revision. Extract into a **new** folder under your profile.

There is no download. CI builds a candidate, records its digests and deletes it, so the commands below build the ZIP again. Take every value from the candidate record on the release issue ([#173](https://github.com/saljoki/poe-win/issues/173)). Use Windows and the .NET SDK and PowerShell versions named in the record, because other versions can give another digest. The ZIP goes to `poe-alpha\zip` in your profile, and the commands print its path. Keep it there: it is your rollback target (H2).

```powershell
# In PowerShell 7 (pwsh), not as administrator
cd $env:USERPROFILE\poe-win
git fetch origin
git checkout --detach <revision from the release issue>
$zipHash  = '<ZIP SHA-256 from the release issue>'
$revision = '<40-character revision from the release issue>'
$version  = '0.1-preview'
$archive  = (& .\tests\Poe.Collaboration.Integration.Tests\AlphaReleasePackage.ps1 -Revision $revision -Version $version `
    -SdkVersion '<.NET SDK version from the release issue>' -OutputDirectory "$env:USERPROFILE\poe-alpha\zip").Archive
$archive
$pkg      = "$env:USERPROFILE\poe-alpha\$version-$($revision.Substring(0,8))"
& .\tests\Poe.Collaboration.Integration.Tests\AlphaReleaseVerify.ps1 -Archive $archive -Sha256 $zipHash `
    -Revision $revision -Version $version -Destination $pkg
```

The verifier checks the following, and makes the extracted folder available only when every check passes:

- the ZIP digest;
- that `release.json` names that revision and version;
- the `payload/PoeWin.exe` digest;
- the SHA-256 of every file in the ZIP, against the `files` list in `release.json`.

On any error, such as `Candidate archive SHA-256 mismatch.`, delete the ZIP and its `.sha256` file and stop. `Candidate output already exists.` is different: you built this ZIP before. Set `$archive` to its path in `poe-alpha\zip` and run only the last command. See [Troubleshooting](alpha-troubleshooting.md#package-and-installer).

Then re-check the extracted folder immediately before installing. This step is read-only and runs as yourself:

```powershell
dotnet run --project tests\Poe.Alpha.Onboarding.Tests -c Release -- verify-package $pkg $revision $version
```

It must print `TRUSTED trusted`. It also prints the `payload/PoeWin.exe` SHA-256, which you need in B2. It refuses in each of these cases:

- a link anywhere in the folder;
- `release.json` without its per-file `files` list;
- any file that is changed, missing or not on that list (installer scripts included);
- any file in `payload` other than `PoeWin.exe`;
- a manifest for another revision or version.

Its messages never repeat file names from the package. This re-check does not replace the ZIP verification. The trust anchor is the ZIP SHA-256 from the release issue, so verify every new install, upgrade or rollback by running `AlphaReleaseVerify.ps1` again into a **fresh** folder. Install straight from that folder, and do not edit it.

**Signature (OWNER GATE).** The candidate is not code-signed. If a later release is signed, `Get-AuthenticodeSignature "$pkg\payload\PoeWin.exe"` must report `Valid`, with the signer named on the release issue.

**Without a candidate (interim path).** If the release issue records no candidate for the revision you want to try, build from the exact reviewed commit on `main`, as in the [README](../../README.md#run-the-pilot) (`dotnet publish src\PoeWin -c Release -r win-x64 -o <folder>`). Write down the commit and the `PoeWin.exe` SHA-256. That build is a test build, not a release.

### B2. Install (Automatic, elevated Windows PowerShell, OWNER GATE)

The installer runs in **Windows PowerShell 5.1** (x64) opened with **Run as administrator**, not in PowerShell 7. Run it from the verified folder:

```powershell
Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass
$pkg = '<the folder verified in B1>'
$exe = '<payload/PoeWin.exe SHA-256 printed in B1>'
& "$pkg\install\Install.ps1" -Payload "$pkg\payload" -ExpectedSha256 $exe
```

`-ExpectedSha256` makes the installer refuse a payload that differs from the verified one. The option comes with the #180 candidate installer. An installer from before #180 does not accept it: for such a version, reinstall only from its original trusted ZIP, freshly verified.

The installer does the following:

- creates `C:\Program Files\PoeWin`, and in it a `state` folder that only SYSTEM and Administrators can open;
- creates the dedicated `PoeWinWorker` account with a random password that nobody sees;
- registers the scheduled fixture, recovery, health and triage tasks (add `-OnDemand` to keep the daily fixture idle);
- copies `PoeWin.exe` and `Supervise.ps1` into a folder named after a hash of both, and records that name in `state\version`.

Running it again with the same package changes nothing. Then confirm that the installed program is the one you verified:

```powershell
dotnet run --project tests\Poe.Alpha.Onboarding.Tests -c Release -- preflight --expect-exe <payload/PoeWin.exe SHA-256 printed in B1>
```

`install.trusted` must be `PASS`.

### B3. Check that the existing scheduled jobs still work (Automatic, OWNER GATE)

```powershell
Start-ScheduledTask -TaskName PoeWin-Fixture
Start-Sleep 30
Get-Content 'C:\Program Files\PoeWin\state\ledger.jsonl' -Tail 3
```

The last line should show a completed fixture run. The overnight, WhatsApp and live lanes stay off unless you enable them separately, as described in the [README](../../README.md) and [overnight.md](../overnight.md). This guide does not enable them.

## Part C. The Rooms host: account, folder, certificates, start, open, stop

### C1. The host account (Owner action)

Create an ordinary local account for the Rooms host. It must not be an administrator. Choose a strong password. Windows keeps it, and Poe never stores it.

```powershell
New-LocalUser -Name 'poe-rooms' -Password (Read-Host -AsSecureString 'Password for poe-rooms') -PasswordNeverExpires -AccountNeverExpires -Description 'Poe Rooms host'
Add-LocalGroupMember -SID 'S-1-5-32-545' -Member 'poe-rooms'
```

### C2. The private Rooms folder (Owner action, OWNER GATE)

Only the host account, SYSTEM and Administrators may have access. The host can read the folder and create its `data` folder in it, but it cannot change anything else.

```powershell
$rooms = 'C:\Program Files\PoeWin\rooms'
New-Item -ItemType Directory -Path $rooms | Out-Null
$hostSid = (Get-LocalUser -Name 'poe-rooms').SID.Value
icacls $rooms /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' "*${hostSid}:(OI)(CI)RX"
icacls $rooms /grant "*${hostSid}:(AD)"
icacls $rooms /setowner '*S-1-5-32-544'
```

### C3. Certificates (Owner action, OWNER GATE)

You need two certificates. The **server certificate** lives in the host account's store. The **operator certificate** lives in your own store and is what your browser shows to the host. The configuration pins each certificate by its SHA-256. These are local, self-signed certificates that do not leave the machine.

**Server certificate.** Open a PowerShell window as the host account:

```powershell
$hostAccount = Get-Credential -UserName "$env:COMPUTERNAME\poe-rooms" -Message 'Rooms host'
Start-Process powershell.exe -Credential $hostAccount -LoadUserProfile -WorkingDirectory "$env:SystemRoot\System32"
```

In the **new window** (running as `poe-rooms`), create the certificate. Then **show its SHA-256 in this window** and write it down on paper or on your phone. That written value is your independent record. Do not copy it into a file:

```powershell
$cert = New-SelfSignedCertificate -Type Custom -Subject 'CN=Poe Rooms local server' -KeyUsage DigitalSignature,KeyEncipherment `
    -TextExtension @('2.5.29.17={text}IPAddress=127.0.0.1','2.5.29.37={text}1.3.6.1.5.5.7.3.1') `
    -CertStoreLocation Cert:\CurrentUser\My -NotAfter (Get-Date).AddDays(90)
$sha = [Security.Cryptography.SHA256]::Create()
[BitConverter]::ToString($sha.ComputeHash($cert.RawData)).Replace('-','')   # WRITE THIS DOWN
Export-Certificate -Cert $cert -FilePath "$env:PUBLIC\poe-rooms-server.cer" -Type CERT | Out-Null
exit
```

Only the public part leaves the store. The private key stays with `poe-rooms`. Every account on the machine can write to `C:\Users\Public`, so the exported file is not trusted until you have checked it.

**Check the exported file and trust it in one step.** Back in your own window, type the value you wrote down. Do not paste it from the file:

```powershell
$serverCer = "$env:PUBLIC\poe-rooms-server.cer"
$written   = '<the 64 hex digits you wrote down>'
dotnet run --project tests\Poe.Alpha.Onboarding.Tests -c Release -- trust-certificate $serverCer $written
```

The tool reads the file **once**, checks those bytes against your written value, and adds that exact checked certificate to your Trusted Root store. It does not read the file a second time, so a file replaced after the check is never the one trusted. Do not use `Import-Certificate` on the public file. Go on only if it prints `TRUSTED cert.trusted`. Then:

```powershell
$serverPin = $written
Remove-Item -LiteralPath $serverCer
```

Windows asks you to confirm the new trusted certificate. This trust applies only to your own account. Later, preflight confirms that the certificate the host pins is in your Trusted Root store (`cert.server-trust PASS`).

**If it prints `STOP cert.mismatch`** (or `cert.format`), nothing was trusted. Then:

1. Delete the file: `Remove-Item -LiteralPath $serverCer`.
2. Open the `poe-rooms` window again (as above) and delete the certificate you created there: `Get-ChildItem Cert:\CurrentUser\My | Where-Object Subject -eq 'CN=Poe Rooms local server' | Remove-Item`.
3. Check `C:\Users\Public` for other files that you did not create, and report the mismatch on the release issue. Someone or something replaced the file.
4. Start C3 again. If it mismatches a second time, stop and use a fresh VM.

**Operator certificate.** Create it in a **non-elevated** PowerShell window, so that it goes to your own store:

```powershell
$client = New-SelfSignedCertificate -Type Custom -Subject 'CN=Poe Rooms operator' -KeyUsage DigitalSignature `
    -TextExtension '2.5.29.37={text}1.3.6.1.5.5.7.3.2' -CertStoreLocation Cert:\CurrentUser\My -NotAfter (Get-Date).AddDays(90)
Export-Certificate -Cert $client -FilePath "$env:USERPROFILE\poe-rooms-operator.cer" -Type CERT | Out-Null
(Get-FileHash -Algorithm SHA256 "$env:USERPROFILE\poe-rooms-operator.cer").Hash
```

The last line prints the operator pin. Do not export the private key, and never copy the operator certificate to another account.

### C4. The configuration file (Owner action)

Write `pilot.json` without a byte-order mark. Then make Administrators its owner, because the host refuses a file that you own personally:

```powershell
$operatorPin = '<operator pin from C3>'
$json = '{"Enabled":true,"Port":8741,"ServerCertificate":"' + $serverPin + '","OperatorCertificate":"' + $operatorPin + '"}'
[IO.File]::WriteAllText('C:\Program Files\PoeWin\rooms\pilot.json', $json)
icacls 'C:\Program Files\PoeWin\rooms\pilot.json' /setowner '*S-1-5-32-544'
dotnet run --project tests\Poe.Alpha.Onboarding.Tests -c Release -- preflight
```

`rooms.config`, `cert.operator` and `cert.server-trust` must be `PASS`. The check reports the shape of the file and never prints the pins or the port.

### C5. Start, open and stop the host (Owner action, OWNER GATE)

**Start** the installed program as the host account:

```powershell
$installed = [IO.File]::ReadAllText('C:\Program Files\PoeWin\state\version')
$image = "C:\Program Files\PoeWin\$installed\PoeWin.exe"
Start-Process -FilePath $image -ArgumentList 'rooms' -Credential $hostAccount -LoadUserProfile -WorkingDirectory "$env:SystemRoot\System32"
```

The program opens its own window. If it refuses to start, that window closes at once, before you can read the reason. Start it again from the same elevated window, in a PowerShell window that stays open:

```powershell
Start-Process powershell.exe -ArgumentList "-NoProfile -NoExit -Command & '$image' rooms" -Credential $hostAccount -LoadUserProfile -WorkingDirectory "$env:SystemRoot\System32"
```

The reason is the last line before the prompt. `$image` must come from your window, because `poe-rooms` cannot read `state\version`. See [Troubleshooting](alpha-troubleshooting.md).

**Open** `https://127.0.0.1:8741/collaboration/` in Edge or Chrome on the same machine, in your own account. When the browser asks, choose the **Poe Rooms operator** certificate.

**Stop** the host by pressing Ctrl+C in its window. A turn that is running is recorded as cancelled, and its room pauses (`hostStopped`). An Alpha room whose deadline has passed by then is completed instead. If the window reports `Rooms host stop was not clean`, leave it open until it closes by itself, which can take 13 minutes.

Do not close the window to stop the host, and stop it before you sign out or restart Windows. Each of these ends the host at once, without recording anything. A turn that was running is then recorded as Unknown at the next start. In the Alpha profile that also holds the agent's account until you [release it](alpha-room-recovery.md#release-an-account-hold). See [release.md: Stopping the host](release.md#stopping-the-host).

If the window does not respond, end the process:

```powershell
Get-CimInstance Win32_Process -Filter "Name='PoeWin.exe'" | Where-Object CommandLine -match ' rooms\s*$' | ForEach-Object { Stop-Process -Id $_.ProcessId }
```

Start the host again with the same command as before.

## Part D. Synthetic smoke tests (no accounts, no models)

D1 and D2 test the **legacy** profiles that are on `main` today. D3 is the **Alpha Rooms** profile, the operator-created rooms of Alpha 0.1. Keep the evidence for each separate, and record which profile each piece of evidence came from.

### D1. Legacy: the built-in two-seat synthetic pilot (Owner action, OWNER GATE)

With the configuration from C4, create a room in the dashboard with a made-up brief, start it and watch the two synthetic participants. They are not real models. The room should finish one round with a synthesis. Pause, resume and cancel a second room to check the controls.

### D2. Legacy: the one-shot startup exercise (Owner action, OWNER GATE)

Stop the host. Change `pilot.json` to the following (keep its owner), then start the host again:

```json
{"Enabled":true,"Port":8741,"ServerCertificate":"<server pin>","OperatorCertificate":"<operator pin>","ConfigVersion":2,"Features":{"SyntheticRoom":true}}
```

At start-up, the host runs one fixed three-agent room by itself and prints a synthesis with three role-labelled assessments. After a restart it keeps only its policy decisions, in `rooms\data\policy-decisions.sqlite`. This exercise is **not** the Alpha journey.

### D3. Alpha Rooms: operator-created rooms with synthetic agents (Owner action, OWNER GATE)

This step needs a build that includes A01 ([#184](https://github.com/saljoki/poe-win/pull/184)) and the Alpha dashboard. Both have been on `main` since 13 December 2026. A build from `f555f73` refuses this profile. The reference is [alpha-host.md](alpha-host.md).

1. Stop the host. Back up the **whole** `rooms\data` folder while the host is stopped (H1, step 2). Keep a copy of the current `pilot.json`.
2. Set `pilot.json` to the following, with no `Seats` and no other switch on. Keep the file's owner:

   ```json
   {"Enabled":true,"Port":8741,"ServerCertificate":"<server pin>","OperatorCertificate":"<operator pin>","ConfigVersion":2,"Features":{"AlphaRoom":true}}
   ```

   Run preflight. `rooms.config` must say `Shape accepted (Alpha Rooms profile ...)`. It refuses `AlphaRoom` alongside another switch that is on. Leave `Seats` out: preflight and the host accept one Claude and one Codex seat here, but the host does not let you use them (Part F).
3. Start the host (C5) and open the dashboard. **No room is created automatically.** The workspace must say **Practice agents**, and so must every room you open. A missing dashboard or API is a failed check: stop and report it.
4. Create a room: a title, a made-up brief (for example, "Compare a short walkthrough with a checklist for onboarding"), Roundtable, and two eligible agents with different roles. Start it. Check the independent assessments, the attributed peer replies and the synthesis. Repeat with three agents.
5. In a running room, pause it, send a note under **Note to all agents**, then resume it. Cancel a second room while it runs. If the dashboard reports a conflict, refresh it and decide again.
6. Stop the host, start it again and reopen both rooms. The room IDs, message order, your note, the final states and the synthesis must be unchanged. There must be no duplicate turns. Repeat after you sign out and after a reboot.
7. **Rollback of the profile.** Stop the host, restore the `pilot.json` from step 1 and start the host again. The earlier profile returns. Before you roll back the **program** (H2), cancel the active Alpha room and let it settle, or keep the stopped data folder for repair with an Alpha-capable build. Never delete the store to clear a stuck turn.

### D4. Record the evidence (Automatic)

```powershell
$pkg      = '<the folder verified in B1>'
$revision = '<40-character revision from the release issue>'
$version  = '0.1-preview'
dotnet run --project tests\Poe.Alpha.Onboarding.Tests -c Release -- collect-evidence --package $pkg --revision $revision --version $version --expect-exe <payload/PoeWin.exe SHA-256>
```

The evidence goes to a new folder under `%LOCALAPPDATA%\PoeAlpha\evidence`, with two files:

- `evidence.json`: a fixed set of fields, namely the OS, the statuses, the check codes, the revision, the version and the executable hash;
- `summary.txt`.

Your user name, your machine name, e-mail addresses, profile paths, tokens and secret-looking text are removed. Configuration values such as the pins and the port are never included. The tool refuses to write anything that still names you. Read `summary.txt` before you share it. In the interim path, leave out `--package`, `--revision` and `--version`.

## Part E. Two-seat preview with real clients (0.1-preview)

This part uses your subscriptions. Follow [release.md: Live pilot](release.md#live-pilot-the-operators-path-revision-3-pr-3b-2) exactly. That section is the reviewed procedure, and the summary below only shows who does what. **No step of it has run against a real client.**

| Step in release.md | Who | What |
| --- | --- | --- |
| 1. Your gates | **Owner action** | The decisions in A2. |
| 2. The installation | Automatic | Part B, from the same commit as the drill. |
| 3. Install the pinned client builds | **Owner action** | Download the two official packages from the npm registry, check the `sha512` integrity, unpack them into `C:\Program Files\PoeClients`, then check the `.exe` SHA-256. Preflight reports `clients.claude` and `clients.codex` as `PASS` only for the pinned builds. Never run them from your own account. |
| 4. Create the two seat accounts | **Owner action** | `poe-claude` and `poe-codex`: ordinary users, not administrators, used for nothing else. |
| 5. Enrol the seats | Automatic, after you type the passwords | `Enable-RoomSeats.ps1` checks each password, records the pinned executables, creates the seat tasks, capture folders and usage hold records, and prints the `Seats` fragment. |
| 6. Sign each seat in, then sign it out | **Owner action** | Sign in to Windows as the seat, start the client by its full path and complete the vendor's own subscription sign-in. Then **sign out of Windows fully**. Do not copy login files between accounts. |
| 7. Add the Seats entry | **Owner action** | Paste the fragment, add your consent time in UTC ending in `Z`, and add `AcceptedRisks` to the Codex seat. Run preflight: `rooms.config` must be `PASS`. It checks `Seats` with `"Enabled": false` too, so you can correct a mistake before you switch Rooms on. |
| 8. Restart the host | **Owner action** | Part C5. |
| 9. The check run | Automatic | `LivePilotDrill.ps1` changes nothing and calls no model. Fix every `FAIL` and run it again. |
| 10. The consent run | Automatic, with your consent | `LivePilotDrill.ps1 -Consent` runs one room, and a second one if the first pauses before Codex has had its turn: at most two Claude turns and one Codex turn. |
| 11. Read the evidence | **Owner action** | `summary.txt` under `%LOCALAPPDATA%\PoeRooms\evidence`. Share that file, not the raw captures. |
| 12. After sign-out and after a reboot | **Owner action** | Start the host again, then repeat steps 9 and 10. Keep each `summary.txt`. |

### E5. Subscription controls (Owner action)

- **Before and after** each consent run, open your Claude and ChatGPT/Codex usage pages and note the remaining allowance. Nothing should change except the turns of the run.
- Each seat signs in with **your subscription only**. If any client asks for an API key, a cloud project or a payment, stop. Preflight warns if any API-key, cloud-route or proxy variable (`ANTHROPIC_API_KEY`, `OPENAI_API_KEY`, `GOOGLE_*` and similar) is set on the machine. Remove such variables from machine-wide settings, because the seat accounts could inherit them.
- The pilot room limits are one round, two turns, 300 seconds per turn and 900 seconds per room. The alpha has no paid fallback.
- If you hit a usage limit, stop. Wait for the quota to reset and record the time. See [Troubleshooting: quotas](alpha-troubleshooting.md#quotas-and-usage-limits).

## Part F. Native rooms with real seats (Alpha target): not yet

D3 runs operator-created rooms with **synthetic** agents. Running the same rooms with the real Claude Code and Codex seats needs further work that is not ready:

- the qualification of the A02 runtime and its host binding (#175);
- pinned clients;
- managed tool denial;
- account isolation;
- a durable quota hold;
- your signed-in pilot from Part E.

No `pilot.json` switch enables this today. With `AlphaRoom` the host accepts one enrolled Claude and one enrolled Codex seat and shows them, but every one is unavailable (`qualificationRequired`, see [alpha-host.md](alpha-host.md#native-seat-composition)). Any other `Seats` list is refused. When the seats are qualified, this section will gain the exact steps.

**Acceptance for the preview (OWNER GATE):**

1. In a new room, both seats give an independent first answer.
2. At least one seat replies to the other.
3. You pause and resume the room, then cancel a second room.
4. After the host restarts, and after a reboot, the first room's history reopens.

## Part G. Optional third seat (Antigravity): approved only

This seat stays off until **all** of the following are on `main` through reviewed PRs:

- the client pin;
- the C27 runtime review;
- your enrolment record digest.

Follow [google.md: Operator runbook](google.md#operator-runbook). The owner actions there are:

- create a dedicated Windows account and confirm that it has no `GEMINI_*`, `GOOGLE_*`, `AGY_*` or `ANTIGRAVITY_*` variable, and no `HTTP_PROXY`, `HTTPS_PROXY` or `ALL_PROXY`;
- install the stable CLI as that account;
- sign in with your personal Google account in the browser (not a Cloud project, API key or ADC);
- set **AI Credit Overages** to **Never** and leave **Use AI Credits** off;
- take screenshots of the plan and overage pages;
- run `PoeWin.exe rooms-provider antigravity pin-candidate` and open the pin PR;
- once that PR is merged, install a build that contains it, and only then run `enrollment-check` as that account. Before that it always fails, because no pin is compiled in;
- continue with [step 3 of the runbook](google.md#3-enrollment-check-and-record): the record and its review PR.

The pilot is one disposable room with two rounds. Note your credit balance before and after. Stop at once if the balance falls by any amount, or on `UsageLimited`, `AuthRequired`, a self-update or any purchase prompt. If Antigravity cannot be enabled safely, the release is a clearly labelled **two-provider preview**, with your approval.

## Part H. Upgrade, rollback, sign-out and reboot, removal

### H1. Upgrade (Owner action, OWNER GATE)

1. Wait until no room is running. Stop the Rooms host (C5).
2. Back up `C:\Program Files\PoeWin\rooms\data` with the host stopped. The access rules of that folder admit only `poe-rooms`. As an administrator you cannot list, read, copy or replace the files in it: your own window answers that access is denied, elevated or not. Do not change the folder's owner or access rules to get in. Open the `poe-rooms` window again (the first two commands of C3) and run there:

   ```powershell
   try {
       $data   = 'C:\Program Files\PoeWin\rooms\data'
       $backup = "$([Environment]::GetFolderPath('UserProfile'))\poe-rooms-backup\$(Get-Date -Format yyyyMMdd-HHmmss)"
       # A running host holds rooms.lock, so this stops here if one runs. Holding the file keeps a host from starting before the end.
       $lock = [IO.File]::Open((Join-Path $data 'rooms.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
       New-Item -ItemType Directory -Path $backup -ErrorAction Stop | Out-Null
       New-Item -ItemType File -Path "$backup\INCOMPLETE" -ErrorAction Stop | Out-Null
       Get-ChildItem -LiteralPath $data -Force -ErrorAction Stop | Where-Object Name -ne 'rooms.lock' | Copy-Item -Destination $backup -Recurse -ErrorAction Stop
       Remove-Item -LiteralPath "$backup\INCOMPLETE" -ErrorAction Stop
       "Backup complete: $backup"
   } catch {
       Write-Warning 'There is no backup.'
       throw
   } finally {
       if ($lock) { $lock.Dispose() }
   }
   ```

   You have a backup only when the last line says `Backup complete:`. Write down the folder that it names. The folder holds every file, with any `-wal` and `-shm` file, except `rooms.lock`, which is empty and which the host makes again. It is in the profile of `poe-rooms`, which other ordinary accounts cannot open, and it goes when you delete that profile (H4).

   `There is no backup.` comes with the reason, for example that another process uses `rooms.lock` because the host still runs. `data` is as it was. Remove the cause and run the commands again. A folder in `poe-rooms-backup` that holds a file named `INCOMPLETE` is an unfinished copy: delete it.
3. Verify the new package as in B1: run `AlphaReleaseVerify.ps1` with the release issue's ZIP SHA-256, revision and version into a **new** folder, then run `verify-package`. Then, from **that** folder in elevated Windows PowerShell, run `& "$pkg\install\Install.ps1" -Payload "$pkg\payload" -ExpectedSha256 <its payload SHA-256>`. A new version folder appears. The old version folder stays as it is.
4. If you use seats, enrol again (release.md step 5), because the seat records name the installed program. If you made `%ProgramData%\PoeWin\seat-holds` by hand for an earlier version, the first enrolment can warn that a usage hold record is missing. [How to tell this from a lost record](alpha-providers.md#a-missing-or-damaged-record).
5. Run preflight with `--expect-exe` for the new hash, start the host and open the dashboard.

### H2. Rollback (Owner action, OWNER GATE)

1. Stop the Rooms host.
2. Keep each previous **ZIP** (B1 puts it in `poe-alpha\zip`) and its release-issue values (ZIP SHA-256, revision, version) as rollback targets. Do not rely on an old extracted folder. Verify the previous ZIP again with `AlphaReleaseVerify.ps1` into a fresh folder and run `verify-package`. Then run that package's own installer against its own payload. Add `-ExpectedSha256 <its payload SHA-256>` if that installer accepts it (#180 or later). An earlier installer does not, so it relies on the fresh verification alone. Only a package of the same installer generation (single-file `PoeWin.exe`) is accepted.
3. If the older version does not know `ConfigVersion`, `Features` or `AlphaRoom`, restore the matching `pilot.json` first, because older versions refuse unknown members. With `AlphaRoom` in use, first cancel the active Alpha room and let it settle (D3, step 7).
4. A database that has recorded `hostStopped` or `turnUnknown` cannot be opened by versions from before those reasons existed. In that case, restore the backup from H1. Rolling back the program does not undo a database change. See [release.md: Rollback](release.md#rollback).

   Keep the `data` folder itself, because its access rules belong to it, and replace the files in it. With the host stopped, first back up the current files as in H1, step 2. Then run in the same `poe-rooms` window:

   ```powershell
   try {
       $backup = '<the folder that H1, step 2 printed before the upgrade>'
       $data   = 'C:\Program Files\PoeWin\rooms\data'
       $result = 'Nothing was changed.'
       if (-not (Test-Path -LiteralPath "$backup\rooms.sqlite") -or (Test-Path -LiteralPath "$backup\INCOMPLETE")) { throw 'That folder holds no complete backup.' }
       # As in H1, this stops here if a host runs.
       $lock = [IO.File]::Open((Join-Path $data 'rooms.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
       # The backup must lie outside data, because data is emptied below. Paths cannot show that, since one folder can have several.
       # A lock file that is in use is the one held here. A rooms.sqlite in a folder of data belongs to a backup.
       Get-ChildItem -LiteralPath $backup -Recurse -Force -Filter rooms.lock -ErrorAction Stop | ForEach-Object {
           try { $_.Open('Open', 'Read', 'None').Dispose() } catch [IO.IOException] { throw 'That folder is in use: it is the data folder itself, or data is in it.' }
       }
       if (Get-ChildItem -LiteralPath $data -Directory -Force -ErrorAction Stop | Get-ChildItem -Recurse -Force -Filter rooms.sqlite -ErrorAction Stop) { throw 'A folder in data holds a backup. Move it out of data first.' }
       $result = 'The data is incomplete. Do not start the host.'
       Get-ChildItem -LiteralPath $data -Force -ErrorAction Stop | Where-Object Name -ne 'rooms.lock' | Remove-Item -Recurse -Force -ErrorAction Stop
       Get-ChildItem -LiteralPath $backup -Force -ErrorAction Stop | Where-Object Name -ne 'rooms.lock' | Copy-Item -Destination $data -Recurse -ErrorAction Stop
       'Restore complete.'
   } catch {
       Write-Warning $result
       throw
   } finally {
       if ($lock) { $lock.Dispose() }
   }
   ```

   Start the host only after `Restore complete.` Otherwise:

   - `Nothing was changed.` The reason comes with it: the host still runs, or the folder is not a complete backup, is `data` itself or has `data` in it, or a folder in `data` holds a backup. `data` and the backups are as they were. In the last case, first move that folder out of `data` in this window, for example to `poe-rooms-backup` in the profile. If it is the backup to restore, give its new place in the commands.
   - `The data is incomplete. Do not start the host.` Some files are deleted or not yet back, and a host could start with an empty or damaged history. Both backups are unchanged. Remove the cause, for example a full disk or another program that has a file in `data` open, and run the commands again. They start from the beginning.
   - None of these lines, because the window closed or Windows restarted: treat the data as incomplete.
5. Enrol the seats again, then run the check run.

### H3. Sign-out and reboot evidence (Owner action, OWNER GATE)

- For the scheduled jobs: run `tests\Windows11Release.ps1`. It has three phases (`Prepare`, `ArmReboot -RestartDisposableVM` and `Verify`), with the previous and current payloads, as the [README](../../README.md#prove-sign-out-and-reboot-on-windows-11-pro) describes. Export `state\release-proof.json`. `Prepare` refuses a machine that has `C:\Program Files\PoeWin`, so use a second fresh VM, or save your evidence and go back to the snapshot from A1.
- For the seats: follow release.md step 12, then run `collect-evidence` again.

### H4. Remove everything (Owner action)

1. Stop the Rooms host. Your room history is in `rooms\data`, and the backups of H1 are in the profile that step 4 deletes. To keep either, first copy it in a window of `poe-rooms` (H1, step 2) to a folder that your own account can open.
2. Run `.\install\Enable-RoomSeats.ps1 -Remove`, if you enrolled seats.
3. Run `.\install\Uninstall.ps1`. It removes the tasks, `PoeWinWorker` and its encrypted password. It keeps `state`, the version folders and `rooms`, for you to inspect. It also keeps the seats' usage hold records in `%ProgramData%\PoeWin\seat-holds`. Do not delete them while you may enrol the same seat accounts again: they stop a paid or uncertain retry.
4. Sign each seat out of its vendor in the client, then remove the seat and host accounts: `Remove-LocalUser poe-claude, poe-codex, poe-rooms`. Delete their profiles in System Properties, Advanced, User Profiles.
5. Delete `C:\Program Files\PoeClients`, the two certificates (`certmgr.msc` for yours, and for `poe-rooms` by deleting its profile) and `$env:PUBLIC\poe-rooms-server.cer`.
6. Keep your evidence folders as long as you need them. Then discard the virtual machine or restore its snapshot.

## Known limitations

- Operator-created rooms (`AlphaRoom`) run synthetic agents only. Real seats in those rooms (A02) and the third seat are not ready. The real-client preview is the two-seat drill only.
- The candidate ZIP has no download: you build it again yourself (B1). The package is not code-signed. Trust rests on the ZIP SHA-256 from the release issue. `release.json`'s per-file list and `verify-package` only re-check a freshly extracted folder.
- The Rooms host is started by hand, and it stops at sign-out and at reboot. It is not a service.
- The certificates are self-signed and local, and they are valid for 90 days in this guide. Renewal means new pins in `pilot.json`. An Alpha host also cannot keep its rooms after a new operator certificate ([troubleshooting](alpha-troubleshooting.md#certificates-and-the-browser)).
- One machine, one operator, one room at a time. No write tools, no shell for agents and no paid fallback.
- Remaining quota is shown by each vendor, not by Poe. Poe reports usage only when the client reports it.
- The checking tool needs the .NET SDK, and the package verifier needs PowerShell 7.4. The tool's offline parts are tested in CI on Linux and on windows-2025. On windows-2025 the same tests also run the folder commands of C2 and the backup and restore commands of H1 and H2, on a temporary folder. Its Windows store and registry parts (edition, elevation, the operator certificate and the trusted server certificate) have not been run by the builder.

## Owner checklist

Tick each line and keep the evidence named.

| # | Owner action | Evidence |
| --- | --- | --- |
| 1 | Disposable Windows 11 Pro x64 VM with a snapshot | `os.windows PASS` in preflight |
| 2 | Vendor terms, risks and non-sensitive use decided (A2) | Date noted in the release issue |
| 3 | Trusted package verified (B1) | `AlphaReleaseVerify.ps1` succeeded with the release-issue ZIP SHA-256, revision and version, and `verify-package` prints `TRUSTED` |
| 4 | Installed, and the installed exe matches (B2) | `install.trusted PASS` |
| 5 | Legacy fixture still runs (B3) | Last ledger line |
| 6 | Host account, Rooms folder and certificates created (C1 to C3) | Server SHA-256 written down in the host session, `trust-certificate` printed `TRUSTED`, then `rooms.config`, `cert.operator` and `cert.server-trust` all `PASS` |
| 7 | Host starts, dashboard opens, host stops (C5) | Screenshot of the dashboard without personal data |
| 8 | Legacy synthetic rooms finish, and pause, resume and cancel work (D1, D2) | Host window synthesis, `collect-evidence` summary, labelled "legacy" |
| 8a | Alpha Rooms profile (D3) | No automatic room, then rooms you created, controls, history after restart, sign-out and reboot, and the profile rollback |
| 9 | Pinned clients installed and checked | `clients.claude PASS`, `clients.codex PASS` |
| 10 | Seat accounts created, enrolled and signed in once, then signed out | `LivePilotDrill.ps1` check run exits 0 |
| 11 | Consent run | `summary.txt` with verdict, usage pages before and after |
| 12 | Repeated after sign-out and after reboot | Two more `summary.txt`, `release-proof.json` |
| 13 | Upgrade and rollback exercised (H1, H2) | Preflight `--expect-exe` for each version, check run after each |
| 14 | Third seat (optional) | Reviewed pin and record PRs, credit balance before and after |
| 15 | Removal or VM discarded (H4) | Note in the release issue |
