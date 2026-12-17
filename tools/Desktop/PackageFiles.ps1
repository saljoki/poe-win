$desktopScripts = @(
    'BackgroundReview.ps1'
    'Capture.ps1'
    'DesktopDiff.ps1'
    'ReviewBrief.ps1'
    'ReviewDiff.ps1'
    'ReviewSource.ps1'
    'RoundtableTransport.ps1'
    'RoundtableUi.ps1'
    'Start-PoeDesktop.ps1'
)
$desktopFiles = $desktopScripts + @('Desktop.xaml', 'Poe.Desktop.Host.exe')
$desktopManifest = 'package.json'

function Assert-PoeDesktopFileNames([string[]]$Actual, [string[]]$Expected) {
    $remaining = [Collections.Generic.HashSet[string]]::new($Expected, [StringComparer]::Ordinal)
    foreach ($name in $Actual) {
        if (!$remaining.Remove($name)) { throw 'The Desktop package contains an unexpected or duplicate file name.' }
    }
    if ($remaining.Count) { throw 'The Desktop package is missing a required file.' }
}
