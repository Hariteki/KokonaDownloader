@echo off
chcp 65001 >nul
cd /d "%~dp0"
powershell -NoProfile -Command "try { $r = Invoke-WebRequest 'http://127.0.0.1:18080/api/status' -TimeoutSec 1 -UseBasicParsing; if ($r.StatusCode -eq 200) { exit 0 } else { exit 1 } } catch { exit 1 }"
if %errorlevel%==0 (
  echo 测试站已在运行，直接打开首页：http://127.0.0.1:18080/
  start "" "http://127.0.0.1:18080/"
  timeout /t 2 >nul
  exit /b 0
)
start "" "http://127.0.0.1:18080/"
node server.mjs
pause
