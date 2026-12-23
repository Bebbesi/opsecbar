@echo off
rem Emergency: closes Open TaskBar and makes the original Windows taskbar visible again.
rem (Keyboard alternative: Ctrl + Alt + Shift + Q)
setlocal
set "EXE=%LOCALAPPDATA%\Programs\OpSecBar\OpSecBar.exe"
if not exist "%EXE%" set "EXE=%~dp0..\dist\OpSecBar\OpSecBar.exe"
if not exist "%EXE%" set "EXE=%~dp0..\src\OpSecBar\bin\Debug\net8.0-windows10.0.19041.0\OpSecBar.exe"
rem A copy that was not installed can be anywhere: use the one that is running.
if not exist "%EXE%" for /f "delims=" %%p in ('powershell -NoProfile -Command "(Get-Process OpSecBar -ErrorAction SilentlyContinue).Path"') do set "EXE=%%p"
if exist "%EXE%" "%EXE%" --restore

rem Still running, so it is frozen: end it, but not its --watchdog process, which then brings the Windows taskbar back.
powershell -NoProfile -Command "Get-CimInstance Win32_Process | Where-Object { $_.Name -eq 'OpSecBar.exe' -and $_.CommandLine -notlike '*--watchdog*' -and $_.SessionId -eq (Get-Process -Id $PID).SessionId } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force }"
echo Windows taskbar restored.
endlocal
