# Meilensteine — AutoDubber

Letzte Aktualisierung: **2026-11-27**

| Meilenstein | Titel | Status |
| :--- | :--- | :--- |
| **M0** | Konzept & Dokumentations-Basis | `done` |
| **M1** | Solution-Setup, Domain-Modell & FFprobe-Inspektion | `done` |
| **M2** | Single-Pipeline-Compiler & MKV-Export | `done` |
| **M3** | Live-Vorschau über dieselbe Pipeline (`libmpv` + Pipe) | `done` |
| **M4** | Avalonia Desktop-UI, Drag & Drop & Sync-Werkzeuge | `done` |
| **M5** | Erweiterte Sync-Hilfen (A/B Stereo-Compare & Wellenform) | `done` |
| **M6** | Feinschliff, Playback-UX, Mehrpunkt-FFT-Auto-Sync & Packaging | `done` |
| **M7** | Batch-Workflow & Export-Queue | `done` |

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

## M2 — Single-Pipeline-Compiler & MKV-Export (`done`)
- **Ziel**: Zentraler `MediaPipelineCompiler`, der aus `DubProject` einen deterministischen FFmpeg-Bauplan erzeugt und damit eine valide `.mkv`-Datei exportiert.
- **Umgesetzt**:
  1. `MediaPipelineCompiler` und `PipelineSpec` entwickelt (`PipelineInput`, `OutputStreamPlan`, `SubtitlePreparationTask`, `AudioExportOptions`, `PipelineCompileOptions`).
  2. Video-Stream-Copy (`-c:v copy`), verlustfreien Audio-Copy bei positivem Offset (`-itsoffset`) bzw. negativem Offset (`-ss` Pre-Input-Seek) sowie explizite `-disposition`-Zurücksetzung implementiert.
  3. Audio-Stretch/Compress-Filtergraph implementiert:
     - Modus *Speed + Pitch* (`asetrate` + `aresample`)
     - Modus *Tempo ohne Pitch* (`rubberband` mit verkettetem `atempo`-Fallback)
     - Kombination aus Stretch + Offset (`adelay=delays=...:all=1`), plus `-itsscale`-Unterstützung für gestretchte Bitmap-Untertitel.
  4. `SubtitleTimeTransformer` für `SRT` und `ASS/SSA` (Timecode-Transformation, Clamping/Dropping negativer Cues) implementiert.
  5. `MkvExporter` mit Container-Untertitel-Extraktion, Fortschritts-Streaming (`-progress pipe:1`), atomarem Temp-to-Target-Move und `CancellationToken`-Unterstützung gebaut.
  6. Unit- & Integrationstests (`SubtitleTimeTransformerTests`, `MediaPipelineCompilerTests`, `MkvExporterIntegrationTests`) erstellt.
- **Verifiziert**:
  - `dotnet build` mit `0` Warnungen und `0` Fehlern.
  - `dotnet test` mit `20/20` bestandenen Tests inkl. echtem synthetischen End-to-End-MKV-Export und Preview-Seek-Validierung.

---

## M3 — Live-Vorschau über dieselbe Pipeline (`libmpv` + Pipe) (`done`)
- **Ziel**: Eingebettete Live-Vorschau in Avalonia, die **dieselbe `PipelineSpec`** wie der Export verwendet.
- **Umgesetzt**:
  1. Cross-Platform `LibMpvLibrary` + `LibMpvPlayer` (`NativeLibrary` P/Invoke) und `MpvVideoView` (`NativeControlHost` mit `--wid`) implementiert; Windows erhält `libmpv-2.dll` automatisch über `Endpne.LibMPV.Windows` (`0.41.0`), Linux/macOS laden System-`libmpv`.
  2. `SubtitlePreparationService` extrahiert (geteilt zwischen `MkvExporter` und `PreviewStreamSession`).
  3. `PreviewStreamSession` implementiert: Kompiliert über `MediaPipelineCompiler` mit Input-Seek $t_{\text{src}} = (T - \Delta t)/s$ pro Quelle und streamt `-f matroska pipe:1` über eine lokale Loopback-HTTP-Pipe (`Accept-Ranges: none`) direkt in `libmpv`.
  4. `PreviewCoordinator` mit serialisiertem Teardown und Debounced-Reload (250 ms) bei Parameteränderungen implementiert.
  5. Interaktive M3-Vorschau-Oberfläche in `MainWindow` verdrahtet (Haupt-/Zusatzdatei laden, Timeline-Seek, Play/Pause, Frame-Step `±1`, Audio-/Untertitel-Spurwahl nur aus Output-Spuren, Offset/Stretch/PAL-Preset).
  6. Integrationstests (`PreviewStreamSessionTests`) erstellt.
