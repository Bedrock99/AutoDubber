# AutoDubber

Plattformübergreifendes Desktop-Tool in **C# / .NET 10** (Avalonia UI + FFmpeg + libmpv), um eine hochauflösende Hauptvideodatei per Drag & Drop mit zusätzlichen Audio- und Untertitelspuren aus weiteren Dateien zu einer **MKV-Datei** zu kombinieren — inklusive **3-stufigem KI-/FFT-Auto-Sync**, **Tempo-Stretch** (z. B. `25 fps` ↔ `23,976 fps` + Drift-Erkennung), **automatischer Schnitt-Korrektur**, **Live-Vorschau über exakt dieselbe Pipeline** und **Batch-Queue** für ganze Serien-Ordner.

## Funktionen

- **Verlustfreier Single-Pipeline-MKV-Export (`-c:v copy`)**: Vorschau (`libmpv` über HTTP-Matroska-Pipe) und finaler MKV-Export verwenden exakt denselben `MediaPipelineCompiler` — Spurreihenfolge, Sprach-/Default-/Forced-Flags, Offset, Tempo-Stretch und Untertitel-Rewriting (SRT/ASS) sind 1:1 identisch.
- **3-stufiger Auto-Sync** ([technische Details](./docs/SYNC_TECH.md)):
  - *Stufe 1 (Optional)*: **Whisper (`Whisper.net`, Vulkan/CPU)** für sprachübergreifende Groß-Sprünge (`> 45 s`) und automatische Sprach-Tag-Erkennung.
  - *Stufe 2 (Optional)*: **KI-Stimmenentfernung (`UVR-MDX-NET-Inst_HQ_5` via DirectML/CPU)** oder FFmpeg-Center-Cancel, um Musik & Effekte sauber zu vergleichen.
  - *Stufe 3*: **Mehrpunkt-FFT (`Standard` 200 Hz, `Ultra` 500 Hz / 6s-Raster, `Deep` 500 Hz / 3s-Raster, `ExtendedCut` Global-Pfad)** mit Video-FPS-Priorisierung, RANSAC-Drift-Korrektur, Multi-Korridor-Whisper-Scan, DP-Pfad-Tracking über beliebige Mehrminuten-Schnitte (inkl. Video-Schwarzblenden-/Szenen-Snapping) und 5s-Gleitfenster-Schnittpräzisierung.
- **Manuelle Feinkontrolle & Vorschau-Hilfen**: Live-Wellenform (30 Hz, zoombar, inkl. Schnittmarkern), farbige Delay-Leiste unter der Trackbar (inkl. Live-Umrandung des aktiven Segments), `-10s`/`-1s`/`+1s`/`+10s` & Frame-Step, **Lautstärkeslider pro Audiospur** (`0–200 %`, Standard `100 %` = Original, erst ab `±5 %` Abweichung aktiv für verlustfreies Stream-Copy), **A/B-Stereo-Compare** direkt im Vorschau-Audio-Dropdown (Links = Hauptaudio, Rechts = Zusatzspur), **Dual-Video-Vergleich** in der Vorschau (*Nebeneinander*, *Übereinander* sowie *Aufeinander mit vertikaler Maus-Trennlinie* über GLSL-Shader, 1:1 synchronisiert zu Delay/Stretch/Schnitten, niemals im MKV-Export), 2-Punkt-Kalibrierung, stückweise `CutPoints` (inkl. Verschieben von Schnitt-Zeitpunkten auf die Millisekunde per `-10s…+10s` / `±10 ms` oder *An Playhead setzen*), optionales Füllen fehlender Ton-Lücken mit Original-Audio sowie `.autodubber.json`-Projektdateien (inkl. „Mit AutoDubber öffnen“-Kontextmenü).
- **Batch & Export-Queue**: Automatische Episoden-Paarung für Serien-Unterordner, flache Ordner oder getrennte Haupt-/Zusatzordner (`EpisodeMatcher`), Übernahme von Spur-Vorlagen aus dem Einzel-Editor, sequentieller Auto-Sync & MKV-Export mit Szene-Release-Dateinamen (`SceneReleaseNamer`).

