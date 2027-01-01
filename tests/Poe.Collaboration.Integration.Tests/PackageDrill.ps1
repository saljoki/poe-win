[CmdletBinding()]
param([Parameter(Mandatory)][string]$Payload)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (!$IsWindows -or $env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw 'This drill requires a disposable GitHub-hosted Windows runner.'
}
. (Join-Path $PSScriptRoot 'PackageDrill.Alpha.ps1')
$root = Join-Path $env:ProgramFiles 'PoeWin'
if (Test-Path -LiteralPath $root) { throw 'The fixture requires an empty machine.' }
$isolated = Join-Path $env:RUNNER_TEMP ([guid]::NewGuid().ToString('N'))
$certs = @()
$http = $null
$process = $null
$createdRoot = $false
$fixtureUser = $null
try {
    $null = New-Item -ItemType Directory -Path $isolated
    $exe = Join-Path $isolated 'PoeWin.exe'
    Copy-Item -LiteralPath (Join-Path $Payload 'PoeWin.exe') -Destination $exe
    $usage = & $exe rooms-memory provision extra 2>&1
    if ($LASTEXITCODE -ne 2 -or "$usage" -notmatch 'Usage: PoeWin rooms-memory provision' -or (Test-Path $root)) {
        throw 'Unexpected arguments must refuse before memory provisioning.'
    }
    Write-Host 'PASS rooms-memory provision rejects extra arguments before accessing Rooms state'
    $usage = & $exe rooms-provider grok record-sha256 2>&1
    if ($LASTEXITCODE -ne 2 -or "$usage" -notmatch 'Usage: PoeWin rooms-provider grok' -or (Test-Path $root)) { throw 'The rooms-provider command did not reject missing arguments safely.' }
    $usage = & $exe rooms-channel store telegram extra 2>&1
    if ($LASTEXITCODE -ne 2 -or "$usage" -notmatch 'Usage: PoeWin rooms-channel status' -or (Test-Path $root)) {
        throw 'The rooms-channel command did not reject extra arguments safely.'
    }
    Write-Host 'PASS rooms-channel rejects extra arguments before accessing Rooms state'
    $refused = & $exe rooms-channel approve telegram pilot 2 2>&1
    if ($LASTEXITCODE -ne 1 -or "$refused" -notmatch 'redirected input or output is refused' -or (Test-Path $root)) {
        throw 'A message approval did not refuse redirected output.'
    }
    Write-Host 'PASS rooms-channel approves no message when its output is redirected'
    $disabled = & $exe rooms
    if ($LASTEXITCODE -ne 0 -or $disabled -ne 'Rooms pilot disabled.' -or (Test-Path $root)) {
        throw 'Feature-off package changed state or failed.'
    }
    $null = New-Item -ItemType Directory -Path $root
    $createdRoot = $true
    $rooms = (New-Item -ItemType Directory -Path (Join-Path $root 'rooms')).FullName
    $data = (New-Item -ItemType Directory -Path (Join-Path $rooms 'data')).FullName
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    foreach ($directory in @($rooms, $data)) {
        & icacls $directory /inheritance:r /grant:r ("*{0}:(OI)(CI)F" -f $sid)
        if ($LASTEXITCODE -ne 0) { throw 'Fixture ACL creation failed.' }
    }
    $server = New-SelfSignedCertificate -Type Custom -Subject 'CN=Poe Rooms test server' -KeyUsage DigitalSignature -TextExtension @('2.5.29.17={text}IPAddress=127.0.0.1','2.5.29.37={text}1.3.6.1.5.5.7.3.1') -CertStoreLocation Cert:\CurrentUser\My
    $certs += $server
    $client = New-SelfSignedCertificate -Type Custom -Subject 'CN=Poe offline rooms fixture' -KeyUsage DigitalSignature -TextExtension '2.5.29.37={text}1.3.6.1.5.5.7.3.2' -CertStoreLocation Cert:\CurrentUser\My
    $certs += $client
    $reserve = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    try { $reserve.Start(); $port = $reserve.LocalEndpoint.Port } finally { $reserve.Stop() }
    @{ Enabled=$true; Port=$port; ServerCertificate=$server.GetCertHashString('SHA256'); OperatorCertificate=$client.GetCertHashString('SHA256') } |
        ConvertTo-Json | Set-Content -Encoding utf8NoBOM -LiteralPath (Join-Path $rooms 'pilot.json')
    $configFile = Join-Path $rooms 'pilot.json'
    $privateAcl = Get-Acl -LiteralPath $configFile
    $sharedProbe = $null
    try {
        # A valid config shared with standard users must be refused before opening the database or listener.
        & icacls $configFile /grant '*S-1-5-32-545:R'
        if ($LASTEXITCODE) { throw 'Could not grant fixture config read access.' }
        $refusalLog = Join-Path $isolated 'shared-config.stderr'
        $sharedProbe = Start-Process -FilePath $exe -ArgumentList 'rooms' -WorkingDirectory $isolated -PassThru -RedirectStandardError $refusalLog
        if (!$sharedProbe.WaitForExit(15000)) { throw 'Packaged Rooms host accepted a shared configuration.' }
        if ($sharedProbe.ExitCode -ne 1 -or
            !([IO.File]::ReadAllText($refusalLog).Contains('Rooms configuration requires a private owner and DACL.')) -or
            (Test-Path -LiteralPath (Join-Path $data 'rooms.sqlite'))) {
            throw 'Shared config refusal did not stop before database initialization.'
        }
        Write-Host 'PASS packaged host refuses readable shared config before opening the database'
    } finally {
        if ($sharedProbe) {
            if (!$sharedProbe.HasExited) { $sharedProbe.Kill($true); $sharedProbe.WaitForExit() }
            $sharedProbe.Dispose()
        }
        Set-Acl -LiteralPath $configFile -AclObject $privateAcl
    }
    $handler = [Net.Http.SocketsHttpHandler]::new()
    $handler.UseProxy = $false
    $handler.SslOptions.ClientCertificates = [Security.Cryptography.X509Certificates.X509CertificateCollection]::new()
    $null = $handler.SslOptions.ClientCertificates.Add($client)
    $trust = [Security.Cryptography.X509Certificates.X509ChainPolicy]::new()
    $trust.TrustMode = 'CustomRootTrust'
    $trust.RevocationMode = 'NoCheck'
    $null = $trust.CustomTrustStore.Add($server)
    $handler.SslOptions.CertificateChainPolicy = $trust
    $http = [Net.Http.HttpClient]::new($handler)
    $http.Timeout = [TimeSpan]::FromSeconds(3)
    $hostLog = Join-Path $isolated 'host.stdout'
    $process = Start-Process -FilePath $exe -ArgumentList 'rooms' -WorkingDirectory $isolated -PassThru -RedirectStandardOutput $hostLog
    $until = [DateTime]::UtcNow.AddSeconds(45)
    $response = $null
    do {
        if ($process.HasExited) { throw "Packaged host exited with $($process.ExitCode)." }
        try {
            # The generated loopback server must pass normal Windows trust and IP name validation.
            $response = $http.GetStringAsync("https://127.0.0.1:$port/api/v1/collaboration/agents").GetAwaiter().GetResult() | ConvertFrom-Json
        } catch { Start-Sleep -Milliseconds 200 }
    } until ($response -or [DateTime]::UtcNow -ge $until)
    if (!$response -or $response.data.items.Count -ne 2 -or !(Test-Path -LiteralPath (Join-Path $data 'rooms.sqlite'))) {
        throw 'The isolated executable did not serve two fixtures from the Rooms store.'
    }
    # An ordinary Windows principal must also be refused by the actual packaged C06 routes.
    $password = ConvertTo-SecureString ('aA7!' + [guid]::NewGuid().ToString('N')) -AsPlainText -Force
    $fixtureUser = New-LocalUser -Name ('rooms' + [guid]::NewGuid().ToString('N').Substring(0, 10)) -Password $password
    $diagnostic = Join-Path $root 'rooms-probe-status.txt'
    [IO.File]::WriteAllText($diagnostic, 'pending')
    & icacls $diagnostic /grant:r ("*{0}:W" -f $fixtureUser.SID.Value)
    if ($LASTEXITCODE) { throw 'Could not grant fixture status-file write access.' }
    $publicCert = Join-Path $root 'rooms-public-server.cer'
    $null = Export-Certificate -Cert $server -FilePath $publicCert
    $childScript = {
        $ErrorActionPreference = 'Stop'
        if ([Security.Principal.WindowsIdentity]::GetCurrent().User.Value -cne $env:POE_FIXTURE_SID) { exit 10 }
        foreach ($name in @('pilot.json', 'data\rooms.sqlite')) {
            try { [IO.File]::OpenRead([IO.Path]::Combine($env:POE_FIXTURE_ROOT, $name)).Dispose(); exit 11 }
            catch [UnauthorizedAccessException] { }
        }
        $url = 'https://127.0.0.1:' + $env:POE_FIXTURE_PORT + '/api/v1/collaboration/rooms'
        $reachable = [Net.Sockets.TcpClient]::new()
        try { $reachable.Connect('127.0.0.1', [int]$env:POE_FIXTURE_PORT) } finally { $reachable.Dispose() }
        $trust = [Security.Cryptography.X509Certificates.X509ChainPolicy]::new()
        $trust.TrustMode = 'CustomRootTrust'
        $trust.RevocationMode = 'NoCheck'
        $cert = [Security.Cryptography.X509Certificates.X509Certificate2]::new($env:POE_FIXTURE_SERVER)
        $null = $trust.CustomTrustStore.Add($cert)
        $handler = [Net.Http.SocketsHttpHandler]::new()
        $handler.UseProxy = $false
        $handler.AllowAutoRedirect = $false
        # Negotiate client authentication in the TLS 1.2 handshake, before sending HTTP.
        $handler.SslOptions.EnabledSslProtocols = [Security.Authentication.SslProtocols]::Tls12
        $handler.SslOptions.CertificateChainPolicy = $trust
        $handler.SslOptions.ClientCertificates = [Security.Cryptography.X509Certificates.X509CertificateCollection]::new()
        $http = [Net.Http.HttpClient]::new($handler)
        $http.Timeout = [TimeSpan]::FromSeconds(10)
        try {
            $response = $http.GetAsync($url).GetAwaiter().GetResult()
            $status = [int]$response.StatusCode
            [IO.File]::WriteAllText($env:POE_FIXTURE_STATUS, "HTTP $status")
            if (Test-PackageDrillAnonymousStatus $status) { exit 0 }
            exit 12
        } catch {
            # The refusal rules come from PackageDrill.Rules.ps1, copied above this block in the fixed script.
            $verdict = Get-PackageDrillRefusal $_.Exception
            if (!$verdict.Found) { exit 13 }
            [IO.File]::WriteAllText($env:POE_FIXTURE_STATUS, $verdict.Detail)
            if ($verdict.Refused) { exit 0 }
            exit 14
        } finally { $http.Dispose(); $cert.Dispose() }
    }
    $start = [Diagnostics.ProcessStartInfo]::new((Join-Path $PSHOME 'pwsh.exe'))
    $start.UseShellExecute = $false
    $start.WorkingDirectory = [Environment]::SystemDirectory
    $start.LoadUserProfile = $true
    $start.UserName = $fixtureUser.Name
    $start.Domain = '.'
    $start.Password = $password
    $start.Environment.Clear()
    $start.Environment['SystemRoot'] = $env:SystemRoot
    $start.Environment['WINDIR'] = $env:SystemRoot
    $start.Environment['SystemDrive'] = $env:SystemDrive
    $start.Environment['POWERSHELL_TELEMETRY_OPTOUT'] = '1'
    $start.Environment['POE_FIXTURE_SERVER'] = $publicCert
    $start.Environment['POE_FIXTURE_STATUS'] = $diagnostic
    $start.Environment['POE_FIXTURE_PORT'] = [string]$port
    $start.Environment['POE_FIXTURE_ROOT'] = $rooms
    $start.Environment['POE_FIXTURE_SID'] = $fixtureUser.SID.Value
    # CreateProcessWithLogonW accepts at most 1,024 command-line characters.
    # The test account can read this fixed script through Program Files and cannot replace it.
    # The refusal rules travel inside the same fixed script, so the probe reads nothing else.
    $rules = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'PackageDrill.Rules.ps1'))
    if ($rules -cmatch '[^\x09\x0A\x0D\x20-\x7E]') { throw 'PackageDrill.Rules.ps1 must be plain ASCII.' }
    $probe = Join-Path $root 'rooms-access-fixture.ps1'
    Set-Content -LiteralPath $probe -Value ($rules + [Environment]::NewLine + $childScript.ToString()) -Encoding ascii
    foreach ($arg in @('-NoLogo','-NoProfile','-NonInteractive','-File',$probe)) { $start.ArgumentList.Add($arg) }
    $child = [Diagnostics.Process]::Start($start)
    try {
        if (!$child.WaitForExit(30000)) { $child.Kill($true); throw 'Ordinary user probe timed out.' }
        $result = [IO.File]::ReadAllText($diagnostic)
        if ($result.Length -gt 320 -or $result -cnotmatch '^[A-Za-z0-9 /.-]+$') { $result = 'no valid transport status' }
        Write-Host "Anonymous HTTPS result: $result"
        if ($child.ExitCode) { throw "Ordinary user probe failed ($($child.ExitCode)): $result" }
    } finally { $child.Dispose() }
    $stillAvailable = $http.GetStringAsync("https://127.0.0.1:$port/api/v1/collaboration/agents").GetAwaiter().GetResult() | ConvertFrom-Json
    if ($stillAvailable.data.items.Count -ne 2) { throw 'Trusted operator lost access during the ordinary-user probe.' }
    Write-Host 'PASS trusted operator still served after the anonymous refusal'
    $process.Kill()
    $process.WaitForExit()
    $evidence = @(Get-Content -LiteralPath $hostLog | Where-Object { $_ -cmatch '^Rooms SQLite version [0-9]+(?:\.[0-9]+){2,3}$' })
    if ($evidence.Count -ne 1) { throw 'Expected one packaged Windows SQLite startup version.' }
    Write-Host $evidence[0]
    Write-Host 'PASS ordinary Windows account denied configuration, database and actual Rooms API'
    Write-Host 'PASS isolated PoeWin.exe, default-off regression, Windows SQLite and authenticated fixture inventory'
    $process.Dispose()
    $process = $null

    # Restart the same isolated executable and existing v1 data with the operator's v2 opt-in.
    # This exercises registry, budgets, policy, artifact storage and the workspace through winsqlite3.
    $config = Get-Content -Raw -LiteralPath $configFile | ConvertFrom-Json -AsHashtable
    $config.ConfigVersion = 2
    $config.Features = @{ SyntheticRoom = $true; Artifacts = $true }
    $config | ConvertTo-Json | Set-Content -Encoding utf8NoBOM -LiteralPath $configFile
    $process = Start-Process -FilePath $exe -ArgumentList 'rooms' -WorkingDirectory $isolated -PassThru
    $until = [DateTime]::UtcNow.AddSeconds(45)
    $workspace = $null
    do {
        if ($process.HasExited) { throw "Packaged synthetic host exited with $($process.ExitCode)." }
        try {
            $workspace = $http.GetStringAsync("https://127.0.0.1:$port/api/v1/collaboration/workspace").GetAwaiter().GetResult() | ConvertFrom-Json
        } catch [Net.Http.HttpRequestException], [Threading.Tasks.TaskCanceledException] { Start-Sleep -Milliseconds 200 }
    } until ($workspace -or [DateTime]::UtcNow -ge $until)
    if (!$workspace) { throw 'Packaged synthetic workspace did not start.' }
    $view = $workspace.data
    if ($view.agents.Count -ne 3 -or $view.rooms.Count -ne 1 -or $view.rooms[0].completedTurns -ne 4 -or
        $view.rooms[0].state -cne 'completed' -or $view.rooms[0].artifactCount -ne 1 -or $view.engineering.artifacts.Count -ne 1) {
        throw 'Unexpected packaged synthetic room or artifact count.'
    }
    $report = $view.engineering.artifacts[0]
    $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($report.title))).ToLowerInvariant()
    if ($report.contentDigest -cne $digest -or $report.exportApproved -or !$report.title.Contains('Planner') -or
        !$report.title.Contains('Reviewer') -or !$report.title.Contains('Observer') -or $report.scope -cne "Room $($view.rooms[0].roomId)") {
        throw 'Packaged workspace did not return the verified three-agent synthesis.'
    }
    Write-Host 'PASS installed single-file v2 host serves the completed three-agent room and verified scoped synthesis'
    $process.Kill()
    $process.WaitForExit()
    $process.Dispose()
    $process = $null

    # Restart on the same data with Alpha Rooms alone, and act as its operator across a hard kill.
    $config.Features = @{ AlphaRoom = $true }
    $config | ConvertTo-Json | Set-Content -Encoding utf8NoBOM -LiteralPath $configFile
    Invoke-AlphaRoomDrill $handler $port { Start-Process -FilePath $exe -ArgumentList 'rooms' -WorkingDirectory $isolated -PassThru }
} finally {
    if ($process) {
        if (!$process.HasExited) { $process.Kill(); $process.WaitForExit() }
        $process.Dispose()
    }
    if ($fixtureUser) { Remove-LocalUser -SID $fixtureUser.SID }
    if ($http) { $http.Dispose() }
    foreach ($cert in $certs) { Remove-Item -LiteralPath ("Cert:\CurrentUser\My\" + $cert.Thumbprint) -DeleteKey -ErrorAction Continue }
    if ($createdRoot) { Remove-DrillFolder $root }
    Remove-DrillFolder $isolated
}