- **Verifiziert**:
  - `dotnet build` mit `0` Warnungen und `0` Fehlern.
  - `dotnet test` mit `22/22` bestandenen Tests (inkl. HTTP-Matroska-Stream-Validierung mit EBML-Header & Stream-Inspektion und `PreviewCoordinator`-Debounce-Test).
  - `libmpv-2.dll` nativer Ladetest erfolgreich (`LoadLibrary` Handle gültig).

---

## M4 — Avalonia Desktop-UI, Drag & Drop & Sync-Werkzeuge (`done`)
- **Ziel**: Vollständig bedienbare Cross-Platform-Oberfläche für den kompletten Arbeitsablauf.
- **Umgesetzt**:
  1. MVVM-Architektur mit `MainWindowViewModel`, `AdditionalSourceViewModel` und `OutputTrackViewModel` (`CommunityToolkit.Mvvm`).
  2. Drag-&-Drop-Zonen (`DataTransfer` / `DataFormat.File`) + Datei-Picker für Hauptdatei und beliebig viele Zusatzdateien inkl. Entfernen einzelner Zusatzdateien.
  3. Spurenauswahl-Tabelle: Checkboxen (`IsEnabled`), Reihenfolge (`↑`/`↓`), editierbare Metadaten (`OutputLanguage`, `OutputTitle`, `IsDefault`, `IsForced`) — direkt gekoppelt an Vorschau & MKV-Export.
  4. Sync-Steuerung pro Zusatzdatei: Offset-Schritte (`±10ms`, `±100ms`, `±1s`, Direkteingabe), Stretch-Faktor, FPS-Presets (`25→23,976`, `23,976→25`, `24→23,976`), Pitch-Toggle (*Tonhöhe erhalten*) und **2-Punkt-Kalibrierung** (inkl. Übernahme der aktuellen Vorschau-Position).
  5. Export-Panel: Ziel-MKV-Auswahl, Stretch-Audio-Codec/Bitrate, Kapitel-Toggle, Fortschrittsbalken, `Abbrechen`-Button und aufklappbare FFmpeg-Log-Ansicht.
  6. `ProjectSerializer` für `.autodubber.json` (Speichern/Laden) + Unit-Tests (`ProjectSerializerTests`).
- **Verifiziert**:
  - `dotnet build` (inkl. Avalonia Compiled Bindings) mit `0` Warnungen und `0` Fehlern.
  - `dotnet test` mit `24/24` bestandenen Tests.

---

## M5 — Erweiterte Sync-Hilfen (A/B Stereo-Compare & Wellenform) (`done`)
- **Ziel**: Präzises Feintuning auf wenige Millisekunden für schwierige Releases.
- **Umgesetzt**:
  1. **A/B Stereo-Compare-Modus** (strict preview-only via `PreviewCompareOptions` + Export-Guard): `MediaPipelineCompiler` erzeugt eine zusätzliche Stereo-Diagnose-Spur (`join=inputs=2:channel_layout=stereo`, Links = Haupt-Audio, Rechts = synchronisierte Zusatzspur) und wählt sie in der Vorschau automatisch an, ohne den MKV-Export jemals zu verändern.
  2. **Wellenform-Vergleich**: `AudioWaveformExtractor` extrahiert schnelle 4-kHz-Mono-Fenster (`±5 s` um die aktuelle Position), mappt Samples inklusive Offset & Stretch auf die Master-Timeline und `WaveformCompareView` zeichnet beide Hüllkurven gespiegelt um den roten Playhead (Oben = Haupt-Audio, Unten = Zusatz-Audio).
  3. Unit- & Integrationstests (`AudioWaveformExtractorTests`, Compare-Tests in `MediaPipelineCompilerTests`) erstellt.
- **Verifiziert**:
  - `dotnet build` mit `0` Warnungen und `0` Fehlern.
  - `dotnet test` mit `27/27` bestandenen Tests.

---

