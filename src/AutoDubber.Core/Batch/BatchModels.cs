using AutoDubber.Core.Models;
using AutoDubber.Core.Pipeline;
using AutoDubber.Core.Sync;

namespace AutoDubber.Core.Batch;

public enum BatchItemStatus
{
    Pending,
    Inspecting,
    AnalyzingSync,
    SyncReady,
    Exporting,
    Completed,
    Skipped,
    Failed,
    Cancelled
}

/// <summary>
/// Blueprint extracted from the active workspace or a saved project to configure batch episodes consistently.
/// </summary>
public sealed record BatchProjectTemplate(
    AudioExportOptions AudioOptions,
    bool CopyChapters,
    SyncSettings DefaultSync,
    bool RunAutoSyncPerEpisode,
    AutoSyncOptions AutoSyncOptions,
    bool PreferExistingEpisodeProject,
    bool SaveEpisodeProjectFile,
    IReadOnlyList<BatchTrackRule> TrackRules);

/// <summary>
/// Matches enabled tracks from a template episode onto newly discovered episodes by role (Primary/Additional), type, and occurrence index.
/// </summary>
public sealed record BatchTrackRule(
    bool FromPrimary,
    MediaTrackType TrackType,
    int TypeOccurrenceIndex,
    bool IsEnabled,
    string? OutputLanguage,
    string? OutputTitle,
    bool IsDefault,
    bool IsForced,
    double VolumePercent = 100.0);

/// <summary>
/// Represents one episode pair / project queued for batch auto-sync and/or MKV export.
/// </summary>
public sealed class BatchQueueItem
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string DisplayName { get; set; } = string.Empty;
    public string PrimaryFilePath { get; set; } = string.Empty;
    public IReadOnlyList<string> AdditionalFilePaths { get; set; } = [];
    public string? ExistingProjectPath { get; set; }
    public string OutputMkvPath { get; set; } = string.Empty;
    public bool IsCustomOutputPath { get; set; }
    public bool IsSelected { get; set; } = true;
    public BatchItemStatus Status { get; set; } = BatchItemStatus.Pending;
    public string StatusDetail { get; set; } = "Wartet";
    public double ProgressPercent { get; set; }
    public string? SyncSummary { get; set; }
    public DubProject? PreparedProject { get; set; }
}
