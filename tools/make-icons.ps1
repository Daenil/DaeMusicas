# Gera o icone do programa (.ico). Rodar so quando quiser mudar o desenho.
$root = Split-Path $PSScriptRoot -Parent
Add-Type -AssemblyName System.Drawing

function New-Logo([int]$size) {
  $bmp = New-Object System.Drawing.Bitmap $size, $size
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $g.SmoothingMode = 'AntiAlias'
  $s = $size / 256.0
  $shape = New-Object System.Drawing.Drawing2D.GraphicsPath
  $d = 112 * $s
  $shape.AddArc(0, 0, $d, $d, 180, 90)
  $shape.AddArc($size - $d, 0, $d, $d, 270, 90)
  $shape.AddArc($size - $d, $size - $d, $d, $d, 0, 90)
  $shape.AddArc(0, $size - $d, $d, $d, 90, 90)
  $shape.CloseFigure()
  $g.FillPath((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(139, 92, 246))), $shape)
  $triangle = [System.Drawing.PointF[]]@(
    (New-Object System.Drawing.PointF (92 * $s), (66 * $s)),
    (New-Object System.Drawing.PointF (196 * $s), (128 * $s)),
    (New-Object System.Drawing.PointF (92 * $s), (190 * $s)))
  $g.FillPolygon([System.Drawing.Brushes]::White, $triangle)
  $g.Dispose()
  $bmp
}

# .ico com PNGs embutidos
$sizes = 16, 20, 24, 32, 48, 64, 256
$images = foreach ($size in $sizes) {
  $bmp = New-Logo $size
  $ms = New-Object IO.MemoryStream
  $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
  $bmp.Dispose()
  , $ms.ToArray()
}
$out = New-Object IO.MemoryStream
$w = New-Object IO.BinaryWriter $out
$w.Write([int16]0); $w.Write([int16]1); $w.Write([int16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
  $dim = [byte]($sizes[$i] % 256)
  $w.Write($dim); $w.Write($dim); $w.Write([byte]0); $w.Write([byte]0)
  $w.Write([int16]1); $w.Write([int16]32)
  $w.Write([int]$images[$i].Length); $w.Write([int]$offset)
  $offset += $images[$i].Length
}
foreach ($image in $images) { $w.Write([byte[]]$image) }
[IO.File]::WriteAllBytes((Join-Path $root 'src\DaeMusicas\daemusicas.ico'), $out.ToArray())
