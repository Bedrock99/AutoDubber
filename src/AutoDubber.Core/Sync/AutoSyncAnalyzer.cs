using System.Globalization;
using AutoDubber.Core.Models;
using AutoDubber.Core.Tools;

namespace AutoDubber.Core.Sync;

/// <summary>
/// Controls speed vs. depth of multi-point FFT auto-sync analysis.
/// </summary>
public enum AutoSyncPrecision
{
    /// <summary>
    /// Fast 5-anchor global scan + 200 Hz refinement (~3-6 s).
    /// </summary>
    Standard,

    /// <summary>
    /// Deep full-track scan: parallel PCM decode, stretch identification, dense 6-second grid FFT scan,
    /// automatic change-point cut localization on quiet pauses, and 500 Hz (2 ms) parabolic sub-sample refinement per segment.
    /// </summary>
    Ultra,

    /// <summary>
    /// Extra-dense 3-second grid scan with wide ±120 s search corridor and 500 Hz refinement.
    /// </summary>
    Deep
}

public enum VocalSuppressionMode
{
    None,
    FfmpegFilter,
    MdxNetInstHq5
}

public sealed record AutoSyncOptions(
    AutoSyncPrecision Precision = AutoSyncPrecision.Ultra,
    VocalSuppressionMode VocalSuppression = VocalSuppressionMode.MdxNetInstHq5,
    bool SeparateFullTrackWithAi = false,
    bool UseWhisperStage1 = false,
    WhisperModelSize WhisperModel = WhisperModelSize.Small,
    StretchMode StretchMode = StretchMode.SpeedAndPitch);

/// <summary>
/// Single anchor-point correlation measurement between master and additional audio.
/// </summary>
public sealed record AnchorSyncMatch(
    double MasterTimeSeconds,
    double MatchedSourceTimeSeconds,
    double MeasuredOffsetMsAtAnchor,
    double NormalizedCorrelation,
    double ZScore);

/// <summary>
/// Result of multi-point FFT cross-correlation auto-sync analysis.
/// </summary>
public sealed record AutoSyncResult(
    SyncSettings RecommendedSync,
    bool RequiresStretch,
    double ConfidenceScore,
    string Summary,
    IReadOnlyList<AnchorSyncMatch> Anchors,
    string? CutWarning = null,
    IReadOnlyList<WhisperDetectedTrackLanguage>? DetectedLanguages = null);

/// <summary>
/// Two-stage multi-point FFT cross-correlation analyzer with piecewise cut-segment detection.
/// </summary>
public sealed class AutoSyncAnalyzer
{
    public const int AnalysisSampleRate = 8000;
    public const int CoarseEnvelopeRateHz = 25;     // 40 ms bins for global & dense grid search
    public const int EnvelopeRateHz = 200;          // 5 ms bins for Standard refinement
    public const int UltraFineEnvelopeRateHz = 500; // 2 ms bins for Ultra parabolic refinement

    private readonly string _ffmpegPath;

    public AutoSyncAnalyzer(string? ffmpegPathOverride = null)
    {
        _ffmpegPath = ToolLocator.FindExecutable("ffmpeg", ffmpegPathOverride)
            ?? throw new FileNotFoundException(
                "ffmpeg executable was not found in PATH or at the configured override path.");
    }

    public Task<AutoSyncResult> AnalyzeAsync(
        MediaSource primarySource,
        MediaTrack primaryAudioTrack,
        MediaSource additionalSource,
        MediaTrack additionalAudioTrack,
        StretchMode stretchMode = StretchMode.SpeedAndPitch,
        IProgress<string>? statusProgress = null,
        CancellationToken cancellationToken = default,
        AutoSyncPrecision precision = AutoSyncPrecision.Standard,
        bool suppressVocals = false) =>
        AnalyzeWithOptionsAsync(
            primarySource,
            primaryAudioTrack,
            additionalSource,
            additionalAudioTrack,
            new AutoSyncOptions(
                Precision: precision,
                VocalSuppression: suppressVocals ? VocalSuppressionMode.FfmpegFilter : VocalSuppressionMode.None,
                SeparateFullTrackWithAi: false,
                UseWhisperStage1: false,
                StretchMode: stretchMode),
            statusProgress,
            cancellationToken);

