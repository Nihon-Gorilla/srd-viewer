# Download the 3 sample VRMs (VRoid AvatarSample_A/B/C) from GitHub Releases
# into Documents\SRDViewer\Models. VRMs are not kept in the repository or the build.
# Usage: powershell -ExecutionPolicy Bypass -File tools\get-samples.ps1
param(
    [string]$Repo = "Nihon-Gorilla/srd-viewer",
    [string]$Tag = "samples-v1",
    [string]$Asset = "vrm-samples.zip"
)
$ErrorActionPreference = "Stop"
$dest = Join-Path ([Environment]::GetFolderPath("MyDocuments")) "SRDViewer\Models"
New-Item -ItemType Directory -Force $dest | Out-Null
$tmp = Join-Path $env:TEMP ("srd-samples-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force $tmp | Out-Null
try {
    $zip = Join-Path $tmp $Asset
    if (Get-Command gh -ErrorAction SilentlyContinue) {
        # gh works for private repositories too
        gh release download $Tag -R $Repo -p $Asset -D $tmp
    } else {
        Invoke-WebRequest "https://github.com/$Repo/releases/download/$Tag/$Asset" -OutFile $zip
    }
    Expand-Archive $zip -DestinationPath $tmp -Force
    Get-ChildItem $tmp -Recurse -Filter *.vrm | ForEach-Object {
        Copy-Item $_.FullName (Join-Path $dest $_.Name) -Force
        Write-Host ("  " + $_.Name)
    }
    Write-Host "Samples are in $dest"
} finally {
    Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue
}
