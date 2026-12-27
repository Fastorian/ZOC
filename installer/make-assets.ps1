Add-Type -AssemblyName System.Drawing

$assets = Join-Path $PSScriptRoot 'assets'
New-Item -ItemType Directory -Force $assets | Out-Null

# Google Sans из ресурсов приложения — им же рисуем баннер и иконку.
$fontDir = Join-Path $PSScriptRoot '..\src\Zoc.App\Assets\Fonts'
$pfc = New-Object System.Drawing.Text.PrivateFontCollection
foreach ($file in @('GoogleSans-400.ttf', 'GoogleSans-500.ttf', 'GoogleSans-700.ttf')) {
    $pfc.AddFontFile((Join-Path $fontDir $file))
}
$sans = $pfc.Families | Where-Object { $_.Name -eq 'Google Sans' } | Select-Object -First 1
$sansMedium = $pfc.Families | Where-Object { $_.Name -eq 'Google Sans Medium' } | Select-Object -First 1
if ($null -eq $sans) { $sans = $pfc.Families[0] }
if ($null -eq $sansMedium) { $sansMedium = $sans }

function New-SansFont([float]$size, [System.Drawing.FontStyle]$style) {
    return New-Object System.Drawing.Font($sans, $size, $style, [System.Drawing.GraphicsUnit]::Pixel)
}

function New-MediumFont([float]$size, [System.Drawing.FontStyle]$style) {
    return New-Object System.Drawing.Font($sansMedium, $size, $style, [System.Drawing.GraphicsUnit]::Pixel)
}

function New-RoundedPath([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $path.AddArc($x, $y, $d, $d, 180, 90)
    $path.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $path.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $path.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    return $path
}

function Add-Glow($g, [float]$cx, [float]$cy, [float]$rx, [float]$ry, [System.Drawing.Color]$color) {
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $path.AddEllipse($cx - $rx, $cy - $ry, $rx * 2, $ry * 2)
    $brush = New-Object System.Drawing.Drawing2D.PathGradientBrush($path)
    $brush.CenterPoint = New-Object System.Drawing.PointF($cx, $cy)
    $brush.CenterColor = $color
    $n = $path.PointCount
    $arr = New-Object 'System.Drawing.Color[]' $n
    $transparent = [System.Drawing.Color]::FromArgb(0, $color.R, $color.G, $color.B)
    for ($i = 0; $i -lt $n; $i++) { $arr[$i] = $transparent }
    $brush.SurroundColors = $arr
    $g.FillPath($brush, $path)
    $brush.Dispose()
    $path.Dispose()
}

# Новая фирменная иконка ZOC: тёмная скруглённая плитка с полутоновой сеткой белых точек.
function New-HalftoneIconBitmap([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    $pad = [Math]::Max(1.0, [Math]::Round($size * 0.02))
    $tw = $size - 2 * $pad
    if ($tw -lt 4) { $tw = $size; $pad = 0 }
    $tile = New-RoundedPath $pad $pad $tw $tw ($tw * 225.0 / 1024.0)
    $g.SetClip($tile)

    $rect = New-Object System.Drawing.RectangleF $pad, $pad, $tw, $tw
    $bg = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        $rect,
        [System.Drawing.Color]::FromArgb(255, 24, 24, 27),
        [System.Drawing.Color]::FromArgb(255, 5, 5, 6),
        55.0)
    $g.FillRectangle($bg, $rect)
    $bg.Dispose()
    $glowR = $tw * 450.0 / 1024.0
    Add-Glow $g ($size / 2.0) ($size / 2.0) $glowR $glowR ([System.Drawing.Color]::FromArgb(26, 255, 255, 255))

    $grid = 7
    $step = 92.0
    $norm = 1.0
    if ($size -le 32) {
        $grid = 5
        $step = 138.0
        $norm = 1.5
    }
    $scale = $tw / 1024.0
    $minR = 0.0
    if ($size -le 32) { $minR = 0.5 }
    $mid = ($grid - 1) / 2.0
    for ($row = 0; $row -lt $grid; $row++) {
        for ($col = 0; $col -lt $grid; $col++) {
            $dx = $col - $mid
            $dy = $row - $mid
            $d = $norm * [Math]::Sqrt($dx * $dx + $dy * $dy)
            $tval = [Math]::Max(0.0, 1.0 - $d / 5.2)
            $r1024 = 52.0 * [Math]::Pow($tval, 1.15) + 4.0
            $r = $r1024 * $scale
            if ($r -lt $minR) { $r = $minR }
            $px = $pad + (236.0 + $col * $step) * $scale
            $py = $pad + (236.0 + $row * $step) * $scale
            $g.FillEllipse([System.Drawing.Brushes]::White, [float]($px - $r), [float]($py - $r), [float]($r * 2), [float]($r * 2))
        }
    }
    $g.ResetClip()

    $inset = 12.0 * $scale
    $bw = [Math]::Max(1.0, 10.0 * $scale)
    $bpath = New-RoundedPath ($pad + $inset) ($pad + $inset) ($tw - 2 * $inset) ($tw - 2 * $inset) (($tw - 2 * $inset) * 220.0 / 1000.0)
    $bpen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(48, 255, 255, 255), [float]$bw)
    $g.DrawPath($bpen, $bpath)
    $bpen.Dispose()
    $bpath.Dispose()
    $tile.Dispose()
    $g.Dispose()
    return $bmp
}

