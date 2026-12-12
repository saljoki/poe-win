[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$tool = Join-Path $PSScriptRoot '../../src/Poe.Memory.Host/New-ProjectMemoryCheckpoint.ps1'
$lineages = foreach ($iteration in 1..2) {
    $dir = [IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) ([Guid]::NewGuid().ToString('N'))))
    Push-Location -LiteralPath $dir.FullName
    try {
        $id = & $tool
        $path = Join-Path $dir.FullName 'project-memory-genesis.json'
        $utf8 = [Text.UTF8Encoding]::new($false, $true)
        $raw = $utf8.GetString([IO.File]::ReadAllBytes($path))
        $doc = ConvertFrom-Json -InputObject $raw
        $fields = 'abandonmentId,generation,lineage,phase,predecessorGeneration,predecessorReservationId,reservationId,version'
        if ($raw[0] -ne '{' -or (($doc.PSObject.Properties.Name | Sort-Object) -join ',') -cne $fields -or
            [guid]$id -eq [guid]::Empty -or $id -cne $doc.lineage -or $doc.version -ne 2 -or
            $doc.generation -ne 0 -or $doc.phase -cne 'committed' -or $null -ne $doc.reservationId -or
            $null -ne $doc.predecessorGeneration -or $null -ne $doc.predecessorReservationId -or $null -ne $doc.abandonmentId) {
            throw 'Invalid independent version 2 genesis bytes or lineage.'
        }
        $refused = $false
        try { $null = & $tool } catch [IO.IOException] { $refused = $true }
        if (!$refused -or $utf8.GetString([IO.File]::ReadAllBytes($path)) -cne $raw) {
            throw 'Repeated provisioning changed the first genesis.'
        }
        $id
    } finally {
        Pop-Location
        Remove-Item -LiteralPath $dir.FullName -Recurse -Force
    }
}
if ($lineages[0] -ceq $lineages[1]) { throw 'New enrollments reused a lineage.' }
Push-Location Env:
try {
    $refused = $false
    try { $null = & $tool } catch { $refused = $_.Exception.Message -eq 'Run this command from a private local directory.' }
    if (!$refused) { throw 'A non-filesystem provider was accepted.' }
} finally { Pop-Location }
'PASS independent random lineages, exact UTF-8 v2 genesis, exclusive creation and filesystem provider check'
