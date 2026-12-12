# Run offline as the independent witness operator, in a private working directory.
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# A fresh file in the current directory avoids selecting a host database, remote URI or credential.
# Use an explicit encoding because Windows PowerShell 5.1 redirects text as UTF-16.
$lineage = [Guid]::NewGuid()
$directory = Get-Location
if ($directory.Provider.Name -ne 'FileSystem') { throw 'Run this command from a private local directory.' }
if ([Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT) {
    if ($directory.ProviderPath -notmatch '^[A-Za-z]:[\\/]') { throw 'Choose a private directory on a local fixed drive.' }
    $drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($directory.ProviderPath))
    if ($drive.DriveType -ne [IO.DriveType]::Fixed) { throw 'Choose a private directory on a local fixed drive.' }
}
$parent = [IO.DirectoryInfo]::new($directory.ProviderPath)
while ($null -ne $parent) {
    if (($parent.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Choose a directory without links.' }
    $parent = $parent.Parent
}
$path = Join-Path -Path $directory.ProviderPath -ChildPath 'project-memory-genesis.json'
$document = [ordered]@{
    version = 2
    lineage = $lineage.ToString('D')
    generation = 0
    reservationId = $null
    phase = 'committed'
    predecessorGeneration = $null
    predecessorReservationId = $null
    abandonmentId = $null
}
$bytes = [Text.Encoding]::UTF8.GetBytes((ConvertTo-Json -Compress -InputObject $document))
$file = [IO.File]::Open($path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
try {
    $file.Write($bytes, 0, $bytes.Length)
    $file.Flush($true)
} finally {
    $file.Dispose()
}
$lineage.ToString('D')