    public async Task<AutoSyncResult> AnalyzeWithOptionsAsync(
        MediaSource primarySource,
        MediaTrack primaryAudioTrack,
        MediaSource additionalSource,
        MediaTrack additionalAudioTrack,
        AutoSyncOptions options,
        IProgress<string>? statusProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(primarySource);
        ArgumentNullException.ThrowIfNull(primaryAudioTrack);
        ArgumentNullException.ThrowIfNull(additionalSource);
        ArgumentNullException.ThrowIfNull(additionalAudioTrack);
        ArgumentNullException.ThrowIfNull(options);

        double masterDurationSec = primarySource.Duration?.TotalSeconds
            ?? primaryAudioTrack.Duration?.TotalSeconds
            ?? 0;
        double additionalDurationSec = additionalSource.Duration?.TotalSeconds
            ?? additionalAudioTrack.Duration?.TotalSeconds
            ?? masterDurationSec;

        if (masterDurationSec < 4.0 || additionalDurationSec < 4.0)
        {
            throw new InvalidOperationException("Audio tracks must be at least 4 seconds long for multi-point FFT auto-sync.");
        }

        // Optional Stage 1: Whisper cross-language scan for large jumps (> 45s) and missing language tags
        WhisperJumpAnalysisResult? whisperResult = null;
        if (options.UseWhisperStage1)
        {
            List<double> initialStretches = BuildCandidateStretchFactors(
                primarySource, additionalSource, masterDurationSec, additionalDurationSec);
            double initialStretch = initialStretches.Count > 0 ? initialStretches[0] : 1.0;

            var whisperAnalyzer = new WhisperJumpAnalyzer(_ffmpegPath);
            whisperResult = await whisperAnalyzer.AnalyzeAsync(
                primarySource,
                primaryAudioTrack,
                additionalSource,
                additionalAudioTrack,
                initialStretch,
                options.WhisperModel,
                statusProgress,
                cancellationToken).ConfigureAwait(false);
        }

        // Optional Stage 2: Load MDX-Net ONNX model once if KI vocal suppression is selected
        using MdxVocalSeparator? mdxSeparator = options.VocalSuppression == VocalSuppressionMode.MdxNetInstHq5
            ? MdxVocalSeparator.Load(await AiModelManager.EnsureMdxInstHq5ModelAsync(statusProgress, cancellationToken).ConfigureAwait(false))
            : null;

        AutoSyncResult result;
        if (options.Precision is AutoSyncPrecision.Ultra or AutoSyncPrecision.Deep && masterDurationSec >= 60.0 && masterDurationSec <= 5400.0)
        {
            result = await AnalyzeUltraFullTrackAsync(
                primarySource,
                primaryAudioTrack,
                additionalSource,
                additionalAudioTrack,
                masterDurationSec,
                additionalDurationSec,
                options,
                mdxSeparator,
                whisperResult,
                statusProgress,
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            result = await AnalyzeStandardAsync(
                primarySource,
                primaryAudioTrack,
                additionalSource,
                additionalAudioTrack,
                masterDurationSec,
                additionalDurationSec,
                options,
                mdxSeparator,
                whisperResult,
                statusProgress,
                cancellationToken).ConfigureAwait(false);
        }

        return whisperResult is null
            ? result
            : result with
            {
                Summary = $"{whisperResult.Summary}\n{result.Summary}",
                DetectedLanguages = whisperResult.DetectedLanguages
            };
    }

    internal static string? BuildVocalSuppressionFilter(MediaTrack track, bool suppressVocals)
    {
        if (!suppressVocals)
        {
            return null;
        }

        // For stereo or surround (>=2 ch), L-R cancels center-panned dialogue while keeping stereo M&E/SFX.
        // For mono (1 ch), notch out the dominant vocal formant band (300..1900 Hz).
        return (track.Channels ?? 1) >= 2
            ? "pan=mono|c0=c0-c1"
            : "bandreject=f=1100:t=h:w=1600";
    }

    private static bool HasAudibleSignal(short[] pcm)
    {
        if (pcm.Length == 0) return false;
        int step = Math.Max(1, pcm.Length / 4096);
        for (int i = 0; i < pcm.Length; i += step)
        {
            if (Math.Abs((int)pcm[i]) >= 16)
            {
                return true;
            }
        }
        return false;
    }

    private async Task<AutoSyncResult> AnalyzeStandardAsync(
        MediaSource primarySource,
        MediaTrack primaryAudioTrack,
        MediaSource additionalSource,
        MediaTrack additionalAudioTrack,
        double masterDurationSec,
        double additionalDurationSec,
        AutoSyncOptions options,
        MdxVocalSeparator? mdxSeparator,
        WhisperJumpAnalysisResult? whisperResult,
        IProgress<string>? statusProgress,
        CancellationToken cancellationToken)
    {
        StretchMode stretchMode = options.StretchMode;
        bool useFfmpegFilter = options.VocalSuppression == VocalSuppressionMode.FfmpegFilter;
        bool useFullTrackMdx = mdxSeparator is not null && options.SeparateFullTrackWithAi;

        string? primaryFilter = BuildVocalSuppressionFilter(primaryAudioTrack, useFfmpegFilter);
        string? secondaryFilter = BuildVocalSuppressionFilter(additionalAudioTrack, useFfmpegFilter);
        string modeSuffix = options.VocalSuppression switch
        {
            VocalSuppressionMode.FfmpegFilter => " · Ohne Stimmen (FFmpeg)",
            VocalSuppressionMode.MdxNetInstHq5 => " · Ohne Stimmen (KI Inst_HQ_5)",
            _ => string.Empty
        };

        statusProgress?.Report($"Lese Zusatz-Audiospur ({(useFullTrackMdx ? "44.1 kHz KI M&E" : "8 kHz Mono")}{modeSuffix})…");
        short[] fullSecondaryPcm = useFullTrackMdx
            ? await ExtractSeparatedMono8kAsync(
                additionalSource.FilePath, additionalAudioTrack.StreamIndex, 0.0, additionalDurationSec,
                mdxSeparator!, cancellationToken).ConfigureAwait(false)
            : await FfmpegPcmReader.ReadMonoS16Async(
                _ffmpegPath, additionalSource.FilePath, additionalAudioTrack.StreamIndex, 0.0,
                additionalDurationSec, AnalysisSampleRate, cancellationToken, secondaryFilter).ConfigureAwait(false);

        if (useFfmpegFilter && !HasAudibleSignal(fullSecondaryPcm))
        {
            secondaryFilter = "bandreject=f=1100:t=h:w=1600";
            fullSecondaryPcm = await FfmpegPcmReader.ReadMonoS16Async(
                _ffmpegPath, additionalSource.FilePath, additionalAudioTrack.StreamIndex, 0.0,
                additionalDurationSec, AnalysisSampleRate, cancellationToken, secondaryFilter).ConfigureAwait(false);
        }

        double[] fullSecondaryLowEnv = BuildLowpassLogRmsEnvelope(fullSecondaryPcm, CoarseEnvelopeRateHz, 250.0);
        double[] fullSecondaryFullEnv = BuildLogRmsEnvelope(fullSecondaryPcm, CoarseEnvelopeRateHz);

        double[] anchorFractions = masterDurationSec >= 180.0
            ? [0.10, 0.28, 0.48, 0.68, 0.86]
            : [0.15, 0.50, 0.85];

        double snippetDurationSec = masterDurationSec >= 180.0
            ? 36.0
            : Math.Min(8.0, masterDurationSec * 0.28);

        var masterLowEnvelopes = new List<(double MasterStartSec, double[] Envelope)>();
        var masterFullEnvelopes = new List<(double MasterStartSec, double[] Envelope)>();
        var secondaryLowEnvelopes = new List<(double SearchStartSec, double[] Envelope)>();
        var secondaryFullEnvelopes = new List<(double SearchStartSec, double[] Envelope)>();
        var masterAnchorPcms = new List<(double MasterStartSec, short[] Pcm)>();

        for (int i = 0; i < anchorFractions.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            double fraction = anchorFractions[i];
            double masterStart = Math.Clamp(
                (masterDurationSec * fraction) - (snippetDurationSec * 0.5),
                0.0,
                Math.Max(0.0, masterDurationSec - snippetDurationSec));

            statusProgress?.Report($"Extrahiere Master-Anker {i + 1}/{anchorFractions.Length} ({fraction * 100:0} %{modeSuffix})…");

            short[] masterPcm = useFullTrackMdx
                ? await ExtractSeparatedMono8kAsync(
                    primarySource.FilePath, primaryAudioTrack.StreamIndex, masterStart, snippetDurationSec,
                    mdxSeparator!, cancellationToken).ConfigureAwait(false)
                : await FfmpegPcmReader.ReadMonoS16Async(
                    _ffmpegPath, primarySource.FilePath, primaryAudioTrack.StreamIndex, masterStart,
                    snippetDurationSec, AnalysisSampleRate, cancellationToken, primaryFilter).ConfigureAwait(false);

            if (useFfmpegFilter && i == 0 && !HasAudibleSignal(masterPcm))
            {
                primaryFilter = "bandreject=f=1100:t=h:w=1600";
                masterPcm = await FfmpegPcmReader.ReadMonoS16Async(
                    _ffmpegPath, primarySource.FilePath, primaryAudioTrack.StreamIndex, masterStart,
                    snippetDurationSec, AnalysisSampleRate, cancellationToken, primaryFilter).ConfigureAwait(false);
            }

            masterAnchorPcms.Add((masterStart, masterPcm));
            masterLowEnvelopes.Add((masterStart, BuildLowpassLogRmsEnvelope(masterPcm, CoarseEnvelopeRateHz, 250.0)));
            masterFullEnvelopes.Add((masterStart, BuildLogRmsEnvelope(masterPcm, CoarseEnvelopeRateHz)));
            secondaryLowEnvelopes.Add((0.0, fullSecondaryLowEnv));
            secondaryFullEnvelopes.Add((0.0, fullSecondaryFullEnv));
        }

        statusProgress?.Report("Berechne Mehrpunkt-FFT-Kreuzkorrelation…");

        List<double> candidateStretches = BuildCandidateStretchFactors(
            primarySource, additionalSource, masterDurationSec, additionalDurationSec);

        AutoSyncResult lowResult = EvaluateCandidatesFromEnvelopes(
            masterLowEnvelopes, secondaryLowEnvelopes, candidateStretches, CoarseEnvelopeRateHz, stretchMode,
            consistencyToleranceMs: 220.0);
        AutoSyncResult fullResult = EvaluateCandidatesFromEnvelopes(
            masterFullEnvelopes, secondaryFullEnvelopes, candidateStretches, CoarseEnvelopeRateHz, stretchMode,
            consistencyToleranceMs: 220.0);

        AutoSyncResult coarse = SelectBestCoarseResult(lowResult, fullResult);
        double coarseOffset = coarse.RecommendedSync.OffsetMs;
        if (whisperResult is { Corridors.Count: > 0 } && coarse.ConfidenceScore < 0.35)
        {
            coarseOffset = whisperResult.Corridors[0].EstimatedOffsetMs;
        }

        statusProgress?.Report("Verfeinere Offset auf 5 ms Genauigkeit…");
        double fineOffsetMs = mdxSeparator is not null && !useFullTrackMdx
            ? await RefineAnchorsWithMdxAsync(
                primarySource, primaryAudioTrack, additionalSource, additionalAudioTrack,
                coarse.Anchors.ToList(), coarseOffset, coarse.RecommendedSync.StretchFactor,
                additionalDurationSec, EnvelopeRateHz, mdxSeparator, statusProgress, cancellationToken).ConfigureAwait(false)
            : RefineFineOffsetForAnchors(
                masterAnchorPcms, fullSecondaryPcm, coarse.Anchors, coarseOffset,
                coarse.RecommendedSync.StretchFactor, additionalDurationSec, EnvelopeRateHz,
                useFullBand: useFullTrackMdx);

        double finalStretch = coarse.RecommendedSync.StretchFactor;
        var finalSync = new SyncSettings(
            OffsetMs: Math.Round(fineOffsetMs, 1),
            StretchFactor: Math.Round(finalStretch, 7),
            StretchMode: stretchMode);

        string summary = FormatSummary(finalSync, coarse.ConfidenceScore, null);
        return new AutoSyncResult(finalSync, Math.Abs(finalStretch - 1.0) >= 1e-5, coarse.ConfidenceScore, summary, coarse.Anchors);
    }

    private async Task<AutoSyncResult> AnalyzeUltraFullTrackAsync(
        MediaSource primarySource,
        MediaTrack primaryAudioTrack,
        MediaSource additionalSource,
        MediaTrack additionalAudioTrack,
        double masterDurationSec,
        double additionalDurationSec,
        AutoSyncOptions options,
        MdxVocalSeparator? mdxSeparator,
        WhisperJumpAnalysisResult? whisperResult,
        IProgress<string>? statusProgress,
        CancellationToken cancellationToken)
    {
        StretchMode stretchMode = options.StretchMode;
        bool useFfmpegFilter = options.VocalSuppression == VocalSuppressionMode.FfmpegFilter;
        bool useFullTrackMdx = mdxSeparator is not null && options.SeparateFullTrackWithAi;

        string? primaryFilter = BuildVocalSuppressionFilter(primaryAudioTrack, useFfmpegFilter);
        string? secondaryFilter = BuildVocalSuppressionFilter(additionalAudioTrack, useFfmpegFilter);
        string modeSuffix = options.VocalSuppression switch
        {
            VocalSuppressionMode.FfmpegFilter => " (Ohne Stimmen · FFmpeg)",
            VocalSuppressionMode.MdxNetInstHq5 when useFullTrackMdx => " (KI Inst_HQ_5 · Ganze Spur)",
            VocalSuppressionMode.MdxNetInstHq5 => " (KI Inst_HQ_5 · Anker)",
            _ => string.Empty
        };

        short[] fullMasterPcm;
        short[] fullSecondaryPcm;

        if (useFullTrackMdx)
        {
            string gpuLabel = mdxSeparator!.IsGpuAccelerated ? "DirectML GPU" : "CPU";
            statusProgress?.Report($"Extrem-Präzise{modeSuffix}: Entferne Stimmen komplett via {gpuLabel} (Hauptspur)…");
            fullMasterPcm = await ExtractSeparatedMono8kAsync(
                primarySource.FilePath, primaryAudioTrack.StreamIndex, 0.0, masterDurationSec,
                mdxSeparator, cancellationToken).ConfigureAwait(false);

            statusProgress?.Report($"Extrem-Präzise{modeSuffix}: Entferne Stimmen komplett via {gpuLabel} (Zusatzspur)…");
            fullSecondaryPcm = await ExtractSeparatedMono8kAsync(
                additionalSource.FilePath, additionalAudioTrack.StreamIndex, 0.0, additionalDurationSec,
                mdxSeparator, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            statusProgress?.Report($"Extrem-Präzise{modeSuffix}: Lese beide 8-kHz-Audiospuren parallel…");

            Task<short[]> primaryTask = FfmpegPcmReader.ReadMonoS16Async(
                _ffmpegPath, primarySource.FilePath, primaryAudioTrack.StreamIndex, 0.0,
                masterDurationSec, AnalysisSampleRate, cancellationToken, primaryFilter);

            Task<short[]> secondaryTask = FfmpegPcmReader.ReadMonoS16Async(
                _ffmpegPath, additionalSource.FilePath, additionalAudioTrack.StreamIndex, 0.0,
                additionalDurationSec, AnalysisSampleRate, cancellationToken, secondaryFilter);

            short[][] pcms = await Task.WhenAll(primaryTask, secondaryTask).ConfigureAwait(false);
            fullMasterPcm = pcms[0];
            fullSecondaryPcm = pcms[1];

            if (useFfmpegFilter && !HasAudibleSignal(fullMasterPcm))
            {
                fullMasterPcm = await FfmpegPcmReader.ReadMonoS16Async(
                    _ffmpegPath, primarySource.FilePath, primaryAudioTrack.StreamIndex, 0.0,
                    masterDurationSec, AnalysisSampleRate, cancellationToken, "bandreject=f=1100:t=h:w=1600").ConfigureAwait(false);
            }

            if (useFfmpegFilter && !HasAudibleSignal(fullSecondaryPcm))
            {
                fullSecondaryPcm = await FfmpegPcmReader.ReadMonoS16Async(
                    _ffmpegPath, additionalSource.FilePath, additionalAudioTrack.StreamIndex, 0.0,
                    additionalDurationSec, AnalysisSampleRate, cancellationToken, "bandreject=f=1100:t=h:w=1600").ConfigureAwait(false);
            }
        }

        statusProgress?.Report($"Extrem-Präzise{modeSuffix}: Bestimme exakten Tempo-/FPS-Faktor…");

        double[] masterLow25 = BuildLowpassLogRmsEnvelope(fullMasterPcm, CoarseEnvelopeRateHz, 250.0);
        double[] secondaryLow25 = BuildLowpassLogRmsEnvelope(fullSecondaryPcm, CoarseEnvelopeRateHz, 250.0);
        double[] masterFull25 = BuildLogRmsEnvelope(fullMasterPcm, CoarseEnvelopeRateHz);
        double[] secondaryFull25 = BuildLogRmsEnvelope(fullSecondaryPcm, CoarseEnvelopeRateHz);

        // Pass 1: Global 16-anchor sweep to determine StretchFactor & coarse anchor offset
        const int globalAnchors = 16;
        const double globalSnippetSec = 30.0;
        int globalSnippetBins = (int)(globalSnippetSec * CoarseEnvelopeRateHz);
        double usableStart = Math.Min(45.0, masterDurationSec * 0.04);
        double usableEnd = Math.Max(usableStart + globalSnippetSec, masterDurationSec - Math.Min(90.0, masterDurationSec * 0.08) - globalSnippetSec);
        double globalStep = globalAnchors > 1 ? (usableEnd - usableStart) / (globalAnchors - 1) : 0.0;

        var mLowList = new List<(double, double[])>(globalAnchors);
        var mFullList = new List<(double, double[])>(globalAnchors);
        var sLowList = new List<(double, double[])>(globalAnchors);
        var sFullList = new List<(double, double[])>(globalAnchors);

        for (int i = 0; i < globalAnchors; i++)
        {
            double mStart = usableStart + (i * globalStep);
            int binStart = (int)(mStart * CoarseEnvelopeRateHz);
            if (binStart + globalSnippetBins >= masterLow25.Length || binStart + globalSnippetBins >= masterFull25.Length)
            {
                break;
            }

            mLowList.Add((mStart, masterLow25.AsSpan(binStart, globalSnippetBins).ToArray()));
            mFullList.Add((mStart, masterFull25.AsSpan(binStart, globalSnippetBins).ToArray()));
            sLowList.Add((0.0, secondaryLow25));
            sFullList.Add((0.0, secondaryFull25));
        }

        List<double> candidateStretches = BuildCandidateStretchFactors(
            primarySource,
            additionalSource,
            masterDurationSec,
            additionalDurationSec);

        AutoSyncResult lowCoarse = EvaluateCandidatesFromEnvelopes(
            mLowList, sLowList, candidateStretches, CoarseEnvelopeRateHz, stretchMode,
            consistencyToleranceMs: 160.0, allowFreeSlopeOverride: false);
        AutoSyncResult fullCoarse = EvaluateCandidatesFromEnvelopes(
            mFullList, sFullList, candidateStretches, CoarseEnvelopeRateHz, stretchMode,
            consistencyToleranceMs: 160.0, allowFreeSlopeOverride: false);

        bool useLowpass = ScoreResultQuality(lowCoarse) >= ScoreResultQuality(fullCoarse);
        AutoSyncResult winningCoarse = useLowpass ? lowCoarse : fullCoarse;
        double stretch = winningCoarse.RecommendedSync.StretchFactor;
        double baseCoarseOffsetMs = winningCoarse.RecommendedSync.OffsetMs;

        // Pass 2: Dense grid scan across entire episode (Ultra: 6s step / ±45s; Deep: 3s step / ±120s)
        double gridStepSec = options.Precision == AutoSyncPrecision.Deep ? 3.0 : 6.0;
        double corridorHalfSec = options.Precision == AutoSyncPrecision.Deep ? 120.0 : 45.0;
        statusProgress?.Report($"Extrem-Präzise: Scanne {gridStepSec:0}-Sekunden-Raster & lokalisiere Schnitte…");
        double[] mGridEnv = useLowpass ? masterLow25 : masterFull25;
        double[] sScaledEnv = ResampleEnvelope(useLowpass ? secondaryLow25 : secondaryFull25, stretch);

        List<AnchorSyncMatch> denseMatches = ScanDenseGrid(
            mGridEnv,
            sScaledEnv,
            masterDurationSec,
            stretch,
            baseCoarseOffsetMs,
            gridStepSec: gridStepSec,
            windowSec: 20.0,
            corridorHalfSec: corridorHalfSec,
            whisperResult?.Corridors,
            cancellationToken);

        // Pass 3: Detect piecewise segments & refine each segment at 500 Hz (< 2 ms)
        statusProgress?.Report("Extrem-Präzise: Verfeinere Segmente mit 500 Hz Sub-Sample-FFT…");

        List<(double StartMs, double CoarseOffsetMs, List<AnchorSyncMatch> SegmentAnchors)> segments =
            SegmentDenseMatches(denseMatches, fullMasterPcm, baseCoarseOffsetMs);

        if (segments.Count == 0)
        {
            segments.Add((0.0, baseCoarseOffsetMs, winningCoarse.Anchors.ToList()));
        }

        var refinedOffsets = new List<(double StartMs, double FineOffsetMs)>(segments.Count);
        for (int segIdx = 0; segIdx < segments.Count; segIdx++)
        {
            (double startMs, double segCoarseOffsetMs, List<AnchorSyncMatch> segAnchors) = segments[segIdx];
            List<AnchorSyncMatch> topSegAnchors = segAnchors
                .OrderByDescending(a => a.ZScore * (0.5 + a.NormalizedCorrelation))
                .Take(6)
                .ToList();

            double fineOffset;
            if (mdxSeparator is not null && !useFullTrackMdx)
            {
                statusProgress?.Report($"Extrem-Präzise (KI Inst_HQ_5): Verfeinere Segment {segIdx + 1}/{segments.Count} auf 2 ms…");
                fineOffset = await RefineAnchorsWithMdxAsync(
                    primarySource, primaryAudioTrack, additionalSource, additionalAudioTrack,
                    topSegAnchors, segCoarseOffsetMs, stretch, additionalDurationSec,
                    UltraFineEnvelopeRateHz, mdxSeparator, statusProgress, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var segMasterPcms = new List<(double MasterStartSec, short[] Pcm)>(topSegAnchors.Count);
                foreach (AnchorSyncMatch a in topSegAnchors)
                {
                    int pcmStart = (int)(a.MasterTimeSeconds * AnalysisSampleRate);
                    int pcmLen = Math.Min(20 * AnalysisSampleRate, fullMasterPcm.Length - pcmStart);
                    if (pcmLen > AnalysisSampleRate * 4)
                    {
                        segMasterPcms.Add((a.MasterTimeSeconds, fullMasterPcm.AsSpan(pcmStart, pcmLen).ToArray()));
                    }
                }

                fineOffset = RefineFineOffsetForAnchors(
                    segMasterPcms,
                    fullSecondaryPcm,
                    topSegAnchors,
                    segCoarseOffsetMs,
                    stretch,
                    additionalDurationSec,
                    UltraFineEnvelopeRateHz,
                    useFullBand: useFullTrackMdx);
            }

            refinedOffsets.Add((startMs, Math.Round(fineOffset, 1)));
        }

        double initialOffsetMs = refinedOffsets[0].FineOffsetMs;
        List<SyncCutPoint>? cutPoints = refinedOffsets.Count > 1
            ? refinedOffsets.Skip(1).Select(r => new SyncCutPoint(Math.Round(r.StartMs), r.FineOffsetMs)).ToList()
            : null;

        var finalSync = new SyncSettings(
            OffsetMs: initialOffsetMs,
            StretchFactor: Math.Round(stretch, 7),
            StretchMode: stretchMode,
            CutPoints: cutPoints);

        string? cutWarning = cutPoints is { Count: > 0 }
            ? FormatSegmentCutSummary(initialOffsetMs, cutPoints)
            : null;

        string summary = FormatSummary(finalSync, winningCoarse.ConfidenceScore, cutWarning);
        return new AutoSyncResult(
            finalSync,
            Math.Abs(stretch - 1.0) >= 1e-5,
            winningCoarse.ConfidenceScore,
            summary,
            denseMatches.Count > 0 ? denseMatches : winningCoarse.Anchors,
            cutWarning);
    }

    private static List<AnchorSyncMatch> ScanDenseGrid(
        double[] masterEnv25,
        double[] secondaryScaled25,
        double masterDurationSec,
        double stretch,
        double centerOffsetMs,
        double gridStepSec,
        double windowSec,
        double corridorHalfSec,
        IReadOnlyList<WhisperCorridorHint>? whisperCorridors,
        CancellationToken ct)
    {
        int windowBins = (int)(windowSec * CoarseEnvelopeRateHz);
        int corridorHalfBins = (int)(corridorHalfSec * CoarseEnvelopeRateHz);
        var matches = new List<AnchorSyncMatch>();

        for (double mStart = 10.0; mStart + windowSec <= masterDurationSec - 15.0; mStart += gridStepSec)
        {
            ct.ThrowIfCancellationRequested();
            int mBinStart = (int)(mStart * CoarseEnvelopeRateHz);
            if (mBinStart + windowBins >= masterEnv25.Length)
            {
                break;
            }

            ReadOnlySpan<double> refSlice = masterEnv25.AsSpan(mBinStart, windowBins);
            AnchorSyncMatch? bestMatch = EvaluateCorridorSlice(
                refSlice, secondaryScaled25, mStart, windowBins, corridorHalfBins, stretch, centerOffsetMs);

            // If Stage 1 Whisper detected a large offset corridor covering mStart (> 25s away), evaluate it too!
            if (whisperCorridors is { Count: > 0 })
            {
                WhisperCorridorHint? hint = whisperCorridors.FirstOrDefault(c =>
                    mStart >= c.MasterStartSec - 15.0 &&
                    mStart <= c.MasterEndSec + 15.0 &&
                    Math.Abs(c.EstimatedOffsetMs - centerOffsetMs) > 25_000.0);
                if (hint is not null)
                {
                    AnchorSyncMatch? whisperMatch = EvaluateCorridorSlice(
                        refSlice, secondaryScaled25, mStart, windowBins, corridorHalfBins, stretch, hint.EstimatedOffsetMs);
                    if (whisperMatch is not null &&
                        (bestMatch is null ||
                         whisperMatch.ZScore * (0.5 + whisperMatch.NormalizedCorrelation) >
                         bestMatch.ZScore * (0.5 + bestMatch.NormalizedCorrelation)))
                    {
                        bestMatch = whisperMatch;
                    }
                }
            }

            if (bestMatch is not null)
            {
                matches.Add(bestMatch);
            }
        }

        return matches;
    }

    private static AnchorSyncMatch? EvaluateCorridorSlice(
        ReadOnlySpan<double> refSlice,
        double[] secondaryScaled25,
        double mStart,
        int windowBins,
        int corridorHalfBins,
        double stretch,
        double centerOffsetMs)
    {
        double expectedScaledPosSec = mStart - (centerOffsetMs / 1000.0);
        int expectedBin = (int)(expectedScaledPosSec * CoarseEnvelopeRateHz);

        int sBinStart = Math.Max(0, expectedBin - corridorHalfBins);
        int sBinEnd = Math.Min(secondaryScaled25.Length, expectedBin + windowBins + corridorHalfBins);
        if (sBinEnd - sBinStart <= windowBins + 10)
        {
            return null;
        }

        ReadOnlySpan<double> searchSlice = secondaryScaled25.AsSpan(sBinStart, sBinEnd - sBinStart);
        (int bestLocalIdx, double ncc, double z) = FastFft.FindBestNormalizedMatch(refSlice, searchSlice);
        double matchedScaledSec = (sBinStart + bestLocalIdx) / (double)CoarseEnvelopeRateHz;
        double matchedSrcSec = matchedScaledSec / stretch;
        double offsetMs = (mStart - matchedScaledSec) * 1000.0;

        return new AnchorSyncMatch(mStart, matchedSrcSec, offsetMs, ncc, z);
    }

    internal static List<(double StartMs, double CoarseOffsetMs, List<AnchorSyncMatch> SegmentAnchors)> SegmentDenseMatches(
        IReadOnlyList<AnchorSyncMatch> denseMatches,
        short[]? fullMasterPcm,
        double fallbackOffsetMs)
    {
        List<AnchorSyncMatch> reliable = denseMatches
            .Where(a => a.ZScore >= 3.5 && a.NormalizedCorrelation >= 0.30)
            .OrderBy(a => a.MasterTimeSeconds)
            .ToList();

        if (reliable.Count < 6)
        {
            reliable = denseMatches
                .Where(a => a.ZScore >= 3.0 && a.NormalizedCorrelation >= 0.25)
                .OrderBy(a => a.MasterTimeSeconds)
                .ToList();
        }

        if (reliable.Count < 4)
        {
            return [(0.0, fallbackOffsetMs, reliable)];
        }

        // Seed Segment 0 from the first confirmed cluster (>= 3 out of 4 consecutive anchors agreeing)
        // so an isolated noisy anchor near t=0 never poisons the initial baseline.
        int seedIndex = 0;
        double seedMedian = reliable[0].MeasuredOffsetMsAtAnchor;
        for (int i = 0; i <= reliable.Count - 4; i++)
        {
            List<AnchorSyncMatch> window = reliable.Skip(i).Take(4).ToList();
            double med = window.Select(a => a.MeasuredOffsetMsAtAnchor).OrderBy(v => v).ElementAt(2);
            if (window.Count(a => Math.Abs(a.MeasuredOffsetMsAtAnchor - med) <= 200.0) >= 3)
            {
                seedIndex = i;
                seedMedian = med;
                break;
            }
        }

        var orderedAll = denseMatches.OrderBy(a => a.MasterTimeSeconds).ToList();
        var segments = new List<(double StartMs, double CoarseOffsetMs, List<AnchorSyncMatch> SegmentAnchors)>();
        var currentAnchors = new List<AnchorSyncMatch>();
        double currentSegmentStartMs = 0.0;
        double currentMedian = seedMedian;

        for (int i = seedIndex; i < reliable.Count; i++)
        {
            AnchorSyncMatch curr = reliable[i];
            double diff = Math.Abs(curr.MeasuredOffsetMsAtAnchor - currentMedian);

            if (diff > 200.0)
            {
                // Look ahead to verify a sustained shift: curr itself must match newMedian,
                // and >= 4 of the next 5 (or all >= 3 at tail) reliable anchors must agree.
                List<AnchorSyncMatch> lookahead = reliable.Skip(i).Take(5).ToList();
                if (lookahead.Count >= 3)
                {
                    double newMedian = lookahead.Select(a => a.MeasuredOffsetMsAtAnchor).OrderBy(v => v).ElementAt(lookahead.Count / 2);
                    int agreeingWithNew = lookahead.Count(a => Math.Abs(a.MeasuredOffsetMsAtAnchor - newMedian) <= 200.0);
                    int requiredAgree = lookahead.Count >= 5 ? 4 : lookahead.Count;

                    if (agreeingWithNew >= requiredAgree &&
                        Math.Abs(curr.MeasuredOffsetMsAtAnchor - newMedian) <= 200.0 &&
                        Math.Abs(newMedian - currentMedian) > 200.0 &&
                        currentAnchors.Count >= 2)
                    {
                        segments.Add((currentSegmentStartMs, currentMedian, currentAnchors));

                        double prevSec = currentAnchors[^1].MasterTimeSeconds;
                        double nextSec = curr.MasterTimeSeconds;

                        // Narrow gap using all dense matches (20s windows -> center near +10s)
                        AnchorSyncMatch? tighterOld = orderedAll.LastOrDefault(a =>
                            a.MasterTimeSeconds >= prevSec &&
                            a.MasterTimeSeconds <= nextSec &&
                            a.NormalizedCorrelation >= 0.25 &&
                            Math.Abs(a.MeasuredOffsetMsAtAnchor - currentMedian) <= 200.0);
                        if (tighterOld is not null)
                        {
                            prevSec = tighterOld.MasterTimeSeconds + 6.0;
                        }

                        AnchorSyncMatch? tighterNew = orderedAll.FirstOrDefault(a =>
                            a.MasterTimeSeconds > prevSec - 6.0 &&
                            a.MasterTimeSeconds <= nextSec &&
                            a.NormalizedCorrelation >= 0.25 &&
                            Math.Abs(a.MeasuredOffsetMsAtAnchor - newMedian) <= 200.0);
                        double gapEnd = (tighterNew?.MasterTimeSeconds ?? nextSec) + 12.0;

                        double cutSec = FindQuietestPauseInRange(fullMasterPcm, prevSec, gapEnd);

                        currentSegmentStartMs = cutSec * 1000.0;
                        currentAnchors = [curr];
                        currentMedian = newMedian;
                        continue;
                    }
                }

                // Single outlier anchor: ignore without breaking segment
                continue;
            }

            currentAnchors.Add(curr);
            List<double> sorted = currentAnchors.Select(a => a.MeasuredOffsetMsAtAnchor).OrderBy(v => v).ToList();
            currentMedian = sorted[sorted.Count / 2];
        }

        if (currentAnchors.Count > 0)
        {
            segments.Add((currentSegmentStartMs, currentMedian, currentAnchors));
        }

        // Collapse any short sandwich blip (e.g., an instrumental break whose neighbors have the same offset)
        for (int s = segments.Count - 2; s >= 1; s--)
        {
            if (segments[s].SegmentAnchors.Count < 6 &&
                Math.Abs(segments[s - 1].CoarseOffsetMs - segments[s + 1].CoarseOffsetMs) <= 200.0)
            {
                segments[s - 1].SegmentAnchors.AddRange(segments[s + 1].SegmentAnchors);
                segments.RemoveAt(s + 1);
                segments.RemoveAt(s);
            }
        }

        return segments;
    }

    internal static double FindQuietestPauseInRange(short[]? pcm8k, double startSec, double endSec)
    {
        double mid = (startSec + endSec) * 0.5;
        if (pcm8k is null || pcm8k.Length == 0 || endSec <= startSec + 0.5)
        {
            return mid;
        }

        // Scan 200ms windows inside [startSec, endSec + 10s] to snap cut onto a commercial silence/pause
        double scanStart = Math.Max(0.0, startSec);
        double scanEnd = Math.Min(pcm8k.Length / (double)AnalysisSampleRate, endSec + 8.0);
        const int winSamples = AnalysisSampleRate / 5; // 200 ms

        int s0 = (int)(scanStart * AnalysisSampleRate);
        int s1 = (int)(scanEnd * AnalysisSampleRate) - winSamples;
        if (s1 <= s0)
        {
            return mid;
        }

        double minEnergy = double.MaxValue;
        int bestSample = (s0 + s1) / 2;

        for (int idx = s0; idx <= s1; idx += winSamples / 2)
        {
            double energy = 0.0;
            for (int j = 0; j < winSamples; j++)
            {
                double v = pcm8k[idx + j];
                energy += v * v;
            }

            if (energy < minEnergy)
            {
                minEnergy = energy;
                bestSample = idx + (winSamples / 2);
            }
        }

        return bestSample / (double)AnalysisSampleRate;
    }

    private static string FormatSummary(SyncSettings sync, double confidence, string? cutNote)
    {
        string stretchNote = DescribeStretch(sync.StretchFactor);
        string baseLine = sync.CutPoints is { Count: > 0 } cuts
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"{cuts.Count + 1} Segmente · Start: {sync.OffsetMs:+0.#;-0.#;0} ms · Stretch: {sync.StretchFactor:0.######} ({stretchNote}) · Konfidenz: {confidence * 100:0}%")
            : string.Create(
                CultureInfo.InvariantCulture,
                $"Offset: {sync.OffsetMs:+0.#;-0.#;0} ms · Stretch: {sync.StretchFactor:0.######} ({stretchNote}) · Konfidenz: {confidence * 100:0}%");

        return string.IsNullOrWhiteSpace(cutNote) ? baseLine : $"{baseLine}\n{cutNote}";
    }

    private static string FormatSegmentCutSummary(double initialOffsetMs, IReadOnlyList<SyncCutPoint> cuts)
    {
        var parts = new List<string>(cuts.Count);
        double prevOffset = initialOffsetMs;
        foreach (SyncCutPoint cut in cuts)
        {
            TimeSpan ts = TimeSpan.FromMilliseconds(cut.MasterStartMs);
            double delta = cut.OffsetMs - prevOffset;
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"ab {ts:mm\\:ss}: {cut.OffsetMs:+0.#;-0.#;0} ms (Δ {delta:+0.#;-0.#;0} ms)"));
            prevOffset = cut.OffsetMs;
        }

        return $"✂ Automatisch gesetzte Schnitt-Korrekturen: {string.Join(" | ", parts)}";
    }

