using System.Globalization;
using AutoDubber.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AutoDubber.Desktop.ViewModels;

/// <summary>
/// ViewModel for a single selectable track in the output configuration list.
/// </summary>
public sealed partial class OutputTrackViewModel : ObservableObject
{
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
    }

    public OutputTrackConfig Config { get; }
    public MediaTrack SourceTrack { get; }
    public string SourceLabel { get; }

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
