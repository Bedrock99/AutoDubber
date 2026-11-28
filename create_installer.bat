@echo off
setlocal enabledelayedexpansion

cd /d "%~dp0"

set "APP_VERSION=%~1"
if "%APP_VERSION%"=="" (
    for /f "usebackq delims=" %%v in (`powershell -NoProfile -Command "([xml](Get-Content 'src\AutoDubber.Desktop\AutoDubber.Desktop.csproj')).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1"`) do set "APP_VERSION=%%v"
)
if "%APP_VERSION%"=="" set "APP_VERSION=1.0.0"

echo ==================================================
echo   AutoDubber Release Build (v%APP_VERSION% - win-x64)
echo ==================================================

set "ISCC_EXE="
for %%p in (
    "C:\Program Files\Inno Setup 7\ISCC.exe"
    "C:\Program Files\Inno Setup 6\ISCC.exe"
    "C:\Program Files (x86)\Inno Setup 7\ISCC.exe"
    "C:\Program Files (x86)\Inno Setup 6\ISCC.exe"
) do (
    if exist %%p (
        set "ISCC_EXE=%%~p"
        goto :found_iscc
    )
)
for /f "delims=" %%p in ('where iscc 2^>nul') do (
    set "ISCC_EXE=%%p"
    goto :found_iscc
)

echo [FEHLER] Inno Setup (ISCC.exe) wurde nicht gefunden.
echo Bitte Inno Setup 6/7 installieren oder Pfad pruefen.
exit /b 1

:found_iscc
echo [1/4] ISCC gefunden: "%ISCC_EXE%"

if exist "publish\win-x64" rmdir /s /q "publish\win-x64"
if not exist "dist" mkdir "dist"

echo [2/4] Baue Single-File Release AutoDubber.exe (v%APP_VERSION%)...
dotnet publish src\AutoDubber.Desktop\AutoDubber.Desktop.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:DebugType=none -p:DebugSymbols=false -p:Version=%APP_VERSION% -o publish\win-x64
if errorlevel 1 (
    echo [FEHLER] dotnet publish ist fehlgeschlagen!
    exit /b 1
)

if exist "publish\win-x64\AutoDubber.pdb" del /q "publish\win-x64\AutoDubber.pdb"

set "PORTABLE_ZIP=dist\AutoDubber-v%APP_VERSION%-win-x64-portable.zip"
if exist "%PORTABLE_ZIP%" del /q "%PORTABLE_ZIP%"

echo [3/4] Erstelle Portable-ZIP (%PORTABLE_ZIP%)...
powershell -NoProfile -Command "Compress-Archive -Path 'publish\win-x64\*' -DestinationPath '%PORTABLE_ZIP%' -Force"
if errorlevel 1 (
    echo [FEHLER] Portable-ZIP konnte nicht erstellt werden!
    exit /b 1
)

echo [4/4] Erstelle Inno Setup Installer (liest Version automatisch aus AutoDubber.exe)...
"%ISCC_EXE%" installer\AutoDubber.iss
if errorlevel 1 (
    echo [FEHLER] Inno Setup Kompilierung ist fehlgeschlagen!
    exit /b 1
)

echo.
echo ==================================================
echo   Fertig! Erzeugte Dateien in dist\:
echo   - %PORTABLE_ZIP%
echo   - dist\AutoDubber-v%APP_VERSION%-win-x64-setup.exe
echo ==================================================
endlocal
