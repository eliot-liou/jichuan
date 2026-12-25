@echo off
cd /d "%~dp0"
echo Starting Jichuan (direct exe)...
start /wait "" "Jichuan.exe"
echo.
echo exit code: %errorlevel%
if exist startup.log ( echo ---- startup.log ---- & type startup.log )
if exist crash.log ( echo ---- crash.log ---- & type crash.log )
pause