    public static string? DetectCommercialCutWarning(IReadOnlyList<AnchorSyncMatch> anchors, double primaryOffsetMs)
    {
        List<AnchorSyncMatch> secondaryCluster = anchors
            .Where(a => a.ZScore >= 3.5 && Math.Abs(a.MeasuredOffsetMsAtAnchor - primaryOffsetMs) > 250.0)
            .OrderBy(a => a.MasterTimeSeconds)
            .ToList();

        if (secondaryCluster.Count < 2)
        {
            return null;
        }

        double secondaryMedian = secondaryCluster
            .Select(a => a.MeasuredOffsetMsAtAnchor)
            .OrderBy(v => v)
            .ElementAt(secondaryCluster.Count / 2);

        List<AnchorSyncMatch> matchingSecondary = secondaryCluster
            .Where(a => Math.Abs(a.MeasuredOffsetMsAtAnchor - secondaryMedian) <= 250.0)
            .OrderBy(a => a.MasterTimeSeconds)
            .ToList();

        if (matchingSecondary.Count < 2)
        {
            return null;
        }

        double deltaMs = secondaryMedian - primaryOffsetMs;
        TimeSpan firstTs = TimeSpan.FromSeconds(matchingSecondary[0].MasterTimeSeconds);
        TimeSpan lastTs = TimeSpan.FromSeconds(matchingSecondary[^1].MasterTimeSeconds);

        return string.Create(
            CultureInfo.InvariantCulture,
            $"⚠ Schnitt-Sprung erkannt ({firstTs:mm\\:ss}–{lastTs:mm\\:ss}): {primaryOffsetMs:+0;-0;0} ms vs. {secondaryMedian:+0;-0;0} ms (Δ {deltaMs:+0;-0;0} ms, {matchingSecondary.Count} Anker).");
    }

