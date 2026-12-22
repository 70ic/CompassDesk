#requires -Version 5.1
param(
    [string]$OutputIco = "",
    [string]$PreviewPng = ""
)

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing

$root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutputIco)) {
    $OutputIco = Join-Path $root "src\Shell\CompassDesk.App\Assets\CompassDesk.ico"
}
$outDir = Split-Path -Parent $OutputIco
if (-not (Test-Path $outDir)) {
    New-Item -ItemType Directory -Force -Path $outDir | Out-Null
}

function New-RoundedRectPath {
    param([float]$x, [float]$y, [float]$w, [float]$h, [float]$r)
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $path.AddArc($x, $y, $d, $d, 180, 90)
    $path.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $path.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $path.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    return $path
}

function Render-CompassBitmap {
    param([int]$Size)

    $bmp = New-Object System.Drawing.Bitmap($Size, $Size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    $s = [float]$Size
    $cx = $s / 2.0
    $cy = $s / 2.0

    # 1. 圆角深色石墨徽章底板
    $pad = $s * 0.05
    $bw = $s - $pad * 2.0
    $radius = $s * 0.23
    $bgPath = New-RoundedRectPath $pad $pad $bw $bw $radius

    $p1 = New-Object System.Drawing.PointF($pad, $pad)
    $p2 = New-Object System.Drawing.PointF(($s - $pad), ($s - $pad))
    $bgBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        $p1,
        $p2,
        [System.Drawing.Color]::FromArgb(255, 29, 34, 46),
        [System.Drawing.Color]::FromArgb(255, 16, 18, 24)
    )
    $g.FillPath($bgBrush, $bgPath)

    # 极细内描边
    $rimPenWidth = [Math]::Max(1.0, $s * 0.018)
    $rimPad = $pad + $rimPenWidth / 2.0
    $rimPath = New-RoundedRectPath $rimPad $rimPad ($s - $rimPad * 2.0) ($s - $rimPad * 2.0) ($radius - $rimPenWidth / 2.0)
    $rimPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(210, 50, 58, 76), $rimPenWidth)
    $g.DrawPath($rimPen, $rimPath)

    # 2. 罗盘外环与四向极简刻度
    $ringR = $s * 0.32
    $ringPenWidth = [Math]::Max(1.0, $s * 0.022)
    $ringPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(210, 62, 72, 94), $ringPenWidth)
    $g.DrawEllipse($ringPen, $cx - $ringR, $cy - $ringR, $ringR * 2.0, $ringR * 2.0)

    if ($Size -ge 32) {
        $tickOuter = $ringR
        $tickInner = $ringR - $s * 0.055
        $tickPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(220, 108, 158, 248), [Math]::Max(1.0, $s * 0.022))
        $tickPen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
        $tickPen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round

        $tickPenMuted = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(180, 92, 104, 128), [Math]::Max(1.0, $s * 0.018))
        $tickPenMuted.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
        $tickPenMuted.EndCap = [System.Drawing.Drawing2D.LineCap]::Round

        # N (蓝色强调), E/S/W (灰)
        $g.DrawLine($tickPen, $cx, $cy - $tickOuter, $cx, $cy - $tickInner)
        $g.DrawLine($tickPenMuted, $cx, $cy + $tickOuter, $cx, $cy + $tickInner)
        $g.DrawLine($tickPenMuted, $cx - $tickOuter, $cy, $cx - $tickInner, $cy)
        $g.DrawLine($tickPenMuted, $cx + $tickOuter, $cy, $cx + $tickInner, $cy)

        $tickPen.Dispose()
        $tickPenMuted.Dispose()
    }

    # 3. 东北方向 (45°) 双面菱形指针
    $tipLen = $s * 0.255
    $sideW = $s * 0.088

    $state = $g.Save()
    $g.TranslateTransform($cx, $cy)
    $g.RotateTransform(45.0)

    # 北指针左面（亮矢车菊蓝）
    $nLeft = [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF(0, -$tipLen)),
        (New-Object System.Drawing.PointF(-$sideW, 0)),
        (New-Object System.Drawing.PointF(0, 0))
    )
    $nLeftBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 147, 186, 255))
    $g.FillPolygon($nLeftBrush, $nLeft)

    # 北指针右面（主强调蓝）
    $nRight = [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF(0, -$tipLen)),
        (New-Object System.Drawing.PointF(0, 0)),
        (New-Object System.Drawing.PointF($sideW, 0))
    )
    $nRightBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 92, 142, 240))
    $g.FillPolygon($nRightBrush, $nRight)

    # 南指针左面（冷银灰）
    $sLeft = [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF(0, $tipLen)),
        (New-Object System.Drawing.PointF(-$sideW, 0)),
        (New-Object System.Drawing.PointF(0, 0))
    )
    $sLeftBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 224, 230, 240))
    $g.FillPolygon($sLeftBrush, $sLeft)

    # 南指针右面（深银灰）
    $sRight = [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF(0, $tipLen)),
        (New-Object System.Drawing.PointF(0, 0)),
        (New-Object System.Drawing.PointF($sideW, 0))
    )
    $sRightBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 140, 149, 168))
    $g.FillPolygon($sRightBrush, $sRight)

    $g.Restore($state)

    # 4. 中心转轴圆环与高光白点
    $hubOuterR = $s * 0.056
    $hubInnerR = $s * 0.028
    $hubOuterBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 20, 22, 29))
    $hubInnerBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 244, 247, 252))
    $g.FillEllipse($hubOuterBrush, $cx - $hubOuterR, $cy - $hubOuterR, $hubOuterR * 2.0, $hubOuterR * 2.0)
    $g.FillEllipse($hubInnerBrush, $cx - $hubInnerR, $cy - $hubInnerR, $hubInnerR * 2.0, $hubInnerR * 2.0)

    # 释放资源
    $hubInnerBrush.Dispose()
    $hubOuterBrush.Dispose()
    $sRightBrush.Dispose()
    $sLeftBrush.Dispose()
    $nRightBrush.Dispose()
    $nLeftBrush.Dispose()
    $ringPen.Dispose()
    $rimPen.Dispose()
    $rimPath.Dispose()
    $bgBrush.Dispose()
    $bgPath.Dispose()
    $g.Dispose()

    return $bmp
}

