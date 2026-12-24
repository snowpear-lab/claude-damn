@echo off
rem Double-click to install. Asks for administrator rights once, then runs install.ps1 with the same arguments.
fltmc >nul 2>&1 && goto run
set "SELF=%~f0"
set "OPTIONS=%*"
powershell.exe -NoProfile -Command "$p = @{ Verb = 'RunAs'; FilePath = $env:SELF }; if ($env:OPTIONS) { $p.ArgumentList = $env:OPTIONS }; Start-Process @p"
exit /b
:run
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1" %*
pause
