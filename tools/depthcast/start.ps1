# 動画の深度ビューアを起動する: 専用 Chrome + depthcast.py（取り込み・深度）+ SRDDepth.exe（ELF-MN1 に表示）
#   powershell -ExecutionPolicy Bypass -File tools\depthcast\start.ps1 [-Url https://www.tiktok.com/] [-Preview]
# -Hand: ELF-MN1 のカメラの手で操作する（handnav.py。どれも先にグー → 1 秒以内に形: ☝ = 前、👇 = 次、ピース左右 = サイト、👍 = 音、パー 3 秒 = 設定（パー押し引き = 位置、L 字を回す = 3D、グー 2 秒 = 保存））
# -HandTutorial: 手の操作の練習から始める / -HandBoard: 認識の状態の板を出す（H キー）/ -Mono: 撮影用に片目の絵を両目に出す（F9 で切り替え）
# -Preview: SRD に接続しない確認用の窓（ほかの SRD アプリが動いていても使える）
# 止める: tools\depthcast\stop.ps1
param(
    [string]$Url = "https://www.tiktok.com/",
    [switch]$Preview,
    [switch]$Hand,
    [switch]$HandTutorial,   # 手の操作の練習から始める（練習は初回だけ自動で出る。SRDDepth の T キーでも出せる）
    [switch]$HandBoard,      # 手の認識の状態の板を出す（既定は出さない。SRDDepth の H キーでも切り替え）
    [switch]$Mono,           # 撮影用: 片目の絵を両目に出す（SRDDepth の F9 で立体と切り替え）
    [string]$Python = "$PSScriptRoot\..\..\..\venvs\depth\Scripts\python.exe",
    [string]$Exe = "$PSScriptRoot\..\..\depth\Builds\SRDDepth\SRDDepth.exe"
)
$ErrorActionPreference = 'Stop'
$log = Join-Path $env:LOCALAPPDATA 'SRDDepth'
New-Item -ItemType Directory -Force $log | Out-Null

# start.ps1 を同時に 2 つ動かさない（2026-12-25、2 か所から起動が重なって SRD につながらず落ちた）
$mutex = New-Object System.Threading.Mutex($false, 'Local\SRDDepthStart')
$got = $false
try { $got = $mutex.WaitOne(0) } catch [System.Threading.AbandonedMutexException] { $got = $true }   # 前の start.ps1 が途中で落ちた
if (-not $got) { Write-Host '別の start.ps1 が起動中です。終わるのを待ってから、もう一度実行してください'; exit 1 }
try {

# SRD は同時に 1 アプリしか動かない
$other = Get-Process Riko, SRDMaps -ErrorAction SilentlyContinue
if ($other -and -not $Preview) { throw "ほかの SRD アプリが動いています: $($other.Name -join ', ')。止めてから起動してください（または -Preview）" }

function Get-DepthcastProcs {
    Get-CimInstance Win32_Process -Filter "name='python.exe'" | Where-Object { $_.CommandLine -like '*depthcast.py*' }
}
# depthcast: venv の python は起動役と本体の 2 つに見える（親子）。親子をまとめて 1 組と数える
$dc = @(Get-DepthcastProcs)
$dcIds = $dc | ForEach-Object ProcessId
$roots = @($dc | Where-Object { $dcIds -notcontains $_.ParentProcessId })
if ($HandTutorial) { $Hand = $true }
$wantHand = [bool]$Hand
$ok = $roots.Count -eq 1 -and ((-not $wantHand) -or ($dc | Where-Object { $_.CommandLine -like '*--hand*' })) -and -not $HandTutorial
if ($roots.Count -gt 1) { Write-Host "depthcast が $($roots.Count) 組動いていたので止めて 1 組にします" }
elseif ($roots.Count -eq 1 -and -not $ok) { Write-Host 'depthcast が手なしで動いていたので、手ありで起動し直します' }
if (-not $ok -and $dc) {
    foreach ($p in $dc) { Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue }
    foreach ($p in $dc) { Wait-Process -Id $p.ProcessId -Timeout 10 -ErrorAction SilentlyContinue }
}
if (-not $ok) {
    $env:PYTHONIOENCODING = 'utf-8'
    $dcArgs = @("`"$PSScriptRoot\depthcast.py`"", '--url', $Url)
    if ($Hand) { $dcArgs += '--hand' }
    if ($HandTutorial) { $dcArgs += '--hand-tutorial' }
    Start-Process $Python -ArgumentList $dcArgs -WindowStyle Minimized `
        -RedirectStandardOutput "$log\depthcast.log" -RedirectStandardError "$log\depthcast.err.log"
    Write-Host ('depthcast を起動' + $(if ($Hand) { '（手あり）' } else { '' }))
} else { Write-Host 'depthcast はもう動いています' }

# SRDDepth: 1 つだけ。動いているのに SRD のランタイムが無い（つながらず、小さい 2D の絵になっている）なら起動し直す
$sd = @(Get-Process SRDDepth -ErrorAction SilentlyContinue)
if ($sd.Count -eq 1 -and ($Preview -or (Get-Process xr_runtime_server -ErrorAction SilentlyContinue) -or ((Get-Date) - $sd[0].StartTime).TotalSeconds -lt 20)) {
    Write-Host 'SRDDepth はもう動いています'; exit 0
}
if ($sd) {
    Write-Host $(if ($sd.Count -gt 1) { "SRDDepth が $($sd.Count) つ動いていたので止めて起動し直します" } else { 'SRDDepth が SRD につながっていないので起動し直します' })
    $sd | Stop-Process -Force -ErrorAction SilentlyContinue
    $sd | ForEach-Object { Wait-Process -Id $_.Id -Timeout 10 -ErrorAction SilentlyContinue }
}
# ランタイムが閉じきる前に起動すると SRD につながらない（stop.ps1 の直後など）
$t = 0
while (-not $Preview -and (Get-Process xr_runtime_server -ErrorAction SilentlyContinue) -and $t -lt 15) { Start-Sleep 1; $t++ }
if ($Preview) {
    Start-Process $Exe -ArgumentList '-depth-preview', '-screen-fullscreen', '0', '-screen-width', '540', '-screen-height', '1080'
    exit 0
}
# ELF-MN1 がつながっている Radeon で描く（2070 で描くと GPU 間のコピーが増える）。番号の順は変わりうるので Player.log で確かめる
$plog = "$env:USERPROFILE\AppData\LocalLow\NihonGorilla\SRD Depth\Player.log"
foreach ($i in 1, 0) {
    $exeArgs = @('-force-device-index', $i); if ($Mono) { $exeArgs += '-depth-mono' }; if ($HandBoard) { $exeArgs += '-depth-hand-board' }
    Start-Process $Exe -ArgumentList $exeArgs
    Start-Sleep 8
    $r = Select-String -Path $plog -Pattern 'Renderer:' -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($r -and $r.Line -match '8060S') { Write-Host "表示: $($r.Line.Trim())"; exit 0 }
    Write-Host "index $i は $($r.Line.Trim())。描く GPU を変えて起動し直します"
    Get-Process SRDDepth -ErrorAction SilentlyContinue | Stop-Process
    Start-Sleep 12   # SRD は止めてすぐ起動し直すと接続に失敗する
}
Start-Process $Exe
Write-Host 'Radeon を選べなかったので既定の GPU で起動しました'

} finally { $mutex.ReleaseMutex(); $mutex.Dispose() }
