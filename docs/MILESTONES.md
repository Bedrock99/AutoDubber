# Meilensteine — AutoDubber

Letzte Aktualisierung: **2026-11-27**

| Meilenstein | Titel | Status |
| :--- | :--- | :--- |
| **M0** | Konzept & Dokumentations-Basis | `done` |
| **M1** | Solution-Setup, Domain-Modell & FFprobe-Inspektion | `done` |
| **M2** | Single-Pipeline-Compiler & MKV-Export | `planned` |
| **M3** | Live-Vorschau über dieselbe Pipeline (`libmpv` + Pipe) | `planned` |
| **M4** | Avalonia Desktop-UI, Drag & Drop & Sync-Werkzeuge | `planned` |
| **M5** | Erweiterte Sync-Hilfen (A/B Stereo-Compare & Wellenform) | `planned` |
| **M6** | Batch-Workflow, Feinschliff & Cross-Platform-Packaging | `planned` |

---

## M0 — Konzept & Dokumentations-Basis (`done`)
- **Ziel**: Vollständiges technisches Konzept abstimmen und den `docs/`-Ordner (menschenlesbar + maschinenlesbar) anlegen, bevor Code geschrieben wird.
- **Ergebnisse**:
  - [`README.md`](./README.md), [`ARCHITECTURE.md`](./ARCHITECTURE.md), [`MILESTONES.md`](./MILESTONES.md) und [`project-state.json`](./project-state.json) angelegt.
  - Rahmenbedingungen fixiert: `.NET 10`, Avalonia UI, `ffmpeg`/`ffprobe` aus `PATH`, Zielcontainer `MKV`.

---

## M1 — Solution-Setup, Domain-Modell & FFprobe-Inspektion (`done`)
- **Ziel**: Lauffähige `.NET 10`-Solution mit Core-Logik zum Einlesen und Analysieren beliebiger Video-/Audio-/Untertiteldateien.
- **Umgesetzt**:
  1. `AutoDubber.slnx`, `AutoDubber.Core`, `AutoDubber.Desktop` (Avalonia `11.3.23` + `CommunityToolkit.Mvvm` `8.4.2`) und `AutoDubber.Core.Tests` (xUnit) angelegt.
  2. `ToolLocator` implementiert: plattformübergreifende Suche nach `ffmpeg`/`ffprobe` im `PATH` sowie Erkennung von Version und Capabilities (`librubberband`, `libass`).
  3. Domain-Modelle (`DubProject`, `MediaSource`, `MediaTrack`, `OutputTrackConfig`, `SyncSettings`, `TrackDisposition`, `MediaChapter`) angelegt.
  4. `FFprobeInspector` + `SyncMath` implementiert (inkl. Parsing von rationalen FPS, Stream-Typ-Indizes, MKV-`DURATION`-Tags, Kapiteln und 2-Punkt-Kalibrierung).
  5. Unit- und Integrationstests (`SyncMathTests`, `FFprobeInspectorTests`) erstellt.
- **Verifiziert**:
  - `dotnet build` mit `0` Warnungen und `0` Fehlern.
  - `dotnet test` mit `11/11` bestandenen Tests inkl. realer FFprobe-Inspektion auf einer Datei aus `files/`.

---

## M2 — Single-Pipeline-Compiler & MKV-Export (`planned`)
- **Ziel**: Zentraler `MediaPipelineCompiler`, der aus `DubProject` einen deterministischen FFmpeg-Bauplan erzeugt und damit eine valide `.mkv`-Datei exportiert.
- **Aufgaben**:
  1. `MediaPipelineCompiler` entwickeln (`PipelineSpec` mit Inputs, Stream-Mappings, Filtergraphen, Metadaten).
  2. Video-Stream-Copy (`-c:v copy`) und verlustfreien Audio-Copy für unveränderte bzw. nur per `-itsoffset` verschobene Spuren implementieren.
  3. Audio-Stretch/Compress-Filtergraph implementieren:
     - Modus *Speed + Pitch* (`asetrate` + `aresample`)
     - Modus *Tempo ohne Pitch* (`rubberband` mit Fallback `atempo`)
     - Kombination aus Stretch + Offset (inkl. negativem/positivem Versatz).
  4. Text-Untertitel-Resync (`SRT`, `ASS/SSA`) auf Timecode-Ebene implementieren.
  5. `MkvExporter` mit Fortschritts-Streaming (`-progress pipe:1`) und Abbruch-Unterstützung bauen.
  6. Unit-Tests für Filtergraph-Generierung, Seek-Umrechnung und SRT/ASS-Transformation erstellen; Integrationstest mit realem MKV-Export.
- **Akzeptanzkriterien**:
  - Exportierte MKV enthält exakt die ausgewählten Spuren in gewählter Reihenfolge mit korrekten Sprach-/Titel-/Default-/Forced-Flags.
  - Offset und Stretch (inkl. PAL `25 → 23,976 fps`) sind im Export nachweisbar synchron.

