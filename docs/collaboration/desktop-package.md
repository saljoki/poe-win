# Poe Desktop preview for Windows

Use an ordinary Windows 11 x64 account with PowerShell 7.4 or later and Git for Windows. The package includes the self-contained host, so the operator needs no .NET SDK or separate .NET runtime. The preview supports local Git review. Provider seats start disabled. The account can review local Git changes before enrolling a provider.

The [private Store preview](desktop-store.md) has a separate MSIX build and acceptance plan. The download instructions below apply only to the ZIP.

## Install a signed download

The signed delivery candidate consists of a revisioned PowerShell installer and its matching ZIP. Use PowerShell 7.4 or later and Git for Windows in an ordinary user account. The installer has the package verifier built in, and the ZIP includes the .NET runtime. The publisher must first arrange for the workstation to trust its code-signing certificate and add it to Trusted Publishers.

Keep the installer and ZIP together. Get the exact full revision, the SHA-256 of **each download**, and the signing certificate's SHA-256 through a trusted maintainer channel independent of the downloads. Verify the files in PowerShell 7 before executing the installer. The files' names and bundled checksum sidecars are for reference.

```powershell
$download = 'C:\path\to\downloads'
$revision = Read-Host 'Expected full source revision'
$installerSha256 = Read-Host 'Expected installer SHA-256'
$sha256 = Read-Host 'Expected ZIP SHA-256'
$publisherSha256 = Read-Host 'Expected publisher certificate SHA-256'
if ($revision -cnotmatch '\A[0-9a-f]{40}\z' -or
    @($installerSha256, $sha256, $publisherSha256).Where({ $_ -notmatch '\A[0-9a-f]{64}\z' }).Count) {
    throw 'Check the revision and the three SHA-256 values with the maintainer.'
}

$installer = Join-Path $download "Install-PoeDesktop-preview-win-x64-$revision.ps1"
$archive = Join-Path $download "PoeDesktop-preview-win-x64-$revision.zip"
if ((Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash -ine $installerSha256 -or
    (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ine $sha256) {
    throw 'A download does not match the expected SHA-256.'
}

$signature = Get-AuthenticodeSignature -LiteralPath $installer
if ($signature.Status -ne 'Valid' -or !$signature.SignerCertificate) {
    throw 'Windows does not trust the installer signature. Contact the maintainer.'
}
$actualPublisher = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($signature.SignerCertificate.RawData))
if ($actualPublisher -ine $publisherSha256) { throw 'The installer publisher differs from the maintainer pin.' }
$trust = @{}
foreach ($name in 'TrustedPublisher', 'Disallowed') {
    $store = [Security.Cryptography.X509Certificates.X509Store]::new($name, 'CurrentUser')
    try {
        $store.Open('ReadOnly')
        $trust[$name] = [bool]@($store.Certificates | Where-Object {
            [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($_.RawData)) -ieq $publisherSha256
        }).Count
    } finally { $store.Dispose() }
}
if (!$trust.TrustedPublisher -or $trust.Disallowed) { throw 'Ask your organization to review installer publisher trust.' }
```

Run the verified installer in the same window.

```powershell
$installation = & $installer
$destination = $installation.Destination
```

It checks the matching ZIP against the revision and SHA-256 embedded at build time, checks the publisher and contents of the package, and preserves the download mark on the installed files. It installs into the current account's `PoeDesktopPackages\<revision>` directory under LocalAppData and creates a Start Menu entry named **Poe Desktop preview** followed by the first 12 characters of the revision. Open that entry to launch the preview. If the ZIP resides elsewhere, pass its full path with `-Archive`.

If you use the PowerShell MSIX package, run the installer in the stable release of PowerShell. The Poe shortcut uses a Windows app execution alias that follows PowerShell updates. If the installer reports that the alias is unavailable, enable PowerShell under **Settings → Apps → Advanced app settings → App execution aliases** and retry.

The owner needs to approve publisher trust and distribution before a signed download is available. If Windows reports a signature or policy block, stop and contact the maintainer. Each preview has its own Start Menu entry and install folder. There is no elevation prompt or machine-wide install.

## Verify and install

For a local fixture or engineering checkout, use the verifier from a trusted Poe checkout at the package's full source revision. Obtain the ZIP, its expected SHA-256 and its source revision from the maintainer through a trusted channel. The build also writes a `.sha256` sidecar for comparing with the trusted digest. The digest and source revision identify the candidate you intend to install.

In an unelevated PowerShell 7 window, run the following from the trusted checkout. Replace `C:\path\to\candidate.zip` with your ZIP path.

```powershell
$archive = 'C:\path\to\candidate.zip'
$sha256 = Read-Host 'Expected ZIP SHA-256'
$revision = Read-Host 'Expected full source revision'
$root = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'PoeDesktopPackages'
New-Item -Path $root -ItemType Directory -Force | Out-Null
$destination = Join-Path $root $revision
./tools/Desktop/Install-PoeDesktopPackage.ps1 -Archive $archive -Sha256 $sha256 `
    -Revision $revision -Destination $destination
