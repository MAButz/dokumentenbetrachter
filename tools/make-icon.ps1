# Draws the app icon and writes all variants the projects use:
#   Dokumentenbetrachter\Assets\app.ico      window icon (Windows) and icon of the .exe
#   Dokumentenbetrachter\Assets\Icon.png     general purpose bitmap
#   Dokumentenbetrachter.Android\Icon.png    launcher icon
# Run from the repository root (Windows PowerShell):  .\tools\make-icon.ps1
Add-Type -AssemblyName System.Drawing

function New-Icon([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $g.Clear([System.Drawing.Color]::Transparent)
    $u = $size / 256.0   # the drawing is laid out on a 256 grid
    $g.ScaleTransform($u, $u)

    function RoundRect([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
        $p = New-Object System.Drawing.Drawing2D.GraphicsPath
        $d = 2 * $r
        $p.AddArc($x, $y, $d, $d, 180, 90)
        $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
        $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
        $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
        $p.CloseFigure()
        $p
    }

    # Background tile: warm red gradient
    $tile = RoundRect 8 8 240 240 54
    $bg = New-Object System.Drawing.Drawing2D.LinearGradientBrush (New-Object System.Drawing.PointF 0, 8), (New-Object System.Drawing.PointF 0, 248), `
        ([System.Drawing.Color]::FromArgb(255, 239, 83, 80)), ([System.Drawing.Color]::FromArgb(255, 183, 28, 28))
    $g.FillPath($bg, $tile)

    # Sheet of paper with a folded top right corner, on a soft shadow of the same outline
    $fold = 38
    $shadow = New-Object System.Drawing.Drawing2D.GraphicsPath
    $shadow.AddLines([System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF 67, 60), (New-Object System.Drawing.PointF (195 - $fold), 60),
        (New-Object System.Drawing.PointF 195, (60 + $fold)), (New-Object System.Drawing.PointF 195, 214),
        (New-Object System.Drawing.PointF 67, 214)))
    $shadow.CloseFigure()
    $g.FillPath((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(45, 0, 0, 0))), $shadow)

    $sheet = New-Object System.Drawing.Drawing2D.GraphicsPath
    $sheet.AddLines([System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF 62, 52), (New-Object System.Drawing.PointF (190 - $fold), 52),
        (New-Object System.Drawing.PointF 190, (52 + $fold)), (New-Object System.Drawing.PointF 190, 206),
        (New-Object System.Drawing.PointF 62, 206)))
    $sheet.CloseFigure()
    $g.FillPath([System.Drawing.Brushes]::White, $sheet)

    $corner = New-Object System.Drawing.Drawing2D.GraphicsPath
    $corner.AddLines([System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF (190 - $fold), 52), (New-Object System.Drawing.PointF 190, (52 + $fold)),
        (New-Object System.Drawing.PointF (190 - $fold), (52 + $fold))))
    $corner.CloseFigure()
    $g.FillPath((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 255, 205, 210))), $corner)

    # Lines of text
    $line = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 176, 190, 197))
    $g.FillPath($line, (RoundRect 80 76 56 11 5.5))
    $g.FillPath($line, (RoundRect 80 106 92 11 5.5))
    $g.FillPath($line, (RoundRect 80 130 92 11 5.5))
    $g.FillPath($line, (RoundRect 80 154 40 11 5.5))

    # Magnifying glass over the lower right of the sheet
    $handle = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(255, 38, 50, 56)), 20
    $handle.StartCap = 'Round'; $handle.EndCap = 'Round'
    $g.DrawLine($handle, 186, 194, 214, 222)
    $g.FillEllipse((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(235, 225, 245, 254))), 118, 126, 76, 76)
    $ring = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(255, 38, 50, 56)), 13
    $g.DrawEllipse($ring, 118, 126, 76, 76)
    $glint = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(230, 255, 255, 255)), 6
    $glint.StartCap = 'Round'; $glint.EndCap = 'Round'
    $g.DrawArc($glint, 132, 140, 48, 48, 190, 60)

    $g.Dispose()
    $bmp
}

function Save-Png($bmp, [string]$path) { $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png) }

function Get-PngBytes($bmp) {
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    , $ms.ToArray()
}

$root = Split-Path $PSScriptRoot
Save-Png (New-Icon 512) (Join-Path $root 'Dokumentenbetrachter\Assets\Icon.png')
Save-Png (New-Icon 512) (Join-Path $root 'Dokumentenbetrachter.Android\Icon.png')

# .ico with PNG-compressed entries, each size drawn on its own (sharper than scaling one bitmap)
$sizes = 16, 24, 32, 48, 64, 128, 256
$images = $sizes | ForEach-Object { , (Get-PngBytes (New-Icon $_)) }
$out = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter $out
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dim = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$images[$i].Length); $w.Write([uint32]$offset)
    $offset += $images[$i].Length
}
foreach ($image in $images) { $w.Write($image) }
[System.IO.File]::WriteAllBytes((Join-Path $root 'Dokumentenbetrachter\Assets\app.ico'), $out.ToArray())
"Icons written."
