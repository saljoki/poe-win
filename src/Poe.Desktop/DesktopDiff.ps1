#Requires -Version 7.4

function New-PoeDiffDocument {
    param($File, $View)

    $document = [Windows.Documents.FlowDocument]::new()
    $document.PagePadding = [Windows.Thickness]::new(0)
    $document.FontFamily = $View.FontFamily
    $document.FontSize = $View.FontSize
    $document.LineHeight = 21
    $document.LineStackingStrategy = 'BlockLineHeight'

    $colors = @{
        Added = @('#EAF7EE', '#16482D')
        Removed = @('#FCECEE', '#791F2B')
        Hunk = @('#EDF3FF', '#284782')
        Metadata = @('#F5F7FA', '#526176')
        Context = @('#FFFFFF', '#182130')
    }
    $brushes = @{}
    foreach ($kind in $colors.Keys) {
        $brushes[$kind] = foreach ($color in $colors[$kind]) {
            $brush = [Windows.Media.BrushConverter]::new().ConvertFromString($color)
            $brush.Freeze()
            $brush
        }
    }
    $gutter = [Windows.Media.BrushConverter]::new().ConvertFromString('#526176')
    $typeface = [Windows.Media.Typeface]::new($View.FontFamily, $View.FontStyle, $View.FontWeight, $View.FontStretch)
    $dpi = [Windows.Media.VisualTreeHelper]::GetDpi($View).PixelsPerDip
    $culture = [Globalization.CultureInfo]::CurrentCulture
    $digits = 4
    foreach ($row in $File.Rows) {
        $digits = [Math]::Max($digits, [Math]::Max($row.Old.Length, $row.New.Length))
    }

    $width = 0.0
    foreach ($row in $File.Rows) {
        $prefix = '  ' + $row.Old.PadLeft($digits) + '  ' + $row.New.PadLeft($digits) + '   '
        $text = $row.Text.Replace([string][char]13, '␍')
        $line = [Windows.Documents.Paragraph]::new()
        $line.Margin = [Windows.Thickness]::new(0)
        $line.Background = $brushes[$row.Kind][0]
        $line.Foreground = $brushes[$row.Kind][1]

        $number = [Windows.Documents.Run]::new($prefix)
        $number.Foreground = $gutter
        $line.Inlines.Add($number)
        $line.Inlines.Add([Windows.Documents.Run]::new($text))
        $document.Blocks.Add($line)

        $measure = [Windows.Media.FormattedText]::new(
            $prefix + $text, $culture, [Windows.FlowDirection]::LeftToRight,
            $typeface, $View.FontSize, $line.Foreground, $dpi
        )
        $width = [Math]::Max($width, $measure.WidthIncludingTrailingWhitespace)
    }
    $document.MinPageWidth = $width + 24
    $document
}

function Resize-PoeDiffDocument {
    param($View)

    $View.Document.PageWidth = [Math]::Max($View.Document.MinPageWidth, $View.ActualWidth - 18)
}
