# Desktop Roundtable host

The packaged window opens a foreground host over private standard streams when you visit Roundtable or History. The production host starts with an empty roster and can load locally enrolled reviewers. Live execution remains disabled. A separate test executable exercises the same session with two offline reviewers. The installed Alpha room, its synthetic seats, and the isolated Windows pilot retain their existing profiles.

## Run the offline journey

From the root of a trusted checkout with .NET 10, Git and PowerShell 7.4 or later, use a normal user account. The session test creates its own disposable repository and test host. It does not need any CLI login.

```powershell
dotnet build tests/Poe.Collaboration.Integration.Tests -c Release
if ($LASTEXITCODE) { throw 'Build failed' }
dotnet run --no-build -c Release --project tests/Poe.Collaboration.Integration.Tests -- --desktop-roundtable
if ($LASTEXITCODE) { throw 'Host checks failed' }
pwsh -NoProfile -File ./tests/Desktop/GitRoom.ps1
if ($LASTEXITCODE) { throw 'Combined drill failed' }
dotnet run --project tests/Poe.Desktop.Host.Tests -c Release
if ($LASTEXITCODE) { throw 'Session drill failed' }
# Windows only
pwsh -NoProfile -NonInteractive -STA -File ./tests/Desktop/SessionUi.ps1
if ($LASTEXITCODE) { throw 'Session controls failed' }
```

The combined drill creates a disposable repository and stages an inclusive upper bound in place of an exclusive comparison. It leaves a second change unstaged and a private file untracked. Only the staged change should appear in the five turns. The reviewers are deterministic test implementations of INativeSeat. The drill checks the approved context in each turn, reopens synthesis without providers, verifies the index and tracked file hashes and removes the fixture. It cannot validate a real model's ability to find the defect.

## Closing, reopening and held reviewers

