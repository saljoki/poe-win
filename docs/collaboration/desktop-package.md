# Poe Desktop preview for Windows

Use an ordinary Windows 11 x64 account with PowerShell 7.4 or later and Git for Windows. The package includes the self-contained host, so the operator needs no .NET SDK or separate .NET runtime. The preview supports local Git review. Both attended providers are disabled in the production host.

## Verify and install

Use the verifier from a trusted Poe checkout at the package's full source revision. Obtain the ZIP, its expected SHA-256 and its source revision from the maintainer through a trusted channel. The build also writes a `.sha256` sidecar for comparing with the trusted digest. The digest and source revision identify the candidate you intend to install.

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

The destination must be new, with an existing parent you own under LocalAppData on a local NTFS drive. Keep this directory private to your account. The verifier opens the archive once, checks its SHA-256, validates the manifest revision and exact file names, then checks every file hash before moving the verified files into place. It preserves an archive's Windows download-zone mark. Follow your organization's execution policy if PowerShell refuses the scripts.

## Launch

```powershell
pwsh -NoProfile -STA -File (Join-Path $destination 'Start-PoeDesktop.ps1')
```

Choose a trusted, local Git checkout and follow the [local review walkthrough](desktop.md). Use **Working tree**, **Staged changes** or **Last commit** to load the diff and inspect the exact review brief. To check the installed WPF layout without opening the interactive window, append `-CheckLayout` to the launch command.

## Recovery and removal

- If the archive, manifest or a file fails verification, obtain a fresh copy of the candidate and check it against the trusted digest and revision. The install becomes visible at the destination only after verification succeeds.
- If an installed file disappears or is changed, close Poe Desktop and verify the same candidate into a fresh directory under `$root`. Launch from the fresh directory and remove the damaged copy when finished. For a newer candidate, use its own source revision and directory.
- To remove the preview, close Poe Desktop, then remove the specific installed directory you used. Remove the ZIP and its `.sha256` sidecar if you no longer need the candidate for recovery.

  ```powershell
  Remove-Item -LiteralPath $destination -Recurse
  ```

- Keep `%LOCALAPPDATA%\PoeDesktop\Rooms` if you want to reopen private review history. To erase that history as well, close all Poe Desktop windows and remove that specific directory. This also deletes its retained room data.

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

The bundle contains the WPF layout, the exact list of Desktop scripts, `Poe.Desktop.Host.exe` beside `Start-PoeDesktop.ps1`, and `package.json` with the revision, runtime and SHA-256 of each installed file. The build emits the ZIP and its checksum sidecar. The workflow records the revision, OS, SDK, and ZIP and executable hashes in its run summary. External distribution and live activation require separate authorization.

The `Desktop package` workflow builds the candidate on Windows, then uses a disposable standard account for archive refusal tests, verified installation, WPF layout, the production host's disabled-state response, removal and reinstall. It builds the offline journey host separately and runs it with a disposable Git fixture. Run `pwsh -NoProfile -File tests/Desktop/PackageChecks.ps1` for the offline archive checks alone. This uses placeholder file contents and does not start the host. On Windows run those archive checks unelevated.

For interactive Windows 11 evidence, record the OS build, package revision and ZIP digest after a fresh installation under an ordinary account. Open the preview and load a non-sensitive tracked change in a disposable Git repo. Check that the diff and outgoing brief show the selected change and that Roundtable has no eligible providers. Close the app, relaunch from the same path, and remove or reinstall the candidate using the steps above. Keep interactive evidence separate from the hosted Windows fixture results and obtain separate authorization before any live provider check.
