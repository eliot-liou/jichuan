@echo off
cd /d "%~dp0"
echo Starting Jichuan via system .NET host...
dotnet Jichuan.dll
echo.
echo exit code: %errorlevel%
if exist startup.log ( echo ---- startup.log ---- & type startup.log )
if exist crash.log ( echo ---- crash.log ---- & type crash.log )
pause
