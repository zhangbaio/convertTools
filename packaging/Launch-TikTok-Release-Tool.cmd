@echo off
setlocal
set "releaseToolPwsh=pwsh.exe"
where pwsh.exe >nul 2>&1
if errorlevel 1 (
    set "releaseToolPwsh=%ProgramFiles%\PowerShell\7\pwsh.exe"
    if not exist "%ProgramFiles%\PowerShell\7\pwsh.exe" (
        echo PowerShell 7.2 or later is required to open the TikTok release tool.
        pause
        exit /b 1
    )
)
"%releaseToolPwsh%" -NoProfile -STA -ExecutionPolicy Bypass -File "%~dp0tiktok-release-tool.ps1"
set "releaseToolExit=%ERRORLEVEL%"
if not "%releaseToolExit%"=="0" pause
exit /b %releaseToolExit%