    public static AutoSyncResult EvaluateCandidatesFromEnvelopes(
        IReadOnlyList<(double MasterStartSec, double[] Envelope)> masterEnvelopes,
        IReadOnlyList<(double SearchStartSec, double[] Envelope)> secondaryEnvelopes,
        IReadOnlyList<double> candidateStretches,
        StretchMode stretchMode = StretchMode.SpeedAndPitch) =>
        EvaluateCandidatesFromEnvelopes(
            masterEnvelopes,
            secondaryEnvelopes,
            candidateStretches,
            EnvelopeRateHz,
            stretchMode,
            consistencyToleranceMs: 350.0,
            allowFreeSlopeOverride: true);

    public static AutoSyncResult EvaluateCandidatesFromEnvelopes(
        IReadOnlyList<(double MasterStartSec, double[] Envelope)> masterEnvelopes,
        IReadOnlyList<(double SearchStartSec, double[] Envelope)> secondaryEnvelopes,
        IReadOnlyList<double> candidateStretches,
        int envelopeRateHz,
        StretchMode stretchMode = StretchMode.SpeedAndPitch,
        double consistencyToleranceMs = 450.0,
        bool allowFreeSlopeOverride = true)
    {
        if (masterEnvelopes.Count == 0 || masterEnvelopes.Count != secondaryEnvelopes.Count)
        {
            throw new ArgumentException("Master and secondary envelope counts must match and be non-empty.");
        }

        double bestScore = double.NegativeInfinity;
        double bestStretch = 1.0;
        double bestOffsetMs = 0.0;
        List<AnchorSyncMatch> bestAnchors = [];

        foreach (double stretch in candidateStretches)
        {
            (double score, double consensusOffsetMs, List<AnchorSyncMatch> anchors) =
                ScoreHypothesis(masterEnvelopes, secondaryEnvelopes, stretch, envelopeRateHz, consistencyToleranceMs);

            if (score > bestScore)
            {
                bestScore = score;
                bestStretch = stretch;
                bestOffsetMs = consensusOffsetMs;
                bestAnchors = anchors;
            }
        }

        if (allowFreeSlopeOverride && bestAnchors.Count >= 2)
        {
            double anchorSpanSec = bestAnchors.Max(a => a.MasterTimeSeconds) - bestAnchors.Min(a => a.MasterTimeSeconds);
            (double _, double refinedStretch) = RefineLinearFit(bestAnchors, bestOffsetMs, bestStretch, consistencyToleranceMs);
            if (anchorSpanSec >= 60.0 &&
                Math.Abs(refinedStretch - bestStretch) > 1e-6 &&
                refinedStretch > 0.5 &&
                refinedStretch < 2.0)
            {
                (double refinedScore, double refinedConsensusOffset, List<AnchorSyncMatch> refinedAnchors) =
                    ScoreHypothesis(masterEnvelopes, secondaryEnvelopes, refinedStretch, envelopeRateHz, consistencyToleranceMs);

                if (refinedScore > bestScore * 1.02)
                {
                    bestScore = refinedScore;
                    bestStretch = SnapStretchIfNearStandard(refinedStretch);
                    bestOffsetMs = bestStretch == refinedStretch ? refinedConsensusOffset : bestOffsetMs;
                    bestAnchors = refinedAnchors;
                }
            }
        }

        bestStretch = SnapStretchIfNearStandard(bestStretch);
        if (Math.Abs(bestStretch - 1.0) < 0.0004)
        {
            bestStretch = 1.0;
            (_, bestOffsetMs, bestAnchors) = ScoreHypothesis(masterEnvelopes, secondaryEnvelopes, 1.0, envelopeRateHz, consistencyToleranceMs);
        }

        bool requiresStretch = Math.Abs(bestStretch - 1.0) >= 1e-5;
        List<AnchorSyncMatch> inliers = bestAnchors
            .Where(a => Math.Abs(a.MeasuredOffsetMsAtAnchor - bestOffsetMs) <= Math.Max(250.0, consistencyToleranceMs * 1.5))
            .ToList();
        IReadOnlyList<AnchorSyncMatch> confSource = inliers.Count > 0 ? inliers : bestAnchors;

        double avgZ = confSource.Count > 0 ? confSource.Average(a => a.ZScore) : 0.0;
        double avgNcc = confSource.Count > 0 ? confSource.Average(a => a.NormalizedCorrelation) : 0.0;
        double confidence = Math.Clamp((avgZ / 7.0) * 0.6 + avgNcc * 0.4, 0.0, 1.0);

        var recommended = new SyncSettings(
            OffsetMs: Math.Round(bestOffsetMs, 1),
            StretchFactor: Math.Round(bestStretch, 7),
            StretchMode: stretchMode);

        string summary = FormatSummary(recommended, confidence, null);
        return new AutoSyncResult(recommended, requiresStretch, confidence, summary, bestAnchors);
    }

