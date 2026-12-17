#Requires -Version 7.4

function Start-PoeRoundtableExchange {
    param([System.Collections.IDictionary]$Request)

    if ($null -ne $roundtable.Pending) { throw 'A review request is already in progress.' }
    if ($roundtable.Disconnected) { throw 'The review host has disconnected.' }
    if ($null -eq $roundtable.Process) {
        $path = Join-Path $PSScriptRoot 'Poe.Desktop.Host.exe'
        if (![IO.File]::Exists($path)) { throw 'The review host is missing.' }
        $encoding = [Text.UTF8Encoding]::new($false, $true)
        $info = [Diagnostics.ProcessStartInfo]::new()
        $info.FileName = $path
        $info.WorkingDirectory = $PSScriptRoot
        $info.ArgumentList.Add('--session')
        $info.Environment['POE_DESKTOP_PWSH'] = Join-Path $PSHOME 'pwsh.exe'
        $info.UseShellExecute = $false
        $info.CreateNoWindow = $true
        $info.RedirectStandardInput = $info.RedirectStandardOutput = $info.RedirectStandardError = $true
        $info.StandardInputEncoding = $info.StandardOutputEncoding = $encoding
        $process = [Diagnostics.Process]::new()
        $process.StartInfo = $info
        try {
            if (!$process.Start()) { throw 'The review host could not start.' }
            $roundtable.Process = $process
            $process.StandardInput.NewLine = "`n"
            $process.StandardInput.AutoFlush = $true
            # Keep diagnostics off the UI and drain the pipe without retaining their contents.
            $roundtable.ErrorDrain = $process.StandardError.BaseStream.CopyToAsync([IO.Stream]::Null)
        }
        catch {
            if ($null -eq $roundtable.Process) { $process.Dispose() }
            throw
        }
    }

    $line = ConvertTo-Json -InputObject $Request -Compress -Depth 5
    $process = $roundtable.Process
    $roundtable.Pending = [pscustomobject]@{
        Write = $process.StandardInput.WriteLineAsync($line)
        Read = $process.StandardOutput.ReadLineAsync()
        # A step can recapture for 30 seconds before starting the 45-second turn.
        Deadline = [Environment]::TickCount64 + $(if ($Request.op -eq 'step') { 105000 } else { 65000 })
    }
}

function Receive-PoeRoundtableExchange {
    $pending = $roundtable.Pending
    # The host exits with 5 before reading a request while another window's host still owns private history.
    if ($pending.Read.IsCompletedSuccessfully -and $null -eq $pending.Read.Result -and $null -ne $roundtable.Process -and
        $roundtable.Process.WaitForExit(2000) -and $roundtable.Process.ExitCode -eq 5) {
        return 'busy'
    }
    if (!$pending.Write.IsCompleted -or !$pending.Read.IsCompleted) {
        if ([Environment]::TickCount64 -ge $pending.Deadline) { throw 'The review host stopped responding.' }
        return
    }
    [void]$pending.Write.GetAwaiter().GetResult()
    $line = $pending.Read.GetAwaiter().GetResult()
    if (!$line -or $line.Length -gt 2MB) { throw 'Invalid review host response.' }
    # Preserve literal text, including answers that happen to look like a JSON timestamp.
    $settings = [Newtonsoft.Json.JsonSerializerSettings]::new()
    $settings.DateParseHandling = 'None'
    $settings.MaxDepth = 20
    $response = [Newtonsoft.Json.JsonConvert]::DeserializeObject[System.Dynamic.ExpandoObject]($line, $settings)
    if ($null -eq $response) { throw 'Invalid review host response.' }
    return ,$response
}

function Test-PoeRoundtableHostRunning {
    $null -ne $roundtable.Process -and !$roundtable.Process.HasExited
}

function Stop-PoeRoundtableHost {
    # Ending stdin lets the host pause a running review and release private history before it exits.
    if ($null -eq $roundtable.Process) { return }
    try { $roundtable.Process.StandardInput.BaseStream.Dispose() }
    catch [IO.IOException] { }
}

function Reset-PoeRoundtableHost {
    # A busy host exited without reading the request. Forget it so the same request can be sent to a new host.
    $roundtable.Pending = $null
    $process = $roundtable.Process
    $roundtable.Process = $null
    if ($null -ne $process) { $process.Dispose() }
}

function Close-PoeRoundtableExchange {
    $roundtable.Pending = $null
    $roundtable.Disconnected = $true
    if ($null -eq $roundtable.Process) { return }
    $process = $roundtable.Process
    $roundtable.Process = $null
    try {
        # Closing stdin signals the sidecar to settle local state and stop.
        $process.StandardInput.BaseStream.Dispose()
    }
    catch [IO.IOException] { }
    finally { $process.Dispose() }
}
