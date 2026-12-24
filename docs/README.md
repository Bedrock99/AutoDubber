# AutoDubber — Dokumentation & Projektstatus

> **Wichtige Arbeitsregel (für Menschen & KI-Agenten):**  
> Dieser `docs/`-Ordner ist die **Single Source of Truth** für den Projektstand.  
> Bei jedem abgeschlossenen Meilenstein, jeder Architektur-Entscheidung oder Status-Änderung müssen sowohl die menschenlesbaren `.md`-Dateien als auch [`project-state.json`](./project-state.json) **sofort** aktualisiert werden.

---

## Projektziel

**AutoDubber** ist ein plattformübergreifendes Desktop-Tool in **C# / .NET 10** (Windows, Linux, macOS), mit dem eine hochauflösende Hauptvideodatei (z. B. englischer Release ohne deutsche Tonspur) per Drag & Drop mit weiteren Quelldateien (z. B. deutsche Tonspuren und Untertitel) zu einer gemeinsamen **MKV-Datei** kombiniert wird.

### Kernanforderungen
1. **Cross-Platform (.NET 10 + Avalonia UI)**: Lauffähig unter Windows, Linux und macOS.
2. **Drag & Drop Rollenmodell**: Eine **Hauptdatei** (liefert das Master-Video und die Zeitachse) + beliebig viele **Zusatzdateien** (liefern weitere Audio-/Untertitelspuren).
3. **Spurenauswahl & Metadaten**: Frei wählbar, welche Spuren (aus Haupt- und Zusatzdateien) in welcher Reihenfolge, Sprache und mit welchen Flags (`Default`, `Forced`) ins Endvideo kommen.
4. **Zeit-Anpassung (Sync)**: Spuren aus Zusatzdateien lassen sich per **Offset** (Versatz) und **Strecken/Stauchen** (Tempo/FPS-Anpassung, z. B. PAL `25 fps` ↔ NTSC `23,976 fps`) anpassen.
5. **Live-Vorschau über exakt denselben Weg**: Die Vorschau zeigt **ausschließlich die fürs Endvideo ausgewählten Spuren** (inkl. Umschaltung zwischen Audio- & Untertitelspuren) und nutzt dafür **denselben Pipeline-Compiler / FFmpeg-Graph** wie der finale MKV-Export.
6. **Zielformat**: **MKV** (Matroska), verlustfreie Übernahme des Hauptvideos (`-c:v copy`).

---

## Aktueller Stand (Snapshot)

- **Aktuelle Phase**: **v1.6.0 / M7 abgeschlossen** (Schnitt-Zeitpunkte auf der Zeitleiste inkl. Millisekunden per `-10s…+10s` / `±10 ms` & *Schnitt an Playhead setzen* verschiebbar; Lautstärkeslider pro Audiospur ab `±5 %` Abweichung in Vorschau, A/B-Compare, MKV-Export & Batch-Vorlagen; Dual-Video-Vergleich in der Live-Vorschau, A/B-Stereo-Compare im Audio-Dropdown, farbige Delay-Segment-Leiste mit aktivem Live-Rahmen sowie Batch-Workflow & Export-Queue aus M7 und 3-stufiger C#-KI-/FFT-Auto-Sync aus M6/`v1.3.0`).
- **Alle geplanten Meilensteine (M0–M7)**: **`done`**
- **Verifizierte Umgebung**:
  - `.NET SDK`: `10.0.401`
  - `ffmpeg` & `ffprobe`: `9.0.1` im `PATH` vorhanden (inkl. `librubberband` und `libass`)
  - `libmpv`: unter Windows via NuGet-Paket `Endpne.LibMPV.Windows 0.41.0` (`libmpv/win-x64/libmpv-2.dll`, Ladetest erfolgreich); unter Linux/macOS über System-`libmpv` (`libmpv.so.2` / `libmpv.2.dylib`)
  - **Lokale C#-KI-Backends**: `Whisper.net 1.9.1` (+ `Runtime` / `Runtime.Vulkan`) & `Microsoft.ML.OnnxRuntime.DirectML 1.24.4` (Modelle on-demand nach `%LOCALAPPDATA%\AutoDubber\models`)
- **Code-Status**:
  - `AutoDubber.slnx` mit `AutoDubber.Core`, `AutoDubber.Desktop` (`AutoDubber.exe` v1.6.0, Fenstertitel `AutoDubber - v<Version>`, Avalonia `11.3.23`, `CommunityToolkit.Mvvm` `8.4.2`) und `AutoDubber.Core.Tests` (`68/68` Tests bestanden), plus Windows-Installer (`installer/AutoDubber.iss`, `create_installer.bat`) & Tag-Release-Workflow (`.github/workflows/release.yml`).

---

## Dateien im `docs/`-Ordner

| Datei | Zweck | Zielgruppe |
| :--- | :--- | :--- |
| [`README.md`](./README.md) | Übersicht, Kernanforderungen, aktueller Status, Dokument-Index | Mensch & KI |
| [`ARCHITECTURE.md`](./ARCHITECTURE.md) | Technische Architektur, Single-Pipeline-Konzept, Sync-Mathematik, UI-Layout | Mensch & KI |
| [`SYNC_TECH.md`](./SYNC_TECH.md) | Tiefen-Referenz: 3-stufiges Auto-Sync (Whisper, MDX-Net `Inst_HQ_5`, FFT), Schnitterkennung & Original-Audio-Fallback | Mensch & KI |
| [`MILESTONES.md`](./MILESTONES.md) | Meilensteine M0–M7 mit Aufgaben, Akzeptanzkriterien und Status | Mensch & KI |
| [`project-state.json`](./project-state.json) | Strukturierter, maschinenlesbarer Live-Zustand des Projekts | KI-Agenten & Tooling |
