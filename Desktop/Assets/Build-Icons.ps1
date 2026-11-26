param([string]$Directory = $PSScriptRoot)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, WindowsBase, System.Xml.Linq

function Draw-Mark([string]$Source, [int]$Size, [string]$CurrentColor) {
    $doc = [System.Xml.Linq.XDocument]::Load((Join-Path $Directory $Source))
    $visual = [System.Windows.Media.DrawingVisual]::new()
    $drawing = $visual.RenderOpen()
    try {
        $scale = $Size / 24.0
        $drawing.PushTransform([System.Windows.Media.ScaleTransform]::new($scale, $scale))
        foreach ($shape in $doc.Root.Elements()) {
            if ($shape.Name.LocalName -eq 'path') {
                $width = [double]$shape.Attribute('stroke-width').Value
                $color = $shape.Attribute('stroke').Value
                if ($color -eq 'currentColor') { $color = $CurrentColor }
                $brush = [System.Windows.Media.SolidColorBrush]::new([System.Windows.Media.ColorConverter]::ConvertFromString($color))
                if ($opacity = $shape.Attribute('stroke-opacity')) { $brush.Opacity = [double]$opacity.Value }
                $pen = [System.Windows.Media.Pen]::new($brush, $width)
                $pen.StartLineCap = $pen.EndLineCap = $pen.DashCap = 'Round'
                $pen.LineJoin = 'Round'
                $geometry = [System.Windows.Media.Geometry]::Parse($shape.Attribute('d').Value)
                if ($dash = $shape.Attribute('stroke-dasharray')) {
                    $flat = $geometry.GetFlattenedPathGeometry(0.01, 'Absolute').Figures[0]
                    $last = $flat.StartPoint
                    $length = 0.0
                    foreach ($segment in $flat.Segments) {
                        $points = if ($segment -is [System.Windows.Media.PolyLineSegment]) { $segment.Points } else { $segment.Point }
                        foreach ($point in $points) {
                            $length += ($point - $last).Length
                            $last = $point
                        }
                    }
                    $factor = $length / ($width * [double]$shape.Attribute('pathLength').Value)
                    $pattern = [double[]]($dash.Value -split '\s+' | ForEach-Object { [double]$_ * $factor })
                    $pen.DashStyle = [System.Windows.Media.DashStyle]::new($pattern, 0)
                }
                $drawing.DrawGeometry($null, $pen, $geometry)
            }
            elseif ($shape.Name.LocalName -eq 'circle') {
                $color = $shape.Attribute('fill').Value
                if ($color -eq 'currentColor') { $color = $CurrentColor }
                $brush = [System.Windows.Media.SolidColorBrush]::new([System.Windows.Media.ColorConverter]::ConvertFromString($color))
                $center = [System.Windows.Point]::new([double]$shape.Attribute('cx').Value, [double]$shape.Attribute('cy').Value)
                $radius = [double]$shape.Attribute('r').Value
                $drawing.DrawEllipse($brush, $null, $center, $radius, $radius)
            }
        }
        $drawing.Pop()
    }
    finally { $drawing.Close() }

    $bmp = [System.Windows.Media.Imaging.RenderTargetBitmap]::new($Size, $Size, 96, 96, [System.Windows.Media.PixelFormats]::Pbgra32)
    $bmp.Render($visual)
    $png = [System.Windows.Media.Imaging.PngBitmapEncoder]::new()
    $png.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($bmp))
    $stream = [System.IO.MemoryStream]::new()
    try {
        $png.Save($stream)
        return ,$stream.ToArray()
    }
    finally { $stream.Dispose() }
}

function Write-Icon([string]$Name, [string]$Source, [int[]]$Sizes, [string]$Color) {
    $frames = foreach ($size in $Sizes) { ,(Draw-Mark $Source $size $Color) }
    $stream = [System.IO.File]::Create((Join-Path $Directory $Name))
    $writer = [System.IO.BinaryWriter]::new($stream)
    try {
        $writer.Write([uint16]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]$Sizes.Length)
        $offset = 6 + 16 * $Sizes.Length
        for ($i = 0; $i -lt $Sizes.Length; $i++) {
            $dimension = [byte]($Sizes[$i] % 256)
            $writer.Write($dimension)
            $writer.Write($dimension)
            $writer.Write([uint16]0)
            $writer.Write([uint16]1)
            $writer.Write([uint16]32)
            $writer.Write([uint32]$frames[$i].Length)
            $writer.Write([uint32]$offset)
            $offset += $frames[$i].Length
        }
        foreach ($frame in $frames) { $writer.Write([byte[]]$frame) }
    }
    finally { $writer.Dispose() }
}

Write-Icon 'tray-dark.ico' 'antigravity_tray_dark.svg' (16, 20, 24, 32, 48) ''
Write-Icon 'tray-light.ico' 'antigravity_tray_light.svg' (16, 20, 24, 32, 48) ''
$current = 'antigravity_tray_currentcolor.svg'
Write-Icon 'QuotaMonitor.ico' $current (16, 20, 24, 32, 48, 64, 128, 256) '#0C8F98'
[System.IO.File]::WriteAllBytes((Join-Path $Directory 'header-mark.png'), (Draw-Mark $current 72 '#FFFFFF'))
