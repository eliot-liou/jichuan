@echo off
cd /d "%~dp0"
set COREHOST_TRACE=1
set COREHOST_TRACEFILE=host-trace.log
set DOTNET_BUNDLE_EXTRACT_BASE_DIR=.extract
start /wait "" "Jichuan.exe"
echo.
echo exit code: %errorlevel%
if exist host-trace.log (
  echo ---- host-trace tail ----
  powershell -NoProfile -Command "Get-Content .\host-trace.log -Tail 40"
) else (
  echo no host-trace.log generated
)
if exist startup.log ( echo ---- startup.log ---- & type startup.log )
if exist crash.log ( echo ---- crash.log ---- & type crash.log )
pause
