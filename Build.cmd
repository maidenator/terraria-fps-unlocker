@echo off
setlocal enabledelayedexpansion

rem Usage: Build.cmd [version] [assemblyVersion]
rem Example: Build.cmd 1.2.3 1.2.3.0
set "VERSION_ARGS="
if not "%~1"=="" set "VERSION_ARGS=-p:Version=%~1"
if not "%~2"=="" set "VERSION_ARGS=%VERSION_ARGS% -p:AssemblyVersion=%~2 -p:FileVersion=%~2"

echo === Building TerrariaFpsStub (net48, x86, Release) ===
dotnet build TerrariaFpsStub\TerrariaFpsStub.csproj -c Release --no-restore %VERSION_ARGS%
if errorlevel 1 (
    dotnet build TerrariaFpsStub\TerrariaFpsStub.csproj -c Release %VERSION_ARGS%
    if errorlevel 1 exit /b 1
)

echo.
echo === Publishing unlockfps_terraria (net8.0-windows, Release) ===
dotnet publish unlockfps_terraria\unlockfps_terraria.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o out %VERSION_ARGS%
if errorlevel 1 exit /b 1

echo.
echo === Build complete. Versioned launcher in .\out ===
endlocal
