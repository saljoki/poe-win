# Operator access

The local dashboard remains available without a listener. Enable the remote console only on a verified disposable deployment with an active Tailscale interface and a single dedicated operator account. Add a tailnet access rule allowing only the operator device to reach the chosen port. The service checks both the tailnet peer address and a pinned client certificate.

## Browser console

The published payload is self-contained, so the box needs no separate ASP.NET Core runtime. Supply a TLS server certificate covering the tailnet DNS name, with its private key in the **operator service account's CurrentUser/My store**. Install the public CA certificate in the browser's trust store as needed. Supply a separate client certificate with Client Authentication EKU and its private key in the operator browser. Keep the client private key on that device. Obtain the SHA-256 fingerprints from the DER certificates, for example with `Get-FileHash -Algorithm SHA256` on binary .cer files.

```powershell
.\install\Enable-Console.ps1 -Operator (Get-Credential) -Address 100.64.0.42 `
  -DnsName poe.example.ts.net -ServerCertificate $serverSha256 -OperatorCertificate $clientSha256
```

Open the HTTPS address printed by the installer and select the client certificate. The console exports the current run, queue and recent ledger summaries. It can set or clear its own pause, cancel the displayed run, and approve a displayed plan or request changes to it with a note. A plan decision names a plan digest that Poe exported to the operator, so it can only approve plan text the operator was sent. Poe refuses plans that contain hidden, bidi or control characters. The operator has no read access to the publisher credential or raw state. A dashboard resume leaves an administrator pause in effect. Stop the console task to rotate certificates, then rerun the installer with the replacement pins. On an ACL change, stop the task and archive its existing control markers before reconfiguration.

### Inspect a run

Select a run ID in **Runs** to open its coordinator log. Each entry shows when the coordinator entered a phase, so you can see whether an interrupted build reached testing or publication. The protected journal carries these events across a restart. The console snapshot includes up to 16 timestamped events for each of the 50 most recent completed runs. An older run can have an empty log. Each message comes from a fixed list of coordinator events. Repository files, agent transcripts and test output stay out of the drawer.

### Scorecard

The console shows 14 local calendar days through the last coordinator snapshot. Each night includes successful and failed builds, all review runs, and PRs opened by successful new or fix builds. A revision of an existing PR does not count as a new PR. The authenticated endpoint `GET /api/scorecard?days=14` serves the same metrics for up to 366 days.

Build success divides successful builds by successful plus failed builds. Review approval divides approvals by all recorded approve, changes and block decisions, matching the Linux `approve_rate_first_pass` field. Auto-revisions count revision build attempts. Median build time uses recorded durations of successful builds. Empty denominators and missing durations return null.

PRs merged counts distinct observed merges by repository and PR number, dated when the coordinator first observed the merge. This includes merged superseded PRs. Receipts survive subsequent spec revisions and reconciliation retries. On upgrade, a retained done entry supplies its last recorded observation time. Merges already discarded by an older queue cannot be reconstructed. An unreadable queue makes the merge count unavailable.

## Interactive SSH

The optional second listener requires the Windows OpenSSH Server capability and an ordinary local operator account. Give it an option-free ed25519 public key. The script uses a dedicated config, host key, task, Tailscale address and firewall rule. It validates the effective public-key-only configuration before registering the listener. Existing Windows SSH configuration is independent.

```powershell
.\install\Enable-InteractiveSsh.ps1 -Account "$env:COMPUTERNAME\poeoperator" `
  -Address 100.64.0.42 -PublicKeyFile .\operator.pub
```

Compare the displayed host fingerprint at the VM console with the SSH client's first connection. Log in with `ssh -p 2222 poeoperator@100.64.0.42`. Run an interactive CLI under the operator's own login. This shell is independent of unattended author/reviewer sessions. The operator can reconnect for a new shell. It does not provide a persistent terminal multiplexer.

For recovery from a local administrative console, stop the PoeWin-Console or PoeWin-Interactive task, disable its task and its dedicated firewall rule, and repair the certificate, key or address before registering again. For uninstall, stop the long-running optional tasks first. The uninstaller checks ownership and removes its registered tasks and matching firewall rules. Inspect and archive the retained evidence and dedicated host key before discarding the VM.

## Native acceptance

From the operator device check the valid client, a missing certificate, an unrelated client certificate, and an expired certificate. A request from outside the tailnet must fail. Verify that pause and cancel take effect and resume cannot clear an administrator pause. For SSH, verify the pinned key, successful public-key login as the operator, rejection of another user and password-only login, and disabled forwarding. Repeat after sign-out and reboot.

The Windows 11 lifecycle gate has a separate VM drill. Run `tests/Windows11Release.ps1 -Phase Prepare -PreviousPayload <old> -Payload <new>` from an interactive administrator session in a clean disposable VM. Sign out before its one-time fixture trigger. Sign back in afterward and run `-Phase ArmReboot -RestartDisposableVM`. This phase checks session events and explicitly restarts the VM while a fixture child is running. After boot run `-Phase Verify`. It records local evidence of the upgrade/rollback versions, signed-out run ID, interrupted run, two boot times and the successful post-boot run. Keep release-proof.json outside Git.

Enabling the signed-out dashboard verifies password batch logon for the supplied ordinary local operator SID. When required, the installer grants the single `SeBatchLogonRight` to that SID and checks the real Windows logon result. A deny policy stops enrollment. Unused installer-owned grants are removed during cleanup. The optional interactive SSH task runs as SYSTEM and does not grant this right.

The overview shows the next and last run reported by Windows Task Scheduler for Poe-owned tasks. A startup or on-demand task can have no scheduled time. The health check refreshes these times every ten minutes. If an administrator places a one-line UTF-8 reason (up to 200 characters) in the protected hard-pause file, the dashboard displays it separately while the pause is in force.