    public static double[] BuildLogRmsEnvelope(ReadOnlySpan<short> pcm8k, int envelopeRateHz)
    {
        int samplesPerBin = AnalysisSampleRate / envelopeRateHz;
        int binCount = pcm8k.Length / samplesPerBin;
        if (binCount <= 4)
        {
            return [];
        }

        var logRms = new double[binCount];
        for (int b = 0; b < binCount; b++)
        {
            int offset = b * samplesPerBin;
            double sumSq = 0.0;
            for (int j = 0; j < samplesPerBin; j++)
            {
                double s = pcm8k[offset + j] / 32768.0;
                sumSq += s * s;
            }

            double rms = Math.Sqrt(sumSq / samplesPerBin);
            logRms[b] = Math.Log(0.005 + rms);
        }

        int halfWindowBins = envelopeRateHz;
        var prefix = new double[binCount + 1];
        for (int i = 0; i < binCount; i++)
        {
            prefix[i + 1] = prefix[i] + logRms[i];
        }

        var env = new double[binCount];
        for (int i = 0; i < binCount; i++)
        {
            int lo = Math.Max(0, i - halfWindowBins);
            int hi = Math.Min(binCount - 1, i + halfWindowBins);
            double localMean = (prefix[hi + 1] - prefix[lo]) / (hi - lo + 1);
            env[i] = logRms[i] - localMean;
        }

        return env;
    }