## Voraussetzungen

- **.NET 10 SDK** (`10.0.x`) — *nur für Entwicklung/Build nötig; der Windows-Installer und das Portable-ZIP sind self-contained.*
- **`ffmpeg` & `ffprobe`**:
  - Gesucht wird neben `AutoDubber.exe`, in `%LOCALAPPDATA%\AutoDubber\tools` und im `PATH`.
  - Unter **Windows** bietet AutoDubber beim Start automatisch einen einmaligen Download an, falls `ffmpeg`/`ffprobe` fehlen.
- **`libmpv`**:
  - **Windows**: Wird automatisch über `Endpne.LibMPV.Windows` mitgeliefert (`libmpv-2.dll`).
  - **Linux**: Systempaket installieren (z. B. `sudo apt install libmpv2` oder `mpv` / `libmpv-dev`).
  - **macOS**: Über Homebrew installieren (`brew install mpv`).

## Schnellstart (Entwicklung)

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

Am einfachsten lokal mit installiertem **Inno Setup 6/7** über [`create_installer.bat`](./create_installer.bat) (erzeugt z. B. `dist/AutoDubber-v1.6.1-win-x64-portable.zip` + `dist/AutoDubber-v1.6.1-win-x64-setup.exe`; Inno Setup liest die Version automatisch direkt aus `AutoDubber.exe`):

```bat
create_installer.bat
```

Bei jedem neuen Git-Versions-Tag (`v*`, z. B. `v1.6.1`) baut [`.github/workflows/release.yml`](./.github/workflows/release.yml) automatisch Setup-`.exe`, Portable-`.zip` & `SHA256SUMS.txt` und veröffentlicht ein GitHub Release.

Manuelle Single-EXE / Cross-Platform-Builds:

```bash
# Windows Single-File (AutoDubber.exe, inkl. .NET Runtime, libmpv, DirectML & Whisper Vulkan)
dotnet publish src/AutoDubber.Desktop/AutoDubber.Desktop.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true

# Linux (x64, setzt ffmpeg + libmpv.so.2 im System voraus)
dotnet publish src/AutoDubber.Desktop/AutoDubber.Desktop.csproj -c Release -r linux-x64 --self-contained false

# macOS (Apple Silicon, setzt ffmpeg + brew mpv voraus)
dotnet publish src/AutoDubber.Desktop/AutoDubber.Desktop.csproj -c Release -r osx-arm64 --self-contained false
```

> KI-Modelle (`UVR-MDX-NET-Inst_HQ_5.onnx`, `ggml-small.bin` / `ggml-base.bin`) werden bei der ersten Nutzung on-demand nach `%LOCALAPPDATA%\AutoDubber\models` geladen.

## Projektstruktur

- [`AutoDubber.slnx`](./AutoDubber.slnx) — .NET 10 Solution
- [`src/AutoDubber.Core`](./src/AutoDubber.Core) — Medienanalyse (`ffprobe`), Sync-Mathematik, 3-stufiger Auto-Sync, Pipeline-Compiler & Batch-Engine
- [`src/AutoDubber.Desktop`](./src/AutoDubber.Desktop) — Cross-Platform-GUI (Avalonia UI → `AutoDubber.exe`)
- [`installer/AutoDubber.iss`](./installer/AutoDubber.iss) & [`create_installer.bat`](./create_installer.bat) — Windows-Setup (Inno Setup) & Portable-ZIP-Build
- [`.github/workflows/release.yml`](./.github/workflows/release.yml) — Automatischer Release-Workflow für `v*`-Tags
- [`tests/AutoDubber.Core.Tests`](./tests/AutoDubber.Core.Tests) — xUnit-Tests
- [`docs/`](./docs/README.md) — Lebende Projekt- & Architektur-Dokumentation inkl. Meilensteinplan und maschinenlesbarem Status ([`docs/project-state.json`](./docs/project-state.json))

## Aktueller Stand

Alle Details zu Architektur, Entscheidungen und Meilensteinen findest du in [`docs/README.md`](./docs/README.md) und [`docs/MILESTONES.md`](./docs/MILESTONES.md).
