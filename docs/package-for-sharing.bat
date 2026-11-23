@echo off
setlocal EnableExtensions
rem ================================================================
rem  Build a clean copy of this package, ready to send to someone else.
rem
rem  What it does:
rem    copies everything EXCEPT users\  into  ..\CadAi-package
rem
rem  Why users\ is excluded:
rem    it holds config.json (plaintext API key), memory.md and your own
rem    skills. Shipping it leaks your key and freezes YOUR data path
rem    into the copy. The recipient's first AutoCAD start creates a fresh
rem    users\ by itself (no marker needed on a machine that never ran
rem    CadAi) and pulls in whatever they already had in %APPDATA%\CadAI.
rem
rem  NOTE: keep this file pure ASCII. cmd.exe reads .bat in the OEM
rem  codepage (GBK on zh-CN); UTF-8 Chinese bytes here corrupt parsing.
rem ================================================================

set "SRC=%~dp0"
for %%A in ("%~dp0..") do set "PARENT=%%~fA"
set "OUT=%PARENT%\CadAi-package"

echo ================================================
echo  CadAi - build package for sharing
echo ================================================
echo   from : %SRC%
echo   to   : %OUT%
echo.

if not exist "%SRC%PackageContents.xml" goto :nopkg
where robocopy >nul 2>nul
if errorlevel 1 goto :norobo

if not exist "%OUT%" goto :copy
echo [note] %OUT% already exists - replacing it
rmdir /s /q "%OUT%"
if exist "%OUT%" goto :locked

:copy
robocopy "%SRC%." "%OUT%" /E /XD "%SRC%users" /NFL /NDL /NJH /NJS /NP >nul
set "RC=%ERRORLEVEL%"
if %RC% GEQ 8 goto :fail

rem Sanity checks. A silent leak here is the whole point of this script.
if exist "%OUT%\users" goto :leak
if not exist "%OUT%\net8-acad2025-2027\CadAi.Acad.dll" if not exist "%OUT%\net472-acad2015-2024\CadAi.Acad.dll" goto :fail

echo [OK] package ready:
echo   %OUT%
echo.
echo   users\         excluded  ^(config.json / skills / memory stay private^)
echo   every seat     gets its own users\ on first CAD start
echo.
echo Next:
echo   1. zip this folder and send it
echo   2. on the other machine: extract somewhere writable  ^(NOT Program Files^)
echo   3. run install-autoload.bat  -^> links the bundle to that folder,
echo      data lives in the folder, nothing is stored on C:
echo.

set "ANS="
set /p "ANS=Create the .zip now? [y/N] "
if /i not "%ANS%"=="y" goto :end

set "ZIP=%OUT%.zip"
if exist "%ZIP%" del /q "%ZIP%"
powershell -NoProfile -Command "Compress-Archive -Path '%OUT%\*' -DestinationPath '%ZIP%' -Force"
if errorlevel 1 goto :zipfail
echo [OK] %ZIP%
goto :end


:nopkg
echo [FAIL] Not a CadAi package folder:
echo        %SRC%
echo        Need PackageContents.xml next to the net472/net8 folders.
pause
exit /b 1

:norobo
echo [FAIL] robocopy not found. It ships with Windows Vista and later;
echo        this system looks unusual. Copy the folder by hand instead,
echo        leaving out users\.
pause
exit /b 1

:locked
echo [FAIL] Could not clear the old output folder:
echo        %OUT%
echo        Close any Explorer window inside it and retry.
pause
exit /b 1

:leak
echo [FAIL] users\ ended up in the output folder. Refusing to continue -
echo        that folder would leak your API key.
echo        Delete %OUT% manually, reinstall robocopy, try again.
pause
exit /b 1

:fail
echo [FAIL] Copy failed. Check free space and permissions on:
echo        %OUT%
pause
exit /b 1

:zipfail
echo [WARN] Package folder is fine, but zipping failed.
echo        Zip it manually: right-click %OUT% -^> Send to -^> Compressed folder
pause
exit /b 0

:end
pause
exit /b 0