    public static double[] BuildLowpassLogRmsEnvelope(ReadOnlySpan<short> pcm8k, int envelopeRateHz, double cutoffHz = 250.0)
    {
        if (pcm8k.Length == 0)
        {
            return [];
        }

        double dt = 1.0 / AnalysisSampleRate;
        double rc = 1.0 / (2.0 * Math.PI * cutoffHz);
        double alpha = dt / (rc + dt);

        var filtered = new short[pcm8k.Length];
        double y1 = 0.0;
        double y2 = 0.0;

        for (int i = 0; i < pcm8k.Length; i++)
        {
            double x = pcm8k[i];
            y1 += alpha * (x - y1);
            y2 += alpha * (y1 - y2);
            filtered[i] = (short)Math.Clamp(y2, short.MinValue, short.MaxValue);
        }

        return BuildLogRmsEnvelope(filtered, envelopeRateHz);
    }

    public static double[] ResampleEnvelope(ReadOnlySpan<double> sourceEnvelope, double stretchFactor)
    {
        if (sourceEnvelope.IsEmpty)
        {
            return [];
        }

        if (Math.Abs(stretchFactor - 1.0) < 1e-7)
        {
            return sourceEnvelope.ToArray();
        }

        int outLen = Math.Max(1, (int)Math.Round(sourceEnvelope.Length * stretchFactor));
        var resampled = new double[outLen];

        for (int i = 0; i < outLen; i++)
        {
            double srcPos = i / stretchFactor;
            int idx0 = (int)srcPos;
            if (idx0 >= sourceEnvelope.Length - 1)
            {
                resampled[i] = sourceEnvelope[^1];
                continue;
            }

            double frac = srcPos - idx0;
            resampled[i] = (sourceEnvelope[idx0] * (1.0 - frac)) + (sourceEnvelope[idx0 + 1] * frac);
        }

        return resampled;
    }

