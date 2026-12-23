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

function Check-Refused($Brief, [string]$Reason, [string]$Marker, [string]$Name) {
    Check ($Brief.Blocked -and !$Brief.Text -and !$Brief.Checks.Count -and
        $Brief.Reason.StartsWith($Reason) -and !$Brief.Reason.Contains($Marker)) $Name
}

foreach ($surrogate in [char]0xD800, [char]0xDFFF) {
    $invalid = 'invalid' + $surrogate + 'text'
    Check-Refused (New-PoeReviewBrief $s $invalid) 'Invalid Unicode' $invalid 'refuses malformed focus without throwing'
    Check-Refused (New-PoeReviewBrief (Source ($patch + $invalid))) 'Invalid Unicode' $invalid 'refuses malformed patch without throwing'
}
foreach ($codePoint in 0x2028, 0x2029, 0x115F, 0x1160, 0x3164, 0xFFA0, 0x061C, 0x200B, 0x200C, 0x200D, 0x200E, 0x200F, 0x202E, 0x2060, 0x2064, 0x2069, 0xFEFF, 0xE0001, 0xE0049, 0xE0047, 0xE007F) {
    $character = [char]::ConvertFromUtf32($codePoint)
    $unsafe = 'display' + $character + 'text'
    $r = New-PoeReviewBrief (Source $patch.Replace('debugger;', $unsafe))
    Check-Refused $r 'Control or invisible format' $unsafe ('refuses U+{0:X4} in patch' -f $codePoint)
}
$r = New-PoeReviewBrief $s "display`u{200B}text"
Check-Refused $r 'Control or invisible format' "display`u{200B}text" 'refuses invisible format in focus'

$credentialFixtures = [ordered]@{
    'AWS access key' = 'AKIA' + ('0' * 16)
    'AWS secret key' = 'aws_secret_access_key = fixture_only_value'
    'URL user info' = 'https://fixture:example@invalid.test/'
    'URL token' = 'https://fixture-token@invalid.test/'
    'Stripe secret' = 'sk_live_' + ('0' * 24)
    'Stripe restricted key' = 'rk_live_' + ('0' * 24)
    'GitLab token' = 'glpat-' + ('0' * 20)
    'GitHub installation token' = 'ghs_1234567_eyJhbGciOiJSUzI1NiJ9.eyJpc3MiOiJmaXh0dXJlIn0.c2lnbmF0dXJl'
    'npm token' = 'npm_' + ('0' * 36)
    'Google access token' = 'ya29.' + ('x' * 32)
    'Slack webhook' = 'https://hooks.slack.com/' + 'services/T00000/B00000/fixture'
    'Basic authorization' = 'Authorization: Basic Zml4dHVyZQ=='
    'C# authorization' = 'headers.Add("Authorization", "Bearer fixture-only-token");'
    'Slack bot token' = 'xoxb-' + ('0' * 20)
    'JWT' = 'eyJzdWIiOiJmaXh0dXJlIn0.eyJzdWIiOiJmaXh0dXJlIn0.fixture_signature'
    'Azure account key' = 'AccountKey=fixture-only-key=='
    'client secret' = 'client_secret: "fixture-only-secret"'
    'Authorization bearer' = 'Authorization: Bearer fixture-only-token'
}
foreach ($fixture in $credentialFixtures.GetEnumerator()) {
    $r = New-PoeReviewBrief (Source $patch.Replace('-debugger;', '-' + $fixture.Value))
    Check-Refused $r 'Possible sensitive' $fixture.Value "refuses $($fixture.Key) in deleted text"
    Check-Refused (New-PoeReviewBrief $s $fixture.Value) 'Possible sensitive' $fixture.Value "refuses $($fixture.Key) in focus"
}
foreach ($path in '.git-credentials', '.aws/credentials', 'id_ecdsa', 'fixture.p12', '.netrc', '.pypirc',
    'credentials.json', 'sub/app.jks', 'debug.keystore', 'id_dsa', 'test.ppk', '.kube/config',
    'sub/.docker/config.json', 'terraform.tfstate', '.htpasswd') {
    $r = New-PoeReviewBrief (Source $patch.Replace('my test.js', $path))
    Check-Refused $r 'Possible sensitive' $path "refuses credential path $path"
}
$r = New-PoeReviewBrief (Source "diff --git a/.git-credentials b/ordinary.txt`nsimilarity index 100%`nrename from .git-credentials`nrename to ordinary.txt")
Check-Refused $r 'Possible sensitive' '.git-credentials' 'refuses renamed credential file without hunks'

