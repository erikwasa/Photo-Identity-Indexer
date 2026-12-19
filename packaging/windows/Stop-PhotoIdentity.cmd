@echo off
setlocal

powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%~dp0Start-PhotoIdentity.ps1" -Stop -PublishPathOverride "%~dp0app" %*
set "PHOTOIDENTITY_EXIT_CODE=%ERRORLEVEL%"
if "%PHOTOIDENTITY_EXIT_CODE%"=="0" exit /b 0

echo.
echo Photo Identity could not be stopped. Review the launcher message above.
if not "%PHOTOIDENTITY_NONINTERACTIVE%"=="1" pause
exit /b %PHOTOIDENTITY_EXIT_CODE%
