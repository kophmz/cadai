@echo off
setlocal EnableExtensions
set "B=%APPDATA%\Autodesk\ApplicationPlugins\CadAI.bundle"
set "TMPPROC=%TEMP%\cadai_proc.txt"
set "TMPWV2=%TEMP%\cadai_wv2.txt"
set "TMPNET=%TEMP%\cadai_net.txt"

echo.
echo ================================================
echo  CadAI install check
echo ================================================

echo.
echo [1] AutoCAD process
rem Do NOT write 2^>nul on a top-level line: the caret turns "2>nul" into a
rem literal argument and tasklist answers "invalid argument". Redirect to a
rem file instead, then search the file - no caret, no pipeline.
tasklist /FI "IMAGENAME eq acad.exe" /NH /FO CSV > "%TMPPROC%" 2>nul
findstr /I /C:"acad.exe" "%TMPPROC%" >nul 2>nul
if errorlevel 1 (
    echo     not running  ^(good - safe to install^)
) else (
    echo     RUNNING  ^(close it before installing, otherwise DLLs stay locked^)
    type "%TMPPROC%"
)
del "%TMPPROC%" >nul 2>nul

echo.
echo [2] Bundle files
echo     %B%
if not exist "%B%" (
    echo     NOT INSTALLED - run install-autoload.bat
    goto :reminder
)
if not exist "%B%\PackageContents.xml" echo     WARNING: PackageContents.xml missing - autoload will not work

set "COUNT=0"
for /d %%v in ("%B%\*") do (
    if exist "%B%\%%~nxv\CadAi.Acad.dll" (
        set /a COUNT+=1
        echo.
        echo     -- %%~nxv
        for %%f in ("%B%\%%~nxv\CadAi.Acad.dll") do echo        Acad.dll : %%~tf  %%~zf bytes
        for %%f in ("%B%\%%~nxv\CadAi.Core.dll") do echo        Core.dll : %%~tf  %%~zf bytes
    )
)
if "%COUNT%"=="0" echo     no version folders found - reinstall from the zip

echo.
echo [2b] Data root  ^(where config / skills / memory live^)
set "ATTR="
for %%A in ("%B%") do set "ATTR=%%~aA"
set "ISLINK="
if not "%ATTR%"=="%ATTR:l=%" set "ISLINK=1"
if defined ISLINK (
    echo     install : LINK  ^(bundle is a junction to your own CADAI folder^)
    for /f "usebackq delims=" %%T in (`powershell -NoProfile -Command "(Get-Item '%B%').Target"`) do echo     target  : %%T
) else (
    echo     install : COPY  ^(real folder inside ApplicationPlugins^)
)
if exist "%B%\users" (
    echo     mode    : PORTABLE  ^(all data lives inside the package^)
    echo     folder  : %B%\users
    goto :dr_done
)
echo     mode    : PORTABLE  ^(users\ will be created on the first CAD start^)
echo     folder  : %B%\users
echo     note    : copy a users\ folder here to carry settings between machines

:dr_done
if exist "%B%\users\config.json" echo     config  : found
if not exist "%B%\users\config.json" if exist "%APPDATA%\CadAI\config.json" echo     config  : not in package yet ^(a legacy copy still sits in AppData; the plugin only USES the package one^)
if not exist "%B%\users\config.json" if not exist "%APPDATA%\CadAI\config.json" echo     config  : not created yet ^(fill it in the panel once^)

echo.
echo [3] .NET 8 Desktop Runtime
set "DOTNET_DIR=%ProgramFiles%\dotnet\shared\Microsoft.WindowsDesktop.App"
if not exist "%DOTNET_DIR%" goto :net8_missing
set "NET8="
dir /b /ad "%DOTNET_DIR%" > "%TMPNET%" 2>nul
for /f "delims=" %%v in ('findstr /B /C:"8." "%TMPNET%"') do set "NET8=%%v"
del "%TMPNET%" >nul 2>nul
if not defined NET8 goto :net8_missing
echo     OK - version %NET8%
goto :webview2

:net8_missing
echo     not found - AutoCAD 2026 requires ".NET 8 Desktop Runtime (x64)"
echo     https://dotnet.microsoft.com/download/dotnet/8.0
echo     (AutoCAD 2020 / 2024 use .NET Framework 4.8, built into Win10/11)

:webview2
echo.
echo [4] WebView2 runtime
set "WV2="
call :wv2 "HKLM\SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}"
if not defined WV2 call :wv2 "HKLM\SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}"
if not defined WV2 call :wv2 "HKCU\SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}"

if defined WV2 goto :wv2_reg_ok

rem %ProgramFiles(x86)% contains a closing paren. cmd expands variables before it
rem parses a (...) block, so the ")" would close the block early ("was unexpected
rem at this time"). Keep PF86 out of blocks and use goto instead.
rem The runtime lives in Application\<version>\msedgewebview2.exe, not directly
rem under Application\, so look one level down.
set "PF86=%ProgramFiles(x86)%"
if not defined PF86 set "PF86=%ProgramFiles%"
set "WV2_DIR="
pushd "%PF86%\Microsoft\EdgeWebView\Application" 2>nul
if errorlevel 1 goto :wv2_missing
for /f "delims=" %%d in ('dir /b /ad 2^>nul') do if exist "%%d\msedgewebview2.exe" set "WV2_DIR=%%d"
popd
if not defined WV2_DIR goto :wv2_missing
if not exist "%PF86%\Microsoft\EdgeWebView\Application\%WV2_DIR%\msedgewebview2.exe" goto :wv2_missing
echo     OK - found under %PF86%\Microsoft\EdgeWebView\Application\%WV2_DIR%
echo     ^(registry entry missing, but the runtime is there^)
goto :reminder

:wv2_reg_ok
echo     OK - runtime version %WV2%
goto :reminder

:wv2_missing
echo     not found - install "Microsoft Edge WebView2 Runtime" first
echo     https://developer.microsoft.com/microsoft-edge/webview2/consumer/

:reminder
echo.
echo [5] Reminder
echo     After starting CAD, the command line should print:
echo       [CadAI] loaded v... (build MM-dd HH:mm) ...
echo     Write down that build time - it tells you which package is really loaded.
echo     Compare it with the Acad.dll timestamp above; they should match.
echo.
pause
goto :eof

rem ---------------------------------------------------------------
rem Read "pv" from an EdgeUpdate client key. Sets WV2 on success.
rem ---------------------------------------------------------------
:wv2
reg query %~1 /v pv > "%TMPWV2%" 2>nul
if errorlevel 1 exit /b 0
for /f "tokens=2,*" %%a in ('findstr /I /C:"REG_SZ" "%TMPWV2%"') do set "WV2=%%b"
del "%TMPWV2%" >nul 2>nul
exit /b 0
