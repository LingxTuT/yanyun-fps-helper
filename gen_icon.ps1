Add-Type -AssemblyName System.Drawing
$size = 64
$bmp = New-Object System.Drawing.Bitmap $size, $size
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$g.Clear([System.Drawing.Color]::Transparent)

# 圆角矩形路径
$r = 14
$path = New-Object System.Drawing.Drawing2D.GraphicsPath
$w = $size - 1
$path.AddArc(0, 0, $r * 2, $r * 2, 180, 90)
$path.AddArc($w - $r * 2, 0, $r * 2, $r * 2, 270, 90)
$path.AddArc($w - $r * 2, $w - $r * 2, $r * 2, $r * 2, 0, 90)
$path.AddArc(0, $w - $r * 2, $r * 2, $r * 2, 90, 90)
$path.CloseFigure()

$rect = New-Object System.Drawing.RectangleF 0, 0, $size, $size
$grad = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect, ([System.Drawing.Color]::FromArgb(255, 34, 168, 120)), ([System.Drawing.Color]::FromArgb(255, 61, 220, 151)), 45
$g.FillPath($grad, $path)

# 闪电
$pts = [System.Drawing.PointF[]]@(
  (New-Object System.Drawing.PointF 37, 8),
  (New-Object System.Drawing.PointF 17, 36),
  (New-Object System.Drawing.PointF 30, 36),
  (New-Object System.Drawing.PointF 26, 56),
  (New-Object System.Drawing.PointF 47, 27),
  (New-Object System.Drawing.PointF 34, 27)
)
$white = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::White)
$g.FillPolygon($white, $pts)
$g.Dispose()

$hIcon = $bmp.GetHicon()
$icon = [System.Drawing.Icon]::FromHandle($hIcon)
$out = Join-Path (Split-Path -Parent $MyInvocation.MyCommand.Path) 'app.ico'
$fs = [System.IO.File]::Create($out)
$icon.Save($fs)
$fs.Close()
"icon saved: $out  $((Get-Item $out).Length) bytes"
