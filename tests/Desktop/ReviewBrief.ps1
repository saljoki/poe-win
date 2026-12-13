#Requires -Version 7.4
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/../../src/Poe.Desktop/ReviewBrief.ps1"

function Source([string]$Patch) {
    $bytes = [Text.Encoding]::UTF8.GetBytes($Patch)
    [pscustomobject]@{Head = 'a'*40; Scope = 'Staged'; Patch = $Patch
        Sha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()}
}
function Check([bool]$Pass, [string]$Name) {
    if (!$Pass) { throw "FAIL $Name" }
    "PASS $Name"
}
$patch = @'
diff --git a/my test.js b/my test.js
--- a/my test.js
+++ b/my test.js
@@ -10,2 +10,3 @@
-debugger;
 context
+it.only('demo', () => {});
+debugger;
@@ -39,0 +41 @@
+<<<<<<< HEAD
'@
$s = Source $patch
$r = New-PoeReviewBrief -Source $s -Focus 'Check scope'
Check (!$r.Blocked -and $r.Text.EndsWith($patch) -and $r.Text.Contains('Check scope')) 'preview preserves full snapshot'
Check ($r.Checks.Count -eq 4 -and $r.Checks[0].Contains('+3  -1') -and
    $r.Checks[1].StartsWith('my test.js:11  focused') -and $r.Checks[2].Contains(':12  debugger') -and
    $r.Checks[3].Contains(':41  possible')) 'new line numbers, hunks, ignored deletions'
$marker = 'ghp_' + ('z' * 22)
foreach ($unsafe in @($patch.Replace('debugger;', $marker), $patch.Replace('my test.js', '.env.local'),
    "$patch`nGIT binary patch", "$patch`n+`u{202e}", "$patch`n+abc`0", "$patch`nBinary files x and y differ", "$patch`nnew mode 160000")) {
    $r = New-PoeReviewBrief -Source (Source $unsafe)
    Check ($r.Blocked -and !$r.Text -and !$r.Checks.Count -and !$r.Reason.Contains($marker)) 'blocked content withheld'
}
Check ((New-PoeReviewBrief $s $marker).Blocked) 'screen operator focus'
Check (!(New-PoeReviewBrief $s ('é'*2048)).Blocked) 'exact focus byte limit'
Check ((New-PoeReviewBrief $s ('é'*2049)).Blocked) 'oversized focus'
$full = $patch.PadRight(262144, 'x')
Check (!(New-PoeReviewBrief (Source $full)).Blocked) 'exact patch byte limit'
Check ((New-PoeReviewBrief (Source ($full+'x'))).Blocked) 'oversized patch'
$s.Patch += 'a'
Check ((New-PoeReviewBrief $s).Blocked) 'hash mismatch'
$original = $env:PATH
$tmp = [IO.Directory]::CreateTempSubdirectory('poe-cli-fixture-')
try {
    [IO.File]::WriteAllText((Join-Path $tmp.FullName 'codex.ps1'), 'throw "must not launch"')
    $env:PATH = $tmp.FullName
    $clients = @(Get-PoeDesktopClients)
    Check ($clients.Count -eq 3 -and $clients[1].Contains('launcher found, not enrolled') -and
        $clients[0].Contains('not on PATH')) 'finds local launcher without starting it'
} finally {
    $env:PATH = $original
    $tmp.Delete($true)
}
