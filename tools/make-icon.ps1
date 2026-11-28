# Gera Assets\TvPlayer.ico: quadrado arredondado com o gradiente da app (#7C5CFF → #00C2FF),
# um ecrã de TV estilizado e o triângulo de "play". Vários tamanhos (16–256), em PNG dentro do .ico.
# Uso: powershell -NoProfile -File tools\make-icon.ps1
Add-Type -AssemblyName System.Drawing

$root = Split-Path $PSScriptRoot -Parent
$out  = Join-Path $root 'Assets\TvPlayer.ico'
New-Item -ItemType Directory -Force (Split-Path $out) | Out-Null

function New-RoundRect([single]$x, [single]$y, [single]$w, [single]$h, [single]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function New-IconPng([int]$s) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $g.Clear([System.Drawing.Color]::Transparent)

    # fundo: quadrado arredondado com gradiente diagonal
    $m = [single]($s * 0.04)
    $bg = New-RoundRect $m $m ($s - 2 * $m) ($s - 2 * $m) ([single]($s * 0.22))
    $grad = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.PointF 0, 0), (New-Object System.Drawing.PointF $s, $s),
        [System.Drawing.Color]::FromArgb(255, 0x7C, 0x5C, 0xFF), [System.Drawing.Color]::FromArgb(255, 0x00, 0xC2, 0xFF))
    $g.FillPath($grad, $bg)

    # brilho suave no topo
    $shine = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.PointF 0, -1), (New-Object System.Drawing.PointF 0, ($s + 1)),
        [System.Drawing.Color]::FromArgb(55, 255, 255, 255), [System.Drawing.Color]::FromArgb(0, 255, 255, 255))
    $g.FillPath($shine, $bg)

    $white = [System.Drawing.Color]::White
    if ($s -ge 32) {
        # ecrã de TV (contorno) + pé
        $tw = $s * 0.58; $th = $s * 0.40
        $tx = ($s - $tw) / 2; $ty = $s * 0.24
        $pen = New-Object System.Drawing.Pen $white, ([single][Math]::Max(1.5, $s * 0.055))
        $pen.LineJoin = 'Round'
        $tv = New-RoundRect ([single]$tx) ([single]$ty) ([single]$tw) ([single]$th) ([single]($s * 0.07))
        $g.DrawPath($pen, $tv)
        $pen.StartCap = 'Round'; $pen.EndCap = 'Round'
        $g.DrawLine($pen, [single]($s * 0.38), [single]($s * 0.76), [single]($s * 0.62), [single]($s * 0.76))
        # play dentro do ecrã
        $cx = $s / 2 + $s * 0.015; $cy = $ty + $th / 2; $r = $s * 0.10
    }
    else {
        # tamanhos pequenos: só o "play", grande e legível
        $cx = $s / 2 + $s * 0.04; $cy = $s / 2; $r = $s * 0.26
    }
    $tri = [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF ([single]($cx - $r * 0.8)), ([single]($cy - $r))),
        (New-Object System.Drawing.PointF ([single]($cx - $r * 0.8)), ([single]($cy + $r))),
        (New-Object System.Drawing.PointF ([single]($cx + $r * 0.95)), ([single]$cy)))
    $g.FillPolygon((New-Object System.Drawing.SolidBrush $white), $tri)

    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    return , $ms.ToArray()
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$pngs = foreach ($s in $sizes) { , (New-IconPng $s) }

# formato ICO: cabeçalho + diretório + imagens PNG
$fs = [System.IO.File]::Create($out)
$w = New-Object System.IO.BinaryWriter $fs
$w.Write([UInt16]0); $w.Write([UInt16]1); $w.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $len = $pngs[$i].Length
    $w.Write([byte]($(if ($s -ge 256) { 0 } else { $s })))
    $w.Write([byte]($(if ($s -ge 256) { 0 } else { $s })))
    $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([UInt16]1); $w.Write([UInt16]32)
    $w.Write([UInt32]$len); $w.Write([UInt32]$offset)
    $offset += $len
}
foreach ($p in $pngs) { $w.Write($p) }
$w.Dispose()

# pré-visualização (256 px) para ver o resultado
[System.IO.File]::WriteAllBytes((Join-Path $root 'Assets\TvPlayer-256.png'), $pngs[-1])
Write-Host "Ícone criado: $out"
