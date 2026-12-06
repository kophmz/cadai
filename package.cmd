@echo off
setlocal
cd /d "%~dp0"

rem 先确认 AutoCAD 没在跑：DLL 被占用时 xcopy 会报「共享违规」但脚本继续，
rem 结果 release 里留半套旧 DLL，插件静默加载失败——比直接报错难查得多。
tasklist /fi "imagename eq acad.exe" 2>nul | find /i "acad.exe" >nul
if not errorlevel 1 (
    echo [FAIL] AutoCAD is running. Close it first - DLLs are locked.
    goto :fail
)

rem Build both packages first (net472-acad2015-2024 / net8-acad2025-2027)
call build.cmd
if errorlevel 1 goto :fail

echo.
echo === Packing release ===
rem DANGER: release\CADAI\users is LIVE user data (config.json holds the API key,
rem skills\ holds the user's own flows). A plain "rmdir /s /q release" below
rem would delete it. Move it aside first, put it back afterwards.
set "USERSBAK="
if exist "release\CADAI\users" (
    set "USERSBAK=%TEMP%\cadai_pkg_users_backup"
    if exist "%TEMP%\cadai_pkg_users_backup" rmdir /s /q "%TEMP%\cadai_pkg_users_backup"
    xcopy /e /i /q /y "release\CADAI\users\" "%TEMP%\cadai_pkg_users_backup\" >nul
    echo [keep] release\CADAI\users backed up before repack
)

if exist release rmdir /s /q release
mkdir "release\CADAI"

rem pack whatever versions were actually built under dist
for /d %%d in (dist\*) do (
    xcopy /e /i /q /y "%%d" "release\CADAI\%%~nxd" >nul
    if errorlevel 1 (
        echo [FAIL] copy failed: %%d
        goto :fail
    )
)

if not defined USERSBAK goto :nousers
xcopy /e /i /q /y "%TEMP%\cadai_pkg_users_backup\" "release\CADAI\users\" >nul
rmdir /s /q "%TEMP%\cadai_pkg_users_backup"
echo [keep] user data restored to release\CADAI\users
:nousers

rem Loose doc files (README, bats, notes). Done in PowerShell because one of
rem them has a Chinese filename and this .cmd must stay pure ASCII - cmd would
rem read UTF-8 bytes as GBK and mangle the name.
powershell -NoProfile -ExecutionPolicy Bypass -File "docs\copy-release-docs.ps1"
if errorlevel 1 goto :fail

rem declare only the components that exist, so AutoCAD never looks for a missing module
powershell -NoProfile -ExecutionPolicy Bypass -File "docs\make-packagecontents.ps1" -Dist "dist" -Out "release\CADAI\PackageContents.xml"

rem Zip is for sharing: stash live user data (api key / token / memory) first,
rem fail hard if a key still shows up, then restore. See docs\package-zip.ps1.
powershell -NoProfile -ExecutionPolicy Bypass -File "docs\package-zip.ps1" -Root "release\CADAI" -Zip "release\CADAI.zip"
if errorlevel 1 goto :fail

echo.
echo === OK ===
echo Folder: release\CADAI
echo Zip   : release\CADAI.zip
dir /b release
goto :eof

:fail
echo.
echo === PACKAGE FAILED ===
exit /b 1
