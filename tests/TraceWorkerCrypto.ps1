# Disposable diagnostic only. Dot-source from the elevated driver. PrivateDir is
# its existing, administrator-owned scratch directory, never the worker workspace.
$script:PoeCryptoTrace = $null

function Start-PoeCryptoTrace([string]$PrivateDir) {
    if ($script:PoeCryptoTrace) {throw 'Crypto trace already started'}
    $dir = Get-Item -Force -LiteralPath $PrivateDir
    if (!$dir.PSIsContainer -or ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Invalid private trace directory'
    }
    $name = 'PoeCng' + [Guid]::NewGuid().ToString('N')
    $scratch = [IO.Directory]::CreateDirectory((Join-Path $dir.FullName $name)).FullName
    $script:PoeCryptoTrace = @{ Name=$name; Root=$dir.FullName; Scratch=$scratch; Started=$false }
    $logman = Join-Path $env:SystemRoot 'System32\logman.exe'
    try {
        # Opens/completions only. No reads, writes, registry values, process
        # command lines, network payloads or stacks are requested.
        $providers = @(
            'Microsoft-Windows-Kernel-File 0xC0 4'
            'Microsoft-Windows-Kernel-Registry 0x3000 4'
        )
        foreach ($provider in @('Microsoft-Windows-Crypto-BCrypt','Microsoft-Windows-Crypto-CNG')) {
            & $logman query providers $provider *> $null
            if ($LASTEXITCODE -eq 0) { $providers += "$provider 0xFFFFFFFFFFFFFFFF 5" }
        }
        $list = Join-Path $scratch 'providers.txt'
        [IO.File]::WriteAllLines($list, [string[]]$providers, [Text.Encoding]::ASCII)
        $etl = Join-Path $scratch 'fixture.etl'
        & $logman create trace $name -pf $list -f bincirc -max 16 -bs 64 -nb 16 32 -o $etl -ets *> $null
        if ($LASTEXITCODE -ne 0) { throw 'ETW unavailable' }
        $script:PoeCryptoTrace.Started = $true
        Write-Host "Crypto ETW started providers=$($providers.Count) capMiB=16"
    } catch {
        Write-Host 'Crypto ETW unavailable'
    }
}

function Get-PoeCryptoResource([string]$name) {
    # Return constants only, never captured machine or worker-controlled text.
    switch -Regex ($name) {
        '^\\Device\\CNG$'         {return 'device-cng'}
        '^\\Device\\KsecDD$'      {return 'device-ksecdd'}
        '^\\Device\\Null$'        {return 'device-null'}
        '^\\Device\\ConDrv(\\|$)' {return 'device-console'}
        '^\\Device\\NamedPipe\\'  {return 'named-pipe'}
        '^(\\Device\\HarddiskVolume[0-9]+|[A-Z]:)\\Windows\\System32\\bcrypt\.dll$' {return 'image-bcrypt'}
        '^(\\Device\\HarddiskVolume[0-9]+|[A-Z]:)\\Windows\\System32\\bcryptprimitives\.dll$' {return 'image-bcryptprimitives'}
        '^\\REGISTRY\\MACHINE\\(SYSTEM|SOFTWARE)\\.+\\(Cryptography|Cryptography Defaults)(\\|$)' {return 'registry-crypto'}
        '^\\REGISTRY\\'           {return 'registry-other'}
        default                   {return 'other'}
    }
}

function Get-PoeCryptoNumber([string]$value) {
    if ($value -match '^0x[0-9a-f]{1,8}$') {
        return [Convert]::ToUInt32($value.Substring(2),16)
    }
    [uint32]$result = 0
    if ([uint32]::TryParse($value,[ref]$result)) {return $result}
    [int32]$signed = 0
    if ([int32]::TryParse($value,[ref]$signed)) {
        return [BitConverter]::ToUInt32([BitConverter]::GetBytes($signed),0)
    }
}

