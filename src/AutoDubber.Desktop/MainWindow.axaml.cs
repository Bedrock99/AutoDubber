using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AutoDubber.Desktop.ViewModels;

namespace AutoDubber.Desktop;

public partial class MainWindow : Window
{
    private readonly MainWindowViewModel _viewModel = new();
    private readonly string? _startupFilePath;

    public MainWindow() : this(null)
    {
    }

    public MainWindow(string? startupFilePath)
    {
        _startupFilePath = startupFilePath;
        InitializeComponent();
        DataContext = _viewModel;
        _viewModel.ConfirmActionAsync = ShowConfirmDialogAsync;
        _viewModel.ShowAlertAsync = ShowAlertDialogAsync;

        VideoView.PlayerReady += player => _viewModel.AttachPlayer(player);
        VideoView.PlayerUnavailable += msg => _viewModel.ReportPlayerUnavailable(msg);
        _viewModel.ProbeVideoHoverNormalizedX = () => VideoView.TryGetHoveredNormalizedX(out double x) ? x : null;

        TimelineSlider.AddHandler(PointerPressedEvent, OnTimelinePointerPressed, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        TimelineSlider.AddHandler(PointerReleasedEvent, OnTimelinePointerReleased, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);

        PrimaryDropZone.AddHandler(DragDrop.DragOverEvent, OnFileDragOver);
        PrimaryDropZone.AddHandler(DragDrop.DropEvent, OnPrimaryDrop);

        AdditionalDropZone.AddHandler(DragDrop.DragOverEvent, OnFileDragOver);
        AdditionalDropZone.AddHandler(DragDrop.DropEvent, OnAdditionalDrop);

        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);

        _viewModel.Batch.PropertyChanged += OnBatchViewModelPropertyChanged;
        Opened += OnWindowOpened;
    }

    private async void OnWindowOpened(object? sender, EventArgs e)
    {
        Opened -= OnWindowOpened;
        await _viewModel.InitializeOnStartupAsync(_startupFilePath);
    }

