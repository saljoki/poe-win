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
$process = $null
$createdRoot = $false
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
    $server = New-SelfSignedCertificate -DnsName 'localhost' -CertStoreLocation Cert:\CurrentUser\My
    $certs += $server
    $client = New-SelfSignedCertificate -Type Custom -Subject 'CN=Poe offline rooms fixture' -KeyUsage DigitalSignature -TextExtension '2.5.29.37={text}1.3.6.1.5.5.7.3.2' -CertStoreLocation Cert:\CurrentUser\My
    $certs += $client
    $reserve = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    try { $reserve.Start(); $port = $reserve.LocalEndpoint.Port } finally { $reserve.Stop() }
    @{ Enabled=$true; Port=$port; ServerCertificate=$server.GetCertHashString('SHA256'); OperatorCertificate=$client.GetCertHashString('SHA256') } |
        ConvertTo-Json | Set-Content -Encoding utf8NoBOM -LiteralPath (Join-Path $rooms 'pilot.json')
    $process = Start-Process -FilePath $exe -ArgumentList 'rooms' -WorkingDirectory $isolated -PassThru
    $until = [DateTime]::UtcNow.AddSeconds(45)
    $response = $null
    do {
        if ($process.HasExited) { throw "Packaged host exited with $($process.ExitCode)." }
        try {
            # Only this generated loopback server uses a temporary self-signed certificate.
            $response = Invoke-RestMethod -Uri "https://127.0.0.1:$port/api/v1/collaboration/agents" -NoProxy -SkipCertificateCheck -Certificate $client -ConnectionTimeoutSeconds 2
        } catch { Start-Sleep -Milliseconds 200 }
    } until ($response -or [DateTime]::UtcNow -ge $until)
    if (!$response -or $response.data.items.Count -ne 2 -or !(Test-Path -LiteralPath (Join-Path $data 'rooms.sqlite'))) {
        throw 'The isolated executable did not serve two fixtures from the Rooms store.'
    }
    Write-Host 'PASS isolated PoeWin.exe, default-off regression, Windows SQLite and authenticated fixture inventory'
} finally {
    if ($process) {
        if (!$process.HasExited) { $process.Kill(); $process.WaitForExit() }
        $process.Dispose()
    }
    foreach ($cert in $certs) { Remove-Item -LiteralPath ("Cert:\CurrentUser\My\" + $cert.Thumbprint) -DeleteKey -ErrorAction Continue }
    if ($createdRoot) { Remove-Item -LiteralPath $root -Force -Recurse }
    if (Test-Path -LiteralPath $isolated) { Remove-Item -LiteralPath $isolated -Force -Recurse }
}
