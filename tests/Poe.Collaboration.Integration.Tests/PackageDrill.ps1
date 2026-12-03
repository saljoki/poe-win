[CmdletBinding()]
param([Parameter(Mandatory)][string]$Payload)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (!$IsWindows -or $env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw 'This drill requires a disposable GitHub-hosted Windows runner.'
}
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
    $process = Start-Process -FilePath $exe -ArgumentList 'rooms' -WorkingDirectory $isolated -PassThru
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
        $code = & "$env:SystemRoot\System32\curl.exe" -ks --noproxy '*' --max-time 10 --no-ssl-auto-client-cert -o NUL -w '%{http_code}' $url
        $curlExit = $LASTEXITCODE
        [string]$statusText = "$code".Trim()
        if ($statusText -notmatch '^[0-9]{3}$') { $statusText = 'invalid' }
        [IO.File]::WriteAllText($env:POE_FIXTURE_STATUS, "curl=$curlExit HTTP=$statusText")
        $code = $statusText
        # Schannel can complete TLS 1.3 before Kestrel rejects the missing certificate.
        # curl then reports an empty reply (52) or a send/receive error with no HTTP response.
        if (($code -eq '000' -and $curlExit -in 35, 52, 55, 56, 98) -or ($curlExit -eq 0 -and $code -in '401','403')) { exit 0 }
        if ($curlExit) { exit (100 + $curlExit) }
        exit 12
    }
    $start = [Diagnostics.ProcessStartInfo]::new((Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe'))
    $start.UseShellExecute = $false
    $start.WorkingDirectory = [Environment]::SystemDirectory
    $start.UserName = $fixtureUser.Name
    $start.Domain = '.'
    $start.Password = $password
    $start.Environment.Clear()
    $start.Environment['SystemRoot'] = $env:SystemRoot
    $start.Environment['WINDIR'] = $env:SystemRoot
    $start.Environment['SystemDrive'] = $env:SystemDrive
    $start.Environment['POE_FIXTURE_STATUS'] = $diagnostic
    $start.Environment['POE_FIXTURE_PORT'] = [string]$port
    $start.Environment['POE_FIXTURE_ROOT'] = $rooms
    $start.Environment['POE_FIXTURE_SID'] = $fixtureUser.SID.Value
    # CreateProcessWithLogonW accepts at most 1,024 command-line characters.
    # The test account can read this fixed script through Program Files and cannot replace it.
    $probe = Join-Path $root 'rooms-access-fixture.ps1'
    Set-Content -LiteralPath $probe -Value $childScript.ToString() -Encoding ascii
    foreach ($arg in @('-NoLogo','-NoProfile','-NonInteractive','-File',$probe)) { $start.ArgumentList.Add($arg) }
    $child = [Diagnostics.Process]::Start($start)
    try {
        if (!$child.WaitForExit(30000)) { $child.Kill($true); throw 'Ordinary user probe timed out.' }
        $result = [IO.File]::ReadAllText($diagnostic)
        if ($result -cnotmatch '^curl=[0-9]{1,3} HTTP=(?:[0-9]{3}|invalid)$') { $result = 'no valid transport status' }
        Write-Host "Anonymous HTTPS result: $result"
        if ($child.ExitCode) { throw "Ordinary user probe failed ($($child.ExitCode)): $result" }
    } finally { $child.Dispose() }
    $stillAvailable = $http.GetStringAsync("https://127.0.0.1:$port/api/v1/collaboration/agents").GetAwaiter().GetResult() | ConvertFrom-Json
    if ($stillAvailable.data.items.Count -ne 2) { throw 'Trusted operator lost access during the ordinary-user probe.' }
    Write-Host 'PASS ordinary Windows account denied configuration, database and actual Rooms API'
    Write-Host 'PASS isolated PoeWin.exe, default-off regression, Windows SQLite and authenticated fixture inventory'
} finally {
    if ($process) {
        if (!$process.HasExited) { $process.Kill(); $process.WaitForExit() }
        $process.Dispose()
    }
    if ($fixtureUser) { Remove-LocalUser -SID $fixtureUser.SID }
    if ($http) { $http.Dispose() }
    foreach ($cert in $certs) { Remove-Item -LiteralPath ("Cert:\CurrentUser\My\" + $cert.Thumbprint) -DeleteKey -ErrorAction Continue }
    if ($createdRoot) { Remove-Item -LiteralPath $root -Force -Recurse }
    if (Test-Path -LiteralPath $isolated) { Remove-Item -LiteralPath $isolated -Force -Recurse }
}
