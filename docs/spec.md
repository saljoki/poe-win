# Windows v1 contract

Poe runs the build/review cycle for one developer on Windows 11 Pro x64 with NTFS. The Windows project owns this contract. The Linux queue, ledger and dashboard contracts are the interoperability reference.

## Pilot

An administrator installs a scheduled fixture build. Task Scheduler can start the trusted supervisor while the developer is signed out. A separate, ordinary local account runs the fixture and its children. Administrators and SYSTEM own the executable, configuration, ledger and account material. Only the workspace is writable by the fixture. The fixture must demonstrate denied access to a protected credential and the ledger. No production agent or publishing credential is needed for the pilot.

The supervisor creates the worker in a kill-on-close Job Object at process creation. Cancellation, timeout and supervisor death terminate descendants. A journal written before launch allows the next supervisor to record an interrupted run once. Serialize state updates and reconstruct the dashboard from durable state. Preserve complete ledger rows across an interrupted append. Use the Linux build record fields, UTC timestamps, local-time run IDs, and fail status for interrupted runs. A local, administrator-readable dashboard shows recent results without a web listener.

## Unattended workflow

Build consumes ready specifications and records branch, tests and draft PR. Independent review records the reviewed head and verdict. Persist publishing intent before external actions and reconcile by repo, branch and head before retry. A spec may opt in to plan approval with `poe-plan: required`. The author first returns a plan without edits. The coordinator stores it under a digest of repo, spec, spec SHA and plan text, and builds nothing until the operator approves that exact digest. A spec change discards the plan and the approval. Requesting changes sends the operator's note and the rejected plan back to the author for a new draft, and is never counted as a failure. Only the latest note and rejected plan are kept, and a backstop of 10 change requests per spec version stops a runaway loop. A failed draft counts against a separate plan-failure limit of 2, so build attempts are not spent on planning. Triage summarizes operator actions. Health runs even while build/review are paused. Keep publishing authority separate from the build identity. Only a Windows-specific authorization design and verification may enable remote controls, interactive sessions or SSH.

The operator may enroll native Antigravity CLI for either overnight role, using the dedicated account’s Google subscription and the Gemini 4 Neon High model. Each role receives project text over stdin. CLI tool use or an incomplete response fails the turn. A CLI or profile that does not match the adapter before the session starts defers the provider and uses no attempt. The ledger and published review identify the enrolled provider. Author and reviewer use different providers unless the operator explicitly allows one provider for both, and that review is not published as independent.

## Release evidence

Exercise clean install, rerun, normal completion, descendant cancellation, abrupt termination, state recovery, protected-file access, upgrade and uninstall on a disposable Windows machine. Prove sign-out and reboot separately on Windows 11 Pro. Pilot a single low-risk repo only after validating native agent compatibility and the publishing boundary. Record fixture results separately from deployment evidence.
