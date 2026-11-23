@echo off
setlocal
cd /d "%~dp0"

rem ==============================================================
rem  Builds TWO packages instead of one per CAD year:
rem
rem    dist\net472-acad2015-2024   net472 + AutoCAD 2015 API  ->  AutoCAD 2015 .. 2024
rem    dist\net8-acad2025-2027     net8   + AutoCAD 2026 API  ->  AutoCAD 2025 .. 2027
rem
rem  Why one binary can serve a decade of releases:
rem    Autodesk's acdbmgd/acmgd/accoremgd/AcWindows are NOT strong-named.
rem    The CLR binds them by simple name and ignores the version number, so
rem    compiling against the OLDEST API still binds on every newer host.
rem    The reverse does not work: an API introduced in 2022 does not exist
rem    in a 2015 host (MissingMethodException).
rem    Verified: the 2015-API build loads and reads/writes fine in 2026.
rem
rem  The API comes from the official NuGet package "AutoCAD.NET", so no
rem  AutoCAD installation is needed to build. To build against a real
rem  installation instead, set these before running:
rem      set CADAI_ACAD_472=C:\Program Files\Autodesk\AutoCAD 2018
rem      set CADAI_ACAD_8=D:\Program Files\Autodesk\AutoCAD 2026
rem ==============================================================

set "ACAD_LEGACY=%CADAI_ACAD_472%"
set "ACAD_CORE=%CADAI_ACAD_8%"

set "DIR472=net472-acad2015-2024"
set "DIR8=net8-acad2025-2027"

call :build %DIR472% net472 "%ACAD_LEGACY%"
if errorlevel 1 goto :fail

call :build %DIR8% net8.0-windows "%ACAD_CORE%"
if errorlevel 1 goto :fail

echo.
echo === OK ===
echo.
for /d %%d in (dist\*) do (
    echo [%%~nxd]
    dir /b "%%d"
    echo.
)
echo Load the matching folder in AutoCAD:
echo   %DIR472%  -^>  NETLOAD dist\%DIR472%\CadAi.Acad.dll
echo   %DIR8%  -^>  NETLOAD dist\%DIR8%\CadAi.Acad.dll
goto :eof


rem ===============================================================
rem :build VERSION TFM ACADDIR
rem   ACADDIR empty  -> use the NuGet AutoCAD.NET package
rem   ACADDIR given  -> use that AutoCAD installation's assemblies
rem ===============================================================
:build
set "VER=%~1"
set "TFM=%~2"
set "ACADDIR=%~3"

if not "%ACADDIR%"=="" goto :check_local

echo.
echo === Building %VER%  ^(%TFM%, AutoCAD SDK from NuGet^) ===
rem -t:Rebuild is deliberate: MSBuild's up-to-date check compares source
rem timestamps against obj\ outputs. If the system clock ever moves backwards
rem (or files are restored from a backup with future dates), the check silently
rem skips compilation and ships a stale DLL. Full rebuild costs a few seconds.
if exist "dist\%VER%" rmdir /s /q "dist\%VER%"
dotnet build src\CadAi.Acad\CadAi.Acad.csproj -c Release -t:Rebuild -f %TFM% -o "dist\%VER%" --nologo
if errorlevel 1 exit /b 1
goto :trim

:check_local
if not exist "%ACADDIR%\acdbmgd.dll" (
    echo.
    echo [FAIL] %VER% - managed assemblies not found at: %ACADDIR%
    echo        Leave the env var empty to build from the NuGet package instead.
    exit /b 1
)
echo.
echo === Building %VER%  ^(%TFM%, SDK from %ACADDIR%^) ===
if exist "dist\%VER%" rmdir /s /q "dist\%VER%"
dotnet build src\CadAi.Acad\CadAi.Acad.csproj -c Release -t:Rebuild -f %TFM% -p:AcadDir="%ACADDIR%" -o "dist\%VER%" --nologo
if errorlevel 1 exit /b 1

:trim
rem WebView2 native loader must sit next to CadAi.Acad.dll
if exist "dist\%VER%\runtimes\win-x64\native\WebView2Loader.dll" (
    copy /y "dist\%VER%\runtimes\win-x64\native\WebView2Loader.dll" "dist\%VER%\" >nul
)
rem Trim: x64 only, no docs, no debug symbols, no WPF build
if exist "dist\%VER%\runtimes" rmdir /s /q "dist\%VER%\runtimes"
del /q "dist\%VER%\*.pdb" 2>nul
del /q "dist\%VER%\*.xml" 2>nul
del /q "dist\%VER%\Microsoft.Web.WebView2.Wpf.dll" 2>nul
exit /b 0


:fail
echo.
echo === BUILD FAILED ===
exit /b 1
