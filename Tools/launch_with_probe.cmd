@echo off
rem ===========================================================
rem  launch_with_probe.cmd -- start the game with WowsBAProbe installed
rem
rem  Why this exists:
rem  Aslain's WoWs Mod Manager rebuilds res_mods every time you apply mods,
rem  which deletes custom mods such as WowsBAProbe. Because mods are only
rem  loaded when the game process starts, the correct order is:
rem
rem      install probe  ->  start game
rem
rem  This script enforces that order. Launch the game with this instead of
rem  the desktop shortcut whenever you have changed mods.
rem
rem  IMPORTANT: do not apply mods in Aslain's while the game is running --
rem  that wipes the probe again.
rem ===========================================================

setlocal

set "GAME_ROOT=J:\Games\World_of_Warships_CN360"
set "LAUNCHER=%GAME_ROOT%\wgc360_api.exe"
set "SCRIPT_DIR=%~dp0"

echo [1/2] Installing WowsBAProbe ...
powershell -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT_DIR%install_probe.ps1" -GameRoot "%GAME_ROOT%"
if errorlevel 1 (
    echo.
    echo [!] install failed - launch aborted
    pause
    exit /b 1
)

echo.
echo [2/2] Launching game launcher ...
if not exist "%LAUNCHER%" (
    echo [!] launcher not found: %LAUNCHER%
    pause
    exit /b 1
)
start "" "%LAUNCHER%" --open

echo.
echo Done. Click Play in the Game Center.
echo After one battle, run:  python Tools\analyze_probe.py
timeout /t 3 >nul
endlocal
