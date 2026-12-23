# Private Microsoft Store preview for Windows 11

This is a build and acceptance plan for #189. No private listing, Store-signed package or registered Windows 11 test is available yet. Keep the [ZIP workflow](desktop-package.md) separate. Do not extract an MSIX to install it, add a trusted publisher, disable Smart App Control or relax execution policy.

## Can I use my existing tools?

- **Git for Windows** must be on the PATH visible to a freshly launched app. Poe resolves git.exe before starting it in your selected trusted repository. It disables prompts, optional locks, lazy fetching and network protocols. Existing restrictions on repository layout and filters still apply.
- **PowerShell 7.4 or newer, x64** runs the existing WPF UI. The launcher tries the standard Program Files installation first, then asks Windows for the current stable Microsoft PowerShell Store package. It never searches PATH for PowerShell. An older Program Files copy can therefore block startup. The host uses that same shell for capture. A Store signature covers the package. It does not supply individual script signatures for AllSigned or override application control.
- **Local review needs no provider.** The host can record selections of native claude.exe and codex.exe. A command shim, sign-in or a saved path does not qualify a client. The [attended provider gates](desktop-providers.md) remain in force. No live dispatch, login probing during discovery, API fallback or change to the overnight worker. A Roundtable still needs two eligible providers.

This is a [packaged classic Windows app](https://learn.microsoft.com/windows/msix/desktop/desktop-to-uwp-behind-the-scenes) with medium integrity. Justify the restricted runFullTrust capability for WPF, selected local Git repositories and child processes. No elevation, services or machine-wide setup. The package directory is read-only. Windows can redirect AppData, including state held by child processes. Do not assume the ZIP install shares history, provider records or usage holds with this package. Do not alternate installations for live work. Test those boundaries before qualifying any live provider. Removing or resetting the Store app can delete its private state.

## Maintainer build

On Windows x64 with the Windows SDK, .NET SDK 10.0.115 and PowerShell 7.4 or later, start from a clean checkout. In Partner Center reserve a distinctive name and copy the three values from [Product identity](https://learn.microsoft.com/windows/apps/publish/view-app-identity-details). Use the exact reserved display name. Keep personal details and tester addresses out of Git and CI.

```powershell
$ErrorActionPreference = 'Stop'
$build = @{
    Revision = git rev-parse HEAD
    OutputDirectory = Join-Path $env:TEMP ('poe-store-' + [guid]::NewGuid())
    Name = Read-Host 'Package/Identity/Name'
    Publisher = Read-Host 'Package/Identity/Publisher'
    PublisherDisplayName = Read-Host 'Package/Properties/PublisherDisplayName'
    DisplayName = Read-Host 'Reserved app name'
    Version = '1.0.1.0'
}
$candidate = ./tools/Desktop/New-PoeDesktopMsix.ps1 @build
$candidate
```

Increase the third version field with each submission. The first must be nonzero and the fourth belongs to the Store. Record the revision, version, unsigned MSIX digest and host digest. The builder uses the same fresh production payload as the ZIP, adds a fixed WinExe launcher and Store metadata, runs MakeAppx validation and compares each packed file with its input. It does not install, sign or upload. The Store [re-signs MSIX](https://learn.microsoft.com/windows/apps/publish/publish-your-app/msix/app-package-requirements) after certification, so the build digest identifies only the input.

## Before any submission

1. Obtain independent review and owner authorization for the specific candidate and audience. In Partner Center choose **Private audience** on the first submission, create a known user group containing only the approved personal Microsoft accounts, and verify the audience again before submitting. A hidden public link is still public. [Visibility rules](https://learn.microsoft.com/windows/apps/publish/publish-your-app/msix/visibility-options)
2. Begin the listing with “Requires Git for Windows on PATH and PowerShell 7.4 or newer (x64) from Program Files or Microsoft Store. This preview supports local Git review only.” Explain the disabled agents, private state, removal risks and the capability to reviewers. Supply accurate screenshots, privacy disclosures and offline test instructions for a non-sensitive repository. [Store policies 10.1–10.6](https://learn.microsoft.com/windows/apps/publish/store-policies)
3. Wait for certification. No sideload or developer mode. The approved tester installs through Microsoft Store using the personal account in that group and opens the app from Start. No SDK, admin prompt or manual publisher installation belongs in that flow.

## Evidence still required

The Desktop package job builds a fixture identity, unpacks with MakeAppx and tests the launcher and WPF in a disposable standard account. The normal Git path, inert enrollment, refusal on restart and separate review doubles run from that layout. This cannot prove registered activation, file virtualization, Store approval or compatibility with device policy.

On ordinary Windows 11 x64, record the installed identity, version, OS build and policy results privately. Use the [disposable repository and review walkthrough](desktop-acceptance.md), substituting Store installation and Start for the ZIP steps. Check all three diff scopes, exact outgoing text, client selection without authority, continued refusal and unchanged Git state. Close, reopen and check state again after a Store app update and a PowerShell Store update. Test removal and reinstall with disposable state. Stop on a trust prompt or policy block. No real code, provider request or credentials belong in this test. Live use needs separate qualification and authorization under #190.