---

## M3 — Live-Vorschau über dieselbe Pipeline (`libmpv` + Pipe) (`planned`)
- **Ziel**: Eingebettete Live-Vorschau in Avalonia, die **dieselbe `PipelineSpec`** wie der Export verwendet.
- **Aufgaben**:
  1. Cross-Platform `libmpv`-Wrapper und Avalonia-Video-Control integrieren (inkl. klarer Bereitstellung/Erkennung der nativen `libmpv`-Bibliothek auf Windows, Linux, macOS).
  2. `PreviewStreamSession` bauen: Nutzt `MediaPipelineCompiler.CompileForPreview(project, seekTime)`, startet `ffmpeg` mit berechnetem Input-Seek $t_{\text{src}} = (T - \Delta t)/s$ pro Quelle und streamt `-f matroska pipe:1` direkt in `libmpv`.
  3. Live-Spurumschaltung im Player implementieren (zeigt ausschließlich die ausgewählten Audio- & Untertitelspuren).
  4. Debounced Auto-Reload bei Änderung von Offset, Stretch oder Spurenauswahl unter Beibehaltung der aktuellen Wiedergabeposition $T$.
- **Akzeptanzkriterien**:
  - Seek auf beliebige Zeitposition $T$ startet die Vorschau zügig (< 1 s bei lokalem Material) mit korrektem Audio- und Untertitel-Sync.
  - Umschalten zwischen den ausgewählten Audio- und Untertitelspuren funktioniert live im Player.

---

## M4 — Avalonia Desktop-UI, Drag & Drop & Sync-Werkzeuge (`planned`)
- **Ziel**: Vollständig bedienbare Cross-Platform-Oberfläche für den kompletten Arbeitsablauf.
- **Aufgaben**:
  1. Hauptfenster-Layout mit Drag-&-Drop-Zonen (Hauptdatei + beliebige Zusatzdateien).
  2. Spurenauswahl-Tabelle: Checkboxen, Reihenfolge (Hoch/Runter/Drag), editierbare Metadaten (`Language`, `Title`, `Default`, `Forced`).
  3. Sync-Steuerung pro Zusatzdatei/Spur: Offset-Schritte (`±10ms`, `±100ms`, `±1s`, Direkteingabe), Stretch-Faktor, FPS-Presets (`25→23.976`, `23.976→25`, `24→23.976`), Pitch-Toggle.
  4. **2-Punkt-Kalibrierung** (Anfangspunkt + Endpunkt abgleichen → automatische Berechnung von Offset & Stretch).
  5. Export-Panel mit Audio-Reencode-Einstellungen (für gestretchte Spuren), Zielpfad, Fortschrittsbalken und FFmpeg-Log-Ansicht.
  6. Projekt speichern/laden (`.autodubber.json`).
- **Akzeptanzkriterien**:
  - Kompletter End-to-End-Workflow (Drag & Drop → Sync anpassen → Live prüfen → MKV exportieren) ohne Kommandozeile nutzbar.

---

## M5 — Erweiterte Sync-Hilfen (A/B Stereo-Compare & Wellenform) (`planned`)
- **Ziel**: Präzises Feintuning auf wenige Millisekunden für schwierige Releases.
- **Aufgaben**:
  1. **A/B Stereo-Compare-Modus** (nur für Vorschau): Temporärer Mix (Linker Kanal = Haupt-Audio, Rechter Kanal = ausgewählte Zusatzspur) zur sofortigen akustischen Sync-Kontrolle.
  2. **Wellenform-Vergleich**: Schnelle FFmpeg-Peak-Extraktion rund um den Playhead zur visuellen Überlagerung von Haupt- und Zusatzspur.
- **Akzeptanzkriterien**:
  - Compare-Modus beeinflusst niemals den finalen MKV-Export.
  - Versatz lässt sich optisch und akustisch schnell auf < 20 ms genau einstellen.

---

## M6 — Batch-Workflow, Feinschliff & Cross-Platform-Packaging (`planned`)
- **Ziel**: Komfort für ganze Serien-Ordner und saubere Auslieferung auf Windows, Linux und macOS.
- **Aufgaben**:
  1. Serien-/Ordner-Assistent bzw. Export-Queue (z. B. Übernahme von Spur-Regeln und FPS-Presets auf mehrere Episoden eines Ordners).
  2. Umfangreiche Fehlerbehandlung (fehlende Binaries, defekte Streams, abgebrochene Exporte).
  3. Cross-Platform-Validierung und Packaging-Anleitung / Build-Skripte für Win/Linux/macOS.
- **Akzeptanzkriterien**:
  - Serien-Episoden lassen sich zügig nacheinander oder über Queue abarbeiten.
  - Builds für Windows, Linux und macOS dokumentiert und verifiziert.
