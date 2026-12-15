# Draws CordCap's logo (an eyeball inside a speed-limit sign: "watching, and limiting")
# and writes logo.ico (16/20/24/32/48/64/256 px, PNG-compressed) plus logo.png next to this script.
Add-Type -AssemblyName System.Drawing
function New-Logo([int]$s) {
    $b = New-Object System.Drawing.Bitmap $s, $s
    $g = [System.Drawing.Graphics]::FromImage($b)
    $g.SmoothingMode = 'AntiAlias'; $g.Clear([System.Drawing.Color]::Transparent)
    $f = $s / 256.0
    # speed-limit sign: thick red ring on white
    $g.FillEllipse((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(230, 20, 40))), 4*$f, 4*$f, 248*$f, 248*$f)
    $g.FillEllipse([System.Drawing.Brushes]::White, 44*$f, 44*$f, 168*$f, 168*$f)
    # eyeball: lime iris, black pupil, glint, looking off to the side
    $g.FillEllipse((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(140, 255, 0))), 92*$f, 70*$f, 116*$f, 116*$f)
    $g.FillEllipse((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(150, 0, 220))), 118*$f, 96*$f, 64*$f, 64*$f)
    $g.FillEllipse([System.Drawing.Brushes]::Black, 136*$f, 114*$f, 30*$f, 30*$f)
    if ($s -ge 24) { $g.FillEllipse([System.Drawing.Brushes]::White, 124*$f, 100*$f, 18*$f, 18*$f) }
    # little "bloodshot" veins for weirdness on larger sizes
    if ($s -ge 48) {
        $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(230, 20, 40)), (4*$f)
        $g.DrawBezier($pen, 56*$f, 128*$f, 70*$f, 120*$f, 78*$f, 136*$f, 94*$f, 126*$f)
        $g.DrawBezier($pen, 70*$f, 176*$f, 84*$f, 166*$f, 92*$f, 176*$f, 106*$f, 160*$f)
        $g.DrawBezier($pen, 76*$f, 82*$f, 88*$f, 90*$f, 92*$f, 82*$f, 104*$f, 92*$f)
    }
    $g.Dispose(); return $b
}
$sizes = 16, 20, 24, 32, 48, 64, 256
$pngs = foreach ($s in $sizes) { $ms = New-Object IO.MemoryStream; (New-Logo $s).Save($ms, [System.Drawing.Imaging.ImageFormat]::Png); ,$ms.ToArray() }
(New-Logo 256).Save((Join-Path $PSScriptRoot 'logo.png'), [System.Drawing.Imaging.ImageFormat]::Png)
$out = New-Object IO.MemoryStream; $w = New-Object IO.BinaryWriter $out
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $d = if ($s -ge 256) { 0 } else { $s }
    $w.Write([byte]$d); $w.Write([byte]$d); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$pngs[$i].Length); $w.Write([uint32]$offset)
    $offset += $pngs[$i].Length
}
foreach ($p in $pngs) { $w.Write($p) }
[IO.File]::WriteAllBytes((Join-Path $PSScriptRoot 'logo.ico'), $out.ToArray())
'logo.ico written'
