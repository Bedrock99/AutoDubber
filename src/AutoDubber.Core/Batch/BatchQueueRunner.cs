using System.Diagnostics;
using AutoDubber.Core.Execution;
using AutoDubber.Core.Inspection;
using AutoDubber.Core.Models;
using AutoDubber.Core.Pipeline;
using AutoDubber.Core.Serialization;
using AutoDubber.Core.Sync;

namespace AutoDubber.Core.Batch;

public sealed record BatchRunProgress(
    int CompletedCount,
    int TotalCount,
    BatchQueueItem CurrentItem,
    double OverallPercent,
    string StatusMessage);

/// <summary>
/// Executes a sequential batch queue of episode sync analyses and/or MKV exports using a shared template.
/// </summary>
public sealed class BatchQueueRunner
{
    private readonly FFprobeInspector _inspector;
    private readonly AutoSyncAnalyzer _analyzer;
    private readonly MkvExporter _exporter;

    public BatchQueueRunner(
        string? ffmpegPathOverride = null,
        string? ffprobePathOverride = null)
    {
        _inspector = new FFprobeInspector(ffprobePathOverride);
        _analyzer = new AutoSyncAnalyzer(ffmpegPathOverride);
        _exporter = new MkvExporter(ffmpegPathOverride);
    }

