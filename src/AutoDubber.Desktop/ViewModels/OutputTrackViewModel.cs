using System.Globalization;
using Avalonia.Media;
using AutoDubber.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AutoDubber.Desktop.ViewModels;

/// <summary>
/// ViewModel for a single selectable track in the output configuration list.
/// </summary>
public sealed partial class OutputTrackViewModel : ObservableObject
{
    private static readonly IBrush DefaultVolumeBrush = new SolidColorBrush(Color.Parse("#B4B8C4"));
    private static readonly IBrush ActiveVolumeBrush = new SolidColorBrush(Color.Parse("#8ED0FF"));

    private readonly Action<bool> _onConfigChanged;

    public OutputTrackViewModel(
        OutputTrackConfig config,
        MediaTrack sourceTrack,
        string sourceLabel,
        Action<bool> onConfigChanged)
    {
        Config = config ?? throw new ArgumentNullException(nameof(config));
        SourceTrack = sourceTrack ?? throw new ArgumentNullException(nameof(sourceTrack));
        SourceLabel = sourceLabel;
        _onConfigChanged = onConfigChanged ?? throw new ArgumentNullException(nameof(onConfigChanged));

        _isEnabled = config.IsEnabled;
        _outputLanguage = config.OutputLanguage ?? string.Empty;
        _outputTitle = config.OutputTitle ?? string.Empty;
        _isDefault = config.IsDefault;
        _isForced = config.IsForced;
        _volumePercent = Math.Round(Math.Clamp(config.VolumePercent, 0.0, 200.0));
    }

    public OutputTrackConfig Config { get; }
    public MediaTrack SourceTrack { get; }
    public string SourceLabel { get; }
    public bool IsAudioTrack => SourceTrack.Type == MediaTrackType.Audio;

    public string TypeLabel => SourceTrack.Type switch
    {
        MediaTrackType.Video => "Video",
        MediaTrackType.Audio => "Audio",
        MediaTrackType.Subtitle => "Untertitel",
        _ => SourceTrack.Type.ToString()
    };

    public string CodecDetails
    {
        get
        {
            string codec = SourceTrack.CodecName.ToUpperInvariant();
            return SourceTrack.Type switch
            {
                MediaTrackType.Video when SourceTrack.Width is > 0 && SourceTrack.Height is > 0 =>
                    SourceTrack.FrameRate is > 0
                        ? string.Create(CultureInfo.InvariantCulture, $"{codec} {SourceTrack.Width}x{SourceTrack.Height} ({SourceTrack.FrameRate:0.###} fps)")
                        : $"{codec} {SourceTrack.Width}x{SourceTrack.Height}",
                MediaTrackType.Audio =>
                    $"{codec} {FormatChannels(SourceTrack.Channels, SourceTrack.ChannelLayout)}" +
                    (SourceTrack.SampleRate is > 0 ? $" {SourceTrack.SampleRate / 1000.0:0.#}kHz" : string.Empty),
                _ => codec
            };
        }
    }

    [ObservableProperty]
    private bool _isEnabled;

    [ObservableProperty]
    private string _outputLanguage;

    [ObservableProperty]
    private string _outputTitle;

    [ObservableProperty]
    private bool _isDefault;

    [ObservableProperty]
    private bool _isForced;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VolumeDisplayText))]
    [NotifyPropertyChangedFor(nameof(VolumeDisplayBrush))]
    [NotifyPropertyChangedFor(nameof(IsVolumeNotDefault))]
    private double _volumePercent;

    public bool IsVolumeNotDefault => Math.Abs(VolumePercent - 100.0) >= 0.5;

    public string VolumeDisplayText => Config.HasActiveVolumeAdjustment
        ? string.Create(CultureInfo.InvariantCulture, $"{Math.Round(VolumePercent):0}%")
        : IsVolumeNotDefault
            ? string.Create(CultureInfo.InvariantCulture, $"{Math.Round(VolumePercent):0}%*")
            : "100%";

    public IBrush VolumeDisplayBrush => Config.HasActiveVolumeAdjustment ? ActiveVolumeBrush : DefaultVolumeBrush;

    [RelayCommand]
    private void ResetVolume() => VolumePercent = 100.0;

    partial void OnIsEnabledChanged(bool value)
    {
        Config.IsEnabled = value;
        _onConfigChanged(true);
    }

    partial void OnOutputLanguageChanged(string value)
    {
        Config.OutputLanguage = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        _onConfigChanged(false);
    }

    partial void OnOutputTitleChanged(string value)
    {
        Config.OutputTitle = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        _onConfigChanged(false);
    }

    partial void OnIsDefaultChanged(bool value)
    {
        Config.IsDefault = value;
        _onConfigChanged(true);
    }

    partial void OnIsForcedChanged(bool value)
    {
        Config.IsForced = value;
        _onConfigChanged(true);
    }

    partial void OnVolumePercentChanged(double value)
    {
        double clamped = Math.Clamp(value, 0.0, 200.0);
        bool wasAdjusted = Config.HasActiveVolumeAdjustment;
        double prevEffective = Config.VolumeGainFactor;

        Config.VolumePercent = clamped;
        bool nowAdjusted = Config.HasActiveVolumeAdjustment;
        double nowEffective = Config.VolumeGainFactor;

        if (wasAdjusted != nowAdjusted || (nowAdjusted && Math.Abs(prevEffective - nowEffective) >= 0.005))
        {
            _onConfigChanged(true);
        }
    }

    private static string FormatChannels(int? channels, string? layout)
    {
        if (!string.IsNullOrWhiteSpace(layout))
        {
            return layout;
        }

        return channels switch
        {
            1 => "1.0",
            2 => "2.0",
            6 => "5.1",
            8 => "7.1",
            > 0 => $"{channels}ch",
            _ => string.Empty
        };
    }
}

public sealed record PreviewTrackOption(int? OneBasedIndex, string Label, bool IsAbCompareOption = false)
{
    public override string ToString() => Label;
}
