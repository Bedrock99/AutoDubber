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
    /// Deep full-track scan with up to 16 dense anchors, tight cluster consensus,
    /// commercial-cut detection, and 500 Hz (2 ms) parabolic sub-sample refinement.
    /// </summary>
    Ultra
}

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
    string? CutWarning = null);

/// <summary>
/// Two-stage multi-point FFT cross-correlation analyzer:
/// Stage 1 scans the full additional track at 25 Hz (40 ms) using 250 Hz lowpass + fullband Log-RMS envelopes
/// to survive cross-language dubbing and large intro/recap cuts or PAL/NTSC drifts.
/// Stage 2 refines the winning cluster locally at 200 Hz (Standard) or 500 Hz with parabolic sub-sample
/// interpolation (Ultra, ~1-2 ms precision) and detects mid-episode commercial-break splices.
/// </summary>
public sealed class AutoSyncAnalyzer
{
    public const int AnalysisSampleRate = 8000;
    public const int CoarseEnvelopeRateHz = 25;   // 40 ms bins for full-track global search
    public const int EnvelopeRateHz = 200;        // 5 ms bins for Standard refinement
    public const int UltraFineEnvelopeRateHz = 500; // 2 ms bins for Ultra parabolic refinement

    private readonly string _ffmpegPath;

    public AutoSyncAnalyzer(string? ffmpegPathOverride = null)
    {
        _ffmpegPath = ToolLocator.FindExecutable("ffmpeg", ffmpegPathOverride)
            ?? throw new FileNotFoundException(
                "ffmpeg executable was not found in PATH or at the configured override path.");
    }

