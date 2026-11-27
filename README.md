# AutoDubber

Plattformübergreifendes Desktop-Tool in **C# / .NET 10** (Avalonia UI + FFmpeg + libmpv), um eine hochauflösende Hauptvideodatei per Drag & Drop mit zusätzlichen Audio- und Untertitelspuren aus weiteren Dateien zu einer **MKV-Datei** zu kombinieren — inklusive **Offset**, **Strecken/Stauchen** (z. B. `25 fps` ↔ `23,976 fps`) und **Live-Vorschau über exakt dieselbe Pipeline**.

## Voraussetzungen

- **.NET 10 SDK** (`10.0.x`)
- **`ffmpeg` & `ffprobe`** im `PATH`
- **`libmpv`** *(ab Meilenstein M3 für die eingebettete Live-Vorschau)*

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

## Projektstruktur

- [`AutoDubber.slnx`](./AutoDubber.slnx) — .NET 10 Solution
- [`src/AutoDubber.Core`](./src/AutoDubber.Core) — Medienanalyse (`ffprobe`), Sync-Mathematik, Pipeline-Compiler & Export
- [`src/AutoDubber.Desktop`](./src/AutoDubber.Desktop) — Cross-Platform-GUI (Avalonia UI)
- [`tests/AutoDubber.Core.Tests`](./tests/AutoDubber.Core.Tests) — xUnit-Tests
- [`docs/`](./docs/README.md) — Lebende Projekt- & Architektur-Dokumentation inkl. Meilensteinplan und maschinenlesbarem Status ([`docs/project-state.json`](./docs/project-state.json))

## Aktueller Stand

Alle Details zu Architektur, Entscheidungen und Meilensteinen findest du in [`docs/README.md`](./docs/README.md) und [`docs/MILESTONES.md`](./docs/MILESTONES.md).