$sizes = @(16, 32, 48, 64, 128, 256)
$pngBlobs = @()

foreach ($sz in $sizes) {
    $bmp = Render-CompassBitmap -Size $sz
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $pngBlobs += [PSCustomObject]@{
        Size  = $sz
        Bytes = $ms.ToArray()
    }
    if ($sz -eq 256 -and -not [string]::IsNullOrWhiteSpace($PreviewPng)) {
        $bmp.Save($PreviewPng, [System.Drawing.Imaging.ImageFormat]::Png)
    }
    $ms.Dispose()
    $bmp.Dispose()
}

# 打包为标准多分辨率 PNG-ICO 文件
$fs = [System.IO.File]::Create($OutputIco)
$bw = New-Object System.IO.BinaryWriter($fs)
try {
    # ICONDIR header
    $bw.Write([uint16]0)             # reserved
    $bw.Write([uint16]1)             # type = 1 (icon)
    $bw.Write([uint16]$pngBlobs.Count)

    $offset = 6 + (16 * $pngBlobs.Count)
    foreach ($entry in $pngBlobs) {
        $dim = if ($entry.Size -ge 256) { [byte]0 } else { [byte]$entry.Size }
        $bw.Write($dim)              # width
        $bw.Write($dim)              # height
        $bw.Write([byte]0)           # color count
        $bw.Write([byte]0)           # reserved
        $bw.Write([uint16]1)         # color planes
        $bw.Write([uint16]32)        # bits per pixel
        $bw.Write([uint32]$entry.Bytes.Length)
        $bw.Write([uint32]$offset)
        $offset += $entry.Bytes.Length
    }

    foreach ($entry in $pngBlobs) {
        $bw.Write($entry.Bytes)
    }
} finally {
    $bw.Dispose()
    $fs.Dispose()
}

Write-Output "Generated multi-res ICO: $OutputIco ($((Get-Item $OutputIco).Length) bytes, sizes=$($sizes -join ','))"
