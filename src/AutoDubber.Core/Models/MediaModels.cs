namespace AutoDubber.Core.Models;

/// <summary>
/// Categorizes the media stream type reported by FFprobe.
/// </summary>
public enum MediaTrackType
{
    Video,
    Audio,
    Subtitle,
    Attachment,
    Data,
    Unknown
}

/// <summary>
/// Controls how audio speed scaling affects pitch.
/// </summary>
public enum StretchMode
{
    /// <summary>
    /// Adjusts speed and pitch together (e.g. asetrate + aresample for PAL 25fps to NTSC 23.976fps).
    /// </summary>
    SpeedAndPitch,

    /// <summary>
    /// Adjusts duration while preserving original pitch (e.g. rubberband or atempo).
    /// </summary>
    PreservePitch
}

/// <summary>
/// Container disposition flags for a media stream.
/// </summary>
public sealed record TrackDisposition(
    bool IsDefault = false,
    bool IsForced = false,
    bool IsDub = false,
    bool IsOriginal = false,
    bool IsCommentary = false,
    bool IsHearingImpaired = false,
    bool IsAttachedPic = false);

/// <summary>
/// Represents a chapter marker extracted from a media container.
/// </summary>
public sealed record MediaChapter(
    long Id,
    TimeSpan StartTime,
    TimeSpan EndTime,
    string? Title);

/// <summary>
/// Represents a single stream inside a <see cref="MediaSource"/>.
/// </summary>
public sealed record MediaTrack(
    int StreamIndex,
    int TypeStreamIndex,
    MediaTrackType Type,
    string CodecName,
    string? CodecLongName,
    string? Profile,
    string? Language,
    string? Title,
    int? Width,
    int? Height,
    string? FrameRateRaw,
    double? FrameRate,
    int? SampleRate,
    int? Channels,
    string? ChannelLayout,
    long? BitRate,
    TimeSpan? Duration,
    TrackDisposition Disposition)
{
    private static readonly HashSet<string> TextSubtitleCodecs = new(StringComparer.OrdinalIgnoreCase)
    {
        "subrip",
        "srt",
        "ass",
        "ssa",
        "webvtt",
        "mov_text",
        "text"
    };

    /// <summary>
    /// Gets whether this track is a text-based subtitle format whose timestamps can be rewritten directly.
    /// </summary>
    public bool IsTextSubtitle => Type == MediaTrackType.Subtitle && TextSubtitleCodecs.Contains(CodecName);
}

/// <summary>
/// Represents an inspected input media file and all its streams and chapters.
/// </summary>
public sealed record MediaSource(
    Guid Id,
    string FilePath,
    bool IsPrimary,
    string FormatName,
    TimeSpan? Duration,
    long? FileSizeBytes,
    long? BitRate,
    IReadOnlyList<MediaTrack> Tracks,
    IReadOnlyList<MediaChapter> Chapters);

/// <summary>
/// Defines a piecewise offset override starting at <see cref="MasterStartMs"/> on the master timeline
/// (e.g. to fix mid-episode commercial cuts).
/// </summary>
public sealed record SyncCutPoint(
    double MasterStartMs,
    double OffsetMs);

/// <summary>
/// Effective synchronization segment on the master timeline.
/// </summary>
public sealed record SyncSegment(
    TimeSpan MasterStart,
    TimeSpan? MasterEnd,
    double OffsetMs);

