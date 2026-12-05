# Draws the app icon (a gold video camera on a transparent background, as wide as the square) at every size
# Windows uses, with edges snapped to whole pixels so the small sizes stay sharp, and writes two icons to
# RtspRecorder\Assets:
#   app.ico            the camera with a black lens
#   app-recording.ico  the same camera with a larger red lens ringed in black (the tray icon while recording)
# Each has BMP frames up to 48 px and PNG above. Run it with Windows PowerShell after changing the drawing below.
param([string]$Out = (Join-Path $PSScriptRoot 'RtspRecorder\Assets'))
Add-Type -AssemblyName PresentationCore, WindowsBase
New-Item -ItemType Directory -Force $Out | Out-Null

function Brush([string]$hex) { $b = New-Object System.Windows.Media.SolidColorBrush ([System.Windows.Media.ColorConverter]::ConvertFromString($hex)); $b.Freeze(); $b }
$black = Brush '#0E0E0E'; $gold = Brush '#E8B33A'; $redBrush = Brush '#FF0000'
function Snap([double]$v) { [math]::Round($v, [MidpointRounding]::AwayFromZero) }

function Render([int]$n, [bool]$recording) {
    $s = $n / 64.0
    $dv = New-Object System.Windows.Media.DrawingVisual
    $dc = $dv.RenderOpen()
    # Camera body (64-unit design: x 3-43, y 15-49, corners 7).
    $bx0 = Snap (3 * $s); $bx1 = Snap (43 * $s); $by0 = Snap (15 * $s); $by1 = Snap (49 * $s)
    $radius = [math]::Max(1.0, 7 * $s)
    $dc.DrawRoundedRectangle($gold, $null, (New-Object System.Windows.Rect $bx0, $by0, ($bx1 - $bx0), ($by1 - $by0)), $radius, $radius)
    # Lens end (x 45-61, wide side y 17-47, narrow side y 27-37), at least a pixel clear of the body.
    $tx0 = [math]::Max((Snap (45 * $s)), $bx1 + [math]::Max(1, (Snap (2 * $s))))
    $tx1 = Snap (61 * $s); $ty0 = Snap (17 * $s); $ty1 = Snap (47 * $s); $ny0 = Snap (27 * $s); $ny1 = Snap (37 * $s)
    $fig = New-Object System.Windows.Media.PathFigure
    $fig.StartPoint = New-Object System.Windows.Point $tx0, $ny0
    $fig.IsClosed = $true
    foreach ($pt in @(@($tx1, $ty0), @($tx1, $ty1), @($tx0, $ny1))) {
        $fig.Segments.Add((New-Object System.Windows.Media.LineSegment (New-Object System.Windows.Point $pt[0], $pt[1]), $true))
    }
    $geo = New-Object System.Windows.Media.PathGeometry
    $geo.Figures.Add($fig)
    $dc.DrawGeometry($gold, $null, $geo)
    $centre = New-Object System.Windows.Point (($bx0 + $bx1) / 2.0), (($by0 + $by1) / 2.0)
    if ($recording) {
        # Red lens (radius 10.5 of 64) in a black ring (radius 12), the ring at least a pixel wide.
        $ring = [math]::Max(2.0, (Snap (12 * $s)))
        $dot = $ring - [math]::Max(1.0, (Snap (1.5 * $s)))
        $dc.DrawEllipse($black, $null, $centre, $ring, $ring)
        $dc.DrawEllipse($redBrush, $null, $centre, $dot, $dot)
    }
    else {
        # Black lens (radius 8 of 64).
        $r = [math]::Max(1.0, (Snap (8 * $s)))
        $dc.DrawEllipse($black, $null, $centre, $r, $r)
    }
    $dc.Close()
    $bmp = New-Object System.Windows.Media.Imaging.RenderTargetBitmap $n, $n, 96, 96, ([System.Windows.Media.PixelFormats]::Pbgra32)
    $bmp.Render($dv)
    # Icons store straight (not premultiplied) alpha.
    $straight = New-Object System.Windows.Media.Imaging.FormatConvertedBitmap $bmp, ([System.Windows.Media.PixelFormats]::Bgra32), $null, 0
    $straight.Freeze()
    $straight
}

function PngBytes($bmp) {
    $enc = New-Object System.Windows.Media.Imaging.PngBitmapEncoder
    $enc.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($bmp))
    $ms = New-Object System.IO.MemoryStream
    $enc.Save($ms)
    , $ms.ToArray()
}

# A 32-bit icon frame: BITMAPINFOHEADER (height doubled), BGRA rows bottom-up, then the AND mask (a bit per
# pixel, rows padded to 4 bytes, set where the pixel is fully transparent) for programs that ignore alpha.
function BmpBytes($bmp, [int]$n) {
    $stride = $n * 4
    $px = New-Object byte[] ($stride * $n)
    $bmp.CopyPixels($px, $stride, 0)
    $maskRow = [int]([math]::Ceiling($n / 32.0) * 4)
    $mask = New-Object byte[] ($maskRow * $n)
    for ($y = 0; $y -lt $n; $y++) {
        $row = ($n - 1 - $y) * $maskRow
        for ($x = 0; $x -lt $n; $x++) {
            if ($px[$y * $stride + $x * 4 + 3] -eq 0) { $mask[$row + ($x -shr 3)] = $mask[$row + ($x -shr 3)] -bor (0x80 -shr ($x -band 7)) }
        }
    }
    $ms = New-Object System.IO.MemoryStream
    $w = New-Object System.IO.BinaryWriter $ms
    $w.Write([int]40); $w.Write([int]$n); $w.Write([int]($n * 2)); $w.Write([int16]1); $w.Write([int16]32)
    $w.Write([int]0); $w.Write([int]($stride * $n + $maskRow * $n)); $w.Write([int]0); $w.Write([int]0); $w.Write([int]0); $w.Write([int]0)
    for ($y = $n - 1; $y -ge 0; $y--) { $w.Write($px, $y * $stride, $stride) }
    $w.Write($mask)
    $w.Flush()
    , $ms.ToArray()
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 96, 128, 256
foreach ($icon in @(@('app.ico', $false), @('app-recording.ico', $true))) {
    $frames = @()
    foreach ($n in $sizes) {
        $bmp = Render $n $icon[1]
        if ($n -le 48) { [byte[]]$data = BmpBytes $bmp $n } else { [byte[]]$data = PngBytes $bmp }
        $frames += , @($n, $data)
    }

    $ico = New-Object System.IO.MemoryStream
    $w = New-Object System.IO.BinaryWriter $ico
    $w.Write([int16]0); $w.Write([int16]1); $w.Write([int16]$frames.Count)
    $offset = 6 + 16 * $frames.Count
    foreach ($f in $frames) {
        $n = $f[0]; $len = $f[1].Length
        $w.Write([byte]($(if ($n -ge 256) { 0 } else { $n }))); $w.Write([byte]($(if ($n -ge 256) { 0 } else { $n })))
        $w.Write([byte]0); $w.Write([byte]0); $w.Write([int16]1); $w.Write([int16]32); $w.Write([int]$len); $w.Write([int]$offset)
        $offset += $len
    }
    foreach ($f in $frames) { $w.Write($f[1]) }
    $w.Flush()
    [IO.File]::WriteAllBytes((Join-Path $Out $icon[0]), $ico.ToArray())
    "{0}: {1} sizes, {2:0} KB" -f $icon[0], $frames.Count, ($ico.Length / 1KB)
}
