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
/// Preview-only diagnostic mode mixing two audio tracks into stereo (Left = primary/reference, Right = additional/target)
/// so sync offset can be heard immediately without affecting final MKV export.
/// </summary>
public sealed record PreviewCompareOptions(
    Guid LeftOutputTrackId,
    Guid RightOutputTrackId);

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
    bool IsPreview)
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

        var args = new List<string>();
        if (!isMatroskaPipe)
        {
            args.Add("-y");
        }

        foreach (PipelineInput input in Inputs)
        {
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

        int? chapterInputIndex = null;
        if (project.PrimarySource is not null)
        {
            bool primaryUsed = enabledTracks.Any(t => t.SourceId == project.PrimarySource.Id);
            bool hasChapters = options.CopyChapters && project.PrimarySource.Chapters.Count > 0;
            if (primaryUsed || hasChapters)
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
            SyncSettings sync = project.GetEffectiveSync(config);
            SyncMath.ValidateStretchFactor(sync.StretchFactor);

            char typeChar = GetStreamTypeChar(track.Type);
            int typeOutIdx = outputTypeCounters.GetValueOrDefault(typeChar);
            outputTypeCounters[typeChar] = typeOutIdx + 1;

            (TimeSpan? inputSeek, double remainingDelayMs) = ComputeInputTiming(startTime, sync);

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
            else if (track.Type == MediaTrackType.Audio && (sync.HasStretch || HasMultipleActiveSegments(startTime, sync)))
            {
                string outPad = $"[aout_{typeOutIdx}]";
                AddAudioFilterChainsForSync(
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
                    extraTailFilter: null);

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

        if (options.PreviewCompare is { } compare)
        {
            AppendCompareAudioStream(
                project,
                compare,
                startTime,
                options,
                inputs,
                inputLookup,
                filterChains,
                outputStreams,
                outputTypeCounters);
        }

        string? filterComplex = filterChains.Count > 0 ? string.Join(';', filterChains) : null;

        return new PipelineSpec(
            Inputs: inputs,
            FilterComplex: filterComplex,
            SubtitlePreparations: subtitlePreparations,
            OutputStreams: outputStreams,
            ChapterInputIndex: chapterInputIndex,
            IsPreview: isPreview);
    }

    private static void AppendCompareAudioStream(
        DubProject project,
        PreviewCompareOptions compare,
        TimeSpan startTime,
        PipelineCompileOptions options,
        List<PipelineInput> inputs,
        Dictionary<InputKey, int> inputLookup,
        List<string> filterChains,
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
            extraTailFilter: "aformat=sample_rates=48000:channel_layouts=mono");

        AddAudioFilterChainsForSync(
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
            extraTailFilter: "aformat=sample_rates=48000:channel_layouts=mono");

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

    private static void AddAudioFilterChainsForSync(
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
        string? extraTailFilter)
    {
        List<SyncSegment> activeSegs = sync.GetSegments()
            .Where(s => s.MasterEnd is null || s.MasterEnd > startTime)
            .Select(s => s.MasterStart < startTime ? s with { MasterStart = startTime } : s)
            .ToList();

        if (activeSegs.Count <= 1)
        {
            SyncSettings effectiveSingle = activeSegs.Count == 1
                ? new SyncSettings(activeSegs[0].OffsetMs, sync.StretchFactor, sync.StretchMode)
                : sync;

            (TimeSpan? inputSeek, double remainingDelayMs) = ComputeInputTiming(startTime, effectiveSingle);
            int audioInputIdx = GetOrAddInput(inputs, inputLookup, source.FilePath, inputSeek, null, null);
            filterChains.Add(BuildAudioFilterChain(
                audioInputIdx,
                track.StreamIndex,
                outputPad,
                track,
                effectiveSingle,
                remainingDelayMs,
                options,
                extraTailFilter));
            return;
        }

        // Multi-segment audio path: seek to earliest source time across active segments, stretch once,
        // split per segment, trim/pad silence gaps cleanly, and concatenate.
        double s = sync.StretchFactor;
        double minNonNegSrc = activeSegs
            .Select(seg => (seg.MasterStart.TotalSeconds - (seg.OffsetMs / 1000.0)) / s)
            .Where(t => t > 0.0005)
            .DefaultIfEmpty(0.0)
            .Min();

        TimeSpan? baseSeek = minNonNegSrc > 0.0005 ? TimeSpan.FromSeconds(minNonNegSrc) : null;
        int inputIdx = GetOrAddInput(inputs, inputLookup, source.FilePath, baseSeek, null, null);
        double baseSeekSec = baseSeek?.TotalSeconds ?? 0.0;

        var stretchFilters = BuildStretchFilters(track, sync, options);
        string splitSourcePad;
        if (stretchFilters.Count > 0)
        {
            string strPad = $"[str_{uniqueTag}]";
            filterChains.Add($"[{inputIdx}:{track.StreamIndex}]{string.Join(',', stretchFilters)}{strPad}");
            splitSourcePad = strPad;
        }
        else
        {
            splitSourcePad = $"[{inputIdx}:{track.StreamIndex}]";
        }

        var splitOutputs = Enumerable.Range(0, activeSegs.Count)
            .Select(i => $"[segin_{uniqueTag}_{i}]")
            .ToArray();
        filterChains.Add($"{splitSourcePad}asplit={activeSegs.Count}{string.Concat(splitOutputs)}");

        var concatInputs = new List<string>(activeSegs.Count);
        double? prevEndSrcSec = null;

        for (int j = 0; j < activeSegs.Count; j++)
        {
            SyncSegment seg = activeSegs[j];
            double segStartSec = seg.MasterStart.TotalSeconds;
            double? segEndSec = seg.MasterEnd?.TotalSeconds;
            double offsetSec = seg.OffsetMs / 1000.0;
            double desiredStartSrc = (segStartSec - offsetSec) / s;

            double actualStartSrc;
            double silenceGapSec = 0.0;

            if (prevEndSrcSec is { } prevEnd)
            {
                if (desiredStartSrc < prevEnd)
                {
                    actualStartSrc = prevEnd;
                    silenceGapSec = (prevEnd - desiredStartSrc) * s;
                }
                else
                {
                    actualStartSrc = desiredStartSrc;
                }
            }
            else if (desiredStartSrc < 0)
            {
                actualStartSrc = 0.0;
                silenceGapSec = (-desiredStartSrc) * s;
            }
            else
            {
                actualStartSrc = desiredStartSrc;
            }

            double trimStart = Math.Max(0.0, (actualStartSrc - baseSeekSec) * s);
            var segFilters = new List<string>();

            if (segEndSec is { } endM)
            {
                double segDurationMaster = Math.Max(0.01, (endM - segStartSec) - silenceGapSec);
                double trimEnd = trimStart + segDurationMaster;
                prevEndSrcSec = actualStartSrc + (segDurationMaster / s);
                segFilters.Add(string.Create(CultureInfo.InvariantCulture, $"atrim=start={trimStart:0.######}:end={trimEnd:0.######}"));
            }
            else
            {
                segFilters.Add(string.Create(CultureInfo.InvariantCulture, $"atrim=start={trimStart:0.######}"));
            }

            segFilters.Add("asetpts=PTS-STARTPTS");

            long gapMs = (long)Math.Round(silenceGapSec * 1000.0, MidpointRounding.AwayFromZero);
            if (gapMs > 0)
            {
                segFilters.Add(string.Create(CultureInfo.InvariantCulture, $"adelay=delays={gapMs}:all=1"));
            }

            string segOutPad = $"[segout_{uniqueTag}_{j}]";
            filterChains.Add($"{splitOutputs[j]}{string.Join(',', segFilters)}{segOutPad}");
            concatInputs.Add(segOutPad);
        }

        if (string.IsNullOrWhiteSpace(extraTailFilter))
        {
            filterChains.Add($"{string.Concat(concatInputs)}concat=n={activeSegs.Count}:v=0:a=1{outputPad}");
        }
        else
        {
            string joinedPad = $"[concat_{uniqueTag}]";
            filterChains.Add($"{string.Concat(concatInputs)}concat=n={activeSegs.Count}:v=0:a=1{joinedPad}");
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
        string? extraTailFilter = null)
    {
        List<string> filters = sync.HasStretch
            ? BuildStretchFilters(track, sync, options)
            : [];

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
