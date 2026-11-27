using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using AutoDubber.Core.Execution;
using AutoDubber.Core.Inspection;
using AutoDubber.Core.Models;
using AutoDubber.Core.Pipeline;
using AutoDubber.Core.Sync;
using AutoDubber.Desktop.Player;

namespace AutoDubber.Desktop;

public partial class MainWindow : Window
{
    private readonly PreviewCoordinator _previewCoordinator = new();
    private readonly DubProject _project = new();

    private AdditionalMediaSource? _additionalSource;
    private TimeSpan _currentMasterPosition = TimeSpan.Zero;
    private TimeSpan _previewBaseSeek = TimeSpan.Zero;
    private bool _isUpdatingUi;
    private bool _isClosing;

    public MainWindow()
    {
        InitializeComponent();

        VideoView.PlayerReady += OnPlayerReady;
        VideoView.PlayerUnavailable += OnPlayerUnavailable;
        _previewCoordinator.SessionStarted += OnPreviewSessionStarted;
        _previewCoordinator.SessionFailed += OnPreviewSessionFailed;
    }

    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        _isClosing = true;
        await _previewCoordinator.DisposeAsync();
        base.OnClosing(e);
    }

    private void OnPlayerReady(LibMpvPlayer player)
    {
        player.PositionChanged += pos =>
        {
            if (_isClosing) return;
            TimeSpan master = _previewBaseSeek + pos;
            _currentMasterPosition = master;
            Dispatcher.UIThread.Post(() => UpdatePositionDisplay(master));
        };

        player.PauseChanged += paused =>
        {
            if (_isClosing) return;
            Dispatcher.UIThread.Post(() =>
                PlayPauseButton.Content = paused ? "Play" : "Pause");
        };

        player.FileLoaded += () =>
        {
            if (_isClosing) return;
            Dispatcher.UIThread.Post(() =>
            {
                ApplySelectedTracksToPlayer();
                StatusText.Text = "Live-Vorschau aktiv (Single Pipeline)";
            });
        };

        Dispatcher.UIThread.Post(() =>
        {
            PlayerErrorBanner.IsVisible = false;
            StatusText.Text = "libmpv bereit";
        });
    }

    private void OnPlayerUnavailable(string message)
    {
        Dispatcher.UIThread.Post(() =>
        {
            PlayerErrorBanner.Text = message;
            PlayerErrorBanner.IsVisible = true;
            StatusText.Text = "libmpv nicht verfügbar";
        });
    }

    private void OnPreviewSessionStarted(PreviewStreamSession session)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _previewBaseSeek = session.StartTime;
            _currentMasterPosition = session.StartTime;
            PopulateTrackSelectors(session.Spec.OutputStreams);

            if (VideoView.Player is { } player)
            {
                player.LoadUrl(session.StreamUrl);
                player.Play();
            }
        });
    }

    private void OnPreviewSessionFailed(Exception ex)
    {
        Dispatcher.UIThread.Post(() => StatusText.Text = $"Vorschau-Fehler: {ex.Message}");
    }

    private async void OnSelectPrimaryClick(object? sender, RoutedEventArgs e)
    {
        string? path = await PickMediaFileAsync("Hauptvideodatei auswählen");
        if (path is null) return;

        try
        {
            StatusText.Text = "Analysiere Hauptdatei...";
            var inspector = new FFprobeInspector();
            MediaSource source = await inspector.InspectAsync(path, isPrimary: true);
            _project.SetPrimarySource(source);

            PrimaryPathText.Text = Path.GetFileName(path);
            double totalSec = source.Duration?.TotalSeconds ?? 0;
            TimelineSlider.Maximum = totalSec > 0 ? totalSec : 100;
            TotalTimeText.Text = FormatTime(source.Duration ?? TimeSpan.Zero);

            await StartPreviewAtAsync(TimeSpan.Zero);
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Fehler: {ex.Message}";
        }
    }

    private async void OnSelectAdditionalClick(object? sender, RoutedEventArgs e)
    {
        string? path = await PickMediaFileAsync("Zusatzdatei (Audio/Untertitel) auswählen");
        if (path is null) return;

        try
        {
            StatusText.Text = "Analysiere Zusatzdatei...";
            var inspector = new FFprobeInspector();
            MediaSource source = await inspector.InspectAsync(path, isPrimary: false);

            SyncSettings sync = ReadSyncSettingsFromUi();
            _additionalSource = _project.AddAdditionalSource(source, sync);
            AdditionalPathText.Text = Path.GetFileName(path);

            if (_project.PrimarySource is not null)
            {
                await StartPreviewAtAsync(_currentMasterPosition);
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Fehler: {ex.Message}";
        }
    }

    private void OnNudgeOffsetMinus100(object? sender, RoutedEventArgs e) => NudgeOffset(-100);
    private void OnNudgeOffsetPlus100(object? sender, RoutedEventArgs e) => NudgeOffset(100);

    private void OnPresetPalToNtscClick(object? sender, RoutedEventArgs e)
    {
        StretchBox.Text = SyncMath.Pal25ToNtsc23976Factor.ToString("0.######", CultureInfo.InvariantCulture);
        RequestDebouncedReload();
    }

    private void OnApplySyncClick(object? sender, RoutedEventArgs e) => RequestDebouncedReload(immediate: true);

    private void OnSyncInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            RequestDebouncedReload(immediate: true);
        }
    }

    private void OnPlayPauseClick(object? sender, RoutedEventArgs e) => VideoView.Player?.TogglePause();
    private void OnFrameBackClick(object? sender, RoutedEventArgs e) => VideoView.Player?.FrameStepBackward();
    private void OnFrameForwardClick(object? sender, RoutedEventArgs e) => VideoView.Player?.FrameStepForward();

    private async void OnTimelinePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_project.PrimarySource is null) return;
        TimeSpan target = TimeSpan.FromSeconds(TimelineSlider.Value);
        await StartPreviewAtAsync(target);
    }

    private void OnAudioTrackSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingUi || VideoView.Player is null) return;
        if (AudioTrackCombo.SelectedItem is TrackOption option)
        {
            VideoView.Player.SetAudioTrack(option.OneBasedIndex);
        }
    }

    private void OnSubtitleTrackSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingUi || VideoView.Player is null) return;
        if (SubtitleTrackCombo.SelectedItem is TrackOption option)
        {
            VideoView.Player.SetSubtitleTrack(option.OneBasedIndex);
        }
    }

    private void NudgeOffset(double deltaMs)
    {
        double current = ParseDouble(OffsetBox.Text, 0);
        OffsetBox.Text = (current + deltaMs).ToString("0.##", CultureInfo.InvariantCulture);
        RequestDebouncedReload();
    }

    private void RequestDebouncedReload(bool immediate = false)
    {
        if (_additionalSource is not null)
        {
            _additionalSource.Sync = ReadSyncSettingsFromUi();
        }

        if (_project.PrimarySource is null) return;

        StatusText.Text = "Aktualisiere Vorschau...";
        _previewCoordinator.RequestDebouncedReload(
            _project,
            _currentMasterPosition,
            immediate ? TimeSpan.Zero : TimeSpan.FromMilliseconds(250));
    }

    private async Task StartPreviewAtAsync(TimeSpan masterPosition)
    {
        if (_project.PrimarySource is null) return;
        StatusText.Text = $"Starte Vorschau bei {FormatTime(masterPosition)}...";
        await _previewCoordinator.StartOrSeekAsync(_project, masterPosition);
    }

    private SyncSettings ReadSyncSettingsFromUi()
    {
        double offsetMs = ParseDouble(OffsetBox.Text, 0.0);
        double stretch = ParseDouble(StretchBox.Text, 1.0);
        if (stretch <= 0 || !double.IsFinite(stretch))
        {
            stretch = 1.0;
        }

        return new SyncSettings(offsetMs, stretch, StretchMode.SpeedAndPitch);
    }

    private void PopulateTrackSelectors(IReadOnlyList<OutputStreamPlan> streams)
    {
        _isUpdatingUi = true;
        try
        {
            int? prevAudio = (AudioTrackCombo.SelectedItem as TrackOption)?.OneBasedIndex;
            int? prevSub = (SubtitleTrackCombo.SelectedItem as TrackOption)?.OneBasedIndex;

            var audioItems = new List<TrackOption> { new(null, "Aus (Stumm)") };
            var subItems = new List<TrackOption> { new(null, "Aus (Keine Untertitel)") };

            int audioIndex = 1;
            int subIndex = 1;

            foreach (OutputStreamPlan plan in streams)
            {
                string lang = string.IsNullOrWhiteSpace(plan.Config.OutputLanguage) ? "und" : plan.Config.OutputLanguage;
                string title = string.IsNullOrWhiteSpace(plan.Config.OutputTitle) ? plan.SourceTrack.CodecName : plan.Config.OutputTitle;

                if (plan.SourceTrack.Type == MediaTrackType.Audio)
                {
                    audioItems.Add(new TrackOption(audioIndex, $"#{audioIndex} [{lang}] {title}"));
                    audioIndex++;
                }
                else if (plan.SourceTrack.Type == MediaTrackType.Subtitle)
                {
                    subItems.Add(new TrackOption(subIndex, $"#{subIndex} [{lang}] {title}"));
                    subIndex++;
                }
            }

            AudioTrackCombo.ItemsSource = audioItems;
            SubtitleTrackCombo.ItemsSource = subItems;

            AudioTrackCombo.SelectedItem = audioItems.FirstOrDefault(x => x.OneBasedIndex == prevAudio)
                ?? (audioItems.Count > 1 ? audioItems[1] : audioItems[0]);

            SubtitleTrackCombo.SelectedItem = subItems.FirstOrDefault(x => x.OneBasedIndex == prevSub)
                ?? subItems[0];
        }
        finally
        {
            _isUpdatingUi = false;
        }
    }

    private void ApplySelectedTracksToPlayer()
    {
        if (VideoView.Player is not { } player) return;

        if (AudioTrackCombo.SelectedItem is TrackOption audio)
        {
            player.SetAudioTrack(audio.OneBasedIndex);
        }

        if (SubtitleTrackCombo.SelectedItem is TrackOption sub)
        {
            player.SetSubtitleTrack(sub.OneBasedIndex);
        }
    }

    private void UpdatePositionDisplay(TimeSpan master)
    {
        CurrentTimeText.Text = FormatTime(master);
        if (TimelineSlider.Maximum > 0)
        {
            TimelineSlider.Value = Math.Clamp(master.TotalSeconds, 0, TimelineSlider.Maximum);
        }
    }

    private async Task<string?> PickMediaFileAsync(string title)
    {
        IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false
        });

        return files.FirstOrDefault()?.TryGetLocalPath();
    }

    private static double ParseDouble(string? raw, double fallback) =>
        double.TryParse(raw?.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double val)
            ? val
            : fallback;

    private static string FormatTime(TimeSpan ts) =>
        ts < TimeSpan.Zero ? "00:00:00" : ts.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);

    private sealed record TrackOption(int? OneBasedIndex, string Label)
    {
        public override string ToString() => Label;
    }
}
