using System.Collections.ObjectModel;
using System.Text;
using AutoDubber.Core.Batch;
using AutoDubber.Core.Inspection;
using AutoDubber.Core.Models;
using AutoDubber.Core.Pipeline;
using AutoDubber.Core.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AutoDubber.Desktop.ViewModels;

public sealed partial class BatchQueueItemViewModel : ObservableObject
{
    private bool _suppressCustomFlag;

    public BatchQueueItemViewModel(BatchQueueItem model)
    {
        Model = model ?? throw new ArgumentNullException(nameof(model));
        _isSelected = model.IsSelected;
        _outputMkvPath = model.OutputMkvPath;
        _statusDetail = model.StatusDetail;
        _progressPercent = model.ProgressPercent;
        _syncSummary = model.SyncSummary ?? "–";
    }

    public BatchQueueItem Model { get; }
    public string DisplayName => Model.DisplayName;
    public string PrimaryFileName => Path.GetFileName(Model.PrimaryFilePath);
    public string AdditionalFilesSummary => Model.AdditionalFilePaths.Count == 0
        ? "Keine Zusatzdatei"
        : string.Join(", ", Model.AdditionalFilePaths.Select(Path.GetFileName));

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private string _outputMkvPath;

    [ObservableProperty]
    private string _statusDetail;

    [ObservableProperty]
    private double _progressPercent;

    [ObservableProperty]
    private string _syncSummary;

    partial void OnIsSelectedChanged(bool value) => Model.IsSelected = value;

    partial void OnOutputMkvPathChanged(string value)
    {
        Model.OutputMkvPath = value;
        if (!_suppressCustomFlag)
        {
            Model.IsCustomOutputPath = true;
        }
    }

    public void SetAutoOutputMkvPath(string path)
    {
        _suppressCustomFlag = true;
        try
        {
            Model.IsCustomOutputPath = false;
            OutputMkvPath = path;
        }
        finally
        {
            _suppressCustomFlag = false;
        }
    }

    public void RefreshFromModel()
    {
        _suppressCustomFlag = true;
        try
        {
            IsSelected = Model.IsSelected;
            OutputMkvPath = Model.OutputMkvPath;
            StatusDetail = Model.StatusDetail;
            ProgressPercent = Model.ProgressPercent;
            SyncSummary = Model.SyncSummary ?? (Model.ExistingProjectPath is not null ? "Aus .autodubber.json" : "–");
        }
        finally
        {
            _suppressCustomFlag = false;
        }
    }
}

/// <summary>
/// Manages season folder scanning, template rules, and sequential Auto-Sync / MKV export queue execution.
/// </summary>
public sealed partial class BatchQueueViewModel : ObservableObject
{
    private readonly Action<Action> _dispatchToUi;
    private readonly Func<BatchProjectTemplate> _buildTemplate;
    private readonly Func<BatchQueueItem, Task> _openInEditorAsync;
    private readonly Action<string> _updateHeaderBadge;
    private readonly StringBuilder _logBuilder = new();

    private CancellationTokenSource? _batchCts;

    public BatchQueueViewModel(
        Action<Action> dispatchToUi,
        Func<BatchProjectTemplate> buildTemplate,
        Func<BatchQueueItem, Task> openInEditorAsync,
        Action<string> updateHeaderBadge)
    {
        _dispatchToUi = dispatchToUi;
        _buildTemplate = buildTemplate;
        _openInEditorAsync = openInEditorAsync;
        _updateHeaderBadge = updateHeaderBadge;
    }

    public ObservableCollection<BatchQueueItemViewModel> Items { get; } = [];

    [ObservableProperty]
    private string _seasonDirectory = string.Empty;

    [ObservableProperty]
    private string _outputDirectory = string.Empty;

    [ObservableProperty]
    private bool _useEditorTemplate = true;

    [ObservableProperty]
    private bool _preferExistingEpisodeProjects = true;

    [ObservableProperty]
    private bool _saveEpisodeProjects = true;

    [ObservableProperty]
    private bool _runAutoSyncPerEpisode = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    private bool _isRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    private bool _isScanning;

    public bool IsIdle => !IsRunning && !IsScanning;

    [ObservableProperty]
    private double _overallProgressPercent;

    [ObservableProperty]
    private string _batchStatusText = "Bereit · Wähle einen Serien-Ordner oder füge Episoden aus dem Einzel-Editor hinzu.";

    [ObservableProperty]
    private string _batchLogText = string.Empty;

