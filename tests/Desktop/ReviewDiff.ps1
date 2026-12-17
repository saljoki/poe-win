#Requires -Version 7.4
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/../../src/Poe.Desktop/ReviewDiff.ps1"

$patch = @'
diff --git a/src/a b file.txt b/src/a b file.txt
index 1111111..2222222 100644
--- a/src/a b file.txt
+++ b/src/a b file.txt
@@ -9,3 +12,3 @@ note
 context
--- starts with two dashes
+++ starts with two pluses
 tail
@@ -250 +251,2 @@
-last
+at end
+new end
\ No newline at end of file
diff --git "a/docs/caf\303\251.txt" "b/docs/caf\303\251.txt"
deleted file mode 100644
--- "a/docs/caf\303\251.txt"
+++ /dev/null
@@ -1 +0,0 @@
-delete
diff --git a/docs/old name.txt b/docs/new name.txt
similarity index 100%
rename from docs/old name.txt
rename to docs/new name.txt
diff --git a/scripts/tool.sh b/scripts/tool.sh
old mode 100644
new mode 100755
'@
$patch = $patch.ReplaceLineEndings("`n").Replace('+++ b/src/a b file.txt', "+++ b/src/a b file.txt`t")
$patch = $patch.Replace('+++ starts with two pluses', "+++ starts with two pluses`r") + "`n"
$files = @(ConvertTo-PoeDiffFiles $patch)

if ($files.Count -ne 4 -or $files[0].Path -cne 'src/a b file.txt' -or
    $files[0].Status -cne 'M' -or $files[0].Added -ne 3 -or $files[0].Removed -ne 2) {
    throw 'Files with spaces and change counts did not survive diff projection.'
}
$rows = $files[0].Rows
if ($rows.Count -ne 10 -or
    $rows[0].Kind -cne 'Hunk' -or $rows[0].Text -cne '@@ -9,3 +12,3 @@ note' -or
    $rows[1].Old -cne '9' -or $rows[1].New -cne '12' -or
    $rows[2].Old -cne '10' -or $rows[2].New -cne '' -or $rows[2].Kind -cne 'Removed' -or
    $rows[3].Old -cne '' -or $rows[3].New -cne '13' -or $rows[3].Kind -cne 'Added' -or
    $rows[3].Text -cne "+++ starts with two pluses`r" -or
    $rows[6].Old -cne '250' -or $rows[7].New -cne '251' -or $rows[8].New -cne '252' -or
    $rows[9].Kind -cne 'Metadata' -or $rows[9].Text -cne '\ No newline at end of file' -or
    $rows[9].Old -cne '' -or $rows[9].New -cne '') {
    throw 'The diff lost line numbers or confused patch content with file headers.'
}
'PASS multi-hunk diff with line numbers and change markers'

if ($files[1].Status -cne 'D' -or $files[1].Path -cne '"docs/caf\303\251.txt"' -or
    $files[1].Removed -ne 1 -or $files[1].Rows[-1].Old -cne '1' -or
    $files[2].Status -cne 'R' -or $files[2].Path -cne 'docs/new name.txt' -or
    $files[2].Description -cne 'Renamed: docs/new name.txt' -or
    $files[3].Path -cne 'scripts/tool.sh' -or $files[3].Rows[-1].Text -cne 'new mode 100755') {
    throw 'The file list lost deleted, renamed, or mode-only changes.'
}
'PASS quoted, renamed, deleted and mode-only files'
