# Technische Referenz: Sync-Mathematik, FFT & Lokale KIs

Dieses Dokument erklärt detailliert, wie **AutoDubber** Audio-Synchronisation, Schnitt-Erkennung, KI-Stimmenentfernung, Whisper-Großsprungsuche und das Lücken-Füllen mit Original-Audio intern berechnet — komplett in **C# / .NET 10** ohne Python.

---

## 1. Grundprinzip & Zeitmodell

Das **Hauptvideo (Master)** bleibt immer unangetastet (`-c:v copy`) und gibt die feste Zeitachse $T$ vor. Jede Zusatzspur (Audio oder Untertitel) wird über eine stückweise lineare Gleichung auf $T$ abgebildet:

$$T = t_{\text{src}} \cdot s + \Delta t(T)$$

- **$s$ (`StretchFactor`)**: globaler Tempo-/FPS-Faktor für die gesamte Datei.
  - Beispiel PAL (`25 fps`) → NTSC (`23,976 fps` = `24000/1001`):
    $$s = \frac{25}{24000 / 1001} \approx 1{,}04270833$$
  - Bedeutung: Jede Quellsekunde dauert auf der Master-Timeline $1{,}0427\text{ s}$.
- **$\Delta t(T)$ (`OffsetMs` je Segment)**: Versatz in Millisekunden:
  - **Positiver Offset (`+2000 ms`)**: Zusatzspur startet **2 s später** im Video → vor `00:00:02` gibt es keinen Ton der 2. Spur.
  - **Negativer Offset (`-2000 ms`)**: Zusatzspur hat **2 s Vorlauf** (z. B. Studio-Logo) → die ersten 2 s werden beim Start abgeschnitten (`-ss 2.0`).
- **Schnitt-Segmente (`SyncCutPoint`)**: Enthält eine Folge Werbe- oder Szenenschnitte, kann sich $\Delta t$ ab einem beliebigen Master-Zeitpunkt `MasterStartMs` ändern, während $s$ global bleibt.

---

## 2. Die 3-stufige Auto-Sync-Pipeline (`AutoSyncAnalyzer`)

Wenn du auf **„Auto-Sync starten“** klickst, laufen (je nach Auswahl) bis zu drei Stufen nacheinander ab:

```text
  [Haupt-Audio + Zusatz-Audio]
         │
         ▼
  Stufe 1 (Optional): WhisperJumpAnalyzer (Whisper.net · Vulkan/CPU)
   • 16 kHz Mono · beliebige Sprachen (auto + Translate -> EN)
   • Findet große Szenenschnitte / fehlende Intros (> 45 s) & Sprach-Tags
         │  (übergibt Such-Korridore)
         ▼
  Stufe 2: Stimmen-Vorfilterung
   • Aus          -> 8 kHz Original-PCM
   • FFmpeg       -> 8 kHz Stereo Center-Cancel (L - R) / Sprachband-Notch
   • KI Inst_HQ_5 -> 44,1 kHz Stereo -> ONNX DirectML/CPU -> 8 kHz M&E (Musik+SFX)
         │  (entvocte bzw. gefilterte PCM-Daten)
         ▼
  Stufe 3: FFT-Kreuzkorrelation & Schnitt-Lokalisierung (AutoSyncAnalyzer + FastFft)
   • Pass 1: Tempo/FPS-Faktor (16 bzw. 5 Anker)
   • Pass 2: Dichtes Raster (6s oder 3s) -> Schnitt-Sprünge -> Stille-Snapping (200 ms)
   • Pass 3: Parabel-Sub-Sample-FFT pro Segment (200 Hz = 5 ms / 500 Hz = 2 ms)
```

---

### Stufe 1: Groß-Sprünge & Sprachen per Whisper (`WhisperJumpAnalyzer`)

- **Bibliothek**: `Whisper.net 1.9.1` mit `Whisper.net.Runtime.Vulkan` (nutzt automatisch NVIDIA/AMD/Intel-GPUs über Vulkan; falls nicht vorhanden, Fallback auf `Cpu` / `CpuNoAvx`).
- **Modelle**: Multilinguistische **GGML**-Checkpoints von `ggerganov/whisper.cpp` (Hugging Face), beim ersten Nutzen nach `%LOCALAPPDATA%\AutoDubber\models` geladen:
  - **`ggml-small.bin` (~466 MB, Standard)**: 244 Mio. Parameter; sehr präzise bei Übersetzungen aus Russisch, Japanisch, Spanisch usw.
  - **`ggml-base.bin` (~142 MB)**: 74 Mio. Parameter; schneller (besonders ohne GPU), dafür grober bei schwierigen Sprachen.
