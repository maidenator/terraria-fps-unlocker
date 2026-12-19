@echo off
setlocal enabledelayedexpansion

echo === Building TerrariaFpsStub (net48, x86, Release) ===
dotnet build TerrariaFpsStub\TerrariaFpsStub.csproj -c Release --no-restore
if errorlevel 1 (
    dotnet build TerrariaFpsStub\TerrariaFpsStub.csproj -c Release
    if errorlevel 1 exit /b 1
)

echo.
echo === Publishing unlockfps_terraria (net8.0-windows, Release) ===
if exist out\unlockfps_terraria.exe del /f /q out\unlockfps_terraria.exe
if exist out\unlockfps_terraria.pdb del /f /q out\unlockfps_terraria.pdb
dotnet publish unlockfps_terraria\unlockfps_terraria.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o out
if errorlevel 1 exit /b 1

echo.
echo === Build complete! Output in .\out\unlockfps_terraria.exe ===
endlocal
