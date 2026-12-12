@echo off
rem SRD Avatar: start the companion server (WSL), the VOICEVOX engine if installed, then the mascot app.
setlocal
set ROOT=%~dp0..\..
set EXE=%ROOT%\Builds\SRDAvatar\SRDAvatar.exe
if not exist "%EXE%" (
  echo SRDAvatar.exe not found. In Unity run menu: SRDViewer - build resident app.
  pause
  exit /b 1
)
curl.exe -s -m 1 http://localhost:8097/health >/dev/null 2>&1
if errorlevel 1 start "SRD Avatar companion" /min wsl.exe --cd "%ROOT%" -e bash tools/avatar/run_companion.sh
curl.exe -s -m 1 http://localhost:50021/version >/dev/null 2>&1
if errorlevel 1 if exist "%LOCALAPPDATA%\Programs\VOICEVOX\vv-engine\run.exe" start "VOICEVOX engine" /min "%LOCALAPPDATA%\Programs\VOICEVOX\vv-engine\run.exe"
start "" "%EXE%"
