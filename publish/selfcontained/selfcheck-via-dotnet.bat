@echo off
cd /d "%~dp0"
dotnet Jichuan.dll --selfcheck
echo.
echo selfcheck exit code: %errorlevel%
if exist selfcheck.log ( echo ---- selfcheck.log ---- & type selfcheck.log )
pause