- Closing the window during a turn keeps it open with "Finishing the current turn before closing". Nothing new is sent. Once the turn settles, the window ends the host's input. The host pauses a running review, or completes it if no other turn would follow, and exits. Then the window closes. Closing again detaches straight away.
- Only one host can use a private history at a time. A second host exits with code 5 before reading any request. The window sends the same request again once a second for up to two minutes, then asks you to close the other window.
- If the host is stopped by force during a turn (Task Manager, a crash or a restart), the result of that turn is unknown. On reopening, the review is paused and only cancel is available. That reviewer is shown as held, with a plain explanation. Poe never sends the uncertain turn again. It may have used part of your plan. Once Poe has confirmed that the reviewer's program is no longer running, you can release the hold.
- If a turn stops because the reviewer is signed out, or its sign-in is about to end, that review stays stopped and the reviewer is held. A failed sign-in must not remove an account permanently (owner decision of 13 December 2026 on [#176](https://github.com/saljoki/poe-win/issues/176)). To use the reviewer again:
  1. Cancel the stopped review.
  2. Sign in to the client outside Poe.
  3. Close and reopen Poe.
  4. On the Roundtable tab, choose **I have signed in to Claude** (or Codex).

  This releases only the hold shown. It appends a release record and never edits history. Poe has not checked the sign-in at that point. It checks before the next turn, before anything is sent. If the sign-in still fails, the reviewer is held again and you can repeat the steps. The button appears only when the reviewer's other checks pass. Otherwise its note says what to resolve first.
- If a turn stops at a usage limit, the reviewer is held too. When your plan's page shows that the limit has reset, choose **My Claude limit has reset** (or Codex) on the Roundtable tab. The time of your click counts as the time at which you saw the reset. **New review** shows the held reviewer with this button. If the PC's clock shows an earlier time than the limit, the button is missing and the note says what to do: correct the clock if it is wrong, or wait until that time has passed. This also works for a limit that was reported while you stopped the turn.
- If a turn ends without a confirmed result, the reviewer is held until you release it (owner decision of 1 January 2027 on [#176](https://github.com/saljoki/poe-win/issues/176)). Poe first checks two things itself: the launch was begun before this start of Poe, and every process that Poe recorded for it has left Windows' process list. To use the reviewer again:
  1. Cancel the stopped review.
  2. Close and reopen Poe.
  3. If the note says that Poe has not confirmed yet that the program has stopped, restart Windows and open Poe again. Choose **Restart**: **Shut down** may not end every program. A new program with the same process number and name also keeps the reviewer held, and so does one that was started by a program with that number. In that case restart Windows once more.
  4. On the Roundtable tab, choose **Release Claude** (or Codex). The turn stays without a result and is never sent again.
- A reviewer stays held if an older version of Poe started the lost turn, if the review history has more than one hold on that reviewer, or if Poe cannot read its local usage record. This version cannot release these holds.
- If a turn fails or runs out of its own time, the review stops with it. The window says which reviewer it was and, where Poe knows it, why. Finished turns stay readable, no other reviewer is asked, and only cancel is available. That alone does not hold the reviewer, so you can start a new review after the cancel. A client's usage limit can look like any other error to Poe, and so can an answer that is too long. The window says so.
- The window shows plain sentences instead of internal reason codes. The follow-up panel says that every reviewer in the session receives a follow-up word for word.

## A review with one participant

Tick one participant to run a review without a second one. This is the only mode available while Codex stays blocked on the owner's account.

- The reviewer takes two turns. It assesses the snapshot, then checks each finding in that assessment against the same snapshot and gives the final review. A follow-up saved between the two turns reaches the second.
- It is not a second opinion. The same model can repeat its own mistake, and the approval page says so.
- The room allows two scheduled turns and at most five attempts, including confirmed interruptions. Snapshot, approval, hold, deadline and restart rules are the same as for two reviewers.
- A participant that is held or not ready does not stop another one from working alone. It receives nothing. An unfinished review must still be cancelled first.
- Approval of one mode never covers the other. Saved two-reviewer reviews keep their consent digest and can be resumed.
- An earlier build lists and opens a saved single review, but refuses to resume it.

## Integration requirements

- Open one DesktopRoundtable per private desktop data directory with a stable operator identity. Keep this directory separate from the installed service. It retains the reviewed content, repository location, participants and replies. Use disposable non-sensitive content for the pilot.
- Bind one attended seat per provider using its reviewed registration and enrollment fingerprint. Use the seat account hold for quarantine and query status without invoking a client. The desktop rejects isolated worker profiles.
- The shell supplies a trusted capture callback. Display the exact preview to the operator with recipients, roles, discussion scope, deadline and limits. Store the digest from that explicit approval separately. Changes require a fresh preview and consent. The digest detects a mismatch and cannot authenticate a user by itself.
- With two participants, start with two independent assessments. Each participant then replies to the other's assessment before synthesis. The host limits each turn to 45 seconds and this room to five scheduled turns with at most eight attempts including confirmed interruptions. An uncertain launch stays quarantined. Steer a paused room explicitly before resuming. Reopen saved history without reissuing completed work.
- The attended approval callback checks previously recorded consent for that exact in-flight turn before the login probe and again before the provider launch. Refuse unknown eligibility, changed context, unsupported client capabilities and unverified billing. A preview whose Git capture takes five seconds or longer is refused up front. Choose a smaller selection. If a later check times out or the selection changes during sign-in, the coordinator pauses without a model launch. Restore the original selection and use Resume to retry that item. Earlier answers are retained. Billing and account denials stay final. Never block a provider approval callback on a user dialog.

Trusted distribution, interactive Windows 11 installation and authorized live review remain release checks. Green fixture tests do not enable a client.

## Local provider enrollment

The Locate action sends only the provider name and absolute executable path to the private session. It creates a missing `claude.json` or `codex.json` in `%LOCALAPPDATA%\PoeDesktop\Providers`. Files contain `executable`, `modelId` (fixed to `client-default`) and `authorization` (initially null). No token, sign-in probe or project text belongs in enrollment. Reopen after a change. A malformed file disables only its own provider. To correct a path, reopen Poe and use Locate again. A record with owner authorization or one changed since startup cannot be replaced this way. Correcting a path does not clear a hold or approve a client.

Only an independently approved owner decision following [section 8](desktop-providers.md#8-the-owners-authorisation-record) can supply the authorization object. The UI cannot issue it. Status uses static checks and account holds without launching a CLI. Actual sign-in is checked during a separately authorized turn. Never interpret an installed path or static readiness as verified sign-in. Hold records in the sibling `SeatHolds` directory are outside room recovery. Never restore or clear them as part of a room rollback.
