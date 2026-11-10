@echo off
rem ---------------------------------------------------------------------------
rem  DownloadChats.bat - downloads Twitch VOD/clip chat logs as .json files.
rem
rem  Usage:
rem    DownloadChats.bat <url-or-id-or-vod-file> [more...]
rem    DownloadChats.bat <list.txt> [-OutputFolder <dir>] [-Threads 8]
rem    DownloadChats.bat -DryRun <url-or-id-or-vod-file> [...]
rem
rem  Drag and drop VOD files, .txt lists or paste URLs as arguments.
rem  Run it with no arguments to type/paste a list interactively.
rem
rem  Chat files are written to F:\mergedTwitchVods by default. If that folder is
rem  missing you are asked for an output folder. Use -OutputFolder to choose one.
rem
rem  If the output folder requires administrator rights, the script restarts
rem  itself elevated (one UAC prompt).
rem
rem  Published next to TwitchDownloaderCLI.exe by:
rem    dotnet publish TwitchDownloaderCLI -p:PublishProfile=Windows
rem
rem  Set DOWNLOADCHATS_NOPAUSE=1 to suppress the closing pause.
rem ---------------------------------------------------------------------------
setlocal EnableExtensions
chcp 65001 >nul

set "SCRIPT_DIR=%~dp0"
set "POWERSHELL_SCRIPT=%SCRIPT_DIR%DownloadChats.ps1"

if not exist "%POWERSHELL_SCRIPT%" (
    echo [ERROR] DownloadChats.ps1 was not found next to this batch file.
    goto :fail
)

if not defined TWITCHDOWNLOADER_CLI if not exist "%SCRIPT_DIR%TwitchDownloaderCLI.exe" (
    echo [ERROR] TwitchDownloaderCLI.exe was not found next to this batch file.
    echo         Publish it with: dotnet publish TwitchDownloaderCLI -p:PublishProfile=Windows
    goto :fail
)

powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%POWERSHELL_SCRIPT%" %*
set "EXIT_CODE=%ERRORLEVEL%"

rem Exit code 3 means the work continues in an elevated window.
if "%EXIT_CODE%"=="3" exit /b 0

if /i "%DOWNLOADCHATS_NOPAUSE%"=="1" goto :done

rem Pause when Explorer launched us through "cmd.exe /c" (double click or drag
rem and drop) so the window does not vanish; stay open when no input was given.
if "%~1"=="" goto :pause
echo "%cmdcmdline%" | find /i " /c " >nul && goto :pause
goto :done

:pause
echo.
pause
goto :done

:fail
echo.
if /i "%DOWNLOADCHATS_NOPAUSE%"=="1" exit /b 1
pause
exit /b 1

:done
exit /b %EXIT_CODE%
