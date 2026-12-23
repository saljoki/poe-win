#Requires -Version 7.4
function New-PoeStoreManifest {
    param(
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][string]$Publisher,
        [Parameter(Mandatory)][string]$PublisherDisplayName,
        [Parameter(Mandatory)][string]$DisplayName,
        [Parameter(Mandatory)][string]$Version
    )
    if ($Name -cnotmatch '\A[A-Za-z0-9.-]{3,50}\z' -or $Publisher -cnotmatch '\ACN=[^\p{Cc}]{1,8189}\z' -or
        @($PublisherDisplayName, $DisplayName).Where({
            $_ -match '\p{Cc}|\Ams-resource:' -or $_.Trim() -ne $_ -or !$_.Trim() -or $_.Length -gt 256
        }).Count) { throw 'Check the reserved product name and Partner Center identity fields.' }
    if ($Version -cnotmatch '\A[1-9][0-9]{0,4}(?:\.(?:0|[1-9][0-9]{0,4})){2}\.0\z' -or
        @($Version.Split('.').Where({ [int]$_ -gt 65535 })).Count) {
        throw 'Use a Store version M.m.build.0 with nonzero major and components at most 65535.'
    }
    $xml = [xml][IO.File]::ReadAllText((Join-Path $PSScriptRoot 'AppxManifest.xml'))
    $xml.Package.Identity.Name = $Name
    $xml.Package.Identity.Publisher = $Publisher
    $xml.Package.Identity.Version = $Version
    $xml.Package.Properties.DisplayName = $DisplayName
    $xml.Package.Properties.PublisherDisplayName = $PublisherDisplayName
    $xml.Package.Applications.Application.VisualElements.DisplayName = $DisplayName
    $xml
}

function New-PoeStoreAssets([string]$Directory) {
    Add-Type -AssemblyName System.Drawing
    [void][IO.Directory]::CreateDirectory($Directory)
    # A single P with a speech bubble counter, using the WPF sidebar and action colors.
    foreach ($pair in @{ Small = 44; Store = 50; Tile = 150 }.GetEnumerator()) {
        $size = $pair.Value
        $image = [Drawing.Bitmap]::new($size, $size)
        $surface = [Drawing.Graphics]::FromImage($image)
        $accent = [Drawing.SolidBrush]::new([Drawing.Color]::FromArgb(38,92,229))
        try {
            $surface.Clear([Drawing.Color]::FromArgb(24,33,48))
            $surface.SmoothingMode = 'AntiAlias'
            $surface.ScaleTransform($size / 100, $size / 100)
            $surface.FillRectangle([Drawing.Brushes]::White, 26, 18, 15, 65)
            $surface.FillRectangle([Drawing.Brushes]::White, 34, 18, 21, 46)
            $surface.FillEllipse([Drawing.Brushes]::White, 32, 18, 46, 46)
            $surface.FillRectangle($accent, 41, 32, 14, 18)
            $surface.FillEllipse($accent, 46, 32, 18, 18)
            $surface.FillPolygon($accent, [Drawing.Point[]]@(
                [Drawing.Point]::new(41,47), [Drawing.Point]::new(52,47), [Drawing.Point]::new(41,56)))
            $image.Save((Join-Path $Directory ($pair.Key + '.png')), [Drawing.Imaging.ImageFormat]::Png)
        } finally { $accent.Dispose(); $surface.Dispose(); $image.Dispose() }
    }
}

function Get-PoeMakeAppx {
    $kits = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Windows Kits\10\bin'
    foreach ($dir in (Get-ChildItem -LiteralPath $kits -Directory |
        Where-Object Name -Match '^10\.0\.[0-9]+\.0$' | Sort-Object { [version]$_.Name } -Descending)) {
        $tool = Join-Path $dir.FullName 'x64\makeappx.exe'
        if ([IO.File]::Exists($tool)) { return $tool }
    }
    throw 'The build machine requires the Windows SDK x64 MakeAppx tool.'
}

# MakeAppx generates its own block map and content types. Compare every input to the packed bytes.
function Assert-PoeStorePackage([string]$Path, [string]$Layout) {
    $inputs = $desktopFiles + @($desktopManifest, 'PoeDesktop.exe', 'AppxManifest.xml',
        'Assets/Small.png', 'Assets/Store.png', 'Assets/Tile.png')
    $zip = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        Assert-PoeDesktopFileNames @($zip.Entries | ForEach-Object FullName) ($inputs + @('AppxBlockMap.xml','[Content_Types].xml'))
        foreach ($name in $inputs) {
            $source = Get-FileHash -LiteralPath (Join-Path $Layout $name)
            $stream = $zip.GetEntry($name).Open()
            try { $packed = Get-FileHash -InputStream $stream }
            finally { $stream.Dispose() }
            if ($source.Hash -cne $packed.Hash) { throw "MSIX payload mismatch for $name." }
        }
    } finally { $zip.Dispose() }
}
