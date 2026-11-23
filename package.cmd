@echo off
setlocal
cd /d "%~dp0"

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

rem Sanity check: no API key must leak into the package
powershell -NoProfile -ExecutionPolicy Bypass -Command ^
  "$m = Get-ChildItem -Recurse -File 'release\CADAI' | Select-String -Pattern 'sk-[A-Za-z0-9]{24,}' -List; if ($m) { Write-Host '[WARN] possible key in:'; $m | ForEach-Object { $_.Path } } else { Write-Host '[OK] no API key in package' }"

powershell -NoProfile -ExecutionPolicy Bypass -Command ^
  "Compress-Archive -Path 'release\CADAI' -DestinationPath 'release\CADAI.zip' -Force"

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
