# Private Microsoft Store preview for Windows 11

This is a build and acceptance plan for #189. No private listing, Store-signed package or registered Windows 11 test is available yet. Keep the [ZIP workflow](desktop-package.md) separate. Do not extract an MSIX to install it, add a trusted publisher, disable Smart App Control or relax execution policy.

## Can I use my existing tools?

- **Git for Windows** must be on the PATH visible to a freshly launched app. Poe resolves git.exe before starting it in your selected trusted repository. It disables prompts, optional locks, lazy fetching and network protocols. Existing restrictions on repository layout and filters still apply.
- **PowerShell 7.4 or newer, x64** runs the existing WPF UI. The launcher tries the standard Program Files installation first, then asks Windows for the current stable Microsoft PowerShell Store package. If the engine in Program Files is missing or too old, the launcher checks the Store installation instead. It never searches PATH for PowerShell. The host uses that same shell for capture. A Store signature covers the package. It does not supply individual script signatures for AllSigned or override application control.
- **Local review needs no provider.** The host can record selections of native claude.exe and codex.exe. A command shim, sign-in or a saved path does not qualify a client. The [attended provider gates](desktop-providers.md) remain in force. No live dispatch, login probing during discovery, API fallback or change to the overnight worker. See [review modes](desktop-roundtable.md) for participant requirements.

This is a [packaged classic Windows app](https://learn.microsoft.com/windows/msix/desktop/desktop-to-uwp-behind-the-scenes) with medium integrity. Justify the restricted runFullTrust capability for WPF, selected local Git repositories and child processes. No elevation, services or machine-wide setup. The package directory is read-only. Windows can redirect new AppData files without moving existing files. Sharing the ZIP database could split its SQLite log from the database.

The builder pins the expected Windows package family, including the publisher ID, into the Store host. The host checks its own process identity before any state access. A missing, foreign or unverifiable identity refuses the session. Windows supplies that family's LocalState folder. Inside it, Poe keeps a private PoeDesktop directory for Rooms, the SQLite database and its log, provider enrollment, registry and usage holds. In an unpackaged process the ZIP build continues to use %LOCALAPPDATA%\PoeDesktop. It refuses a packaged caller.

The launcher sets the Windows [desktop app policy](https://learn.microsoft.com/windows/win32/api/processthreadsapi/nf-processthreadsapi-updateprocthreadattribute#remarks) for PowerShell and its descendants. A packaged launch never retries outside the package. Git and any future provider children can therefore see redirected AppData. Before enabling a client under #190, qualify its profile, subscription, sign-in, configuration and usage holds from this packaged process tree. Do not infer them from a successful shell session or ZIP test.

There is no automatic import or sharing. Reinstalling or resetting the Store app can remove history and holds. Do not use either method to clear a hold. Live qualification requires a separate decision on continuity across installations and recovery before either format can be used for real dispatch.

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

Increase the third version field with each submission. The first must be nonzero and the fourth belongs to the Store. Record the revision, version, unsigned MSIX digest and host digest. The builder uses the ZIP build path with the Store family pin, adds the WinExe launcher and Store metadata, runs MakeAppx validation and compares each packed file with its input. It does not install, sign or upload. The Store [re-signs MSIX](https://learn.microsoft.com/windows/apps/publish/publish-your-app/msix/app-package-requirements) after certification, so the build digest identifies only the input.

## Before any submission

1. Obtain independent review and owner authorization for the specific candidate and audience. In Partner Center choose **Private audience** on the first submission, create a known user group containing only the approved personal Microsoft accounts, and verify the audience again before submitting. A hidden public link is still public. [Visibility rules](https://learn.microsoft.com/windows/apps/publish/publish-your-app/msix/visibility-options)
2. Begin the listing with “Requires Git for Windows on PATH and PowerShell 7.4 or newer (x64) from Program Files or Microsoft Store. This preview supports local Git review only.” Explain the disabled agents, private state, removal risks and the capability to reviewers. Supply accurate screenshots, privacy disclosures and offline test instructions for a non-sensitive repository. [Store policies 10.1–10.6](https://learn.microsoft.com/windows/apps/publish/store-policies)
3. Wait for certification. No sideload or developer mode. The approved tester installs through Microsoft Store using the personal account in that group and opens the app from Start. No SDK, admin prompt or manual publisher installation belongs in that flow.

## Evidence still required

The Desktop package job builds a fixture identity, unpacks with MakeAppx and tests the launcher and WPF in a disposable standard account. The unregistered MSIX must refuse production sessions without touching ZIP history. The window can still load Git changes and exercise the separate review doubles. Inert client enrollment and refusal on restart run against the ZIP. The host suite uses simulated identity and folder results with real SQLite files and a killed writer.

When the hosted runner already permits development registration, the job registers a separate disposable copy for the test account. A test script wraps the real window layout check and asks the real host for status over the normal transport. The launcher has to keep both processes in the fixture family without assistance from the test command. The check requires empty history, no agents, a fresh LocalState database and unchanged ZIP history. The job removes the registration afterwards. The wrapper is never packaged. A skipped registration gives no positive launch evidence. The job never enables developer mode or adds a trusted certificate.

The launcher tests exercise PowerShell discovery with supplied package data and query Windows for registered PowerShell. A successful Program Files launch cannot qualify Store PowerShell. Record the two routes separately.

On ordinary Windows 11 x64, record the installed identity, version, OS build and policy results privately. Use the [disposable repository and review walkthrough](desktop-acceptance.md), substituting Store installation and Start for the ZIP steps. Check all three diff scopes, exact outgoing text, client selection without authority, continued refusal and unchanged Git state. With Store PowerShell as the only supported engine, verify Start opens Poe, the production host loads without a disconnect and a new inert selection persists on reopening. Verify the observed package family matches the reserved identity, and inspect Packages\<family>\LocalState\PoeDesktop privately. With the host active, verify rooms.sqlite and any -wal or -shm files are together under Rooms there, and any pre-existing ZIP history is untouched. Repeat after both a Store app update and a PowerShell Store update. A missing or wrong host identity is a failed acceptance check even if the Git window opens. Test removal and reinstall with disposable state. Stop on a trust prompt or policy block. No real code, provider request or credentials belong in this test. Live use needs separate qualification and authorization under #190.
