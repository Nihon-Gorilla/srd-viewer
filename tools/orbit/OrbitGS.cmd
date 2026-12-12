@echo off
rem Orbit -> GS web UI (starts it in WSL; if already running, just opens the browser).
rem Stop: close the "Orbit GS" window in the taskbar.
curl.exe -s -o nul http://localhost:8095/ && (start "" http://localhost:8095 & exit /b)
start "Orbit GS" /min wsl.exe --cd "%~dp0..\.." -e bash tools/orbit/run_webui.sh
for /l %%i in (1,1,30) do (
  timeout /t 1 /nobreak >nul
  curl.exe -s -o nul http://localhost:8095/ && (start "" http://localhost:8095 & exit /b)
)
echo Web UI did not start. Check the "Orbit GS" window.
pause
