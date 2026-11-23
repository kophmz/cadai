@echo off
setlocal EnableExtensions
rem ================================================================
rem  CadAi installer - the ONLY one. Portable (junction) install.
rem
rem  What it does:
rem    1. makes sure <this folder>\users exists  (data root, stays here)
rem    2. points  %APPDATA%\Autodesk\ApplicationPlugins\CadAI.bundle
rem       at this folder with a directory junction - a pointer, NOT a copy
rem
rem  Nothing is copied to C:. The bundle is just a link, so the plugin
rem  DLLs AND the data (config.json with the API key, memory.md, skills\)
rem  all stay inside this CADAI folder. That is what makes it portable:
rem  copy or move the folder anywhere, run this script once, done.
rem
rem  Moved / renamed / changed drive? Run this script again from the new
rem  location. It deletes the stale link and re-points it. Settings come
rem  along inside users\, so no key has to be re-entered.
rem
rem  Uninstall: uninstall-autoload.bat
rem
rem  Keep this file pure ASCII: cmd reads .bat in the OEM codepage (GBK
rem  on zh-CN), so UTF-8 Chinese bytes here corrupt command parsing.
rem ================================================================

set "TARGET=%APPDATA%\Autodesk\ApplicationPlugins\CadAI.bundle"
set "TARGETPARENT=%APPDATA%\Autodesk\ApplicationPlugins"

for %%A in ("%~dp0.") do set "PKGDIR=%%~fA"

echo ================================================
echo  CadAi - install (portable, nothing is stored on C:)
echo ================================================
echo   package : %PKGDIR%
echo   link    : %TARGET%
echo.

if not exist "%PKGDIR%\PackageContents.xml" goto :nopkg
if not exist "%PKGDIR%\net8-acad2025-2027\CadAi.Acad.dll" if not exist "%PKGDIR%\net472-acad2015-2024\CadAi.Acad.dll" goto :nopkg

for %%A in ("%TARGET%") do set "TGTF=%%~fA"
if /i "%PKGDIR%"=="%TGTF%" goto :selflink

rem AutoCAD keeps loaded assemblies alive; swapping the link under a running
rem CAD looks exactly like "I reinstalled but nothing changed".
tasklist /FI "IMAGENAME eq acad.exe" /NH 2>nul | findstr /I /C:"acad.exe" >nul
if not errorlevel 1 goto :cadrunning

rem Data root lives in the package. Create it here so the layout is obvious;
rem the plugin would create it on first start anyway.
if not exist "%PKGDIR%\users" mkdir "%PKGDIR%\users"
if not exist "%PKGDIR%\users\skills" mkdir "%PKGDIR%\users\skills"

if not exist "%TARGETPARENT%" mkdir "%TARGETPARENT%" 2>nul

rem Probe the NAME, not the contents. A link whose target was moved away
rem reports "not exist" yet still occupies the name, and mklink would then
rem fail with "already exists" - exactly the case after moving this folder.
rem Listing the parent directory sees the name even when the link dangles.
set "HASENTRY="
for /f "delims=" %%N in ('dir /b /a "%TARGETPARENT%" 2^>nul ^| findstr /i /x /c:"CadAI.bundle"') do set "HASENTRY=1"
if not defined HASENTRY goto :makelink

rem A junction (dangling or not) deletes cleanly and never touches its target.
rmdir "%TARGET%" 2>nul
if not exist "%TARGET%" goto :makelink

rem Still there after rmdir: a REAL folder left by an older copy-install.
echo [WARN] %TARGET% exists as a REAL folder (an older copy install).
if exist "%TARGET%\users" echo        It holds settings: config.json / skills / memory.md
echo        Those get merged into: %PKGDIR%\users
echo        then the old folder is deleted. After that nothing lives on C:.
echo.
set "ANS="
set /p "ANS=Replace it with a link to this package? [y/N] "
if /i not "%ANS%"=="y" goto :cancel

set "OLDDATA="
if not exist "%TARGET%\users" goto :replacenow
set "OLDDATA=%TEMP%\cadai_oldusers_backup"
if exist "%OLDDATA%" rmdir /s /q "%OLDDATA%"
xcopy /e /i /q /y "%TARGET%\users\" "%OLDDATA%\" >nul
echo        old users folder saved to %OLDDATA%

:replacenow
rmdir /s /q "%TARGET%"
if exist "%TARGET%" goto :locked
mklink /J "%TARGET%" "%PKGDIR%" >nul
if errorlevel 1 goto :linkfail
if not exist "%TARGET%\PackageContents.xml" goto :linkfail

if not defined OLDDATA goto :done
rem Merge. Old settings win on conflicts: that is the data this machine has
rem actually been using, so the key and skills you already filled in survive.
xcopy /e /i /q /y "%OLDDATA%\" "%PKGDIR%\users\" >nul
rmdir /s /q "%OLDDATA%"
echo        old settings merged into %PKGDIR%\users
goto :done

:makelink
mklink /J "%TARGET%" "%PKGDIR%" >nul
if errorlevel 1 goto :linkfail
if not exist "%TARGET%\PackageContents.xml" goto :linkfail

:done
echo.
echo [OK] installed:
echo   %TARGET%
echo     -^> %PKGDIR%
echo     (a link, not a copy - C: holds nothing but this pointer)
echo.
echo Data root: %PKGDIR%\users
echo   config.json / memory.md / skills\ all live there.
echo.
echo Moved this folder? Just run install-autoload.bat again from the
echo new place - it re-points the link, settings follow the folder.
echo.
echo Restart AutoCAD - the plugin loads automatically.
echo   net472-acad2015-2024  -^>  AutoCAD 2015 .. 2024
echo   net8-acad2025-2027    -^>  AutoCAD 2025 .. 2027
echo.
echo To remove: uninstall-autoload.bat
echo.
pause
exit /b 0


:nopkg
echo.
echo [FAIL] Not a CadAi package folder:
echo        %PKGDIR%
echo        Need PackageContents.xml plus a version folder.
echo        Run this from the extracted CADAI folder.
echo.
pause
exit /b 1

:selflink
echo.
echo [FAIL] You are inside the installed bundle:
echo        %PKGDIR%
echo        That IS the link target, so linking it to itself would break it.
echo        Run install-autoload.bat from the real CADAI folder instead.
echo.
pause
exit /b 1

:linkfail
echo.
echo [FAIL] Could not create the directory junction.
echo        Usual causes: no permission on
echo          %TARGETPARENT%
echo        or this folder is on a network drive (a junction must point at
echo        a local disk). Move the CADAI folder to a local drive and retry.
echo.
pause
exit /b 1

:locked
echo.
echo [FAIL] Could not delete the old folder. Close AutoCAD, and close any
echo        Explorer window opened inside it, then retry.
echo.
pause
exit /b 1

:cancel
echo.
echo Cancelled, nothing changed.
echo.
pause
exit /b 0

:cadrunning
echo.
echo AutoCAD is running.
echo Close ALL AutoCAD windows first - loaded assemblies cannot be swapped.
echo Run this again after that.
echo.
pause
exit /b 1
