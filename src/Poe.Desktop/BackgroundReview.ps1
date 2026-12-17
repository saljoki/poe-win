#Requires -Version 7.4
# Pass values separately. Paths and scope never become PowerShell source.
function Start-PoeReviewRead {
    param([string]$Repository, [string]$Scope)
    $worker = [PowerShell]::Create()
    try {
        $null = $worker.AddScript({
            param($reader, $repository, $scope)
            $ErrorActionPreference = 'Stop'
            . $reader
            Get-PoeReviewSource -Repository $repository -Scope $scope
        }.ToString()).AddArgument((Join-Path $PSScriptRoot 'ReviewSource.ps1')).AddArgument($Repository).AddArgument($Scope)
        [pscustomobject]@{ Worker = $worker; Result = $worker.BeginInvoke(); Repository = $Repository; Scope = $Scope }
    }
    catch {
        $worker.Dispose()
        throw
    }
}

function Receive-PoeReviewRead {
    param($Read, [string]$Repository, [string]$Scope)
    try {
        if ($Read.Repository -cne $Repository -or $Read.Scope -cne $Scope) { return }
        try { $values = $Read.Worker.EndInvoke($Read.Result) }
        catch { throw $_.Exception.GetBaseException().Message }
        if ($Read.Worker.HadErrors -or $values.Count -ne 1 -or $values[0].Scope -cne $Scope) {
            throw 'Unexpected Git review result.'
        }
        $values[0]
    }
    finally { $Read.Worker.Dispose() }
}
