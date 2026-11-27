using System.Globalization;
using AutoDubber.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AutoDubber.Desktop.ViewModels;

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
    }

    public AdditionalMediaSource Model { get; }
    public int DisplayIndex { get; }
    public Guid Id => Model.Source.Id;
    public string Badge => $"Zusatz {DisplayIndex}";
    public string FileName => Path.GetFileName(Model.Source.FilePath);
    public string FilePath => Model.Source.FilePath;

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
    private string _calMaster1 = "00:01:00.000";

    [ObservableProperty]
    private string _calSource1 = "00:01:00.000";

    [ObservableProperty]
    private string _calMaster2 = "00:40:00.000";

    [ObservableProperty]
    private string _calSource2 = "00:40:00.000";

    partial void OnOffsetMsChanged(double value) => CommitSync();
    partial void OnStretchFactorChanged(double value) => CommitSync();
    partial void OnPreservePitchChanged(bool value) => CommitSync();

    public void ApplySyncSilently(SyncSettings sync)
    {
        _suppressNotification = true;
        try
        {
            Model.Sync = sync;
            OffsetMs = sync.OffsetMs;
            StretchFactor = sync.StretchFactor;
            PreservePitch = sync.StretchMode == StretchMode.PreservePitch;
        }
        finally
        {
            _suppressNotification = false;
        }
    }

    private void CommitSync()
    {
        double validStretch = StretchFactor > 0 && double.IsFinite(StretchFactor) ? StretchFactor : 1.0;
        double validOffset = double.IsFinite(OffsetMs) ? OffsetMs : 0.0;

        Model.Sync = new SyncSettings(
            OffsetMs: validOffset,
            StretchFactor: validStretch,
            StretchMode: PreservePitch ? StretchMode.PreservePitch : StretchMode.SpeedAndPitch);

        if (!_suppressNotification)
        {
            _onSyncChanged(this);
        }
    }
}
