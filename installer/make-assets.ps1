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

    # Чёрная иконка с мягкой тенью.
    $shadow = New-RoundedPath (50 * $s) (31 * $s) (66 * $s) (66 * $s) (18 * $s)
    $shadowBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(34, 26, 25, 23))
    $g.FillPath($shadowBrush, $shadow)
    $shadowBrush.Dispose()
    $shadow.Dispose()

    $iconRect = New-RoundedPath (51 * $s) (29 * $s) (64 * $s) (64 * $s) (17 * $s)
    $iconBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 20, 18, 15))
    $g.FillPath($iconBrush, $iconRect)
    $iconBrush.Dispose()
    $iconRect.Dispose()

    $center = New-Object System.Drawing.StringFormat
    $center.Alignment = [System.Drawing.StringAlignment]::Center
    $center.LineAlignment = [System.Drawing.StringAlignment]::Center

    $zFont = New-SansFont (40 * $s) ([System.Drawing.FontStyle]::Bold)
    $zBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::White)
    $g.DrawString('Z', $zFont, $zBrush, (New-Object System.Drawing.RectangleF (51 * $s), (25 * $s), (64 * $s), (64 * $s)), $center)

    $dotBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 208, 188, 255))
    $g.FillEllipse($dotBrush, (99 * $s), (77 * $s), (10 * $s), (10 * $s))
    $dotBrush.Dispose()
    $zFont.Dispose()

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
    $zBrush.Dispose()
    $center.Dispose()
}

function New-SmallImage([int]$size, [string]$path) {
    $s = $size / 55.0
    $bmp = New-Object System.Drawing.Bitmap $size, $size
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAliasGridFit

    $g.Clear([System.Drawing.Color]::FromArgb(255, 20, 18, 15))

    $font = New-SansFont (31 * $s) ([System.Drawing.FontStyle]::Bold)
    $white = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::White)
    $center = New-Object System.Drawing.StringFormat
    $center.Alignment = [System.Drawing.StringAlignment]::Center
    $center.LineAlignment = [System.Drawing.StringAlignment]::Center
    $g.DrawString('Z', $font, $white, (New-Object System.Drawing.RectangleF 0, (-1 * $s), $size, $size), $center)

    $dotBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 208, 188, 255))
    $g.FillEllipse($dotBrush, (37 * $s), (36 * $s), (8 * $s), (8 * $s))
    $dotBrush.Dispose()

    $center.Dispose()
    $font.Dispose()
    $white.Dispose()
    $g.Dispose()

    $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Bmp)
    $bmp.Dispose()
}

function New-IconBitmap([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAliasGridFit
    $g.Clear([System.Drawing.Color]::Transparent)

    $pad = [Math]::Max(1.0, $size * 0.055)
    $rect = New-RoundedPath $pad $pad ($size - 2 * $pad) ($size - 2 * $pad) ($size * 0.22)
    $brush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 20, 18, 15))
    $g.FillPath($brush, $rect)
    $brush.Dispose()
    $rect.Dispose()

    $font = New-SansFont ($size * 0.56) ([System.Drawing.FontStyle]::Bold)
    $white = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::White)
    $center = New-Object System.Drawing.StringFormat
    $center.Alignment = [System.Drawing.StringAlignment]::Center
    $center.LineAlignment = [System.Drawing.StringAlignment]::Center
    $g.DrawString('Z', $font, $white, (New-Object System.Drawing.RectangleF 0, (-$size * 0.02), $size, $size), $center)
    $center.Dispose()
    $font.Dispose()
    $white.Dispose()
    $g.Dispose()
    return $bmp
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
    $sizes = @(16, 24, 32, 48, 64, 128, 256)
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

Get-ChildItem $assets | Select-Object Name, Length | Format-Table -AutoSize
