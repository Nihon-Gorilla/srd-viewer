param([string[]]$Cases = @("0|", "-3|", "3|", "0|-srd-noclip", "-3|-srd-noclip", "3|-srd-noclip"))
Add-Type -AssemblyName System.Drawing
$exe = Join-Path $PSScriptRoot "..\..\unity\Builds\SRDSamples\SRDSamples.exe"
$out = Join-Path $env:TEMP "srd-eyes"
New-Item -ItemType Directory -Force $out | Out-Null
$pd = "$env:USERPROFILE\AppData\LocalLow\NihonGorilla\SRD Viewer"
$log = "$pd\Player.log"
$rows = @()
foreach ($c in $Cases) {
  $z, $extra = $c.Split('|')
  Get-Process SRDSamples -ErrorAction SilentlyContinue | Stop-Process
  Start-Sleep 4
  Remove-Item "$pd\eyes_*.png" -ErrorAction SilentlyContinue
  $a = @("-force-device-index", "1", "-srd-autoconnect", "-srd-scene", "MoveCubeSample", "-srd-cubez", $z, "-srd-dumpeyes")
  if ($extra) { $a += $extra }
  Start-Process $exe -ArgumentList $a | Out-Null
  for ($t = 0; $t -lt 40; $t++) { Start-Sleep 1; if ((Get-Content $log -ErrorAction SilentlyContinue | Select-String 'dump done')) { break } }
  $name = "z${z}_$(if($extra){'noclip'}else{'clip'})"
  $files = Get-ChildItem "$pd\eyes_*.png" | Sort-Object Name
  "$name : " + ((Get-Content $log | Select-String 'dumped|cube at' | % Line) -join ' | ')
  $row = New-Object Drawing.Bitmap 540, 540
  $g = [Drawing.Graphics]::FromImage($row)
  $i = 0
  foreach ($f in $files) {
    Copy-Item $f.FullName "$out\${name}_$($f.Name)"
    $img = [Drawing.Image]::FromFile($f.FullName)
    $g.DrawImage($img, 270 * $i, 0, 270, 540); $img.Dispose(); $i++
  }
  $g.DrawString($name, (New-Object Drawing.Font "Arial", 12), [Drawing.Brushes]::Red, 2, 2)
  $rows += $row
}
$m = New-Object Drawing.Bitmap (540 * 3), (540 * [Math]::Ceiling($rows.Count / 3))
$gm = [Drawing.Graphics]::FromImage($m)
for ($i = 0; $i -lt $rows.Count; $i++) { $gm.DrawImage($rows[$i], 540 * ($i % 3), 540 * [Math]::Floor($i / 3)) }
$m.Save("$out\eyes_matrix.png")
Get-Process SRDSamples -ErrorAction SilentlyContinue | Stop-Process
