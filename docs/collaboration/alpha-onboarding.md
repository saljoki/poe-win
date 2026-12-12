# Poe Alpha 0.1 on Windows: owner's onboarding guide

This guide takes you, the owner, from an empty Windows 11 Pro machine to a working Poe Rooms installation, then to the two-seat preview with the real Claude Code and Codex clients, and optionally to a third seat. It also covers stopping, upgrading, rolling back and removing Poe. Problems and fixes are in [alpha-troubleshooting.md](alpha-troubleshooting.md).

> **Status (12 Dec 2026, main `f555f73`).** The builder has run none of these steps on Windows. They were written from the merged scripts and checked offline on Linux only. Every step marked **OWNER GATE** is yours to run and record. Nothing in this guide is a production deployment. Release is not authorised by this guide: the owner decides, step by step.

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
| Install, upgrade, rollback, uninstall of `PoeWin.exe` | Yes (`install\Install.ps1`, `install\Uninstall.ps1`) | A versioned, downloadable package with a published `SHA256SUMS` and an installer hash check ([proposal on #178](https://github.com/saljoki/poe-win/issues/178)) |
| Rooms host with the synthetic exercise | Yes (`PoeWin.exe rooms`) | |
| Two real seats, check run and consent run | Yes, as the live pilot drill (#63/#64). **Never run against a real client** | |
| Operator-created native rooms from the dashboard, with history and control | No | A01 #174, A02 #175, A03 #176, A04 #177 |
| Third seat (Antigravity) | Tooling only (#164). Pin, enrolment digest and runtime review are all empty, so it stays off | Reviewed pin and record PRs, C27 runtime wiring |

## Part A. Before you start

### A1. The machine (Owner action)

1. A **disposable Windows 11 Pro x64** virtual machine on NTFS. Take a snapshot before you start, so that you can go back. Do not use your everyday workstation.
2. Keep it on a network you control. It needs internet access only to download the pinned clients and for the clients to reach their vendors.
3. Sign in as yourself with an administrator account. In this guide that account is called **the operator**.
4. Install the **x64 .NET 10 SDK** from Microsoft. Poe itself does not need it, but building the payload and running the checking tool do.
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
| `SKIP` | Not applicable yet. |

Run it again at the end of each part. On an empty machine, expect `OWNER` lines for the installation, the Rooms configuration and the clients. Exit code 0 means nothing failed, 1 means something failed and 2 means the check could not run.

## Part B. Get a trusted package, then install

### B1. Get the package and check it (Owner action)

A package is a folder that contains `PoeWin.exe`, the `install` scripts and a `SHA256SUMS` file. `SHA256SUMS` lists the SHA-256 of each file. **The package is trusted only if the SHA-256 of its `SHA256SUMS` matches the value on the trusted release page.** Copy that value from the release page or from the reviewed release issue, never from the package itself.

**When a release package exists** (planned under A06 #179): download the zip, unpack it into a new folder under your profile, for example `C:\Users\<you>\poe-alpha\0.1-preview.1`, then:

```powershell
$pkg = "$env:USERPROFILE\poe-alpha\0.1-preview.1"
$releaseHash = '<SHA256SUMS hash copied from the release page>'
dotnet run --project tests\Poe.Alpha.Onboarding.Tests -c Release -- verify-package $pkg $releaseHash
```

It prints `TRUSTED trusted` and exits 0 only when the following conditions are all true:

- `SHA256SUMS` matches the release page;
- every listed file is present and matches its hash;
- there is no extra file;
- there is no link;
- there is no framework-dependent `PoeWin.dll`.

Anything else prints `NOT TRUSTED` with a reason. In that case, delete the folder and download it again. Without the release-page hash, it prints `identity.unconfirmed` and the hash to compare, and you must not install.

**Without the .NET SDK**, compare the same value in PowerShell:

```powershell
(Get-FileHash -Algorithm SHA256 -LiteralPath "$pkg\SHA256SUMS").Hash -eq $releaseHash
Get-Content -LiteralPath "$pkg\SHA256SUMS" | ForEach-Object {
    $hash, $path = $_ -split '  ', 2
    (Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $pkg $path)).Hash -eq $hash
}
```

Every line must print `True`. This snippet does not detect extra files, so prefer `verify-package`.

**Signature (OWNER GATE).** Today `PoeWin.exe` is not code-signed. If a later release is signed, check it with `Get-AuthenticodeSignature "$pkg\PoeWin.exe"`. `Status` must be `Valid`, and the signer must be the one named on the release page.

**Until a release package exists (interim path).** Build the package yourself from the exact reviewed commit named in the release issue:

```powershell
cd $env:USERPROFILE\poe-win
git fetch origin
git checkout --detach <reviewed commit from the release issue>
git rev-parse HEAD      # must print exactly that commit
dotnet publish src\PoeWin -c Release -r win-x64 -o "$env:USERPROFILE\poe-alpha\build-<first 8 of commit>"
(Get-FileHash -Algorithm SHA256 "$env:USERPROFILE\poe-alpha\build-<first 8 of commit>\PoeWin.exe").Hash
```

Write down the commit and the `PoeWin.exe` hash: in this interim path, they are the identity of your package. Keep every earlier build folder, because each one is a rollback target. Use the checkout at that same commit for the install scripts and the drills.

### B2. Install (Automatic, OWNER GATE)

From the checkout at the package's commit (or from the package's `install` folder once packages exist):

```powershell
.\install\Install.ps1 -Payload "$env:USERPROFILE\poe-alpha\build-<commit>"
```

The installer does the following:

- creates `C:\Program Files\PoeWin` with private access rules;
- creates the dedicated `PoeWinWorker` account with a random password that nobody sees;
- registers the scheduled fixture, recovery, health and triage tasks;
- copies `PoeWin.exe` into a folder named after its hash, and records that folder in `state\version`.

Running it again with the same payload changes nothing.

Then confirm that the installed program is the one you checked:

```powershell
dotnet run --project tests\Poe.Alpha.Onboarding.Tests -c Release -- preflight --expect-exe <PoeWin.exe SHA-256 from SHA256SUMS or B1>
```

`install.trusted` must be `PASS`.

### B3. Check the existing scheduled jobs still work (Automatic, OWNER GATE)

```powershell
Start-ScheduledTask -TaskName PoeWin-Fixture
Start-Sleep 30
Get-Content 'C:\Program Files\PoeWin\state\ledger.jsonl' -Tail 3
```

The last line should show a completed fixture run. The overnight, WhatsApp and live lanes stay off unless you enable them separately, as described in [README](../../README.md) and [overnight.md](../overnight.md). This guide does not enable them.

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
icacls $rooms /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' "*${hostSid}:(OI)(CI)RX" "*${hostSid}:(AD)"
icacls $rooms /setowner '*S-1-5-32-544'
```

### C3. Certificates (Owner action, OWNER GATE)

You need two certificates. The **server certificate** lives in the host account's store. The **operator certificate** lives in your own store and is what your browser shows to the host. The configuration pins each certificate by its SHA-256. These are local, self-signed certificates that do not leave the machine.

**Server certificate.** Open a PowerShell window as the host account:

```powershell
$hostAccount = Get-Credential -UserName "$env:COMPUTERNAME\poe-rooms" -Message 'Rooms host'
Start-Process powershell.exe -Credential $hostAccount -LoadUserProfile -WorkingDirectory "$env:SystemRoot\System32"
```

In the **new window** (running as `poe-rooms`), run:

```powershell
$cert = New-SelfSignedCertificate -Type Custom -Subject 'CN=Poe Rooms local server' -KeyUsage DigitalSignature,KeyEncipherment `
    -TextExtension @('2.5.29.17={text}IPAddress=127.0.0.1','2.5.29.37={text}1.3.6.1.5.5.7.3.1') `
    -CertStoreLocation Cert:\CurrentUser\My -NotAfter (Get-Date).AddDays(90)
Export-Certificate -Cert $cert -FilePath "$env:PUBLIC\poe-rooms-server.cer" -Type CERT | Out-Null
exit
```

Only the public part leaves the store. The private key stays with `poe-rooms`.

**Trust the server certificate and pin it.** Back in your elevated window:

```powershell
$serverCer = "$env:PUBLIC\poe-rooms-server.cer"
$serverPin = (Get-FileHash -Algorithm SHA256 -LiteralPath $serverCer).Hash
Import-Certificate -FilePath $serverCer -CertStoreLocation Cert:\CurrentUser\Root | Out-Null
```

Windows asks you to confirm. Check that the subject is `Poe Rooms local server`, then accept. This trust applies only to your own account.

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

`rooms.config` and `cert.operator` must be `PASS`. The check reports the shape of the file and never prints the pins.

### C5. Start, open and stop the host (Owner action, OWNER GATE)

**Start** the installed program as the host account:

```powershell
$version = [IO.File]::ReadAllText('C:\Program Files\PoeWin\state\version')
$image = "C:\Program Files\PoeWin\$version\PoeWin.exe"
Start-Process -FilePath $image -ArgumentList 'rooms' -Credential $hostAccount -LoadUserProfile -WorkingDirectory "$env:SystemRoot\System32"
```

The program opens its own window. If it refuses to start, the window shows the reason. See [Troubleshooting](alpha-troubleshooting.md).

**Open** `https://127.0.0.1:8741/collaboration/` in Edge or Chrome on the same machine, in your own account. When the browser asks, choose the **Poe Rooms operator** certificate.

**Stop** the host by closing its window, or by running:

```powershell
Get-CimInstance Win32_Process -Filter "Name='PoeWin.exe'" | Where-Object CommandLine -match ' rooms$' | ForEach-Object { Stop-Process -Id $_.ProcessId }
```

A turn that is running at the stop is recorded as cancelled, and its room pauses (`hostStopped`). The host also stops when you sign out and when Windows restarts. Start it again with the same command.

## Part D. Synthetic smoke test (no accounts, no models)

### D1. The built-in two-seat synthetic room (Owner action, OWNER GATE)

With the configuration from C4, create a room in the dashboard with a made-up brief, start it and watch the two synthetic participants. They are not real models. The room should finish one round with a synthesis. Pause, resume and cancel a second room to check the controls.

### D2. The three-agent synthetic exercise (Owner action, OWNER GATE)

Stop the host. Change `pilot.json` to the following, keep its owner, then start the host again:

```json
{"Enabled":true,"Port":8741,"ServerCertificate":"<server pin>","OperatorCertificate":"<operator pin>","ConfigVersion":2,"Features":{"SyntheticRoom":true}}
```

The host window prints a synthesis with three role-labelled assessments. The Collaborate page shows the agent count and usage. This exercise keeps nothing after a restart. Remove `ConfigVersion` and `Features` again before Part E.

### D3. Record the evidence (Automatic)

```powershell
dotnet run --project tests\Poe.Alpha.Onboarding.Tests -c Release -- collect-evidence --package $pkg --sums $releaseHash --expect-exe <PoeWin.exe SHA-256>
```

The evidence goes to a new folder under `%LOCALAPPDATA%\PoeAlpha\evidence`, with two files:

- `evidence.json`: a fixed set of fields, namely the OS, the statuses, the hashes and the check codes;
- `summary.txt`.

Your user name, your machine name, e-mail addresses, profile paths, tokens and secret-looking text are removed. The tool refuses to write anything that still names you. Read `summary.txt` before you share it. In the interim path, leave out `--package` and `--sums`.

## Part E. Two-seat preview with real clients (0.1-preview)

This part uses your subscriptions. Follow [release.md: Live pilot](release.md#live-pilot-the-operators-path-revision-3-pr-3b-2) exactly. That section is the reviewed procedure, and the summary below only shows who does what. **No step of it has run against a real client.**

| Step in release.md | Who | What |
| --- | --- | --- |
| 1. Your gates | **Owner action** | The decisions in A2. |
| 2. The installation | Automatic | Part B, from the same commit as the drill. |
| 3. Install the pinned client builds | **Owner action** | Download the two official packages from the npm registry, check the `sha512` integrity, unpack them into `C:\Program Files\PoeClients`, then check the `.exe` SHA-256. Preflight reports `clients.claude` and `clients.codex` as `PASS` only for the pinned builds. Never run them from your own account. |
| 4. Create the two seat accounts | **Owner action** | `poe-claude` and `poe-codex`: ordinary users, not administrators, used for nothing else. |
| 5. Enrol the seats | Automatic, after you type the passwords | `Enable-RoomSeats.ps1` checks each password, records the pinned executables, creates the seat tasks and capture folders, and prints the `Seats` fragment. |
| 6. Sign each seat in, then sign it out | **Owner action** | Sign in to Windows as the seat, start the client by its full path and complete the vendor's own subscription sign-in. Then **sign out of Windows fully**. Do not copy login files between accounts. |
| 7. Add the Seats entry | **Owner action** | Paste the fragment, add your consent time in UTC ending in `Z`, and add `AcceptedRisks` to the Codex seat. Run preflight: `rooms.config` must be `PASS`. |
| 8. Restart the host | **Owner action** | Part C5. |
| 9. The check run | Automatic | `LivePilotDrill.ps1` changes nothing and calls no model. Fix every `FAIL` and run it again. |
| 10. The consent run | Automatic, with your consent | `LivePilotDrill.ps1 -Consent` runs one room: at most two Claude turns and one Codex turn. |
| 11. Read the evidence | **Owner action** | `summary.txt` under `%LOCALAPPDATA%\PoeRooms\evidence`. Share that file, not the raw captures. |
| 12. After sign-out and after a reboot | **Owner action** | Start the host again, then repeat steps 9 and 10. Keep each `summary.txt`. |

### E5. Subscription controls (Owner action)

- **Before and after** each consent run, open your Claude and ChatGPT/Codex usage pages and note the remaining allowance. Nothing should change except the turns of the run.
- Each seat signs in with **your subscription only**. If any client asks for an API key, a cloud project or a payment, stop. Preflight warns if any API-key, cloud-route or proxy variable (`ANTHROPIC_API_KEY`, `OPENAI_API_KEY`, `GOOGLE_*` and similar) is set on the machine. Remove such variables from machine-wide settings, because the seat accounts could inherit them.
- The pilot room limits are one round, two turns, 300 seconds per turn and 900 seconds per room. The alpha has no paid fallback.
- If you hit a usage limit, stop. Wait for the quota to reset and record the time. See [Troubleshooting: quotas](alpha-troubleshooting.md#quotas-and-usage-limits).

## Part F. Native rooms from the dashboard (Alpha target): not yet

Operator-created rooms are still coming. With them you will select enrolled agents and roles, steer the brief, see peer discussion, pause, resume or cancel, and reopen history. They depend on A01 to A04, which are not merged. When they merge, this section will gain the exact switch and steps. Until then, do not edit `pilot.json` to try to enable them: the host refuses unknown switches and mixed configurations.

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

- create a dedicated Windows account and confirm that it has no `GEMINI_*`, `GOOGLE_*` or `AGY_*` variables;
- install the stable CLI as that account;
- sign in with your personal Google account in the browser (not a Cloud project, API key or ADC);
- set **AI Credit Overages** to **Never** and leave **Use AI Credits** off;
- take screenshots of the plan and overage pages;
- run `pin-candidate` and `enrollment-check`, then open the review PRs.

The pilot is one disposable room with two rounds. Note your credit balance before and after. Stop at once if the balance falls by any amount, or on `UsageLimited`, `AuthRequired`, a self-update or any purchase prompt. If Antigravity cannot be enabled safely, the release is a clearly labelled **two-provider preview**, with your approval.

## Part H. Upgrade, rollback, sign-out and reboot, removal

### H1. Upgrade (Owner action, OWNER GATE)

1. Wait until no room is running. Stop the Rooms host (C5).
2. Back up `C:\Program Files\PoeWin\rooms\data` with the host stopped, for example by copying it to a private folder in your profile.
3. Verify the new package (B1), then run `Install.ps1 -Payload <new package>` from that package's commit. A new version folder appears. The old version folder stays as it is.
4. If you use seats, enrol again (release.md step 5), because the seat records name the installed program.
5. Run preflight with `--expect-exe` for the new hash, start the host and open the dashboard.

### H2. Rollback (Owner action, OWNER GATE)

1. Stop the Rooms host.
2. Run `Install.ps1 -Payload <previous trusted package>` from that package's commit. Only a package of the same installer generation (single-file `PoeWin.exe`) is accepted.
3. If the older version does not know `ConfigVersion` or `Features`, remove them from `pilot.json` first, because older versions refuse unknown members.
4. A database that has recorded `hostStopped` or `turnUnknown` cannot be opened by versions from before those reasons existed. In that case, restore the backup from H1. Rolling back the program does not undo a database change. See [release.md: Rollback](release.md#rollback).
5. Enrol the seats again, then run the check run.

### H3. Sign-out and reboot evidence (Owner action, OWNER GATE)

- For the scheduled jobs: run `tests\Windows11Release.ps1`. It has three phases (`Prepare`, `ArmReboot -RestartDisposableVM` and `Verify`), with the previous and current payloads, as the [README](../../README.md#prove-sign-out-and-reboot-on-windows-11-pro) describes. Export `state\release-proof.json`.
- For the seats: follow release.md step 12, then run `collect-evidence` again.

### H4. Remove everything (Owner action)

1. Stop the Rooms host.
2. Run `.\install\Enable-RoomSeats.ps1 -Remove`, if you enrolled seats.
3. Run `.\install\Uninstall.ps1`. It removes the tasks, `PoeWinWorker` and its encrypted password. It keeps `state`, the version folders and `rooms`, for you to inspect.
4. Sign each seat out of its vendor in the client, then remove the seat and host accounts: `Remove-LocalUser poe-claude, poe-codex, poe-rooms`. Delete their profiles in System Properties, Advanced, User Profiles.
5. Delete `C:\Program Files\PoeClients`, the two certificates (`certmgr.msc` for yours, and for `poe-rooms` by deleting its profile) and `$env:PUBLIC\poe-rooms-server.cer`.
6. Keep your evidence folders as long as you need them. Then discard the virtual machine or restore its snapshot.

## Known limitations

- Native operator-created rooms (A01 to A04) and the third seat are not merged. The preview is the two-seat drill only.
- No downloadable release package and no code signature exist yet. The interim trusted package is your own build from a reviewed commit.
- The Rooms host is started by hand, and it stops at sign-out and at reboot. It is not a service.
- The certificates are self-signed and local, and they are valid for 90 days in this guide. Renewal means new pins in `pilot.json`.
- One machine, one operator, one room at a time. No write tools, no shell for agents and no paid fallback.
- Remaining quota is shown by each vendor, not by Poe. Poe reports usage only when the client reports it.
- The preflight tool needs the .NET SDK. Its offline parts are tested on Linux in CI. Its Windows parts (edition, elevation, certificate store) have not been run by the builder.

## Owner checklist

Tick each line and keep the evidence named.

| # | Owner action | Evidence |
| --- | --- | --- |
| 1 | Disposable Windows 11 Pro x64 VM with a snapshot | `os.windows PASS` in preflight |
| 2 | Vendor terms, risks and non-sensitive use decided (A2) | Date noted in the release issue |
| 3 | Trusted package verified (B1) | `verify-package` prints `TRUSTED`, or the interim commit and hash are written down |
| 4 | Installed, and the installed exe matches (B2) | `install.trusted PASS` |
| 5 | Legacy fixture still runs (B3) | Last ledger line |
| 6 | Host account, Rooms folder and certificates created (C1 to C3) | `rooms.config PASS`, `cert.operator PASS` |
| 7 | Host starts, dashboard opens, host stops (C5) | Screenshot of the dashboard without personal data |
| 8 | Synthetic rooms finish, and pause, resume and cancel work (D1, D2) | Host window synthesis, `collect-evidence` summary |
| 9 | Pinned clients installed and checked | `clients.claude PASS`, `clients.codex PASS` |
| 10 | Seat accounts created, enrolled and signed in once, then signed out | `LivePilotDrill.ps1` check run exits 0 |
| 11 | Consent run | `summary.txt` with verdict, usage pages before and after |
| 12 | Repeated after sign-out and after reboot | Two more `summary.txt`, `release-proof.json` |
| 13 | Upgrade and rollback exercised (H1, H2) | Preflight `--expect-exe` for each version, check run after each |
| 14 | Third seat (optional) | Reviewed pin and record PRs, credit balance before and after |
| 15 | Removal or VM discarded (H4) | Note in the release issue |