```

The destination must be new, with an existing parent you own under LocalAppData on a local NTFS drive. Keep this directory private to your account. The verifier opens the archive once, checks its SHA-256, validates the manifest revision and exact file names, then checks every file hash before moving the verified files into place. It copies the archive's Windows download-zone mark to every installed file.

## Downloaded candidates (acceptance open)

PowerShell 7 on Windows uses the `RemoteSigned` execution policy by default. A ZIP saved from a browser, mail or Teams carries an Internet-zone mark, and the verifier keeps that mark on the installed files. PowerShell therefore treats the scripts as downloaded and refuses any that lack a signature this machine trusts. The current candidate is unsigned, so the launch stops with `Start-PoeDesktop.ps1 cannot be loaded ... is not digitally signed`. The `Desktop package` workflow confirms this under a standard account for the launch, for every installed script and for `Capture.ps1` started by the host. It also confirms that an install without the mark works under the same policy.

Do not unblock the files, remove the mark or relax the policy, for example with `Unblock-File` or `-ExecutionPolicy Bypass`. Stop and tell the maintainer. Downloaded-launch acceptance stays open until signed delivery is approved.

## Signed delivery (prepared, not approved)

The builder can sign the detached installer, the nine packaged scripts and the host with a code-signing certificate that the person building supplies. It adds a UTF-8 byte order mark to each script first, so PowerShell checks the signature against the same text, and computes the manifest digests after signing. It returns `SignerSha256`, the SHA-256 of the signing certificate. No certificate or key is kept in the repository or CI.

```powershell
./tools/Desktop/New-PoeDesktopPackage.ps1 -Revision $revision -OutputDirectory $output `
    -SigningCertificate (Get-Item 'Cert:\CurrentUser\My\<certificate thumbprint>')
```

For the trusted checkout workflow, the operator adds `-SignerSha256` to the install command, with the expected certificate SHA-256 from the same trusted channel as the ZIP digest. The verifier refuses the package unless every script and the host are signed, unchanged since signing, signed by exactly that certificate and valid on this machine, and unless the publisher is in Trusted Publishers for the account. `Desktop.xaml` and `package.json` cannot carry a signature; the manifest digests cover them.

```powershell
./tools/Desktop/Install-PoeDesktopPackage.ps1 -Archive $archive -Sha256 $sha256 `
    -Revision $revision -Destination $destination -SignerSha256 $signerSha256