- **Wie mehrsprachiger Abgleich (z. B. Spanisch ↔ Russisch ↔ Japanisch ↔ Deutsch) funktioniert**:
  1. FFmpeg dekodiert beide Tonspuren als **16-kHz-Mono-PCM** (nur temporär im RAM).
  2. Hat eine Spur bereits ein Sprach-Tag (`eng`, `deu`, `spa`, `jpn`, `rus` …), rechnet [`LanguageCodeMapper`](../src/AutoDubber.Core/Sync/LanguageCodeMapper.cs) es auf Whispers 2-Buchstaben-Code um (`spa` → `es`, `jpn` → `ja`, `rus` → `ru`). Bei `und`/leer nutzt Whisper `auto`. Im UI ist Stufe 1 per Dropdown auf **`Small` *(Standard)*, `Base` oder `Aus`** einstellbar.
  3. Durch **`.WithTranslate()`** gibt Whisper alle erkannten Sätze direkt mit Start-/End-Zeitstempel als englische Übersetzung aus.
  4. `MatchSegmentsAcrossTracks` bildet überlappende **2-Satz-Fenster**, berechnet Wort-Token-Ähnlichkeiten gegen **nicht überlappende** Fenster der Gegenspur (damit wiederkehrende Phrasen nicht doppelt matchen) und gruppiert Treffer in **Stückweise Such-Korridore** (`±2500 ms` Cluster).
  5. **Sprach-Tag-Rückfrage**: Erkennt Whisper über `auto` bei einer bisher mit `und` markierten Spur eine Sprache (z. B. `ru`), konvertiert `LanguageCodeMapper` sie zurück auf MKV-ISO-639-2 (`rus`) und fragt per Bestätigungsdialog, ob der Tag in die Endvideo-Spur übernommen werden soll.

---

### Stufe 2: Stimmentfernung vor dem FFT

Bei synchronisierten Fassungen weichen Sprechpausen, Satzbau und Atemgeräusche der Stimmen oft leicht vom Original ab, während **Musik, Schritte, Türen, Effekte und Umgebungsgeräusche (M&E)** in beiden Sprachfassungen aus derselben internationalen Mischung stammen und zeitlich deckungsgleich sind. Durch Unterdrückung der Dialoge korreliert Stufe 3 gezielt auf diesem stabilen M&E-Bett.

| Einstellung | Technik | Stärken / Grenzen |
| :--- | :--- | :--- |
| **`KI: MDX-Net Inst_HQ_5`** *(Standard)* | Neurales Netz `UVR-MDX-NET-Inst_HQ_5.onnx` (~56 MB) über `Microsoft.ML.OnnxRuntime.DirectML` (GPU, mit CPU-Fallback) | Trennt Stimmen per Spektrogramm unabhängig von Panorama oder Hall heraus; Musik & SFX bleiben sauber erhalten (auch bei Mono-Musik in Stereo-Container). |
| **`Non-AI: FFmpeg`** | Stereo/5.1 (`>= 2 ch`): `pan=mono\|c0=c0-c1` (Center-Cancel)<br>Mono/Fallback: `bandreject=f=1100:t=h:w=1600` | Sehr schnell, ohne KI-Download. Funktioniert gut bei sauber in der Mitte gemischten Stereo-Stimmen; versagt bei Mono-Musik (löscht Musik mit) oder stark verhalltem Dialog. |
| **`Aus (Original-Audio)`** | Direktes 8-kHz-Mono-PCM | Gut für identische Sprachfassung (z. B. englische Remix-Spur vs. Original) oder sehr laute Action/Musik; ungenauer bei reinem Synchron-Dialog. |

#### Wie `MdxVocalSeparator` in reinem C# funktioniert
1. Audio wird via FFmpeg in **44,1 kHz Stereo `float32`** gelesen (`ReadStereoF32Async`).
2. Über einen selbst geschriebenen **Bluestein-FFT-Konverter (`n_fft = 5120`, `hop = 1024`, periodisches Hann-Fenster)** werden Chunks von `261.120` Samples (`~5,92 s`) in `[1, 4, 2560, 256]`-Tensoren (`L_Real, L_Imag, R_Real, R_Imag` bis `dim_f = 2560`) zerlegt und über **ONNX Runtime (DirectML)** geschickt.
3. Das ausgegebene Instrumental-Spektrogramm wird per **Inverse Bluestein-STFT + Overlap-Add** (überlappende Ränder `ChunkMargin = 4096`) wieder in sauberes Stereo rekonstruiert und auf 8-kHz-Mono heruntergemischt.
4. **Checkbox `Ganze Spur`**:
   - **Aus *(Standard, schnell)***: Grobe Suche (Pass 1 & Pass 2) läuft in ~1–2 s auf normalem 8-kHz-PCM; nur die besten 6 Ankerfenster je Segment laufen für den 2-ms-Feinabgleich durch `Inst_HQ_5`.
   - **An**: Die gesamte Spur beider Dateien läuft vor Pass 1/2/3 komplett durch `Inst_HQ_5` — nützlich, wenn extrem lauter Dialog selbst das grobe 6-s-/3-s-Raster und die Schnitt-Erkennung durcheinanderbringt.