    partial void OnOutputDirectoryChanged(string value)
    {
        if (IsRunning || IsScanning) return;
        string? dirOverride = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        foreach (BatchQueueItemViewModel item in Items)
        {
            if (!item.Model.IsCustomOutputPath)
            {
                item.SetAutoOutputMkvPath(EpisodeMatcher.BuildDefaultOutputPath(
                    item.Model.PrimaryFilePath,
                    dirOverride,
                    item.Model.AdditionalFilePaths,
                    item.Model.PreparedProject?.PrimarySource,
                    item.Model.PreparedProject));
            }
        }
    }

    public async Task ScanSeasonDirectoryAsync(string directory)
    {
        if (IsScanning || IsRunning || string.IsNullOrWhiteSpace(directory)) return;

        IsScanning = true;
        SeasonDirectory = directory;
        BatchStatusText = $"Scanne {directory}…";

        try
        {
            string? outOverride = string.IsNullOrWhiteSpace(OutputDirectory) ? null : OutputDirectory;
            IReadOnlyList<BatchQueueItem> discovered = await EpisodeMatcher
                .ScanSeasonDirectoryAsync(directory, outOverride)
                .ConfigureAwait(false);

            _dispatchToUi(() =>
            {
                Items.Clear();
                foreach (BatchQueueItem item in discovered)
                {
                    Items.Add(new BatchQueueItemViewModel(item));
                }

                UpdateBadge();
                BatchStatusText = $"{Items.Count} Episode(n) aus '{Path.GetFileName(directory)}' in die Queue geladen.";
            });
        }
        catch (Exception ex)
        {
            _dispatchToUi(() => BatchStatusText = $"Scan-Fehler: {ex.Message}");
        }
        finally
        {
            _dispatchToUi(() => IsScanning = false);
        }
    }

    public async Task PairTwoDirectoriesAsync(string primaryDir, string additionalDir)
    {
        if (IsScanning || IsRunning) return;

        IsScanning = true;
        SeasonDirectory = $"{primaryDir} + {additionalDir}";
        BatchStatusText = "Paare Episoden aus beiden Ordnern…";

        try
        {
            string? outOverride = string.IsNullOrWhiteSpace(OutputDirectory) ? null : OutputDirectory;
            IReadOnlyList<BatchQueueItem> discovered = await EpisodeMatcher
                .PairTwoDirectoriesAsync(primaryDir, additionalDir, outOverride)
                .ConfigureAwait(false);

            _dispatchToUi(() =>
            {
                Items.Clear();
                foreach (BatchQueueItem item in discovered)
                {
                    Items.Add(new BatchQueueItemViewModel(item));
                }

                UpdateBadge();
                BatchStatusText = $"{Items.Count} Episoden-Paar(e) gefunden.";
            });
        }
        catch (Exception ex)
        {
            _dispatchToUi(() => BatchStatusText = $"Paarungs-Fehler: {ex.Message}");
        }
        finally
        {
            _dispatchToUi(() => IsScanning = false);
        }
    }

    public void AddPreparedProject(DubProject sourceProject, string outputPath, string? projectFilePath)
    {
        if (IsRunning || IsScanning || sourceProject.PrimarySource is null) return;

        // Snapshot project via serialization so edits in Einzel-Editor do not mutate queued item unexpectedly
        string json = ProjectSerializer.Serialize(sourceProject, lastOutputPath: outputPath);
        (DubProject cloned, _, _, _) = ProjectSerializer.Deserialize(json);

        string name = Path.GetFileNameWithoutExtension(cloned.PrimarySource!.FilePath);
        List<string> additionalPaths = cloned.AdditionalSources.Select(a => a.Source.FilePath).ToList();
        string? dirOverride = string.IsNullOrWhiteSpace(OutputDirectory) ? null : OutputDirectory;
        bool hasManualOutput = !string.IsNullOrWhiteSpace(outputPath);
        var model = new BatchQueueItem
        {
            DisplayName = EpisodeMatcher.ExtractEpisodeKey(name) ?? name,
            PrimaryFilePath = cloned.PrimarySource.FilePath,
            AdditionalFilePaths = additionalPaths,
            ExistingProjectPath = projectFilePath,
            OutputMkvPath = hasManualOutput
                ? outputPath
                : EpisodeMatcher.BuildDefaultOutputPath(cloned.PrimarySource.FilePath, dirOverride, additionalPaths, cloned.PrimarySource, cloned),
            IsCustomOutputPath = hasManualOutput,
            IsSelected = true,
            Status = BatchItemStatus.SyncReady,
            StatusDetail = "Aus Einzel-Editor übernommen",
            SyncSummary = cloned.AdditionalSources.Count > 0
                ? $"{cloned.AdditionalSources[0].Sync.OffsetMs:0.#} ms" + (cloned.AdditionalSources[0].Sync.HasCuts ? $" · {cloned.AdditionalSources[0].Sync.CutPoints!.Count} Schnitt(e)" : string.Empty)
                : "Nur Hauptdatei",
            PreparedProject = cloned
        };

        Items.Add(new BatchQueueItemViewModel(model));
        UpdateBadge();
        BatchStatusText = $"'{model.DisplayName}' zur Queue hinzugefügt ({Items.Count} gesamt).";
    }

