# Alpha 0.1 native providers (A02, #175)

**Status, 12 Dec 2026.** Every native route is still off. The offline runtime seam and the durable per-seat usage hold are built and tested with fixtures. No real account, credential, model call or billing check was used. The live gates below belong to the owner. A green fixture run is not live acceptance.

| Item | State |
| --- | --- |
| Claude Code seat | Seam done (`NativeSeats.Activated`) over the unchanged #63/#64 activated seat. Live use needs every owner step in section 3 and the two-seat drill (G2). |
| Codex seat | Same as Claude Code. The `codex.apply_patch_reads` risk must still be accepted in writing (decision 17). |
| Antigravity seat | **Blocked.** `NativeSeats.Antigravity` always refuses. There is no reviewed client pin (`AntigravityClientPin.Pinned` is null), no contained Antigravity seat launcher (the #63/#64 seat worker runs only `claude`/`codex`), and no C27 runtime review (`AntigravityApprovals.Current.RuntimeReview` is null). It stays off until all three exist and the owner runs the separate pilot (G3). |
| Usage hold storage | `SeatUsageHoldFile` is fixture-grade. It survives a host restart and a Rooms restore. It does **not** survive a whole-machine rollback. Native readiness is not marked until step 3.9 is done. |

## 1. Runtime seam (A01 calls this)

`src/Poe.Runtime.Windows.Collaboration/NativeSeat.cs`, `SeatUsageHoldFile.cs`; `src/Poe.Providers/SeatUsageHold.cs`. Agreed with Codex on #174.

- `INativeSeat : IProviderAdapter`, plus `AgentId`, `Provider` and `StatusAsync` (which never launches). The host runs one instance per seat. It converts `PeerWork` to a `TurnRequest` the same way `SyntheticTurns` does, and keeps that wrapper's rules: withdraw before start, and Unknown after the grace period.
- A turn for another agent is denied before anything is recorded or launched (`turn.wrong-agent`). The #63/#64 seat then checks provider, model, profile, Roundtable mode and text-only capability again.
- Before the launch starts, it is admitted durably in the seat's hold. A held seat, an unended launch from another host instance, or an unreadable store means nothing launches (`seat.usage_hold`, `seat.unended_launch`, `seat.usage_hold_unreadable`). Cancellation and the deadline are checked again after admission.
- There is at most one launcher call per turn: no retry and no paid fallback. `UsageLimited` records the durable hold. Every usage-limit stop moves the hold's time to the latest stop. An ordinary end, or a clock that runs backwards, never moves it.
- After `AuthRequired` the seat is not contacted again by this host instance (status `AuthRequired`, `seat.auth_required`). The owner signs the seat account in, then restarts the host.
- The host shows availability and decides selection from `StatusAsync`, never `HealthAsync`, and offers only `Ready` seats. It keys any account hold or quarantine of its own by `INativeSeat.HoldKey.Id` (provider and Windows account SID, for example `codex-S-1-5-21-…`), never by provider or agent GUID.
- `Unknown` (for example `runtime.cleanup_unverified`), a thrown seat fault, malformed seat output and a failed end write all leave the launch unended. The seat is then held for this host instance and for any restarted one, until the owner clears it. Unknown is never replayed.
- The seat environment is built only from fixed names (`SeatEnvironment.Build`). No host variable, API key or token is inherited.

## 2. Usage hold

A hold is keyed by `SeatHoldKey(Provider, AccountSid)`, the Windows account the subscription is signed into, not by agent or provider GUID. Re-enrolling a seat therefore never clears its hold, and a seat cannot be composed over another account's hold.

- **Location:** `%ProgramData%\PoeWin\seat-holds\<provider>-<SID>.hold.json`. It must be outside the Rooms data directory and outside every checkpoint, restore or rollback set. ACL: SYSTEM and Administrators full control, the Rooms host SID modify, seat SIDs no access. `install\Enable-RoomSeats.ps1` creates it with exactly these rules.
- **Clearing is on the operator route.** The Alpha host's operator-certificate route calls `ClearWithoutUnendedLaunches` when the owner releases a verified usage hold (see [hold release](alpha-room-recovery.md#release-a-usage-or-sign-in-hold), #176). That method follows the rules of `Clear` but takes no launch review, and refuses any pending launch under the lock of its write, so the route never clears an unended launch. Alpha keeps its native seats closed until they are qualified, so until then a held seat stays held.
- **Creation:** `Enable-RoomSeats.ps1` creates the folder, then runs `PoeWin.exe rooms-seat-hold <family> <seat SID> <host SID>` for each seat. The command needs an elevated console. It calls `Initialize`, so `SeatUsageHoldFile` stays the only definition of the record. `Initialize` never overwrites a record.
- **Enrolled once:** the command first writes a marker, `%ProgramFiles%\PoeWin\state\seat-hold-<provider>-<SID>`, which only SYSTEM and Administrators can reach. A later enrollment keeps an existing record, whatever it says. If the marker, a lock file or a temporary file exists but the record does not, enrollment warns and creates nothing, and the seat stays held ([a missing record](#a-missing-record)).
- **Kept:** enrolling again, `-Remove`, an upgrade and `Uninstall.ps1` never change or delete a record or its marker. Enrollment does not repair the rules of an existing folder. If they differ, it stops before it changes anything.
- **Fails closed:** a missing, inaccessible, oversized, malformed or substituted (other account or provider) record is read as held.
- **Clearing (owner only):** `Clear(directory, key, SeatHoldClearance)`, from the host's operator-certificate route only, never from browser-supplied values. The clearance is the owner's attestation, not authorization. It is refused for another key, if the unended launches were not reviewed, if either time is not UTC, if the clearance is in the future, if the reset is after the clearance, or if the attested reset is not later than both the hold and every unended launch (a stale clearance).

### Move the records to another host account

The folder gives access to one Rooms host account. Enrollment for another host account stops and changes nothing. To move the records, use an elevated PowerShell:

1. Stop the Rooms host.
2. Put the folder aside: `Rename-Item "$env:ProgramData\PoeWin\seat-holds" seat-holds.old`.
3. Run `Enable-RoomSeats.ps1` with the new `-RoomsHost`. It creates a new folder and warns that each record is missing. The seats stay held.
4. Copy the records back: `Copy-Item "$env:ProgramData\PoeWin\seat-holds.old\*.hold.json" "$env:ProgramData\PoeWin\seat-holds"`. A copy takes the rules of the new folder.
5. Run `Enable-RoomSeats.ps1` again. It must print `existing record kept` for each seat. Then delete `seat-holds.old`.

### A missing record

Enrollment warns when a seat was enrolled before and its record is gone. The lost record may have held the seat, so nothing creates a clear one in its place.

1. Stop the Rooms host.
2. Look for the record. If it was moved, move it back and enroll again. Do not restore an older backup: it may lack a later hold.
3. If it is lost, treat the seat's last turn as Unknown. Check on the vendor's page that the plan has reset, and in the rooms that no turn of this seat is unsettled.
4. Only then, the owner deletes the marker in `%ProgramFiles%\PoeWin\state` and any `.lock` or `.tmp` file of that seat in `seat-holds`, enrolls again and records the decision on #175. The new record is clear.

## 3. Owner action list (only the owner can do these)

Do them in order on the disposable Windows 11 Pro machine first, then on the alpha machine. Record sanitised evidence only: no tokens, cookies, auth files or account email addresses in screenshots.

1. **Decide permission per provider** (section 4) and record the decision, its date and the source revision on #175. Your attestation is not the vendor's permission. Both must be written down separately.
2. **Seat accounts.** Create one ordinary, non-administrator local account per seat (`Enable-RoomSeats.ps1`, #63/#64). Each must be distinct from the host, overnight and chat accounts.
3. **Pinned builds.** Install the official Claude Code and Codex CLI builds under each seat account. Record the version and the SHA-256 of `claude.exe` / `codex.exe` (or the Node entry script and `node.exe`). Enroll those exact digests. Turn off auto-update for the seat (Claude: `CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC` is already fixed). Any change of version means re-enrolling.
4. **Sign in per seat.** Sign in interactively as each seat account through the vendor's own flow: Claude account login for Claude Code, ChatGPT login for Codex. Never use an API key, `ANTHROPIC_API_KEY`, `OPENAI_API_KEY` or a cloud provider. Poe never reads, copies or forwards these credentials.
5. **No paid overflow.** Claude: keep extra usage or paid overage **off** on the plan. Codex: do not buy ChatGPT/Codex credits for this account, or keep any credit balance at zero, and check `/status`. OpenAI says a turn already in progress may continue past the limit "subject to fair-use limits" ([Codex with your ChatGPT plan](https://help.openai.com/en/articles/11369540)).
6. **Antigravity (only after section 4 and the A02 blockers are cleared).** Use a personal Google AI Pro or Ultra plan with Google-account login, never "Use a Google Cloud project". In the app set **Models > AI Credit Overages = Never**. In the seat's CLI settings keep `useG1Credits` off (the default, and also forced off on the command line). Do not configure an API-key `modelProvider` or `customModelsConfig`. Then fill in the enrollment record (`AntigravityEnrollmentRecord`; docs/collaboration/google.md), get it reviewed so its SHA-256 is bound in `AntigravityApprovals.Current`, and pin the reviewed client build.
7. **Auth and limit evidence.** For each seat, keep a screenshot of the plan page and its usage or limit page (`/status`, `/usage`). Then run one fixture turn to confirm that `StatusAsync` shows `Ready`, and that a signed-out seat shows `AuthRequired`.
8. **Hold records.** No manual step: `Enable-RoomSeats.ps1` (step 2) creates the folder and one record per seat. Confirm that it printed `record created` or `existing record kept` for each seat, and no warning about a missing record.
9. **Rollback exclusion.** Attest on #175 that no whole-machine rollback (Hyper-V/VM checkpoints, System Restore, disk images restored over the host) covers the alpha machine, or record why one does. Until then the hold is fixture-grade and native readiness stays unmarked.
10. **Two-seat drill (G2).** Run the existing #63/#64 signed-in pilot with a non-sensitive brief. Record room ID, seat statuses, the usage before and after on each plan page, that nothing was spent, and any Unknown or AuthRequired result.
11. **Sign-out and reboot.** Sign out of Windows and reboot. Confirm that the seat tasks run only on demand, holds are still present, a held seat still refuses, and no seat process survived.
12. **Clearing a hold.** After a limit stop, wait for the plan's reset and check it on the vendor's page. The reset must be after the latest stop. Then release the hold on the operator route with the reset time you observed ([procedure](alpha-room-recovery.md#release-a-usage-or-sign-in-hold)). The route clears the seat hold and the Rooms account hold together. It refuses a seat with an unended launch: that is an Unknown outcome and goes through the incident process. The route is active once native seats are composed in Alpha (#174).
13. **Re-authentication.** If a seat shows `AuthRequired`, sign that seat account in interactively, then restart the host. Then release the sign-in hold on the operator route with `signInConfirmed`. The host releases it only if the seat reports Ready.

## 4. First-party terms checked on 12 Dec 2026

This is the evidence for the owner's decision. It is not a legal opinion. Owner attestation (personal use, own account, own machine, unmodified client) is not the vendor's permission. Where a vendor has not explicitly permitted this orchestration, the gap is recorded rather than filled.

| Provider | What the vendor says | Vendor permission for Poe Rooms | Owner action |
| --- | --- | --- | --- |
| Claude Code (Pro/Max) | Claude Code use under Free/Pro/Max is governed by the Consumer Terms. OAuth "is intended exclusively for purchasers of Claude … subscription plans and is designed to support ordinary use of Claude Code and other native Anthropic applications". Developers building products must use API keys, and "may not … route requests through Free, Pro, Max, or Ultra plan credentials on behalf of their users". The restriction does not "prevent an end user from signing in to the unmodified Claude Code binary with their own Claude subscription". Advertised limits "assume ordinary, individual usage". ([Legal and compliance](https://code.claude.com/docs/en/legal-and-compliance)) The Consumer Terms (effective 8 Oct 2025) prohibit access "through automated or non-human means" except via an API key or where Anthropic explicitly permits it ([Consumer Terms §3(7)](https://anthropic.com/legal/terms)). | **Not established.** Signing in to the unmodified binary with your own subscription is described as permitted. Unattended, scripted turns from a coordinator are not explicitly permitted for consumer plans, and they meet the automated-means clause. | Decide on #175. Options: accept the risk for a personal, attended, low-volume drill; ask Anthropic (contact sales link on the legal page); or use an API key with a budget, which needs a separate paid enrollment and is out of Alpha scope. |
| Codex CLI (ChatGPT plan) | Sign in "with your ChatGPT account when prompted". Limits vary by plan, checked with `/status`. At the limit, "Codex can continue working on that turn, subject to fair-use limits". Eligible Plus/Pro users "can buy credits" ([Using Codex with your ChatGPT plan](https://help.openai.com/en/articles/11369540)). The page states no restriction on automated use of the CLI. OpenAI's auth guide recommends API keys for programmatic CLI workflows (providers.md, 3 Dec 2026). | **Not established.** No explicit consumer-plan permission or prohibition was found for this orchestration. | Decide on #175. Keep credits at zero (step 5). |
| Antigravity CLI (Google AI Pro/Ultra) | The owner decided "permitted for personal use" on 7 Dec 2026 (#115), against Terms §6 (headless use, and calling the CLI from another harness, are permitted; use as a raw model proxy is forbidden; docs/collaboration/google.md). Secondary sources since then: The New Stack (1 Dec 2026) reports that the revised terms "explicitly allow third-party tools to invoke Antigravity through ACP or its headless CLI using Google's unmodified runtime", and still bar credential use outside it, proxying and pooling ([article](https://thenewstack.io/google-antigravity-orchestration-terms/)). On the Google AI developer forum (9 Dec 2026), an answer by a poster whose role is not shown says scheduled headless `agy -p` jobs "for your own account within your plan quota are permitted under the current FAQ" ([thread](https://discuss.ai.google.dev/t/google-ai-pro-is-a-personal-coordinator-running-official-agy-p-jobs-unattended-permitted/210197)). | **Owner decision recorded.** Forum answers and press are not terms, and the terms page was not re-fetched today (that fetch needed approval). | Re-read antigravity.google/terms and the plans page before the G3 pilot, and record the revision. |

## 5. Remaining gates

- Owner permission decisions for Claude Code and Codex (section 4). The routes stay off until both are recorded.
- Qualification of the native seats that Alpha composes behind its feature switch (#174).
- Rollback exclusion attestation or an off-machine witness (step 9).
- G2 two-seat drill with sanitised evidence, then sign-out and reboot.
- Antigravity: a reviewed client pin, a contained Antigravity seat launcher (#63/#64 seat worker extension, not built), the C27 runtime review, the reviewed enrollment record, then a separate pilot. If any of these cannot be met, Alpha ships as a clearly labelled two-provider preview only with the owner's approval.
