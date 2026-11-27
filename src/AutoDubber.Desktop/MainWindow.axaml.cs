using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using AutoDubber.Desktop.ViewModels;

namespace AutoDubber.Desktop;

public partial class MainWindow : Window
{
    private readonly MainWindowViewModel _viewModel = new();

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _viewModel;

        VideoView.PlayerReady += player => _viewModel.AttachPlayer(player);
        VideoView.PlayerUnavailable += msg => _viewModel.ReportPlayerUnavailable(msg);

        TimelineSlider.AddHandler(PointerPressedEvent, OnTimelinePointerPressed, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        TimelineSlider.AddHandler(PointerReleasedEvent, OnTimelinePointerReleased, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);

        PrimaryDropZone.AddHandler(DragDrop.DragOverEvent, OnFileDragOver);
        PrimaryDropZone.AddHandler(DragDrop.DropEvent, OnPrimaryDrop);

        AdditionalDropZone.AddHandler(DragDrop.DragOverEvent, OnFileDragOver);
        AdditionalDropZone.AddHandler(DragDrop.DropEvent, OnAdditionalDrop);
    }

    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        await _viewModel.DisposeAsync();
        base.OnClosing(e);
    }

    private void OnTimelinePointerPressed(object? sender, PointerPressedEventArgs e) =>
        _viewModel.BeginTimelineDrag();

    private async void OnTimelinePointerReleased(object? sender, PointerReleasedEventArgs e) =>
        await _viewModel.CommitTimelineSeekAsync(TimelineSlider.Value);

    private static void OnFileDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.Contains(DataFormat.File)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnPrimaryDrop(object? sender, DragEventArgs e)
    {
        string[] paths = ExtractFilePaths(e);
        if (paths.Length == 0) return;

        await _viewModel.LoadPrimaryFileAsync(paths[0]);
        if (paths.Length > 1)
        {
            await _viewModel.AddAdditionalFilesAsync(paths.Skip(1));
        }
    }

    private async void OnAdditionalDrop(object? sender, DragEventArgs e)
    {
        string[] paths = ExtractFilePaths(e);
        if (paths.Length == 0) return;

        await _viewModel.AddAdditionalFilesAsync(paths);
    }

    private async void OnSelectPrimaryClick(object? sender, RoutedEventArgs e)
    {
        IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Hauptvideodatei auswählen",
            AllowMultiple = false
        });

        string? path = files.FirstOrDefault()?.TryGetLocalPath();
        if (path is not null)
        {
            await _viewModel.LoadPrimaryFileAsync(path);
        }
    }

    private async void OnAddAdditionalClick(object? sender, RoutedEventArgs e)
    {
        IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Zusatzdatei(en) auswählen",
            AllowMultiple = true
        });

        List<string> paths = files
            .Select(f => f.TryGetLocalPath())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Cast<string>()
            .ToList();

        if (paths.Count > 0)
        {
            await _viewModel.AddAdditionalFilesAsync(paths);
        }
    }

    private async void OnBrowseOutputClick(object? sender, RoutedEventArgs e)
    {
        IStorageFile? file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Ziel-MKV festlegen",
            DefaultExtension = "mkv",
            SuggestedFileName = string.IsNullOrWhiteSpace(_viewModel.OutputMkvPath)
                ? "output.mkv"
                : Path.GetFileName(_viewModel.OutputMkvPath),
            FileTypeChoices = [new FilePickerFileType("Matroska Video") { Patterns = ["*.mkv"] }]
        });

        string? path = file?.TryGetLocalPath();
        if (path is not null)
        {
            _viewModel.OutputMkvPath = path;
        }
    }

    private async void OnSaveProjectClick(object? sender, RoutedEventArgs e)
    {
        IStorageFile? file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "AutoDubber-Projekt speichern",
            DefaultExtension = "autodubber.json",
            SuggestedFileName = "project.autodubber.json",
            FileTypeChoices = [new FilePickerFileType("AutoDubber Project") { Patterns = ["*.autodubber.json", "*.json"] }]
        });

        string? path = file?.TryGetLocalPath();
        if (path is not null)
        {
            await _viewModel.SaveProjectAsync(path);
        }
    }

    private async void OnOpenProjectClick(object? sender, RoutedEventArgs e)
    {
        IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "AutoDubber-Projekt öffnen",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("AutoDubber Project") { Patterns = ["*.autodubber.json", "*.json"] }]
        });

        string? path = files.FirstOrDefault()?.TryGetLocalPath();
        if (path is not null)
        {
            await _viewModel.LoadProjectAsync(path);
        }
    }

    private static string[] ExtractFilePaths(DragEventArgs e)
    {
        IStorageItem?[]? items = e.DataTransfer.TryGetFiles();
        if (items is null)
        {
            return [];
        }

        return items
            .Select(item => item?.TryGetLocalPath())
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Cast<string>()
            .ToArray();
    }
}
