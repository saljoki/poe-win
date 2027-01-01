# Poe Desktop 0.1-preview · Windows 11 x64

## Release status

Integration candidate for #189. No public release or signed download is available yet. Do not install the unsigned CI build on an everyday PC. A passing hosted drill does not establish trust on a Windows 11 device.

### Using the signed preview when available

1. Use a standard account with Git for Windows and PowerShell 7.4 or newer. The .NET host is included. No SDK or source checkout is needed.
2. Save the matching ZIP and installer together. Follow [Verify the signed download](desktop-package.md#install-a-signed-download) with the maintainer's independently supplied pins. Stop if Windows blocks it or the publisher is unknown. Do not change security settings.
3. Open **Poe Desktop preview** from Start. Choose a disposable local Git repository, select **Staged**, **Working tree** or **Last commit**, and load the changes. Inspect the files, hunks and full brief. Untracked files are excluded.
4. Open **Roundtable**. Use **Locate Claude** or **Locate Codex** to select the installed executable. Close and reopen Poe to see the eligibility decision. This saves only a local path. Poe does not sign in, ask for a token or give either client access to your repository.
5. In a separately authorized build, select one or two eligible reviewers and review the outgoing text, recipients, sharing and limits. Approve that preview, then start. With two, expect independent assessments before peer replies and a synthesis with outstanding disagreements. With one, expect an assessment and a final review by the same reviewer, with [no independent second opinion](desktop-roundtable.md#a-review-with-one-participant). After closing and reopening, open **History**. Do not retry an uncertain turn.
6. To uninstall, close Poe and run the same verified installer with `-Remove`. If the signing certificate has expired, follow the manual removal steps. History, provider settings and usage holds stay private under `%LOCALAPPDATA%\PoeDesktop`. Never delete holds to resume work. [Recovery and removal](desktop-package.md#recovery-and-removal)

In this candidate, step 5 is exercised by separate offline stand-ins only. Live execution is disabled. The provider contract requires both an authorized, qualified client and a verified no-overage subscription. Codex still lacks a supported, tool-free Windows capture and an enforceable no-credit boundary. See [qualification evidence](desktop-providers.md). No API fallback.

## What changed

- The verifier travels in a detached installer pinned to one ZIP, revision and publisher. Each version has its own per-user folder and Start Menu shortcut.
- The installed host reads private enrollments through the attended provider runtime. After reopening Poe, Locate can correct an unapproved path. It cannot replace an owner decision or grant terms or billing approval. Reopening history needs no reviewer.
- The host checks the active claim, approved snapshot, account, roster, holds and deadline before each approval. Changed inputs require fresh review. After an uncertain result the reviewer stays held, also across a restart, [until you release it](desktop-roundtable.md#closing-reopening-and-held-reviewers).

## Signing and distribution decision

For the current preview, use an existing organization-managed publisher only where the workstation already trusts it. The signed installer, scripts and host must all verify. Record the certificate fingerprint, signing time and expiry. The current signer uses a Windows certificate with an accessible signing key and does not timestamp. Rebuild before expiry. Keep keys outside the repository and hosted PR jobs.

[Microsoft's signing comparison](https://learn.microsoft.com/windows/apps/package-and-deploy/code-signing-options) lists public CA signing and [Azure Artifact Signing](https://learn.microsoft.com/azure/artifact-signing/overview). Public certificate trust alone does not establish Trusted Publishers membership or SmartScreen reputation. Azure also requires supported identity verification and a compatible signing backend. A Store-signed MSIX would need separate packaging, policy review and certification. It is a possible consumer channel, not the tested delivery format.

If no existing trust path is available, stop at offline verification. Do not install roots, add publishers, remove download marks or relax [PowerShell policy](https://learn.microsoft.com/powershell/module/microsoft.powershell.core/about/about_execution_policies) or [Smart App Control](https://learn.microsoft.com/windows/apps/develop/smart-app-control/overview).

## Evidence and remaining gates

The Desktop package job prints revision, SDK, OS and SHA-256 for the ZIP, installer and host. It verifies the unsigned payload and separate untrusted-signature refusals on disposable Windows Server 2025. These hashes identify only that build. Signed bytes require new checksums, independent verification and an ordinary-user [Windows 11 acceptance run](desktop-acceptance.md). Retain the exact installer and archive for removal and reinstall. No live test before provider qualification and explicit authorization. Do not distribute a credential, repository sample or private history with the evidence.
