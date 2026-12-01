@echo off
setlocal
cd /d "%~dp0"
title Taku65KeyDisplayPlugin build
set "APP=Taku65KeyDisplayPlugin"
set "LOG=%~dp0build.log"
echo ============================================
echo   %APP% build
echo   Folder: %CD%
echo ============================================

if not exist "%APP%.cs" goto nosrc
if not exist "app.ico" goto nosrc
if not exist "app.manifest" goto nosrc

set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" goto nocsc
echo Compiler: %CSC%

if exist "%APP%.exe" del /f /q "%APP%.exe" >/dev/null 2>&1
if exist "%APP%.exe" goto running

echo Building %APP%.exe ...
"%CSC%" /nologo /codepage:65001 /target:winexe /optimize+ /platform:anycpu /out:%APP%.exe /win32icon:app.ico /win32manifest:app.manifest /r:System.Windows.Forms.dll /r:System.Drawing.dll %APP%.cs > "%LOG%" 2>&1
set "RC=%ERRORLEVEL%"
type "%LOG%"
if not "%RC%"=="0" goto failed
if not exist "%APP%.exe" goto failed
echo.
echo [OK] Build succeeded: %CD%\%APP%.exe
goto end

:nosrc
echo.
echo [ERROR] Source files not found in this folder.
echo Please EXTRACT the whole zip first, then run build.bat from the extracted folder.
echo Do not run build.bat directly inside the zip.
goto end

:nocsc
echo.
echo [ERROR] csc.exe not found. .NET Framework 4.x is required.
goto end

:running
echo.
echo [ERROR] %APP%.exe is running or locked. Exit it first (tray icon - right click - exit).
goto end

:failed
echo.
echo [ERROR] Build failed. Full output saved to build.log - please send it to Claude.
goto end

:end
echo.
pause
endlocal
