using System.Collections.ObjectModel;
using System.Globalization;
using AutoDubber.Core.Models;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AutoDubber.Desktop.ViewModels;

/// <summary>
/// Repeating high-contrast palette mapping delay segments to matching colors in both the list and trackbar.
/// </summary>
public static class SegmentColorPalette
{
    private static readonly IBrush[] Brushes =
    [
        new SolidColorBrush(Color.Parse("#4FA8FF")), // Sky Blue
        new SolidColorBrush(Color.Parse("#FFA048")), // Amber Orange
        new SolidColorBrush(Color.Parse("#4FD18B")), // Emerald Green
        new SolidColorBrush(Color.Parse("#D97BFF")), // Violet Purple
        new SolidColorBrush(Color.Parse("#FF6B81")), // Coral Pink
        new SolidColorBrush(Color.Parse("#3ED8D8")), // Cyan Teal
        new SolidColorBrush(Color.Parse("#FFD454")), // Warm Gold
        new SolidColorBrush(Color.Parse("#9CB4FF"))  // Periwinkle Indigo
    ];

    public static IBrush GetBrush(int zeroBasedIndex) =>
        Brushes[((zeroBasedIndex % Brushes.Length) + Brushes.Length) % Brushes.Length];
}

/// <summary>
/// ViewModel representing either the base sync segment (from 00:00:00) or an explicit cut-point segment.
/// </summary>
public sealed partial class SyncSegmentItemViewModel : ObservableObject
{
    private double _masterStartMs;
    private readonly Action _onOffsetChanged;
    private bool _suppress;
    private int _segmentNumber = 1;
    private double? _masterEndMs;

    public SyncSegmentItemViewModel(double masterStartMs, double offsetMs, Action onOffsetChanged)
    {
        _masterStartMs = Math.Max(0.0, masterStartMs);
        IsBaseSegment = masterStartMs <= 0.0;
        _offsetMs = offsetMs;
        _onOffsetChanged = onOffsetChanged;
    }

    public bool IsBaseSegment { get; }

    public double MasterStartMs
    {
        get => _masterStartMs;
        internal set
        {
            double clean = Math.Max(0.0, value);
            if (Math.Abs(_masterStartMs - clean) > 0.001)
            {
                _masterStartMs = clean;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HeaderLabel));
                OnPropertyChanged(nameof(RangeText));
                OnPropertyChanged(nameof(DisplayText));
            }
        }
    }

    public int SegmentNumber
    {
        get => _segmentNumber;
        internal set
        {
            if (_segmentNumber != value)
            {
                _segmentNumber = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(RangeText));
                OnPropertyChanged(nameof(SegmentBrush));
            }
        }
    }

    public IBrush SegmentBrush => SegmentColorPalette.GetBrush(Math.Max(0, SegmentNumber - 1));

    public double? MasterEndMs
    {
        get => _masterEndMs;
        internal set
        {
            if (_masterEndMs != value)
            {
                _masterEndMs = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(RangeText));
            }
        }
    }

    public string HeaderLabel
    {
        get
        {
            TimeSpan ts = TimeSpan.FromMilliseconds(MasterStartMs);
            return $"Ab {FormatHms(ts, includeMs: !IsBaseSegment)}";
        }
    }

    public string RangeText
    {
        get
        {
            string startStr = FormatHms(TimeSpan.FromMilliseconds(MasterStartMs), includeMs: !IsBaseSegment);
            string endStr = MasterEndMs is { } endMs && endMs > MasterStartMs
                ? FormatHms(TimeSpan.FromMilliseconds(endMs), includeMs: true)
                : "Ende";
            return $"{SegmentNumber}. Ab {startStr} – {endStr}";
        }
    }

    public string DisplayText => string.Create(
        CultureInfo.InvariantCulture,
        $"{RangeText} · {(OffsetMs >= 0 ? "+" : string.Empty)}{OffsetMs:0.#} ms");

    [ObservableProperty]
    private double _offsetMs;

    partial void OnOffsetMsChanged(double value)
    {
        OnPropertyChanged(nameof(DisplayText));
        if (!_suppress)
        {
            _onOffsetChanged();
        }
    }

    internal void SetOffsetSilently(double offsetMs)
    {
        _suppress = true;
        try
        {
            OffsetMs = offsetMs;
        }
        finally
        {
            _suppress = false;
        }
    }

    private static string FormatHms(TimeSpan ts, bool includeMs = false)
    {
        if (ts <= TimeSpan.Zero)
        {
            return includeMs ? "00:00:00.000" : "00:00:00";
        }

        return ts.ToString(includeMs ? @"hh\:mm\:ss\.fff" : @"hh\:mm\:ss", CultureInfo.InvariantCulture);
    }
}

