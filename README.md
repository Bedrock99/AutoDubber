# AutoDubber

Plattformübergreifendes Desktop-Tool in **C# / .NET 10** (Avalonia UI + FFmpeg + libmpv), um eine hochauflösende Hauptvideodatei per Drag & Drop mit zusätzlichen Audio- und Untertitelspuren aus weiteren Dateien zu einer **MKV-Datei** zu kombinieren — inklusive **Offset**, **Strecken/Stauchen** (z. B. `25 fps` ↔ `23,976 fps`) und **Live-Vorschau über exakt dieselbe Pipeline**.

## Voraussetzungen

- **.NET 10 SDK** (`10.0.x`)
- **`ffmpeg` & `ffprobe`** im `PATH`
- **`libmpv`**:
  - **Windows**: Wird automatisch über das NuGet-Paket `Endpne.LibMPV.Windows` mitgeliefert (`libmpv/win-x64/libmpv-2.dll`).
  - **Linux**: Systempaket installieren (z. B. `sudo apt install libmpv2` oder `mpv` / `libmpv-dev`).
  - **macOS**: Über Homebrew installieren (`brew install mpv`).

## Schnellstart

### Windows
Einfach [`start.bat`](./start.bat) doppelklicken oder im Terminal ausführen:

```bat
start.bat
```

### Cross-Platform (Windows / Linux / macOS)

```bash
dotnet run --project src/AutoDubber.Desktop/AutoDubber.Desktop.csproj
```

Tests ausführen:

```bash
dotnet test
```

## Release-Build, Installer & Portable (Windows)

Am einfachsten lokal mit installiertem **Inno Setup 6/7** über [`create_installer.bat`](./create_installer.bat) (erzeugt `dist/AutoDubber-v1.0.0-win-x64-portable.zip` + `dist/AutoDubber-v1.0.0-win-x64-setup.exe`; Inno Setup liest die Version automatisch direkt aus `AutoDubber.exe`):

```bat
create_installer.bat
```

Bei jedem neuen Git-Versions-Tag (`v*`, z. B. `v1.0.0`) baut [`.github/workflows/release.yml`](./.github/workflows/release.yml) automatisch Setup-`.exe`, Portable-`.zip` & `SHA256SUMS.txt` und veröffentlicht ein GitHub Release.

Manuelle Single-EXE / Cross-Platform-Builds:

```bash
# Windows Single-File (AutoDubber.exe, inkl. .NET Runtime, libmpv, DirectML & Whisper Vulkan)
dotnet publish src/AutoDubber.Desktop/AutoDubber.Desktop.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true

# Linux (x64, setzt ffmpeg + libmpv.so.2 im System voraus)
dotnet publish src/AutoDubber.Desktop/AutoDubber.Desktop.csproj -c Release -r linux-x64 --self-contained false

# macOS (Apple Silicon, setzt ffmpeg + brew mpv voraus)
dotnet publish src/AutoDubber.Desktop/AutoDubber.Desktop.csproj -c Release -r osx-arm64 --self-contained false
```

> `ffmpeg` / `ffprobe` werden direkt neben `AutoDubber.exe`, unter `%LOCALAPPDATA%\AutoDubber\tools` sowie im `PATH` gesucht (bei Fehlen bietet die App unter Windows einen einmaligen automatischen Download an).  
> KI-Modelle (`UVR-MDX-NET-Inst_HQ_5.onnx`, `ggml-small.bin` / `ggml-base.bin`) werden bei der ersten Nutzung on-demand nach `%LOCALAPPDATA%\AutoDubber\models` geladen.

## Projektstruktur

- [`AutoDubber.slnx`](./AutoDubber.slnx) — .NET 10 Solution
- [`src/AutoDubber.Core`](./src/AutoDubber.Core) — Medienanalyse (`ffprobe`), Sync-Mathematik, Pipeline-Compiler & Export
- [`src/AutoDubber.Desktop`](./src/AutoDubber.Desktop) — Cross-Platform-GUI (Avalonia UI → `AutoDubber.exe`)
- [`installer/AutoDubber.iss`](./installer/AutoDubber.iss) & [`create_installer.bat`](./create_installer.bat) — Windows-Setup (Inno Setup) & Portable-ZIP-Build
- [`.github/workflows/release.yml`](./.github/workflows/release.yml) — Automatischer Release-Workflow für `v*`-Tags
- [`tests/AutoDubber.Core.Tests`](./tests/AutoDubber.Core.Tests) — xUnit-Tests
- [`docs/`](./docs/README.md) — Lebende Projekt- & Architektur-Dokumentation inkl. Meilensteinplan und maschinenlesbarem Status ([`docs/project-state.json`](./docs/project-state.json))

## Aktueller Stand

Alle Details zu Architektur, Entscheidungen und Meilensteinen findest du in [`docs/README.md`](./docs/README.md) und [`docs/MILESTONES.md`](./docs/MILESTONES.md).
