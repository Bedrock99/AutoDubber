using System.Collections.ObjectModel;
using System.Globalization;
using System.Reflection;
using System.Text;
using Avalonia.Threading;
using AutoDubber.Core.Batch;
using AutoDubber.Core.Execution;
using AutoDubber.Core.Inspection;
using AutoDubber.Core.Models;
using AutoDubber.Core.Pipeline;
using AutoDubber.Core.Serialization;
using AutoDubber.Core.Sync;
using AutoDubber.Core.Tools;
using AutoDubber.Desktop.Player;
using AutoDubber.Desktop.Views;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AutoDubber.Desktop.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject, IAsyncDisposable
{
    private readonly PreviewCoordinator _previewCoordinator = new();
    private readonly Action<Action> _dispatchToUi;
    private readonly StringBuilder _logBuffer = new();
    private readonly DispatcherTimer? _waveformScrollTimer;
    private readonly DispatcherTimer? _wipeHoverTimer;
    private double _currentWipeSplit = 0.5;
    private bool _suppressCompareReload;
    public Func<double?>? ProbeVideoHoverNormalizedX { get; set; }

    private DubProject _project = new();
    private LibMpvPlayer? _player;
    private CancellationTokenSource? _exportCts;
    private CancellationTokenSource? _waveformCts;
    private WaveformSourceCache? _primaryWaveformCache;
    private WaveformSourceCache? _secondaryWaveformCache;
    private TimeSpan _currentMasterPosition = TimeSpan.Zero;
    private TimeSpan _previewBaseSeek = TimeSpan.Zero;
    private DateTime _lastPositionTimestampUtc = DateTime.UtcNow;
    private int _waveformPrefetchInFlight;
    private bool _suppressPlayerTrackSync;
    private bool _suppressAutoOutputPathFlag;
    private bool _hasCustomOutputPath;
    private bool _isTimelineDragging;
    private bool _disposed;

    public MainWindowViewModel(Action<Action>? dispatchToUi = null)
    {
        _dispatchToUi = dispatchToUi ?? (action => Dispatcher.UIThread.Post(action));
        _previewCoordinator.SessionStarted += OnPreviewSessionStarted;
        _previewCoordinator.SessionFailed += OnPreviewSessionFailed;

        if (dispatchToUi is null)
        {
            _waveformScrollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
            _waveformScrollTimer.Tick += (_, _) => OnWaveformScrollTick();
            _wipeHoverTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
            _wipeHoverTimer.Tick += (_, _) => OnWipeHoverTick();
        }

        Batch = new BatchQueueViewModel(
            _dispatchToUi,
            BuildBatchTemplate,
            OpenBatchItemInEditorAsync,
            badge => _dispatchToUi(() => BatchTabHeader = badge));
        Batch.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(BatchQueueViewModel.IsIdle) or nameof(BatchQueueViewModel.IsRunning) or nameof(BatchQueueViewModel.IsScanning))
            {
                OnPropertyChanged(nameof(CanAddToBatch));
            }
        };
    }

    public BatchQueueViewModel Batch { get; }

    [ObservableProperty]
    private int _selectedWorkspaceTabIndex;

    [ObservableProperty]
    private string _batchTabHeader = "Batch & Queue";

    partial void OnSelectedWorkspaceTabIndexChanged(int value)
    {
        if (value != 0)
        {
            IsPlaying = false;
            _player?.Pause();
        }
    }

    public ObservableCollection<AdditionalSourceViewModel> AdditionalSources { get; } = [];
    public ObservableCollection<OutputTrackViewModel> OutputTracks { get; } = [];
    public ObservableCollection<PreviewTrackOption> PreviewAudioTracks { get; } = [new(null, "Aus (Stumm)")];
    public ObservableCollection<PreviewTrackOption> PreviewSubtitleTracks { get; } = [new(null, "Aus (Keine Untertitel)")];

    public IReadOnlyList<string> AvailableAudioCodecs { get; } = ["aac", "eac3", "ac3", "flac", "libopus"];
    public IReadOnlyList<int> AvailableAudioBitrates { get; } = [192, 256, 320, 448, 640];
    public IReadOnlyList<WaveformSpanOption> AvailableWaveformSpans { get; } =
    [
        new(10.0, "10 s (±5 s)"),
        new(30.0, "30 s (±15 s)"),
        new(60.0, "1 min (±30 s)"),
        new(120.0, "2 min (±1 min)")
    ];

    [ObservableProperty]
    private bool _hasPrimarySource;

    [ObservableProperty]
    private string _primaryFileName = "Hauptdatei hierher ziehen oder auswählen…";

    [ObservableProperty]
    private string _primarySummary = "Liefert das verlustfreie Master-Video (-c:v copy) und die Zeitachse.";

    [ObservableProperty]
    private AdditionalSourceViewModel? _selectedAdditionalSource;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditSync))]
    private bool _hasSelectedAdditionalSource;

    [ObservableProperty]
    private double _timelineMaximum = 100.0;

    [ObservableProperty]
    private double _timelineValue;

    [ObservableProperty]
    private IReadOnlyList<DelayTimelineBarSegment> _timelineDelaySegments = [];

    [ObservableProperty]
    private string _currentTimeText = "00:00:00";

    [ObservableProperty]
    private string _totalTimeText = "00:00:00";

    [ObservableProperty]
    private bool _isPlaying;

    [ObservableProperty]
    private string _playPauseText = "Play";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditorIdle))]
    [NotifyPropertyChangedFor(nameof(CanEditSync))]
    [NotifyPropertyChangedFor(nameof(CanAddToBatch))]
    private bool _isAnalyzingSync;

    [ObservableProperty]
    private FftModeOption _selectedFftMode = new(AutoSyncPrecision.Ultra, "500 Hz · 6s-Raster (empfohlen)");

    [ObservableProperty]
    private WhisperModelOption _selectedWhisperModel = new(WhisperModelSize.Small, "Small (~466 MB, empfohlen)");

    [ObservableProperty]
    private VocalFilterOption _selectedVocalFilter = new(VocalSuppressionMode.MdxNetInstHq5, "KI: MDX-Net Inst_HQ_5 (~56 MB)");

    [ObservableProperty]
    private bool _separateFullTrackWithAi;

    public bool UseWhisperStage1 => SelectedWhisperModel.Size.HasValue;
    public bool IsAiVocalFilterSelected => SelectedVocalFilter.Mode == VocalSuppressionMode.MdxNetInstHq5;

    public IReadOnlyList<WhisperModelOption> AvailableWhisperModels { get; } =
    [
        new(WhisperModelSize.Small, "Small (~466 MB, empfohlen)"),
        new(WhisperModelSize.Base, "Base (~142 MB, schnell)"),
        new(null, "Aus (ohne Whisper)")
    ];

    public IReadOnlyList<VocalFilterOption> AvailableVocalFilters { get; } =
    [
        new(VocalSuppressionMode.MdxNetInstHq5, "KI: MDX-Net Inst_HQ_5 (~56 MB)"),
        new(VocalSuppressionMode.FfmpegFilter, "Non-AI: FFmpeg (L-R / Sprachband)"),
        new(VocalSuppressionMode.None, "Aus (Original-Audio)")
    ];

    public IReadOnlyList<FftModeOption> AvailableFftModes { get; } =
    [
        new(AutoSyncPrecision.Ultra, "500 Hz · 6s-Raster (empfohlen)"),
        new(AutoSyncPrecision.Deep, "500 Hz · 3s-Raster · ±120s (Tiefenscan)"),
        new(AutoSyncPrecision.ExtendedCut, "500 Hz · Schnittfassungen / Extended Cut (Global-Pfad)"),
        new(AutoSyncPrecision.Standard, "200 Hz · 5 Anker (Schnell)")
    ];

    partial void OnSelectedVocalFilterChanged(VocalFilterOption value) =>
        OnPropertyChanged(nameof(IsAiVocalFilterSelected));

    public Func<string, string, Task<bool>>? ConfirmActionAsync { get; set; }
    public Func<string, string, Task>? ShowAlertAsync { get; set; }

    [ObservableProperty]
    private string _autoSyncResultText = string.Empty;

    [ObservableProperty]
    private string? _currentProjectPath;

    private static readonly string AppVersionString = ResolveAppVersion();

    private static string BaseWindowTitle => $"AutoDubber - v{AppVersionString}";

    [ObservableProperty]
    private string _windowTitle = BaseWindowTitle;

    partial void OnCurrentProjectPathChanged(string? value)
    {
        WindowTitle = string.IsNullOrWhiteSpace(value)
            ? BaseWindowTitle
            : $"{BaseWindowTitle} — {Path.GetFileName(value)}";
    }

    private static string ResolveAppVersion()
    {
        Assembly asm = typeof(MainWindowViewModel).Assembly;
        string? infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            string clean = infoVer.Split('+')[0].Trim();
            if (!string.IsNullOrEmpty(clean))
            {
                return clean;
            }
        }

        Version? v = asm.GetName().Version;
        return v is not null ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "1.1.0";
    }

    partial void OnIsPlayingChanged(bool value)
    {
        PlayPauseText = value ? "Pause" : "Play";
        _lastPositionTimestampUtc = DateTime.UtcNow;
        UpdateWaveformTimerState();
    }

    [ObservableProperty]
    private double _volumePercent = 100.0;

    [ObservableProperty]
    private PreviewTrackOption? _selectedPreviewAudio;

    [ObservableProperty]
    private PreviewTrackOption? _selectedPreviewSubtitle;

    [ObservableProperty]
    private string _statusText = "Bereit";

    [ObservableProperty]
    private string? _playerErrorText;

    [ObservableProperty]
    private bool _hasPlayerError;

    [ObservableProperty]
    private string _outputMkvPath = string.Empty;

    partial void OnOutputMkvPathChanged(string value)
    {
        if (!_suppressAutoOutputPathFlag)
        {
            _hasCustomOutputPath = !string.IsNullOrWhiteSpace(value);
        }
    }

    [ObservableProperty]
    private string _selectedAudioCodec = "aac";

    [ObservableProperty]
    private int _selectedAudioBitrateKbps = 320;

    [ObservableProperty]
    private bool _copyChapters = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditorIdle))]
    [NotifyPropertyChangedFor(nameof(CanEditSync))]
    [NotifyPropertyChangedFor(nameof(CanAddToBatch))]
    private bool _isExporting;

    public bool IsEditorIdle => !IsExporting && !IsAnalyzingSync;
    public bool CanEditSync => HasSelectedAdditionalSource && IsEditorIdle;
    public bool CanAddToBatch => IsEditorIdle && Batch.IsIdle;

    [ObservableProperty]
    private double _exportProgressPercent;

    [ObservableProperty]
    private string _exportStatusText = string.Empty;

    [ObservableProperty]
    private string _ffmpegLogText = string.Empty;

    [ObservableProperty]
    private bool _showFfmpegLog;

    [ObservableProperty]
    private bool _isCompareModeEnabled;

    [ObservableProperty]
    private bool _showWaveform = true;

    [ObservableProperty]
    private WaveformSpanOption _selectedWaveformSpan = new(10.0, "10 s (±5 s)");

    [ObservableProperty]
    private float[]? _primaryWaveformPeaks;

    [ObservableProperty]
    private float[]? _secondaryWaveformPeaks;

    [ObservableProperty]
    private double[]? _cutMarkerPositions;

    [ObservableProperty]
    private string _waveformStatusText = "Wellenform: Haupt (Blau) vs. Zusatz (Orange)";

    partial void OnIsCompareModeEnabledChanged(bool value)
    {
        if (_suppressCompareReload)
        {
            return;
        }

        RequestDebouncedPreviewReload(immediate: true);
    }

    public IReadOnlyList<VideoCompareModeOption> AvailableVideoCompareModes { get; } =
    [
        new(PreviewVideoCompareMode.None, "Aus (Nur Hauptvideo)"),
        new(PreviewVideoCompareMode.SideBySide, "Nebeneinander (Links / Rechts)"),
        new(PreviewVideoCompareMode.TopBottom, "Übereinander (Oben / Unten)"),
        new(PreviewVideoCompareMode.OverlayWipe, "Aufeinander (Maus-Linie)")
    ];

    [ObservableProperty]
    private VideoCompareModeOption _selectedVideoCompareMode = new(PreviewVideoCompareMode.None, "Aus (Nur Hauptvideo)");

    private bool IsVideoWipeModeSelected => SelectedVideoCompareMode.Mode == PreviewVideoCompareMode.OverlayWipe;

    partial void OnSelectedVideoCompareModeChanged(VideoCompareModeOption value)
    {
        UpdateWipeHoverTimerState();
        if (value.Mode != PreviewVideoCompareMode.OverlayWipe)
        {
            _player?.ConfigureVideoCompareWipe(false);
        }

        RequestDebouncedPreviewReload(immediate: true);
    }

    partial void OnShowWaveformChanged(bool value)
    {
        UpdateWaveformTimerState();
        if (value)
        {
            _ = RefreshWaveformAsync();
        }
    }

    partial void OnSelectedWaveformSpanChanged(WaveformSpanOption value)
    {
        if (ShowWaveform)
        {
            RenderWaveformFromCaches(_currentMasterPosition);
            _ = RefreshWaveformAsync(_currentMasterPosition);
        }
    }

    private AdditionalSourceViewModel? _subscribedAdditionalSource;

    partial void OnTimelineMaximumChanged(double value) => RefreshTimelineDelaySegments();

    partial void OnSelectedAdditionalSourceChanged(AdditionalSourceViewModel? value)
    {
        if (_subscribedAdditionalSource is not null)
        {
            _subscribedAdditionalSource.SegmentsVisualChanged -= RefreshTimelineDelaySegments;
        }

        _subscribedAdditionalSource = value;
        HasSelectedAdditionalSource = value is not null;
        _secondaryWaveformCache = null;
        if (value is not null)
        {
            value.SegmentsVisualChanged += RefreshTimelineDelaySegments;
        }

        RefreshTimelineDelaySegments();
        if (value is null) return;

        if (ShowWaveform)
        {
            _ = RefreshWaveformAsync();
        }

        if (IsCompareModeEnabled || SelectedVideoCompareMode.Mode != PreviewVideoCompareMode.None)
        {
            RequestDebouncedPreviewReload();
        }
    }

    private void RefreshTimelineDelaySegments()
    {
        AdditionalSourceViewModel? src = SelectedAdditionalSource;
        double durationSec = TimelineMaximum;
        if (src is null || src.Segments.Count == 0 || durationSec <= 0.0 || !double.IsFinite(durationSec))
        {
            TimelineDelaySegments = [];
            return;
        }

        var items = new List<DelayTimelineBarSegment>(src.Segments.Count);
        for (int i = 0; i < src.Segments.Count; i++)
        {
            SyncSegmentItemViewModel seg = src.Segments[i];
            double startSec = Math.Clamp(seg.MasterStartMs / 1000.0, 0.0, durationSec);
            double endSec = seg.MasterEndMs is { } endMs && endMs > seg.MasterStartMs
                ? Math.Clamp(endMs / 1000.0, startSec, durationSec)
                : durationSec;
            bool isSelected = ReferenceEquals(seg, src.SelectedSegment);
            items.Add(new DelayTimelineBarSegment(
                seg.SegmentNumber,
                startSec,
                endSec,
                seg.OffsetMs,
                seg.SegmentBrush,
                isSelected,
                seg.DisplayText));
        }

        TimelineDelaySegments = items;
    }

    partial void OnVolumePercentChanged(double value)
    {
        _player?.SetVolume(value);
    }

    partial void OnSelectedPreviewAudioChanged(PreviewTrackOption? value)
    {
        if (_suppressPlayerTrackSync || value is null) return;

        if (value.IsAbCompareOption)
        {
            if (!IsCompareModeEnabled)
            {
                IsCompareModeEnabled = true;
                return;
            }

            _player?.SetAudioTrack(value.OneBasedIndex);
            return;
        }

        _player?.SetAudioTrack(value.OneBasedIndex);
        if (IsCompareModeEnabled)
        {
            IsCompareModeEnabled = false;
        }
    }

    partial void OnSelectedPreviewSubtitleChanged(PreviewTrackOption? value)
    {
        if (_suppressPlayerTrackSync || value is null) return;
        _player?.SetSubtitleTrack(value.OneBasedIndex);
    }

    public void AttachPlayer(LibMpvPlayer player)
    {
        _player = player;
        player.SetVolume(VolumePercent);

        player.PositionChanged += pos =>
        {
            if (_disposed || _isTimelineDragging) return;
            TimeSpan master = _previewBaseSeek + pos;
            _currentMasterPosition = master;
            _lastPositionTimestampUtc = DateTime.UtcNow;
            _dispatchToUi(() =>
            {
                CurrentTimeText = FormatTime(master);
                if (TimelineMaximum > 0)
                {
                    TimelineValue = Math.Clamp(master.TotalSeconds, 0, TimelineMaximum);
                }
            });
        };

        player.FileLoaded += () =>
        {
            if (_disposed) return;
            _dispatchToUi(() =>
            {
                ApplySelectedTracksToPlayer();
                if (!IsPlaying)
                {
                    _player?.Pause();
                }
                StatusText = IsPlaying
                    ? "Live-Vorschau aktiv (Single Pipeline)"
                    : "Vorschau pausiert (Single Pipeline)";
            });
        };

        player.WipeHoverSplitChanged += normX =>
        {
            if (_disposed || !IsVideoWipeModeSelected) return;
            _currentWipeSplit = Math.Clamp(normX, 0.0, 1.0);
        };

        _dispatchToUi(() =>
        {
            HasPlayerError = false;
            PlayerErrorText = null;
            StatusText = "libmpv bereit";
        });
    }

    public void ReportPlayerUnavailable(string message)
    {
        _dispatchToUi(() =>
        {
            PlayerErrorText = message;
            HasPlayerError = true;
            StatusText = "libmpv nicht verfügbar";
        });
    }

    public string? PrimarySourceDirectory => _project.PrimarySource is { } p && !string.IsNullOrWhiteSpace(p.FilePath)
        ? Path.GetDirectoryName(Path.GetFullPath(p.FilePath))
        : null;

    public string DefaultProjectFileName => _project.PrimarySource is { } p && !string.IsNullOrWhiteSpace(p.FilePath)
        ? $"{Path.GetFileNameWithoutExtension(p.FilePath)}.autodubber.json"
        : "project.autodubber.json";

    public async Task LoadPrimaryFileAsync(string filePath)
    {
        if (!IsEditorIdle) return;
        try
        {
            StatusText = "Analysiere Hauptdatei…";
            var inspector = new FFprobeInspector();
            MediaSource source = await inspector.InspectAsync(filePath, isPrimary: true);

            _project.SetPrimarySource(source);
            CurrentProjectPath = null;
            _primaryWaveformCache = null;
            ApplyPrimaryMetadataToUi(source);

            _hasCustomOutputPath = false;
            RefreshSuggestedOutputPath();

            RebuildTrackViewModels();
            await StartPreviewAtAsync(TimeSpan.Zero);
        }
        catch (Exception ex)
        {
            StatusText = $"Fehler beim Laden der Hauptdatei: {ex.Message}";
        }
    }

    public async Task AddAdditionalFilesAsync(IEnumerable<string> filePaths)
    {
        if (!IsEditorIdle) return;
        try
        {
            var inspector = new FFprobeInspector();
            bool addedAny = false;

            foreach (string path in filePaths)
            {
                if (!File.Exists(path)) continue;

                StatusText = $"Analysiere {Path.GetFileName(path)}…";
                MediaSource source = await inspector.InspectAsync(path, isPrimary: false);
                AdditionalMediaSource entry = _project.AddAdditionalSource(
                    source,
                    new SyncSettings(FillGapsWithPrimaryAudio: true));

                var vm = new AdditionalSourceViewModel(entry, AdditionalSources.Count + 1, OnAdditionalSyncChanged);
                vm.UpdateMasterDuration(_project.PrimarySource?.Duration);
                AdditionalSources.Add(vm);
                SelectedAdditionalSource = vm;
                addedAny = true;
            }

            if (!addedAny) return;

            RebuildTrackViewModels();
            RefreshSuggestedOutputPath();
            if (_project.PrimarySource is not null)
            {
                await StartPreviewAtAsync(_currentMasterPosition);
            }
            else
            {
                StatusText = "Zusatzdatei hinzugefügt. Bitte Hauptdatei laden.";
            }
        }
        catch (Exception ex)
        {
            StatusText = $"Fehler beim Hinzufügen: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task RemoveAdditionalSourceAsync(AdditionalSourceViewModel? vm)
    {
        if (vm is null || !IsEditorIdle) return;

        if (_project.RemoveAdditionalSource(vm.Id))
        {
            AdditionalSources.Remove(vm);
            if (SelectedAdditionalSource == vm)
            {
                SelectedAdditionalSource = AdditionalSources.FirstOrDefault();
            }

            RebuildTrackViewModels();
            RefreshSuggestedOutputPath();
            if (_project.PrimarySource is not null && _project.OutputTracks.Any(t => t.IsEnabled))
            {
                await StartPreviewAtAsync(_currentMasterPosition);
            }
            else
            {
                await _previewCoordinator.StopAsync();
            }
        }
    }

    [RelayCommand]
    private void MoveTrackUp(OutputTrackViewModel? track) => MoveTrack(track, -1);

    [RelayCommand]
    private void MoveTrackDown(OutputTrackViewModel? track) => MoveTrack(track, +1);

    private void MoveTrack(OutputTrackViewModel? track, int delta)
    {
        if (track is null || !IsEditorIdle) return;
        if (_project.MoveOutputTrack(track.Config.Id, delta))
        {
            RebuildTrackViewModels();
            RequestDebouncedPreviewReload();
        }
    }

    [RelayCommand]
    private void NudgeOffset(double deltaMs)
    {
        if (!IsEditorIdle || SelectedAdditionalSource is null) return;
        SelectedAdditionalSource.NudgeActiveOffset(deltaMs);
    }

    [RelayCommand]
    private void NudgeCutStart(double deltaMs)
    {
        if (!IsEditorIdle || SelectedAdditionalSource is null) return;
        if (SelectedAdditionalSource.NudgeSelectedCutStart(deltaMs) &&
            SelectedAdditionalSource.SelectedSegment is { } seg)
        {
            StatusText = $"Schnitt-Position verschoben auf {seg.HeaderLabel}.";
            if (ShowWaveform)
            {
                RenderWaveformFromCaches(_currentMasterPosition);
            }
        }
    }

    [RelayCommand]
    private void MoveCutToPlayhead()
    {
        if (!IsEditorIdle || SelectedAdditionalSource is null || _project.PrimarySource is null)
        {
            return;
        }

        if (SelectedAdditionalSource.SelectedSegment is not { IsBaseSegment: false } seg)
        {
            return;
        }

        if (SelectedAdditionalSource.MoveCutPoint(seg, _currentMasterPosition.TotalMilliseconds))
        {
            StatusText = $"Schnitt-Position auf Playhead verschoben ({seg.HeaderLabel}).";
            if (ShowWaveform)
            {
                RenderWaveformFromCaches(_currentMasterPosition);
            }
        }
    }

    [RelayCommand]
    private void AddCutAtPlayhead()
    {
        if (!IsEditorIdle || SelectedAdditionalSource is null || _project.PrimarySource is null)
        {
            return;
        }

        double posMs = Math.Max(500.0, _currentMasterPosition.TotalMilliseconds);
        SyncSegmentItemViewModel seg = SelectedAdditionalSource.AddCutPoint(posMs);
        StatusText = $"Schnitt-Segment bei {seg.HeaderLabel} gesetzt ({seg.OffsetMs:0.#} ms).";
        if (ShowWaveform)
        {
            RenderWaveformFromCaches(_currentMasterPosition);
        }
    }

    [RelayCommand]
    private void RemoveCutSegment(SyncSegmentItemViewModel? item = null)
    {
        SyncSegmentItemViewModel? target = item ?? SelectedAdditionalSource?.SelectedSegment;
        if (!IsEditorIdle || SelectedAdditionalSource is null || target is not { IsBaseSegment: false })
        {
            return;
        }

        string label = target.RangeText;
        if (SelectedAdditionalSource.RemoveCutPoint(target))
        {
            StatusText = $"Schnitt-Segment entfernt ({label}).";
            if (ShowWaveform)
            {
                RenderWaveformFromCaches(_currentMasterPosition);
            }
        }
    }

    [RelayCommand]
    private async Task JumpToSegmentAsync(SyncSegmentItemViewModel? item = null)
    {
        SyncSegmentItemViewModel? targetSeg = item ?? SelectedAdditionalSource?.SelectedSegment;
        if (_project.PrimarySource is null || targetSeg is null)
        {
            return;
        }

        if (SelectedAdditionalSource is not null)
        {
            SelectedAdditionalSource.SelectedSegment = targetSeg;
        }

        TimeSpan target = TimeSpan.FromMilliseconds(Math.Max(0.0, targetSeg.MasterStartMs));
        await StartPreviewAtAsync(target);
    }

    [RelayCommand]
    private void ApplyPalToNtscPreset() => ApplyStretchFactor(SyncMath.Pal25ToNtsc23976Factor);

    [RelayCommand]
    private void ApplyNtscToPalPreset() => ApplyStretchFactor(SyncMath.Ntsc23976ToPal25Factor);

    [RelayCommand]
    private void ApplyFilm24ToNtscPreset() => ApplyStretchFactor(SyncMath.Film24ToNtsc23976Factor);

    [RelayCommand]
    private void ResetSync()
    {
        if (!IsEditorIdle || SelectedAdditionalSource is null) return;
        SelectedAdditionalSource.ApplySyncSilently(SyncSettings.Identity with
        {
            FillGapsWithPrimaryAudio = SelectedAdditionalSource.FillGapsWithPrimaryAudio
        });
        RequestDebouncedPreviewReload();
    }

    [RelayCommand]
    private async Task RunAutoSyncAsync()
    {
        if (IsAnalyzingSync || _project.PrimarySource is null || SelectedAdditionalSource is null)
        {
            return;
        }

        MediaTrack? primaryAudio = _project.PrimarySource.Tracks.FirstOrDefault(t => t.Type == MediaTrackType.Audio);
        MediaTrack? additionalAudio = SelectedAdditionalSource.Model.Source.Tracks.FirstOrDefault(t => t.Type == MediaTrackType.Audio);

        if (primaryAudio is null || additionalAudio is null)
        {
            StatusText = "Auto-Sync benötigt je eine Audiospur in Haupt- und Zusatzdatei.";
            return;
        }

        IsAnalyzingSync = true;
        AutoSyncResultText = SelectedFftMode.Precision switch
        {
            AutoSyncPrecision.Standard => "Analysiere Audio-Ankerpunkte (200 Hz FFT)…",
            AutoSyncPrecision.ExtendedCut => "Schnittfassungen: Globale Pfad- & Videoschnitt-Analyse läuft…",
            _ => "Extrem-Präzise FFT-Analyse läuft (kann einige Sekunden dauern)…"
        };
        StatusText = "Auto-Sync läuft…";

        try
        {
            var analyzer = new AutoSyncAnalyzer();
            StretchMode mode = SelectedAdditionalSource.PreservePitch
                ? StretchMode.PreservePitch
                : StretchMode.SpeedAndPitch;

            var options = new AutoSyncOptions(
                Precision: SelectedFftMode.Precision,
                VocalSuppression: SelectedVocalFilter.Mode,
                SeparateFullTrackWithAi: SeparateFullTrackWithAi,
                UseWhisperStage1: SelectedWhisperModel.Size.HasValue,
                WhisperModel: SelectedWhisperModel.Size ?? WhisperModelSize.Small,
                StretchMode: mode);

            var progress = new Progress<string>(msg => _dispatchToUi(() => AutoSyncResultText = msg));
            AutoSyncResult result = await analyzer.AnalyzeWithOptionsAsync(
                _project.PrimarySource,
                primaryAudio,
                SelectedAdditionalSource.Model.Source,
                additionalAudio,
                options,
                progress);

            SelectedAdditionalSource.ApplySyncSilently(result.RecommendedSync with
            {
                FillGapsWithPrimaryAudio = SelectedAdditionalSource.FillGapsWithPrimaryAudio
            });
            AutoSyncResultText = result.Summary;
            StatusText = "Auto-Sync angewendet.";
            RequestDebouncedPreviewReload(immediate: true);
            if (ShowWaveform)
            {
                _ = RefreshWaveformAsync();
            }

            await OfferApplyDetectedLanguagesAsync(result.DetectedLanguages);
        }
        catch (Exception ex)
        {
            AutoSyncResultText = $"Auto-Sync fehlgeschlagen: {ex.Message}";
            StatusText = "Auto-Sync fehlgeschlagen.";
        }
        finally
        {
            IsAnalyzingSync = false;
        }
    }

    [RelayCommand]
    private void ReloadPreviewNow() => RequestDebouncedPreviewReload(immediate: true);

    [RelayCommand]
    private Task RefreshWaveformManualAsync() => RefreshWaveformAsync();

    [RelayCommand]
    private void TogglePlayPause()
    {
        IsPlaying = !IsPlaying;
        if (IsPlaying)
        {
            _player?.Play();
        }
        else
        {
            _player?.Pause();
        }
    }

    [RelayCommand]
    private Task SeekRelativeAsync(double deltaSeconds)
    {
        if (_project.PrimarySource is null) return Task.CompletedTask;
        double targetSec = Math.Clamp(_currentMasterPosition.TotalSeconds + deltaSeconds, 0, TimelineMaximum);
        return StartPreviewAtAsync(TimeSpan.FromSeconds(targetSec));
    }

    [RelayCommand]
    private void FrameStepBack()
    {
        IsPlaying = false;
        _player?.FrameStepBackward();
    }

    [RelayCommand]
    private void FrameStepForward()
    {
        IsPlaying = false;
        _player?.FrameStepForward();
    }

    public void BeginTimelineDrag() => _isTimelineDragging = true;

    public async Task CommitTimelineSeekAsync(double targetSeconds)
    {
        _isTimelineDragging = false;
        if (_project.PrimarySource is null) return;
        await StartPreviewAtAsync(TimeSpan.FromSeconds(Math.Max(0, targetSeconds)));
    }

    [RelayCommand]
    private async Task ExportMkvAsync()
    {
        if (IsExporting) return;

        if (_project.PrimarySource is null)
        {
            StatusText = "Bitte zuerst eine Hauptdatei laden.";
            return;
        }

        if (!_project.OutputTracks.Any(t => t.IsEnabled))
        {
            StatusText = "Mindestens eine Output-Spur muss aktiviert sein.";
            return;
        }

        if (string.IsNullOrWhiteSpace(OutputMkvPath))
        {
            RefreshSuggestedOutputPath();
        }

        IsExporting = true;
        ExportProgressPercent = 0;
        ExportStatusText = "Starte Export…";
        _logBuffer.Clear();
        FfmpegLogText = string.Empty;

        _exportCts = new CancellationTokenSource();
        var exporter = new MkvExporter();

        var progress = new Progress<ExportProgress>(p =>
        {
            _dispatchToUi(() =>
            {
                if (p.ProgressRatio is { } ratio)
                {
                    ExportProgressPercent = Math.Clamp(ratio * 100.0, 0, 100);
                }

                string speedPart = string.IsNullOrWhiteSpace(p.Speed) ? string.Empty : $" · {p.Speed}";
                ExportStatusText = $"{p.StatusText} {FormatTime(p.ProcessedTime)}{speedPart}";
            });
        });

        try
        {
            var audioOptions = new AudioExportOptions(
                Codec: SelectedAudioCodec,
                BitrateKbps: SelectedAudioBitrateKbps);

            ExportResult result = await exporter.ExportAsync(
                _project,
                OutputMkvPath,
                audioOptions: audioOptions,
                copyChapters: CopyChapters,
                progress: progress,
                onFfmpegLogLine: AppendLogLine,
                cancellationToken: _exportCts.Token);

            ExportProgressPercent = 100;
            ExportStatusText = $"Fertig ({result.Elapsed:mm\\:ss}) -> {Path.GetFileName(result.OutputPath)}";
            StatusText = "MKV-Export abgeschlossen.";
        }
        catch (OperationCanceledException)
        {
            ExportStatusText = "Export abgebrochen.";
            StatusText = "Export abgebrochen.";
        }
        catch (Exception ex)
        {
            ExportStatusText = $"Export fehlgeschlagen: {ex.Message}";
            StatusText = "Export fehlgeschlagen.";
            ShowFfmpegLog = true;
        }
        finally
        {
            IsExporting = false;
            _exportCts?.Dispose();
            _exportCts = null;
        }
    }

    [RelayCommand]
    private void CancelExport() => _exportCts?.Cancel();

    [RelayCommand]
    private void AddCurrentToBatch()
    {
        if (!CanAddToBatch || _project.PrimarySource is null)
        {
            StatusText = !CanAddToBatch
                ? "Bitte warten, bis der laufende Vorgang beendet ist."
                : "Bitte zuerst mindestens eine Hauptdatei laden.";
            return;
        }

        foreach (AdditionalSourceViewModel add in AdditionalSources)
        {
            add.EnsureModelSynced();
        }

        Batch.AddPreparedProject(_project, OutputMkvPath, CurrentProjectPath);
        StatusText = "Aktuelles Projekt zur Batch-Queue hinzugefügt.";
    }

    private BatchProjectTemplate BuildBatchTemplate()
    {
        foreach (AdditionalSourceViewModel add in AdditionalSources)
        {
            add.EnsureModelSynced();
        }

        StretchMode stretchMode = SelectedAdditionalSource?.PreservePitch == true
            ? StretchMode.PreservePitch
            : StretchMode.SpeedAndPitch;

        SyncSettings defaultSync = SelectedAdditionalSource?.Model.Sync
            ?? new SyncSettings(FillGapsWithPrimaryAudio: true);
        if (Batch.RunAutoSyncPerEpisode)
        {
            // Keep gap-fill preference while letting AutoSyncAnalyzer determine Offset/Stretch/CutPoints
            defaultSync = new SyncSettings(
                OffsetMs: 0,
                StretchFactor: 1.0,
                StretchMode: stretchMode,
                FillGapsWithPrimaryAudio: SelectedAdditionalSource?.FillGapsWithPrimaryAudio ?? true);
        }

        IReadOnlyList<BatchTrackRule> rules = Batch.UseEditorTemplate && _project.PrimarySource is not null
            ? EpisodeMatcher.ExtractTrackRules(_project)
            : [];

        return new BatchProjectTemplate(
            AudioOptions: new AudioExportOptions(SelectedAudioCodec, SelectedAudioBitrateKbps),
            CopyChapters: CopyChapters,
            DefaultSync: defaultSync,
            RunAutoSyncPerEpisode: Batch.RunAutoSyncPerEpisode,
            AutoSyncOptions: new AutoSyncOptions(
                Precision: SelectedFftMode.Precision,
                VocalSuppression: SelectedVocalFilter.Mode,
                SeparateFullTrackWithAi: SeparateFullTrackWithAi,
                UseWhisperStage1: SelectedWhisperModel.Size.HasValue,
                WhisperModel: SelectedWhisperModel.Size ?? WhisperModelSize.Small,
                StretchMode: stretchMode),
            PreferExistingEpisodeProject: Batch.PreferExistingEpisodeProjects,
            SaveEpisodeProjectFile: Batch.SaveEpisodeProjects,
            TrackRules: rules);
    }

    private async Task OpenBatchItemInEditorAsync(BatchQueueItem item)
    {
        try
        {
            DubProject project;
            AudioExportOptions audioOpts = new(SelectedAudioCodec, SelectedAudioBitrateKbps);
            bool copyChapters = CopyChapters;
            string? projectPath = item.ExistingProjectPath;

            if (item.PreparedProject is not null)
            {
                project = item.PreparedProject;
                if (!await ValidateOrPruneLoadedProjectFilesAsync(project, item.DisplayName))
                {
                    return;
                }
            }
            else if (!string.IsNullOrWhiteSpace(item.ExistingProjectPath) && File.Exists(item.ExistingProjectPath) && Batch.PreferExistingEpisodeProjects)
            {
                (project, audioOpts, copyChapters, _) = await ProjectSerializer.LoadFromFileAsync(item.ExistingProjectPath);
                if (!await ValidateOrPruneLoadedProjectFilesAsync(project, Path.GetFileName(item.ExistingProjectPath)))
                {
                    return;
                }

                BatchProjectTemplate template = BuildBatchTemplate();
                if (template.TrackRules.Count > 0)
                {
                    EpisodeMatcher.ApplyTrackRules(project, template.TrackRules);
                    audioOpts = template.AudioOptions;
                    copyChapters = template.CopyChapters;
                }
            }
            else
            {
                if (!File.Exists(item.PrimaryFilePath))
                {
                    string msg = $"Die Hauptdatei existiert nicht mehr:\n\n• {item.PrimaryFilePath}";
                    if (ShowAlertAsync is not null)
                    {
                        await ShowAlertAsync("Hauptdatei nicht gefunden", msg);
                    }
                    StatusText = $"Datei fehlt: {Path.GetFileName(item.PrimaryFilePath)}";
                    return;
                }

                StatusText = $"Lade {item.DisplayName} in den Einzel-Editor…";
                var inspector = new FFprobeInspector();
                MediaSource primary = await inspector.InspectAsync(item.PrimaryFilePath, isPrimary: true);
                project = new DubProject();
                project.SetPrimarySource(primary, autoSelectAllTracks: true);

                BatchProjectTemplate template = BuildBatchTemplate();
                foreach (string addPath in item.AdditionalFilePaths)
                {
                    if (!File.Exists(addPath)) continue;
                    MediaSource addSrc = await inspector.InspectAsync(addPath, isPrimary: false);
                    project.AddAdditionalSource(addSrc, template.DefaultSync);
                }

                if (template.TrackRules.Count > 0)
                {
                    EpisodeMatcher.ApplyTrackRules(project, template.TrackRules);
                }
            }

            await ApplyLoadedProjectToEditorAsync(project, audioOpts, copyChapters, item.OutputMkvPath, projectPath, item.DisplayName);
            SelectedWorkspaceTabIndex = 0;
        }
        catch (Exception ex)
        {
            StatusText = $"Fehler beim Öffnen in Einzel-Editor: {ex.Message}";
        }
    }

    public async Task SaveProjectAsync(string filePath)
    {
        foreach (AdditionalSourceViewModel add in AdditionalSources)
        {
            add.EnsureModelSynced();
        }

        var audioOptions = new AudioExportOptions(SelectedAudioCodec, SelectedAudioBitrateKbps);
        await ProjectSerializer.SaveToFileAsync(filePath, _project, audioOptions, CopyChapters, OutputMkvPath);
        CurrentProjectPath = Path.GetFullPath(filePath);
        StatusText = $"Projekt gespeichert: {Path.GetFileName(filePath)}";
    }

    public async Task LoadProjectAsync(string filePath)
    {
        if (!IsEditorIdle) return;
        try
        {
            (DubProject loaded, AudioExportOptions audioOpts, bool copyChapters, string? lastOut) =
                await ProjectSerializer.LoadFromFileAsync(filePath);

            if (!await ValidateOrPruneLoadedProjectFilesAsync(loaded, Path.GetFileName(filePath)))
            {
                return;
            }

            await ApplyLoadedProjectToEditorAsync(loaded, audioOpts, copyChapters, lastOut, Path.GetFullPath(filePath), Path.GetFileName(filePath));
        }
        catch (Exception ex)
        {
            StatusText = $"Fehler beim Projektladen: {ex.Message}";
        }
    }

    private async Task<bool> ValidateOrPruneLoadedProjectFilesAsync(DubProject loaded, string projectDisplayName)
    {
        IReadOnlyList<string> missing = ProjectSerializer.FindMissingMediaFiles(loaded);
        if (missing.Count == 0)
        {
            return true;
        }

        string fileList = string.Join("\n", missing.Select(p => $"• {p}"));
        bool primaryMissing = loaded.PrimarySource is null || !File.Exists(loaded.PrimarySource.FilePath);

        if (primaryMissing)
        {
            if (ShowAlertAsync is not null)
            {
                await ShowAlertAsync(
                    "Fehlende Mediendatei(en)",
                    $"Das Projekt \"{projectDisplayName}\" konnte nicht geladen werden, weil folgende Datei(en) nicht existieren:\n\n{fileList}");
            }

            StatusText = $"Projekt nicht geladen: {missing.Count} Datei(en) fehlen.";
            return false;
        }

        if (ConfirmActionAsync is not null)
        {
            bool proceed = await ConfirmActionAsync(
                "Fehlende Zusatzdatei(en)",
                $"Im Projekt \"{projectDisplayName}\" wurden folgende Zusatzdatei(en) nicht gefunden:\n\n{fileList}\n\nSoll das Projekt trotzdem geöffnet werden (fehlende Zusatzdateien werden übersprungen)?");

            if (!proceed)
            {
                StatusText = "Projektladen abgebrochen (fehlende Zusatzdatei).";
                return false;
            }

            ProjectSerializer.RemoveMissingAdditionalSources(loaded);
            return true;
        }

        StatusText = $"Projekt nicht geladen: {missing.Count} Datei(en) fehlen.";
        return false;
    }

    private async Task ApplyLoadedProjectToEditorAsync(
        DubProject loaded,
        AudioExportOptions audioOpts,
        bool copyChapters,
        string? lastOut,
        string? projectPath,
        string displayLabel)
    {
        _project = loaded;
        CurrentProjectPath = projectPath;
        _primaryWaveformCache = null;
        _secondaryWaveformCache = null;
        SelectedAudioCodec = AvailableAudioCodecs.Contains(audioOpts.Codec) ? audioOpts.Codec : "aac";
        SelectedAudioBitrateKbps = audioOpts.BitrateKbps;
        CopyChapters = copyChapters;

        if (!string.IsNullOrWhiteSpace(lastOut))
        {
            SetAutoOutputPath(lastOut, isCustom: !IsAutoGeneratedOutputName(lastOut));
        }
        else
        {
            _hasCustomOutputPath = false;
            RefreshSuggestedOutputPath();
        }

        if (_project.PrimarySource is not null)
        {
            ApplyPrimaryMetadataToUi(_project.PrimarySource);
            if (!_hasCustomOutputPath)
            {
                RefreshSuggestedOutputPath();
            }
        }
        else
        {
            HasPrimarySource = false;
            PrimaryFileName = "Hauptdatei hierher ziehen oder auswählen…";
            PrimarySummary = string.Empty;
        }

        AdditionalSources.Clear();
        for (int i = 0; i < _project.AdditionalSources.Count; i++)
        {
            var vm = new AdditionalSourceViewModel(
                _project.AdditionalSources[i],
                i + 1,
                OnAdditionalSyncChanged);
            vm.UpdateMasterDuration(_project.PrimarySource?.Duration);
            AdditionalSources.Add(vm);
        }
        SelectedAdditionalSource = AdditionalSources.FirstOrDefault();

        RebuildTrackViewModels();
        if (_project.PrimarySource is not null && _project.OutputTracks.Any(t => t.IsEnabled))
        {
            await StartPreviewAtAsync(TimeSpan.Zero);
        }
        else
        {
            StatusText = $"Geladen: {displayLabel}";
        }
    }

    private void ApplyStretchFactor(double factor)
    {
        if (!IsEditorIdle || SelectedAdditionalSource is null) return;
        SelectedAdditionalSource.StretchFactor = Math.Round(factor, 7);
    }

    private void ApplyPrimaryMetadataToUi(MediaSource source)
    {
        HasPrimarySource = true;
        PrimaryFileName = Path.GetFileName(source.FilePath);

        MediaTrack? vid = source.Tracks.FirstOrDefault(t => t.Type == MediaTrackType.Video);
        string res = vid?.Width is > 0 && vid.Height is > 0 ? $"{vid.Width}x{vid.Height} " : string.Empty;
        string fps = vid?.FrameRate is > 0 ? string.Create(CultureInfo.InvariantCulture, $"· {vid.FrameRate:0.###} fps ") : string.Empty;
        string dur = source.Duration is { } d ? $"· {FormatTime(d)}" : string.Empty;
        PrimarySummary = $"{res}{fps}{dur}".Trim();

        double totalSec = source.Duration?.TotalSeconds ?? 0;
        TimelineMaximum = totalSec > 0 ? totalSec : 100;
        TotalTimeText = FormatTime(source.Duration ?? TimeSpan.Zero);

        foreach (AdditionalSourceViewModel add in AdditionalSources)
        {
            add.UpdateMasterDuration(source.Duration);
        }
    }

    private void RebuildTrackViewModels()
    {
        OutputTracks.Clear();
        var additionalIndexMap = new Dictionary<Guid, int>();
        for (int i = 0; i < AdditionalSources.Count; i++)
        {
            additionalIndexMap[AdditionalSources[i].Id] = i + 1;
        }

        foreach (OutputTrackConfig config in _project.OutputTracks.OrderBy(t => t.Order))
        {
            (MediaSource Source, MediaTrack Track)? resolved = _project.ResolveTrack(config);
            if (resolved is null) continue;

            string sourceLabel = resolved.Value.Source.IsPrimary
                ? "Haupt"
                : additionalIndexMap.TryGetValue(resolved.Value.Source.Id, out int idx)
                    ? $"Zusatz {idx}"
                    : "Zusatz";

            OutputTracks.Add(new OutputTrackViewModel(
                config,
                resolved.Value.Track,
                sourceLabel,
                affectsPreviewPipeline =>
                {
                    RefreshSuggestedOutputPath();
                    if (affectsPreviewPipeline)
                    {
                        RequestDebouncedPreviewReload();
                    }
                }));
        }
    }

    private void OnAdditionalSyncChanged(AdditionalSourceViewModel sourceVm)
    {
        RequestDebouncedPreviewReload();
        if (ShowWaveform)
        {
            RenderWaveformFromCaches(_currentMasterPosition);
            _ = RefreshWaveformAsync(_currentMasterPosition);
        }
    }

    private void RequestDebouncedPreviewReload(bool immediate = false)
    {
        if (_project.PrimarySource is null || !_project.OutputTracks.Any(t => t.IsEnabled))
        {
            return;
        }

        StatusText = IsCompareModeEnabled
            ? "Aktualisiere A/B-Compare-Vorschau…"
            : "Aktualisiere Vorschau…";
        _previewCoordinator.RequestDebouncedReload(
            _project,
            _currentMasterPosition,
            immediate ? TimeSpan.Zero : TimeSpan.FromMilliseconds(250),
            new AudioExportOptions(SelectedAudioCodec, SelectedAudioBitrateKbps),
            ResolveCompareOptions());
    }

    private async Task StartPreviewAtAsync(TimeSpan masterPosition)
    {
        if (_project.PrimarySource is null || !_project.OutputTracks.Any(t => t.IsEnabled))
        {
            return;
        }

        StatusText = $"Starte Vorschau bei {FormatTime(masterPosition)}…";
        await _previewCoordinator.StartOrSeekAsync(
            _project,
            masterPosition,
            new AudioExportOptions(SelectedAudioCodec, SelectedAudioBitrateKbps),
            ResolveCompareOptions());

        if (ShowWaveform)
        {
            _ = RefreshWaveformAsync(masterPosition);
        }
    }

    private PreviewCompareOptions? ResolveCompareOptions()
    {
        PreviewVideoCompareMode videoMode = SelectedVideoCompareMode.Mode;
        if ((!IsCompareModeEnabled && videoMode == PreviewVideoCompareMode.None) || _project.PrimarySource is null)
        {
            return null;
        }

        Guid? targetAdditionalId = SelectedAdditionalSource?.Id ?? _project.AdditionalSources.FirstOrDefault()?.Source.Id;
        if (targetAdditionalId is null)
        {
            return null;
        }

        Guid? leftTrackId = null;
        Guid? rightTrackId = null;

        if (IsCompareModeEnabled && ResolveAudioCompareTrackIds(targetAdditionalId) is { } audioPair)
        {
            leftTrackId = audioPair.LeftId;
            rightTrackId = audioPair.RightId;
        }

        if (leftTrackId is null && rightTrackId is null && videoMode == PreviewVideoCompareMode.None)
        {
            return null;
        }

        return new PreviewCompareOptions(
            leftTrackId,
            rightTrackId,
            videoMode,
            videoMode == PreviewVideoCompareMode.None ? null : targetAdditionalId);
    }

    private (Guid LeftId, Guid RightId)? ResolveAudioCompareTrackIds(Guid? explicitAdditionalId = null)
    {
        if (_project.PrimarySource is null)
        {
            return null;
        }

        Guid? targetAdditionalId = explicitAdditionalId ?? SelectedAdditionalSource?.Id ?? _project.AdditionalSources.FirstOrDefault()?.Source.Id;
        if (targetAdditionalId is null)
        {
            return null;
        }

        Guid? leftId = FindPreferredAudioTrackId(_project.PrimarySource.Id);
        Guid? rightId = FindPreferredAudioTrackId(targetAdditionalId.Value);
        return leftId is { } l && rightId is { } r ? (l, r) : null;
    }

    private Guid? FindPreferredAudioTrackId(Guid sourceId)
    {
        OutputTrackConfig? track = _project.OutputTracks
            .OrderBy(t => t.Order)
            .FirstOrDefault(t =>
                t.SourceId == sourceId &&
                _project.ResolveTrack(t)?.Track.Type == MediaTrackType.Audio &&
                t.IsEnabled)
            ?? _project.OutputTracks
                .OrderBy(t => t.Order)
                .FirstOrDefault(t =>
                    t.SourceId == sourceId &&
                    _project.ResolveTrack(t)?.Track.Type == MediaTrackType.Audio);
        return track?.Id;
    }

    private void UpdateWipeHoverTimerState()
    {
        if (_wipeHoverTimer is null) return;
        bool shouldRun = IsVideoWipeModeSelected && !_disposed;
        if (shouldRun && !_wipeHoverTimer.IsEnabled)
        {
            _wipeHoverTimer.Start();
        }
        else if (!shouldRun && _wipeHoverTimer.IsEnabled)
        {
            _wipeHoverTimer.Stop();
        }
    }

    private void OnWipeHoverTick()
    {
        if (_disposed || !IsVideoWipeModeSelected || _player is null || ProbeVideoHoverNormalizedX is null)
        {
            return;
        }

        double? normX = ProbeVideoHoverNormalizedX.Invoke();
        if (normX is not double hovered)
        {
            return;
        }

        _currentWipeSplit = Math.Clamp(hovered, 0.0, 1.0);
        _player.SetWipeSplitPosition(_currentWipeSplit);
    }

    private void UpdateWaveformTimerState()
    {
        if (_waveformScrollTimer is null) return;
        bool shouldRun = IsPlaying && ShowWaveform && !_disposed;
        if (shouldRun && !_waveformScrollTimer.IsEnabled)
        {
            _waveformScrollTimer.Start();
        }
        else if (!shouldRun && _waveformScrollTimer.IsEnabled)
        {
            _waveformScrollTimer.Stop();
        }
    }

    private void OnWaveformScrollTick()
    {
        if (_disposed || !IsPlaying || !ShowWaveform || _project.PrimarySource is null)
        {
            return;
        }

        double deltaSec = Math.Clamp((DateTime.UtcNow - _lastPositionTimestampUtc).TotalSeconds, 0.0, 0.25);
        TimeSpan smoothMaster = _currentMasterPosition + TimeSpan.FromSeconds(deltaSec);
        RenderWaveformFromCaches(smoothMaster);

        // Background-prefetch next buffer segment smoothly before playhead leaves cache
        if (NeedsWaveformPrefetch(smoothMaster) &&
            Interlocked.CompareExchange(ref _waveformPrefetchInFlight, 1, 0) == 0)
        {
            _ = PrefetchWaveformForPlaybackAsync(smoothMaster);
        }
    }

    private bool NeedsWaveformPrefetch(TimeSpan center)
    {
        if (_project.PrimarySource is null) return false;
        double halfSpan = SelectedWaveformSpan.TotalSeconds * 0.5;
        TimeSpan winStart = center - TimeSpan.FromSeconds(halfSpan);
        TimeSpan winEnd = center + TimeSpan.FromSeconds(halfSpan);
        double lookaheadMargin = Math.Max(4.0, halfSpan * 0.5);

        MediaTrack? primaryAudio = _project.PrimarySource.Tracks.FirstOrDefault(t => t.Type == MediaTrackType.Audio);
        if (primaryAudio is not null &&
            (_primaryWaveformCache is null ||
             _primaryWaveformCache.FilePath != _project.PrimarySource.FilePath ||
             !_primaryWaveformCache.CoversMasterWindow(winStart, winEnd, SyncSettings.Identity, lookaheadMargin)))
        {
            return true;
        }

        AdditionalMediaSource? additional = SelectedAdditionalSource?.Model ?? _project.AdditionalSources.FirstOrDefault();
        MediaTrack? additionalAudio = additional?.Source.Tracks.FirstOrDefault(t => t.Type == MediaTrackType.Audio);
        if (additional is not null && additionalAudio is not null &&
            (_secondaryWaveformCache is null ||
             _secondaryWaveformCache.FilePath != additional.Source.FilePath ||
             !_secondaryWaveformCache.CoversMasterWindow(winStart, winEnd, additional.Sync, lookaheadMargin)))
        {
            return true;
        }

        return false;
    }

    private void RenderWaveformFromCaches(TimeSpan center)
    {
        double halfSpan = SelectedWaveformSpan.TotalSeconds * 0.5;
        TimeSpan winStart = center - TimeSpan.FromSeconds(halfSpan);
        TimeSpan winEnd = center + TimeSpan.FromSeconds(halfSpan);

        AdditionalMediaSource? additional = SelectedAdditionalSource?.Model ?? _project.AdditionalSources.FirstOrDefault();
        SyncSettings secSync = additional?.Sync ?? SyncSettings.Identity;

        WaveformEnvelope primaryEnv = AudioWaveformExtractor.SliceFromCache(_primaryWaveformCache, SyncSettings.Identity, winStart, winEnd, 280);
        WaveformEnvelope secondaryEnv = AudioWaveformExtractor.SliceFromCache(_secondaryWaveformCache, secSync, winStart, winEnd, 280);

        PrimaryWaveformPeaks = primaryEnv.Peaks;
        SecondaryWaveformPeaks = secondaryEnv.Peaks;

        if (secSync.CutPoints is { Count: > 0 } cuts)
        {
            double winStartSec = winStart.TotalSeconds;
            double spanSec = SelectedWaveformSpan.TotalSeconds;
            CutMarkerPositions = cuts
                .Select(c => ((c.MasterStartMs / 1000.0) - winStartSec) / spanSec)
                .Where(norm => norm is >= 0.0 and <= 1.0)
                .ToArray();
        }
        else
        {
            CutMarkerPositions = null;
        }

        string cutHint = secSync.HasCuts ? $" · {secSync.CutPoints!.Count} Schnitt(e)" : string.Empty;
        WaveformStatusText = $"Wellenform ({SelectedWaveformSpan.Label} um {FormatTime(center)}){cutHint} · Oben: Haupt · Unten: Zusatz";
    }

    public async Task RefreshWaveformAsync(TimeSpan? centerOverride = null)
    {
        if (!ShowWaveform || _project.PrimarySource is null)
        {
            return;
        }

        TimeSpan center = centerOverride ?? _currentMasterPosition;
        if (!NeedsWaveformPrefetch(center))
        {
            _dispatchToUi(() => RenderWaveformFromCaches(center));
            return;
        }

        CancellationTokenSource? prev = Interlocked.Exchange(ref _waveformCts, new CancellationTokenSource());
        prev?.Cancel();
        prev?.Dispose();
        CancellationToken ct = _waveformCts!.Token;

        await ExtractWaveformCachesAsync(center, ct).ConfigureAwait(false);
    }

    private async Task PrefetchWaveformForPlaybackAsync(TimeSpan center)
    {
        try
        {
            CancellationToken ct = _waveformCts?.Token ?? CancellationToken.None;
            await ExtractWaveformCachesAsync(center, ct).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Exchange(ref _waveformPrefetchInFlight, 0);
        }
    }

    private async Task ExtractWaveformCachesAsync(TimeSpan center, CancellationToken ct)
    {
        if (!ShowWaveform || _project.PrimarySource is null)
        {
            return;
        }

        MediaTrack? primaryAudio = _project.PrimarySource.Tracks.FirstOrDefault(t => t.Type == MediaTrackType.Audio);
        AdditionalMediaSource? additional = SelectedAdditionalSource?.Model ?? _project.AdditionalSources.FirstOrDefault();
        MediaTrack? additionalAudio = additional?.Source.Tracks.FirstOrDefault(t => t.Type == MediaTrackType.Audio);

        if (primaryAudio is null && additionalAudio is null)
        {
            return;
        }

        double spanSec = SelectedWaveformSpan.TotalSeconds;
        double bufferHalfSpanSec = Math.Max(35.0, spanSec * 1.25);

        try
        {
            var extractor = new AudioWaveformExtractor();

            Task<WaveformSourceCache?> primaryTask = primaryAudio is not null
                ? extractor.ExtractSourceCacheAsync(_project.PrimarySource, primaryAudio, center.TotalSeconds, bufferHalfSpanSec, ct)
                    .ContinueWith<WaveformSourceCache?>(t => t.Result, ct, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default)
                : Task.FromResult<WaveformSourceCache?>(null);

            double secCenter = additional is not null
                ? Math.Max(0.0, SyncMath.ToSourceTime(center, additional.Sync).TotalSeconds)
                : 0.0;
            double secBufferHalf = additional is not null
                ? bufferHalfSpanSec / additional.Sync.StretchFactor
                : bufferHalfSpanSec;

            Task<WaveformSourceCache?> secondaryTask = additional is not null && additionalAudio is not null
                ? extractor.ExtractSourceCacheAsync(additional.Source, additionalAudio, secCenter, secBufferHalf, ct)
                    .ContinueWith<WaveformSourceCache?>(t => t.Result, ct, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default)
                : Task.FromResult<WaveformSourceCache?>(null);

            WaveformSourceCache?[] results = await Task.WhenAll(primaryTask, secondaryTask).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
            {
                return;
            }

            if (results[0] is not null) _primaryWaveformCache = results[0];
            if (results[1] is not null) _secondaryWaveformCache = results[1];

            _dispatchToUi(() => RenderWaveformFromCaches(_currentMasterPosition));
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer seek/change.
        }
        catch (Exception ex)
        {
            _dispatchToUi(() => WaveformStatusText = $"Wellenform-Fehler: {ex.Message}");
        }
    }

    private void OnPreviewSessionStarted(PreviewStreamSession session)
    {
        _dispatchToUi(() =>
        {
            _previewBaseSeek = session.StartTime;
            _currentMasterPosition = session.StartTime;
            _lastPositionTimestampUtc = DateTime.UtcNow;
            CurrentTimeText = FormatTime(session.StartTime);
            TimelineValue = Math.Clamp(session.StartTime.TotalSeconds, 0, TimelineMaximum);

            PopulatePreviewTrackSelectors(session.Spec.OutputStreams);

            if (_player is not null)
            {
                bool wipeActive = session.Spec.VideoCompareMode == PreviewVideoCompareMode.OverlayWipe;
                _player.ConfigureVideoCompareWipe(
                    wipeActive,
                    session.Spec.PreviewVideoAspectOverride,
                    _currentWipeSplit);
                _player.LoadUrl(session.StreamUrl, startPaused: !IsPlaying);
            }
        });
    }

    private void OnPreviewSessionFailed(Exception ex)
    {
        _dispatchToUi(() => StatusText = $"Vorschau-Fehler: {ex.Message}");
    }

    private void PopulatePreviewTrackSelectors(IReadOnlyList<OutputStreamPlan> streams)
    {
        _suppressPlayerTrackSync = true;
        try
        {
            bool hasPrevAudioSelection = SelectedPreviewAudio is not null;
            bool prevAudioWasMuted = SelectedPreviewAudio is { OneBasedIndex: null, IsAbCompareOption: false };
            int? prevAudio = SelectedPreviewAudio?.IsAbCompareOption == true ? null : SelectedPreviewAudio?.OneBasedIndex;
            int? prevSub = SelectedPreviewSubtitle?.OneBasedIndex;

            PreviewAudioTracks.Clear();
            PreviewAudioTracks.Add(new PreviewTrackOption(null, "Aus (Stumm)"));

            PreviewSubtitleTracks.Clear();
            PreviewSubtitleTracks.Add(new PreviewTrackOption(null, "Aus (Keine Untertitel)"));

            int audioIndex = 1;
            int subIndex = 1;
            PreviewTrackOption? abCompareEntry = null;

            foreach (OutputStreamPlan plan in streams)
            {
                string lang = string.IsNullOrWhiteSpace(plan.Config.OutputLanguage) ? "und" : plan.Config.OutputLanguage;
                string title = string.IsNullOrWhiteSpace(plan.Config.OutputTitle) ? plan.SourceTrack.CodecName : plan.Config.OutputTitle;

                if (plan.SourceTrack.Type == MediaTrackType.Audio)
                {
                    if (IsCompareModeEnabled &&
                        string.Equals(plan.Config.OutputTitle, "A/B Compare (L=Haupt / R=Zusatz)", StringComparison.Ordinal))
                    {
                        abCompareEntry = new PreviewTrackOption(audioIndex, "A/B Compare (L=Haupt / R=Zusatz)", IsAbCompareOption: true);
                        PreviewAudioTracks.Add(abCompareEntry);
                    }
                    else
                    {
                        PreviewAudioTracks.Add(new PreviewTrackOption(audioIndex, $"#{audioIndex} [{lang}] {title}"));
                    }
                    audioIndex++;
                }
                else if (plan.SourceTrack.Type == MediaTrackType.Subtitle)
                {
                    PreviewSubtitleTracks.Add(new PreviewTrackOption(subIndex, $"#{subIndex} [{lang}] {title}"));
                    subIndex++;
                }
            }

            if (abCompareEntry is null && ResolveAudioCompareTrackIds() is not null)
            {
                abCompareEntry = new PreviewTrackOption(null, "A/B Compare (L=Haupt / R=Zusatz)", IsAbCompareOption: true);
                PreviewAudioTracks.Add(abCompareEntry);
            }

            if (IsCompareModeEnabled && abCompareEntry is null)
            {
                _suppressCompareReload = true;
                try
                {
                    IsCompareModeEnabled = false;
                }
                finally
                {
                    _suppressCompareReload = false;
                }
            }

            if (IsCompareModeEnabled && abCompareEntry is not null)
            {
                SelectedPreviewAudio = abCompareEntry;
            }
            else if (prevAudioWasMuted && hasPrevAudioSelection)
            {
                SelectedPreviewAudio = PreviewAudioTracks[0];
            }
            else
            {
                SelectedPreviewAudio = (hasPrevAudioSelection
                        ? PreviewAudioTracks.FirstOrDefault(x => !x.IsAbCompareOption && x.OneBasedIndex == prevAudio)
                        : null)
                    ?? PreviewAudioTracks.FirstOrDefault(x => !x.IsAbCompareOption && x.OneBasedIndex is not null)
                    ?? PreviewAudioTracks[0];
            }

            SelectedPreviewSubtitle = PreviewSubtitleTracks.FirstOrDefault(x => x.OneBasedIndex == prevSub)
                ?? PreviewSubtitleTracks[0];
        }
        finally
        {
            _suppressPlayerTrackSync = false;
        }
    }

    private void ApplySelectedTracksToPlayer()
    {
        if (_player is null) return;
        if (SelectedPreviewAudio is not null) _player.SetAudioTrack(SelectedPreviewAudio.OneBasedIndex);
        if (SelectedPreviewSubtitle is not null) _player.SetSubtitleTrack(SelectedPreviewSubtitle.OneBasedIndex);
    }

    private void AppendLogLine(string line)
    {
        _dispatchToUi(() =>
        {
            _logBuffer.AppendLine(line);
            if (_logBuffer.Length > 16_000)
            {
                _logBuffer.Remove(0, _logBuffer.Length - 12_000);
            }

            FfmpegLogText = _logBuffer.ToString();
        });
    }

    private void RefreshSuggestedOutputPath()
    {
        if (_hasCustomOutputPath || _project.PrimarySource is null)
        {
            return;
        }

        string suggested = SceneReleaseNamer.BuildDefaultOutputPath(
            _project.PrimarySource.FilePath,
            _project.AdditionalSources.Select(a => a.Source.FilePath).ToList(),
            _project.PrimarySource,
            _project);

        SetAutoOutputPath(suggested, isCustom: false);
    }

    private void SetAutoOutputPath(string path, bool isCustom)
    {
        _suppressAutoOutputPathFlag = true;
        try
        {
            _hasCustomOutputPath = isCustom;
            OutputMkvPath = path;
        }
        finally
        {
            _suppressAutoOutputPathFlag = false;
        }
    }

    private static bool IsAutoGeneratedOutputName(string path) =>
        path.EndsWith(".dubbed.mkv", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith($"-{SceneReleaseNamer.DefaultReleaseGroup}.mkv", StringComparison.OrdinalIgnoreCase);

    private static string FormatTime(TimeSpan ts) =>
        ts < TimeSpan.Zero ? "00:00:00" : ts.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);

    private async Task OfferApplyDetectedLanguagesAsync(IReadOnlyList<WhisperDetectedTrackLanguage>? detected)
    {
        if (detected is null || detected.Count == 0 || ConfirmActionAsync is null)
        {
            return;
        }

        var applicable = new List<(WhisperDetectedTrackLanguage Detected, OutputTrackViewModel TrackVm)>();
        foreach (WhisperDetectedTrackLanguage item in detected)
        {
            OutputTrackViewModel? trackVm = OutputTracks.FirstOrDefault(t =>
                t.Config.SourceId == item.SourceId &&
                t.Config.SourceStreamIndex == item.StreamIndex &&
                LanguageCodeMapper.IsUndefined(t.OutputLanguage));
            if (trackVm is not null)
            {
                applicable.Add((item, trackVm));
            }
        }

        if (applicable.Count == 0)
        {
            return;
        }

        string lines = string.Join("\n", applicable.Select(a =>
            $"• {a.TrackVm.SourceLabel} ({a.Detected.TrackDisplayName}): \"{a.Detected.DetectedIso3}\" ({a.Detected.GermanDisplayName})"));

        bool confirmed = await ConfirmActionAsync(
            "Erkannte Sprache übernehmen?",
            $"Whisper hat für folgende bisher unbeschriftete Spur(en) die Sprache erkannt:\n\n{lines}\n\nSoll das Sprach-Tag in den Endvideo-Spuren entsprechend gesetzt werden?");

        if (!confirmed)
        {
            return;
        }

        foreach ((WhisperDetectedTrackLanguage d, OutputTrackViewModel trackVm) in applicable)
        {
            trackVm.OutputLanguage = d.DetectedIso3;
        }

        StatusText = "Erkannte Sprach-Tags in Endvideo-Spuren übernommen.";
    }

    public async Task InitializeOnStartupAsync(string? startupFilePath)
    {
        try
        {
            ToolEnvironmentInfo env = await ToolLocator.ProbeEnvironmentAsync();
            if (!env.IsReady)
            {
                if (OperatingSystem.IsWindows() && ConfirmActionAsync is not null)
                {
                    bool download = await ConfirmActionAsync(
                        "FFmpeg / FFprobe nicht gefunden",
                        $"AutoDubber benötigt ffmpeg und ffprobe für Vorschau, Auto-Sync und MKV-Export.\n\n" +
                        $"Soll das offizielle Windows-Paket (~90 MB, gyan.dev Release Essentials) jetzt automatisch nach\n" +
                        $"{ToolLocator.GetManagedToolsDirectory()}\nheruntergeladen werden?");

                    if (download)
                    {
                        var prog = new Progress<string>(msg => _dispatchToUi(() => StatusText = msg));
                        try
                        {
                            await FfmpegDownloadManager.DownloadAndInstallWindowsAsync(prog);
                            ToolEnvironmentInfo updated = await ToolLocator.ProbeEnvironmentAsync();
                            StatusText = updated.IsReady
                                ? $"FFmpeg eingerichtet ({updated.FfmpegVersion ?? "bereit"})."
                                : "FFmpeg-Download abgeschlossen, bitte PATH prüfen.";
                        }
                        catch (Exception ex)
                        {
                            StatusText = $"FFmpeg-Download fehlgeschlagen: {ex.Message}";
                            if (ShowAlertAsync is not null)
                            {
                                await ShowAlertAsync(
                                    "FFmpeg-Download fehlgeschlagen",
                                    $"Das Paket konnte nicht geladen werden:\n{ex.Message}\n\nAlternativ kannst du ffmpeg.exe und ffprobe.exe einfach in den Ordner neben AutoDubber.exe oder in deinen PATH legen.");
                            }
                        }
                    }
                    else
                    {
                        StatusText = "Hinweis: ffmpeg/ffprobe fehlt (PATH oder neben AutoDubber.exe ablegen).";
                    }
                }
                else if (!OperatingSystem.IsWindows() && ShowAlertAsync is not null)
                {
                    await ShowAlertAsync(
                        "FFmpeg / FFprobe nicht gefunden",
                        "Bitte installiere ffmpeg (inkl. ffprobe) über deinen Paketmanager (z. B. sudo apt install ffmpeg oder brew install ffmpeg) oder lege die Binaries neben die Anwendung.");
                }
            }
        }
        catch (Exception ex)
        {
            StatusText = $"Umgebungsprüfung fehlgeschlagen: {ex.Message}";
        }

        if (!string.IsNullOrWhiteSpace(startupFilePath) && File.Exists(startupFilePath))
        {
            if (startupFilePath.EndsWith(".autodubber.json", StringComparison.OrdinalIgnoreCase) ||
                startupFilePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                await LoadProjectAsync(startupFilePath);
            }
            else
            {
                await LoadPrimaryFileAsync(startupFilePath);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _waveformScrollTimer?.Stop();
        _wipeHoverTimer?.Stop();
        Batch.CancelBatchFromHost();
        _exportCts?.Cancel();
        _waveformCts?.Cancel();
        _waveformCts?.Dispose();
        await _previewCoordinator.DisposeAsync().ConfigureAwait(false);
    }
}

public sealed record WaveformSpanOption(double TotalSeconds, string Label)
{
    public override string ToString() => Label;
}

public sealed record WhisperModelOption(WhisperModelSize? Size, string Label)
{
    public override string ToString() => Label;
}

public sealed record VocalFilterOption(VocalSuppressionMode Mode, string Label)
{
    public override string ToString() => Label;
}

public sealed record FftModeOption(AutoSyncPrecision Precision, string Label)
{
    public override string ToString() => Label;
}

public sealed record VideoCompareModeOption(PreviewVideoCompareMode Mode, string Label)
{
    public override string ToString() => Label;
}
