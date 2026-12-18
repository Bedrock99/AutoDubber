# Architektur — AutoDubber

## 1. Technologie-Stack

| Schicht | Auswahl | Begründung / Details |
| :--- | :--- | :--- |
| **Plattform** | **.NET 10** (`net10.0`) | Cross-Platform-Runtime für Windows, Linux und macOS. |
| **Desktop-UI** | **Avalonia UI** (MVVM mit `CommunityToolkit.Mvvm`) | Echtes Cross-Platform-UI (inkl. Linux), natives Drag & Drop, Einbettung nativer Player-Oberflächen. |
| **Analyse & Muxing** | **`ffprobe` & `ffmpeg`** (App-Ordner / `%LOCALAPPDATA%\AutoDubber\tools` / `PATH`) | Stream-Analyse als JSON, Audio-Filtergraph, Stream-Copy für Video, MKV-Muxing (inkl. optionalem In-App-Download unter Windows). |
| **Live-Vorschau** | **`libmpv`** | FFmpeg-basierter Player; liest Matroska-Streams direkt aus einer Pipe (`stdout`), unterstützt Multi-Audio-Wechsel sowie SRT/ASS/PGS/VobSub-Untertitel. |
| **Zielcontainer** | **MKV (Matroska)** | Unterstützt praktisch alle Video-, Audio- (AAC, AC3, E-AC3, DTS, TrueHD, FLAC) und Untertitelformate (SRT, ASS, PGS, VobSub) ohne Container-Einschränkungen. |

---

## 2. Leitprinzip: „Single Pipeline“ für Vorschau & Endvideo

Um Abweichungen zwischen Live-Vorschau und fertigem Endvideo auszuschließen, existiert **ein einziger Compiler (`MediaPipelineCompiler`)**:

```text
  DubProject (Hauptdatei, Zusatzdateien, ausgewählte Spuren, Offset & Stretch)
                                   │
                                   ▼
                     MediaPipelineCompiler.Compile()
                                   │
                                   ▼
                         PipelineSpec (Bauplan)
                    ┌──────────────┴──────────────┐
                    │                             │
                    ▼                             ▼
           PreviewRunner                    MkvExportRunner
   • Input-Seek (-ss pro Quelle)          • Vollständige Laufzeit
   • Output: -f matroska pipe:1           • Output: <ziel>.mkv
   • Einspeisung direkt in libmpv         • Fortschritt via -progress
```

### Garantierte Parität zwischen Preview und Export
1. **Identische Spurauswahl**: Nur Spuren, die im `DubProject` als *aktiv für das Endvideo* markiert sind, werden in die `PipelineSpec` aufgenommen. Dadurch sieht und hört man in `libmpv` exakt dieselben Spuren in derselben Reihenfolge.
2. **Identischer Filtergraph**: Audio-Transformationen (Offset, Strecken/Stauchen) und Untertitel-Transformationen werden in derselben `PipelineSpec` erzeugt.
3. **Verlustfreies Video**: Das Master-Video der Hauptdatei wird sowohl in der Vorschau als auch beim Export per `-c:v copy` (Stream-Copy) ohne Qualitätsverlust und mit minimaler CPU-Last durchgereicht.
4. **Ausnahme (explizit markierte Preview-Helfer)**: Optionale reine Analyse-Modi wie der *A/B Stereo-Compare* (M5: Links = Haupt-Audio, Rechts = Zusatz-Audio) sowie der **Dual-Video-Vergleich** (`PreviewVideoCompareMode`: `SideBySide` via `hstack`, `TopBottom` & `OverlayWipe` via `vstack` + `libmpv`-GLSL-Hook-Shader mit Maus-/Slider-Trennlinie; Zusatzvideo 1:1 über Offset, Stretch, Schnitte und Dunkel-Frames synchronisiert) werden als explizite Preview-Diagnose-Modi markiert (`PreviewSeekTime == null` wirft `InvalidOperationException`) und niemals in den MKV-Export übernommen.

---

## 3. Sync-Mathematik (Offset, Strecken/Stauchen & Seeking)

### 3.1 Zeitabbildung auf die Master-Timeline
Für jede Zusatzdatei bzw. Spur beschreibt $(t_{\text{src}} \mapsto T)$ die Umrechnung von Quellzeit $t_{\text{src}}$ auf die Zeitachse des Hauptvideos $T$:

