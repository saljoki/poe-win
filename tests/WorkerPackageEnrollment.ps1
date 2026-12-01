# Disposable native Pilot helpers. Called only after WindowsPilot checks that
# the account and installed root are both absent.
function Test-PoeFailedFreshEnrollment([string]$Repo) {
    $temp=Join-Path ([IO.Path]::GetTempPath()) ('PoeWin-unlaunchable-'+[guid]::NewGuid())
    [void][IO.Directory]::CreateDirectory($temp)
    try {
        # A local invalid executable makes package setup fail after the installer
        # has created its worker SID/DPAPI material, without running another tool.
        [IO.File]::WriteAllText((Join-Path $temp 'PoeWin.exe'),'invalid disposable Windows executable')
        $failed=$false
        try {& "$Repo\install\Install.ps1" -OnDemand -Payload $temp | Out-Null}
        catch {$failed=$true}
        $state=Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'PoeWin\state'
        $worker=Get-LocalUser -Name PoeWinWorker -ErrorAction Stop
        if (!$failed -or [IO.File]::ReadAllText("$state\installation.id") -cne 'PoeWin-v1' -or
            [IO.File]::ReadAllText("$state\worker.sid") -cne $worker.SID.Value -or
            ![IO.File]::Exists("$state\worker.dpapi") -or ![IO.File]::Exists("$state\worker-package-version")) {
            throw 'Partial first installation did not retain the owned worker and its recovery state.'
        }
        return $worker.SID.Value
    } finally {[IO.Directory]::Delete($temp,$true)}
}

function Test-PoeRecoveredEnrollment([string]$State,[string]$PreviousSid) {
    $actual=Get-LocalUser -Name PoeWinWorker -ErrorAction Stop
    $r=[IO.File]::ReadAllText("$State\worker-package.json") | ConvertFrom-Json
    if($actual.SID.Value -cne $PreviousSid -or $r.WorkerSid -cne $PreviousSid -or $r.Phase -cne 'active') {
        throw 'Installer rerun replaced the worker or failed to activate its package.'
    }
    Write-Output 'PASS failed first installation resumes with the original worker SID and an active package'
}

function Test-PoePackageReplay([string]$State,[string]$StubPayload) {
    Add-Type -AssemblyName System.Security
    $program=Join-Path (Resolve-Path -LiteralPath $StubPayload).ProviderPath 'PoeWin.Tests.exe'
    $clear=[Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes("$State\worker.dpapi"),$null,'LocalMachine')
    try {
        $OutputEncoding=[Text.Encoding]::ASCII
        [Text.Encoding]::UTF8.GetString($clear) | & $program --native-worker-profile
        if($LASTEXITCODE) {throw 'Worker registration and retention replay drill failed.'}
    } finally { [Array]::Clear($clear,0,$clear.Length) }
}
