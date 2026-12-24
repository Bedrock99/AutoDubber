using System.Globalization;
using System.Text;
using AutoDubber.Core.Models;
using AutoDubber.Core.Sync;

namespace AutoDubber.Core.Pipeline;

/// <summary>
/// Encoding settings applied only to audio tracks that require time-stretching.
/// Unstretched tracks always use lossless stream copy.
/// </summary>
public sealed record AudioExportOptions(
    string Codec = "aac",
    int BitrateKbps = 320,
    bool UseRubberbandWhenAvailable = true)
{
    public static AudioExportOptions Default { get; } = new();

    public bool IsLossless => Codec.Equals("flac", StringComparison.OrdinalIgnoreCase)
        || Codec.StartsWith("pcm_", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Selects visual side-by-side / stacked / wipe comparison of primary and additional video tracks during live preview.
/// </summary>
public enum PreviewVideoCompareMode
{
    None,
    SideBySide,
    TopBottom,
    OverlayWipe
}

/// <summary>
/// Preview-only diagnostic mode mixing audio into stereo A/B and/or composing synced primary vs additional video
/// without ever affecting final MKV export.
/// </summary>
public sealed record PreviewCompareOptions(
    Guid? LeftOutputTrackId = null,
    Guid? RightOutputTrackId = null,
    PreviewVideoCompareMode VideoMode = PreviewVideoCompareMode.None,
    Guid? AdditionalSourceIdForVideo = null);

/// <summary>
/// Compilation parameters shared between live preview and final MKV export.
/// </summary>
public sealed record PipelineCompileOptions(
    string WorkingDirectory,
    TimeSpan? PreviewSeekTime = null,
    bool HasRubberband = false,
    AudioExportOptions? AudioOptions = null,
    bool CopyChapters = true,
    PreviewCompareOptions? PreviewCompare = null)
{
    public AudioExportOptions EffectiveAudioOptions => AudioOptions ?? AudioExportOptions.Default;
}

/// <summary>
/// Represents a single ffmpeg -i input with optional pre-input seek/timestamp modifiers.
/// </summary>
public sealed record PipelineInput(
    int Index,
    string FilePath,
    TimeSpan? SeekBeforeInput = null,
    TimeSpan? InputTimestampOffset = null,
    double? InputTimestampScale = null);

/// <summary>
/// Describes a text subtitle extraction and timestamp-resync job required before running ffmpeg.
/// </summary>
public sealed record SubtitlePreparationTask(
    string SourceFilePath,
    int SourceStreamIndex,
    string CodecName,
    string OutputPath,
    SyncSettings Sync);

/// <summary>
/// Represents a single mapped output stream along with its codec and metadata arguments.
/// </summary>
public sealed record OutputStreamPlan(
    OutputTrackConfig Config,
    MediaTrack SourceTrack,
    string MapSelector,
    char StreamTypeChar,
    int TypeOutputIndex,
    IReadOnlyList<string> CodecArgs,
    IReadOnlyList<string> MetadataArgs);

/// <summary>
/// Deterministic, immutable ffmpeg execution plan shared by both preview and final MKV export.
/// </summary>
public sealed record PipelineSpec(
    IReadOnlyList<PipelineInput> Inputs,
    string? FilterComplex,
    IReadOnlyList<SubtitlePreparationTask> SubtitlePreparations,
    IReadOnlyList<OutputStreamPlan> OutputStreams,
    int? ChapterInputIndex,
    bool IsPreview,
    PreviewVideoCompareMode VideoCompareMode = PreviewVideoCompareMode.None,
    double? PreviewVideoAspectOverride = null)
{
    /// <summary>
    /// Builds the complete ffmpeg ArgumentList for either a final MKV file or a Matroska preview pipe.
    /// </summary>
    public IReadOnlyList<string> BuildFfmpegArguments(
        string outputTarget,
        bool isMatroskaPipe = false,
        bool includeProgressPipe = false)
    {
        if (string.IsNullOrWhiteSpace(outputTarget))
        {
            throw new ArgumentException("Output target must not be empty.", nameof(outputTarget));
        }

        var args = new List<string> { "-nostdin" };
        if (!isMatroskaPipe)
        {
            args.Add("-y");
        }

        foreach (PipelineInput input in Inputs)
        {
            // Legacy AVI streams (e.g. XviD with B-frames) can omit packet PTS; generate missing PTS for Matroska muxing
            if (input.FilePath.EndsWith(".avi", StringComparison.OrdinalIgnoreCase))
            {
                args.Add("-fflags");
                args.Add("+genpts");
            }

            if (input.SeekBeforeInput is { TotalSeconds: > 0.0005 } seek)
            {
                args.Add("-ss");
                args.Add(FormatSeconds(seek.TotalSeconds));
            }

            if (input.InputTimestampOffset is { TotalSeconds: > 0.0005 } offset)
            {
                args.Add("-itsoffset");
                args.Add(FormatSeconds(offset.TotalSeconds));
            }

            if (input.InputTimestampScale is { } scale && Math.Abs(scale - 1.0) >= 1e-7)
            {
                args.Add("-itsscale");
                args.Add(scale.ToString("0.########", CultureInfo.InvariantCulture));
            }

            args.Add("-i");
            args.Add(input.FilePath);
        }

        if (!string.IsNullOrWhiteSpace(FilterComplex))
        {
            args.Add("-filter_complex");
            args.Add(FilterComplex);
        }

        args.Add("-map_metadata");
        args.Add("-1");

        if (ChapterInputIndex is int chapterIdx)
        {
            args.Add("-map_chapters");
            args.Add(chapterIdx.ToString(CultureInfo.InvariantCulture));
        }
        else
        {
            args.Add("-map_chapters");
            args.Add("-1");
        }

        foreach (OutputStreamPlan stream in OutputStreams)
        {
            args.Add("-map");
            args.Add(stream.MapSelector);
            args.AddRange(stream.CodecArgs);
            args.AddRange(stream.MetadataArgs);
        }

        if (includeProgressPipe)
        {
            args.Add("-progress");
            args.Add("pipe:1");
            args.Add("-nostats");
        }

        args.Add("-f");
        args.Add("matroska");
        args.Add(outputTarget);

        return args;
    }

    internal static string FormatSeconds(double seconds) =>
        seconds.ToString("0.######", CultureInfo.InvariantCulture);
}

/// <summary>
/// Single Source of Truth compiler turning a <see cref="DubProject"/> into a <see cref="PipelineSpec"/>
/// used identically for both live preview and final MKV export.
/// </summary>
public sealed class MediaPipelineCompiler
{
    public PipelineSpec Compile(DubProject project, PipelineCompileOptions options)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(options);

        if (string.IsNullOrWhiteSpace(options.WorkingDirectory))
        {
            throw new ArgumentException("WorkingDirectory must not be empty.", nameof(options));
        }

        List<OutputTrackConfig> enabledTracks = project.OutputTracks
            .Where(t => t.IsEnabled)
            .OrderBy(t => t.Order)
            .ToList();

        if (enabledTracks.Count == 0)
        {
            throw new InvalidOperationException("At least one output track must be enabled.");
        }

        if (options.PreviewCompare is not null && options.PreviewSeekTime is null)
        {
            throw new InvalidOperationException("PreviewCompare is strictly preview-only and cannot be used during MKV export.");
        }

        TimeSpan startTime = options.PreviewSeekTime is { TotalSeconds: > 0 } seek ? seek : TimeSpan.Zero;
        bool isPreview = options.PreviewSeekTime is not null;

        var inputs = new List<PipelineInput>();
        var inputLookup = new Dictionary<InputKey, int>();
        var subtitlePreparations = new List<SubtitlePreparationTask>();
        var filterChains = new List<string>();
        var outputStreams = new List<OutputStreamPlan>();
        var outputTypeCounters = new Dictionary<char, int>();
        var streamSplits = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        MediaSource? comparePrimSource = project.PrimarySource;
        MediaTrack? comparePrimVideo = comparePrimSource?.Tracks.FirstOrDefault(t => t.Type == MediaTrackType.Video);
        AdditionalMediaSource? compareAddSource = options.PreviewCompare is { VideoMode: not PreviewVideoCompareMode.None } vcmp
            ? (vcmp.AdditionalSourceIdForVideo is { } vidSrcId
                ? project.AdditionalSources.FirstOrDefault(a => a.Source.Id == vidSrcId)
                : project.AdditionalSources.FirstOrDefault())
            : null;
        MediaTrack? compareAddVideo = compareAddSource?.Source.Tracks.FirstOrDefault(t => t.Type == MediaTrackType.Video);
        bool videoCompareActive = isPreview &&
                                  options.PreviewCompare is { VideoMode: not PreviewVideoCompareMode.None } &&
                                  comparePrimSource is not null &&
                                  comparePrimVideo is not null &&
                                  compareAddSource is not null &&
                                  compareAddVideo is not null;

        int? chapterInputIndex = null;
        if (project.PrimarySource is not null)
        {
            bool primaryUsed = enabledTracks.Any(t => t.SourceId == project.PrimarySource.Id);
            bool hasChapters = options.CopyChapters && project.PrimarySource.Chapters.Count > 0;
            bool primaryNeededForGapFill = enabledTracks.Any(t =>
                t.SourceId != project.PrimarySource.Id &&
                project.ResolveTrack(t) is { Track.Type: MediaTrackType.Audio } &&
                project.GetEffectiveSync(t).FillGapsWithPrimaryAudio);

            if (primaryUsed || hasChapters || primaryNeededForGapFill || videoCompareActive)
            {
                int primaryIndex = GetOrAddInput(
                    inputs,
                    inputLookup,
                    project.PrimarySource.FilePath,
                    startTime > TimeSpan.FromMilliseconds(0.5) ? startTime : null,
                    null,
                    null);

                if (hasChapters)
                {
                    chapterInputIndex = primaryIndex;
                }
            }
        }

        foreach (OutputTrackConfig config in enabledTracks)
        {
            (MediaSource Source, MediaTrack Track)? resolved = project.ResolveTrack(config);
            if (resolved is null)
            {
                throw new InvalidOperationException(
                    $"Output track {config.Id} references missing source {config.SourceId} stream {config.SourceStreamIndex}.");
            }

            (MediaSource source, MediaTrack track) = resolved.Value;
            if (videoCompareActive && track.Type == MediaTrackType.Video)
            {
                // Replaced by synchronized dual-video comparison stream in preview-only mode
                continue;
            }
            SyncSettings sync = project.GetEffectiveSync(config);
            SyncMath.ValidateStretchFactor(sync.StretchFactor);

            char typeChar = GetStreamTypeChar(track.Type);
            int typeOutIdx = outputTypeCounters.GetValueOrDefault(typeChar);
            outputTypeCounters[typeChar] = typeOutIdx + 1;

            (TimeSpan? inputSeek, double remainingDelayMs) = ComputeInputTiming(startTime, sync);

            string? volumeFilter = track.Type == MediaTrackType.Audio
                ? BuildVolumeFilter(config)
                : null;

            (MediaSource PrimSrc, MediaTrack PrimAudio)? gapFallback = ResolvePrimaryFallbackAudio(project, source, sync);
            bool needsAudioGraph = track.Type == MediaTrackType.Audio && (
                sync.HasStretch ||
                volumeFilter is not null ||
                HasMultipleActiveSegments(startTime, sync) ||
                (gapFallback is not null && HasMissingAudioGap(project.PrimarySource!, source, track, sync, startTime)));

            if (track.IsTextSubtitle && !sync.IsIdentity)
            {
                string ext = GetSubtitleFileExtension(track.CodecName);
                string preparedPath = Path.Combine(options.WorkingDirectory, $"sub_{config.Id:N}{ext}");
                subtitlePreparations.Add(new SubtitlePreparationTask(
                    SourceFilePath: source.FilePath,
                    SourceStreamIndex: track.StreamIndex,
                    CodecName: track.CodecName,
                    OutputPath: preparedPath,
                    Sync: sync));

                int subInputIdx = GetOrAddInput(
                    inputs,
                    inputLookup,
                    preparedPath,
                    startTime > TimeSpan.FromMilliseconds(0.5) ? startTime : null,
                    null,
                    null);

                outputStreams.Add(new OutputStreamPlan(
                    Config: config,
                    SourceTrack: track,
                    MapSelector: $"{subInputIdx}:0",
                    StreamTypeChar: typeChar,
                    TypeOutputIndex: typeOutIdx,
                    CodecArgs: [$"-c:{typeChar}:{typeOutIdx}", "copy"],
                    MetadataArgs: BuildMetadataArgs(config, typeChar, typeOutIdx)));
            }
            else if (needsAudioGraph)
            {
                string outPad = $"[aout_{typeOutIdx}]";
                AddAudioFilterChainsForSync(
                    project: project,
                    source: source,
                    track: track,
                    sync: sync,
                    startTime: startTime,
                    outputPad: outPad,
                    uniqueTag: $"out_{typeOutIdx}",
                    options: options,
                    inputs: inputs,
                    inputLookup: inputLookup,
                    filterChains: filterChains,
                    streamSplits: streamSplits,
                    extraTailFilter: null,
                    volumeFilter: volumeFilter);

                outputStreams.Add(new OutputStreamPlan(
                    Config: config,
                    SourceTrack: track,
                    MapSelector: outPad,
                    StreamTypeChar: typeChar,
                    TypeOutputIndex: typeOutIdx,
                    CodecArgs: BuildAudioEncodeArgs(typeOutIdx, options.EffectiveAudioOptions),
                    MetadataArgs: BuildMetadataArgs(config, typeChar, typeOutIdx)));
            }
            else
            {
                TimeSpan? itsoffset = remainingDelayMs > 0.5
                    ? TimeSpan.FromMilliseconds(remainingDelayMs)
                    : null;
                double? itsscale = track.Type == MediaTrackType.Subtitle && !track.IsTextSubtitle && sync.HasStretch
                    ? sync.StretchFactor
                    : null;

                int copyInputIdx = GetOrAddInput(
                    inputs,
                    inputLookup,
                    source.FilePath,
                    inputSeek,
                    itsoffset,
                    itsscale);

                outputStreams.Add(new OutputStreamPlan(
                    Config: config,
                    SourceTrack: track,
                    MapSelector: $"{copyInputIdx}:{track.StreamIndex}",
                    StreamTypeChar: typeChar,
                    TypeOutputIndex: typeOutIdx,
                    CodecArgs: [$"-c:{typeChar}:{typeOutIdx}", "copy"],
                    MetadataArgs: BuildMetadataArgs(config, typeChar, typeOutIdx)));
            }
        }

        PreviewVideoCompareMode activeVideoMode = PreviewVideoCompareMode.None;
        double? videoAspectOverride = null;

        if (options.PreviewCompare is { } compare)
        {
            if (compare.LeftOutputTrackId is not null && compare.RightOutputTrackId is not null)
            {
                AppendCompareAudioStream(
                    project,
                    compare,
                    startTime,
                    options,
                    inputs,
                    inputLookup,
                    filterChains,
                    streamSplits,
                    outputStreams,
                    outputTypeCounters);
            }

            if (videoCompareActive)
            {
                (activeVideoMode, videoAspectOverride) = AppendCompareVideoStream(
                    comparePrimSource!,
                    comparePrimVideo!,
                    compareAddSource!,
                    compareAddVideo!,
                    compare.VideoMode,
                    startTime,
                    inputs,
                    inputLookup,
                    filterChains,
                    outputStreams,
                    outputTypeCounters);
            }
        }

        ResolveStreamSplits(streamSplits, filterChains);
        string? filterComplex = filterChains.Count > 0 ? string.Join(';', filterChains) : null;

        return new PipelineSpec(
            Inputs: inputs,
            FilterComplex: filterComplex,
            SubtitlePreparations: subtitlePreparations,
            OutputStreams: outputStreams,
            ChapterInputIndex: chapterInputIndex,
            IsPreview: isPreview,
            VideoCompareMode: activeVideoMode,
            PreviewVideoAspectOverride: videoAspectOverride);
    }

    private static void AppendCompareAudioStream(
        DubProject project,
        PreviewCompareOptions compare,
        TimeSpan startTime,
        PipelineCompileOptions options,
        List<PipelineInput> inputs,
        Dictionary<InputKey, int> inputLookup,
        List<string> filterChains,
        Dictionary<string, List<string>> streamSplits,
        List<OutputStreamPlan> outputStreams,
        Dictionary<char, int> outputTypeCounters)
    {
        OutputTrackConfig? leftCfg = project.OutputTracks.FirstOrDefault(t => t.Id == compare.LeftOutputTrackId);
        OutputTrackConfig? rightCfg = project.OutputTracks.FirstOrDefault(t => t.Id == compare.RightOutputTrackId);
        if (leftCfg is null || rightCfg is null)
        {
            return;
        }

        (MediaSource Source, MediaTrack Track)? leftResolved = project.ResolveTrack(leftCfg);
        (MediaSource Source, MediaTrack Track)? rightResolved = project.ResolveTrack(rightCfg);
        if (leftResolved is null || rightResolved is null ||
            leftResolved.Value.Track.Type != MediaTrackType.Audio ||
            rightResolved.Value.Track.Type != MediaTrackType.Audio)
        {
            return;
        }

        var compareChains = new List<string>();
        AddAudioFilterChainsForSync(
            project,
            leftResolved.Value.Source,
            leftResolved.Value.Track,
            project.GetEffectiveSync(leftCfg),
            startTime,
            "[cmp_l]",
            "cmp_l",
            options,
            inputs,
            inputLookup,
            compareChains,
            streamSplits,
            extraTailFilter: "aformat=sample_rates=48000:channel_layouts=mono",
            volumeFilter: BuildVolumeFilter(leftCfg));

        AddAudioFilterChainsForSync(
            project,
            rightResolved.Value.Source,
            rightResolved.Value.Track,
            project.GetEffectiveSync(rightCfg),
            startTime,
            "[cmp_r]",
            "cmp_r",
            options,
            inputs,
            inputLookup,
            compareChains,
            streamSplits,
            extraTailFilter: "aformat=sample_rates=48000:channel_layouts=mono",
            volumeFilter: BuildVolumeFilter(rightCfg));

        int compareAudioIdx = outputTypeCounters.GetValueOrDefault('a');
        outputTypeCounters['a'] = compareAudioIdx + 1;
        string outPad = $"[aout_cmp_{compareAudioIdx}]";

        filterChains.AddRange(compareChains);
        filterChains.Add($"[cmp_l][cmp_r]join=inputs=2:channel_layout=stereo{outPad}");

        var compareConfig = new OutputTrackConfig
        {
            SourceId = rightResolved.Value.Source.Id,
            SourceStreamIndex = rightResolved.Value.Track.StreamIndex,
            IsEnabled = true,
            Order = int.MaxValue,
            OutputLanguage = "mul",
            OutputTitle = "A/B Compare (L=Haupt / R=Zusatz)",
            IsDefault = false,
            IsForced = false
        };

        outputStreams.Add(new OutputStreamPlan(
            Config: compareConfig,
            SourceTrack: rightResolved.Value.Track,
            MapSelector: outPad,
            StreamTypeChar: 'a',
            TypeOutputIndex: compareAudioIdx,
            CodecArgs: BuildAudioEncodeArgs(compareAudioIdx, options.EffectiveAudioOptions),
            MetadataArgs: BuildMetadataArgs(compareConfig, 'a', compareAudioIdx)));
    }

    private static (PreviewVideoCompareMode Mode, double? AspectOverride) AppendCompareVideoStream(
        MediaSource primarySource,
        MediaTrack primaryVideo,
        AdditionalMediaSource additionalEntry,
        MediaTrack additionalVideo,
        PreviewVideoCompareMode videoMode,
        TimeSpan startTime,
        List<PipelineInput> inputs,
        Dictionary<InputKey, int> inputLookup,
        List<string> filterChains,
        List<OutputStreamPlan> outputStreams,
        Dictionary<char, int> outputTypeCounters)
    {
        int rawW = primaryVideo.Width is > 0 ? primaryVideo.Width.Value : 640;
        int rawH = primaryVideo.Height is > 0 ? primaryVideo.Height.Value : 360;
        int maxH = videoMode == PreviewVideoCompareMode.SideBySide ? 540 : 480;
        int halfH = Math.Clamp(rawH, 240, maxH);
        halfH = halfH % 2 == 0 ? halfH : halfH - 1;
        int halfW = Math.Clamp((int)Math.Round(halfH * (rawW / (double)rawH) / 2.0) * 2, 320, 960);

        string fpsExpr = ResolveFpsFilterExpression(primaryVideo);
        string normTail = string.Create(
            CultureInfo.InvariantCulture,
            $"fps=fps={fpsExpr},scale={halfW}:{halfH}:force_original_aspect_ratio=decrease,pad={halfW}:{halfH}:(ow-iw)/2:(oh-ih)/2:color=black,setsar=1,format=yuv420p");

        // Primary video stream normalized to halfW x halfH @ target fps
        int primInputIdx = GetOrAddInput(
            inputs,
            inputLookup,
            primarySource.FilePath,
            startTime > TimeSpan.FromMilliseconds(0.5) ? startTime : null,
            null,
            null);
        const string primOutPad = "[vcmp_prim]";
        filterChains.Add($"[{primInputIdx}:{primaryVideo.StreamIndex}]setpts=PTS-STARTPTS,{normTail}{primOutPad}");

        // Additional video stream aligned 1:1 with the same sync segments & gaps as audio
        const string secOutPad = "[vcmp_sec]";
        AddVideoFilterChainsForSync(
            primarySource,
            additionalEntry.Source,
            additionalVideo,
            additionalEntry.Sync,
            startTime,
            secOutPad,
            halfW,
            halfH,
            fpsExpr,
            normTail,
            inputs,
            inputLookup,
            filterChains);

        int videoOutIdx = outputTypeCounters.GetValueOrDefault('v');
        outputTypeCounters['v'] = videoOutIdx + 1;
        string finalPad = $"[vout_cmp_{videoOutIdx}]";
        string stackFilter = videoMode == PreviewVideoCompareMode.SideBySide ? "hstack" : "vstack";
        filterChains.Add($"{primOutPad}{secOutPad}{stackFilter}=inputs=2:shortest=1{finalPad}");

        var dummyConfig = new OutputTrackConfig
        {
            SourceId = primarySource.Id,
            SourceStreamIndex = primaryVideo.StreamIndex,
            IsEnabled = true,
            Order = -1,
            OutputLanguage = primaryVideo.Language,
            OutputTitle = videoMode switch
            {
                PreviewVideoCompareMode.SideBySide => "Video Compare (Nebeneinander)",
                PreviewVideoCompareMode.TopBottom => "Video Compare (Übereinander)",
                _ => "Video Compare (Maus-Wipe)"
            },
            IsDefault = true
        };

        outputStreams.Insert(0, new OutputStreamPlan(
            Config: dummyConfig,
            SourceTrack: primaryVideo,
            MapSelector: finalPad,
            StreamTypeChar: 'v',
            TypeOutputIndex: videoOutIdx,
            CodecArgs:
            [
                $"-c:v:{videoOutIdx}", "libx264",
                "-preset", "ultrafast",
                "-tune", "zerolatency",
                "-crf", "23",
                "-pix_fmt", "yuv420p"
            ],
            MetadataArgs: BuildMetadataArgs(dummyConfig, 'v', videoOutIdx)));

        double? aspectOverride = videoMode == PreviewVideoCompareMode.OverlayWipe
            ? halfW / (double)halfH
            : null;
        return (videoMode, aspectOverride);
    }

    private static string ResolveFpsFilterExpression(MediaTrack videoTrack)
    {
        if (!string.IsNullOrWhiteSpace(videoTrack.FrameRateRaw) && videoTrack.FrameRateRaw.Contains('/'))
        {
            string[] parts = videoTrack.FrameRateRaw.Split('/');
            if (parts.Length == 2 &&
                double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double num) &&
                double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double den) &&
                den > 0 && num / den is > 10.0 and < 121.0)
            {
                return videoTrack.FrameRateRaw.Trim();
            }
        }

        if (videoTrack.FrameRate is { } fps && fps is > 10.0 and < 121.0)
        {
            return fps.ToString("0.###", CultureInfo.InvariantCulture);
        }

        return "24000/1001";
    }

    private static void AddVideoFilterChainsForSync(
        MediaSource primarySource,
        MediaSource additionalSource,
        MediaTrack videoTrack,
        SyncSettings sync,
        TimeSpan startTime,
        string outputPad,
        int halfW,
        int halfH,
        string fpsExpr,
        string normTail,
        List<PipelineInput> inputs,
        Dictionary<InputKey, int> inputLookup,
        List<string> filterChains)
    {
        List<SyncSegment> activeSegs = sync.GetSegments()
            .Where(s => s.MasterEnd is null || s.MasterEnd > startTime)
            .Select(s => s.MasterStart < startTime ? s with { MasterStart = startTime } : s)
            .ToList();

        (TimeSpan? baseSeek, List<TimelineAudioPiece> pieces) = ComputeTimelinePieces(
            primarySource,
            additionalSource,
            videoTrack,
            sync,
            startTime,
            activeSegs,
            fillGaps: true);

        int dubCount = pieces.Count(p => !p.IsPrimaryGap);
        if (dubCount == 1 && pieces.Count == 1 && pieces[0].SilenceDelayMs == 0 && pieces[0].TrimStartSec <= 0.001 && pieces[0].TrimEndSec is null)
        {
            int singleInIdx = GetOrAddInput(inputs, inputLookup, additionalSource.FilePath, baseSeek, null, null);
            string ptsExpr = sync.HasStretch
                ? string.Create(CultureInfo.InvariantCulture, $"setpts=(PTS-STARTPTS)*{sync.StretchFactor:0.########}")
                : "setpts=PTS-STARTPTS";
            filterChains.Add($"[{singleInIdx}:{videoTrack.StreamIndex}]{ptsExpr},{normTail}{outputPad}");
            return;
        }

        string[] dubSplitPads = [];
        if (dubCount > 0)
        {
            int secInIdx = GetOrAddInput(inputs, inputLookup, additionalSource.FilePath, baseSeek, null, null);
            string ptsExpr = sync.HasStretch
                ? string.Create(CultureInfo.InvariantCulture, $"setpts=(PTS-STARTPTS)*{sync.StretchFactor:0.########}")
                : "setpts=PTS-STARTPTS";
            string basePrepPad = "[vcmp_sec_prep]";
            filterChains.Add($"[{secInIdx}:{videoTrack.StreamIndex}]{ptsExpr},{normTail}{basePrepPad}");

            if (dubCount == 1)
            {
                dubSplitPads = [basePrepPad];
            }
            else
            {
                dubSplitPads = Enumerable.Range(0, dubCount)
                    .Select(i => $"[vsegin_{i}]")
                    .ToArray();
                filterChains.Add($"{basePrepPad}split={dubCount}{string.Concat(dubSplitPads)}");
            }
        }

        var concatInputs = new List<string>(pieces.Count * 2);
        int dubIdx = 0;

        for (int pIdx = 0; pIdx < pieces.Count; pIdx++)
        {
            TimelineAudioPiece piece = pieces[pIdx];
            if (piece.IsPrimaryGap)
            {
                double gapDur = Math.Max(0.04, piece.GapMasterEndSec - piece.GapMasterStartSec);
                string gapPad = $"[vgap_{pIdx}]";
                filterChains.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"color=c=#12141A:s={halfW}x{halfH}:r={fpsExpr}:d={gapDur:0.######},setsar=1,format=yuv420p{gapPad}"));
                concatInputs.Add(gapPad);
                continue;
            }

            if (piece.SilenceDelayMs > 0)
            {
                double delayDur = Math.Max(0.04, piece.SilenceDelayMs / 1000.0);
                string prePad = $"[vdelay_{pIdx}]";
                filterChains.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"color=c=#12141A:s={halfW}x{halfH}:r={fpsExpr}:d={delayDur:0.######},setsar=1,format=yuv420p{prePad}"));
                concatInputs.Add(prePad);
            }

            string srcPad = dubSplitPads[dubIdx++];
            string piecePad = $"[vpiece_{pIdx}]";
            string trimFilter = piece.TrimEndSec is { } trimEnd
                ? string.Create(CultureInfo.InvariantCulture, $"trim=start={piece.TrimStartSec:0.######}:end={trimEnd:0.######},setpts=PTS-STARTPTS")
                : string.Create(CultureInfo.InvariantCulture, $"trim=start={piece.TrimStartSec:0.######},setpts=PTS-STARTPTS");
            filterChains.Add($"{srcPad}{trimFilter}{piecePad}");
            concatInputs.Add(piecePad);
        }

        if (concatInputs.Count == 1)
        {
            string onlyPad = concatInputs[0];
            filterChains[^1] = filterChains[^1][..^onlyPad.Length] + outputPad;
        }
        else
        {
            filterChains.Add($"{string.Concat(concatInputs)}concat=n={concatInputs.Count}:v=1:a=0{outputPad}");
        }
    }

    private static bool HasMultipleActiveSegments(TimeSpan startTime, SyncSettings sync)
    {
        if (!sync.HasCuts) return false;
        int activeCount = 0;
        foreach (SyncSegment seg in sync.GetSegments())
        {
            if (seg.MasterEnd is null || seg.MasterEnd > startTime)
            {
                activeCount++;
                if (activeCount >= 2) return true;
            }
        }

        return false;
    }

    private static (MediaSource PrimarySource, MediaTrack PrimaryAudio)? ResolvePrimaryFallbackAudio(
        DubProject project,
        MediaSource source,
        SyncSettings sync)
    {
        if (source.IsPrimary || !sync.FillGapsWithPrimaryAudio || project.PrimarySource is null)
        {
            return null;
        }

        OutputTrackConfig? enabledPrim = project.OutputTracks
            .Where(t => t.IsEnabled && t.SourceId == project.PrimarySource.Id)
            .OrderBy(t => t.Order)
            .FirstOrDefault(t => project.ResolveTrack(t)?.Track.Type == MediaTrackType.Audio);

        MediaTrack? primAudio = enabledPrim is not null
            ? project.ResolveTrack(enabledPrim)!.Value.Track
            : project.PrimarySource.Tracks.FirstOrDefault(t => t.Type == MediaTrackType.Audio);

        return primAudio is not null ? (project.PrimarySource, primAudio) : null;
    }

    private static bool HasMissingAudioGap(
        MediaSource primarySource,
        MediaSource dubSource,
        MediaTrack dubTrack,
        SyncSettings sync,
        TimeSpan startTime)
    {
        List<SyncSegment> activeSegs = sync.GetSegments()
            .Where(s => s.MasterEnd is null || s.MasterEnd > startTime)
            .Select(s => s.MasterStart < startTime ? s with { MasterStart = startTime } : s)
            .ToList();

        if (activeSegs.Count == 0)
        {
            return true;
        }

        double s = sync.StretchFactor;
        double? prevEndSrcSec = null;
        double? lastActualStartSrc = null;
        double lastDubStartMasterSec = startTime.TotalSeconds;

        foreach (SyncSegment seg in activeSegs)
        {
            double segStartSec = seg.MasterStart.TotalSeconds;
            double offsetSec = seg.OffsetMs / 1000.0;
            double desiredStartSrc = (segStartSec - offsetSec) / s;

            double actualStartSrc;
            double gapSec = 0.0;
            if (prevEndSrcSec is { } prevEnd)
            {
                if (desiredStartSrc < prevEnd)
                {
                    actualStartSrc = prevEnd;
                    gapSec = (prevEnd - desiredStartSrc) * s;
                }
                else
                {
                    actualStartSrc = desiredStartSrc;
                }
            }
            else if (desiredStartSrc < 0)
            {
                actualStartSrc = 0.0;
                gapSec = (-desiredStartSrc) * s;
            }
            else
            {
                actualStartSrc = desiredStartSrc;
            }

            if (gapSec > 0.02)
            {
                return true;
            }

            if (seg.MasterEnd is { } endM)
            {
                double segDur = Math.Max(0.01, (endM.TotalSeconds - segStartSec) - gapSec);
                prevEndSrcSec = actualStartSrc + (segDur / s);
            }
            else
            {
                lastActualStartSrc = actualStartSrc;
                lastDubStartMasterSec = segStartSec + gapSec;
            }
        }

        double? primDurSec = primarySource.Duration?.TotalSeconds;
        double? dubDurSec = (dubSource.Duration ?? dubTrack.Duration)?.TotalSeconds;
        if (lastActualStartSrc is { } lastSrc && primDurSec is { } pDur && dubDurSec is { } dDur)
        {
            double dubEndMaster = lastDubStartMasterSec + Math.Max(0.0, dDur - lastSrc) * s;
            if (pDur - dubEndMaster > 0.25 && dubEndMaster >= startTime.TotalSeconds - 0.1)
            {
                return true;
            }
        }

        return false;
    }

    private sealed record TimelineAudioPiece(
        bool IsPrimaryGap,
        double GapMasterStartSec,
        double GapMasterEndSec,
        double TrimStartSec,
        double? TrimEndSec,
        long SilenceDelayMs);

    private static string AcquireStreamPad(
        Dictionary<string, List<string>> streamSplits,
        int inputIndex,
        int streamIndex,
        string uniqueTag)
    {
        string raw = $"[{inputIndex}:{streamIndex}]";
        if (!streamSplits.TryGetValue(raw, out List<string>? pads))
        {
            pads = [];
            streamSplits[raw] = pads;
        }

        string token = $"[src_{inputIndex}_{streamIndex}_{uniqueTag}_{pads.Count}]";
        pads.Add(token);
        return token;
    }

    private static void ResolveStreamSplits(
        Dictionary<string, List<string>> streamSplits,
        List<string> filterChains)
    {
        var splitPrefixes = new List<string>();
        foreach ((string raw, List<string> consumers) in streamSplits)
        {
            if (consumers.Count == 1)
            {
                string single = consumers[0];
                for (int i = 0; i < filterChains.Count; i++)
                {
                    filterChains[i] = filterChains[i].Replace(single, raw, StringComparison.Ordinal);
                }
            }
            else if (consumers.Count > 1)
            {
                splitPrefixes.Add($"{raw}asplit={consumers.Count}{string.Concat(consumers)}");
            }
        }

        if (splitPrefixes.Count > 0)
        {
            filterChains.InsertRange(0, splitPrefixes);
        }
    }

    private static void AddAudioFilterChainsForSync(
        DubProject project,
        MediaSource source,
        MediaTrack track,
        SyncSettings sync,
        TimeSpan startTime,
        string outputPad,
        string uniqueTag,
        PipelineCompileOptions options,
        List<PipelineInput> inputs,
        Dictionary<InputKey, int> inputLookup,
        List<string> filterChains,
        Dictionary<string, List<string>> streamSplits,
        string? extraTailFilter,
        string? volumeFilter = null)
    {
        List<SyncSegment> activeSegs = sync.GetSegments()
            .Where(s => s.MasterEnd is null || s.MasterEnd > startTime)
            .Select(s => s.MasterStart < startTime ? s with { MasterStart = startTime } : s)
            .ToList();

        (MediaSource PrimSrc, MediaTrack PrimAudio)? gapFallback = ResolvePrimaryFallbackAudio(project, source, sync);
        bool fillGaps = gapFallback is not null && HasMissingAudioGap(project.PrimarySource!, source, track, sync, startTime);

        if (activeSegs.Count <= 1 && !fillGaps)
        {
            SyncSettings effectiveSingle = activeSegs.Count == 1
                ? new SyncSettings(activeSegs[0].OffsetMs, sync.StretchFactor, sync.StretchMode)
                : sync;

            (TimeSpan? inputSeek, double remainingDelayMs) = ComputeInputTiming(startTime, effectiveSingle);
            int audioInputIdx = GetOrAddInput(inputs, inputLookup, source.FilePath, inputSeek, null, null);
            string chain = BuildAudioFilterChain(
                audioInputIdx,
                track.StreamIndex,
                outputPad,
                track,
                effectiveSingle,
                remainingDelayMs,
                options,
                extraTailFilter,
                volumeFilter);

            string rawPad = $"[{audioInputIdx}:{track.StreamIndex}]";
            string trackedPad = AcquireStreamPad(streamSplits, audioInputIdx, track.StreamIndex, uniqueTag);
            filterChains.Add(trackedPad + chain[rawPad.Length..]);
            return;
        }

        (TimeSpan? baseSeek, List<TimelineAudioPiece> pieces) = ComputeTimelinePieces(
            project.PrimarySource,
            source,
            track,
            sync,
            startTime,
            activeSegs,
            fillGaps);

        int dubCount = pieces.Count(p => !p.IsPrimaryGap);
        string[] dubSplitPads = [];
        if (dubCount > 0)
        {
            int inputIdx = GetOrAddInput(inputs, inputLookup, source.FilePath, baseSeek, null, null);
            string dubSrcPad = AcquireStreamPad(streamSplits, inputIdx, track.StreamIndex, $"{uniqueTag}_dub");

            List<string> sourceFilters = BuildStretchFilters(track, sync, options);
            if (!string.IsNullOrWhiteSpace(volumeFilter))
            {
                sourceFilters.Add(volumeFilter);
            }

            string splitSourcePad;
            if (sourceFilters.Count > 0)
            {
                string strPad = $"[str_{uniqueTag}]";
                filterChains.Add($"{dubSrcPad}{string.Join(',', sourceFilters)}{strPad}");
                splitSourcePad = strPad;
            }
            else
            {
                splitSourcePad = dubSrcPad;
            }

            if (dubCount == 1)
            {
                dubSplitPads = [splitSourcePad];
            }
            else
            {
                dubSplitPads = Enumerable.Range(0, dubCount)
                    .Select(i => $"[segin_{uniqueTag}_{i}]")
                    .ToArray();
                filterChains.Add($"{splitSourcePad}asplit={dubCount}{string.Concat(dubSplitPads)}");
            }
        }

        int targetRate = track.SampleRate is > 0 ? track.SampleRate.Value : 48000;
        string targetLayout = track.Channels switch
        {
            1 => "mono",
            6 => "5.1",
            8 => "7.1",
            _ => "stereo"
        };
        string concatNorm = fillGaps
            ? $"aresample={targetRate},aformat=sample_rates={targetRate}:channel_layouts={targetLayout}"
            : string.Empty;

        int? primInputIdx = null;
        if (pieces.Any(p => p.IsPrimaryGap) && gapFallback is { } fb)
        {
            primInputIdx = GetOrAddInput(
                inputs,
                inputLookup,
                fb.PrimSrc.FilePath,
                startTime > TimeSpan.FromMilliseconds(0.5) ? startTime : null,
                null,
                null);
        }

        var concatInputs = new List<string>(pieces.Count);
        int dubPieceIdx = 0;

        for (int pIdx = 0; pIdx < pieces.Count; pIdx++)
        {
            TimelineAudioPiece piece = pieces[pIdx];
            string pieceOutPad = $"[segout_{uniqueTag}_{pIdx}]";

            if (piece.IsPrimaryGap && primInputIdx is { } pIn && gapFallback is { } fallbackPrim)
            {
                string primSrcPad = AcquireStreamPad(streamSplits, pIn, fallbackPrim.PrimAudio.StreamIndex, $"{uniqueTag}_prim_{pIdx}");
                double relStart = Math.Max(0.0, piece.GapMasterStartSec - startTime.TotalSeconds);
                double relEnd = Math.Max(relStart + 0.01, piece.GapMasterEndSec - startTime.TotalSeconds);
                filterChains.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"{primSrcPad}atrim=start={relStart:0.######}:end={relEnd:0.######},asetpts=PTS-STARTPTS,{concatNorm}{pieceOutPad}"));
            }
            else
            {
                string srcPad = dubSplitPads[dubPieceIdx++];
                var segFilters = new List<string>();
                if (piece.TrimEndSec is { } trimEnd)
                {
                    segFilters.Add(string.Create(CultureInfo.InvariantCulture, $"atrim=start={piece.TrimStartSec:0.######}:end={trimEnd:0.######}"));
                }
                else
                {
                    segFilters.Add(string.Create(CultureInfo.InvariantCulture, $"atrim=start={piece.TrimStartSec:0.######}"));
                }

                segFilters.Add("asetpts=PTS-STARTPTS");
                if (piece.SilenceDelayMs > 0)
                {
                    segFilters.Add(string.Create(CultureInfo.InvariantCulture, $"adelay=delays={piece.SilenceDelayMs}:all=1"));
                }

                if (!string.IsNullOrEmpty(concatNorm))
                {
                    segFilters.Add(concatNorm);
                }

                filterChains.Add($"{srcPad}{string.Join(',', segFilters)}{pieceOutPad}");
            }

            concatInputs.Add(pieceOutPad);
        }

        if (concatInputs.Count == 1)
        {
            string onlyPad = concatInputs[0];
            if (string.IsNullOrWhiteSpace(extraTailFilter))
            {
                filterChains[^1] = filterChains[^1][..^onlyPad.Length] + outputPad;
            }
            else
            {
                filterChains.Add($"{onlyPad}{extraTailFilter}{outputPad}");
            }
        }
        else if (string.IsNullOrWhiteSpace(extraTailFilter))
        {
            filterChains.Add($"{string.Concat(concatInputs)}concat=n={concatInputs.Count}:v=0:a=1{outputPad}");
        }
        else
        {
            string joinedPad = $"[concat_{uniqueTag}]";
            filterChains.Add($"{string.Concat(concatInputs)}concat=n={concatInputs.Count}:v=0:a=1{joinedPad}");
            filterChains.Add($"{joinedPad}{extraTailFilter}{outputPad}");
        }
    }

    internal static (TimeSpan? InputSeek, double RemainingDelayMs) ComputeInputTiming(TimeSpan startTime, SyncSettings sync)
    {
        double sourceSeekSeconds = SyncMath.ToSourceTime(startTime, sync).TotalSeconds;
        if (sourceSeekSeconds > 0.0005)
        {
            return (TimeSpan.FromSeconds(sourceSeekSeconds), 0.0);
        }

        double activeOffsetMs = sync.GetEffectiveOffsetMsAt(startTime);
        double remainingDelayMs = activeOffsetMs - startTime.TotalMilliseconds;
        return (null, remainingDelayMs > 0.5 ? remainingDelayMs : 0.0);
    }

    internal static string BuildAudioFilterChain(
        int inputIndex,
        int streamIndex,
        string outputPad,
        MediaTrack track,
        SyncSettings sync,
        double remainingDelayMs,
        PipelineCompileOptions options,
        string? extraTailFilter = null,
        string? volumeFilter = null)
    {
        List<string> filters = sync.HasStretch
            ? BuildStretchFilters(track, sync, options)
            : [];

        if (!string.IsNullOrWhiteSpace(volumeFilter))
        {
            filters.Add(volumeFilter);
        }

        if (remainingDelayMs > 0.5)
        {
            long delayRounded = (long)Math.Round(remainingDelayMs, MidpointRounding.AwayFromZero);
            if (delayRounded > 0)
            {
                filters.Add(string.Create(CultureInfo.InvariantCulture, $"adelay=delays={delayRounded}:all=1"));
            }
        }

        if (!string.IsNullOrWhiteSpace(extraTailFilter))
        {
            filters.Add(extraTailFilter);
        }

        return $"[{inputIndex}:{streamIndex}]{string.Join(',', filters)}{outputPad}";
    }

    private static string? BuildVolumeFilter(OutputTrackConfig config) =>
        config.HasActiveVolumeAdjustment
            ? string.Create(CultureInfo.InvariantCulture, $"volume={config.VolumeGainFactor:0.###}")
            : null;

    private static (TimeSpan? BaseSeek, List<TimelineAudioPiece> Pieces) ComputeTimelinePieces(
        MediaSource? primarySource,
        MediaSource source,
        MediaTrack track,
        SyncSettings sync,
        TimeSpan startTime,
        IReadOnlyList<SyncSegment> activeSegs,
        bool fillGaps)
    {
        double s = sync.StretchFactor;
        var pieces = new List<TimelineAudioPiece>();
        double? primDurSec = primarySource?.Duration?.TotalSeconds;
        double? dubDurSec = (source.Duration ?? track.Duration)?.TotalSeconds;

        double minNonNegSrc = double.MaxValue;
        double? prevEndSrcSec = null;

        var computed = new List<(SyncSegment Seg, double SegStartSec, double ActualStartSrc, double GapSec)>(activeSegs.Count);
        foreach (SyncSegment seg in activeSegs)
        {
            double segStartSec = seg.MasterStart.TotalSeconds;
            double offsetSec = seg.OffsetMs / 1000.0;
            double desiredStartSrc = (segStartSec - offsetSec) / s;

            double actualStartSrc;
            double gapSec = 0.0;
            if (prevEndSrcSec is { } prevEnd)
            {
                if (desiredStartSrc < prevEnd)
                {
                    actualStartSrc = prevEnd;
                    gapSec = (prevEnd - desiredStartSrc) * s;
                }
                else
                {
                    actualStartSrc = desiredStartSrc;
                }
            }
            else if (desiredStartSrc < 0)
            {
                actualStartSrc = 0.0;
                gapSec = (-desiredStartSrc) * s;
            }
            else
            {
                actualStartSrc = desiredStartSrc;
            }

            if (actualStartSrc >= 0.0 && actualStartSrc < minNonNegSrc)
            {
                minNonNegSrc = actualStartSrc;
            }

            computed.Add((seg, segStartSec, actualStartSrc, gapSec));

            if (seg.MasterEnd is { } endM)
            {
                double segDur = Math.Max(0.01, (endM.TotalSeconds - segStartSec) - gapSec);
                prevEndSrcSec = actualStartSrc + (segDur / s);
            }
        }

        double baseSeekSec = minNonNegSrc < double.MaxValue ? minNonNegSrc : 0.0;
        TimeSpan? baseSeek = baseSeekSec > 0.0005 ? TimeSpan.FromSeconds(baseSeekSec) : null;

        for (int j = 0; j < computed.Count; j++)
        {
            (SyncSegment seg, double segStartSec, double actualStartSrc, double gapSec) = computed[j];
            long gapMs = (long)Math.Round(gapSec * 1000.0, MidpointRounding.AwayFromZero);

            bool fillThisGap = fillGaps && gapSec > 0.02;
            if (fillThisGap)
            {
                pieces.Add(new TimelineAudioPiece(
                    IsPrimaryGap: true,
                    GapMasterStartSec: segStartSec,
                    GapMasterEndSec: segStartSec + gapSec,
                    TrimStartSec: 0,
                    TrimEndSec: null,
                    SilenceDelayMs: 0));
            }

            double trimStart = Math.Max(0.0, (actualStartSrc - baseSeekSec) * s);
            long silenceDelayMs = (!fillThisGap && gapMs > 0) ? gapMs : 0;

            if (seg.MasterEnd is { } endM)
            {
                double segDurationMaster = Math.Max(0.01, (endM.TotalSeconds - segStartSec) - gapSec);
                double trimEnd = trimStart + segDurationMaster;
                pieces.Add(new TimelineAudioPiece(false, 0, 0, trimStart, trimEnd, silenceDelayMs));
            }
            else if (fillGaps && primDurSec is { } pDur && dubDurSec is { } dDur)
            {
                double dubStartMasterSec = segStartSec + gapSec;
                double availSrc = Math.Max(0.0, dDur - actualStartSrc);
                double dubEndMasterSec = dubStartMasterSec + (availSrc * s);

                if (pDur > dubEndMasterSec + 0.25)
                {
                    if (availSrc > 0.05)
                    {
                        double trimEnd = trimStart + (availSrc * s);
                        pieces.Add(new TimelineAudioPiece(false, 0, 0, trimStart, trimEnd, silenceDelayMs));
                    }

                    double tailGapStart = Math.Max(dubEndMasterSec, startTime.TotalSeconds);
                    if (pDur > tailGapStart + 0.02)
                    {
                        pieces.Add(new TimelineAudioPiece(true, tailGapStart, pDur, 0, null, 0));
                    }
                }
                else
                {
                    pieces.Add(new TimelineAudioPiece(false, 0, 0, trimStart, null, silenceDelayMs));
                }
            }
            else
            {
                pieces.Add(new TimelineAudioPiece(false, 0, 0, trimStart, null, silenceDelayMs));
            }
        }

        return (baseSeek, pieces);
    }

    private static List<string> BuildStretchFilters(
        MediaTrack track,
        SyncSettings sync,
        PipelineCompileOptions options)
    {
        var filters = new List<string>();
        if (!sync.HasStretch)
        {
            return filters;
        }

        double tempo = 1.0 / sync.StretchFactor;
        if (sync.StretchMode == StretchMode.SpeedAndPitch)
        {
            int sampleRate = track.SampleRate is > 0 ? track.SampleRate.Value : 48000;
            double adjustedRate = sampleRate / sync.StretchFactor;
            filters.Add(string.Create(CultureInfo.InvariantCulture, $"asetrate={adjustedRate:0.######}"));
            filters.Add(string.Create(CultureInfo.InvariantCulture, $"aresample={sampleRate}"));
        }
        else if (options.EffectiveAudioOptions.UseRubberbandWhenAvailable && options.HasRubberband)
        {
            filters.Add(string.Create(CultureInfo.InvariantCulture, $"rubberband=tempo={tempo:0.########}:pitchq=quality"));
        }
        else
        {
            filters.AddRange(BuildAtempoStages(tempo));
        }

        return filters;
    }

    internal static IReadOnlyList<string> BuildAtempoStages(double tempo)
    {
        var stages = new List<string>();
        double remaining = tempo;

        // Chain atempo=0.5 stages when tempo < 0.5 for full compatibility across encoders/filters.
        while (remaining < 0.5 - 1e-9)
        {
            stages.Add("atempo=0.5");
            remaining /= 0.5;
        }

        stages.Add(string.Create(CultureInfo.InvariantCulture, $"atempo={remaining:0.########}"));
        return stages;
    }

    private static IReadOnlyList<string> BuildAudioEncodeArgs(int audioOutputIndex, AudioExportOptions audio)
    {
        var args = new List<string>
        {
            $"-c:a:{audioOutputIndex}",
            audio.Codec
        };

        if (!audio.IsLossless && audio.BitrateKbps > 0)
        {
            args.Add($"-b:a:{audioOutputIndex}");
            args.Add($"{audio.BitrateKbps}k");
        }

        return args;
    }

    private static IReadOnlyList<string> BuildMetadataArgs(OutputTrackConfig config, char typeChar, int typeOutIdx)
    {
        var args = new List<string>();
        string specifier = $"{typeChar}:{typeOutIdx}";

        if (!string.IsNullOrWhiteSpace(config.OutputLanguage))
        {
            args.Add($"-metadata:s:{specifier}");
            args.Add($"language={config.OutputLanguage.Trim()}");
        }

        if (!string.IsNullOrWhiteSpace(config.OutputTitle))
        {
            args.Add($"-metadata:s:{specifier}");
            args.Add($"title={config.OutputTitle.Trim()}");
        }

        string disposition = (config.IsDefault, config.IsForced) switch
        {
            (true, true) => "default+forced",
            (true, false) => "default",
            (false, true) => "forced",
            (false, false) => "0"
        };

        args.Add($"-disposition:{specifier}");
        args.Add(disposition);

        return args;
    }

    private static int GetOrAddInput(
        List<PipelineInput> inputs,
        Dictionary<InputKey, int> lookup,
        string filePath,
        TimeSpan? seek,
        TimeSpan? itsoffset,
        double? itsscale)
    {
        var key = new InputKey(
            filePath,
            seek is { TotalMilliseconds: > 0.5 } s ? (long)Math.Round(s.TotalMilliseconds) : 0L,
            itsoffset is { TotalMilliseconds: > 0.5 } o ? (long)Math.Round(o.TotalMilliseconds) : 0L,
            itsscale is { } sc && Math.Abs(sc - 1.0) >= 1e-7 ? Math.Round(sc, 7) : 1.0);

        if (lookup.TryGetValue(key, out int existingIndex))
        {
            return existingIndex;
        }

        int newIndex = inputs.Count;
        inputs.Add(new PipelineInput(
            Index: newIndex,
            FilePath: filePath,
            SeekBeforeInput: seek,
            InputTimestampOffset: itsoffset,
            InputTimestampScale: itsscale));
        lookup[key] = newIndex;
        return newIndex;
    }

    private static char GetStreamTypeChar(MediaTrackType type) => type switch
    {
        MediaTrackType.Video => 'v',
        MediaTrackType.Audio => 'a',
        MediaTrackType.Subtitle => 's',
        MediaTrackType.Attachment => 't',
        MediaTrackType.Data => 'd',
        _ => throw new NotSupportedException($"Unsupported track type for pipeline mapping: {type}")
    };

    private static string GetSubtitleFileExtension(string codecName) =>
        codecName.Equals("ass", StringComparison.OrdinalIgnoreCase) ||
        codecName.Equals("ssa", StringComparison.OrdinalIgnoreCase)
            ? ".ass"
            : ".srt";

    private readonly record struct InputKey(
        string FilePath,
        long SeekMsRounded,
        long ItsoffsetMsRounded,
        double ItsscaleRounded);
}
