# 動画の深度ビューアを止める（SRDDepth.exe と depthcast.py。専用 Chrome はそのまま）
Get-Process SRDDepth -ErrorAction SilentlyContinue | Stop-Process
Get-CimInstance Win32_Process -Filter "name='python.exe'" | Where-Object { $_.CommandLine -like '*depthcast.py*' } |
    ForEach-Object { Stop-Process -Id $_.ProcessId }
Write-Host 'stopped'