```

The workflow signs a separate candidate with a throwaway certificate that exists only in the job's `CurrentUser\My` store and is deleted afterwards. It never enters Root or Trusted Publishers. The drill checks the signature on the detached installer and exercises its refusal of the untrusted publisher. It shows that the signed host and scripts run from an unmarked install, and that the verifier refuses the untrusted signer, an unsigned candidate, a script changed after signing and a script from another signer. `RemoteSigned` refuses the marked, throwaway-signed launch because the root is not trusted, not because a script changed. Acceptance of a trusted signer is covered only by the verifier's recorded-signature tests, because showing it would mean installing a trust root.

Owner decision needed before downloaded-launch acceptance:

1. **Publisher certificate.** Choose the source and custody: a public code-signing certificate or managed signing service, or an internal enterprise certificate authority. Smart App Control recognises only signatures that chain to the Microsoft Trusted Root Program, so an internal certificate would not help there. Decide who holds the key, where signing runs, and which timestamp authority keeps signatures valid after the certificate expires. The builder does not timestamp yet.
2. **Trust on operator machines.** Each machine must chain the certificate to a trusted root and list the publisher certificate in Trusted Publishers, normally through Group Policy or device management. This changes machine security policy, so it is a decision for the organisation's administrators. Poe never installs trust roots or publishers.
3. **Release pins.** Provide the expected certificate, installer and ZIP SHA-256 values with each full revision through a trusted channel independent of the downloads.

## Launch

```powershell
pwsh -NoProfile -STA -File (Join-Path $destination 'Start-PoeDesktop.ps1')
```

If PowerShell refuses the script, see [Downloaded candidates](#downloaded-candidates-acceptance-open). Choose a trusted, local Git checkout and follow the local review walkthrough. [Poe Desktop](desktop.md) Use **Working tree**, **Staged changes** or **Last commit** to load the diff and inspect the exact review brief. To check the installed WPF layout without opening the interactive window, append `-CheckLayout` to the launch command.

## Recovery and removal

For a signed download, close Poe Desktop and wait for the host to exit using the process check below. Run the verification steps from [Install a signed download](#install-a-signed-download) again, then invoke the verified installer with `-Remove`. This removes that revision's files and Start Menu entry. You can then reinstall the same revision or leave it removed.

```powershell
& $installer -Remove
```

Until the builder timestamps signatures, the certificate's expiry can prevent the signed installer from running with `-Remove`. To remove that preview manually, close all Poe Desktop windows and wait until `Poe.Desktop.Host.exe` disappears from the **Details** tab in Task Manager. In File Explorer, open `%LOCALAPPDATA%\PoeDesktopPackages` and delete the folder named by the full revision you verified at installation. Then open `shell:programs` in File Explorer and delete the **Poe Desktop preview** shortcut whose suffix matches the first 12 characters of that same revision.

For the checkout workflow, use the removal steps below.

- If the archive, manifest or a file fails verification, obtain a fresh copy of the candidate and check it against the trusted digest and revision. The install becomes visible at the destination only after verification succeeds.
- If an installed file disappears or is changed, close Poe Desktop and verify the same candidate into a fresh directory under `$root`. Launch from the fresh directory and remove the damaged copy when finished. For a newer candidate, use its own source revision and directory.
- To remove the preview, close Poe Desktop and wait until its `Poe.Desktop.Host` process has exited. After the window closes, the host can keep running briefly while a review turn settles, and Windows will not remove a running executable. Check with the first command below: it prints nothing once the host has exited. Then remove the specific installed directory you used. Remove the ZIP and its `.sha256` sidecar if you no longer need the candidate for recovery.

  ```powershell
  Get-Process -Name 'Poe.Desktop.Host' -ErrorAction SilentlyContinue |
      Where-Object { $_.Path -and $_.Path.StartsWith("$destination\", [StringComparison]::OrdinalIgnoreCase) }
  Remove-Item -LiteralPath $destination -Recurse
  ```

- Keep `%LOCALAPPDATA%\PoeDesktop\Rooms` if you want to reopen private review history. To erase that history as well, close all Poe Desktop windows, wait until no `Poe.Desktop.Host` process remains, and remove that specific directory. A running host holds `desktop-host.lock` and `rooms.lock` in it, so Windows refuses the removal until the host has exited. Removing the directory also deletes both lock files and the retained room data.

  ```powershell
  $rooms = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'PoeDesktop\Rooms'
  Remove-Item -LiteralPath $rooms -Recurse
  ```

## Build and verify a candidate

From a fresh, clean checkout, use PowerShell 7.4 or later and .NET SDK 10.0.115 on the build machine. Choose a new output directory outside the checkout.

```powershell
$revision = git rev-parse HEAD
./tools/Desktop/New-PoeDesktopPackage.ps1 -Revision $revision `
    -OutputDirectory (Join-Path ([IO.Path]::GetTempPath()) "poe-desktop-$revision")
```

The bundle contains the WPF layout, the exact list of Desktop scripts, `Poe.Desktop.Host.exe` beside `Start-PoeDesktop.ps1`, and `package.json` with the revision, runtime and SHA-256 of each installed file. The build emits the ZIP, detached installer and their checksum sidecars. The installer binds the final ZIP SHA-256, full revision and signer to the shared verifier. Signing requires Windows and is optional for archive fixtures; see [Signed delivery](#signed-delivery-prepared-not-approved). The workflow records the revision, OS, SDK, and installer, ZIP and executable hashes in its run summary. External distribution and live activation require separate authorization.

The `Desktop package` workflow builds the candidate on Windows, then uses a disposable standard account with the `RemoteSigned` client policy for archive refusal tests, verified installation, an inventory with no test binaries, the documented launch with the WPF layout check, `Capture.ps1` as the host's child, the production host's refusal of fixture arguments before first use, its disabled-state response, removal and reinstall. It also checks that the per-user install registers the intended shortcut and removes it, and that the detached installer refuses an untrusted publisher. It repeats the launch and child checks for a copy of the candidate marked as downloaded, and runs the signing checks above. It builds the offline journey host separately and runs it with a disposable Git fixture. It then drives the installed window's own controls with a disposable Git change, without showing the window: first through the installed transport to the production host, then, with only the send function replaced, to the offline fixture host and its stand-ins. Run `pwsh -NoProfile -File tests/Desktop/PackageChecks.ps1` for the offline archive checks alone. This uses placeholder file contents and does not start the host. On Windows run those archive checks unelevated.

For interactive Windows 11 evidence, follow the step-by-step [Windows 11 acceptance walkthrough](desktop-acceptance.md). It uses the commands in this guide, adds an offline diagnostic summary, and lists which results come from hosted CI, from your machine and from real subscriptions. Record the OS build, package revision and ZIP digest after a fresh installation under an ordinary account. Also record:

- whether the ZIP carried a download mark (`Get-Item -LiteralPath $archive -Stream Zone.Identifier`) and the output of `Get-ExecutionPolicy -List`;
- the Smart App Control state from Windows Security, under App & browser control (On, Evaluation or Off). With it on, Windows may block the unsigned host or a script; note any block message and whether Roundtable could start the host.

Open the preview and load a non-sensitive tracked change in a disposable Git repo. Check that the diff and outgoing brief show the selected change and that Roundtable has no eligible providers. Close the app, relaunch from the same path, and remove or reinstall the candidate using the steps above. Keep interactive evidence separate from the hosted Windows fixture results and obtain separate authorization before any live provider check.
