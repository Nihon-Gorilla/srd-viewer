# Prepare the depth/ Unity project (SRDDepth: browser video + Depth Anything V2).
# - copies the Sony SRD Unity Plugin from unity/Assets (not redistributed; install it there first, see README)
# - links unity/Assets/SRDViewer/Calibration (SrdTuner etc.) into depth/Assets/Shared with a junction
# Run from anywhere:  powershell -ExecutionPolicy Bypass -File tools\depth-setup.ps1
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$src = Join-Path $root 'unity\Assets'
$dst = Join-Path $root 'depth\Assets'
if (-not (Test-Path (Join-Path $src 'SRDisplayUnityPlugin'))) { throw "SRD Unity Plugin not found in $src. Install it into unity/ first." }
if (-not (Test-Path (Join-Path $dst 'SRDisplayUnityPlugin'))) {
    Copy-Item -Recurse (Join-Path $src 'SRDisplayUnityPlugin') $dst
    Copy-Item (Join-Path $src 'SRDisplayUnityPlugin.meta') $dst
    Write-Host 'copied SRDisplayUnityPlugin'
}
# read the device temperature off the main thread (the plugin's per-frame call can block for minutes)
python (Join-Path $PSScriptRoot 'patch-srd-plugin.py') (Join-Path $dst 'SRDisplayUnityPlugin')
$shared = Join-Path $dst 'Shared'
New-Item -ItemType Directory -Force $shared | Out-Null
$link = Join-Path $shared 'Calibration'
if (-not (Test-Path $link)) {
    New-Item -ItemType Junction -Path $link -Target (Join-Path $src 'SRDViewer\Calibration') | Out-Null
    Copy-Item (Join-Path $src 'SRDViewer\Calibration.meta') (Join-Path $shared 'Calibration.meta')
    Write-Host 'linked Shared\Calibration'
}
Write-Host 'done. Build:  Unity.exe -batchmode -projectPath depth -executeMethod SRDDepth.EditorTools.DepthSceneBuild.Build'