/// <summary>
/// ViewModel representing an additional media file and its synchronization parameters.
/// </summary>
public sealed partial class AdditionalSourceViewModel : ObservableObject
{
    private readonly Action<AdditionalSourceViewModel> _onSyncChanged;
    private bool _suppressNotification;

    public AdditionalSourceViewModel(
        AdditionalMediaSource model,
        int displayIndex,
        Action<AdditionalSourceViewModel> onSyncChanged)
    {
        Model = model ?? throw new ArgumentNullException(nameof(model));
        DisplayIndex = displayIndex;
        _onSyncChanged = onSyncChanged ?? throw new ArgumentNullException(nameof(onSyncChanged));

        _offsetMs = model.Sync.OffsetMs;
        _stretchFactor = model.Sync.StretchFactor;
        _preservePitch = model.Sync.StretchMode == StretchMode.PreservePitch;
        _fillGapsWithPrimaryAudio = model.Sync.FillGapsWithPrimaryAudio;
        RebuildSegments(model.Sync);
    }

    public AdditionalMediaSource Model { get; }
    public int DisplayIndex { get; }
    public Guid Id => Model.Source.Id;
    public string Badge => $"Zusatz {DisplayIndex}";
    public string FileName => Path.GetFileName(Model.Source.FilePath);
    public string FilePath => Model.Source.FilePath;

    public ObservableCollection<SyncSegmentItemViewModel> Segments { get; } = [];