function New-LargeImage([int]$width, [int]$height, [string]$path) {
    $s = $width / 164.0
    $bmp = New-Object System.Drawing.Bitmap $width, $height
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAliasGridFit
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic

    $rect = New-Object System.Drawing.Rectangle 0, 0, $width, $height
    $bg = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        $rect,
        [System.Drawing.Color]::FromArgb(255, 250, 247, 240),
        [System.Drawing.Color]::FromArgb(255, 236, 228, 212),
        90)
    $g.FillRectangle($bg, $rect)
    $bg.Dispose()

    # Мягкие cream-круги, как в приложении.
    $soft1 = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(80, 226, 216, 199))
    $g.FillEllipse($soft1, (-40 * $s), (-58 * $s), (240 * $s), (240 * $s))
    $soft1.Dispose()
    $soft2 = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(55, 205, 193, 174))
    $g.FillEllipse($soft2, (58 * $s), (12 * $s), (126 * $s), (126 * $s))
    $soft2.Dispose()

    # Новая иконка ZOC (тёмная плитка с полутоновой сеткой точек) с мягкой тенью.
    $shadow = New-RoundedPath (50 * $s) (31 * $s) (66 * $s) (66 * $s) (18 * $s)
    $shadowBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(34, 26, 25, 23))
    $g.FillPath($shadowBrush, $shadow)
    $shadowBrush.Dispose()
    $shadow.Dispose()

    $iconBmp = New-HalftoneIconBitmap 256
    $g.DrawImage($iconBmp, [float](51 * $s), [float](29 * $s), [float](64 * $s), [float](64 * $s))
    $iconBmp.Dispose()

    $center = New-Object System.Drawing.StringFormat
    $center.Alignment = [System.Drawing.StringAlignment]::Center
    $center.LineAlignment = [System.Drawing.StringAlignment]::Center

    $nameFont = New-SansFont (29 * $s) ([System.Drawing.FontStyle]::Bold)
    $nameBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 26, 25, 23))
    $g.DrawString('ZOC', $nameFont, $nameBrush, (New-Object System.Drawing.RectangleF 0, (105 * $s), $width, (38 * $s)), $center)
    $nameFont.Dispose()

    $tagFont = New-MediumFont (7.6 * $s) ([System.Drawing.FontStyle]::Regular)
    $tagBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 111, 106, 96))
    $g.DrawString('ДОСТУП В ИНТЕРНЕТ', $tagFont, $tagBrush, (New-Object System.Drawing.RectangleF 0, (143 * $s), $width, (14 * $s)), $center)
    $tagFont.Dispose()

    $accent = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 194, 59, 34))
    $g.FillRectangle($accent, (63 * $s), (167 * $s), (38 * $s), (2 * $s))

    $featureFont = New-MediumFont (10.2 * $s) ([System.Drawing.FontStyle]::Regular)
    $featureBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 26, 25, 23))
    $items = @('zapret', 'WARP', 'Telegram')
    $y = 219
    foreach ($item in $items) {
        $g.FillEllipse($accent, (31 * $s), ($y * $s) + (4.5 * $s), (4.5 * $s), (4.5 * $s))
        $g.DrawString($item, $featureFont, $featureBrush, (42 * $s), ($y * $s))
        $y += 21
    }
    $featureFont.Dispose()

    $versionFont = New-MediumFont (7.4 * $s) ([System.Drawing.FontStyle]::Regular)
    $versionBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 163, 155, 140))
    $g.DrawString('версия 1.0', $versionFont, $versionBrush, (New-Object System.Drawing.RectangleF 0, (287 * $s), $width, (12 * $s)), $center)
    $versionFont.Dispose()

    $g.Dispose()
    $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Bmp)
    $bmp.Dispose()
    $accent.Dispose()
    $featureBrush.Dispose()
    $versionBrush.Dispose()
    $tagBrush.Dispose()
    $nameBrush.Dispose()
    $center.Dispose()
}

function New-SmallImage([int]$size, [string]$path) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality

    # Фон совпадает с WizardImageBackColor (#F2EEE5), чтобы углы новой скруглённой иконки сливались с фоном.
    $g.Clear([System.Drawing.Color]::FromArgb(255, 242, 238, 229))
    $icon = New-HalftoneIconBitmap $size
    $g.DrawImage($icon, 0, 0, $size, $size)
    $icon.Dispose()
    $g.Dispose()

    $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Bmp)
    $bmp.Dispose()
}

function New-IconBitmap([int]$size) {
    return New-HalftoneIconBitmap $size
}

