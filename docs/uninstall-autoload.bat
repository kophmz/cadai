@echo off
setlocal EnableExtensions
set "TARGET=%APPDATA%\Autodesk\ApplicationPlugins\CadAI.bundle"
set "CFGDIR=%APPDATA%\CadAI"
set "CACHEDIR=%LOCALAPPDATA%\CadAI\WebView2"

echo ================================================
echo  CadAi uninstall
echo ================================================
echo.

tasklist /FI "IMAGENAME eq acad.exe" /NH 2>nul | findstr /I /C:"acad.exe" >nul
if not errorlevel 1 goto :cadrunning

if not exist "%TARGET%" goto :notinstalled

echo Will remove:
echo   %TARGET%
echo.
echo Optional (asked separately below):
echo   %CFGDIR%      settings, API keys, memory
echo   %CACHEDIR%    WebView2 cache, 70-100 MB
echo.
set "ANS="
set /p "ANS=Continue? [y/N] "
if /i not "%ANS%"=="y" goto :cancel

rem Junction = link install. Deleting it must NOT touch the package folder
rem it points at, so use plain rmdir (removes the reparse point only).
set "ATTR="
for %%A in ("%TARGET%") do set "ATTR=%%~aA"
set "ISLINK="
if not "%ATTR%"=="%ATTR:l=%" set "ISLINK=1"
if not defined ISLINK goto :plain_wipe
echo [info] link install detected - removing the junction only.
echo        Your CADAI folder and its users\ data are left untouched.
rmdir "%TARGET%"
goto :wiped

:plain_wipe
rem Copy install: the bundle IS the data root (users\ lives inside it), so a
rem blind "rmdir /s" would destroy the config.json with the API key, every
rem skill and the memory file. Move that folder out first, ask first.
if not exist "%TARGET%\users" goto :plain_wipe2
echo.
echo [warn] %TARGET%\users holds your settings:
echo          config.json (API key), skills\, memory.md
echo        It will be moved to %TARGET%.users unless you say no.
set "ANS="
set /p "ANS=Keep that data? [Y/n] "
if /i "%ANS%"=="n" goto :plain_wipe2
if exist "%TARGET%.users" rmdir /s /q "%TARGET%.users"
move "%TARGET%\users" "%TARGET%.users" >nul
if not exist "%TARGET%.users" goto :plain_wipe2
echo [keep] data saved to: %TARGET%.users

:plain_wipe2
rmdir /s /q "%TARGET%"

:wiped
if exist "%TARGET%" goto :fail
echo.
echo [OK] plugin removed.

:cfg

if not exist "%CFGDIR%" goto :askcache
echo.
echo [old] %CFGDIR% is the LEGACY location. CadAi no longer reads it -
echo       everything lives in the package's users\ folder now.
set "ANS="
set /p "ANS=Delete this leftover folder too? [y/N] "
if /i "%ANS%"=="y" (
    rmdir /s /q "%CFGDIR%"
    echo      legacy folder deleted.
) else (
    echo      legacy folder kept.
)

:askcache
if not exist "%CACHEDIR%" goto :finish
set "ANS="
set /p "ANS=Delete WebView2 cache (%CACHEDIR%)? [y/N] "
if /i "%ANS%"=="y" (
    rmdir /s /q "%CACHEDIR%"
    echo      cache deleted.
) else (
    echo      cache kept.
)

:finish
echo.
echo Done. Restart AutoCAD to finish unloading.
echo.
pause
exit /b 0


:notinstalled
echo Not installed:
echo   %TARGET%
echo Nothing to do.
echo.
pause
exit /b 0

:cancel
echo.
echo Cancelled, nothing changed.
echo.
pause
exit /b 0

:cadrunning
echo AutoCAD is running.
echo Close ALL AutoCAD windows first - the bundle cannot be deleted while loaded.
echo.
pause
exit /b 1

:fail
echo.
echo [FAIL] Could not fully remove:
echo   %TARGET%
echo Close AutoCAD and try again, or delete the folder manually.
echo.
pause
exit /b 1