---

### Stufe 3: FFT-Kreuzkorrelation & Schnitt-Erkennung (`AutoSyncAnalyzer`)

AutoDubber vergleicht je nach Modus **20-s-Rasterfenster** (`Ultra`/`Deep`) bzw. **36-s-Ankerfenster** (`Standard` ab `>= 180 s` Gesamtdauer) über ihre **Log-RMS-Lautstärke-Hüllkurven** (parallel als **250-Hz-Tiefpass** für Bass-/Musik-Pulse und als **Vollband-Hüllkurve**) mittels **normalisierter Kreuzkorrelation (NCC) + Z-Score** im Frequenzraum (`25 Hz` für Tempo/Grobsuche, danach `200 Hz` bzw. `500 Hz` mit Parabel-Sub-Sample-Interpolation für die Feinjustierung):

$$\text{NCC}(k) = \frac{\sum r_i \cdot s_{i+k}}{\sqrt{E_r \cdot E_s(k)}}$$

#### Die 4 wählbaren Modi in Stufe 3
1. **`500 Hz · 6s-Raster (empfohlen)` (`Ultra`)**:
   - **Pass 1 (Tempo)**: 16 Anker über die gesamte Folge prüfen Kandidaten-Stretchfaktoren (`1.0`, `25/23.976`, `23.976/25`, `24/23.976`, `25/24`, container-abgeleitete FPS-Verhältnisse und Längenverhältnis). Haben Haupt- und Zusatzquelle unterschiedliche Video-FPS, wird der zugehörige FPS-Faktor priorisiert, sofern `1.0` nicht deutlich besser punktet.
   - **Pass 2 (Schnitt- & Drift-Scanner)**: Scannt die gesamte Episode im **6-s-Schritt** (`20-s`-Fenster) innerhalb eines `±45 s`-Korridors sowie **aller** überlappenden, eindeutigen Whisper-Korridore aus Stufe 1 (`ScanDenseGrid` prüft jeden Korridor-Kandidaten mit > 15 s Abstand statt nur den ersten). Eine nachgeschaltete **2-Punkt-RANSAC-Gerade + OLS-Verfeinerung** prüft, ob scheinbare Schnitte tatsächlich ein linearer Tempo-Drift sind, korrigiert ggf. `StretchFactor` und wiederholt das dichte Raster einmalig.
   - **Pass 3 (`SegmentDenseMatches` + `RefineCutBoundaryAndSilence`)**: Startet beim ersten stabilen Cluster (`>= 3/4` konsistente Anker), verlangt mindestens **3 Anker** je Segment, ignoriert einzelne Ausreißer und erkennt einen echten Schnitt ab `> 200 ms` Verschiebung bei `>= 4/5` konsistenten Folge-Ankern (mit Treppenstufen-Schutz gegen gleichgerichtetes Kriechen, Bereinigung sowohl klassischer Sandwich-Blips als auch extremer Korridor-Ausreißer-Spikes `> 15 s` zwischen ungleichen Nachbarplateaus sowie Zusammenführung `< 160 ms` nach der Feinjustierung). Zur genauen Schnittplatzierung grenzt `RefineCutBoundaryAndSilence` den Übergang zunächst per **5-s-Gleitfenster in 1-s-Schritten** (`±2,5 s`) ein und rastet dann exakt dort auf das **leiseste 200-ms-Pausenfenster** ein; jedes Segment wird bei **500 Hz (2 ms Bin + Parabel-Interpolation)** feinverfeinert.
2. **`500 Hz · 3s-Raster · ±120s (Tiefenscan)` (`Deep`)**:
   - Halbiert die Schrittweite auf **3 Sekunden** und erweitert den Korridor auf **`±120 Sekunden`** — erkennt dadurch auch sehr kurze Zwischenszenen und mittlere Versatzsprünge bis ±2 Minuten **auch ohne Whisper**.