    [RelayCommand]
    private Task RunAutoSyncQueueAsync() => RunQueueCoreAsync(exportMkv: false);

    [RelayCommand]
    private Task StartExportQueueAsync() => RunQueueCoreAsync(exportMkv: true);

    [RelayCommand]
    private void CancelBatch() => _batchCts?.Cancel();

    public void CancelBatchFromHost() => _batchCts?.Cancel();

    [RelayCommand]
    private void SelectAll(bool selected)
    {
        if (IsRunning || IsScanning) return;
        foreach (BatchQueueItemViewModel item in Items)
        {
            item.IsSelected = selected;
        }
    }

    [RelayCommand]
    private void RemoveItem(BatchQueueItemViewModel? item)
    {
        if (item is null || IsRunning || IsScanning) return;
        Items.Remove(item);
        UpdateBadge();
    }

    [RelayCommand]
    private void ClearCompleted()
    {
        if (IsRunning || IsScanning) return;
        foreach (BatchQueueItemViewModel item in Items.Where(i => i.Model.Status is BatchItemStatus.Completed or BatchItemStatus.Skipped).ToList())
        {
            Items.Remove(item);
        }
        UpdateBadge();
    }

    [RelayCommand]
    private void ClearAll()
    {
        if (IsRunning || IsScanning) return;
        Items.Clear();
        UpdateBadge();
        BatchStatusText = "Queue geleert.";
    }

    [RelayCommand]
    private async Task OpenInEditorAsync(BatchQueueItemViewModel? item)
    {
        if (item is null || IsRunning || IsScanning) return;
        await _openInEditorAsync(item.Model);
    }

    private async Task RunQueueCoreAsync(bool exportMkv)
    {
        if (IsRunning || IsScanning || Items.Count == 0) return;
        if (!Items.Any(i => i.IsSelected))
        {
            BatchStatusText = "Keine Episode in der Queue ausgewählt.";
            return;
        }

        IsRunning = true;
        OverallProgressPercent = 0;
        _logBuilder.Clear();
        BatchLogText = string.Empty;
        _batchCts = new CancellationTokenSource();

        try
        {
            BatchProjectTemplate template = _buildTemplate();
            var runner = new BatchQueueRunner();
            var progress = new Progress<BatchRunProgress>(p => _dispatchToUi(() =>
            {
                OverallProgressPercent = p.OverallPercent;
                BatchStatusText = p.StatusMessage;
            }));

            (int succeeded, int failed) = await runner.RunAsync(
                Items.Select(vm => vm.Model).ToList(),
                template,
                exportMkv,
                progress,
                onItemUpdated: model => _dispatchToUi(() =>
                {
                    Items.FirstOrDefault(vm => vm.Model.Id == model.Id)?.RefreshFromModel();
                }),
                onLogLine: line => _dispatchToUi(() =>
                {
                    _logBuilder.AppendLine(line);
                    if (_logBuilder.Length > 24_000)
                    {
                        _logBuilder.Remove(0, _logBuilder.Length - 18_000);
                    }
                    BatchLogText = _logBuilder.ToString();
                }),
                cancellationToken: _batchCts.Token);

            OverallProgressPercent = 100;
            string verb = exportMkv ? "Export" : "Auto-Sync";
            BatchStatusText = $"Batch-{verb} abgeschlossen: {succeeded} erfolgreich, {failed} fehlgeschlagen.";
        }
        catch (OperationCanceledException)
        {
            BatchStatusText = "Batch-Verarbeitung abgebrochen.";
        }
        catch (Exception ex)
        {
            BatchStatusText = $"Batch-Fehler: {ex.Message}";
        }
        finally
        {
            IsRunning = false;
            _batchCts?.Dispose();
            _batchCts = null;
        }
    }

    private void UpdateBadge()
    {
        string text = Items.Count > 0 ? $"Batch & Queue ({Items.Count})" : "Batch & Queue";
        _updateHeaderBadge(text);
    }
}
