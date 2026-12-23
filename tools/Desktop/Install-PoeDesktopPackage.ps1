#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Archive,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{64}\z')][string]$Sha256,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{40}\z', Options = 'None')][string]$Revision,
    [Parameter(Mandatory)][string]$Destination,
    # Optional SHA-256 of the expected publisher certificate, supplied out of band like the ZIP digest.
    [ValidatePattern('\A[0-9a-f]{64}\z')][string]$SignerSha256
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'PackageFiles.ps1')

Install-PoeDesktopFiles -Archive $Archive -Sha256 $Sha256 -Revision $Revision -Destination $Destination -SignerSha256 $SignerSha256