    public async Task<AutoSyncResult> AnalyzeAsync(
        MediaSource primarySource,
        MediaTrack primaryAudioTrack,
        MediaSource additionalSource,
        MediaTrack additionalAudioTrack,
        StretchMode stretchMode = StretchMode.SpeedAndPitch,
        IProgress<string>? statusProgress = null,
        CancellationToken cancellationToken = default,
        AutoSyncPrecision precision = AutoSyncPrecision.Standard)
    {
        ArgumentNullException.ThrowIfNull(primarySource);
        ArgumentNullException.ThrowIfNull(primaryAudioTrack);
        ArgumentNullException.ThrowIfNull(additionalSource);
        ArgumentNullException.ThrowIfNull(additionalAudioTrack);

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

        if (precision == AutoSyncPrecision.Ultra && masterDurationSec >= 60.0 && masterDurationSec <= 5400.0)
        {
            return await AnalyzeUltraFullTrackAsync(
                primarySource,
                primaryAudioTrack,
                additionalSource,
                additionalAudioTrack,
                masterDurationSec,
                additionalDurationSec,
                stretchMode,
                statusProgress,
                cancellationToken).ConfigureAwait(false);
        }

        return await AnalyzeStandardAsync(
            primarySource,
            primaryAudioTrack,
            additionalSource,
            additionalAudioTrack,
            masterDurationSec,
            additionalDurationSec,
            stretchMode,
            statusProgress,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<AutoSyncResult> AnalyzeStandardAsync(
        MediaSource primarySource,
        MediaTrack primaryAudioTrack,
        MediaSource additionalSource,
        MediaTrack additionalAudioTrack,
        double masterDurationSec,
        double additionalDurationSec,
        StretchMode stretchMode,
        IProgress<string>? statusProgress,
        CancellationToken cancellationToken)
    {
        statusProgress?.Report("Lese Zusatz-Audiospur (8 kHz Mono) für globale Korrelation…");
        short[] fullSecondaryPcm = await FfmpegPcmReader.ReadMonoS16Async(
            _ffmpegPath,
            additionalSource.FilePath,
            additionalAudioTrack.StreamIndex,
            startSeconds: 0.0,
            durationSeconds: additionalDurationSec,
            sampleRate: AnalysisSampleRate,
            cancellationToken).ConfigureAwait(false);

        double[] fullSecondaryLowEnv = BuildLowpassLogRmsEnvelope(fullSecondaryPcm, CoarseEnvelopeRateHz, cutoffHz: 250.0);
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

            statusProgress?.Report($"Extrahiere Master-Anker {i + 1}/{anchorFractions.Length} ({fraction * 100:0} %)…");

            short[] masterPcm = await FfmpegPcmReader.ReadMonoS16Async(
                _ffmpegPath,
                primarySource.FilePath,
                primaryAudioTrack.StreamIndex,
                masterStart,
                snippetDurationSec,
                AnalysisSampleRate,
                cancellationToken).ConfigureAwait(false);

            masterAnchorPcms.Add((masterStart, masterPcm));
            masterLowEnvelopes.Add((masterStart, BuildLowpassLogRmsEnvelope(masterPcm, CoarseEnvelopeRateHz, cutoffHz: 250.0)));
            masterFullEnvelopes.Add((masterStart, BuildLogRmsEnvelope(masterPcm, CoarseEnvelopeRateHz)));
            secondaryLowEnvelopes.Add((0.0, fullSecondaryLowEnv));
            secondaryFullEnvelopes.Add((0.0, fullSecondaryFullEnv));
        }

        statusProgress?.Report("Berechne Mehrpunkt-FFT-Kreuzkorrelation…");

        List<double> candidateStretches = BuildCandidateStretchFactors(
            primarySource,
            additionalSource,
            masterDurationSec,
            additionalDurationSec);

        AutoSyncResult lowResult = EvaluateCandidatesFromEnvelopes(
            masterLowEnvelopes,
            secondaryLowEnvelopes,
            candidateStretches,
            CoarseEnvelopeRateHz,
            stretchMode,
            consistencyToleranceMs: 220.0);

        AutoSyncResult fullResult = EvaluateCandidatesFromEnvelopes(
            masterFullEnvelopes,
            secondaryFullEnvelopes,
            candidateStretches,
            CoarseEnvelopeRateHz,
            stretchMode,
            consistencyToleranceMs: 220.0);

        AutoSyncResult coarse = SelectBestCoarseResult(lowResult, fullResult);

        statusProgress?.Report("Verfeinere Offset auf 5 ms Genauigkeit…");
        double fineOffsetMs = RefineFineOffset(
            masterAnchorPcms,
            fullSecondaryPcm,
            coarse,
            additionalDurationSec,
            fineRateHz: EnvelopeRateHz);

        return BuildFinalResult(coarse, fineOffsetMs, stretchMode);
    }

    private async Task<AutoSyncResult> AnalyzeUltraFullTrackAsync(
        MediaSource primarySource,
        MediaTrack primaryAudioTrack,
        MediaSource additionalSource,
        MediaTrack additionalAudioTrack,
        double masterDurationSec,
        double additionalDurationSec,
        StretchMode stretchMode,
        IProgress<string>? statusProgress,
        CancellationToken cancellationToken)
    {
        statusProgress?.Report("Extrem-Präzise: Lese beide 8-kHz-Audiospuren parallel…");

        Task<short[]> primaryTask = FfmpegPcmReader.ReadMonoS16Async(
            _ffmpegPath,
            primarySource.FilePath,
            primaryAudioTrack.StreamIndex,
            0.0,
            masterDurationSec,
            AnalysisSampleRate,
            cancellationToken);

        Task<short[]> secondaryTask = FfmpegPcmReader.ReadMonoS16Async(
            _ffmpegPath,
            additionalSource.FilePath,
            additionalAudioTrack.StreamIndex,
            0.0,
            additionalDurationSec,
            AnalysisSampleRate,
            cancellationToken);

        short[][] pcms = await Task.WhenAll(primaryTask, secondaryTask).ConfigureAwait(false);
        short[] fullMasterPcm = pcms[0];
        short[] fullSecondaryPcm = pcms[1];

        statusProgress?.Report("Extrem-Präzise: Berechne 16-Punkt-Tiefpass- & Fullband-Hüllkurven…");

        double[] masterLow25 = BuildLowpassLogRmsEnvelope(fullMasterPcm, CoarseEnvelopeRateHz, 250.0);
        double[] secondaryLow25 = BuildLowpassLogRmsEnvelope(fullSecondaryPcm, CoarseEnvelopeRateHz, 250.0);
        double[] masterFull25 = BuildLogRmsEnvelope(fullMasterPcm, CoarseEnvelopeRateHz);
        double[] secondaryFull25 = BuildLogRmsEnvelope(fullSecondaryPcm, CoarseEnvelopeRateHz);

        const int anchorCount = 16;
        const double snippetSec = 30.0;
        int snippetBins = (int)(snippetSec * CoarseEnvelopeRateHz);
        double usableStart = Math.Min(45.0, masterDurationSec * 0.04);
        double usableEnd = Math.Max(usableStart + snippetSec, masterDurationSec - Math.Min(90.0, masterDurationSec * 0.08) - snippetSec);
        double step = anchorCount > 1 ? (usableEnd - usableStart) / (anchorCount - 1) : 0.0;

        var masterLowEnvelopes = new List<(double, double[])>(anchorCount);
        var masterFullEnvelopes = new List<(double, double[])>(anchorCount);
        var secondaryLowEnvelopes = new List<(double, double[])>(anchorCount);
        var secondaryFullEnvelopes = new List<(double, double[])>(anchorCount);
        var masterAnchorPcms = new List<(double MasterStartSec, short[] Pcm)>(anchorCount);

        for (int i = 0; i < anchorCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            double mStart = usableStart + (i * step);
            int binStart = (int)(mStart * CoarseEnvelopeRateHz);
            if (binStart + snippetBins >= masterLow25.Length || binStart + snippetBins >= masterFull25.Length)
            {
                break;
            }

            masterLowEnvelopes.Add((mStart, masterLow25.AsSpan(binStart, snippetBins).ToArray()));
            masterFullEnvelopes.Add((mStart, masterFull25.AsSpan(binStart, snippetBins).ToArray()));
            secondaryLowEnvelopes.Add((0.0, secondaryLow25));
            secondaryFullEnvelopes.Add((0.0, secondaryFull25));

            int pcmStart = (int)(mStart * AnalysisSampleRate);
            int pcmLen = Math.Min((int)(snippetSec * AnalysisSampleRate), fullMasterPcm.Length - pcmStart);
            if (pcmLen > AnalysisSampleRate * 4)
            {
                masterAnchorPcms.Add((mStart, fullMasterPcm.AsSpan(pcmStart, pcmLen).ToArray()));
            }
        }

        statusProgress?.Report($"Extrem-Präzise: Scanne {masterLowEnvelopes.Count} Ankerpunkte über gesamte Laufzeit…");

        List<double> candidateStretches = BuildCandidateStretchFactors(
            primarySource,
            additionalSource,
            masterDurationSec,
            additionalDurationSec);

        // Tight 160 ms cluster tolerance prevents mid-episode commercial cuts from tilting PAL/NTSC stretch!
        AutoSyncResult lowResult = EvaluateCandidatesFromEnvelopes(
            masterLowEnvelopes,
            secondaryLowEnvelopes,
            candidateStretches,
            CoarseEnvelopeRateHz,
            stretchMode,
            consistencyToleranceMs: 160.0,
            allowFreeSlopeOverride: false);

        AutoSyncResult fullResult = EvaluateCandidatesFromEnvelopes(
            masterFullEnvelopes,
            secondaryFullEnvelopes,
            candidateStretches,
            CoarseEnvelopeRateHz,
            stretchMode,
            consistencyToleranceMs: 160.0,
            allowFreeSlopeOverride: false);

        AutoSyncResult coarse = SelectBestCoarseResult(lowResult, fullResult);

        // Stage 2: 500 Hz (2 ms bins) + 3-point parabolic sub-sample interpolation (< 1-2 ms precision)
        statusProgress?.Report("Extrem-Präzise: Verfeinere mit 500 Hz Sub-Sample-FFT (< 2 ms)…");
        double fineOffsetMs = RefineFineOffset(
            masterAnchorPcms,
            fullSecondaryPcm,
            coarse,
            additionalDurationSec,
            fineRateHz: UltraFineEnvelopeRateHz);

        string? cutWarning = DetectCommercialCutWarning(coarse.Anchors, fineOffsetMs);
        return BuildFinalResult(coarse, fineOffsetMs, stretchMode, cutWarning);
    }

    private static AutoSyncResult BuildFinalResult(
        AutoSyncResult coarse,
        double fineOffsetMs,
        StretchMode stretchMode,
        string? cutWarning = null)
    {
        double finalStretch = coarse.RecommendedSync.StretchFactor;
        bool requiresStretch = Math.Abs(finalStretch - 1.0) >= 1e-5;
        var finalSync = new SyncSettings(
            OffsetMs: Math.Round(fineOffsetMs, 1),
            StretchFactor: Math.Round(finalStretch, 7),
            StretchMode: stretchMode);

        string stretchNote = DescribeStretch(finalStretch);
        string summary = string.Create(
            CultureInfo.InvariantCulture,
            $"Offset: {finalSync.OffsetMs:+0.#;-0.#;0} ms · Stretch: {finalSync.StretchFactor:0.######} ({stretchNote}) · Konfidenz: {coarse.ConfidenceScore * 100:0}%");

        if (!string.IsNullOrWhiteSpace(cutWarning))
        {
            summary = $"{summary}\n{cutWarning}";
        }

        return new AutoSyncResult(finalSync, requiresStretch, coarse.ConfidenceScore, summary, coarse.Anchors, cutWarning);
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

        string stretchNote = DescribeStretch(bestStretch);
        string summary = string.Create(
            CultureInfo.InvariantCulture,
            $"Offset: {recommended.OffsetMs:+0.#;-0.#;0} ms · Stretch: {recommended.StretchFactor:0.######} ({stretchNote}) · Konfidenz: {confidence * 100:0}%");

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

    private static double RefineFineOffset(
        IReadOnlyList<(double MasterStartSec, short[] Pcm)> masterAnchors,
        short[] fullSecondaryPcm,
        AutoSyncResult coarse,
        double additionalDurationSec,
        int fineRateHz)
    {
        double stretch = coarse.RecommendedSync.StretchFactor;
        double coarseOffsetMs = coarse.RecommendedSync.OffsetMs;
        var weightedOffsets = new List<(double OffsetMs, double Weight)>();

        foreach ((double masterStartSec, short[] masterPcm) in masterAnchors)
        {
            AnchorSyncMatch? anchorMatch = coarse.Anchors.FirstOrDefault(a => Math.Abs(a.MasterTimeSeconds - masterStartSec) < 0.5);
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

            double[] refFine = BuildLowpassLogRmsEnvelope(masterPcm, fineRateHz, cutoffHz: 450.0);
            double[] secFine = BuildLowpassLogRmsEnvelope(fullSecondaryPcm.AsSpan(startSample, endSample - startSample), fineRateHz, cutoffHz: 450.0);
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

        // Median of high-confidence fine measurements (robust against any single noisy anchor)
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