/// <summary>
/// Time synchronization settings transforming source timestamps via T = t_src * StretchFactor + Offset,
/// with optional piecewise cut points for mid-stream splice corrections.
/// </summary>
public sealed record SyncSettings(
    double OffsetMs = 0.0,
    double StretchFactor = 1.0,
    StretchMode StretchMode = StretchMode.SpeedAndPitch,
    IReadOnlyList<SyncCutPoint>? CutPoints = null,
    bool FillGapsWithPrimaryAudio = false)
{
    public static SyncSettings Identity { get; } = new();

    public TimeSpan Offset => TimeSpan.FromMilliseconds(OffsetMs);

    public bool HasOffset => Math.Abs(OffsetMs) >= 0.001;

    public bool HasStretch => Math.Abs(StretchFactor - 1.0) >= 1e-7;

    public bool HasCuts => CutPoints is { Count: > 0 };

    public bool IsIdentity => !HasOffset && !HasStretch && !HasCuts;

    /// <summary>
    /// Returns ordered, non-overlapping master-timeline segments covering [0 .. infinity).
    /// </summary>
    public IReadOnlyList<SyncSegment> GetSegments()
    {
        if (CutPoints is null || CutPoints.Count == 0)
        {
            return [new SyncSegment(TimeSpan.Zero, null, OffsetMs)];
        }

        List<SyncCutPoint> sorted = CutPoints
            .Where(c => c.MasterStartMs > 1.0 && double.IsFinite(c.MasterStartMs) && double.IsFinite(c.OffsetMs))
            .OrderBy(c => c.MasterStartMs)
            .ToList();

        if (sorted.Count == 0)
        {
            return [new SyncSegment(TimeSpan.Zero, null, OffsetMs)];
        }

        // Deduplicate cuts closer than 10 ms (keep latest)
        var deduped = new List<SyncCutPoint>(sorted.Count);
        foreach (SyncCutPoint cut in sorted)
        {
            if (deduped.Count > 0 && Math.Abs(cut.MasterStartMs - deduped[^1].MasterStartMs) < 10.0)
            {
                deduped[^1] = cut;
            }
            else
            {
                deduped.Add(cut);
            }
        }

        var segments = new List<SyncSegment>(deduped.Count + 1);
        TimeSpan currentStart = TimeSpan.Zero;
        double currentOffset = OffsetMs;

        foreach (SyncCutPoint cut in deduped)
        {
            TimeSpan cutTime = TimeSpan.FromMilliseconds(cut.MasterStartMs);
            segments.Add(new SyncSegment(currentStart, cutTime, currentOffset));
            currentStart = cutTime;
            currentOffset = cut.OffsetMs;
        }

        segments.Add(new SyncSegment(currentStart, null, currentOffset));
        return segments;
    }

    /// <summary>
    /// Resolves the active offset in milliseconds at <paramref name="masterTime"/>.
    /// </summary>
    public double GetEffectiveOffsetMsAt(TimeSpan masterTime)
    {
        if (CutPoints is null || CutPoints.Count == 0)
        {
            return OffsetMs;
        }

        double ms = masterTime.TotalMilliseconds;
        double activeOffset = OffsetMs;
        double bestCutMs = double.NegativeInfinity;

        foreach (SyncCutPoint cut in CutPoints)
        {
            if (cut.MasterStartMs > 1.0 && cut.MasterStartMs <= ms && cut.MasterStartMs > bestCutMs)
            {
                bestCutMs = cut.MasterStartMs;
                activeOffset = cut.OffsetMs;
            }
        }

        return activeOffset;
    }
}

/// <summary>
/// Associates an additional (non-primary) media source with its default synchronization settings.
/// </summary>
public sealed class AdditionalMediaSource(MediaSource source, SyncSettings? sync = null)
{
    public MediaSource Source { get; } = source ?? throw new ArgumentNullException(nameof(source));

    public SyncSettings Sync { get; set; } = sync ?? SyncSettings.Identity;
}

/// <summary>
/// Configuration of a single track selected for the output MKV and live preview.
/// </summary>
public sealed class OutputTrackConfig
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required Guid SourceId { get; init; }
    public required int SourceStreamIndex { get; init; }
    public bool IsEnabled { get; set; } = true;
    public int Order { get; set; }
    public string? OutputLanguage { get; set; }
    public string? OutputTitle { get; set; }
    public bool IsDefault { get; set; }
    public bool IsForced { get; set; }
    public SyncSettings? SyncOverride { get; set; }

    /// <summary>
    /// Audio track volume percentage (100 = original). Only deviations of at least 5% trigger re-encoding.
    /// </summary>
    public double VolumePercent { get; set; } = 100.0;

    public bool HasActiveVolumeAdjustment => Math.Abs(VolumePercent - 100.0) >= 5.0;

    public double VolumeGainFactor => HasActiveVolumeAdjustment
        ? Math.Clamp(VolumePercent, 0.0, 200.0) / 100.0
        : 1.0;
}

/// <summary>
/// Root project state holding the primary video source, additional sources, and selected output tracks.
/// </summary>
public sealed class DubProject
{
    public MediaSource? PrimarySource { get; private set; }
    public List<AdditionalMediaSource> AdditionalSources { get; } = [];
    public List<OutputTrackConfig> OutputTracks { get; } = [];

    /// <summary>
    /// Sets or replaces the primary media source and adds its tracks to the output selection.
    /// </summary>
    public void SetPrimarySource(MediaSource source, bool autoSelectAllTracks = true)
    {
        ArgumentNullException.ThrowIfNull(source);

        if (PrimarySource is not null)
        {
            OutputTracks.RemoveAll(t => t.SourceId == PrimarySource.Id);
        }

        PrimarySource = source with { IsPrimary = true };
        AppendTracksForSource(PrimarySource, autoSelectAllTracks);
    }

