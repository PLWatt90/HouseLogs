# Draws house.ico (a plain house with a chest-coloured door). Only needed to change the icon.
Add-Type -AssemblyName System.Drawing
$out = Join-Path $PSScriptRoot 'house.ico'
$pngs = foreach ($n in 16,20,24,32,48,256) {
  $b = New-Object System.Drawing.Bitmap $n,$n
  $g = [System.Drawing.Graphics]::FromImage($b); $g.SmoothingMode = 'AntiAlias'; $k = $n / 32.0
  function P($a) { ,[System.Drawing.PointF[]]@(for ($i=0; $i -lt $a.Count; $i+=2) { New-Object System.Drawing.PointF ([float]($a[$i]*$k)),([float]($a[$i+1]*$k)) }) }
  $roof = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(196,72,48))
  $wall = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(246,226,190))
  $door = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(120,74,36))
  $edge = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(70,44,24)),([float][Math]::Max(1,1.4*$k))
  $g.FillRectangle($wall,[float](6*$k),[float](14*$k),[float](20*$k),[float](15*$k)); $g.DrawRectangle($edge,[float](6*$k),[float](14*$k),[float](20*$k),[float](15*$k))
  $g.FillRectangle($door,[float](13*$k),[float](19*$k),[float](6*$k),[float](10*$k))
  $r = P @(16,2, 31,16, 1,16); $g.FillPolygon($roof,$r); $g.DrawPolygon($edge,$r)
  $m = New-Object System.IO.MemoryStream; $b.Save($m,[System.Drawing.Imaging.ImageFormat]::Png); $g.Dispose()
  [pscustomobject]@{ N=$n; D=$m.ToArray() }
}
$w = New-Object System.IO.BinaryWriter ([System.IO.File]::Create($out))
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$pngs.Count); $o = 6 + 16*$pngs.Count
foreach ($p in $pngs) { $s=[byte]($p.N % 256); $w.Write($s); $w.Write($s); $w.Write([byte]0); $w.Write([byte]0); $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$p.D.Length); $w.Write([uint32]$o); $o += $p.D.Length }
foreach ($p in $pngs) { $w.Write([byte[]]$p.D) }
$w.Close()