    private void OnBatchViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(BatchQueueViewModel.BatchLogText))
        {
            Dispatcher.UIThread.Post(() =>
            {
                BatchLogTextBox.CaretIndex = BatchLogTextBox.Text?.Length ?? 0;
                BatchLogTextBox.GetVisualDescendants()
                    .OfType<ScrollViewer>()
                    .FirstOrDefault()
                    ?.ScrollToEnd();
            }, DispatcherPriority.Background);
        }
    }

    private async void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.S && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            e.Handled = true;
            await SaveProjectOrPromptAsync();
        }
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
        if (!_viewModel.IsEditorIdle) return;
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
        if (!_viewModel.IsEditorIdle) return;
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
        string? startDir = !string.IsNullOrWhiteSpace(_viewModel.OutputMkvPath)
            ? Path.GetDirectoryName(_viewModel.OutputMkvPath)
            : _viewModel.PrimarySourceDirectory;
        IStorageFolder? startFolder = await TryGetStorageFolderAsync(startDir);

        IStorageFile? file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Ziel-MKV festlegen",
            DefaultExtension = "mkv",
            SuggestedStartLocation = startFolder,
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

    private async void OnSaveProjectClick(object? sender, RoutedEventArgs e) =>
        await SaveProjectOrPromptAsync();

    private async void OnSaveProjectAsClick(object? sender, RoutedEventArgs e) =>
        await SaveProjectAsAsync();

    private async Task SaveProjectOrPromptAsync()
    {
        if (!string.IsNullOrWhiteSpace(_viewModel.CurrentProjectPath))
        {
            await _viewModel.SaveProjectAsync(_viewModel.CurrentProjectPath);
            return;
        }

        await SaveProjectAsAsync();
    }

    private async Task SaveProjectAsAsync()
    {
        string suggestedName = !string.IsNullOrWhiteSpace(_viewModel.CurrentProjectPath)
            ? Path.GetFileName(_viewModel.CurrentProjectPath)
            : _viewModel.DefaultProjectFileName;

        IStorageFolder? startFolder = await TryGetStorageFolderAsync(_viewModel.PrimarySourceDirectory);

        IStorageFile? file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "AutoDubber-Projekt speichern unter",
            DefaultExtension = "autodubber.json",
            SuggestedStartLocation = startFolder,
            SuggestedFileName = suggestedName,
            FileTypeChoices = [new FilePickerFileType("AutoDubber Project") { Patterns = ["*.autodubber.json", "*.json"] }]
        });

        string? path = file?.TryGetLocalPath();
        if (path is not null)
        {
            await _viewModel.SaveProjectAsync(path);
        }
    }

    private async Task<IStorageFolder?> TryGetStorageFolderAsync(string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            return null;
        }

        try
        {
            return await StorageProvider.TryGetFolderFromPathAsync(directoryPath);
        }
        catch
        {
            return null;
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

    private async void OnScanSeasonFolderClick(object? sender, RoutedEventArgs e)
    {
        IReadOnlyList<IStorageFolder> folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Serien- oder Staffel-Ordner zum Scannen wählen",
            AllowMultiple = false
        });

        string? path = folders.FirstOrDefault()?.TryGetLocalPath();
        if (path is not null)
        {
            await _viewModel.Batch.ScanSeasonDirectoryAsync(path);
        }
    }

    private async void OnPairTwoFoldersClick(object? sender, RoutedEventArgs e)
    {
        IReadOnlyList<IStorageFolder> primFolders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "1/2: Hauptdateien-Ordner wählen",
            AllowMultiple = false
        });
        string? primPath = primFolders.FirstOrDefault()?.TryGetLocalPath();
        if (primPath is null) return;

        IReadOnlyList<IStorageFolder> addFolders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "2/2: Zusatzdateien-Ordner (Dub/Untertitel) wählen",
            AllowMultiple = false
        });
        string? addPath = addFolders.FirstOrDefault()?.TryGetLocalPath();
        if (addPath is not null)
        {
            await _viewModel.Batch.PairTwoDirectoriesAsync(primPath, addPath);
        }
    }

    private async void OnBrowseBatchOutputFolderClick(object? sender, RoutedEventArgs e)
    {
        IReadOnlyList<IStorageFolder> folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Ziel-Ausgabeordner für Batch-MKVs wählen",
            AllowMultiple = false
        });

        string? path = folders.FirstOrDefault()?.TryGetLocalPath();
        if (path is not null)
        {
            _viewModel.Batch.OutputDirectory = path;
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

    private async Task<bool> ShowConfirmDialogAsync(string title, string message)
    {
        var tcs = new TaskCompletionSource<bool>();
        var yesBtn = new Button { Content = "Ja, übernehmen", Padding = new Thickness(12, 6) };
        var noBtn = new Button { Content = "Nein", Padding = new Thickness(12, 6) };

        var dialog = new Window
        {
            Title = title,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new SolidColorBrush(Color.Parse("#1E1F24")),
            Content = new StackPanel
            {
                Margin = new Thickness(16),
                Spacing = 14,
                Children =
                {
                    new TextBlock
                    {
                        Text = message,
                        TextWrapping = TextWrapping.Wrap,
                        FontSize = 13,
                        Foreground = Brushes.White
                    },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { noBtn, yesBtn }
                    }
                }
            }
        };

        yesBtn.Click += (_, _) => { tcs.TrySetResult(true); dialog.Close(); };
        noBtn.Click += (_, _) => { tcs.TrySetResult(false); dialog.Close(); };
        dialog.Closed += (_, _) => tcs.TrySetResult(false);

        await dialog.ShowDialog(this);
        return await tcs.Task;
    }

    private async Task ShowAlertDialogAsync(string title, string message)
    {
        var okBtn = new Button { Content = "OK", Padding = new Thickness(16, 6), HorizontalAlignment = HorizontalAlignment.Right };

        var dialog = new Window
        {
            Title = title,
            Width = 520,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new SolidColorBrush(Color.Parse("#1E1F24")),
            Content = new StackPanel
            {
                Margin = new Thickness(16),
                Spacing = 14,
                Children =
                {
                    new TextBlock
                    {
                        Text = message,
                        TextWrapping = TextWrapping.Wrap,
                        FontSize = 13,
                        Foreground = Brushes.White
                    },
                    okBtn
                }
            }
        };

        okBtn.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(this);
    }
}
