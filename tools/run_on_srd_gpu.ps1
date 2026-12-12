# Launch a Unity player on the GPU that drives the ELF-MN1 (Radeon 8060S on X3).
# The SRD is attached via USB4 to the Radeon; rendering on the RTX 2070 adds a cross-adapter copy.
# Unity picks the adapter by -force-device-index, whose order can change, so we check Player.log and retry.
# Usage: powershell -File tools\run_on_srd_gpu.ps1 [-Exe path\to\player.exe] [-Gpu "8060S"]
param(
    [string]$Exe = "$PSScriptRoot\..\unity\Builds\SRDSamples\SRDSamples.exe",
    [string]$Gpu = "8060S",
    [string]$Log = "$env:USERPROFILE\AppData\LocalLow\NihonGorilla\SRD Viewer\Player.log"
)
$name = [IO.Path]::GetFileNameWithoutExtension($Exe)
foreach ($i in 1, 0, 2) {
    Get-Process $name -ErrorAction SilentlyContinue | Stop-Process
    Start-Sleep 1
    Start-Process $Exe -ArgumentList "-force-device-index", $i | Out-Null
    Start-Sleep 8
    $r = Select-String -Path $Log -Pattern "Renderer:" -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($r -and $r.Line -match $Gpu) { Write-Host "running on $($r.Line.Trim()) (index $i)"; exit 0 }
    Write-Host "index $i -> $($r.Line.Trim()), retrying"
}
Write-Host "GPU '$Gpu' not found"; exit 1
