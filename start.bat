@echo off
cd /d "%~dp0"
dotnet run --project src\AutoDubber.Desktop\AutoDubber.Desktop.csproj
if errorlevel 1 (
    echo.
    echo AutoDubber konnte nicht gestartet werden.
    pause
)
