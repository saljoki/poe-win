# Runs the Alpha room journey of the Windows package drill against the real host on Linux, from the built integration
# test project. Only the executable, its certificate store and Windows' SQLite are left for PackageDrill.ps1.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$project = Join-Path $PSScriptRoot 'Poe.Collaboration.Integration.Tests'
. (Join-Path $project 'PackageDrill.Alpha.ps1')
$assembly = Join-Path $project 'bin/Release/net10.0/Poe.Collaboration.Integration.Tests.dll'
if (!(Test-Path -LiteralPath $assembly)) { throw 'Build tests/Poe.Collaboration.Integration.Tests in Release first.' }

function New-FixtureCertificate([string]$Usage) {
    $key = [Security.Cryptography.RSA]::Create(2048)
    $request = [Security.Cryptography.X509Certificates.CertificateRequest]::new('CN=Poe offline rooms fixture', $key,
        [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $usages = [Security.Cryptography.OidCollection]::new()
    $null = $usages.Add([Security.Cryptography.Oid]::new($Usage))
    $request.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension]::new($usages, $false))
    $names = [Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder]::new()
    $names.AddIpAddress([Net.IPAddress]::Loopback)
    $request.CertificateExtensions.Add($names.Build())
    return $request.CreateSelfSigned([DateTimeOffset]::UtcNow.AddMinutes(-5), [DateTimeOffset]::UtcNow.AddHours(2))
}

# Private to this account, as the host requires.
$root = [IO.Directory]::CreateTempSubdirectory('poe-rooms-alpha-drill-').FullName
$handler = [Net.Http.SocketsHttpHandler]::new()
try {
    $server = New-FixtureCertificate '1.3.6.1.5.5.7.3.1'
    $client = New-FixtureCertificate '1.3.6.1.5.5.7.3.2'
    [IO.File]::WriteAllBytes((Join-Path $root 'server.pfx'), $server.Export('Pfx'))
    $reserve = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    try { $reserve.Start(); $port = $reserve.LocalEndpoint.Port } finally { $reserve.Stop() }
    @{ Enabled = $true; Port = $port; ServerCertificate = $server.GetCertHashString('SHA256'); OperatorCertificate = $client.GetCertHashString('SHA256')
        ConfigVersion = 2; Features = @{ AlphaRoom = $true } } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $root 'pilot.json')

    $handler.UseProxy = $false
    $handler.SslOptions.ClientCertificates = [Security.Cryptography.X509Certificates.X509CertificateCollection]::new()
    $null = $handler.SslOptions.ClientCertificates.Add($client)
    $trust = [Security.Cryptography.X509Certificates.X509ChainPolicy]::new()
    $trust.TrustMode = 'CustomRootTrust'
    $trust.RevocationMode = 'NoCheck'
    $null = $trust.CustomTrustStore.Add($server)
    $handler.SslOptions.CertificateChainPolicy = $trust

    Invoke-AlphaRoomDrill $handler $port { Start-Process -FilePath dotnet -ArgumentList $assembly, '--alpha-drill-host', $root -PassThru }
} finally {
    $handler.Dispose()
    Remove-Item -LiteralPath $root -Recurse -Force
}
