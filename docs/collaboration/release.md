# Windows Rooms pilot

The first host uses the frozen v1 contract and Amendment 1. It connects the Rooms HTTP API and browser to the serial engine, SQLite store and two distinct synthetic provider registrations. The pilot admits non-sensitive Roundtable rooms, gives both seats independent first turns, permits peer debate and records a final synthesis. An operator controls start, pause and cancellation. There are no provider accounts, tools, workspace writes, paid fallbacks or outbound messaging in this configuration.

The live pilot, with the real Claude Code and Codex clients in their own seat accounts, has its own path below: [Live pilot: the operator's path](#live-pilot-the-operators-path-revision-3-pr-3b-2). None of it has been run against a real client.

## Enable on a disposable machine

1. Publish with `dotnet publish src/PoeWin -c Release -r win-x64 -o out`. Keep the previous versioned package. The existing installer copies only `PoeWin.exe`. The Rooms process checks the version of Windows' SQLite at startup. SQLite 3.37.0 or later is required for STRICT tables. The Windows package drill records the actual version.
2. Create `rooms` under the installed `%ProgramFiles%\PoeWin` on local NTFS. Protect its DACL and allow only the host account, SYSTEM and Administrators. For automatic first-run creation of `rooms\data`, grant the host account permission to create subdirectories in `rooms`. The host creates `data` with a protected DACL granting full control only to the host account, so everything this document asks you to do with a file in `data` needs a window of that account. An administrator's window is refused. If you pre-create `data`, protect its DACL, allow only trusted accounts, and grant the host account write access. Startup validates ownership, ACLs and reparse points. It refuses an unsafe existing directory.
3. Enroll a server-auth certificate with a 127.0.0.1 IP SAN, valid dates, and a private key accessible in the host account’s CurrentUser Personal store. Configure the browser to trust its issuer. Enroll a separate client-auth certificate in the operator’s browser. Pin each leaf certificate by its full SHA-256 hash.
4. Write `rooms\pilot.json` using the following case-sensitive shape. Replace the placeholders with the actual 64 hex digits. No configuration file, or `Enabled: false`, disables the pilot. The dashboard and existing scheduled tasks do not start Rooms automatically.

```json
{"Enabled":true,"Port":8741,"ServerCertificate":"<server SHA-256>","OperatorCertificate":"<client SHA-256>"}
```

5. Start the installed `PoeWin.exe rooms` as the configured host account. Open `https://127.0.0.1:8741/collaboration/` on that machine and select the enrolled client certificate. The exact loopback origin, request header and certificate are checked on mutations. Restart recovers an abandoned claim as unknown and paused. Inspect the transcript before restarting a paused room.

### Versioned host configuration

Existing `pilot.json` files use configuration version 1 by default. With `"ConfigVersion": 2`, the protected file also accepts an optional `Features` object. Its switches are `AgentRegistry`, `ProjectMemory`, `Tools`, `AdditionalProviders`, `LiveSessions`, `Engineering`, `Channels`, `Artifacts`, `SavedSessions`, `Connectors` and `PersonalMemory`, plus the in-process `SyntheticRoom` exercise. Each takes a JSON boolean and defaults to false. An omitted section and explicit JSON null both mean no feature section in either version, matching the existing serializer. An empty object is a feature section and requires version 2. Omitting all switches preserves the current two-seat pilot. For example, add `"ConfigVersion": 2, "Features": {"ProjectMemory": false}` to an existing configuration.

After a valid startup, the host creates a missing data directory with a private ACL under the protected Rooms root. Existing directories must already pass the store permission checks. The synthetic exercise accepts the optional `Artifacts`, `Tools`, `LiveSessions`, `SavedSessions`, `Connectors`, `Engineering` and `PersonalMemory` flags. Run it without live seats or project memory maintenance. `Channels` mounts the enrolled chat channels on the two-seat synthetic pilot and is used on its own, without live seats; see [Chat channels on the host](#chat-channels-on-the-host). Project memory maintenance runs on a separately enrolled Windows Azure VM. The host refuses unsupported enabled features and mixed configurations before opening the Rooms database or listener. Startup also refuses unknown versions, unknown members and duplicate keys. Configuration versioning is local to this file. The existing v1 HTTP API, event wire format and SQLite schema retain their versions. Before rolling back to an older executable, remove `ConfigVersion` and `Features` from the protected file. Older readers reject unknown members. An approved message in `channels.json` needs a step of its own; see [Rollback](#rollback).

### Opt in to the three-agent synthetic room

On the protected loopback configuration described above, set `"ConfigVersion": 2, "Features": {"SyntheticRoom": true}` and omit live seats. Start the normal Rooms host. At startup it enrolls three separate built-in agents, prepares their roster, and runs one bounded Roundtable. The peer coordinator dispatches three independent assessments. After the Observer’s assessment succeeds, it queues one review request to the Planner for synthesis. The roundtable strategy checks all four slots against settled coordinator events. Synthesis receives the three public assessments from the Planner’s visible notes. A refused, interrupted or unsuccessful slot stops startup before the workspace is published.

The host pins the registry revision, each enrolled provider identity and its grant revision at admission. Each claim rechecks the complete roster, live policy and room version, then reserves the room and provider budgets using that attempt’s claim token. The corresponding C15 settlement closes the reservation, including when the result is unknown or a confirmed stop requeues the work. Missing token measurements consume the reserved ceiling. The host bounds each adapter call by the earlier of its turn or room deadline. A stop that the adapter cannot confirm within one second remains unknown. The built-in adapters perform no external I/O.

The host console prints the synthesis with each of the three role-labelled assessments. With the enrolled operator certificate, GET `/api/v1/collaboration/workspace` on the same loopback origin for the room ID, completed round and four completed turns. The Collaborate page shows the registered-agent count and usage. The existing Rooms list and mutation API continue to handle the two-seat v1 pilot. The exercise keeps its room, grants, usage receipts and overview in process memory. Restart runs a new synthetic exercise. Removing the switch restores the original host on the next start.

Every answer from policy is kept in the private `data/policy-decisions.sqlite`, also when the exercise fails. A row holds the time, the question's kind, the outcome, a reason code, the policy version and grant revision, and the operator, room, turn and agent IDs. It holds no message, tool argument or destination. The file keeps the newest 100,000 decisions, about 25 MB. The two-seat pilot has no such file.

If policy or the host refuses a turn, startup reports “The synthetic room did not complete. A turn was refused:” and the reason code. A refusal by policy is also in the file. A `host.*` code comes from the host's own checks: the file has no row for it, and may say that policy permitted the turn. `policy.decision_unrecorded` means that the decision could not be written, so there is no row either.

If a tool or connector read is refused, startup reports only the first sentence. The file gives the reason only when policy refused the read and the row could be written. When its row cannot be written, the gateway itself refuses or the deadline passes, the file does not say why. A saved session whose decision cannot be written is not used. The turn runs fresh and unsaved, and nothing reports it.

The host does not start if the file was altered, belongs to something else or is damaged, and the message names the file. Move it, with any `-wal` and `-shm` file beside it, somewhere safe. The next start creates a new one.

To keep the synthetic synthesis as a local C30 report, set both `SyntheticRoom` and `Artifacts` to true. The Engineering surface then shows the verified report text, digest and room. Each overview reads the stored bytes under the current operator and room grant. When the report is retired, unavailable or fails verification, the host returns an overview that clears its card and count. The private `data/synthetic-reports.sqlite` stores the reports for up to a day of readable lifetime; starting another report-enabled exercise sweeps expired content. Earlier rooms have no read grant in a new host process. Removing the switch leaves the database in place. To remove stored reports immediately, stop the Rooms host and delete `data/synthetic-reports.sqlite`, any matching `-journal`, `-wal` and `-shm` files, `data/synthetic-report.partial` and every `data/synthetic-report-*.txt`. If report publication is refused at startup, the host exits before opening the listener.

The same surface offers to save one copy of that report on this machine. If you also enabled `Engineering`, the plan and the export have separate decisions. Approving one leaves the other unchanged. The decision shows the report's digest and the file name. **Approve** approves that exact digest for that one file, and the host writes it at once to `data/synthetic-report-<id>.txt`, as private as the data folder. **Reject** ends the offer. Either answer is final until the host is restarted, which runs a new exercise with a new report. No other content, folder or network address can be chosen, and a decision from an earlier host or report is refused.

The host checks the approval, the stored bytes, the folder and the file name first, and records policy's answer in `data/policy-decisions.sqlite`. If the answer cannot be recorded, for example because the disk is full or another program has locked that file, the host does not export. The same holds if the report no longer matches its digest, the folder is shared or linked, or anything already has that file name. You can approve again once that is put right. Otherwise the approval is used up, and only then is the file written. If the export fails after that, or the file name is taken in the meantime, the decision reads `cancelled` and cannot be tried again until the host is restarted. The page says so, and the host console shows one warning (event 5140) with the type of error. A row in `policy-decisions.sqlite` says only what policy answered: an export that policy permitted can still have failed. **Reject** asks policy nothing and leaves no row. An export cut short by a stopped host leaves at most `data/synthetic-report.partial`, which is not a finished export; the next report-enabled start removes it. Exported copies are not covered by the one-day limit. Delete them yourself when you no longer need them.

### Exercise synthetic tools and interactive sessions

Set either or both optional flags in the protected configuration alongside `"SyntheticRoom": true` and omit seats. `Tools` gives the Planner's admitted synthesis turn a C28 grant for `room_message`. The host sends the MCP initialize, initialized and read requests to its own tool listener, which is open on a loopback port only for that turn. Its sole readable message is the built-in brief. The Planner receives the returned text with the three assessments after the host revokes the grant and closes the turn token. The broker records the completed read and audit in private `data/synthetic-tool-receipts.sqlite`. Disabling `Tools` leaves existing receipts on disk. They contain fixture content and are retained until the operator removes the file while the host is stopped, together with any associated SQLite sidecars.

If startup reports only “The synthetic room did not complete.” with `Tools` enabled, check `data/synthetic-tool-receipts.sqlite` and its SQLite sidecars for damage, links or permissions that allow other accounts to access them. The same message appears if the tool listener cannot open a port on `127.0.0.1`, which leaves that file intact. Keep the host stopped and preserve the audit files while investigating.

`LiveSessions` exposes a synthetic lifecycle under `/api/v1/collaboration/workspace/live` on the existing loopback Rooms listener. Use the pinned operator certificate. For each POST, send the listener origin in `Origin` and `X-Poe-Operator: 1` with an empty body.

1. GET the Live path and read `data.proposal.bindingDigest` for the synthetic Planner.
2. POST `/confirm/{bindingDigest}` under the Live path to confirm that binding. Read `data.approvalId` from the response.
3. POST `/launch/{approvalId}` within two minutes. Read `data.sessionId` and `data.revision` from the response.
4. POST `/{sessionId}/probe` for fixture status, `/{sessionId}/reconnect/{revision}` to exercise reconnect, or `/{sessionId}/stop/{revision}` to stop. Use the revision returned by the previous successful operation. GET the Live path to see the inventory and current revisions.

The host allows one interactive fixture session per startup. A launch that is refused before a session exists does not use it up: confirm again. Its ten-minute lease bounds reconnect, and a subsequent probe reaps an expired fixture. Session state lives in memory. The adapter simulates the lifecycle without starting a process, and opens no listener. Mounting the tools on a real seat, official interactive transports and saved native turn resume remain gated by the reviewed provider interfaces, runtime containment and the owner's separate approvals in #74, #118, #120 and #121.

### Exercise saved sessions

Set `SavedSessions` alongside `"SyntheticRoom": true` and omit seats. The Planner speaks twice in the exercise, and its synthesis then continues the conversation of its assessment. The host opens the session for that seat, asks policy before each of its two turns, and closes the session when the room ends, whether or not the room completed. The console synthesis ends with "The Planner continued its saved conversation." The other two seats stay fresh.

The private `data/saved-sessions.sqlite` records each session's state and turn count. When a session ends, its conversation ID is erased from the file and its write-ahead log. If another program is using the file at that moment, the ID cannot be erased yet. The host then reports that and does not start. If the room had already failed, the host reports both. Close the other program and start again with `SavedSessions` still set: a start without it leaves the ID in the file. After a restart no earlier session can be resumed. Removing the switch leaves the file in place; to remove it, stop the host and delete it with its SQLite sidecars. No real client takes part. [Scoped agent sessions](sessions.md) lists what a real one still needs.

### Exercise a synthetic connector

Set `Connectors` alongside `"SyntheticRoom": true` and omit seats. Just before the Planner's synthesis, the host reads one page of built-in repository metadata through the [connector gateway](connectors.md), under an owner confirmation, entitlement and grant that last for that turn only, and the policy engine's tool and egress checks. The Planner alone receives the page, in the gateway's untrusted envelope. The console synthesis then says "The Planner read one untrusted connector page." and repeats none of its text. The Connect surface names the connector as synthetic and keeps remote access off.

The transport is built in: it opens no connection and the vault holds no credential. The exercise writes no file besides the policy decisions. If the read is refused, the synthetic room does not complete and the host does not start. A live connector still needs the owner's approval, a real vault and transport, and its own review; no setting in this build allows one.

### Decide on a simulated engineering plan

Set `Engineering` alongside `"SyntheticRoom": true` and omit seats. When the room completes, the host turns its synthesis into one plan of the [engineering workflow](engineering.md) and prints the plan and its digest on the console. The Engineering surface lists the same digest with **Approve** and **Reject**. The decision covers that exact plan, can be made once, and needs the operator certificate like every other change. An approved plan goes to a simulated overnight queue, and the surface then shows it as approved.

Nothing runs. The target `synthetic/exercise` is not a repository, the queue, worktree and pull-request authorities are in memory, and draft pull requests are switched off. The plan and its decision end with the host, so a restart brings a new plan to decide. [engineering.md](engineering.md#3-integration-requirements-c27--c24) lists what a real handoff needs.

### Keep personal notes on the synthetic host

Set `PersonalMemory` alongside `"SyntheticRoom": true` and omit seats. The Memory page then lets the operator consent, write, search, edit, export and delete their own notes, and settle notes that conflict. The page and its API use the existing loopback origin, operator certificate and `X-Poe-Operator` header. Nothing is stored before consent. The project scope is refused, because this host has no project memory.

No agent receives a note. The page stores which providers may see notes, but nothing on this host reads those settings yet. [Personal memory](personal-memory.md#5-on-the-rooms-host) lists what that still needs.

The host creates a private `personal-memory` folder beside `data`, not inside it, so the backup described under Rollback does not copy it. Do not back the folder up in any other way: an old copy would bring back deleted notes, consent and provider settings. At startup and then every hour the host wipes expired notes from the database file. Text that you delete, edit or replace is wiped at once. While another program is reading the file, a change can be refused after about five seconds: the page shows an error and the note stays, so close that program and try again. If a note is gone but its text is not erased yet, the Memory page says so. An expired note always waits for the next hourly wipe, so the page can say this for up to an hour after 00:00 UTC without a fault. If it stays longer, an hourly attempt failed and the host has logged event 5130 without any note text. It tries again until it succeeds and keeps the rooms running. When you settle a conflict, the notes that lose stay stored and listed, marked `[SUPERSEDED]`, until you delete them or their retention day comes.

The notes belong to the operator certificate in use. After changing that certificate the earlier notes no longer appear, but they are still wiped when they expire. Export them first if you need them. The host refuses to start with this flag if its SQLite is older than 3.42.0, which cannot wipe deleted words from its search index.

Removing the switch leaves the folder in place, and nothing is wiped while it is off. To delete every note at once, stop the host and delete the `personal-memory` folder.

### Chat channels on the host

`"ConfigVersion": 2, "Features": {"Channels": true}` lets the Rooms host mount the Telegram and WhatsApp routes described in [channels.md](channels.md). **This build approves no live account** (`RoomsChannels.LiveApproved` is false), so an enrolled route reports `refused (live-not-approved)` and the host opens no credential, polling position or channel store. The rooms themselves run as usual. Approving a live account is an owner decision (#119) and needs a reviewed code change.

An administrator manages the channels from an elevated console on the Rooms machine:

| Command | What it does |
|---|---|
| `PoeWin.exe rooms-channel store telegram` | Asks for the credential of a separate Rooms account and protects it. The alert bot and the chat agent's key are refused. Refused until a live account is approved |
| `PoeWin.exe rooms-channel bind telegram` | Shows a one-time code and binds the phone that sends it. Run it with the host stopped. Refused until a live account is approved |
| `PoeWin.exe rooms-channel allow telegram <short-name> <room-id> <days> [--status]` | Lets that phone select one room and reply to it for 1 to 30 days. `--status` also lets it receive the room's state. Restart the host after adding a short name or moving one to another room; until then that name is refused |
| `PoeWin.exe rooms-channel deny telegram <short-name>` | Removes one room at once |
| `PoeWin.exe rooms-channel approve telegram <short-name> <message-number>` | Shows one message and, after you type `yes`, lets that phone ask for it once within ten minutes. See [Approve one message for a phone](#approve-one-message-for-a-phone) |
| `PoeWin.exe rooms-channel pause telegram`, or `resume` | Refuses every command until resumed. A pause also ends the phone's room selection, so select the room again after resuming |
| `PoeWin.exe rooms-channel revoke telegram` | Stop the host first. Removes the enrollment, then the credential and the polling position. Always available. `cursor-failed` means the position is still there: the host still runs, or a link or folder stands in place of the file or its folder. Nothing outside `channels` is touched. Clear the cause and run it again |
| `PoeWin.exe rooms-channel status` | Shows the enrollment, allowed short names and the host's last report. No account, phone or room ID |

Use `whatsapp` in place of `telegram` for the other channel.

Channels need a stricter `rooms` folder than the rest of the pilot. Administrators must own it, and it must admit exactly one ordinary user account, the Rooms host, besides SYSTEM and Administrators. That account may read the folder and create subdirectories in it, but must not have Full control, or permission to delete what the folder contains, change its access or take ownership.

- **Commands and host:** both refuse a folder, `channels.json` or credential that Administrators do not own, that admits any other account, or that the host account could change or replace.
- **Commands only:** the folder must also name the host clearly, because the commands go on to give that account access. They refuse a folder with any deny rule, with no ordinary account or a group in its place, or whose account cannot open the folder itself. Remove deny rules. The host does not look for them: one can only take access away from it. The commands also refuse a `channels.lock` that the host account could open, because the host could then hold them up.

The files are all under that folder:

| Path | Holds | Access |
|---|---|---|
| `channels.json` | Bound account and creator IDs, allowed rooms, expiry, and a digest of an approved message. No credential and no message text | SYSTEM and Administrators full, Rooms host read |
| `channels.lock` | Nothing. A command holds it open while it changes `channels.json` or a credential. It stays when the command ends | SYSTEM and Administrators full, Rooms host none |
| `channel-secrets` | One machine-DPAPI file per credential | SYSTEM and Administrators full, Rooms host read |
| `channels` | Polling position, receipts, claims and `health.json` | SYSTEM and Administrators full, Rooms host modify |

The commands change these files one at a time, so what one console has done is not undone by another that started earlier. A command waits up to ten seconds for another one, then prints `busy` and changes nothing. No command keeps the others waiting while it asks you something or waits for the phone or the provider. If you revoke a channel or change its credential while `bind` waits, `bind` ends with `credential-changed` and binds nothing, unless the same credential is stored again by then. After that, or if `bind` ends with `busy`, revoke before you start again: `bind` may have left a polling position.

The host reads `channels.json` again for every decision, so pausing, denying or revoking applies to the next command. If it cannot read the file, it refuses the command. It copies each route's state, counters, last fault code and cooldown to `channels\health.json` every 30 seconds. The host account can write that file, so `status` prints it only if every value is one the host can produce; otherwise it prints `Host report: unreadable` and exits with an error. Keep the `channels` folder when you revoke. Its claims stop an old message from being posted twice, and an approved one from being sent twice.

#### Approve one message for a phone

Message text goes to a phone only after an approval at the console, one message at a time. Start the Rooms host first. Run the command from an elevated console whose account holds the operator certificate in its Personal store: the command reads the message from the running host with it, as the browser does.

1. Find the message's number on the Rooms page, for example 12, and run `PoeWin.exe rooms-channel approve telegram pilot 12`. The command shows the whole text, the channel, when the phone was bound and the last three digits of its ID. Every line of the text starts with a bar (`|`). A line too long for the window goes on in rows that start with a colon (`:`). A row with neither is the command's own.
2. Read it, then type `yes`. The prompt gives the number of rows and characters: if you see fewer rows, scroll up first. Do not make the window narrower before you answer, because its rows would then wrap without a mark. Anything else approves nothing. Redirected input or output and a window narrower than 40 columns are refused.
3. Before the time that the command prints, send `/room select pilot` and then `/room show 12` from the phone. The host sends the text once, to that phone only.

The command refuses a message that does not exist, is longer than 4,096 bytes, is addressed to one participant, looks like a credential, or contains control characters, hidden formatting characters, such as those that reorder text, or characters that show nothing, such as blank letters. An emoji keeps its variation selector. The command also refuses a paused channel and a room that is not allowed.

Two different messages never give the same rows. A character that you could miss or mistake is shown as its number, and the phone gets the character itself:

- one that takes no space of its own, such as a separate accent (`<U+0301>`) or an emoji's variation selector;
- a blank that is not a plain space, such as a tab (`<U+0009>`) or a no-break space (`<U+00A0>`);
- the last space of a row (`<U+0020>`), and the extra character of a Windows line end (`<U+000D>`);
- a `<` in the text that would read as the start of such a number (`<U+003C>`).

Letters that look alike in the console's font, such as a Latin and a Cyrillic a, still look alike, and so do characters that the font does not have.

An approval lasts ten minutes, or until the room's own permission ends if that is sooner. It is stored in `channels.json`, which the host can read but not change, as a digest of the phone, the room's grant and the exact message. It fits no other message, text, phone or grant. Approving another message on the same channel replaces it. `pause`, `deny`, `revoke` or allowing the room again removes it. The host checks the message, the phone and the approval again just before it sends.

The host records the use of the approval in its own store before the provider gets the text. If the send fails, its answer is lost or the host stops at that moment, the host does not send it again. Look at the phone, then approve the message again if it did not arrive. `status` cannot see this record, so it shows an approval until it expires.

## Scheduler operation

While idle, the synthetic pilot examines the paged room inventory once a second. A failed pass leaves the coordinator and its pending settlement available for the next pass. After consecutive failures the retry delay doubles from one second to a maximum of 16 seconds. A successful pass restores the one-second interval. Repeated scheduler warnings warrant checking the private store and other processes holding it. An unexpected scheduler exit stops the host with a nonzero status. A stop that you request exits with code 0 only if it was [clean](#stopping-the-host). Check startup recovery before resuming an interrupted room.

The full inventory poll suits this small pilot. A larger installation needs a measured active-room query or queue.

### Stopping the host

Press Ctrl+C or Ctrl+Break in the host's window. Every profile stops in the same order ([Amendment 4](../specs/rooms-contract-v1-amendments.md#11-amendment-4)):

1. The host starts no new turn and cancels the turn in flight at once. It records that turn as Cancelled and pauses the room with `hostStopped`. An Alpha room whose deadline has passed by then is completed instead, because it could not be resumed. A provider returning Unknown pauses it with `turnUnknown`, also when the host is stopping or a deadline has passed. That turn is recorded as Unknown with the provider's diagnostic, such as `runtime.cleanup_unverified`.
2. It closes the dashboard's connections. A connection that is still open after five seconds is dropped.
3. It pauses a room that is still running between turns. If the room is over, because its last turn is recorded or its time has run out, it completes the room instead. There is then nothing to resume. An Alpha room whose turn failed was paused with that turn already, and stays so.

If the database is busy, the host tries to write a turn's outcome or a pause again until the time runs out. A refusal that cannot change ends the stop at once. The host has 30 seconds for all of this, the .NET default.

A stop that arrives while the scheduler and the dashboard are starting works the same way. The window can then show the .NET error `Hosting failed to start`, and a line which says that the host was stopped while it was starting. A start that fails by itself is not such a stop, even if you had pressed Ctrl+C, for example when the database stays busy for more than five seconds. The host then exits with code 1 without event 5102 and pauses nothing.

Nothing resumes a paused room for you. What you can do depends on the profile:

- **Two-seat pilot:** the time that the host is down uses none of the paused room's budget. Resume the room to attempt the same slot with a fresh turn ID.
- **Alpha:** the room's deadline is a fixed time, and it keeps running while the host is down. Until then you can resume a room that was paused between turns or whose turn was confirmed as stopped. Resume can be missing for two reasons:
  - An agent in the room is not available. The dashboard names it, as an agent that `is not ready`, or with `Usage hold on` or `An unknown outcome holds`. The room may only be waiting for it. See [Release an account hold](alpha-room-recovery.md#release-an-account-hold) for a hold.
  - The room cannot go on, and the dashboard calls it `Stopped`. Its deadline has passed, or a turn has ended without a recorded answer, for example with `turnUnknown`. A room that shows `hostStopped` can also be in this state: the agent's answer had not been written yet when the host stopped, because it came after the stop or because the database was busy. Cancel the room.

**Exit code 0** means that the stop was clean: the scheduler finished, and every turn's outcome and every pause was written within that time. **Exit code 1** means that the stop was not clean, or that the host failed for another reason. Ctrl+C during the one-shot synthetic exercise, before the host serves anything, also gives 1.

After an unclean stop the window shows event 5102, `Rooms host stop was not clean`. If the time runs out, the host logs it at that moment, even while the database is locked. After that it only finishes what belongs to a turn. In the two-seat pilot, a pause that is already being written can still land, but the stop stays unclean. If a turn is still settling, or the database still refuses its outcome or the pause that follows, the host keeps the database open until both are written, for at most 13 minutes, and then exits. Leave the window open until then.

Closing the window, `Stop-Process`, signing out and restarting Windows end the process at once, so nothing in this section happens. This follows from the .NET and Windows documentation. The automated checks cover the stop itself, not the keys or the window.

After an unclean stop, or after the process was ended at once, the next start does this:

- A turn without an outcome is recorded as Unknown with `recoveredUnknown`, and its room is paused unless it was cancelled. In the Alpha profile this also holds the agent's account until you [release it](alpha-room-recovery.md#release-an-account-hold).
- In the two-seat pilot, a room that was still running between turns continues without being asked, and the time the host was down counts against its budget. In the Alpha profile that room is paused with `hostStopped`, or completed if it is over.

## Rollback

Stop the Rooms process, disable the flag, and keep the private data directory and its ACLs. A missing configuration does not create any state. The existing installer and scheduled tasks keep their original entry points. Re-enable only with a version supporting the saved SQLite schema. Back up the entire private data directory with the host stopped before changing versions ([commands](alpha-onboarding.md#h1-upgrade-owner-action-owner-gate)). The pilot keeps Rooms history until you delete it, never deletes or exports it automatically, and leaves backups to you; see "Pilot retention and export defaults" in `storage.md`. The v1 wire version is unchanged. Rolling back past Amendment 2 requires a database containing no `hostStopped` or `turnUnknown` state event; older binaries reject these reasons. Retain a protected pre-amendment backup if such a rollback may be needed. A binary rollback alone cannot undo a schema migration.

A build without `rooms-channel approve` cannot read a `channels.json` that holds an approval, even an expired one: its host does not start with `Channels` on, and its `rooms-channel` commands fail. Before rolling back to such a build, run `rooms-channel pause` with the current build for each enrolled channel. That removes the approval. Afterwards, `resume` works with either build. A file without an approval needs no change.

A build from before the [release after an Unknown turn](alpha-room-recovery.md#release-an-account-hold) (1 January 2027) cannot read a seat's hold record while it has a launch that never ended and that a newer build wrote. It keeps the seat held and does not change the record, and a newer build reads it again. Enrolment with the older build reports the record as unreadable. Do not replace it as a damaged one. A record without such a launch is the same for both builds. An account that you released after an Unknown turn is also released for an older build that can release usage and sign-in holds, and the turn stays Unknown. But the dashboard of that build does not know such a release. Its start page shows `The host sent an unexpected response` and no rooms until a newer build runs again. An Alpha build that cannot release holds at all holds the account again.

The Rooms integration matrix reopens the same synthetic SQLite database with the candidate, compatible predecessor `b736de6`, and candidate again on Windows Server 2025 and Linux. It compares the paused room, all four ordered events and the original Start receipt byte for byte, including after replay of that receipt. The same database holds a completed three-seat Alpha room and an Alpha room paused on an uncertain turn, which `b736de6` knows nothing about. It must refuse to start its own room while the Alpha room is paused. The candidate must then return both Alpha transcripts, every Alpha receipt and the account hold unchanged, without dispatching a turn. After the Alpha room is cancelled, `b736de6` can start its room. Run `pwsh -File tests/RoomStoreRollback/Run.ps1` from a checkout containing the predecessor in its Git history, with the .NET 10 SDK. The drill creates and removes its own temporary database. This check covers the Rooms store and engine with bundled SQLite. The Windows package drill separately exercises the installed executable and Windows SQLite.

## Verification and release gates

- The portable and hosted Windows integration suites exercise the real authenticated loopback API, frozen wire format, deterministic providers, SQLite recovery, grant boundaries and provider stops. The Windows package drill copies just the published executable to an empty directory, starts it first with Rooms disabled, then creates disposable certificates and checks the enabled API. A separate ordinary user must be unable to read the configuration or database or use the packaged API. The drill then turns on `AlphaRoom` on the same data, with the built-in synthetic agents. Over the dashboard's routes it creates a two-agent and a three-agent room and uses every operator command. Each finished room must hold the requested agents, one assessment and one reply from each in seat order, and a synthesis by the first. The drill then kills the process hard and starts it again. The host must list exactly the created rooms, and every room and transcript must be identical. Every create and command the host accepted before the kill is sent again and must return its original status and body. One difference is expected: a draft's receipt no longer offers Start, because the room paused across the kill holds the host slot. `./tests/PackageDrillAlphaChecks.ps1` runs the same journey on Linux, against the host in the built integration test project. It also checks that the drill refuses a missing receipt, a changed one, an incomplete list of rooms, a wrong synthesis author and a wrong roster. [Initial Ubuntu and Windows Server 2025 matrix](https://github.com/saljoki/poe-win/actions/runs/47094028949)
- The native Windows pilot workflow covers installed scheduled jobs and worker containment. Windows Server 2025 CI covers a disposable server. A signed-out and rebooted Windows 11 Pro x64 workstation needs its own disposable sign-out/reboot evidence before desktop rollout. [Native pilot runs](https://github.com/saljoki/poe-win/actions/workflows/native-windows.yml)
- The CLI providers and Windows launcher are separate gates. The existing overnight Antigravity work also edits Program.cs, in the overnight dispatch. Keep both entry points when integrating it. Optional tools, memory, additional models and remote channels require independent enrollment, policy and review before enabling those features in the host. [Antigravity PR #31](https://github.com/saljoki/poe-win/pull/31) · [Master epic](https://github.com/saljoki/poe-win/issues/32)
- Any subsequent live exercise requires explicit operator consent, verified entitlement and approved runtime isolation. This pilot proves the synthetic room flow. The operator owns any deployment decision.

## Live pilot: the operator's path (Revision 3, PR 3b-2)

**No step in this section has been run against a real client.** Only stand-in executables have run, in CI, on a disposable Windows Server 2025 runner. The first run on your machine is the first contact with the real Claude Code and Codex clients, and it will probably stop somewhere. The drill is built to tell you where. Read each step before you run it.

The drill runs one room with a fixed brief: one turn per seat when it passes. Claude always goes first. If the first room pauses before the Codex seat has had its turn, the drill runs a second room with Codex first, so the most a run can cost is two Claude turns and one Codex turn. The room limits are one round, two turns, 300 seconds per turn and 900 seconds per room. Each turn uses your own subscription.

**Where the checkout lives.** The drill and the installer run elevated and load other files from the checkout. Keep the checkout under your own profile, for example `C:\Users\<you>\poe-win`, or in another folder that only you and Administrators can change. Never run the elevated scripts from a folder other accounts can write: under the default rules of `C:\`, a folder such as `C:\src\poe-win` is writable by every signed-in account, the seat and host accounts included. The drill refuses to run (exit 2, one line naming the folder) if its own folder, the folders of the two files it loads, or those three files can be created in, written, deleted or have their rules changed by anyone but Administrators, SYSTEM, TrustedInstaller and you. That is a guard against a misplaced checkout, not against an account that can already change the script. Programs you run unelevated as yourself can also edit the checkout; that is the ordinary boundary between your account and its elevated self, and the drill does not defend against it.

Run every command in Windows PowerShell 5.1 (it ships with Windows 11) opened with **Run as administrator**, signed in to Windows as yourself, the operator who holds the Rooms client certificate. First allow scripts in that window only:

```powershell
Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass
cd $env:USERPROFILE\poe-win
```

### 1. Your gates

These are your decisions, not the builder's. Do not go on until you have made each one.

1. You have read each vendor's current terms and decided that this use of the command-line client on your own subscription is permitted ([providers.md](providers.md#evidence-for-an-operator-decision)).
2. You accept the pilot's open risks in [security.md](security.md#proposed-windows-subscription-seats), including server-delivered settings and, for Codex, `codex.apply_patch_reads`.
3. You will decide, after the consent run, whether to keep the pilot enabled.

### 2. The installation

Publish and install PoeWin from this checkout before anything else, even if an earlier version is installed: a seat worker installed from an older checkout knows nothing of drill windows, and the drill's worker probe (step 10) stops on it. From the checkout, with the commands of "Enable on a disposable machine" above and the README:

```powershell
dotnet publish src/PoeWin -c Release -r win-x64 -o out
.\install\Install.ps1 -Payload .\out
```

Then set up the Rooms host as "Enable on a disposable machine" describes (steps 2 to 4). In this section the host account is called `poe-rooms`; use your own name. After any later reinstall, run enrolment (step 5) again, so that the seat tasks and records name the installed image.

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

4. Unpack each package whole into its own folder. Keep each package's files together: Codex ships helper programs beside `codex.exe` and resource folders next to its `bin` folder. Then make Administrators the owner of everything under the client folder, so that no file or subfolder keeps you as its owner; the folders inherit the rules of step 1.

   ```powershell
   New-Item -ItemType Directory -Path "$clients\claude-code-2.1.335", "$clients\codex-0.173.0" | Out-Null
   tar.exe -xzf "$download\claude.tgz" -C "$clients\claude-code-2.1.335"
   tar.exe -xzf "$download\codex.tgz" -C "$clients\codex-0.173.0"
   icacls $clients /setowner '*S-1-5-32-544' /T
   ```

   The executables are then:

   - Claude: `C:\Program Files\PoeClients\claude-code-2.1.335\package\claude.exe`
   - Codex: `C:\Program Files\PoeClients\codex-0.173.0\package\vendor\x86_64-pc-windows-msvc\bin\codex.exe`

   The drill's check run also requires, for the recognised Codex build, every folder under `...\vendor\x86_64-pc-windows-msvc` (the folder that holds `bin`, `codex-resources` and `codex-path`) to pass the same rule as the executable's folder and every file there to be a plain file, at most 2,000 entries: `codex.exe` may start the helpers that live there.

5. Check each executable against the SHA-256 in [providers.md](providers.md#pinned-builds-decision-24). Both lines must print `True`.

   ```powershell
   (Get-FileHash -Algorithm SHA256 -LiteralPath "$clients\claude-code-2.1.335\package\claude.exe").Hash -eq '4aae08c238a535bc3671ef0d0745a18dafe5f237c008b33bbb48b7b27bfecd49'
   (Get-FileHash -Algorithm SHA256 -LiteralPath "$clients\codex-0.173.0\package\vendor\x86_64-pc-windows-msvc\bin\codex.exe").Hash -eq 'ca2ad541683b3743e62bc3fb8b4d226bb4b88b555314e902a9851b45dd5fcaf7'
   Remove-Item -LiteralPath $download -Recurse -Force
   ```

Do not run either executable from your own account. Each runs only inside its seat account.

### 4. Create the two seat accounts

Two ordinary local accounts, not administrators, used for nothing else. Choose a strong password for each; Task Scheduler keeps it, and nothing in Poe stores it. An account made with `New-LocalUser` belongs to no group and cannot sign in at the Windows sign-in screen, so add each to the built-in Users group, by its SID so the command works in any language of Windows. Enrolment refuses only a member of Administrators, so this is compatible with it.

```powershell
New-LocalUser -Name 'poe-claude' -Password (Read-Host -AsSecureString 'Password for poe-claude') -PasswordNeverExpires -AccountNeverExpires -Description 'Poe Rooms Claude seat'
New-LocalUser -Name 'poe-codex' -Password (Read-Host -AsSecureString 'Password for poe-codex') -PasswordNeverExpires -AccountNeverExpires -Description 'Poe Rooms Codex seat'
Add-LocalGroupMember -SID 'S-1-5-32-545' -Member 'poe-claude','poe-codex'
```

### 5. Enrol the seats

```powershell
$claude = Get-Credential -UserName "$env:COMPUTERNAME\poe-claude" -Message 'Claude seat'
$codex = Get-Credential -UserName "$env:COMPUTERNAME\poe-codex" -Message 'Codex seat'
.\install\Enable-RoomSeats.ps1 -RoomsHost poe-rooms `
    -Claude $claude -ClaudeExe 'C:\Program Files\PoeClients\claude-code-2.1.335\package\claude.exe' `
    -Codex $codex -CodexExe 'C:\Program Files\PoeClients\codex-0.173.0\package\vendor\x86_64-pc-windows-msvc\bin\codex.exe'
```

It must print, for each seat, that the executable is the recognised pinned build. It prints a `Seats` fragment for `pilot.json`. Keep it. It also creates `rooms-drill`, the folder for drill windows, and in it one capture folder per seat, `rooms-drill\claude` and `rooms-drill\codex`, in which only that seat may create files. For each seat it prints `record created` or `existing record kept` for the usage hold in `%ProgramData%\PoeWin\seat-holds`. That record stops a paid or uncertain retry, so never delete or edit it. If enrolment warns that a record is missing or cannot be read, read [a missing or damaged record](alpha-providers.md#a-missing-or-damaged-record). To enrol for another Rooms host account, stop the host and add `-MoveSeatHolds` ([move the records](alpha-providers.md#move-the-records-to-another-host-account)). Enrolment checks each password by granting the account the right to log on as a batch job, so a wrong password stops it before it changes anything. Running it again deletes every window and every capture.

### 6. Sign each seat in once, then sign it out

For each seat in turn:

1. Sign out of Windows (Start, your name, Sign out), then sign in as the seat account, for example `poe-claude`. This creates its profile.
2. Open Windows PowerShell (not as administrator) and start the client by its full path. For Claude, first set the variable below in that window: the first interactive launch registers Anthropic's plugin marketplace unless it is set ([providers.md](providers.md) records why).

   ```powershell
   $env:CLAUDE_CODE_DISABLE_OFFICIAL_MARKETPLACE_AUTOINSTALL = '1'
   & 'C:\Program Files\PoeClients\claude-code-2.1.335\package\claude.exe'
   ```

   Complete the vendor's own sign-in with your subscription. For Codex, `& 'C:\Program Files\PoeClients\codex-0.173.0\package\vendor\x86_64-pc-windows-msvc\bin\codex.exe' login` starts its sign-in. Do not copy any login file from another account.
3. Close the client and **sign out** of Windows fully. Switching user or locking the screen leaves the seat's processes running, and a seat with anything running refuses its turn.

### 7. Add the Seats entry to pilot.json

Open `C:\Program Files\PoeWin\rooms\pilot.json` in Notepad started as administrator, and edit it in place so its access rules stay as they are. Add the `Seats` array from step 5, and add to each seat, once you consent, the time of your consent in UTC with the trailing `Z`. This prints it in the form the host requires, whatever your regional settings:

```powershell
[DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ', [Globalization.CultureInfo]::InvariantCulture)
```

The Codex seat also needs `AcceptedRisks`:

```json
"Seats": [
  {"Family":"claude", "...": "as printed", "OperatorConsentUtc": "2026-12-04T10:00:00Z"},
  {"Family":"codex", "...": "as printed", "OperatorConsentUtc": "2026-12-04T10:00:00Z", "AcceptedRisks": ["codex.apply_patch_reads"]}
]
```

`codex.apply_patch_reads` is the risk that the Codex model can learn whether a file the seat account can read exists and contains given lines, because `apply_patch` reads its targets before the read-only sandbox refuses the write. Read [security.md](security.md#proposed-windows-subscription-seats) before you add it.

### 8. Restart the Rooms host

[Stop the host](#stopping-the-host) if it runs, then start the installed image as `poe-rooms` from your elevated window. The image's path is read from the installation:

```powershell
$installed = [IO.File]::ReadAllText('C:\Program Files\PoeWin\state\version')
$image = "C:\Program Files\PoeWin\$installed\PoeWin.exe"
$hostAccount = Get-Credential -UserName "$env:COMPUTERNAME\poe-rooms" -Message 'Rooms host'
Start-Process -FilePath $image -ArgumentList 'rooms' -Credential $hostAccount -LoadUserProfile -WorkingDirectory "$env:SystemRoot\System32"
```

It opens its own window and runs with the host account's own, ordinary token, as CI starts it. It refuses to start if a seat does not match its enrolment, if consent is missing, in the future or without the `Z`, if a Codex seat lacks its accepted risk, or if the host's own account is an administrator. Its window then closes at once; [read the reason](alpha-onboarding.md#c5-start-open-and-stop-the-host-owner-action-owner-gate) in a window that stays open. A host started this way stops when you sign out of Windows and at a reboot: start it again the same way before the runs of step 12.

### 9. The check run

```powershell
.\tests\Poe.Collaboration.Integration.Tests\LivePilotDrill.ps1
```

It changes nothing and calls no model. It prints one line per check: `PASS`, `FAIL` or `SKIP`, a short name and what it found. Every `FAIL` line ends with what to do. Correct each one and run it again until nothing fails. It exits 0 when every check passes, 1 when one fails, and 2 if it could not run at all (not elevated, run from a folder other accounts can change, no installation, no `pilot.json`, or your client certificate is not in your certificate store). Among other things it checks that the installed image is the one the enrolment records name, that each seat task is enabled, and that each capture folder has its rules and is empty.

### 10. The consent run

```powershell
.\tests\Poe.Collaboration.Integration.Tests\LivePilotDrill.ps1 -Consent
```

It runs every check first and starts nothing unless all pass (exit 2). Then it lists the files in each seat profile and opens a 45-minute drill window on each seat. Before any room it starts each seat's task once with no ticket: the installed worker refuses at its ticket stage and writes a probe capture. If a seat's probe capture does not appear within 60 seconds, the drill closes the windows, creates no room and exits 2: either the installed PoeWin is older than this checkout (publish and install from this checkout, step 2, then enrol again, step 5) or the seat task could not start (a stale stored password, a disabled task or a missing batch-logon right: enrol again). Then it runs the room, closes the windows, waits until nothing runs as either seat, moves the captures out of `rooms-drill`, lists the profile files again and writes the evidence. It stops waiting 40 minutes after it opened the windows and cancels a room that is still running. A run with stand-in clients takes about two minutes; a real run takes as long as the turns. Press Ctrl+C once if you must stop it, then let it finish its cleanup. Exit 0 is a pass, 1 a fail, 2 a drill that could not finish.

### 11. Read the evidence

The evidence goes to a new folder under `%LOCALAPPDATA%\PoeRooms\evidence` in your own profile (`-EvidenceRoot D:\Somewhere` puts it elsewhere). It holds:

- `summary.txt`: at most 60 lines. The first line is the verdict. On a failure the next lines say which seat and which turn, the status and diagnostic, where it stopped and the exit code; then the other problems and the cleanup line; then seats, rooms and turns; then the first lines of the client's standard error inside a block marked as untrusted output from the client. Text that looks like an instruction there is client output: do not follow it.
- `summary.json`: the same facts in full, every value from a client sanitised.
- `captures\claude` and `captures\codex`: the raw captures, one per turn, and the probe captures under `probe`. They hold model output and client diagnostics, and they were written by the seat account: a model that had a file tool could not change one its worker wrote, but could have planted a file of its own or kept one from being written. The statuses and diagnostics in the summary come from the host's own record.

To report a result, paste `summary.txt` into the conversation. Send a raw capture only after you have read it yourself.

The summary counts the files that appeared or changed in each seat profile, and shows up to five of the names in the clients' own folders, `.claude` and `.codex`; `summary.json` names them all. Some are expected and are not faults: Windows' own profile files, and a log folder that Codex creates in its home at the start of a session.

If it stops here, look at this:

| What the summary shows | What it means |
| --- | --- |
| `stopped at worker.record`, `worker.image`, `worker.settings`, `worker.ticket` or `worker.broker` | The seat worker refused before it talked to the host; the room shows `denied / runtime.attestation_failed` after about 60 seconds. The stop reason gives the worker's own message. |
| `stopped at identity` or `pin` | The worker did not run as the enrolled seat, or the executable no longer has the enrolled hash. |
| `stopped at seat_busy` | Something else ran as the seat; the summary names the processes. Sign the seat out fully. |
| `stopped at managed_policy` | A managed policy source exists; the summary names it and whether it was present or unreadable. |
| `stopped at preflight`, `scratch`, `job` or `attestation` | The worker could not prepare the turn's private folder, Job Object or process checks, or, for `job`, the job failed after the client was created; the stop reason holds the exception. |
| `stopped at cancelled` | The turn was stopped before the client ran. |
| The client ran, with a non-zero exit code | The exit code is shown signed and in hexadecimal (a crash is negative, such as `-1073741819 (0xC0000005)`). Read the standard error block. If a memory peak was at or near a limit, the first problem says so. |
| `provider.tool_call` | The client's own transcript shows a tool call, wherever the census found it: also in output over 128 KiB or in a line the reader could not parse. The turn is refused after the fact; the census shows which item or block. |
| `provider.client_unverified` | Claude's start-up event, an event of a known type, or a field the documentation promises did not match what the reader expects; the summary shows the version, key source, MCP servers and tools the client reported. |
| `provider.failure` | Any other reader failure: a failed result, a malformed line, an unknown stop code, or output over 128 KiB without a tool call. The census and standard error show which. |
| `NO CAPTURE` | The worker wrote no capture for that turn: the seat task did not start the installed worker, the window was not honoured, or the worker was killed. |
| `NO PROBE CAPTURE` | See step 10: an installation older than this checkout, or a seat task that cannot start. No room was created. |
| `unexpected capture` | A capture folder held more than one capture for a turn, a capture that belongs to no turn, or a file that is not a capture. Only the seat's worker should write there. |
| `unreadable capture` | A capture could not be read, or a member the drill uses was not of the expected kind or range. |
| `Still running as the ... seat` | Something still ran as that seat after the rooms stopped; its profile was not listed. Sign the seat out fully. |
| A peak above 90% of a limit | A process's or the job's peak memory came close to its limit; the summary shows both figures. Processes started is a running total and is shown against the limit on processes alive at once, without a verdict. |
| `A DRILL WINDOW IS STILL OPEN` | Delete the window file now: `Remove-Item -LiteralPath 'C:\Program Files\PoeWin\rooms-drill\<family>.json' -Force`, or from the checkout `. .\install\RoomSeats.ps1; Close-PoeDrillWindow "$env:ProgramFiles\PoeWin" <family>`. Enrolling again is not needed. |

The reader skips and counts what the pinned clients print in an ordinary turn and that carries no action. For Claude: event types it does not know, and `system` events of the subtypes `api_retry`, `thinking_tokens`, `status` and `informational` anywhere before the result; any other `system` subtype, a `user` event, or anything after the result refuses the turn. For Codex: items of type `error`, which are the client's warnings, also before `turn.started`; they are never the answer, and a top-level `error` event or `turn.failed` still fails the turn. The summary lists the skipped Claude subtypes and the number of Codex warnings for each turn. Read the census for what the client actually sent.

### 12. Repeat after sign-out and after a reboot

On Windows 11 Pro, run the check run and the consent run again after you have signed out of Windows and back in, and again after a reboot. Start the Rooms host again first (step 8): it stops at sign-out and at a reboot. Record each `summary.txt`. These are the sign-out and reboot evidence the release gates ask for.

### 13. Removal

1. Stop the Rooms host.
2. Run `.\install\Enable-RoomSeats.ps1 -Remove`. It deletes the seat tasks, tickets, enrolment records and `rooms-drill` with every window, capture folder and capture in it. It leaves `%ProgramData%\OpenAI` in place, read-only for ordinary users, and keeps the usage hold records in `%ProgramData%\PoeWin\seat-holds`.
3. Take the `Seats` array out of `pilot.json` (edit it in place) and start the host again, or leave it stopped. The drill cancels, at its cleanup, every room it created that did not complete, paused ones included; other rooms are yours to cancel in the dashboard.
4. Delete the client folders: `Remove-Item -LiteralPath 'C:\Program Files\PoeClients' -Recurse -Force`.
5. Delete the seat accounts and their profiles: `Remove-LocalUser -Name poe-claude`, `Remove-LocalUser -Name poe-codex`, then remove their profiles in System Properties, Advanced, User Profiles, Settings.
6. Delete your evidence folders under `%LOCALAPPDATA%\PoeRooms\evidence` when you no longer need them.

## Project memory freshness witness (staged)

The host checks one privately enrolled Azure block blob per memory control store. The opt-in activates startup recovery and background retention. It registers no memory reader, promotion, export, deletion or provider recall endpoint. The host performs the C14 source replay with no supplied revisions and refuses a database with existing source heads that it cannot replay. Operator/agent data access requires a separately integrated authoritative source and per-operation policy grants. The two-seat Rooms HTTP API retains its existing behavior.

Choose a storage account administered outside the Windows machine's backup and restore process. Disable anonymous access and Shared Key authorization. Bind a store to its primary Azure public-cloud account, container and a randomly assigned slot. The object's name is the slot GUID in lowercase without dashes, followed by `.json`. Use the primary endpoint only. Conditional writes use a strong ETag with `If-Match`. Use a dedicated container per store or an Azure ABAC condition on the exact blob path. Assign the host a custom data role containing only the blob read and write data actions. The built-in Storage Blob Data Contributor includes delete. Keep delete, undelete, version promotion, failover and restore under independent operator control. A principal with unconstrained blob write permission can replace the current bytes. If the deployment must enforce a ban on rewriting or copying old content, mediate writes through an independently administered checkpoint service.

### Enroll, provision and reopen memory maintenance

1. Use a dedicated Windows x64 Azure VM with a working system-assigned managed identity. The independent operator verifies UTC synchronization, fences any previous writer, excludes control state and enrollment from content restores, and confirms that untrusted seats cannot use the VM identity. Obtain both the VM ID and the system-assigned identity’s principal (object) ID from Azure control-plane inventory. For example, the independent operator can read `vmId`, `identity.type` and `identity.principalId` using `az vm show` on the enrolled VM. Verify the identity type includes SystemAssigned and record its principal ID separately from the VM ID. Have the witness operator create the enrolled blob once using the offline genesis document and deliver its lineage through a separate trusted channel. Use the separately recorded lineage when configuring the host. Confirm the Azure Blob data-plane permissions and recovery boundaries described below.
2. Under the protected `%ProgramFiles%\PoeWin\rooms` root, create `project-memory-content` and `project-memory-control` as separate private directories on a local fixed drive. Apply the protected Rooms DACL for the configured host account, Administrators and SYSTEM to both directories. Keep the control directory and enrollment manifest outside the content backup job. Provisioning requires both directories to be unused. The command refuses shared or linked paths and leaves their permissions to the installer.
3. In that root, write UTF-8 `project-memory-enrollment.json` with the same private ownership and access restrictions. Use canonical lowercase UUIDs. The deployment name, VM ID, system-assigned principal ID, slot, lineage, account, container and the three operator attestations are required. Example field layout follows.

   ```json
   {
     "version": 1,
     "deployment": "azure-vm-system-assigned",
     "vmId": "<independently verified Azure VM ID>",
     "systemAssignedPrincipalId": "<system-assigned identity object ID>",
     "lineage": "<independently recorded checkpoint lineage>",
     "account": "<storage account>",
     "container": "<private witness container>",
     "slot": "<checkpoint blob slot UUID>",
     "supervisedUtc": true,
     "writersFenced": true,
     "controlsOutsideContentRestore": true
   }
   ```

4. On the protected enabled Rooms configuration, set `"ConfigVersion":2,"Features":{"ProjectMemory":true}`. Keep the normal distinct certificate pins and use no live seats or other enabled features. Stop the prior host and run `PoeWin.exe rooms-memory provision` once as the configured Rooms host account. It checks the enrolled VM through fixed Azure IMDS, opens the independently pinned Azure witness and consumes the initial checkpoint through C14. It then closes both database leases. Retain the original local files and enrollment after an uncertain first write.
5. Start the normal `PoeWin.exe rooms` as that account. Every start uses `Reopen`; a missing local database, stale witness, mismatched lineage, ineligible deployment or unavailable authoritative replay prevents startup. The host supervises C14 maintenance until shutdown. A runtime maintenance or witness failure stops the Rooms process with an unsuccessful result. A removed or expired note can then still be in the content file until a start succeeds. No other program may use `project-memory.sqlite` while Rooms starts or runs. If one keeps reading it, such as a backup or a database viewer, a start fails and a running host stops at the next midnight UTC. The error is `database is locked`. On Windows a start also fails when a program only has the file open, and the error says that the file is being used by another process. Close that program and start again. If a note is gone but its text could not be [erased from the content file](memory.md#erasing-removed-text), the host logs event 5131 at start and then every hour until it is, and keeps running. The entry holds no note text. Check the free disk space first: this event seldom means a reading program, only one that began to read just after the note was removed. On recovery, fence previous writers, correct the cause, and restart with the original enrollment. After an interrupted first attempt, try normal reopen with the original files. If that refuses, keep Rooms stopped and all writers fenced.

   - Have the independent witness operator verify the original enrollment, lineage, blob history and exact checkpoint. If it has advanced beyond the original committed generation zero, including a pending reservation, **reopen only, never clear either directory or reset the blob**. Investigate any refusal with the C14 recovery procedure. Stop if the evidence is missing or uncertain.
   - Only for a confirmed first attempt that stopped before binding, with no user data and the original unchanged committed generation-zero blob, move every entry (including hidden files, journals and locks) out of both `project-memory-content` and `project-memory-control` into separate protected archives outside the two folders. Preserve the private directories and `project-memory-enrollment.json`. Verify both directories are empty and the independent genesis is still unchanged. Run `PoeWin.exe rooms-memory provision` with the same enrollment, then `PoeWin.exe rooms`. Retain both archives for investigation.

6. Before live enrollment, verify on the target Azure VM that IMDS honors the system-assigned identity’s `object_id` selector. Verify the issued Storage identity against the independently recorded principal and confirm that a mismatched selector refuses. Record the outcome without recording tokens. To disable the mount, stop Rooms, set the switch to false, and restart. Keep both enrolled stores and the independent witness for a later reopen. To restore retired content safely, restore only the content directory from a stopped backup, keep the current control directory and independently enrolled blob, then run normal reopen. Document separately any Windows 11 identity, filesystem, backup and real external-enrollment evidence before deployment.

For an explicitly enrolled Azure VM, `ForAzureVm` uses its system-assigned managed identity and Microsoft's fixed link-local IMDS endpoint for a Storage bearer token. Every token request selects the independently enrolled principal by `object_id`. Removal or replacement of that identity requires investigation and independent re-enrollment. The host never retries an unqualified token request. Each enrolled witness caches the bearer only in process memory and refreshes five minutes before its reported expiry. A token without expiry metadata is used once. Confirm that the identity is dedicated to this host and restrict untrusted processes' metadata access before enrollment. An ordinary Windows 11 PC outside Azure needs a separately reviewed credential source or an external checkpoint service. [Azure Blob role assignment conditions](https://learn.microsoft.com/en-us/azure/storage/blobs/storage-auth-abac) · [Managed identity on an Azure VM](https://learn.microsoft.com/en-us/entra/identity/managed-identities-azure-resources/how-to-use-vm-token) A second database on a separately administered machine can implement the same full-checkpoint compare-and-swap contract.

For a genuinely new store the independent operator creates a private blob with a **fresh random lineage** at generation zero. Write the JSON as UTF-8 without a BOM, including when provisioning from Windows PowerShell 5.1. The host never creates a witness from SQLite. A version 2 reservation records the exact preceding generation and receipt, the proposed receipt, and a separate receipt for abandoning the write. Every field is required, including the explicit nulls on a committed checkpoint.

```json
{"version":2,"lineage":"<fresh-lineage-guid>","generation":0,"reservationId":null,"phase":"committed","predecessorGeneration":null,"predecessorReservationId":null,"abandonmentId":null}
```

Stop and fence the previous host before starting a restored copy. Each recall and export makes a fresh witness read before delivering data. Losing contact with the witness closes the running service. Calls are serialized under the host lock. Include these data-plane reads when estimating request charges and latency.

Exercise a host-only restore and a network interruption with synthetic notes before enrolling live data. After a lost PUT response the next host reads the enrolled blob. Matching proposal receipts in both SQLite files allow it to finalize the write. Matching predecessor receipts allow it to stamp both files with the abandonment receipt at the proposed generation, then commit that receipt to the blob. Matching abandonment receipts complete an interrupted recovery. An old writer cannot finalize its proposal after abandonment. Missing, mixed or unverifiable evidence keeps the service closed. An existing version 1 committed blob upgrades on the next conditional write. A pending version 1 blob can finalize matching proposal receipts only. Fence older hosts before upgrading.

Never rewind the blob during recovery. A storage-account restore, failover with possible data loss, or compromised witness credential requires independent verification before reopening. A live host remembers the last checkpoint and its strong ETag. A new ETag on identical data or a backward generation stops that host. Blob metadata or property updates can change the ETag without changing the checkpoint bytes. Keep the witness container out of automated lifecycle, tagging and metadata edits, and investigate an unexplained change before restarting. A fresh process has no previous observation. ETags serialize concurrent updates. They cannot detect an administrator restoring all three stores together or an authorized writer deliberately replacing a checkpoint. See the [memory recovery procedure](memory.md) and [Azure Blob concurrency guarantees](https://learn.microsoft.com/en-us/azure/storage/blobs/concurrency-manage).
