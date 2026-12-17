# Alpha 0.1 release acceptance

The Windows x64 candidate is for one operator and one machine. `0.1-preview` targets two subscription-authenticated seats, Claude Code and Codex. Full Alpha 0.1 also requires an approved, contained Antigravity seat with verified subscription billing. The ZIP label records the candidate being tested. Release approval requires the evidence below. [Release epic #173](https://github.com/saljoki/poe-win/issues/173)

## Exact baseline

The G0 revision is `f555f73f16f70a5b7038e95d83d140e7c1002413`. Record results against that SHA before comparing them with the candidate. Lock in any failing or missing fixture as a known gap and record the disposition before acceptance.

| Workflow | Required baseline jobs | Evidence |
| --- | --- | --- |
| Windows native pilot | Portable checks and `All` on hosted Windows | [Baseline run](https://github.com/saljoki/poe-win/actions/runs/48998664314) |
| Rooms integration | Linux and Windows hosted matrices, Windows package and seat-boundary jobs | [Baseline run](https://github.com/saljoki/poe-win/actions/runs/48998667173) |
| Ubuntu Rooms runtime drills | Native boundary and two offline guest boots | [Baseline run](https://github.com/saljoki/poe-win/actions/runs/48998669657) |

## Encrypted delivery for the offline preview

The repository owner can use **Rooms integration → Run workflow** with `download_preview` checked, `0.1-preview` selected and a recipient's public certificate. Normal runs never upload. This mode rebuilds the reviewed [04b4f4f candidate](https://github.com/saljoki/poe-win/commit/04b4f4f6777aeaeaefbfdc54366a2891973255e3) from pinned Git objects. It runs the Windows package and installer checks only. The [full test matrix](https://github.com/saljoki/poe-win/actions/runs/49083567132) is separate. This is neither a release nor an enrollment in live services.

**Public repository.** The workflow inputs, certificate and encrypted artifact may be visible to others. Anyone with repository read access can download the ciphertext for seven days and keep copies. Only the CMS envelope is uploaded. The private key stays on the receiving PC. Never supply a PFX, password or private key. Use a fresh dedicated certificate without personal information.

On the disposable Windows 11 Pro VM, run once under your ordinary operator account in Windows PowerShell. Skip this if you already supplied a certificate. Keep the same Windows profile.

```powershell
$c = New-SelfSignedCertificate -Type DocumentEncryptionCert -Subject 'CN=PoePreview' -CertStoreLocation 'Cert:\CurrentUser\My' -KeyAlgorithm RSA -KeyLength 3072 -KeyExportPolicy NonExportable -NotAfter (Get-Date).AddDays(14)
[Convert]::ToBase64String($c.RawData)
```

Send just the public base64 line to the owner for the `recipient_certificate` input. After a successful run download the artifact, extract the outer ZIP and place `PoeWin-preview.p7m` in Downloads. The Actions digest covers the outer download. The helper checks the original inner ZIP and executable against the [Windows reference hashes](https://github.com/saljoki/poe-win/actions/runs/49083567132/job/150983798782) before exposing any extracted files. A certificate alone does not authenticate the sender.

From a clean checkout containing the reviewed delivery helper, use non-elevated PowerShell 7.4+ under the same account. No SDK is required to decrypt, verify or run the packaged program. The separate onboarding preflight and evidence tools need .NET 10 SDK.

```powershell
$ErrorActionPreference = 'Stop'
$pkg = "$HOME\poe-alpha\0.1-preview-04b4f4f6"
$manifest = & .\tests\Poe.Collaboration.Integration.Tests\AlphaReleaseEnvelope.ps1 -Envelope "$HOME\Downloads\PoeWin-preview.p7m" -Destination $pkg
$manifest.revision
$manifest.payloadSha256
```

Stop on any error. Never replace an expected hash or reuse an existing destination. The source for the operator checks is the original 04b4f4f checkout. Follow [onboarding](alpha-onboarding.md) through preflight, B2 and the synthetic D3 profile only in the disposable VM. If the certificate was created on your everyday PC, decrypt there without installing and transfer the verified payload securely to the VM. Reverify its contents on the VM before installation.

## Build and verify the candidate

Use the full merged SHA after the A01–A05 reviews. Run from its matching checkout with PowerShell 7.4 or later and the exact .NET SDK used in CI. Use the same OS, PowerShell and SDK versions when comparing with a hosted rebuild. The packager reads source files directly from the commit's Git objects, restores the Windows dependency graph in locked mode and uses fixed ZIP metadata. `release.json` records the version, source SHA, SDK version and SHA-256 of every bundled file except itself. Keep both the ZIP and its adjacent `.sha256` file for review. Ordinary CI keeps the package in runner temp storage and records its digests in the run summary.

```powershell
$revision = git rev-parse HEAD
$version = '0.1-preview'
$checks = './tests/Poe.Collaboration.Integration.Tests'
$out = Join-Path ([IO.Path]::GetTempPath()) ('poe-alpha-' + [guid]::NewGuid())
& "$checks/AlphaReleasePackageChecks.ps1" -Revision $revision -Version $version `
    -SdkVersion 10.0.115 -OutputDirectory $out
```

This compares the ZIP and executable digests across two builds. The second build uses a separate checkout with tracked, staged and untracked edits, CRLF conversion and a local export rule. The checks also cover incorrect digests, revision, version, SDK, manifest schema and runtime, extra or missing files, and cleanup after refusal. The archive and checksum are in `first/`, with a checked extraction in `verified/`. For an offline build with a populated NuGet cache, provide `-NuGetConfig` pointing at the offline NuGet configuration for both restores.

The two projects whose dependency graph changes with the A02 native seat runtime have separate reviewed .seats.lock.json files. The restore targets select these when the native seat source is present. Both paths enforce locked restore. This selection does not enable providers.

When an integrated change adds or changes a package or project reference, regenerate the Windows locks with the packaging SDK and review their changes before building the merged candidate.

```powershell
$targets = (Resolve-Path "$checks/AlphaReleaseLocks/Restore.targets").ProviderPath
dotnet restore src/PoeWin/PoeWin.csproj -r win-x64 --force-evaluate "-p:CustomAfterMicrosoftCommonTargets=$targets"
```

In the **Rooms integration** workflow, use the **Verified Windows x64 candidate** section of a successful manual run for the reviewed commit. Match the `Source revision` and `Candidate version` to the review record and take the expected digest from the `ZIP SHA-256` line. A pull-request run packages GitHub's test merge commit. For an owner-supplied local build, obtain the expected ZIP digest independently from the reviewed build record. The sidecar travels with the ZIP for convenience. Run the verifier from the matching reviewed checkout in PowerShell 7 before opening the bundle. It checks the ZIP digest, expected revision and version, exact file set and per-file SHA-256 before making the extraction available.

```powershell
$release = & "$checks/AlphaReleaseVerify.ps1" -Archive $archive -Sha256 $expectedSha256 `
    -Revision $expectedRevision -Version $version -Destination $newDirectory
$payloadSha256 = $release.payloadSha256
```

## Offline Windows 11 Pro journey

Use a disposable Windows 11 Pro x64 VM on NTFS, the verified bundle, a compatible previous trusted package and the reviewed onboarding instructions. Record the OS build, exact source SHA, ZIP digest and executable digest. Keep the VM isolated from external provider and publishing services. In elevated x64 Windows PowerShell, use the verified bundle path and the executable digest returned by the verifier.

```powershell
& "$newDirectory/install/Install.ps1" -Payload "$newDirectory/payload" -ExpectedSha256 $payloadSha256 -OnDemand
```

1. Verify Rooms starts disabled on a fresh install and that relaunch leaves the existing configuration and state intact. Verify that a second install preserves the installation identity, worker SID and ledger. Record the Rooms package and native fixture job results for the ordinary account, Task Scheduler, Overnight, Live and WhatsApp. Use the verified package with the local stand-ins to check the expected behavior of those lanes with Rooms disabled.
2. Follow the reviewed onboarding instructions to enable the offline fixture and authenticate the local dashboard. In the normal dashboard create a new non-sensitive Roundtable, select two allowed agents with distinct roles, enter a disposable brief and start the room. Record the operator action, two independent assessments, peer discussion, synthesis and the provenance shown in the transcript. Confirm that a different ordinary account cannot open the protected configuration or database or use the authenticated API.
3. On a fixture with a controllable turn boundary, pause, verify the paused state and no further turn dispatch, add an operator steer and resume. Cancel a second room while it is active. Restart the Rooms host and use the dashboard to reopen both room histories. Confirm the original room IDs, event order, operator text, terminal states and synthesis are retained, with no duplicate claims or turns on restart.
4. Use a clean VM for the Windows lifecycle drill. Stage `Windows11Release.ps1` and `FixtureProcesses.ps1` from the matching checkout in `tests/` beside the verified package's `install/`. Run the three Windows 11 release phases with the verified previous and candidate `payload/` directories. Capture upgrade, rollback, sign-out and reboot results. Also run the Rooms store compatibility drill and use the supported configuration downgrade procedure before opening the retained Rooms data with the approved predecessor. Compare a pre-upgrade room's events, messages and receipts after rollback and re-upgrade. [Windows 11 lifecycle instructions](../../README.md#prove-sign-out-and-reboot-on-windows-11-pro) · [Rooms rollback procedure](release.md)
5. Verify uninstall removes the fixture tasks and accounts and retains the intended state. Record the predecessor SHA, configuration used for rollback, and any recovery required before re-enabling the candidate.

The packaged Rooms job proves single-file hosting, Windows SQLite, private configuration, ordinary-account refusal and the startup synthetic exercise. The hosted native workflow with `All` uses the verified archive's installer and payload for the legacy fixtures. The Windows and Linux Rooms matrices also exercise the cross-version store. The dashboard journey above checks operator-created durable rooms through the installed application. Keep each result tied to the path it exercised.

## Candidate checklist

Copy these rows into the review record. Set each status to **Pass**, **Fail** or **Not run** and attach the relevant run URL or sanitized evidence. Record a reason and owner decision for every failed, blocked or deferred item. Preserve provider transcripts, account material and machine-specific evidence in the approved private location. Only link sanitized evidence in issues or PRs.

| Gate | Required evidence | Candidate status |
| --- | --- | --- |
| G1 | Exact merged candidate jobs for Windows native `All`, Rooms matrices/package/seats and Ubuntu native/two-boot all pass | Not run |
| G1 | Two independent builds yield identical archive and executable SHA-256 and verified extraction | Not run |
| G1 | Normal install, default-off paths, ordinary account restrictions, dashboard-created room, controls, restart and durable history | Not run |
| G1/G4 | Windows 11 Pro sign-out, reboot, upgrade, rollback and uninstall with previous and candidate SHA and store evidence | Not run |
| G2 | Owner-authorized signed-in Claude Code and Codex pilot, ordinary accounts, sign-out/reboot and containment, sanitized usage and no paid fallback | Not run |
| G3 | Two approved native seats complete a dashboard-created room with independent assessments, discussion, synthesis, controls and retained history | Not run |
| G3 | Separately approved Antigravity pin, enrollment, containment, quota and no-paid-fallback evidence, then a real third seat in the room | Not run |
| G4 | Independent reviewer validates the exact candidate head, package digest, negative checks and operator journey, including re-review after any fix | Not run |
| G4 | Owner accepts exact SHA, version, known limits and any preview deferral, then explicitly approves release | Not run |

The owner runs the signed-in pilot after verifying the reviewed client pins, provider permission boundaries and subscription-only use. Record the entitlement and fallback checks, sanitized before-and-after quota, any limits hit, and containment evidence per enrolled seat. Stop on a missing approval, unsafe configuration, failed containment, or unverified billing. If the third seat cannot pass, record the blocker and the owner's explicit decision on a two-provider preview. [#63](https://github.com/saljoki/poe-win/issues/63) · [#64](https://github.com/saljoki/poe-win/issues/64)

## Release notes and limits

The intended release supports non-sensitive local Roundtable rooms and explicit operator-provided context. Confirm the delivered providers, modes, controls and room recovery on the candidate SHA before including them in release notes. Debate requires its own integrated verification. Tool writes, arbitrary shell, paid fallback, production data, cross-room recall, concurrent rooms and remote workers are outside the release scope. Existing Overnight, Live and chat use their existing configurations.

At the initial A06 checkout, the existing startup synthetic exercise and the legacy two-seat pilot are available for fixture tests. Integrated dashboard acceptance depends on reviewed A01–A05 merges. Real account eligibility, usage and containment, the three-provider gate and Windows 11 Pro restart evidence require separate execution. Record any remaining blocker and the approved preview scope with the final release notes. [A06 #179](https://github.com/saljoki/poe-win/issues/179)
