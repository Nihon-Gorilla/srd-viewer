# Copy new .glb files from the ComfyUI output folder to the Unity project's StreamingAssets/Models.
#   .\sync_models.ps1 -From "$env:USERPROFILE\Documents\ComfyUI\output" -To "C:\Unity\SRDViewer\Assets\StreamingAssets\Models"
param(
    [Parameter(Mandatory = $true)][string]$From,
    [Parameter(Mandatory = $true)][string]$To,
    [string]$Prefix = "gen_"
)

New-Item -ItemType Directory -Force -Path $To | Out-Null
$copied = 0
Get-ChildItem -Path $From -Filter *.glb -Recurse | ForEach-Object {
    $dst = Join-Path $To ($Prefix + $_.Name)
    if (-not (Test-Path $dst) -or (Get-Item $dst).LastWriteTime -lt $_.LastWriteTime) {
        Copy-Item $_.FullName $dst -Force
        Write-Host "copy $($_.Name) -> $dst"
        $copied++
    }
}
Write-Host "copied $copied file(s)"