    public async Task<(int Succeeded, int Failed)> RunAsync(
        IReadOnlyList<BatchQueueItem> items,
        BatchProjectTemplate template,
        bool exportMkv,
        IProgress<BatchRunProgress>? progress = null,
        Action<BatchQueueItem>? onItemUpdated = null,
        Action<string>? onLogLine = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(template);

        List<BatchQueueItem> selected = items.Where(i => i.IsSelected).ToList();
        if (selected.Count == 0)
        {
            return (0, 0);
        }

        int succeeded = 0;
        int failed = 0;

        for (int idx = 0; idx < selected.Count; idx++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            BatchQueueItem item = selected[idx];

            void Report(double itemPct, string msg)
            {
                item.ProgressPercent = Math.Clamp(itemPct, 0, 100);
                item.StatusDetail = msg;
                onItemUpdated?.Invoke(item);

                double overall = ((idx + (item.ProgressPercent / 100.0)) / selected.Count) * 100.0;
                progress?.Report(new BatchRunProgress(idx, selected.Count, item, overall, $"[{idx + 1}/{selected.Count}] {item.DisplayName}: {msg}"));
            }

            var itemStopwatch = Stopwatch.StartNew();
            try
            {
                onLogLine?.Invoke($"=== [{idx + 1}/{selected.Count}] Starte {item.DisplayName} ===");

                (DubProject project, AudioExportOptions audioOpts, bool copyChapters) = await PrepareProjectAsync(
                    item, template, Report, onLogLine, cancellationToken).ConfigureAwait(false);

                item.PreparedProject = project;
                item.SyncSummary = FormatQuickSyncSummary(project);

                if (!item.IsCustomOutputPath || string.IsNullOrWhiteSpace(item.OutputMkvPath))
                {
                    string? outDir = string.IsNullOrWhiteSpace(item.OutputMkvPath)
                        ? null
                        : Path.GetDirectoryName(item.OutputMkvPath);
                    item.OutputMkvPath = EpisodeMatcher.BuildDefaultOutputPath(
                        item.PrimaryFilePath,
                        outDir,
                        item.AdditionalFilePaths,
                        project.PrimarySource,
                        project);
                }

                if (template.SaveEpisodeProjectFile && !string.IsNullOrWhiteSpace(item.PrimaryFilePath))
                {
                    string epDir = Path.GetDirectoryName(item.PrimaryFilePath) ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(epDir))
                    {
                        string projPath = item.ExistingProjectPath ?? Path.Combine(epDir, "project.autodubber.json");
                        await ProjectSerializer.SaveToFileAsync(
                            projPath, project, audioOpts, copyChapters, item.OutputMkvPath, cancellationToken).ConfigureAwait(false);
                        item.ExistingProjectPath = projPath;
                    }
                }

                if (!exportMkv)
                {
                    itemStopwatch.Stop();
                    item.Status = BatchItemStatus.SyncReady;
                    Report(100, item.SyncSummary ?? $"Sync bereit ({itemStopwatch.Elapsed:mm\\:ss})");
                    onItemUpdated?.Invoke(item);
                    succeeded++;
                    continue;
                }

                if (!project.OutputTracks.Any(t => t.IsEnabled))
                {
                    item.Status = BatchItemStatus.Skipped;
                    Report(100, "Übersprungen (keine aktiven Spuren)");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(item.OutputMkvPath))
                {
                    item.OutputMkvPath = EpisodeMatcher.BuildDefaultOutputPath(item.PrimaryFilePath, null);
                }

                item.Status = BatchItemStatus.Exporting;
                Report(25, "Exportiere MKV…");

                int exportDone = 0;
                // Synchronous IProgress avoids out-of-order SynchronizationContext.Post callbacks overwriting "Fertig" with "Exportiere 100 %…"
                IProgress<ExportProgress> exportProgress = new SynchronousProgress<ExportProgress>(p =>
                {
                    if (Volatile.Read(ref exportDone) == 1 || item.Status != BatchItemStatus.Exporting)
                    {
                        return;
                    }

                    double pct = Math.Clamp((p.ProgressRatio ?? 0.0) * 100.0, 0.0, 100.0);
                    double scaledPct = 25.0 + (pct * 0.75);
                    Report(scaledPct, p.ProgressRatio.HasValue ? $"Exportiere {pct:0} %…" : p.StatusText);
                });

                ExportResult result = await _exporter.ExportAsync(
                    project,
                    item.OutputMkvPath,
                    audioOpts,
                    copyChapters,
                    exportProgress,
                    line => onLogLine?.Invoke($"[{item.DisplayName}] {line}"),
                    cancellationToken).ConfigureAwait(false);

                Volatile.Write(ref exportDone, 1);
                itemStopwatch.Stop();
                item.Status = BatchItemStatus.Completed;
                string doneLabel = $"Fertig ({itemStopwatch.Elapsed:mm\\:ss})";
                Report(100, doneLabel);
                onLogLine?.Invoke($"=== [{item.DisplayName}] {doneLabel} -> {result.OutputPath} ===");
                succeeded++;
            }
            catch (OperationCanceledException)
            {
                item.Status = BatchItemStatus.Cancelled;
                item.StatusDetail = "Abgebrochen";
                onItemUpdated?.Invoke(item);
                throw;
            }
            catch (Exception ex)
            {
                failed++;
                item.Status = BatchItemStatus.Failed;
                item.StatusDetail = $"Fehler: {ex.Message}";
                item.ProgressPercent = 0;
                onItemUpdated?.Invoke(item);
                onLogLine?.Invoke($"[{item.DisplayName}] FEHLER: {ex.Message}");
            }
        }