$$T = t_{\text{src}} \cdot s + \Delta t$$

- $\Delta t$ (`OffsetMs`): Zeitversatz in Millisekunden (`+` = Spur startet später im Hauptvideo, `-` = Spur startet früher).
- $s$ (`StretchFactor`): Zeitfaktor (`1.0` = unverändert, `> 1.0` = gedehnt/langsamer, `< 1.0` = gestaucht/schneller).
  - Beispiel PAL `25 fps` → NTSC `23,976 fps` (`24000/1001`):
    $$s = \frac{25}{24000 / 1001} \approx 1.04270833$$

### 3.2 Seeking in der Live-Vorschau
Beim Starten oder Scrubben der Vorschau an Hauptvideo-Position $T$ darf FFmpeg nicht bei $0$ anfangen zu dekodieren. Der `MediaPipelineCompiler` berechnet für jede Eingabedatei die entsprechende Quell-Startzeit:

$$t_{\text{src}} = \frac{T - \Delta t}{s}$$

- Für $t_{\text{src}} \ge 0$ wird Input-Seeking (`-ss`) auf $t_{\text{src}}$ gesetzt.
- Für $t_{\text{src}} < 0$ (Spur beginnt erst nach $T$) wird ab $0$ gelesen und die verbleibende Differenz im Audio-Filtergraph als Stille vorangestellt (`adelay`) bzw. bei Untertiteln berücksichtigt.

### 3.3 Verarbeitung je Spurtyp

| Spurtyp | Unverändert ($\Delta t = 0, s = 1$) | Nur Offset ($\Delta t \neq 0, s = 1$) | Mit Stretch ($s \neq 1$) |
| :--- | :--- | :--- | :--- |
| **Video (Hauptdatei)** | `-c:v copy` | — (Master-Referenz) | — (Master-Referenz) |
| **Audio** | `-c:a copy` | `-itsoffset` + `-c:a copy` (verlustfrei) *oder* Filtergraph | Filtergraph + Re-Encode (wählbarer Ziel-Codec, z. B. AC3/AAC/FLAC):<br>• **Mit Pitch-Shift (PAL↔NTSC)**: `asetrate` + `aresample`<br>• **Ohne Pitch-Shift**: `rubberband` / `atempo` |
| **Text-Untertitel (SRT, ASS)** | `-c:s copy` | Direkte Timecode-Transformation in C# ($T = t_{\text{src}} \cdot s + \Delta t$) | Direkte Timecode-Transformation in C# ($T = t_{\text{src}} \cdot s + \Delta t$) |
| **Bitmap-Untertitel (PGS, VobSub)** | `-c:s copy` | `-itsoffset` + `-c:s copy` | PTS-Skalierung (mit UI-Hinweis zu Grenzen bei starkem Stretch) |

### 3.4 2-Punkt-Kalibrierung
Wählt der Nutzer zwei Synchronisationspunkte:
- Zeitpunkt A am Anfang: Hauptvideo $T_1$, Zusatzspur $t_1$
- Zeitpunkt B am Ende: Hauptvideo $T_2$, Zusatzspur $t_2$

Dann berechnen sich die Parameter automatisch zu:
$$s = \frac{T_2 - T_1}{t_2 - t_1}, \qquad \Delta t = T_1 - t_1 \cdot s$$

### 3.5 Stückweise Synchronisation an Schnitten (`SyncCutPoint`) & Original-Audio-Fallback
Enthält eine Quelle Werbeblock- oder Szenen-Schnitte mit veränderlichem Versatz innerhalb einer Episode, speichert `SyncSettings.CutPoints` sortierte Umschaltpunkte `(MasterStartMs, OffsetMs)`:
- Vor dem ersten Schnitt gilt `SyncSettings.OffsetMs`; ab jedem `SyncCutPoint` greift `GetEffectiveOffsetMsAt(T)` den jeweiligen Abschnittsoffset.
- **Audio-Pipeline (`MediaPipelineCompiler`)**: Im Ein-Segment-Fall bleibt alles unverändert (inkl. verlustfreiem `-c:a copy`, solange keine Lücken vorliegen); ab 2 aktiven Segmenten bzw. aktiven Lücken teilt FFmpeg den gestretchten Audiostream per `asplit` und fügt alle Stücke nahtlos per `concat` zusammen — identisch für Live-Vorschau und MKV-Export.
- **Original-Audio-Fallback (`FillGapsWithPrimaryAudio`)**: Fehlen bei der Zusatzspur Teile (Vorlauf bei `OffsetMs > 0`, Lücken bei Aufwärtssprüngen an Schnitten oder ein früher endender Ton als die Hauptdatei), werden diese Zeitfenster statt Stille automatisch aus der Haupt-Audiospur geschnitten, per `aresample`/`aformat` angeglichen und nahtlos in die Zielspur gemischt.
- **Untertitel & Wellenform**: `SyncMath.ToMasterTime` und `AudioWaveformExtractor.SliceFromCache` berücksichtigen `CutPoints` abschnittsweise; `WaveformCompareView` zeichnet Schnittgrenzen als gestrichelte vertikale Linien ein.