    private static AutoSyncResult SelectBestCoarseResult(AutoSyncResult lowResult, AutoSyncResult fullResult) =>
        ScoreResultQuality(lowResult) >= ScoreResultQuality(fullResult) ? lowResult : fullResult;

    private static double ScoreResultQuality(AutoSyncResult result)
    {
        if (result.Anchors.Count == 0) return 0.0;
        double medOffset = result.RecommendedSync.OffsetMs;
        double score = 0.0;
        foreach (AnchorSyncMatch a in result.Anchors)
        {
            double diff = Math.Abs(a.MeasuredOffsetMsAtAnchor - medOffset);
            score += Math.Max(0.0, a.ZScore) * (0.5 + a.NormalizedCorrelation) * Math.Exp(-diff / 400.0);
        }

        return score;
    }

    private async Task<short[]> ExtractSeparatedMono8kAsync(
        string filePath,
        int streamIndex,
        double startSec,
        double durationSec,
        MdxVocalSeparator separator,
        CancellationToken cancellationToken)
    {
        float[] stereo44k = await FfmpegPcmReader.ReadStereoF32Async(
            _ffmpegPath,
            filePath,
            streamIndex,
            startSec,
            durationSec,
            MdxVocalSeparator.ModelSampleRate,
            cancellationToken).ConfigureAwait(false);

        return await separator.SeparateToMono8kAsync(stereo44k, cancellationToken).ConfigureAwait(false);
    }

    private async Task<double> RefineAnchorsWithMdxAsync(
        MediaSource primarySource,
        MediaTrack primaryAudioTrack,
        MediaSource additionalSource,
        MediaTrack additionalAudioTrack,
        IReadOnlyList<AnchorSyncMatch> anchors,
        double coarseOffsetMs,
        double stretch,
        double additionalDurationSec,
        int fineRateHz,
        MdxVocalSeparator separator,
        IProgress<string>? statusProgress,
        CancellationToken cancellationToken)
    {
        var weightedOffsets = new List<(double OffsetMs, double Weight)>();

        for (int i = 0; i < anchors.Count; i++)
        {
            AnchorSyncMatch anchor = anchors[i];
            if (Math.Abs(anchor.MeasuredOffsetMsAtAnchor - coarseOffsetMs) > 600.0)
            {
                continue;
            }

            const double snippetSec = 20.0;
            double masterStart = Math.Max(0.0, anchor.MasterTimeSeconds);
            double expectedSrcStart = (masterStart - (coarseOffsetMs / 1000.0)) / stretch;
            double searchMarginSec = 1.5;
            double srcStart = Math.Max(0.0, expectedSrcStart - searchMarginSec);
            double srcEnd = Math.Min(additionalDurationSec, expectedSrcStart + (snippetSec / stretch) + searchMarginSec);
            double srcDur = srcEnd - srcStart;
            if (srcDur < 4.0)
            {
                continue;
            }

            statusProgress?.Report($"KI Inst_HQ_5: Entvoce Anker {i + 1}/{anchors.Count} für 2-ms-Abgleich…");

            Task<short[]> cleanMasterTask = ExtractSeparatedMono8kAsync(
                primarySource.FilePath, primaryAudioTrack.StreamIndex, masterStart, snippetSec, separator, cancellationToken);
            Task<short[]> cleanSecTask = ExtractSeparatedMono8kAsync(
                additionalSource.FilePath, additionalAudioTrack.StreamIndex, srcStart, srcDur, separator, cancellationToken);

            short[] cleanMaster = await cleanMasterTask.ConfigureAwait(false);
            short[] cleanSec = await cleanSecTask.ConfigureAwait(false);

            double[] refFine = BuildLogRmsEnvelope(cleanMaster, fineRateHz);
            double[] secFine = BuildLogRmsEnvelope(cleanSec, fineRateHz);
            double[] secScaled = ResampleEnvelope(secFine, stretch);

            if (secScaled.Length <= refFine.Length)
            {
                continue;
            }

            (_, double subSampleIdx, double ncc, double z) = FastFft.FindBestNormalizedMatchSubSample(refFine, secScaled);
            if (z >= 2.2 && ncc >= 0.15)
            {
                double matchedSrcSec = srcStart + ((subSampleIdx / fineRateHz) / stretch);
                double fineOffsetMs = (masterStart - (matchedSrcSec * stretch)) * 1000.0;
                weightedOffsets.Add((fineOffsetMs, z * ncc));
            }
        }

        if (weightedOffsets.Count == 0)
        {
            return coarseOffsetMs;
        }

        weightedOffsets.Sort((a, b) => a.OffsetMs.CompareTo(b.OffsetMs));
        return weightedOffsets[weightedOffsets.Count / 2].OffsetMs;
    }

    private static double RefineFineOffsetForAnchors(
        IReadOnlyList<(double MasterStartSec, short[] Pcm)> masterAnchors,
        short[] fullSecondaryPcm,
        IReadOnlyList<AnchorSyncMatch> anchors,
        double coarseOffsetMs,
        double stretch,
        double additionalDurationSec,
        int fineRateHz,
        bool useFullBand = false)
    {
        var weightedOffsets = new List<(double OffsetMs, double Weight)>();

        foreach ((double masterStartSec, short[] masterPcm) in masterAnchors)
        {
            AnchorSyncMatch? anchorMatch = anchors.FirstOrDefault(a => Math.Abs(a.MasterTimeSeconds - masterStartSec) < 0.5);
            if (anchorMatch is not null && Math.Abs(anchorMatch.MeasuredOffsetMsAtAnchor - coarseOffsetMs) > 600.0)
            {
                continue;
            }

            double masterSnippetDur = masterPcm.Length / (double)AnalysisSampleRate;
            double expectedSrcStart = (masterStartSec - (coarseOffsetMs / 1000.0)) / stretch;
            double searchMarginSec = 1.5;
            double srcWindowStart = Math.Max(0.0, expectedSrcStart - searchMarginSec);
            double srcWindowEnd = Math.Min(additionalDurationSec, expectedSrcStart + (masterSnippetDur / stretch) + searchMarginSec);

            int startSample = (int)Math.Floor(srcWindowStart * AnalysisSampleRate);
            int endSample = Math.Min(fullSecondaryPcm.Length, (int)Math.Ceiling(srcWindowEnd * AnalysisSampleRate));
            if (endSample - startSample < AnalysisSampleRate * 2)
            {
                continue;
            }

            double[] refFine = useFullBand
                ? BuildLogRmsEnvelope(masterPcm, fineRateHz)
                : BuildLowpassLogRmsEnvelope(masterPcm, fineRateHz, cutoffHz: 450.0);
            double[] secFine = useFullBand
                ? BuildLogRmsEnvelope(fullSecondaryPcm.AsSpan(startSample, endSample - startSample), fineRateHz)
                : BuildLowpassLogRmsEnvelope(fullSecondaryPcm.AsSpan(startSample, endSample - startSample), fineRateHz, cutoffHz: 450.0);
            double[] secScaled = ResampleEnvelope(secFine, stretch);

            if (secScaled.Length <= refFine.Length)
            {
                continue;
            }

            (_, double subSampleIdx, double ncc, double z) = FastFft.FindBestNormalizedMatchSubSample(refFine, secScaled);
            if (z >= 2.2 && ncc >= 0.15)
            {
                double matchedSrcSec = (startSample / (double)AnalysisSampleRate) + ((subSampleIdx / fineRateHz) / stretch);
                double fineOffsetMs = (masterStartSec - (matchedSrcSec * stretch)) * 1000.0;
                weightedOffsets.Add((fineOffsetMs, z * ncc));
            }
        }

        if (weightedOffsets.Count == 0)
        {
            return coarseOffsetMs;
        }

        weightedOffsets.Sort((a, b) => a.OffsetMs.CompareTo(b.OffsetMs));
        return weightedOffsets[weightedOffsets.Count / 2].OffsetMs;
    }

