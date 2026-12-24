#Requires -Version 7.4
# Test entry point in a disposable registration only. Not included in the package.
param([Parameter(Mandatory)][switch]$CheckLayout)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$proof = Join-Path ([Environment]::GetFolderPath('UserProfile')) 'PoeFixtureStatus.txt'
$result = 'No PowerShell identity'
try {
    Add-Type -TypeDefinition @'
using System.Runtime.InteropServices;
using System.Text;
public static class ShellIdentity {
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern int GetCurrentPackageFamilyName(ref uint size, StringBuilder name);
}
'@
    $family = [Text.StringBuilder]::new(128)
    [uint32]$size = $family.Capacity
    if ([ShellIdentity]::GetCurrentPackageFamilyName([ref]$size, $family) -ne 0) { throw $result }
    $result = 'Window layout failed'
    . (Join-Path $PSScriptRoot 'Window.ps1') -CheckLayout
    $result = 'Production host status failed'
    try {
        Start-PoeRoundtableExchange @{ op = 'status' }
        do {
            Start-Sleep -Milliseconds 50
            $response = Receive-PoeRoundtableExchange
        } while ($null -eq $response)
        if ($response.ok -ne $true -or $response.agents.Count -or $response.history.Count) { throw $result }
        Stop-PoeRoundtableHost
        if (!$roundtable.Process.WaitForExit(10000) -or $roundtable.Process.ExitCode) { throw $result }
    } finally { Close-PoeRoundtableExchange }
    $result = $family.ToString()
} finally {
    [IO.File]::WriteAllText("$proof.tmp", $result)
    [IO.File]::Move("$proof.tmp", $proof)
}
