#Requires -Version 7.4

class PoeDiffFile {
    [string]$Path
    [string]$Status = 'M'
    [string]$Description
    [int]$Added
    [int]$Removed
    [Collections.Generic.List[object]]$Rows = [Collections.Generic.List[object]]::new()
}

function Get-PoeDiffPath {
    param([string]$Path)

    # Git puts a tab after some unquoted paths. Keep its visible quoting for paths
    # containing non-printing characters so the navigator cannot display them raw.
    $Path.TrimEnd("`t") -creplace '^("?)[ab]/', '$1'
}

function Write-PoeDiffFile {
    param([PoeDiffFile]$File)

    $status = @{ M = 'Modified'; A = 'Added'; D = 'Deleted'; R = 'Renamed'; C = 'Copied' }
    $File.Description = "$($status[$File.Status]): $($File.Path)"
    $File
}

function ConvertTo-PoeDiffFiles {
    param([string]$Patch)

    $file = $null
    $oldLine = $newLine = $null
    $lines = $Patch.Split("`n")
    $count = $lines.Length - [int]($lines[-1] -ceq '')
    for ($i = 0; $i -lt $count; $i++) {
        $line = $lines[$i]
        if ($line.EndsWith([char]13)) { $line = $line.Substring(0, $line.Length - 1) }
        if ($line.StartsWith('diff --git ')) {
            if ($null -ne $file) { Write-PoeDiffFile $file }
            $file = [PoeDiffFile]::new()
            $file.Path = $line.Substring(11)
            if ($file.Path -cmatch '^a/(.+) b/\1$') {
                $file.Path = $Matches[1]
            }
            elseif ($file.Path -cmatch '^"a/(.+)" "b/\1"$') {
                $file.Path = '"' + $Matches[1] + '"'
            }
            $oldLine = $newLine = $null
            continue
        }
        if ($null -eq $file) { continue }

        $old = $new = ''
        $kind = 'Metadata'
        if ($line -cmatch '^@@ -([0-9]+)(?:,[0-9]+)? \+([0-9]+)(?:,[0-9]+)? @@') {
            $oldLine = [long]$Matches[1]
            $newLine = [long]$Matches[2]
            $kind = 'Hunk'
        }
        elseif ($null -ne $oldLine) {
            if ($line.StartsWith('+')) {
                $kind = 'Added'
                $new = [string]$newLine
                $newLine++
                $file.Added++
            }
            elseif ($line.StartsWith('-')) {
                $kind = 'Removed'
                $old = [string]$oldLine
                $oldLine++
                $file.Removed++
            }
            elseif ($line.StartsWith(' ') -or $line -ceq '') {
                $kind = 'Context'
                $old = [string]$oldLine
                $new = [string]$newLine
                $oldLine++
                $newLine++
            }
        }
        else {
            switch -CaseSensitive -Regex ($line) {
                '^--- (?!/dev/null$)(.*)' { $file.Path = Get-PoeDiffPath $Matches[1] }
                '^\+\+\+ (?!/dev/null$)(.*)' { $file.Path = Get-PoeDiffPath $Matches[1] }
                '^rename to (.*)' { $file.Status = 'R'; $file.Path = $Matches[1] }
                '^copy to (.*)' { $file.Status = 'C'; $file.Path = $Matches[1] }
                '^new file mode ' { $file.Status = 'A' }
                '^deleted file mode ' { $file.Status = 'D' }
            }
            if ($line -cmatch '^(?:index |--- |\+\+\+ )') { continue }
        }
        $file.Rows.Add([pscustomobject]@{ Kind = $kind; Old = $old; New = $new; Text = $line })
    }
    if ($null -ne $file) { Write-PoeDiffFile $file }
}