    private static (double Score, double ConsensusOffsetMs, List<AnchorSyncMatch> Anchors) ScoreHypothesis(
        IReadOnlyList<(double MasterStartSec, double[] Envelope)> masterEnvelopes,
        IReadOnlyList<(double SearchStartSec, double[] Envelope)> secondaryEnvelopes,
        double stretch,
        int envelopeRateHz,
        double consistencyToleranceMs)
    {
        var anchors = new List<AnchorSyncMatch>(masterEnvelopes.Count);
        var offsets = new List<double>(masterEnvelopes.Count);

        for (int i = 0; i < masterEnvelopes.Count; i++)
        {
            (double masterStartSec, double[] refEnv) = masterEnvelopes[i];
            (double searchStartSec, double[] rawSecEnv) = secondaryEnvelopes[i];
            if (refEnv.Length == 0 || rawSecEnv.Length == 0)
            {
                continue;
            }

            double[] scaledSecEnv = ResampleEnvelope(rawSecEnv, stretch);
            if (scaledSecEnv.Length <= refEnv.Length)
            {
                continue;
            }

            (int bestIdx, double ncc, double zScore) = FastFft.FindBestNormalizedMatch(refEnv, scaledSecEnv);

            double matchedScaledSec = bestIdx / (double)envelopeRateHz;
            double matchedSourceSec = searchStartSec + (matchedScaledSec / stretch);
            double impliedOffsetMs = (masterStartSec - (matchedSourceSec * stretch)) * 1000.0;

            anchors.Add(new AnchorSyncMatch(
                MasterTimeSeconds: masterStartSec,
                MatchedSourceTimeSeconds: matchedSourceSec,
                MeasuredOffsetMsAtAnchor: impliedOffsetMs,
                NormalizedCorrelation: ncc,
                ZScore: zScore));
            offsets.Add(impliedOffsetMs);
        }

        if (offsets.Count == 0)
        {
            return (double.NegativeInfinity, 0.0, anchors);
        }

        double bestConsensusScore = double.NegativeInfinity;
        double consensusOffsetMs = offsets[0];

        foreach (double candidateOffset in offsets)
        {
            double score = 0.0;
            foreach (AnchorSyncMatch anchor in anchors)
            {
                double errorMs = Math.Abs(anchor.MeasuredOffsetMsAtAnchor - candidateOffset);
                double agreementWeight = Math.Exp(-errorMs / consistencyToleranceMs);
                score += Math.Max(0.0, anchor.ZScore) * (0.4 + anchor.NormalizedCorrelation) * agreementWeight;
            }

            if (score > bestConsensusScore)
            {
                bestConsensusScore = score;
                consensusOffsetMs = candidateOffset;
            }
        }

        return (bestConsensusScore, consensusOffsetMs, anchors);
    }

    private static (double OffsetMs, double Stretch) RefineLinearFit(
        IReadOnlyList<AnchorSyncMatch> anchors,
        double consensusOffsetMs,
        double baseStretch,
        double toleranceMs)
    {
        List<AnchorSyncMatch> inliers = anchors
            .Where(a => Math.Abs(a.MeasuredOffsetMsAtAnchor - consensusOffsetMs) <= toleranceMs)
            .ToList();

        if (inliers.Count < 2)
        {
            return (consensusOffsetMs, baseStretch);
        }

        double meanX = inliers.Average(a => a.MatchedSourceTimeSeconds);
        double meanY = inliers.Average(a => a.MasterTimeSeconds);

        double num = 0.0;
        double den = 0.0;
        foreach (AnchorSyncMatch a in inliers)
        {
            double dx = a.MatchedSourceTimeSeconds - meanX;
            double dy = a.MasterTimeSeconds - meanY;
            num += dx * dy;
            den += dx * dx;
        }

        if (den <= 1e-6)
        {
            return (consensusOffsetMs, baseStretch);
        }

        double slope = num / den;
        double interceptMs = (meanY - (slope * meanX)) * 1000.0;
        return (interceptMs, slope);
    }

    private static List<double> BuildCandidateStretchFactors(
        MediaSource primarySource,
        MediaSource additionalSource,
        double masterDurationSec,
        double additionalDurationSec)
    {
        var candidates = new List<double>
        {
            1.0,
            SyncMath.Pal25ToNtsc23976Factor,
            SyncMath.Ntsc23976ToPal25Factor,
            SyncMath.Pal25ToFilm24Factor,
            1.0 / SyncMath.Pal25ToFilm24Factor,
            SyncMath.Film24ToNtsc23976Factor,
            1.0 / SyncMath.Film24ToNtsc23976Factor
        };

        double? secFps = additionalSource.Tracks.FirstOrDefault(t => t.Type == MediaTrackType.Video)?.FrameRate;
        double? primFps = primarySource.Tracks.FirstOrDefault(t => t.Type == MediaTrackType.Video)?.FrameRate;
        if (secFps is > 0 && primFps is > 0)
        {
            candidates.Add(SyncMath.FromFpsConversion(secFps.Value, primFps.Value));
        }

        if (additionalDurationSec > 0 && masterDurationSec > 0)
        {
            double durRatio = masterDurationSec / additionalDurationSec;
            if (durRatio is > 0.85 and < 1.15)
            {
                candidates.Add(durRatio);
            }
        }

        var distinct = new List<double>();
        foreach (double c in candidates)
        {
            if (!distinct.Any(d => Math.Abs(d - c) < 0.0002))
            {
                distinct.Add(c);
            }
        }

        return distinct;
    }

    private static double SnapStretchIfNearStandard(double stretch)
    {
        double[] standards =
        [
            1.0,
            SyncMath.Pal25ToNtsc23976Factor,
            SyncMath.Ntsc23976ToPal25Factor,
            SyncMath.Pal25ToFilm24Factor,
            1.0 / SyncMath.Pal25ToFilm24Factor,
            SyncMath.Film24ToNtsc23976Factor,
            1.0 / SyncMath.Film24ToNtsc23976Factor
        ];

        foreach (double std in standards)
        {
            if (Math.Abs(stretch - std) < 0.0004)
            {
                return std;
            }
        }

        return stretch;
    }

    private static string DescribeStretch(double stretch)
    {
        if (Math.Abs(stretch - 1.0) < 0.0004) return "Kein Tempo-Stretch nötig";
        if (Math.Abs(stretch - SyncMath.Pal25ToNtsc23976Factor) < 0.0005) return "PAL 25 → 23,976 fps";
        if (Math.Abs(stretch - SyncMath.Ntsc23976ToPal25Factor) < 0.0005) return "23,976 → PAL 25 fps";
        if (Math.Abs(stretch - SyncMath.Pal25ToFilm24Factor) < 0.0005) return "PAL 25 → 24 fps";
        if (Math.Abs(stretch - (1.0 / SyncMath.Pal25ToFilm24Factor)) < 0.0005) return "24 → PAL 25 fps";
        return "Benutzerdefinierter Tempo-Faktor";
    }
}
