# 動画の深度ビューアを止める（SRDDepth.exe と depthcast.py。専用 Chrome はそのまま）
# 落ちて残ったもの・二重に動いたものも全部止め、消えるまで待つ。SRD のランタイム（xr_runtime_server）が閉じるのも待つ
param([int]$WaitRuntime = 15)

function Get-DepthcastProcs {
    Get-CimInstance Win32_Process -Filter "name='python.exe'" | Where-Object { $_.CommandLine -like '*depthcast.py*' }
}

$ids = @(Get-Process SRDDepth -ErrorAction SilentlyContinue | ForEach-Object Id) + @(Get-DepthcastProcs | ForEach-Object ProcessId)
foreach ($id in $ids) { Stop-Process -Id $id -Force -ErrorAction SilentlyContinue }
foreach ($id in $ids) { Wait-Process -Id $id -Timeout 10 -ErrorAction SilentlyContinue }

# ランタイムは SRD のアプリが無くなると少しして閉じる。閉じきる前に起動すると SRD につながらない
$t = 0
while ((Get-Process xr_runtime_server -ErrorAction SilentlyContinue) -and $t -lt $WaitRuntime) { Start-Sleep 1; $t++ }
Write-Host 'stopped'
