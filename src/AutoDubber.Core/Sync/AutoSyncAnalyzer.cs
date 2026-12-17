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
    Deep,

    /// <summary>
    /// Global full-track dynamic-programming path search across arbitrary multi-minute cut offsets
    /// (e.g. Extended vs. Theatrical cuts), paired with video black-fade/scene-cut snapping and 500 Hz refinement.
    /// </summary>
    ExtendedCut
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
        if (options.Precision is AutoSyncPrecision.Ultra or AutoSyncPrecision.Deep or AutoSyncPrecision.ExtendedCut &&
            masterDurationSec >= 60.0 &&
            masterDurationSec <= 14400.0)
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
        double? videoFpsStretch = GetVideoFpsStretchHint(primarySource, additionalSource);

        AutoSyncResult lowResult = EvaluateCandidatesFromEnvelopes(
            masterLowEnvelopes, secondaryLowEnvelopes, candidateStretches, CoarseEnvelopeRateHz, stretchMode,
            consistencyToleranceMs: 220.0, preferredStretch: videoFpsStretch);
        AutoSyncResult fullResult = EvaluateCandidatesFromEnvelopes(
            masterFullEnvelopes, secondaryFullEnvelopes, candidateStretches, CoarseEnvelopeRateHz, stretchMode,
            consistencyToleranceMs: 220.0, preferredStretch: videoFpsStretch);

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
        double? videoFpsStretch = GetVideoFpsStretchHint(primarySource, additionalSource);

        AutoSyncResult lowCoarse = EvaluateCandidatesFromEnvelopes(
            mLowList, sLowList, candidateStretches, CoarseEnvelopeRateHz, stretchMode,
            consistencyToleranceMs: 160.0, allowFreeSlopeOverride: false, preferredStretch: videoFpsStretch);
        AutoSyncResult fullCoarse = EvaluateCandidatesFromEnvelopes(
            mFullList, sFullList, candidateStretches, CoarseEnvelopeRateHz, stretchMode,
            consistencyToleranceMs: 160.0, allowFreeSlopeOverride: false, preferredStretch: videoFpsStretch);

        bool useLowpass = ScoreResultQuality(lowCoarse) >= ScoreResultQuality(fullCoarse);
        AutoSyncResult winningCoarse = useLowpass ? lowCoarse : fullCoarse;
        double stretch = winningCoarse.RecommendedSync.StretchFactor;
        double baseCoarseOffsetMs = winningCoarse.RecommendedSync.OffsetMs;

        // Pass 2: Dense grid scan across entire episode (Ultra: 6s/±45s, Deep: 3s/±120s, ExtendedCut: Global DP path)
        bool isExtendedCut = options.Precision == AutoSyncPrecision.ExtendedCut;
        double gridStepSec = options.Precision == AutoSyncPrecision.Deep ? 3.0 : 6.0;
        double corridorHalfSec = options.Precision == AutoSyncPrecision.Deep ? 120.0 : 45.0;
        statusProgress?.Report(isExtendedCut
            ? "Schnittfassungen: Berechne globale Ähnlichkeitsmatrix & monotonen Pfad…"
            : $"Extrem-Präzise: Scanne {gridStepSec:0}-Sekunden-Raster & lokalisiere Schnitte…");
        double[] rawGridSecEnv = useLowpass ? secondaryLow25 : secondaryFull25;
        double[] mGridEnv = useLowpass ? masterLow25 : masterFull25;
        double[] sScaledEnv = ResampleEnvelope(rawGridSecEnv, stretch);

        List<AnchorSyncMatch> denseMatches = isExtendedCut
            ? ScanGlobalMonotonicPath(
                mGridEnv,
                sScaledEnv,
                masterDurationSec,
                stretch,
                whisperResult?.Corridors,
                cancellationToken)
            : ScanDenseGrid(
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

        if (isExtendedCut)
        {
            AnchorSyncMatch? initialAnchor = denseMatches.FirstOrDefault(a => a.ZScore >= 3.0 && a.NormalizedCorrelation >= 0.25)
                ?? denseMatches.FirstOrDefault();
            if (initialAnchor is not null)
            {
                baseCoarseOffsetMs = initialAnchor.MeasuredOffsetMsAtAnchor;
            }
        }

        List<(double StartMs, double CoarseOffsetMs, List<AnchorSyncMatch> SegmentAnchors)> segments =
            SegmentDenseMatches(denseMatches, fullMasterPcm, baseCoarseOffsetMs, masterEnv25: mGridEnv, secondaryScaled25: sScaledEnv);

        // Fix 1 & 4: Detect linear stretch drift hidden as many small cuts or missed in Pass 1
        bool driftReScanned = false;
        (bool driftDetected, double correctedStretch, double correctedOffsetMs, double _, double _) =
            TryEstimateLinearDriftFromDenseMatches(
                denseMatches,
                stretch,
                relaxedForStaircase: !isExtendedCut && HasMonotonicDriftStaircase(segments));

        if (driftDetected && Math.Abs(correctedStretch - stretch) >= 1e-5)
        {
            driftReScanned = true;
            stretch = correctedStretch;
            baseCoarseOffsetMs = correctedOffsetMs;
            statusProgress?.Report($"Extrem-Präzise: Korrigiere linearen Drift (Stretch {stretch:0.#####}) & scanne neu…");
            sScaledEnv = ResampleEnvelope(rawGridSecEnv, stretch);
            denseMatches = isExtendedCut
                ? ScanGlobalMonotonicPath(
                    mGridEnv,
                    sScaledEnv,
                    masterDurationSec,
                    stretch,
                    whisperResult?.Corridors,
                    cancellationToken)
                : ScanDenseGrid(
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
            segments = SegmentDenseMatches(denseMatches, fullMasterPcm, baseCoarseOffsetMs, masterEnv25: mGridEnv, secondaryScaled25: sScaledEnv);
        }

        string? staircaseNote = null;
        if (!isExtendedCut && HasMonotonicDriftStaircase(segments))
        {
            segments = SegmentDenseMatches(denseMatches, fullMasterPcm, baseCoarseOffsetMs, minOffsetStepMs: 450.0, masterEnv25: mGridEnv, secondaryScaled25: sScaledEnv);
            staircaseNote = "⚠ Mehrere kleine Drift-Sprünge erkannt – Schnitt-Schwelle erhöht, ggf. Stretch manuell prüfen.";
        }

        if (isExtendedCut && segments.Count > 1)
        {
            segments = await VideoCutSnapper.SnapSegmentBoundariesAsync(
                _ffmpegPath,
                primarySource,
                additionalSource,
                segments,
                stretch,
                fullMasterPcm,
                statusProgress,
                cancellationToken).ConfigureAwait(false);
        }

        // Pass 3: Refine each segment at 500 Hz (< 2 ms)
        statusProgress?.Report("Extrem-Präzise: Verfeinere Segmente mit 500 Hz Sub-Sample-FFT…");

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

        List<(double StartMs, double FineOffsetMs)> mergedOffsets = MergeIndistinctRefinedSegments(refinedOffsets, minDeltaMs: 160.0);
        double initialOffsetMs = mergedOffsets[0].FineOffsetMs;
        List<SyncCutPoint>? cutPoints = mergedOffsets.Count > 1
            ? mergedOffsets.Skip(1).Select(r => new SyncCutPoint(Math.Round(r.StartMs), r.FineOffsetMs)).ToList()
            : null;

        var finalSync = new SyncSettings(
            OffsetMs: initialOffsetMs,
            StretchFactor: Math.Round(stretch, 7),
            StretchMode: stretchMode,
            CutPoints: cutPoints);

        double finalConfidence = winningCoarse.ConfidenceScore;
        if (driftReScanned || isExtendedCut)
        {
            List<AnchorSyncMatch> reliableDense = denseMatches
                .Where(a => a.ZScore >= 3.5 && a.NormalizedCorrelation >= 0.30)
                .ToList();
            if (reliableDense.Count > 0)
            {
                double denseConf = Math.Clamp(
                    (reliableDense.Average(a => a.ZScore) / 7.0) * 0.6 +
                    reliableDense.Average(a => a.NormalizedCorrelation) * 0.4,
                    0.0,
                    1.0);
                finalConfidence = Math.Max(finalConfidence, denseConf);
            }
        }

        string? cutWarning = cutPoints is { Count: > 0 }
            ? FormatSegmentCutSummary(initialOffsetMs, cutPoints)
            : null;
        if (!string.IsNullOrWhiteSpace(staircaseNote))
        {
            cutWarning = string.IsNullOrWhiteSpace(cutWarning) ? staircaseNote : $"{cutWarning}\n{staircaseNote}";
        }

        string summary = FormatSummary(finalSync, finalConfidence, cutWarning);
        return new AutoSyncResult(
            finalSync,
            Math.Abs(stretch - 1.0) >= 1e-5,
            finalConfidence,
            summary,
            denseMatches.Count > 0 ? denseMatches : winningCoarse.Anchors,
            cutWarning);
    }

    internal static List<AnchorSyncMatch> ScanDenseGrid(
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

            // Evaluate ALL distinct Whisper corridors covering mStart (instead of only the first match,
            // so a spurious bogus corridor never shadows the true offset at this timestamp).
            if (whisperCorridors is { Count: > 0 })
            {
                var testedCenters = new List<double> { centerOffsetMs };
                foreach (WhisperCorridorHint hint in whisperCorridors)
                {
                    if (mStart < hint.MasterStartSec - 15.0 || mStart > hint.MasterEndSec + 15.0)
                    {
                        continue;
                    }

                    if (testedCenters.Any(c => Math.Abs(hint.EstimatedOffsetMs - c) <= 15_000.0))
                    {
                        continue;
                    }

                    testedCenters.Add(hint.EstimatedOffsetMs);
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

    internal static List<AnchorSyncMatch> ScanGlobalMonotonicPath(
        double[] masterEnv25,
        double[] secondaryScaled25,
        double masterDurationSec,
        double stretch,
        IReadOnlyList<WhisperCorridorHint>? whisperCorridors,
        CancellationToken ct)
    {
        const double globalRateHz = CoarseEnvelopeRateHz * 0.5; // 12.5 Hz (80 ms bins)
        const double globalWindowSec = 16.0;
        const double globalStepSec = 4.0;
        int windowBins12 = (int)(globalWindowSec * globalRateHz);
        int minPeakSepBins12 = (int)(6.0 * globalRateHz);

        double[] master12 = DownsampleEnvelopeByTwo(masterEnv25);
        double[] sec12 = DownsampleEnvelopeByTwo(secondaryScaled25);
        if (master12.Length < windowBins12 || sec12.Length <= windowBins12 + 10)
        {
            return [];
        }

        var stepStarts = new List<double>();
        for (double mStart = 10.0; mStart + globalWindowSec <= masterDurationSec - 15.0; mStart += globalStepSec)
        {
            int bin = (int)(mStart * globalRateHz);
            if (bin + windowBins12 > master12.Length)
            {
                break;
            }
            stepStarts.Add(mStart);
        }

        if (stepStarts.Count == 0)
        {
            return [];
        }

        var prepared = new FastFft.PreparedSearchEnvelope(sec12, windowBins12);
        var stepCandidates = new IReadOnlyList<AnchorSyncMatch>[stepStarts.Count];

        Parallel.For(
            0,
            stepStarts.Count,
            new ParallelOptions { CancellationToken = ct },
            idx =>
            {
                double mStart = stepStarts[idx];
                int mBin = (int)(mStart * globalRateHz);
                List<(int Index, double PeakNcc, double ZScore)> peaks = prepared.FindTopMatches(
                    master12.AsSpan(mBin, windowBins12),
                    maxCandidates: 5,
                    minSeparationBins: minPeakSepBins12);

                var anchors = new List<AnchorSyncMatch>(peaks.Count);
                foreach ((int secBin, double ncc, double z) in peaks)
                {
                    double matchedScaledSec = secBin / globalRateHz;
                    double matchedSrcSec = matchedScaledSec / stretch;
                    double offsetMs = (mStart - matchedScaledSec) * 1000.0;

                    double zBoosted = z;
                    if (whisperCorridors is { Count: > 0 } &&
                        whisperCorridors.Any(c =>
                            mStart >= c.MasterStartSec - 15.0 &&
                            mStart <= c.MasterEndSec + 15.0 &&
                            Math.Abs(offsetMs - c.EstimatedOffsetMs) <= 8_000.0))
                    {
                        zBoosted += 1.2;
                    }

                    anchors.Add(new AnchorSyncMatch(mStart, matchedSrcSec, offsetMs, ncc, zBoosted));
                }

                stepCandidates[idx] = anchors;
            });

        List<(double MasterSec, double OffsetMs)> guidingPath = SolveGlobalMonotonicPath(
            stepStarts,
            stepCandidates);

        if (guidingPath.Count == 0)
        {
            return [];
        }

        // Local 25 Hz corridor pass along the recovered global path (3s dense step, 16s window, ±10s corridor)
        const double fineGridStepSec = 3.0;
        const double fineWindowSec = 16.0;
        int fineWindowBins = (int)(fineWindowSec * CoarseEnvelopeRateHz);
        int fineCorridorHalfBins = (int)(10.0 * CoarseEnvelopeRateHz);

        var denseMatches = new List<AnchorSyncMatch>();
        int pathCursor = 0;

        for (double mStart = 10.0; mStart + fineWindowSec <= masterDurationSec - 15.0; mStart += fineGridStepSec)
        {
            ct.ThrowIfCancellationRequested();
            int mBinStart = (int)(mStart * CoarseEnvelopeRateHz);
            if (mBinStart + fineWindowBins >= masterEnv25.Length)
            {
                break;
            }

            while (pathCursor + 1 < guidingPath.Count &&
                   Math.Abs(guidingPath[pathCursor + 1].MasterSec - mStart) <= Math.Abs(guidingPath[pathCursor].MasterSec - mStart))
            {
                pathCursor++;
            }

            double guideOffsetMs = guidingPath[pathCursor].OffsetMs;
            ReadOnlySpan<double> refSlice = masterEnv25.AsSpan(mBinStart, fineWindowBins);
            AnchorSyncMatch? match = EvaluateCorridorSlice(
                refSlice,
                secondaryScaled25,
                mStart,
                fineWindowBins,
                fineCorridorHalfBins,
                stretch,
                guideOffsetMs);

            if (match is not null)
            {
                denseMatches.Add(match);
            }
        }

        return denseMatches;
    }

    private sealed record DpPathNode(
        double OffsetMs,
        double LastMatchedSrcSec,
        double TotalScore,
        int PrevIndex,
        bool HasAnchor);

    internal static List<(double MasterSec, double OffsetMs)> SolveGlobalMonotonicPath(
        IReadOnlyList<double> stepTimesSec,
        IReadOnlyList<IReadOnlyList<AnchorSyncMatch>> stepCandidates)
    {
        if (stepTimesSec.Count == 0 || stepTimesSec.Count != stepCandidates.Count)
        {
            return [];
        }

        int n = stepTimesSec.Count;
        var dpLayers = new List<DpPathNode>[n];

        // Step 0: always keep an explicit unanchored start-fresh option so noisy intros never lock a false baseline
        var firstLayer = new List<DpPathNode>
        {
            new(0.0, 0.0, 0.0, -1, HasAnchor: false)
        };
        foreach (AnchorSyncMatch c in stepCandidates[0])
        {
            if (c.ZScore >= 2.3 && c.NormalizedCorrelation >= 0.18)
            {
                double reward = Math.Min(12.0, c.ZScore) * (0.4 + c.NormalizedCorrelation);
                firstLayer.Add(new DpPathNode(c.MeasuredOffsetMsAtAnchor, c.MatchedSourceTimeSeconds, reward, -1, HasAnchor: true));
            }
        }
        dpLayers[0] = firstLayer;

        const double plateauToleranceMs = 300.0;
        const double cutPenaltyBase = 7.5;

        for (int i = 1; i < n; i++)
        {
            List<DpPathNode> prevLayer = dpLayers[i - 1];
            var currLayer = new List<DpPathNode>(32);

            // Preserve the unanchored "start fresh later" node across steps
            int prevUnanchoredIdx = prevLayer.FindIndex(x => !x.HasAnchor);
            if (prevUnanchoredIdx >= 0)
            {
                DpPathNode un = prevLayer[prevUnanchoredIdx];
                currLayer.Add(new DpPathNode(0.0, 0.0, un.TotalScore - 0.25, prevUnanchoredIdx, HasAnchor: false));
            }

            foreach (AnchorSyncMatch c in stepCandidates[i])
            {
                if (c.ZScore < 2.3 || c.NormalizedCorrelation < 0.18)
                {
                    continue;
                }

                double reward = Math.Min(12.0, c.ZScore) * (0.4 + c.NormalizedCorrelation);
                double bestTotal = double.NegativeInfinity;
                int bestPrev = 0;

                for (int p = 0; p < prevLayer.Count; p++)
                {
                    DpPathNode prev = prevLayer[p];
                    double penalty = 0.0;
                    if (prev.HasAnchor)
                    {
                        double absDeltaMs = Math.Abs(c.MeasuredOffsetMsAtAnchor - prev.OffsetMs);
                        if (absDeltaMs > plateauToleranceMs)
                        {
                            double srcAdvance = c.MatchedSourceTimeSeconds - prev.LastMatchedSrcSec;
                            penalty = srcAdvance >= -1.5
                                ? cutPenaltyBase + Math.Min(1.5, absDeltaMs / 200_000.0)
                                : 24.0 + Math.Min(20.0, Math.Abs(srcAdvance) * 0.5);
                        }
                    }

                    double candidateTotal = prev.TotalScore + reward - penalty;
                    if (candidateTotal > bestTotal)
                    {
                        bestTotal = candidateTotal;
                        bestPrev = p;
                    }
                }

                currLayer.Add(new DpPathNode(c.MeasuredOffsetMsAtAnchor, c.MatchedSourceTimeSeconds, bestTotal, bestPrev, HasAnchor: true));
            }

            // Allow established plateaus to carry silently across quiet or deleted scenes
            for (int p = 0; p < prevLayer.Count; p++)
            {
                DpPathNode prev = prevLayer[p];
                if (!prev.HasAnchor ||
                    currLayer.Any(nNode => nNode.HasAnchor && Math.Abs(nNode.OffsetMs - prev.OffsetMs) <= plateauToleranceMs))
                {
                    continue;
                }

                double carryScore = prev.TotalScore - 0.8;
                currLayer.Add(new DpPathNode(prev.OffsetMs, prev.LastMatchedSrcSec, carryScore, p, HasAnchor: true));
            }

            if (currLayer.Count == 0)
            {
                currLayer.Add(new DpPathNode(prevLayer[0].OffsetMs, prevLayer[0].LastMatchedSrcSec, prevLayer[0].TotalScore, 0, prevLayer[0].HasAnchor));
            }

            // Keep top distinct states bounded while always preserving the unanchored start-fresh path
            currLayer.Sort((a, b) => b.TotalScore.CompareTo(a.TotalScore));
            var pruned = new List<DpPathNode>(64);
            DpPathNode? unanchoredCurr = currLayer.FirstOrDefault(x => !x.HasAnchor);
            if (unanchoredCurr is not null)
            {
                pruned.Add(unanchoredCurr);
            }

            foreach (DpPathNode node in currLayer)
            {
                if (pruned.Count >= 64) break;
                if (!node.HasAnchor) continue;
                if (!pruned.Any(x => x.HasAnchor && Math.Abs(x.OffsetMs - node.OffsetMs) <= plateauToleranceMs))
                {
                    pruned.Add(node);
                }
            }

            dpLayers[i] = pruned;
        }

        // Backtrack from highest-scoring final node
        int bestFinalIdx = 0;
        for (int p = 1; p < dpLayers[n - 1].Count; p++)
        {
            if (dpLayers[n - 1][p].TotalScore > dpLayers[n - 1][bestFinalIdx].TotalScore)
            {
                bestFinalIdx = p;
            }
        }

        var rawBacktrack = new DpPathNode[n];
        int traceIdx = bestFinalIdx;
        for (int i = n - 1; i >= 0; i--)
        {
            DpPathNode node = dpLayers[i][Math.Clamp(traceIdx, 0, dpLayers[i].Count - 1)];
            rawBacktrack[i] = node;
            traceIdx = node.PrevIndex;
        }

        // Fill any leading unanchored intro steps with the first locked scene's offset
        double firstLockedOffset = rawBacktrack.FirstOrDefault(x => x.HasAnchor)?.OffsetMs ?? 0.0;
        var path = new List<(double MasterSec, double OffsetMs)>(n);
        for (int i = 0; i < n; i++)
        {
            double off = rawBacktrack[i].HasAnchor ? rawBacktrack[i].OffsetMs : firstLockedOffset;
            path.Add((stepTimesSec[i], off));
        }

        return path;
    }

    private static double[] DownsampleEnvelopeByTwo(ReadOnlySpan<double> env25)
    {
        int outLen = env25.Length / 2;
        if (outLen <= 0)
        {
            return [];
        }

        var res = new double[outLen];
        for (int i = 0; i < outLen; i++)
        {
            res[i] = 0.5 * (env25[i * 2] + env25[(i * 2) + 1]);
        }

        return res;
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
        double fallbackOffsetMs,
        double minOffsetStepMs = 200.0,
        double[]? masterEnv25 = null,
        double[]? secondaryScaled25 = null)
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

        double stepThresholdMs = Math.Max(200.0, minOffsetStepMs);
        const double plateauToleranceMs = 200.0;

        // Seed Segment 0 from the first confirmed cluster (>= 3 out of 4 consecutive anchors agreeing)
        // so an isolated noisy anchor near t=0 never poisons the initial baseline.
        int seedIndex = 0;
        double seedMedian = reliable[0].MeasuredOffsetMsAtAnchor;
        for (int i = 0; i <= reliable.Count - 4; i++)
        {
            List<AnchorSyncMatch> window = reliable.Skip(i).Take(4).ToList();
            double med = window.Select(a => a.MeasuredOffsetMsAtAnchor).OrderBy(v => v).ElementAt(2);
            if (window.Count(a => Math.Abs(a.MeasuredOffsetMsAtAnchor - med) <= plateauToleranceMs) >= 3)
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

            if (diff > stepThresholdMs)
            {
                // Look ahead to verify a sustained shift: curr itself must match newMedian,
                // and >= 4 of the next 5 (or all >= 3 at tail) reliable anchors must agree.
                List<AnchorSyncMatch> lookahead = reliable.Skip(i).Take(5).ToList();
                if (lookahead.Count >= 3)
                {
                    double newMedian = lookahead.Select(a => a.MeasuredOffsetMsAtAnchor).OrderBy(v => v).ElementAt(lookahead.Count / 2);
                    int agreeingWithNew = lookahead.Count(a => Math.Abs(a.MeasuredOffsetMsAtAnchor - newMedian) <= plateauToleranceMs);
                    int requiredAgree = lookahead.Count >= 5 ? 4 : lookahead.Count;

                    if (agreeingWithNew >= requiredAgree &&
                        Math.Abs(curr.MeasuredOffsetMsAtAnchor - newMedian) <= plateauToleranceMs &&
                        Math.Abs(newMedian - currentMedian) > stepThresholdMs &&
                        currentAnchors.Count >= 3)
                    {
                        segments.Add((currentSegmentStartMs, currentMedian, currentAnchors));

                        double prevSec = currentAnchors[^1].MasterTimeSeconds;
                        double nextSec = curr.MasterTimeSeconds;

                        // Narrow gap using all dense matches (20s windows -> center near +10s)
                        AnchorSyncMatch? tighterOld = orderedAll.LastOrDefault(a =>
                            a.MasterTimeSeconds >= prevSec &&
                            a.MasterTimeSeconds <= nextSec &&
                            a.NormalizedCorrelation >= 0.25 &&
                            Math.Abs(a.MeasuredOffsetMsAtAnchor - currentMedian) <= plateauToleranceMs);
                        if (tighterOld is not null)
                        {
                            prevSec = tighterOld.MasterTimeSeconds;
                        }

                        AnchorSyncMatch? tighterNew = orderedAll.FirstOrDefault(a =>
                            a.MasterTimeSeconds >= prevSec &&
                            a.MasterTimeSeconds <= nextSec &&
                            a.NormalizedCorrelation >= 0.25 &&
                            Math.Abs(a.MeasuredOffsetMsAtAnchor - newMedian) <= plateauToleranceMs);
                        double tightNewSec = tighterNew?.MasterTimeSeconds ?? nextSec;

                        double cutSec = RefineCutBoundaryAndSilence(
                            masterEnv25,
                            secondaryScaled25,
                            fullMasterPcm,
                            currentMedian,
                            newMedian,
                            prevSec,
                            tightNewSec);

                        currentSegmentStartMs = cutSec * 1000.0;
                        currentAnchors = [curr];
                        currentMedian = newMedian;
                        continue;
                    }
                }

                // Single outlier or transient jump: ignore without breaking segment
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

        // Collapse short sandwich blips AND drop isolated extreme wrong-corridor spike segments
        for (int s = segments.Count - 2; s >= 1; s--)
        {
            if (segments[s].SegmentAnchors.Count >= 6)
            {
                continue;
            }

            double prevOffset = segments[s - 1].CoarseOffsetMs;
            double currOffset = segments[s].CoarseOffsetMs;
            double nextOffset = segments[s + 1].CoarseOffsetMs;

            if (Math.Abs(prevOffset - nextOffset) <= plateauToleranceMs)
            {
                segments[s - 1].SegmentAnchors.AddRange(segments[s + 1].SegmentAnchors);
                segments.RemoveAt(s + 1);
                segments.RemoveAt(s);
                continue;
            }

            double diffFromPrev = currOffset - prevOffset;
            double diffFromNext = currOffset - nextOffset;
            double neighborGap = Math.Abs(prevOffset - nextOffset);
            if (Math.Sign(diffFromPrev) == Math.Sign(diffFromNext) &&
                Math.Min(Math.Abs(diffFromPrev), Math.Abs(diffFromNext)) > Math.Max(15_000.0, neighborGap * 3.0))
            {
                double prevLastSec = segments[s - 1].SegmentAnchors[^1].MasterTimeSeconds;
                double nextFirstSec = segments[s + 1].SegmentAnchors[0].MasterTimeSeconds;
                double snappedCutSec = RefineCutBoundaryAndSilence(
                    masterEnv25,
                    secondaryScaled25,
                    fullMasterPcm,
                    prevOffset,
                    nextOffset,
                    prevLastSec,
                    nextFirstSec);

                segments[s + 1] = (snappedCutSec * 1000.0, nextOffset, segments[s + 1].SegmentAnchors);
                segments.RemoveAt(s);
            }
        }

        return segments;
    }

    internal static bool HasMonotonicDriftStaircase(
        IReadOnlyList<(double StartMs, double CoarseOffsetMs, List<AnchorSyncMatch> SegmentAnchors)> segments)
    {
        if (segments.Count < 5)
        {
            return false;
        }

        int currentRun = 0;
        int prevSign = 0;
        int maxRun = 0;

        for (int i = 1; i < segments.Count; i++)
        {
            double delta = segments[i].CoarseOffsetMs - segments[i - 1].CoarseOffsetMs;
            double absDelta = Math.Abs(delta);
            if (absDelta is <= 150.0 or > 1500.0)
            {
                currentRun = 0;
                prevSign = 0;
                continue;
            }

            int sign = Math.Sign(delta);
            if (sign == prevSign)
            {
                currentRun++;
            }
            else
            {
                currentRun = 1;
                prevSign = sign;
            }

            if (currentRun > maxRun)
            {
                maxRun = currentRun;
            }
        }

        return maxRun >= 4;
    }

    internal static List<(double StartMs, double FineOffsetMs)> MergeIndistinctRefinedSegments(
        IReadOnlyList<(double StartMs, double FineOffsetMs)> refinedOffsets,
        double minDeltaMs = 160.0)
    {
        var merged = new List<(double StartMs, double FineOffsetMs)>(refinedOffsets.Count);
        if (refinedOffsets.Count == 0)
        {
            return merged;
        }

        merged.Add(refinedOffsets[0]);
        for (int i = 1; i < refinedOffsets.Count; i++)
        {
            if (Math.Abs(refinedOffsets[i].FineOffsetMs - merged[^1].FineOffsetMs) >= minDeltaMs)
            {
                merged.Add(refinedOffsets[i]);
            }
        }

        return merged;
    }

    internal static (bool Detected, double CorrectedStretch, double CorrectedOffsetMs, double InlierRatio, double DriftSpanMs)
        TryEstimateLinearDriftFromDenseMatches(
            IReadOnlyList<AnchorSyncMatch> denseMatches,
            double currentStretch,
            double minDriftSpanMs = 280.0,
            bool relaxedForStaircase = false)
    {
        List<AnchorSyncMatch> reliable = denseMatches
            .Where(a => a.ZScore >= 3.5 && a.NormalizedCorrelation >= 0.30)
            .OrderBy(a => a.MasterTimeSeconds)
            .ToList();

        if (reliable.Count < 8)
        {
            reliable = denseMatches
                .Where(a => a.ZScore >= 3.0 && a.NormalizedCorrelation >= 0.25)
                .OrderBy(a => a.MasterTimeSeconds)
                .ToList();
        }

        if (reliable.Count < 8)
        {
            return (false, currentStretch, 0.0, 0.0, 0.0);
        }

        double spanSec = reliable[^1].MasterTimeSeconds - reliable[0].MasterTimeSeconds;
        if (spanSec < 120.0)
        {
            return (false, currentStretch, 0.0, 0.0, 0.0);
        }

        const double inlierTolMs = 160.0;
        (double baseScore, int baseInliers, double _) = ScoreLinearStretchLine(reliable, currentStretch, inlierTolMs);

        // Sample up to ~32 evenly spaced anchors so 2-point RANSAC stays sub-millisecond even on 800-point Deep scans.
        int step = Math.Max(1, reliable.Count / 32);
        var sampleIndices = new List<int>(36);
        for (int idx = 0; idx < reliable.Count; idx += step)
        {
            sampleIndices.Add(idx);
        }
        if (sampleIndices[^1] != reliable.Count - 1)
        {
            sampleIndices.Add(reliable.Count - 1);
        }

        double bestRansacScore = baseScore;
        double bestRansacSlope = currentStretch;
        double bestRansacOffsetSec = 0.0;
        double minPairSpanSec = Math.Max(60.0, spanSec * 0.20);

        for (int a = 0; a < sampleIndices.Count; a++)
        {
            AnchorSyncMatch p1 = reliable[sampleIndices[a]];
            for (int b = a + 1; b < sampleIndices.Count; b++)
            {
                AnchorSyncMatch p2 = reliable[sampleIndices[b]];
                if (p2.MasterTimeSeconds - p1.MasterTimeSeconds < minPairSpanSec)
                {
                    continue;
                }

                double dx = p2.MatchedSourceTimeSeconds - p1.MatchedSourceTimeSeconds;
                if (dx <= 30.0)
                {
                    continue;
                }

                double slope = (p2.MasterTimeSeconds - p1.MasterTimeSeconds) / dx;
                if (slope is < 0.85 or > 1.15)
                {
                    continue;
                }

                double impliedDriftMs = Math.Abs((slope / currentStretch) - 1.0) * spanSec * 1000.0;
                if (impliedDriftMs < minDriftSpanMs)
                {
                    continue;
                }

                double offsetSec = p1.MasterTimeSeconds - (slope * p1.MatchedSourceTimeSeconds);
                (double score, int inliers) = EvaluateFixedLine(reliable, slope, offsetSec, inlierTolMs);
                if (inliers >= 6 && score > bestRansacScore)
                {
                    bestRansacScore = score;
                    bestRansacSlope = slope;
                    bestRansacOffsetSec = offsetSec;
                }
            }
        }

        if (Math.Abs(bestRansacSlope - currentStretch) < 1e-6)
        {
            return (false, currentStretch, 0.0, 0.0, 0.0);
        }

        // OLS refinement over broad inliers of the winning RANSAC line
        List<AnchorSyncMatch> lineInliers = reliable
            .Where(a => Math.Abs((a.MasterTimeSeconds - ((bestRansacSlope * a.MatchedSourceTimeSeconds) + bestRansacOffsetSec)) * 1000.0) <= 200.0)
            .ToList();

        if (lineInliers.Count < 8)
        {
            return (false, currentStretch, 0.0, 0.0, 0.0);
        }

        double inlierSpanSec = lineInliers[^1].MasterTimeSeconds - lineInliers[0].MasterTimeSeconds;
        if (inlierSpanSec < Math.Max(120.0, spanSec * 0.45))
        {
            return (false, currentStretch, 0.0, 0.0, 0.0);
        }

        double meanX = lineInliers.Average(a => a.MatchedSourceTimeSeconds);
        double meanY = lineInliers.Average(a => a.MasterTimeSeconds);
        double num = 0.0;
        double den = 0.0;
        foreach (AnchorSyncMatch a in lineInliers)
        {
            double dx = a.MatchedSourceTimeSeconds - meanX;
            double dy = a.MasterTimeSeconds - meanY;
            num += dx * dy;
            den += dx * dx;
        }

        if (den <= 1e-6)
        {
            return (false, currentStretch, 0.0, 0.0, 0.0);
        }

        double refinedSlope = num / den;
        if (refinedSlope is < 0.85 or > 1.15)
        {
            return (false, currentStretch, 0.0, 0.0, 0.0);
        }

        // Snap only toward known non-1.0 FPS standards (never snap an established drift back to 1.0)
        double snapped = SnapStretchIfNearStandard(refinedSlope);
        double finalStretch = Math.Abs(snapped - 1.0) >= 0.0004 ? snapped : refinedSlope;
        double finalDriftSpanMs = Math.Abs((finalStretch / currentStretch) - 1.0) * spanSec * 1000.0;
        if (finalDriftSpanMs < minDriftSpanMs)
        {
            return (false, currentStretch, 0.0, 0.0, finalDriftSpanMs);
        }

        List<double> candidateOffsetsSec = lineInliers
            .Select(a => a.MasterTimeSeconds - (finalStretch * a.MatchedSourceTimeSeconds))
            .OrderBy(v => v)
            .ToList();
        double medianOffsetSec = candidateOffsetsSec[candidateOffsetsSec.Count / 2];
        (double finalScore, int finalInliers) = EvaluateFixedLine(reliable, finalStretch, medianOffsetSec, inlierTolMs);

        double inlierRatio = finalInliers / (double)reliable.Count;
        double baseInlierRatio = baseInliers / (double)reliable.Count;
        double minRatio = relaxedForStaircase ? 0.65 : 0.70;
        double scoreMultiplier = relaxedForStaircase ? 1.08 : 1.15;
        int minInlierGain = relaxedForStaircase
            ? baseInliers + 2
            : Math.Max(baseInliers + 4, (int)Math.Ceiling(baseInliers * 1.35));

        bool strongMajorSlope = inlierRatio >= minRatio &&
                                finalInliers >= minInlierGain &&
                                finalScore > baseScore * scoreMultiplier;

        // Also handle cases with both uncompensated stretch AND a large mid-episode cut (e.g. 50/50 split)
        // where the wrong stretch collapses near zero consensus while the true slope explains one whole half.
        bool splitEpisodeSlope = baseInlierRatio <= 0.25 &&
                                 inlierRatio >= 0.45 &&
                                 finalInliers >= Math.Max(10, baseInliers * 3) &&
                                 finalScore > baseScore * 1.5;

        if (strongMajorSlope || splitEpisodeSlope)
        {
            return (true, finalStretch, Math.Round(medianOffsetSec * 1000.0, 1), inlierRatio, finalDriftSpanMs);
        }

        return (false, currentStretch, 0.0, inlierRatio, finalDriftSpanMs);
    }

    private static (double BestScore, int BestInliers, double BestOffsetSec) ScoreLinearStretchLine(
        IReadOnlyList<AnchorSyncMatch> anchors,
        double stretch,
        double inlierToleranceMs)
    {
        var impliedOffsetsSec = new List<double>(anchors.Count);
        foreach (AnchorSyncMatch a in anchors)
        {
            impliedOffsetsSec.Add(a.MasterTimeSeconds - (stretch * a.MatchedSourceTimeSeconds));
        }

        double bestScore = double.NegativeInfinity;
        int bestInliers = 0;
        double bestOffsetSec = impliedOffsetsSec[0];

        int step = Math.Max(1, anchors.Count / 40);
        for (int i = 0; i < impliedOffsetsSec.Count; i += step)
        {
            double candSec = impliedOffsetsSec[i];
            (double score, int inliers) = EvaluateFixedLine(anchors, stretch, candSec, inlierToleranceMs);
            if (score > bestScore)
            {
                bestScore = score;
                bestInliers = inliers;
                bestOffsetSec = candSec;
            }
        }

        return (bestScore, bestInliers, bestOffsetSec);
    }

    private static (double Score, int Inliers) EvaluateFixedLine(
        IReadOnlyList<AnchorSyncMatch> anchors,
        double stretch,
        double offsetSec,
        double inlierToleranceMs)
    {
        double score = 0.0;
        int inliers = 0;
        foreach (AnchorSyncMatch a in anchors)
        {
            double errMs = Math.Abs((a.MasterTimeSeconds - ((stretch * a.MatchedSourceTimeSeconds) + offsetSec)) * 1000.0);
            if (errMs <= inlierToleranceMs)
            {
                inliers++;
            }

            score += Math.Max(0.0, a.ZScore) * (0.4 + a.NormalizedCorrelation) * Math.Exp(-errMs / inlierToleranceMs);
        }

        return (score, inliers);
    }

    internal static double RefineCutBoundaryAndSilence(
        double[]? masterEnv25,
        double[]? secondaryScaled25,
        short[]? fullMasterPcm,
        double oldOffsetMs,
        double newOffsetMs,
        double prevOldAnchorSec,
        double nextNewAnchorSec)
    {
        if (masterEnv25 is { Length: > 0 } && secondaryScaled25 is { Length: > 0 })
        {
            const double probeSec = 5.0;
            const int probeBins = (int)(probeSec * CoarseEnvelopeRateHz);
            double scanStart = Math.Max(0.0, prevOldAnchorSec);
            double scanEnd = Math.Max(scanStart + probeSec, nextNewAnchorSec + 16.0);
            int maxSteps = Math.Min(60, (int)Math.Floor(scanEnd - scanStart) + 1);

            var probes = new List<(double MidSec, double NccOld, double NccNew)>(maxSteps);
            double maxObservedNcc = 0.0;

            for (double t = scanStart; t <= scanEnd && probes.Count < maxSteps; t += 1.0)
            {
                int mBin = (int)(t * CoarseEnvelopeRateHz);
                if (mBin + probeBins > masterEnv25.Length)
                {
                    break;
                }

                ReadOnlySpan<double> refSlice = masterEnv25.AsSpan(mBin, probeBins);
                double nccOld = ComputeBestLocalNcc(refSlice, secondaryScaled25, t - (oldOffsetMs / 1000.0), CoarseEnvelopeRateHz);
                double nccNew = ComputeBestLocalNcc(refSlice, secondaryScaled25, t - (newOffsetMs / 1000.0), CoarseEnvelopeRateHz);
                maxObservedNcc = Math.Max(maxObservedNcc, Math.Max(nccOld, nccNew));
                probes.Add((t + (probeSec * 0.5), nccOld, nccNew));
            }

            if (probes.Count >= 4 && maxObservedNcc >= 0.25)
            {
                double bestScore = double.NegativeInfinity;
                double bestSplitSec = probes[probes.Count / 2].MidSec;

                for (int splitIdx = 1; splitIdx < probes.Count; splitIdx++)
                {
                    double score = 0.0;
                    for (int k = 0; k < splitIdx; k++)
                    {
                        score += probes[k].NccOld - probes[k].NccNew;
                    }
                    for (int k = splitIdx; k < probes.Count; k++)
                    {
                        score += probes[k].NccNew - probes[k].NccOld;
                    }

                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestSplitSec = (probes[splitIdx - 1].MidSec + probes[splitIdx].MidSec) * 0.5;
                    }
                }

                if (bestScore > 0.2)
                {
                    return FindQuietestPauseInRange(
                        fullMasterPcm,
                        Math.Max(0.0, bestSplitSec - 2.5),
                        bestSplitSec + 2.5,
                        expandTailSec: 0.0);
                }
            }
        }

        double fallbackStart = prevOldAnchorSec + 6.0;
        double fallbackEnd = Math.Max(fallbackStart + 1.0, nextNewAnchorSec + 12.0);
        return FindQuietestPauseInRange(fullMasterPcm, fallbackStart, fallbackEnd);
    }

    private static double ComputeBestLocalNcc(
        ReadOnlySpan<double> refSlice,
        double[] secEnv,
        double expectedStartSec,
        int envRateHz,
        int maxLagBins = 8)
    {
        int n = refSlice.Length;
        double refSum = 0.0;
        for (int i = 0; i < n; i++) refSum += refSlice[i];
        double refMean = refSum / n;

        double refVar = 0.0;
        for (int i = 0; i < n; i++)
        {
            double d = refSlice[i] - refMean;
            refVar += d * d;
        }
        if (refVar <= 1e-9)
        {
            return 0.0;
        }

        int baseStart = (int)Math.Round(expectedStartSec * envRateHz);
        double bestNcc = 0.0;

        for (int lag = -maxLagBins; lag <= maxLagBins; lag++)
        {
            int sStart = baseStart + lag;
            if (sStart < 0 || sStart + n > secEnv.Length)
            {
                continue;
            }

            double secSum = 0.0;
            for (int i = 0; i < n; i++) secSum += secEnv[sStart + i];
            double secMean = secSum / n;

            double secVar = 0.0;
            double dot = 0.0;
            for (int i = 0; i < n; i++)
            {
                double rs = refSlice[i] - refMean;
                double ss = secEnv[sStart + i] - secMean;
                secVar += ss * ss;
                dot += rs * ss;
            }

            double denom = Math.Sqrt(refVar * secVar);
            if (denom > 1e-9)
            {
                double ncc = dot / denom;
                if (ncc > bestNcc)
                {
                    bestNcc = ncc;
                }
            }
        }

        return bestNcc;
    }

    internal static double FindQuietestPauseInRange(short[]? pcm8k, double startSec, double endSec, double expandTailSec = 8.0)
    {
        double mid = (startSec + endSec) * 0.5;
        if (pcm8k is null || pcm8k.Length == 0 || endSec <= startSec + 0.5)
        {
            return mid;
        }

        // Scan 200ms windows inside [startSec, endSec + expandTailSec] to snap cut onto a commercial silence/pause
        double scanStart = Math.Max(0.0, startSec);
        double scanEnd = Math.Min(pcm8k.Length / (double)AnalysisSampleRate, endSec + expandTailSec);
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
        bool allowFreeSlopeOverride = true,
        double? preferredStretch = null)
    {
        if (masterEnvelopes.Count == 0 || masterEnvelopes.Count != secondaryEnvelopes.Count)
        {
            throw new ArgumentException("Master and secondary envelope counts must match and be non-empty.");
        }

        double bestScore = double.NegativeInfinity;
        double bestStretch = 1.0;
        double bestOffsetMs = 0.0;
        List<AnchorSyncMatch> bestAnchors = [];

        double prefScore = double.NegativeInfinity;
        double prefStretch = 1.0;
        double prefOffsetMs = 0.0;
        List<AnchorSyncMatch> prefAnchors = [];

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

            if (preferredStretch.HasValue &&
                Math.Abs(stretch - preferredStretch.Value) < 0.0002 &&
                score > prefScore)
            {
                prefScore = score;
                prefStretch = stretch;
                prefOffsetMs = consensusOffsetMs;
                prefAnchors = anchors;
            }
        }

        // Video-FPS hint: keep the physical video FPS conversion ratio unless an alternative beats it clearly (+18%).
        if (preferredStretch.HasValue &&
            prefAnchors.Count > 0 &&
            double.IsFinite(prefScore) &&
            Math.Abs(bestStretch - prefStretch) >= 0.0002 &&
            prefScore >= bestScore * 0.85)
        {
            bestScore = prefScore;
            bestStretch = prefStretch;
            bestOffsetMs = prefOffsetMs;
            bestAnchors = prefAnchors;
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

    internal static double? GetVideoFpsStretchHint(MediaSource primarySource, MediaSource additionalSource)
    {
        double? secFps = additionalSource.Tracks.FirstOrDefault(t => t.Type == MediaTrackType.Video)?.FrameRate;
        double? primFps = primarySource.Tracks.FirstOrDefault(t => t.Type == MediaTrackType.Video)?.FrameRate;
        if (secFps is > 0 && primFps is > 0)
        {
            double factor = SyncMath.FromFpsConversion(secFps.Value, primFps.Value);
            if (Math.Abs(factor - 1.0) >= 0.0005 && factor is > 0.85 and < 1.15)
            {
                return SnapStretchIfNearStandard(factor);
            }
        }

        return null;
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
