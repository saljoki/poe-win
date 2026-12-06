# Portable checks for the ordinary-user probe rules of tests/Poe.Collaboration.Integration.Tests/PackageDrill.ps1.
# Synthetic exception chains only; nothing on the machine or the network is touched. Runs with PowerShell 7
# on Linux and Windows.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$drillFolder = Join-Path $PSScriptRoot 'Poe.Collaboration.Integration.Tests'
. (Join-Path $drillFolder 'PackageDrill.Rules.ps1')
function Check([bool]$Value,[string]$Name) { if (-not $Value) { throw "FAIL $Name" }; Write-Output "PASS $Name" }

function Win32([string]$Hex) { [ComponentModel.Win32Exception]::new([Convert]::ToInt32($Hex, 16)) }
function Http([string]$Kind,[Exception]$Inner) {
    [Net.Http.HttpRequestException]::new([Net.Http.HttpRequestError]$Kind, 'request failed', $Inner, $null)
}
function IOError([Exception]$Inner) { [IO.IOException]::new('transport failed', $Inner) }
function AuthError([Exception]$Inner) { [Security.Authentication.AuthenticationException]::new('handshake failed', $Inner) }
function Socket([Net.Sockets.SocketError]$Code) { [Net.Sockets.SocketException]::new([int]$Code) }
# PowerShell reports a .NET method failure wrapped in a MethodInvocationException.
function Invoked([Exception]$Inner) { [Management.Automation.MethodInvocationException]::new('GetResult failed', $Inner) }
function Expect([Exception]$Exception,[bool]$Refused,[string]$Name,[string]$Detail=$null) {
    $verdict = Get-PackageDrillRefusal $Exception
    Check ($verdict.Found -and $verdict.Refused -eq $Refused) "$Name ($($verdict.Detail))"
    if ($Detail) { Check ($verdict.Detail -ceq $Detail) "$Name reports '$Detail'" }
}

# Issue #76: the exact form observed on windows-2025 in run 47294818357 attempt 1.
Expect (Invoked (Http 'Unknown' (IOError (Win32 '80090327')))) $true 'SEC_E_CERT_UNKNOWN under IOException is a refusal' `
    'Unknown Win32Exception 80090327 HttpRequestException/IOException/Win32Exception'
foreach ($code in @('8009030C','8009030E','80090326','80090327')) {
    Expect (Http 'Unknown' (IOError (Win32 $code))) $true "SSPI $code under IOException is a refusal"
    Expect (Http 'Unknown' (IOError (AuthError (Win32 $code)))) $true "SSPI $code under AuthenticationException is a refusal"
}
# Forms accepted before issue #76.
Expect (Http 'SecureConnectionError' (AuthError (Win32 '80090326'))) $true 'secure connection error is a refusal'
Expect (Http 'ResponseEnded' $null) $true 'response ended before HTTP is a refusal'
Expect (Http 'ConnectionError' (Socket 'ConnectionReset')) $true 'connection reset is a refusal'
Expect (Http 'ConnectionError' (Socket 'ConnectionAborted')) $true 'connection aborted is a refusal'
# This form is matched on its Windows detail (WSAECONNABORTED, 00002745); other platforms report another code.
if ($IsWindows) { Expect (Http 'Unknown' (IOError (Socket 'ConnectionAborted'))) $true 'aborted socket under IOException is a refusal' }

# Unrelated errors still fail the drill: the code list and the chain shape are both closed.
Expect (Http 'Unknown' (IOError (Win32 '80090325'))) $false 'SEC_E_UNTRUSTED_ROOT under IOException is not a refusal'
Expect (Http 'Unknown' (IOError (Win32 '00000005'))) $false 'access denied under IOException is not a refusal'
Expect (Http 'Unknown' (Win32 '80090327')) $false 'SSPI code without the IOException is not a refusal'
Expect (Http 'Unknown' (IOError (IOError (Win32 '80090327')))) $false 'SSPI code under a longer IOException chain is not a refusal'
Expect (Http 'ConnectionError' (IOError (Win32 '80090327'))) $false 'SSPI code with another request error kind is not a refusal'
Expect (Http 'Unknown' (IOError ([InvalidOperationException]::new('other')))) $false 'unrelated IOException is not a refusal'
Expect (Http 'NameResolutionError' (Socket 'HostNotFound')) $false 'name resolution failure is not a refusal'
Expect (Http 'ConnectionError' (Socket 'ConnectionRefused')) $false 'connection refused is not a refusal'
Expect (Http 'Unknown' (IOError (Socket 'TimedOut'))) $false 'socket timeout is not a refusal'
$timeout = Get-PackageDrillRefusal ([Threading.Tasks.TaskCanceledException]::new('timeout'))
Check (-not $timeout.Found -and -not $timeout.Refused) 'a request timeout is not an HttpRequestException and is not a refusal'

# A successful or otherwise unexpected anonymous HTTP answer fails the drill; 401 and 403 are refusals.
foreach ($status in @(401, 403)) { Check (Test-PackageDrillAnonymousStatus $status) "HTTP $status is a refusal" }
foreach ($status in @(200, 204, 301, 404, 500)) { Check (-not (Test-PackageDrillAnonymousStatus $status)) "HTTP $status is not a refusal" }

# The drill uses these rules in its probe and keeps the trusted-operator check after it.
$drillPath = Join-Path $drillFolder 'PackageDrill.ps1'
$tokens = $null; $errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($drillPath, [ref]$tokens, [ref]$errors)
Check (-not $errors) 'PackageDrill.ps1 parses'
$assignment = @($ast.FindAll({ param($node) $node -is [Management.Automation.Language.AssignmentStatementAst] -and
    $node.Left.Extent.Text -ceq '$childScript' }, $true))
Check ($assignment.Count -eq 1) 'PackageDrill.ps1 defines one probe script'
$child = $assignment[0].Right.Extent.Text
Check ($child.Contains('Get-PackageDrillRefusal $_.Exception') -and $child.Contains('Test-PackageDrillAnonymousStatus $status')) 'the probe classifies with the shared rules'
Check (-not ($child -cmatch '(?m)^\s*function\s')) 'the probe defines no rules of its own'
$rules = [IO.File]::ReadAllText((Join-Path $drillFolder 'PackageDrill.Rules.ps1'))
Check (-not ($rules -cmatch '[^\x09\x0A\x0D\x20-\x7E]')) 'the rules are plain ASCII for the fixed probe script'
$null = [Management.Automation.Language.Parser]::ParseInput($rules + [Environment]::NewLine + $child.Trim().TrimStart('{').TrimEnd('}'), [ref]$null, [ref]$errors)
Check (-not $errors) 'the composed probe script parses'
$drill = [IO.File]::ReadAllText($drillPath)
$probeAt = $drill.IndexOf('throw "Ordinary user probe failed')
$operatorAt = $drill.IndexOf("if (`$stillAvailable.data.items.Count -ne 2) { throw 'Trusted operator lost access")
Check ($probeAt -gt 0 -and $operatorAt -gt $probeAt) 'the trusted operator is checked after the probe'