    /// <summary>
    /// Adds an additional media source (for extra audio/subtitle tracks) and registers its non-video tracks.
    /// </summary>
    public AdditionalMediaSource AddAdditionalSource(MediaSource source, SyncSettings? sync = null, bool autoSelectAudioAndSubtitles = true)
    {
        ArgumentNullException.ThrowIfNull(source);

        var normalized = source with { IsPrimary = false };
        var entry = new AdditionalMediaSource(normalized, sync);
        AdditionalSources.Add(entry);
        AppendTracksForSource(normalized, autoSelectAudioAndSubtitles, includeVideo: false);
        return entry;
    }

    /// <summary>
    /// Resolves the <see cref="MediaSource"/> and <see cref="MediaTrack"/> referenced by an <see cref="OutputTrackConfig"/>.
    /// </summary>
    public (MediaSource Source, MediaTrack Track)? ResolveTrack(OutputTrackConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        MediaSource? source = PrimarySource?.Id == config.SourceId
            ? PrimarySource
            : AdditionalSources.FirstOrDefault(s => s.Source.Id == config.SourceId)?.Source;

        if (source is null)
        {
            return null;
        }

        MediaTrack? track = source.Tracks.FirstOrDefault(t => t.StreamIndex == config.SourceStreamIndex);
        return track is null ? null : (source, track);
    }

    /// <summary>
    /// Returns the effective synchronization settings for a configured output track.
    /// </summary>
    public SyncSettings GetEffectiveSync(OutputTrackConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (config.SyncOverride is not null)
        {
            return config.SyncOverride;
        }

        if (PrimarySource?.Id == config.SourceId)
        {
            return SyncSettings.Identity;
        }

        AdditionalMediaSource? additional = AdditionalSources.FirstOrDefault(s => s.Source.Id == config.SourceId);
        return additional?.Sync ?? SyncSettings.Identity;
    }

    /// <summary>
    /// Removes an additional media source and all of its output tracks, renormalizing track order.
    /// </summary>
    public bool RemoveAdditionalSource(Guid sourceId)
    {
        int removed = AdditionalSources.RemoveAll(s => s.Source.Id == sourceId);
        if (removed == 0)
        {
            return false;
        }

        OutputTracks.RemoveAll(t => t.SourceId == sourceId);
        NormalizeTrackOrder();
        return true;
    }

    /// <summary>
    /// Moves an output track up or down in the output order.
    /// </summary>
    public bool MoveOutputTrack(Guid trackId, int delta)
    {
        if (delta == 0)
        {
            return false;
        }

        List<OutputTrackConfig> ordered = OutputTracks.OrderBy(t => t.Order).ToList();
        int index = ordered.FindIndex(t => t.Id == trackId);
        if (index < 0)
        {
            return false;
        }

        int targetIndex = Math.Clamp(index + delta, 0, ordered.Count - 1);
        if (targetIndex == index)
        {
            return false;
        }

        OutputTrackConfig item = ordered[index];
        ordered.RemoveAt(index);
        ordered.Insert(targetIndex, item);

        OutputTracks.Clear();
        OutputTracks.AddRange(ordered);
        NormalizeTrackOrder();
        return true;
    }

    public void NormalizeTrackOrder()
    {
        List<OutputTrackConfig> ordered = OutputTracks.OrderBy(t => t.Order).ToList();
        for (int i = 0; i < ordered.Count; i++)
        {
            ordered[i].Order = i;
        }
    }

    private void AppendTracksForSource(MediaSource source, bool enabledByDefault, bool includeVideo = true)
    {
        int nextOrder = OutputTracks.Count == 0 ? 0 : OutputTracks.Max(t => t.Order) + 1;

        foreach (MediaTrack track in source.Tracks)
        {
            if (track.Disposition.IsAttachedPic)
            {
                continue;
            }

            if (!includeVideo && track.Type == MediaTrackType.Video)
            {
                continue;
            }

            if (track.Type is not (MediaTrackType.Video or MediaTrackType.Audio or MediaTrackType.Subtitle))
            {
                continue;
            }

            OutputTracks.Add(new OutputTrackConfig
            {
                SourceId = source.Id,
                SourceStreamIndex = track.StreamIndex,
                IsEnabled = enabledByDefault,
                Order = nextOrder++,
                OutputLanguage = track.Language,
                OutputTitle = track.Title,
                IsDefault = track.Disposition.IsDefault && source.IsPrimary,
                IsForced = track.Disposition.IsForced
            });
        }
    }
}