        return (succeeded, failed);
    }

    private async Task<(DubProject Project, AudioExportOptions AudioOptions, bool CopyChapters)> PrepareProjectAsync(
        BatchQueueItem item,
        BatchProjectTemplate template,
        Action<double, string> report,
        Action<string>? onLogLine,
        CancellationToken ct)
    {
        if (item.PreparedProject is not null)
        {
            return (item.PreparedProject, template.AudioOptions, template.CopyChapters);
        }

        if (template.PreferExistingEpisodeProject &&
            !string.IsNullOrWhiteSpace(item.ExistingProjectPath) &&
            File.Exists(item.ExistingProjectPath))
        {
            report(10, "Lade gespeichertes Episoden-Projekt…");
            (DubProject loaded, AudioExportOptions loadedAudio, bool loadedChapters, _) =
                await ProjectSerializer.LoadFromFileAsync(item.ExistingProjectPath, ct).ConfigureAwait(false);

            IReadOnlyList<string> missingFiles = ProjectSerializer.FindMissingMediaFiles(loaded);
            if (missingFiles.Count > 0)
            {
                throw new FileNotFoundException(
                    $"Fehlende Mediendatei(en) im Projekt '{Path.GetFileName(item.ExistingProjectPath)}': {string.Join(", ", missingFiles)}",
                    missingFiles[0]);
            }

            if (template.TrackRules.Count > 0)
            {
                EpisodeMatcher.ApplyTrackRules(loaded, template.TrackRules);
                loadedAudio = template.AudioOptions;
                loadedChapters = template.CopyChapters;
            }

            onLogLine?.Invoke($"[{item.DisplayName}] Projekt geladen: {Path.GetFileName(item.ExistingProjectPath)}");
            return (loaded, loadedAudio, loadedChapters);
        }

        if (!File.Exists(item.PrimaryFilePath))
        {
            throw new FileNotFoundException($"Hauptdatei nicht gefunden: {item.PrimaryFilePath}", item.PrimaryFilePath);
        }

        report(5, "Analysiere Medienspuren (ffprobe)…");
        MediaSource primary = await _inspector.InspectAsync(item.PrimaryFilePath, isPrimary: true, ct).ConfigureAwait(false);

        var project = new DubProject();
        project.SetPrimarySource(primary, autoSelectAllTracks: true);

        foreach (string addPath in item.AdditionalFilePaths)
        {
            if (!File.Exists(addPath)) continue;
            MediaSource addSrc = await _inspector.InspectAsync(addPath, isPrimary: false, ct).ConfigureAwait(false);
            project.AddAdditionalSource(addSrc, template.DefaultSync, autoSelectAudioAndSubtitles: true);
        }

        if (template.TrackRules.Count > 0)
        {
            EpisodeMatcher.ApplyTrackRules(project, template.TrackRules);
        }

        if (template.RunAutoSyncPerEpisode && project.PrimarySource is not null && project.AdditionalSources.Count > 0)
        {
            MediaTrack? primaryAudio = project.PrimarySource.Tracks.FirstOrDefault(t => t.Type == MediaTrackType.Audio);
            if (primaryAudio is not null)
            {
                for (int i = 0; i < project.AdditionalSources.Count; i++)
                {
                    AdditionalMediaSource add = project.AdditionalSources[i];
                    MediaTrack? addAudio = add.Source.Tracks.FirstOrDefault(t => t.Type == MediaTrackType.Audio);
                    if (addAudio is null) continue;

                    item.Status = BatchItemStatus.AnalyzingSync;
                    report(12, $"Auto-Sync (Zusatz {i + 1})…");

                    var syncProgress = new Progress<string>(msg =>
                    {
                        report(15, msg);
                        onLogLine?.Invoke($"[{item.DisplayName}] {msg}");
                    });

                    AutoSyncResult syncRes = await _analyzer.AnalyzeWithOptionsAsync(
                        project.PrimarySource,
                        primaryAudio,
                        add.Source,
                        addAudio,
                        template.AutoSyncOptions,
                        syncProgress,
                        ct).ConfigureAwait(false);

                    add.Sync = syncRes.RecommendedSync with
                    {
                        FillGapsWithPrimaryAudio = template.DefaultSync.FillGapsWithPrimaryAudio
                    };
                    onLogLine?.Invoke($"[{item.DisplayName}] Sync Zusatz {i + 1}: {syncRes.Summary.Replace('\n', ' ')}");
                }
            }
        }

        return (project, template.AudioOptions, template.CopyChapters);
    }

    private static string FormatQuickSyncSummary(DubProject project)
    {
        if (project.AdditionalSources.Count == 0)
        {
            return "Nur Hauptdatei";
        }

        SyncSettings sync = project.AdditionalSources[0].Sync;
        string cutPart = sync.HasCuts ? $" · {sync.CutPoints!.Count} Schnitt(e)" : string.Empty;
        string stretchPart = sync.HasStretch ? $" · {sync.StretchFactor:0.####}x" : string.Empty;
        return $"{(sync.OffsetMs >= 0 ? "+" : string.Empty)}{sync.OffsetMs:0.#} ms{stretchPart}{cutPart}";
    }

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
