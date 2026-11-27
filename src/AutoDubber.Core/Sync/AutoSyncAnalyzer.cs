using System.Globalization;
using AutoDubber.Core.Models;
using AutoDubber.Core.Tools;

namespace AutoDubber.Core.Sync;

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
    IReadOnlyList<AnchorSyncMatch> Anchors);

/// <summary>
/// Two-stage multi-point FFT cross-correlation analyzer:
/// Stage 1 scans the full additional track at 25 Hz (40 ms) using 250 Hz lowpass + fullband Log-RMS envelopes
/// to survive cross-language dubbing and large intro/recap cuts or PAL/NTSC drifts.
/// Stage 2 refines the winning offset locally at 200 Hz (5 ms precision).
/// </summary>
public sealed class AutoSyncAnalyzer
{
    public const int AnalysisSampleRate = 8000;
    public const int CoarseEnvelopeRateHz = 25;   // 40 ms bins for full-track global search
    public const int EnvelopeRateHz = 200;        // 5 ms bins for local fine alignment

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
        CancellationToken cancellationToken = default)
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

        // Step 1: Read full additional track at 8 kHz mono once so global search handles arbitrary intro/recap cuts.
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

        statusProgress?.Report("Berechne Mehrpunkt-FFT-Kreuzkorrelation (global)…");

        List<double> candidateStretches = BuildCandidateStretchFactors(
            primarySource,
            additionalSource,
            masterDurationSec,
            additionalDurationSec);

        // Combine lowpass (music/SFX-focused) and fullband Log-RMS evaluations at 25 Hz
        AutoSyncResult lowResult = EvaluateCandidatesFromEnvelopes(
            masterLowEnvelopes,
            secondaryLowEnvelopes,
            candidateStretches,
            CoarseEnvelopeRateHz,
            stretchMode,
            consistencyToleranceMs: 900.0);

        AutoSyncResult fullResult = EvaluateCandidatesFromEnvelopes(
            masterFullEnvelopes,
            secondaryFullEnvelopes,
            candidateStretches,
            CoarseEnvelopeRateHz,
            stretchMode,
            consistencyToleranceMs: 900.0);

        AutoSyncResult coarse = SelectBestCoarseResult(lowResult, fullResult);

        // Stage 2: Fine-tune offset at 200 Hz (5 ms precision) within ±2 seconds around the coarse match
        statusProgress?.Report("Verfeinere Offset auf 5 ms Genauigkeit…");
        double fineOffsetMs = RefineFineOffset200Hz(
            masterAnchorPcms,
            fullSecondaryPcm,
            coarse,
            additionalDurationSec);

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

        return new AutoSyncResult(finalSync, requiresStretch, coarse.ConfidenceScore, summary, coarse.Anchors);
    }

    /// <summary>
    /// Evaluates candidate stretch factors across multi-point anchor envelopes (used in both production and unit tests).
    /// </summary>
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
            consistencyToleranceMs: 350.0);

    public static AutoSyncResult EvaluateCandidatesFromEnvelopes(
        IReadOnlyList<(double MasterStartSec, double[] Envelope)> masterEnvelopes,
        IReadOnlyList<(double SearchStartSec, double[] Envelope)> secondaryEnvelopes,
        IReadOnlyList<double> candidateStretches,
        int envelopeRateHz,
        StretchMode stretchMode = StretchMode.SpeedAndPitch,
        double consistencyToleranceMs = 450.0)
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

        // Refine exact stretch & offset via linear regression only when anchors span >= 60s
        // and the free linear fit strictly improves multi-point consistency over standard FPS presets.
        if (bestAnchors.Count >= 2)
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
        double avgZ = bestAnchors.Count > 0 ? bestAnchors.Average(a => a.ZScore) : 0.0;
        double avgNcc = bestAnchors.Count > 0 ? bestAnchors.Average(a => a.NormalizedCorrelation) : 0.0;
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

        // Remove local 2s moving average so quiet and loud scenes contribute equally
        int halfWindowBins = envelopeRateHz; // 1.0s on each side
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

        // Two cascaded 1st-order RC lowpass filters emphasize music/bass/SFX while attenuating spoken-language formants.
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

    private static AutoSyncResult SelectBestCoarseResult(AutoSyncResult lowResult, AutoSyncResult fullResult)
    {
        double lowScore = ScoreResultQuality(lowResult);
        double fullScore = ScoreResultQuality(fullResult);
        return lowScore >= fullScore ? lowResult : fullResult;
    }

    private static double ScoreResultQuality(AutoSyncResult result)
    {
        if (result.Anchors.Count == 0) return 0.0;
        double medOffset = result.RecommendedSync.OffsetMs;
        double score = 0.0;
        foreach (AnchorSyncMatch a in result.Anchors)
        {
            double diff = Math.Abs(a.MeasuredOffsetMsAtAnchor - medOffset);
            score += Math.Max(0.0, a.ZScore) * (0.5 + a.NormalizedCorrelation) * Math.Exp(-diff / 700.0);
        }

        return score;
    }

    private static double RefineFineOffset200Hz(
        IReadOnlyList<(double MasterStartSec, short[] Pcm)> masterAnchors,
        short[] fullSecondaryPcm,
        AutoSyncResult coarse,
        double additionalDurationSec)
    {
        double stretch = coarse.RecommendedSync.StretchFactor;
        double coarseOffsetMs = coarse.RecommendedSync.OffsetMs;
        var fineOffsets = new List<double>();

        foreach ((double masterStartSec, short[] masterPcm) in masterAnchors)
        {
            // Only refine anchors that agreed with the coarse consensus
            AnchorSyncMatch? anchorMatch = coarse.Anchors.FirstOrDefault(a => Math.Abs(a.MasterTimeSeconds - masterStartSec) < 0.5);
            if (anchorMatch is not null && Math.Abs(anchorMatch.MeasuredOffsetMsAtAnchor - coarseOffsetMs) > 1500.0)
            {
                continue;
            }

            double masterSnippetDur = masterPcm.Length / (double)AnalysisSampleRate;
            double expectedSrcStart = (masterStartSec - (coarseOffsetMs / 1000.0)) / stretch;
            double searchMarginSec = 2.0;
            double srcWindowStart = Math.Max(0.0, expectedSrcStart - searchMarginSec);
            double srcWindowEnd = Math.Min(additionalDurationSec, expectedSrcStart + (masterSnippetDur / stretch) + searchMarginSec);

            int startSample = (int)Math.Floor(srcWindowStart * AnalysisSampleRate);
            int endSample = Math.Min(fullSecondaryPcm.Length, (int)Math.Ceiling(srcWindowEnd * AnalysisSampleRate));
            if (endSample - startSample < AnalysisSampleRate * 2)
            {
                continue;
            }

            double[] ref200 = BuildLowpassLogRmsEnvelope(masterPcm, EnvelopeRateHz, cutoffHz: 400.0);
            double[] sec200 = BuildLowpassLogRmsEnvelope(fullSecondaryPcm.AsSpan(startSample, endSample - startSample), EnvelopeRateHz, cutoffHz: 400.0);
            double[] secScaled = ResampleEnvelope(sec200, stretch);

            if (secScaled.Length <= ref200.Length)
            {
                continue;
            }

            (int bestIdx, double ncc, double z) = FastFft.FindBestNormalizedMatch(ref200, secScaled);
            if (z >= 2.0 && ncc >= 0.15)
            {
                double matchedSrcSec = (startSample / (double)AnalysisSampleRate) + ((bestIdx / (double)EnvelopeRateHz) / stretch);
                double fineOffsetMs = (masterStartSec - (matchedSrcSec * stretch)) * 1000.0;
                fineOffsets.Add(fineOffsetMs);
            }
        }

        if (fineOffsets.Count == 0)
        {
            return coarseOffsetMs;
        }

        fineOffsets.Sort();
        return fineOffsets[fineOffsets.Count / 2];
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

        // Find consensus offset that maximizes weighted agreement across all anchors (robust against 1-2 outlier cuts)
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