# DIB-кадр ICO: BITMAPINFOHEADER + BGRA bottom-up + AND-маска.
# PNG-кадры Windows/System.Drawing корректно читает только для 256x256,
# поэтому используем DIB на всех размерах.
function New-IconFrame([System.Drawing.Bitmap]$bmp) {
    $size = $bmp.Width
    $rect = New-Object System.Drawing.Rectangle 0, 0, $size, $size
    $data = $bmp.LockBits(
        $rect,
        [System.Drawing.Imaging.ImageLockMode]::ReadOnly,
        [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $stride = $data.Stride
    $rowBytes = $size * 4
    $pixels = New-Object byte[] ($stride * $size)
    [System.Runtime.InteropServices.Marshal]::Copy($data.Scan0, $pixels, 0, $pixels.Length)
    $bmp.UnlockBits($data)

    $xorSize = $rowBytes * $size
    $maskRowBytes = [int]([Math]::Ceiling($size / 32.0) * 4)
    $maskSize = $maskRowBytes * $size
    $frame = New-Object byte[] (40 + $xorSize + $maskSize)
    $stream = New-Object IO.MemoryStream($frame, $true)
    $writer = New-Object IO.BinaryWriter($stream)

    $writer.Write([UInt32]40)
    $writer.Write([Int32]$size)
    $writer.Write([Int32]($size * 2))
    $writer.Write([UInt16]1)
    $writer.Write([UInt16]32)
    $writer.Write([UInt32]0)
    $writer.Write([UInt32]$xorSize)
    $writer.Write([Int32]0)
    $writer.Write([Int32]0)
    $writer.Write([UInt32]0)
    $writer.Write([UInt32]0)

    for ($y = $size - 1; $y -ge 0; $y--) {
        $writer.Write($pixels, ($y * $stride), $rowBytes)
    }

    $mask = New-Object byte[] $maskSize
    $writer.Write($mask, 0, $maskSize)
    $writer.Flush()
    $writer.Dispose()
    $stream.Dispose()

    return ,$frame
}

function New-IconFile([string]$path) {
    $sizes = @(16, 20, 24, 32, 40, 48, 64, 96, 128, 256)
    $frames = @()
    foreach ($size in $sizes) {
        $bmp = New-IconBitmap $size
        $frames += ,(New-IconFrame $bmp)
        $bmp.Dispose()
    }

    $out = New-Object IO.MemoryStream
    $writer = New-Object IO.BinaryWriter($out)
    $writer.Write([UInt16]0)
    $writer.Write([UInt16]1)
    $writer.Write([UInt16]$sizes.Count)
    $offset = 6 + (16 * $sizes.Count)
    for ($i = 0; $i -lt $sizes.Count; $i++) {
        $size = $sizes[$i]
        $writer.Write([Byte]$(if ($size -eq 256) { 0 } else { $size }))
        $writer.Write([Byte]$(if ($size -eq 256) { 0 } else { $size }))
        $writer.Write([Byte]0)
        $writer.Write([Byte]0)
        $writer.Write([UInt16]1)
        $writer.Write([UInt16]32)
        $writer.Write([UInt32]$frames[$i].Length)
        $writer.Write([UInt32]$offset)
        $offset += $frames[$i].Length
    }
    foreach ($frame in $frames) {
        $writer.Write($frame)
    }
    $writer.Flush()
    [IO.File]::WriteAllBytes($path, $out.ToArray())
    $writer.Dispose()
    $out.Dispose()
}

$largeSizes = @(
    @(164, 314, 'wizard-large-100.bmp'),
    @(246, 471, 'wizard-large-150.bmp'),
    @(328, 628, 'wizard-large-200.bmp')
)
foreach ($item in $largeSizes) {
    New-LargeImage $item[0] $item[1] (Join-Path $assets $item[2])
}

$smallSizes = @(
    @(55, 'wizard-small-100.bmp'),
    @(83, 'wizard-small-150.bmp'),
    @(110, 'wizard-small-200.bmp')
)
foreach ($item in $smallSizes) {
    New-SmallImage $item[0] (Join-Path $assets $item[1])
}

$iconPath = Join-Path $assets 'zoc.ico'
# Фирменная иконка ZOC (чёрный скруглённый квадрат, белая Z и лавандовая точка)
# хранится готовым файлом. Не перегенерируем её из баннеров, иначе потеряется
# оригинальный знак приложения.
if (-not (Test-Path $iconPath)) {
    Write-Warning "Фирменная иконка не найдена: $iconPath"
}

Copy-Item $iconPath (Join-Path $PSScriptRoot '..\src\Zoc.App\Assets\zoc.ico') -Force

# PNG-версия иконки для оболочки установщика (128×128, прозрачные углы).
$installerPng = Join-Path $PSScriptRoot '..\src\Zoc.Installer\Assets\zoc.png'
$pngIcon = New-HalftoneIconBitmap 128
$pngIcon.Save($installerPng, [System.Drawing.Imaging.ImageFormat]::Png)
$pngIcon.Dispose()

# PNG-иконка приложения для WPF-контролов (заглушка обложки трека без картинки).
$appPngIcon = New-HalftoneIconBitmap 256
$appPngIcon.Save((Join-Path $PSScriptRoot '..\src\Zoc.App\Assets\zoc.png'), [System.Drawing.Imaging.ImageFormat]::Png)
$appPngIcon.Dispose()

Get-ChildItem $assets | Select-Object Name, Length | Format-Table -AutoSize