$safe = $patch.Replace('my test.js', 'test/credentials.json.example')
Check (!(New-PoeReviewBrief (Source $safe) 'See https://example.test/path/@name for the npm_config_user_agent change').Blocked) 'permits ordinary URLs and similar file names'

$focus = 'Check escaping'
$base = $patch.Replace('<<<<<<< HEAD', '')
$r = New-PoeReviewBrief (Source $base) $focus
$encoder = [Text.Encodings.Web.JavaScriptEncoder]::UnsafeRelaxedJsonEscaping
$baseSize = [Text.Encoding]::UTF8.GetByteCount([Text.Json.JsonEncodedText]::Encode($r.Text, $encoder).Value)
$remaining = 16384 - $baseSize
$fill = ('"\' * [int][Math]::Floor($remaining / 4)) + ('x' * ($remaining % 4))
$exact = Source ($base + $fill)
$r = New-PoeReviewBrief $exact $focus
Check (!$r.Blocked -and $r.Text.EndsWith($fill) -and
    [Text.Encoding]::UTF8.GetByteCount([Text.Json.JsonEncodedText]::Encode($r.Text, $encoder).Value) -eq 16384) 'exact encoded message limit'
$r = New-PoeReviewBrief (Source ($exact.Patch + 'x')) $focus
Check-Refused $r 'The complete review context exceeds the 16 KiB' $fill 'refuses escaped content one byte over the message limit'
$r = New-PoeReviewBrief $exact ($focus + 'x')
Check-Refused $r 'The complete review context exceeds the 16 KiB' $fill 'focus adds to the encoded message limit'
$r = New-PoeReviewBrief (Source ($base.PadRight(16384, 'x')))
Check-Refused $r 'The complete review context exceeds the 16 KiB' $base 'raw size includes the instructions and scope'
$s.Patch += 'a'
Check ((New-PoeReviewBrief $s).Blocked) 'hash mismatch'
$original = $env:PATH
$originalModulePath = $env:PSModulePath
$tmp = [IO.Directory]::CreateTempSubdirectory('poe-cli-fixture-')
try {
    [IO.File]::WriteAllText((Join-Path $tmp.FullName 'codex.ps1'), 'throw "must not launch"')
    $requiredModule = [IO.Directory]::CreateDirectory((Join-Path $tmp.FullName 'PoeReviewRequired'))
    $usingModule = Join-Path $tmp.FullName 'PoeReviewUsing.psm1'
    foreach ($module in $usingModule, (Join-Path $requiredModule.FullName 'PoeReviewRequired.psm1')) {
        $markerPath = ($module + '.loaded').Replace("'", "''")
        [IO.File]::WriteAllText($module, "[IO.File]::WriteAllText('$markerPath', 'loaded')")
    }
    [IO.File]::WriteAllText((Join-Path $tmp.FullName 'claude.ps1'), @'
using module ./PoeReviewUsing.psm1
#requires -Modules PoeReviewRequired
throw 'must not launch'
'@)
    $env:PATH = $tmp.FullName
    $env:PSModulePath = $tmp.FullName + [IO.Path]::PathSeparator + $originalModulePath
    $clients = @(Get-PoeDesktopClients)
    Check ($clients.Count -eq 3 -and $clients[0].Contains('launcher found, not enrolled') -and
        $clients[1].Contains('launcher found, not enrolled') -and $clients[2].Contains('not on PATH')) 'finds local launchers without starting them'
    Check (!(Get-ChildItem -LiteralPath $tmp.FullName -Recurse -Filter '*.loaded') -and
        !(Get-Module PoeReviewUsing, PoeReviewRequired)) 'launcher detection does not load declared modules'
} finally {
    $env:PATH = $original
    $env:PSModulePath = $originalModulePath
    $tmp.Delete($true)
}