## M6 — Feinschliff, Playback-UX, Mehrpunkt-FFT-Auto-Sync & Packaging (`done`)
- **Ziel**: Präzisere Vorschau-Steuerung ohne unerwartetes Autoplay, mitlaufende Wellenform und automatische Mehrpunkt-Erkennung von Offset & FPS-Drift.
- **Umgesetzt**:
  1. **Playback-Feinschliff**:
     - Erhalt des Play/Pause-Zustands (`IsPlaying` / `LoadUrl(..., startPaused: !IsPlaying)`): Beim Spulen (`-1s`, `+1s`, `±1 Fr`, Timeline) sowie beim Ändern von Delay/Stretch/Spuren läuft die Wiedergabe nicht mehr ungewollt los, wenn der Player pausiert ist.
     - Direkte `-1s`- und `+1s`-Buttons in der Transportleiste ergänzt.
  2. **Flüssig mitlaufende Live-Wellenform & Zoom**: `WaveformSourceCache` (100 Hz) + 30-Hz-UI-Scroll-Timer mit Hintergrund-Prefetching und wählbarer Fenstergröße (`10 s`, `30 s`, `1 min`, `2 min`); Offset-/Stretch-/Zoom-Änderungen werden direkt aus dem Cache verzögerungsfrei dargestellt.
  3. **2-stufige Mehrpunkt-FFT-Kreuzkorrelation (`AutoSyncAnalyzer` + `FastFft`) & Multi-Segment-Schnitte (`SyncCutPoint`)**:
     - Modus **Standard** (5 Anker) und **Extrem genau (500 Hz)** (`AutoSyncPrecision.Ultra`: paralleles Auslesen beider Spuren, 16-Anker-Tempo-Bestimmung + **dichtes 6-Sekunden-Raster** über die gesamte Episode im `±45 s`-Korridor, Bestätigung stabiler Versatz-Sprünge mit automatischer Lokalisierung in die ruhigste 200-ms-Pause und **segmentweise 500-Hz-Parabel-Sub-Sample-Verfeinerung** `< 2 ms`).
     - Verifiziert an realer Serien-Episode (`S01E01`): erkennt automatisch `1.042708 (PAL 25 → 23,976 fps)`, **2 Segmente** (`Start: +8353,7 ms` und Schnitt bei `12:58` → `+9019,9 ms`, `Δ +666,2 ms`) in ~14 s und übernimmt die `CutPoints` direkt in Projekt, Pipeline & UI.
     - **Schnitt-Segment-Editor & Single-Pipeline-Concat**: `MainWindow` gliedert das Sync-Panel in drei Boxen (`DELAYS AUTOMATISCH ERZEUGEN`, `DELAYS`, `STRETCH`), bietet beim FFT die Zusatz-Option **„Ohne Stimmen“** (`pan=mono|c0=c0-c1` / Sprachband-Notch für M&E/SFX-Abgleich), zeigt alle Abschnitte mit vertikal ausgerichteten Delay-Boxen + `ms` (`1. Ab 00:00:00 – 00:12:58`, …), speichert alle `CutPoints` zuverlässig in `.autodubber.json` und rendert alles einheitlich als `asplit`/`atrim`/`adelay`/`concat`-Filtergraph (inkl. Schnittmarkern in `WaveformCompareView`).
     - UI-Button `Auto-Sync (FFT)` + Toggles `Extrem genau (500 Hz)` & `Ohne Stimmen` sowie **`Projekt speichern (Strg+S)`** und **`Projekt speichern unter…`** in der Toolbar.
     - **3-stufiges KI-/FFT-Sync-System in reinem C# (ohne Python, Single-EXE-fähig)**:
       - **Stufe 1 (Whisper — Dropdown `Small` / `Base` / `Aus`, Standard `Small`)**: `WhisperJumpAnalyzer` (`Whisper.net` Vulkan/CPU) mit `.WithLanguage(trackTag | "auto")` + `.WithTranslate()` erkennt auch große Szenen-Sprünge (`> 45 s`) über beliebige Sprachen (EN/DE/ES/JA/RU/…) und schlägt bei fehlendem/`und` Sprach-Tag eine Übernahme per Bestätigungsdialog (`LanguageCodeMapper`, ISO 639-1 → 639-2) vor.
       - **Stufe 2 (Stimmenfilter — Standard `KI: MDX-Net Inst_HQ_5`)**: Dropdown zwischen `KI: MDX-Net Inst_HQ_5` (`MdxVocalSeparator` in reinem C# via DirectML/CPU Bluestein `5120`-STFT/ISTFT), `Non-AI: FFmpeg (L-R / Sprachband)` und `Aus (Original-Audio)`, plus Checkbox **`Ganze Spur`** (Anker-Fenster vs. gesamte Spur).
       - **Stufe 3 (FFT — Standard `500 Hz · 6s-Raster`)**: Dropdown zwischen `500 Hz · 6s-Raster (empfohlen)`, `500 Hz · 3s-Raster · ±120s (Tiefenscan)` (`AutoSyncPrecision.Deep`) und `200 Hz · 5 Anker (Schnell)`.
       - `AiModelManager` lädt Modelle on-demand mit Fortschrittsanzeige nach `%LOCALAPPDATA%\AutoDubber\models`.
     - **Original-Audio-Fallback bei fehlendem Ton (`FillGapsWithPrimaryAudio`)**: Fehlen bei einer Zusatzspur Bereiche (Vorlauf vor `OffsetMs > 0`, Lücken bei Schnitt-Sprüngen oder ein früher endender Ton vor dem Videoende), fügt die Single-Pipeline in Vorschau & Export an diesen Stellen automatisch exakt synchron das Original-Audio der Hauptdatei statt Stille ein (abschaltbar per Checkbox in der Box `DELAYS`).
     - **Embedded `libmpv` Windows-Stabilisierung**: Explizite D3D11-VO-Optionen (`vo=gpu`, `gpu-context=d3d11`, `force-window=no`, `keepaspect-window=no`) und Entfernung von `ClipToBounds`/`CornerRadius` am `NativeControlHost`-Container verhindern ein abgedocktes 2. Video-Fenster beim ersten Start.
  4. **Cross-Platform- & Single-EXE-Packaging-Doku**: Publish-Anleitung inkl. `PublishSingleFile=true` + `IncludeNativeLibrariesForSelfExtract=true` in [`README.md`](../README.md) ergänzt.
  5. **Tests**: `AutoSyncAnalyzerTests`, `AudioWaveformExtractorTests`, `MediaPipelineCompilerTests`, `ProjectSerializerTests` & `MkvExporterIntegrationTests` (inkl. `FillGapsWithPrimaryAudio`-Filtergraph + echtem Prefix-Gap-MKV-Export, `SegmentDenseMatches`, `LanguageCodeMapper`, STFT/ISTFT `5120`, Whisper-Korridore & `UVR-MDX-NET-Inst_HQ_5.onnx` DirectML-Lauf).
- **Verifiziert**:
  - `dotnet build` mit `0` Warnungen und `0` Fehlern.
  - `dotnet test` mit `43/43` bestandenen Tests.

---

## M7 — Batch-Workflow & Export-Queue (`done`)
- **Ziel**: Komfort für ganze Serien-Ordner (mehrteilige Episoden-Unterordner oder getrennte Haupt-/Zusatzordner) nach Abschluss des Einzel-Workflows.
- **Umgesetzt**:
  1. **Episode-Matching & Vorlagen-Transfer (`EpisodeMatcher`, `BatchModels`)**:
     - `ScanSeasonDirectoryAsync` erkennt sowohl Episoden-Unterordner (z. B. `s08e01/..`, `s01e01/..`, inkl. bestehender `*.autodubber.json`) als auch flache Serien-Ordner nach `SxxExx`, `SxEE` und führender Episodennummer, wählt über Auflösung/Format-Heuristik automatisch die beste Video-Hauptdatei und ordnet alle weiteren Dateien als Zusatzquellen zu.
     - `PairTwoDirectoriesAsync` paart zwei getrennte Ordner (Haupt- vs. Zusatzdateien) per normalisiertem Episoden-Schlüssel.
     - `ExtractTrackRules` / `ApplyTrackRules` übernehmen Spur-Auswahl, Reihenfolge, Zielsprache, Titel, `Default`/`Forced`-Flags sowie Standard-Sync-Werte (`StretchFactor`, `PreservePitch`, `FillGapsWithPrimaryAudio`) vom aktuellen Projekt im Einzel-Editor auf jede Batch-Episode.
  2. **Sequentielle Queue-Engine (`BatchQueueRunner`)**:
     - Arbeitet ausgewählte Episoden nacheinander ab, wendet optional `.autodubber.json` oder `ApplyTrackRules` an, startet das konfigurierte 3-stufige Auto-Sync (`Stage 1–3` inkl. `FillGapsWithPrimaryAudio`) und speichert das vorbereitete `DubProject` samt Sync-Zusammenfassung direkt am Queue-Eintrag (inkl. reinem *Nur Auto-Sync (Vorbereiten)*-Modus ohne MKV-Export zur schnellen Prüfung vorab).
     - Führt bei aktiviertem Export den `MkvExporter` mit den gemeinsamen Codec-/Bitrate-Einstellungen aus, schreibt `.autodubber.json` auf Wunsch mit und sammelt pro Episode Status, Fortschritt (`0–100 %`) sowie Einzel- & Gesamt-Log mit sauberem `CancellationToken`-Abbruch.
  3. **Desktop-UI (`MainWindow`, `BatchQueueViewModel`, `MainWindowViewModel`)**:
     - Umschaltbarer Top-Tab **`Einzel-Editor`** / **`Batch & Queue`** (pausiert laufende Live-Vorschau beim Tab-Wechsel), Ordner-Picker für Serien-Ordner, 2-Ordner-Paarung & Zielordner, Vorlagen-Toggle, Auto-Sync- und Export-Schalter sowie Buttons **`Nur Auto-Sync`**, **`Queue starten (Sync + Export)`**, **`+ Zur Queue`** aus dem Einzel-Editor und **`In Editor laden`** (inkl. Live-Wellenform/Vorschau für Stichproben oder Nachbearbeitung).
     - Ziehbarer, automatisch nach unten scrollender Batch-Log, `260 px` breite `Sync`-Spalte mit Umbruch, Gesamtlaufzeit pro Episode im Status (`Fertig (mm:ss)` ohne `100 %`-Race), Workflow-Sperren während laufendem Sync/Export/Batch sowie `Stufe 1 (Whisper)`-Dropdown mit **`Aus`**-Option.
  4. **Szene-Release-Benennung, Datei-Prüfung & v1.0.0 Windows-Packaging**:
     - [`SceneReleaseNamer`](../src/AutoDubber.Core/Batch/SceneReleaseNamer.cs) generiert konsistente Ziel-MKV-Namen (z. B. `Series.Name.S01E01.GERMAN.DL.2160p.WEB-DL.x265-AutoDubber.mkv`) in Einzel-Editor & Batch; `MediaPipelineCompiler` ergänzt `-fflags +genpts` für Legacy-`.avi`-Dateien sowie `-nostdin` auf allen FFmpeg-Prozessen.
     - `ProjectSerializer.FindMissingMediaFiles` / `RemoveMissingAdditionalSources` prüft beim Laden von `.autodubber.json`-Projekten in Editor & Batch auf fehlende Mediendateien.
     - `ToolLocator` sucht neben `AutoDubber.exe`, in `%LOCALAPPDATA%\AutoDubber\tools` und im `PATH`; `FfmpegDownloadManager` bietet unter Windows bei fehlendem FFmpeg einen automatischen Download an.
     - Release-Pipeline für **`v1.0.0`**: `AutoDubber.exe` inkl. Icon (`Assets/AutoDubber.ico` / `.png`), `.autodubber.json`-Kontextmenü/CLI-Startargument, [`create_installer.bat`](../create_installer.bat), [`installer/AutoDubber.iss`](../installer/AutoDubber.iss) (Inno Setup 6/7 mit automatischer Versionsübernahme aus `AutoDubber.exe`) und [`.github/workflows/release.yml`](../.github/workflows/release.yml) (Setup-`.exe`, Portable-`.zip` & `SHA256SUMS.txt` bei jedem `v*`-Tag).
  5. **Tests & Praxistest**:
     - `BatchWorkflowTests`, `ProjectSerializerTests` & `FFprobeInspectorTests` erweitert (`SceneReleaseNamer`, `FindMissingMediaFiles`, `ToolLocator`);
     - Real-Scan-Prüfung mit `EpisodeMatcher.ScanSeasonDirectoryAsync` gegen lokale mehrteilige Teststaffeln (`39`-teilige SD/Multi-Season-Staffel inkl. `.autodubber.json` sowie `8`-teilige `2160p HEVC` + `1080p GERMAN`-Staffel).
- **Verifiziert**:
  - `dotnet build AutoDubber.slnx` mit `0` Warnungen und `0` Fehlern.
  - `dotnet test AutoDubber.slnx` mit `51/51` bestandenen Tests.

---

## v1.1.0 — Auto-Sync Drift-Hardening & UI-Versionierung (`done`)
- **Umgesetzt**:
  1. **Video-FPS-Priorisierung in Pass 1** (`AutoSyncAnalyzer.GetVideoFpsStretchHint`): Unterscheiden sich die Videospuren von Haupt- und Zusatzquelle in ihrer FPS, wird der physikalische FPS-Faktor priorisiert (`1.0` oder Alternativen überschreiben ihn nur bei `> +17,6 %` höherem Konsens-Score).
  2. **RANSAC-Drift-Erkennung & Re-Scan (`TryEstimateLinearDriftFromDenseMatches`)**: Erkennt nach `ScanDenseGrid` kontinuierliche lineare Tempo-Drifts (inkl. gleichzeitiger großer Mittelschnitte) per 2-Punkt-RANSAC + OLS-Verfeinerung, korrigiert `StretchFactor` + Start-Offset und wiederholt das dichte Raster einmalig statt 20+ kleine Delay-Sprünge zu erzeugen.
  3. **Treppenstufen- & Mikro-Segment-Schutz (`SegmentDenseMatches`, `HasMonotonicDriftStaircase`, `MergeIndistinctRefinedSegments`)**: Schnitte verlangen mindestens `3` bestätigte Anker; monotone Treppenstufen triggern den Drift-Re-Scan bzw. erhöhen bei unregelmäßigem Jitter die Schnitt-Schwelle auf `450 ms` (mit Warnhinweis); nach der 500-Hz-Verfeinerung werden Übergänge `< 160 ms` zusammengeführt.
  4. **Versionierung & Fenstertitel**: App-Version auf **`1.1.0`** erhöht (`AutoDubber.Desktop.csproj`), dynamischer Fenstertitel **`AutoDubber - v<Version>`** (`MainWindowViewModel`), `README.md` & `docs/` aktualisiert.
- **Verifiziert**:
  - `dotnet build AutoDubber.slnx -c Release` mit `0` Warnungen und `0` Fehlern.
  - `dotnet test AutoDubber.slnx` mit `56/56` bestandenen Tests.

---

## v1.2.0 — Multi-Korridor-Whisper, Spike-Bereinigung & 5s-Schnittpräzisierung (`done`)
- **Umgesetzt**:
  1. **Alle eindeutigen Whisper-Korridore prüfen (`ScanDenseGrid`)**: Überlappen mehrere Whisper-Korridore an einer Zeitposition (`±15 s`), testet `ScanDenseGrid` jeden deutlich unterschiedlichen Offset (`> 15 s` Abstand) statt per `FirstOrDefault` am ersten (ggf. fehlerhaften) Treffer hängenzubleiben.
  2. **Ausreißer-Spike-Bereinigung (`SegmentDenseMatches`)**: Kurze Fehl-Korridor-Spikes (`< 6` Anker, Ausschlag `> 15 s` bzw. `> 3×` Nachbarabstand in derselben Richtung mit sofortigem Rücksprung) werden auch dann sauber entfernt, wenn die Nachbarsegmente durch einen echten Schnitt unterschiedliche Offsets haben.
  3. **Feine Schnittgrenzen-Eingrenzung (`RefineCutBoundaryAndSilence`)**: Statt über ein breites 20–30-s-Loch blind die leiseste Stelle zu suchen, grenzt ein **5-s-Gleitfenster in 1-s-Schritten** (`ComputeBestLocalNcc` gegen alten/neuen Offset) den exakten Umschaltpunkt auf **`±2,5 s`** ein, bevor das 200-ms-Stille-Snapping greift.
  4. **Farbige Delay-Leiste & UI**: Farbige Segment-Felder direkt unter der Wiedergabe-Trackbar (`DelaySegmentsTrackBarView` inkl. Hover-Tooltip & Auswahl-Highlight) sowie passende Farbboxen je Delay-Eintrag (`SegmentColorPalette`, 8-fach rotierend) implementiert; Version auf **`1.2.0`** angehoben (`AutoDubber.Desktop.csproj`, `README.md`, `docs/`).
- **Verifiziert**:
  - `dotnet build AutoDubber.slnx -c Release` mit `0` Warnungen und `0` Fehlern.
  - `dotnet test AutoDubber.slnx` mit `59/59` bestandenen Tests.

---

## v1.3.0 — Schnittfassungen / Extended-Cut Global-Pfad & Video-Snapping (`done`)
- **Umgesetzt**:
  1. **`PreparedSearchEnvelope.FindTopMatches` (`FastFft`)**: Vorab berechnete Vollspur-FFT + thread-sichere Multi-Peak-Korrelation (Top-K Maxima über den gesamten Film parallel auf allen CPU-Kernen).
  2. **Global-Pfad-Modus `AutoSyncPrecision.ExtendedCut` (`AutoSyncAnalyzer.ScanGlobalMonotonicPath` & `SolveGlobalMonotonicPath`)**:
     - Neuer 4. Eintrag **`500 Hz · Schnittfassungen / Extended Cut (Global-Pfad)`** im Dropdown von Stufe 3 (`AvailableFftModes`) inkl. Erweiterung der Vollspur-Laufzeitgrenze auf **4 Stunden (`14.400 s`)**.
     - Kombiniert 12,5-Hz-Top-5-Peaks mit monotoner Dynamic-Programming-Pfadsuche (inkl. Carry durch eingefügte/gelöschte Szenen und Unterdrückung wiederkehrender Musik-Ausreißer) sowie 25-Hz-Feinpfad (`3 s`-Schritt, `16 s`-Fenster) und 500-Hz-Segmentverfeinerung.
  3. **Video-Schnitt-Snapping (`VideoCutSnapper`)**: Prüft erkannte Schnittgrenzen im ±5,5-s-Fenster auf Schwarzblenden (`blackdetect`) und Szenenwechsel beider Videospuren und rastet CutPoints framegenau ein.
  4. **Version & Doku**: Auf **`1.3.0`** angehoben (`AutoDubber.Desktop.csproj`, `README.md`, `docs/`).
- **Verifiziert**:
  - `dotnet build AutoDubber.slnx -c Release` mit `0` Warnungen und `0` Fehlern.
  - `dotnet test AutoDubber.slnx` mit `62/62` bestandenen Tests.

---

## v1.4.0 — Dual-Video-Vergleich & Vorschau-UX (`done`)
- **Umgesetzt**:
  1. **Dual-Video-Vergleich in der Live-Vorschau (`PreviewVideoCompareMode`)**:
     - Volles Dropdown **Video-Vergleich** in der Transportleiste (*Aus*, *Nebeneinander (Links / Rechts)*, *Übereinander (Oben / Unten)*, *Aufeinander (Maus-Linie)*).
     - `MediaPipelineCompiler` synchronisiert die Videospur der gewählten Zusatzdatei 1:1 identisch zum Audio (`OffsetMs`, `StretchFactor`, `CutPoints`, dunkle `#12141A`-Frames in Vorlauf-/Schnitt-/Endlücken) über `hstack`/`vstack` (preview-only mit Export-Guard).
     - Im Modus *Aufeinander (Maus-Linie)* blendet ein `libmpv` `//!HOOK MAIN` GLSL-Shader (`vertical_wipe_v2.glsl` über `vo=gpu-next`) mit `video-aspect-override` und 30-Hz-Maus-Hover-Tracking (`MpvVideoView` + `LibMpvPlayer`) beide Videos direkt per vertikaler Trennlinie übereinander.
  2. **Vorschau- & Transport-Feinschliff**:
     - **`-10s`** und **`+10s`** Seek-Buttons ergänzt; **Wellenform**-Toggle links neben die Lautstärke verschoben; **Vorschau-Audio**, **Untertitel** und **Video-Vergleich** jeweils sauber einzeilig über die volle Breite platziert.
     - **A/B Compare (L=Haupt / R=Zusatz)** direkt als Auswahl-Eintrag in der Audio-ComboBox integriert (`PreviewTrackOption.IsAbCompareOption`).
     - **`DelaySegmentsTrackBarView`** hebt das an der aktuellen Wiedergabeposition (`CurrentSeconds`) aktive Delay-Segment live mit einem weißen Rahmen hervor.
  3. **Version & Doku**: Auf **`1.4.0`** angehoben (`AutoDubber.Desktop.csproj`, `README.md`, `docs/`).
- **Verifiziert**:
  - `dotnet build AutoDubber.slnx -c Release` mit `0` Warnungen und `0` Fehlern.
  - `dotnet test AutoDubber.slnx` mit `66/66` bestandenen Tests (inkl. realem FFmpeg-Pipeline-Integrationstest für Side-by-Side & Overlay-Wipe).

---

## v1.5.0 — Lautstärkeslider pro Audiospur (`done`)
- **Umgesetzt**:
  1. **Datenmodell & ≥ 5 %-Totbereich (`OutputTrackConfig.VolumePercent` / `HasActiveVolumeAdjustment`)**: Standard ist `100 %` (= Original). Erst ab mindestens `±5 %` Abweichung (`≤ 95 %` oder `≥ 105 %`) greift die Anpassung, sodass Werte dazwischen verlustfreies `-c:a copy` bewahren.
  2. **Single-Pipeline-Integration (`MediaPipelineCompiler`)**: Wendet `volume=<faktor>` identisch in **Live-Vorschau**, **MKV-Export** sowie im **A/B Stereo-Compare** (`AppendCompareAudioStream`) an; bei *Fehlenden Ton mit Original-Audio füllen* wird der Spur-Stream sauber vor `concat` skaliert, sodass Original-Audio-Lücken unverändert bleiben.
  3. **Desktop-UI & Batch (`OutputTrackViewModel`, `MainWindow.axaml`, `BatchTrackRule`, `EpisodeMatcher`)**: Kompakte Lautstärkezeile (`0–200 %` Slider, Statusanzeige inkl. `*`-Hinweis im `< 5 %`-Bereich, `↺`-Reset) unter jeder Audiospur sowie Mitnahme in `.autodubber.json` und Batch-Vorlagen.
  4. **Version & Doku**: Auf **`1.5.0`** angehoben (`AutoDubber.Desktop.csproj`, `README.md`, `docs/`).
- **Verifiziert**:
  - `dotnet build AutoDubber.slnx -c Release` mit `0` Warnungen und `0` Fehlern.
  - `dotnet test AutoDubber.slnx` mit `68/68` bestandenen Tests (inkl. `< 5 %`-Copy-Test, `volume`-Filter- & A/B-Compare-Test sowie `.autodubber.json`-Round-Trip).

---

## v1.6.0 — Schnitt-Zeitpunkte auf Zeitleiste verschiebbar (`done`)
- **Umgesetzt**:
  1. **Verschiebbare Schnitt-Position inkl. Millisekunden (`AdditionalSourceViewModel`, `SyncSegmentItemViewModel`)**: `MasterStartMs` eines ausgewählten Schnitt-Segments lässt sich über `MoveCutPoint` / `NudgeSelectedCutStart` auf der Zeitleiste vor- und zurückschieben (`50 ms` Mindestabstand zu Nachbarsegmenten/Ende); `RangeText` & `HeaderLabel` zeigen `hh:mm:ss.fff` an.
  2. **UI-Steuerung (`MainWindow.axaml`, `MainWindowViewModel`)**: Unter *DELAYS (Segmente)* getrennte Zeilen für **Delay (ms)** (`-1s…+1s`) und **Schnitt-Zeit** (`-10s`, `-1s`, `-100ms`, `-10ms`, `+10ms`, `+100ms`, `+1s`, `+10s`) plus **Schnitt an Playhead setzen** — inkl. Live-Aktualisierung von Trackbar-Balken, Wellenform-Schnittmarkern und Vorschau.
  3. **Version & Doku**: Auf **`1.6.0`** angehoben (`AutoDubber.Desktop.csproj`, `README.md`, `docs/`).
- **Verifiziert**:
  - `dotnet build AutoDubber.slnx -c Release` mit `0` Warnungen und `0` Fehlern.
  - `dotnet test AutoDubber.slnx` mit `68/68` bestandenen Tests.

---

## v1.6.1 — Relative Projektpfade & Save-Dialog-Startordner (Fix) (`done`)
- **Umgesetzt**:
  1. **Relative/Absolute Pfade in `.autodubber.json` (`ProjectSerializer`)**: Liegt die Projektdatei im selben Ordner wie die Hauptdatei, werden `PrimarySource`, `AdditionalSources` und `LastOutputPath` automatisch relativ zur Projektdatei gespeichert und beim Laden aufgelöst (Ordner bleiben portabel); liegt die Projektdatei in einem anderen Ordner, werden weiterhin absolute Pfade gespeichert.
  2. **Save-Dialog startet im Ordner der Hauptdatei (`MainWindow.axaml.cs`, `MainWindowViewModel.cs`)**: `Projekt speichern unter…` und das erstmalige Speichern starten stets direkt im Verzeichnis der Hauptdatei (mit `<Hauptdateiname>.autodubber.json` als Vorschlag) statt im zuletzt genutzten Explorer-Ordner; Laden einer neuen Hauptdatei setzt `CurrentProjectPath` sauber zurück.
  3. **Version & Doku**: Auf **`1.6.1`** angehoben (`AutoDubber.Desktop.csproj`, `README.md`, `docs/`).
- **Verifiziert**:
  - `dotnet build AutoDubber.slnx -c Release` mit `0` Warnungen und `0` Fehlern.
  - `dotnet test AutoDubber.slnx` mit `70/70` bestandenen Tests (inkl. Relativ-Pfad-Ordnerverschiebungstest & Absolut-Pfad-Test).