---

## 4. Projektstruktur (Ist- & Zielbild)

```text
AutoDubber.slnx
├── .gitignore                        # Schließt Build-Artefakte und lokale Mediendateien (files/) aus
├── README.md                         # Einstiegspunkt & Schnellstart im Repository-Root
├── start.bat                         # Windows-Starter für AutoDubber
├── create_installer.bat              # Lokaler Single-EXE-, Portable-ZIP- & Inno-Setup-Build
├── installer/AutoDubber.iss          # Inno Setup 6/7 Skript (Version automatisch aus AutoDubber.exe)
├── .github/workflows/release.yml     # Automatischer Tag-Release-Workflow (Setup + Portable-ZIP)
├── docs/                             # Aktuelle Menschen- & KI-Dokumentation
├── src/
│   ├── AutoDubber.Core/              # Plattformunabhängige Medien- & Pipeline-Logik
│   │   ├── Models/MediaModels.cs     # DubProject, MediaSource, MediaTrack, OutputTrackConfig, SyncSettings
│   │   ├── Tools/                    # ToolLocator (App-Ordner / Managed / PATH) & FfmpegDownloadManager
│   │   ├── Sync/                      # SyncMath, FfmpegPcmReader, AudioWaveformExtractor, FastFft, AutoSyncAnalyzer, AiModelManager, LanguageCodeMapper, MdxVocalSeparator, WhisperJumpAnalyzer
│   │   ├── Inspection/FFprobeInspector.cs # Stream-, FPS-, Kapitel-, Disposition- & Tag-Analyse
│   │   ├── Serialization/ProjectSerializer.cs # Projekt-Speichern/Laden (.autodubber.json)
│   │   ├── Batch/                     # EpisodeMatcher (Serien-/Zwei-Ordner-Matching & Vorlagen-Regeln), SceneReleaseNamer (Szene-MKV-Benennung), BatchQueueRunner, BatchModels
│   │   ├── Subtitles/SubtitleTimeTransformer.cs # SRT & ASS/SSA Timecode-Transformation
│   │   ├── Pipeline/MediaPipelineCompiler.cs    # Single Source of Truth (PipelineSpec für Preview & Export + Preview-only A/B Compare & Dual-Video-Vergleich)
│   │   └── Execution/                           # MkvExporter, SubtitlePreparationService, PreviewStreamSession, PreviewCoordinator
│   └── AutoDubber.Desktop/           # Avalonia UI 11.3.23 (.NET 10, Win/macOS/Linux, Output: AutoDubber.exe)
│       ├── Assets/                   # AutoDubber.ico & AutoDubber.png
│       ├── Player/                   # LibMpvLibrary (Cross-Platform Loader), LibMpvPlayer (inkl. vo=gpu-next GLSL-Wipe-Shader & Maus-Tracking)
│       ├── ViewModels/               # MainWindowViewModel, AdditionalSourceViewModel, OutputTrackViewModel, BatchQueueViewModel
│       ├── Views/                    # MpvVideoView (NativeControlHost + Win32 Hover-Probing), WaveformCompareView, DelaySegmentsTrackBarView (farbige Delay-Leiste + Live-Rahmen)
│       └── MainWindow.axaml(.cs)     # Hauptfenster (Einzel-Editor & Batch & Queue)
└── tests/
    └── AutoDubber.Core.Tests/        # xUnit-Tests (FFprobeInspector, SyncMath, AudioWaveformExtractor, AutoSyncAnalyzer, BatchWorkflowTests, Subtitles, PipelineCompiler, MkvExporter, PreviewStreamSession, ProjectSerializer)
```