3. **`500 Hz · Schnittfassungen / Extended Cut (Global-Pfad)` (`ExtendedCut`)**:
   - Speziell für zwei verschiedene Schnittfassungen eines Films/einer Episode (z. B. *Extended Cut vs. Kinofassung* oder vielfach geschnittene TV-/Streaming-Versionen bis 4 h Laufzeit).
   - **Global-Pfad via DP (`ScanGlobalMonotonicPath` + `FastFft.PreparedSearchEnvelope`)**: Berechnet die Such-FFT einmal vorab auf **12,5 Hz (80 ms)**, zieht alle 4 s die Top-5 globalen Peaks über die komplette Zweitspur und verfolgt per monotoner Dynamic Programming (Viterbi) den durchgehenden Pfad über beliebige Versätze — selbst ohne Whisper. Danach verdichtet ein lokaler 25-Hz-Scan (`3 s`-Raster, `16 s`-Fenster) entlang dieses Pfades und verfeinert auf 500 Hz.
   - **Video-Schnitt-Snapping (`VideoCutSnapper`)**: Prüft im ±5,5-s-Fenster rund um erkannte Schnitte auf Schwarzblenden (`blackdetect`) und Szenenschnitte (`select='gt(scene,0.32)'`) beider Videospuren und rastet CutPoints framegenau ein.
4. **`200 Hz · 5 Anker (Schnell)` (`Standard`)**:
   - Läuft nur über 5 feste Anker (`10%`, `28%`, `48%`, `68%`, `86%`), ohne Schnitt-Suche (`200 Hz` / 5 ms Verfeinerung, ~3–6 s). Ideal für saubere, ungeschnittene Dateien.

---

## 3. Single Pipeline: Vorschau, Export & Original-Audio bei Lücken

Sowohl die Live-Vorschau (`PreviewStreamSession` → HTTP-Matroska-Pipe → `libmpv`) als auch der finale Export (`MkvExporter`) werden aus exakt demselben [`MediaPipelineCompiler`](../src/AutoDubber.Core/Pipeline/MediaPipelineCompiler.cs) kompiliert:

1. **Verlustfreier Pfad (`-c:a copy`)**: Liegt kein Stretch vor, gibt es nur 1 Segment und fehlen keine Audio-Teile (keine Lücken aktiv), werden Audiospuren verlustfrei kopiert (`-ss` bei negativem Offset, `-itsoffset` ohne Gap-Fill bei positivem Offset).
2. **Filtergraph-Pfad (Stretch, mehrere Segmente oder `Fehlenden Ton mit Original-Audio füllen`)**:
   - **Ohne Lücken-Füllung**: `asplit` → je Segment `atrim` + `asetpts=PTS-STARTPTS` → bei Aufwärtssprung `adelay=delays=...:all=1` (Stille) → `concat`.
   - **Mit `Fehlenden Ton mit Original-Audio füllen` (Standard aktiv)**: An jeder Stelle, an der die 2. Spur keinen Ton hat:
     - Vorlauf am Anfang (`OffsetMs > 0`),
     - Lücke an Schnitt-Sprüngen (`gap > 20 ms`),
     - Nachlauf am Ende, falls die 2. Spur vor der Hauptdatei endet (`> 0,25 s`),
     schneidet der Compiler das exakt zeitgleiche Fenster aus der **Haupt-Audiospur** (`[0:a]`), passt Sample-Rate & Kanallayout (`aresample` + `aformat`) an die Zielspur an und hängt alles per `concat=n=k:v=0:a=1` nahtlos aneinander. Multi-Consumer auf `[0:a]` (z. B. mehrere Lücken + gleichzeitiger *A/B-Compare*) werden automatisch sauber per `asplit` aufgeteilt.

---

## 4. Begleitende Funktionen

- **Mitlaufende 30-Hz-Wellenform (`AudioWaveformExtractor`)**: Extrahiert einmalig einen 100-Hz-Peak-Cache (`±45 s` Puffer mit asynchronem Background-Prefetch) und mappt Ausschnitte (10 s bis 2 min Zoom) stückweise inklusive aller `CutPoints` und gelber Schnittmarker.
- **Dual-Video-Vergleich & aktive Delay-Leiste**: Für die Live-Vorschau rendert `MediaPipelineCompiler` das gewählte Zusatzvideo optional per `hstack` (*Nebeneinander*) oder `vstack` (*Übereinander* bzw. *Aufeinander* über den `libmpv` GLSL-Wipe-Shader `vertical_wipe_v2.glsl` mit Maus-Trennlinie) 1:1 synchron zu Offset, Stretch, Schnitten und Lücken; `DelaySegmentsTrackBarView` markiert unter der Trackbar alle Abschnitte farbig und umrandet das aktuell wiedergegebene Segment in Weiß.
- **Text-Untertitel (`SubtitleTimeTransformer`)**: SRT und ASS/SSA werden für jedes `SyncSegment` stückweise exakt in C# umgerechnet (`ToMasterTime`), bevor FFmpeg muxt.
- **Lokaler Modell-Cache**: Sämtliche geladenen KI-Modelle liegen unter `%LOCALAPPDATA%\AutoDubber\models` und werden zwischen allen Starts wiederverwendet, sodass die ausgelieferte Single-`.exe` klein bleibt.