function Stop-PoeCryptoTrace([string]$PrivateDir, [int[]]$WorkerPids) {
    $trace = $script:PoeCryptoTrace
    if (!$trace) {return}
    if ($trace.Root -ne [IO.Path]::GetFullPath($PrivateDir).TrimEnd('\')) {
        throw 'Private trace directory mismatch'
    }
    $script:PoeCryptoTrace = $null
    try {
        if (!$trace.Started) {return}
        $logman = Join-Path $env:SystemRoot 'System32\logman.exe'
        & $logman stop $trace.Name -ets *> $null
        if ($LASTEXITCODE -ne 0) {throw 'ETW stop failed'}
        $pids = @{}
        foreach ($worker in $WorkerPids) {
            if ($worker -gt 0 -and $pids.Count -lt 24) {$pids[$worker] = $true}
        }
        if (!$pids.Count) {Write-Host 'Crypto ETW missing trusted worker PID'; return}
        $etl = @(Get-ChildItem -LiteralPath $trace.Scratch -Filter '*.etl')
        if ($etl.Count -ne 1) {throw 'ETW file unavailable'}
        $activeIrps = @{}
        $observed = [Collections.Generic.HashSet[string]]::new()
        $count = 0
        $workerCreates = 0
        $paired = 0
        $cryptoEvents = 0
        # Read once in timestamp order. OperationEnd may be emitted on a
        # system thread, so correlate by the worker's original IRP.
        Get-WinEvent -Path $etl[0].FullName -Oldest -ErrorAction Stop | ForEach-Object {
            $event = $_
            try {
                if ($event.ProviderName -eq 'Microsoft-Windows-Kernel-File') {
                    if ($event.Id -eq 24) {
                        if (!$activeIrps.Count) {return}
                        $row = $event.Properties
                        $key = [string]$row[0].Value
                        if (!$activeIrps.ContainsKey($key)) {return}
                        $start = $activeIrps[$key]
                        $activeIrps.Remove($key)
                        $paired++
                        $code = Get-PoeCryptoNumber ([string]$row[2].Value)
                        $resource = $start.Resource
                        $pidUsed = $start.Worker
                        $op = 'file-open'
                    } elseif ($event.Id -eq 12) {
                        $isWorker = $null -ne $event.ProcessId -and $pids.ContainsKey([int]$event.ProcessId)
                        if (!$isWorker -and !$activeIrps.Count) {return}
                        $row = $event.Properties
                        $key = [string]$row[0].Value
                        if ($isWorker) {
                            $workerCreates++
                            if ($activeIrps.Count -lt 8192) {
                                $activeIrps[$key] = @{Resource=(Get-PoeCryptoResource ([string]$row[-1].Value)); Worker=[int]$event.ProcessId}
                            }
                        } else {
                            # IRP addresses may be reused if the trace lost a completion.
                            $activeIrps.Remove($key)
                        }
                        return
                    } else {return}
                } else {
                    if ($null -eq $event.ProcessId -or !$pids.ContainsKey([int]$event.ProcessId)) {return}
                    $pidUsed = [int]$event.ProcessId
                    if ($event.ProviderName -eq 'Microsoft-Windows-Kernel-Registry') {
                        # Open/create templates contain names and status, never value data.
                        $row = $event.Properties
                        if ($row.Count -lt 6) {return}
                        $code = Get-PoeCryptoNumber ([string]$row[2].Value)
                        $resource = Get-PoeCryptoResource (([string]$row[4].Value).TrimEnd('\')+'\'+([string]$row[5].Value).TrimStart('\'))
                        $op = "registry-open-$([int]$event.Id)"
                    } elseif ($event.ProviderName -in @('Microsoft-Windows-Crypto-BCrypt','Microsoft-Windows-Crypto-CNG')) {
                        $cryptoEvents++
                        $provider = if ($event.ProviderName -eq 'Microsoft-Windows-Crypto-BCrypt') {'bcrypt'} else {'cng'}
                        $op = "crypto-$provider-$([int]$event.Id)"
                        $code = $null
                        $xml = [xml]$event.ToXml()
                        foreach ($field in $xml.SelectNodes("//*[local-name()='EventData']/*[local-name()='Data']")) {
                            if ($field.GetAttribute('Name') -in @('Status','NtStatus','Result','ErrorCode','ReturnCode','HResult')) {
                                $code = Get-PoeCryptoNumber ([string]$field.InnerText)
                                if ($null -ne $code) {break}
                            }
                        }
                        $resource = 'provider'
                    } else {return}
                }
                if ($null -eq $code) {
                    if ($resource -ne 'provider') {return}
                    $status = 'unknown'
                } else {
                    if ($code -eq 0 -and $resource -in @('other','registry-other')) {return}
                    $status = '0x{0:X8}' -f $code
                }
                $line = "pid=$pidUsed op=$op resource=$resource status=$status"
                if ($count -lt 96 -and $observed.Add($line)) {
                    $count++
                    Write-Host "Crypto ETW $line"
                }
            } finally {$event.Dispose()}
        }
        Write-Host "Crypto ETW opens=$workerCreates paired=$paired crypto=$cryptoEvents rows=$count"
    } catch {
        Write-Host ('Crypto ETW decode unavailable HRESULT=0x{0:X8}' -f $_.Exception.HResult)
    } finally {
        try {[IO.Directory]::Delete($trace.Scratch,$true)}
        catch {Write-Host 'Crypto ETW scratch cleanup incomplete on disposable VM'}
    }
}