    public event Action? SegmentsVisualChanged;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanMoveSelectedCut))]
    private SyncSegmentItemViewModel? _selectedSegment;

    public bool HasCutSegments => Segments.Count > 1;
    public bool CanMoveSelectedCut => SelectedSegment is { IsBaseSegment: false };

    public double ActiveOffsetMs
    {
        get => SelectedSegment?.OffsetMs ?? OffsetMs;
        set
        {
            double clean = double.IsFinite(value) ? value : 0.0;
            if (SelectedSegment is not null)
            {
                SelectedSegment.OffsetMs = clean;
            }
            else
            {
                OffsetMs = clean;
            }
            OnPropertyChanged();
        }
    }

    public string Summary
    {
        get
        {
            int audioCount = Model.Source.Tracks.Count(t => t.Type == MediaTrackType.Audio);
            int subCount = Model.Source.Tracks.Count(t => t.Type == MediaTrackType.Subtitle);
            double? fps = Model.Source.Tracks.FirstOrDefault(t => t.Type == MediaTrackType.Video)?.FrameRate;
            string fpsPart = fps is > 0 ? string.Create(CultureInfo.InvariantCulture, $"{fps:0.###} fps · ") : string.Empty;
            string durPart = Model.Source.Duration is { } d ? $"{d:hh\\:mm\\:ss} · " : string.Empty;
            return $"{fpsPart}{durPart}{audioCount} Audio, {subCount} Sub";
        }
    }

    [ObservableProperty]
    private double _offsetMs;

    [ObservableProperty]
    private double _stretchFactor = 1.0;

    [ObservableProperty]
    private bool _preservePitch;

    [ObservableProperty]
    private bool _fillGapsWithPrimaryAudio = true;

    private double? _masterDurationMs;

    partial void OnSelectedSegmentChanged(SyncSegmentItemViewModel? value)
    {
        OnPropertyChanged(nameof(ActiveOffsetMs));
        SegmentsVisualChanged?.Invoke();
    }

    partial void OnOffsetMsChanged(double value)
    {
        if (!_suppressNotification && Segments.Count > 0 && Math.Abs(Segments[0].OffsetMs - value) > 1e-6)
        {
            Segments[0].SetOffsetSilently(value);
        }

        OnPropertyChanged(nameof(ActiveOffsetMs));
        CommitSync();
        SegmentsVisualChanged?.Invoke();
    }

    partial void OnStretchFactorChanged(double value) => CommitSync();
    partial void OnPreservePitchChanged(bool value) => CommitSync();
    partial void OnFillGapsWithPrimaryAudioChanged(bool value) => CommitSync();

    public void ApplySyncSilently(SyncSettings sync)
    {
        _suppressNotification = true;
        try
        {
            RebuildSegments(sync);
            OffsetMs = sync.OffsetMs;
            StretchFactor = sync.StretchFactor;
            PreservePitch = sync.StretchMode == StretchMode.PreservePitch;
            FillGapsWithPrimaryAudio = sync.FillGapsWithPrimaryAudio;
            Model.Sync = sync;
            OnPropertyChanged(nameof(ActiveOffsetMs));
            SegmentsVisualChanged?.Invoke();
        }
        finally
        {
            _suppressNotification = false;
        }
    }

    public void EnsureModelSynced() => CommitSync(notifyListeners: false);

    public SyncSegmentItemViewModel AddCutPoint(double masterStartMs)
    {
        double cleanStartMs = Math.Max(500.0, Math.Round(masterStartMs));
        SyncSegmentItemViewModel? existing = Segments.FirstOrDefault(s => Math.Abs(s.MasterStartMs - cleanStartMs) <= 250.0);
        if (existing is not null)
        {
            SelectedSegment = existing;
            return existing;
        }

        double currentEffectiveOffset = Model.Sync.GetEffectiveOffsetMsAt(TimeSpan.FromMilliseconds(cleanStartMs));
        var item = new SyncSegmentItemViewModel(cleanStartMs, currentEffectiveOffset, OnSegmentItemOffsetChanged);

        int insertIdx = 1;
        while (insertIdx < Segments.Count && Segments[insertIdx].MasterStartMs < cleanStartMs)
        {
            insertIdx++;
        }

        Segments.Insert(insertIdx, item);
        SelectedSegment = item;
        RefreshSegmentBounds();
        OnPropertyChanged(nameof(HasCutSegments));
        CommitSync();
        SegmentsVisualChanged?.Invoke();
        return item;
    }

    public bool RemoveCutPoint(SyncSegmentItemViewModel? item)
    {
        if (item is null || item.IsBaseSegment || !Segments.Contains(item))
        {
            return false;
        }

        int idx = Segments.IndexOf(item);
        Segments.RemoveAt(idx);
        if (ReferenceEquals(SelectedSegment, item))
        {
            SelectedSegment = Segments.ElementAtOrDefault(Math.Max(0, idx - 1)) ?? Segments.FirstOrDefault();
        }

        RefreshSegmentBounds();
        OnPropertyChanged(nameof(HasCutSegments));
        CommitSync();
        SegmentsVisualChanged?.Invoke();
        return true;
    }

    public void UpdateMasterDuration(TimeSpan? masterDuration)
    {
        _masterDurationMs = masterDuration is { } d && d > TimeSpan.Zero ? d.TotalMilliseconds : null;
        RefreshSegmentBounds();
        SegmentsVisualChanged?.Invoke();
    }

    public void NudgeActiveOffset(double deltaMs)
    {
        ActiveOffsetMs = Math.Round(ActiveOffsetMs + deltaMs, 3);
    }

    public bool NudgeSelectedCutStart(double deltaMs) =>
        SelectedSegment is { IsBaseSegment: false } seg && MoveCutPoint(seg, seg.MasterStartMs + deltaMs);

    public bool MoveCutPoint(SyncSegmentItemViewModel? item, double targetMasterStartMs)
    {
        if (item is null || item.IsBaseSegment || !double.IsFinite(targetMasterStartMs))
        {
            return false;
        }

        int idx = Segments.IndexOf(item);
        if (idx <= 0)
        {
            return false;
        }

        const double minGapMs = 50.0;
        double minMs = Math.Max(minGapMs, Segments[idx - 1].MasterStartMs + minGapMs);
        double maxMs = idx + 1 < Segments.Count
            ? Math.Max(minMs, Segments[idx + 1].MasterStartMs - minGapMs)
            : (_masterDurationMs is { } dur && dur > minMs + minGapMs ? dur - minGapMs : double.MaxValue);

        double clamped = Math.Round(Math.Clamp(targetMasterStartMs, minMs, maxMs));
        if (Math.Abs(clamped - item.MasterStartMs) < 0.5)
        {
            return false;
        }

        item.MasterStartMs = clamped;
        RefreshSegmentBounds();
        CommitSync();
        SegmentsVisualChanged?.Invoke();
        return true;
    }

    private void RebuildSegments(SyncSettings sync)
    {
        double previousSelectionStart = SelectedSegment?.MasterStartMs ?? 0.0;
        Segments.Clear();
        Segments.Add(new SyncSegmentItemViewModel(0.0, sync.OffsetMs, OnSegmentItemOffsetChanged));

        if (sync.CutPoints is { Count: > 0 } cuts)
        {
            foreach (SyncCutPoint cut in cuts.Where(c => c.MasterStartMs > 0).OrderBy(c => c.MasterStartMs))
            {
                Segments.Add(new SyncSegmentItemViewModel(cut.MasterStartMs, cut.OffsetMs, OnSegmentItemOffsetChanged));
            }
        }

        RefreshSegmentBounds();
        SelectedSegment = Segments.FirstOrDefault(s => Math.Abs(s.MasterStartMs - previousSelectionStart) < 100.0)
            ?? Segments.FirstOrDefault();
        OnPropertyChanged(nameof(HasCutSegments));
    }

    private void RefreshSegmentBounds()
    {
        for (int i = 0; i < Segments.Count; i++)
        {
            Segments[i].SegmentNumber = i + 1;
            Segments[i].MasterEndMs = i + 1 < Segments.Count
                ? Segments[i + 1].MasterStartMs
                : _masterDurationMs;
        }
    }

    private void OnSegmentItemOffsetChanged()
    {
        if (Segments.Count > 0 && ReferenceEquals(SelectedSegment, Segments[0]) && Math.Abs(OffsetMs - Segments[0].OffsetMs) > 1e-6)
        {
            _suppressNotification = true;
            try
            {
                OffsetMs = Segments[0].OffsetMs;
            }
            finally
            {
                _suppressNotification = false;
            }
        }

        OnPropertyChanged(nameof(ActiveOffsetMs));
        CommitSync();
        SegmentsVisualChanged?.Invoke();
    }

    private void CommitSync(bool notifyListeners = true)
    {
        if (_suppressNotification && notifyListeners)
        {
            return;
        }

        double validStretch = StretchFactor > 0 && double.IsFinite(StretchFactor) ? StretchFactor : 1.0;
        double validBaseOffset = Segments.Count > 0 && double.IsFinite(Segments[0].OffsetMs)
            ? Segments[0].OffsetMs
            : (double.IsFinite(OffsetMs) ? OffsetMs : 0.0);

        List<SyncCutPoint>? cuts = Segments.Count > 1
            ? Segments.Skip(1)
                .Where(s => s.MasterStartMs > 0 && double.IsFinite(s.OffsetMs))
                .OrderBy(s => s.MasterStartMs)
                .Select(s => new SyncCutPoint(s.MasterStartMs, s.OffsetMs))
                .ToList()
            : null;

        Model.Sync = new SyncSettings(
            OffsetMs: validBaseOffset,
            StretchFactor: validStretch,
            StretchMode: PreservePitch ? StretchMode.PreservePitch : StretchMode.SpeedAndPitch,
            CutPoints: cuts is { Count: > 0 } ? cuts : null,
            FillGapsWithPrimaryAudio: FillGapsWithPrimaryAudio);

        if (notifyListeners && !_suppressNotification)
        {
            _onSyncChanged(this);
        }
    }
}
