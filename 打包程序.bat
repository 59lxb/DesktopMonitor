@echo off
setlocal
pushd "%~dp0" || exit /b 1
set "DOTNET_ROOT=%CD%\.dotnet"
set "DOTNET_CLI_TELEMETRY_OPTOUT=1"
set "DOTNET_NOLOGO=1"
set "NUGET_PACKAGES=%CD%\.nuget-packages"

if not exist "%DOTNET_ROOT%\dotnet.exe" (
    powershell.exe -NoProfile -File "%CD%\Get-Sdk.ps1"
    if errorlevel 1 goto failed
)

set "SOURCE=https://api.nuget.org/v3/index.json"
if exist ".nuget-feed\*.nupkg" (
    set "SOURCE=%CD%\.nuget-feed"
    set "NuGetAudit=false"
)
"%DOTNET_ROOT%\dotnet.exe" restore DesktopMonitor.csproj --locked-mode --source "%SOURCE%"
if errorlevel 1 goto failed
set "OUTPUT=publish"
rem DLL is locked while the published application is running.
if exist "publish\DesktopMonitor.dll" (
    powershell.exe -NoProfile -Command "try { [IO.File]::Open('publish\DesktopMonitor.dll','Open','ReadWrite','None').Dispose() } catch { exit 1 }"
    if errorlevel 1 (
        echo publish is in use. Using a new output directory.
        set "OUTPUT=publish-%RANDOM%-%RANDOM%"
    )
)
"%DOTNET_ROOT%\dotnet.exe" publish DesktopMonitor.csproj -c Release --no-restore -o ".\%OUTPUT%"
if errorlevel 1 goto failed
echo Published: "%CD%\%OUTPUT%\DesktopMonitor.exe"
popd
if /i not "%~1"=="--no-pause" pause
exit /b 0

:failed
echo Publish failed.
popd
if /i not "%~1"=="--no-pause" pause
exit /b 1
