# Runs the Alpha room journey of the Windows package drill against the real host on Linux, from the built integration
# test project. Only the executable, its certificate store and Windows' SQLite are left for PackageDrill.ps1.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$project = Join-Path $PSScriptRoot 'Poe.Collaboration.Integration.Tests'
. (Join-Path $project 'PackageDrill.Alpha.ps1')
$assembly = Join-Path $project 'bin/Release/net10.0/Poe.Collaboration.Integration.Tests.dll'
if (!(Test-Path -LiteralPath $assembly)) { throw 'Build tests/Poe.Collaboration.Integration.Tests in Release first.' }

function Assert-Refusal([string]$Name, [string]$Pattern, [scriptblock]$Action) {
    try { $null = & $Action } catch {
        if ($_.Exception.Message -cnotlike $Pattern) { throw "FAIL $Name was refused for another reason: $($_.Exception.Message)" }
        Write-Host "PASS the drill refuses $Name"
        return
    }
    throw "FAIL the drill accepts $Name"
}

# Answers for one finished room as the host would, with the synthesis and the roster as given.
function New-FixtureRoom([string[]]$Seats, [string]$Author, [string[]]$Roster) {
    $messages = @($Seats | ForEach-Object { @{ kind = 'assessment'; agentId = $_; text = 'A' } }) +
        @($Seats | ForEach-Object { @{ kind = 'peerReply'; agentId = $_; text = 'R' } }) + @{ kind = 'synthesis'; agentId = $Author; text = 'S' }
    $number = 0
    $room = @{ id = 'fixture'; title = 'fixture'; state = 'completed'; reason = $null; synthesis = 'S'; disagreements = $Seats
        participants = @($Roster | ForEach-Object { $number++; @{ agentId = $_; role = "Position $number" } }) }
    $http = [pscustomobject]@{ Answers = @{ 'rooms/fixture' = $room; 'rooms/fixture/messages' = @{ items = $messages } } }
    $http | Add-Member ScriptMethod GetAsync {
        param($Path)
        $answer = [Net.Http.HttpResponseMessage]::new()
        $answer.Content = [Net.Http.StringContent]::new((@{ data = $this.Answers[$Path] } | ConvertTo-Json -Depth 5))
        return [Threading.Tasks.Task]::FromResult($answer)
    }
    return $http
}

$fixture = @{ id = 'fixture' }
$three = @(@{ id = 'a' }, @{ id = 'b' }, @{ id = 'c' })
foreach ($seats in @('a', 'b'), @('a', 'b', 'c')) {
    Wait-AlphaRoom (New-FixtureRoom $seats 'a' $seats) $fixture $three[0..($seats.Count - 1)]
    Write-Host "PASS the drill accepts a correct room of $($seats.Count)"
}
Assert-Refusal 'a synthesis by the wrong seat' '*synthesis b instead of*' { Wait-AlphaRoom (New-FixtureRoom a, b b a, b) $fixture $three[0..1] }
Assert-Refusal 'a synthesis by an agent outside the room' '*synthesis x instead of*' { Wait-AlphaRoom (New-FixtureRoom a, b x a, b) $fixture $three[0..1] }
Assert-Refusal 'a room with another roster than requested' '*instead of the requested*' { Wait-AlphaRoom (New-FixtureRoom a, c a a, c) $fixture $three[0..1] }

# The drill created one room, so the host must list that room and no other.
$alphaReceipts.Add(@{ Path = 'rooms'; Data = $fixture })
$listing = New-FixtureRoom a, b a a, b
$listing.Answers['rooms'] = @($fixture)
if ((Get-AlphaHistory $listing).Count -ne 1) { throw 'FAIL the drill did not read the listed room.' }
Write-Host 'PASS the drill accepts a list of exactly the created rooms'
$listing.Answers['rooms'] = @()
Assert-Refusal 'an empty list of rooms' '*lists the rooms () instead of*' { Get-AlphaHistory $listing }
$alphaReceipts.Add(@{ Path = 'rooms'; Data = @{ id = 'another' } })
$listing.Answers['rooms'] = @($fixture)
Assert-Refusal 'a list without one created room' '*lists the rooms (fixture) instead of*' { Get-AlphaHistory $listing }

# A file that its ended process still holds for a moment, and one that stays held.
$held = [IO.Directory]::CreateTempSubdirectory('poe-drill-held-').FullName
try {
    & {
        $script:refusals = 2
        function Remove-Item {
            if ($script:refusals-- -gt 0) { throw 'The process cannot access the file because it is being used by another process.' }
            Microsoft.PowerShell.Management\Remove-Item @args
        }
        Remove-DrillFolder $held
        if ((Test-Path -LiteralPath $held) -or $script:refusals -ne -1) { throw 'FAIL the drill did not retry a held folder.' }
        Write-Host 'PASS the drill waits for a folder that is held for a moment'
        $null = New-Item -ItemType Directory -Path $held
        $script:refusals = [int]::MaxValue
        Assert-Refusal 'a folder that stays held' '*used by another process*' { Remove-DrillFolder $held 0.5 }
    }
} finally { Remove-Item -LiteralPath $held -Recurse -Force }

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

    # A fault is planted between the kill and the restart, when the drill has recorded its receipts.
    $fault = $null
    $startHost = {
        $arguments = $assembly, '--alpha-drill-host', $root
        if ($fault -and $alphaReceipts.Count) {
            $receipt = $alphaReceipts | Where-Object Path -CLike "*/$($fault.Command)" | Select-Object -First 1
            $arguments += '"' + ($fault.Sql -f ($receipt.Body | ConvertFrom-Json).data.idempotencyKey) + '"'
        }
        Start-Process -FilePath dotnet -ArgumentList $arguments -PassThru
    }
    Invoke-AlphaRoomDrill $handler $port $startHost
    foreach ($fault in @(
        @{ Name = 'a missing edit receipt'; Command = 'edit-brief'; Sql = "DELETE FROM alpha_receipts WHERE key='{0}'"; Refusal = '*/edit-brief answered HTTP 409 instead of 200*' }
        @{ Name = 'a changed receipt of another room'; Command = 'steer'; Sql = "UPDATE alpha_receipts SET version=version-1 WHERE key='{0}'"; Refusal = '*/steer did not return its original receipt*' }
    )) {
        Remove-Item -LiteralPath (Join-Path $root 'data') -Recurse
        Assert-Refusal $fault.Name $fault.Refusal { Invoke-AlphaRoomDrill $handler $port $startHost 6>$null }
    }
} finally {
    $handler.Dispose()
    Remove-Item -LiteralPath $root -Recurse -Force
}
