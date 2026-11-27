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
/// Analyzes 8 kHz mono PCM audio across multiple anchor points (e.g. 10%, 35%, 65%, 90%)
/// via FFT cross-correlation to detect both constant offsets and FPS/speed drift (e.g. 25 vs 23.976 fps).
/// </summary>
public sealed class AutoSyncAnalyzer
{
    public const int AnalysisSampleRate = 8000;
    public const int EnvelopeRateHz = 200; // 5 ms resolution per envelope bin
    private const int SamplesPerEnvelopeBin = AnalysisSampleRate / EnvelopeRateHz; // 40 samples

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

        double[] anchorFractions = masterDurationSec >= 120.0
            ? [0.10, 0.35, 0.65, 0.90]
            : [0.15, 0.50, 0.85];

        double snippetDurationSec = masterDurationSec >= 120.0 ? 10.0 : Math.Min(6.0, masterDurationSec * 0.25);
        double searchHalfMarginSec = masterDurationSec >= 180.0 ? 150.0 : Math.Max(15.0, masterDurationSec * 0.45);

        var masterEnvelopes = new List<(double MasterStartSec, double[] Envelope)>();
        var secondaryEnvelopes = new List<(double SearchStartSec, double[] Envelope)>();

        for (int i = 0; i < anchorFractions.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            double fraction = anchorFractions[i];
            double masterStart = Math.Clamp(
                (masterDurationSec * fraction) - (snippetDurationSec * 0.5),
                0.0,
                Math.Max(0.0, masterDurationSec - snippetDurationSec));

            statusProgress?.Report($"Extrahiere 8 kHz Audio-Anker {i + 1}/{anchorFractions.Length} ({fraction * 100:0} %)…");

            short[] masterPcm = await FfmpegPcmReader.ReadMonoS16Async(
                _ffmpegPath,
                primarySource.FilePath,
                primaryAudioTrack.StreamIndex,
                masterStart,
                snippetDurationSec,
                AnalysisSampleRate,
                cancellationToken).ConfigureAwait(false);

            double[] masterEnv = BuildOnsetEnvelope(masterPcm);
            masterEnvelopes.Add((masterStart, masterEnv));

            // Center search window around proportional duration position with generous ±margin
            double expectedCenter = masterStart * (additionalDurationSec / masterDurationSec);
            double searchStart = Math.Max(0.0, expectedCenter - searchHalfMarginSec);
            double searchEnd = Math.Min(additionalDurationSec, expectedCenter + snippetDurationSec + searchHalfMarginSec);
            double searchDur = Math.Max(snippetDurationSec, searchEnd - searchStart);

            short[] secPcm = await FfmpegPcmReader.ReadMonoS16Async(
                _ffmpegPath,
                additionalSource.FilePath,
                additionalAudioTrack.StreamIndex,
                searchStart,
                searchDur,
                AnalysisSampleRate,
                cancellationToken).ConfigureAwait(false);

            double[] secEnv = BuildOnsetEnvelope(secPcm);
            secondaryEnvelopes.Add((searchStart, secEnv));
        }

        statusProgress?.Report("Berechne Mehrpunkt-FFT-Kreuzkorrelation…");

        var candidateStretches = BuildCandidateStretchFactors(
            primaryAudioTrack,
            additionalSource,
            masterDurationSec,
            additionalDurationSec);

        return EvaluateCandidatesFromEnvelopes(
            masterEnvelopes,
            secondaryEnvelopes,
            candidateStretches,
            stretchMode);
    }

    /// <summary>
    /// Pure in-memory multi-point FFT evaluation across candidate stretch factors and 2-point refinement.
    /// </summary>
    public static AutoSyncResult EvaluateCandidatesFromEnvelopes(
        IReadOnlyList<(double MasterStartSec, double[] Envelope)> masterEnvelopes,
        IReadOnlyList<(double SearchStartSec, double[] Envelope)> secondaryEnvelopes,
        IReadOnlyList<double> candidateStretches,
        StretchMode stretchMode = StretchMode.SpeedAndPitch)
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
            (double score, double medianOffsetMs, List<AnchorSyncMatch> anchors) =
                ScoreHypothesis(masterEnvelopes, secondaryEnvelopes, stretch);

            if (score > bestScore)
            {
                bestScore = score;
                bestStretch = stretch;
                bestOffsetMs = medianOffsetMs;
                bestAnchors = anchors;
            }
        }

        // Refine exact stretch & offset via linear regression only when anchors span enough time
        // and the free linear fit strictly improves multi-point consistency over standard FPS presets.
        if (bestAnchors.Count >= 2)
        {
            double anchorSpanSec = bestAnchors.Max(a => a.MasterTimeSeconds) - bestAnchors.Min(a => a.MasterTimeSeconds);
            (double refinedOffsetMs, double refinedStretch) = RefineLinearFit(bestAnchors, bestOffsetMs, bestStretch);
            if (anchorSpanSec >= 60.0 &&
                Math.Abs(refinedStretch - bestStretch) > 1e-6 &&
                refinedStretch > 0.5 &&
                refinedStretch < 2.0)
            {
                (double refinedScore, double refinedMedianOffset, List<AnchorSyncMatch> refinedAnchors) =
                    ScoreHypothesis(masterEnvelopes, secondaryEnvelopes, refinedStretch);

                if (refinedScore > bestScore * 1.015)
                {
                    bestScore = refinedScore;
                    bestStretch = SnapStretchIfNearStandard(refinedStretch);
                    bestOffsetMs = bestStretch == refinedStretch ? refinedMedianOffset : bestOffsetMs;
                    bestAnchors = refinedAnchors;
                }
            }
        }

        bestStretch = SnapStretchIfNearStandard(bestStretch);
        if (Math.Abs(bestStretch - 1.0) < 0.0004)
        {
            bestStretch = 1.0;
            // Re-evaluate final offset at stretch = 1.0
            (_, bestOffsetMs, bestAnchors) = ScoreHypothesis(masterEnvelopes, secondaryEnvelopes, 1.0);
        }

        bool requiresStretch = Math.Abs(bestStretch - 1.0) >= 1e-5;
        double avgZ = bestAnchors.Count > 0 ? bestAnchors.Average(a => a.ZScore) : 0.0;
        double confidence = Math.Clamp(avgZ / 8.0, 0.0, 1.0);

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

    /// <summary>
    /// Converts 8 kHz mono s16le PCM into a 200 Hz mean-centered onset/RMS envelope so
    /// different spoken languages still correlate strongly via cadence, music, and sound effects.
    /// </summary>
    public static double[] BuildOnsetEnvelope(ReadOnlySpan<short> pcm8k)
    {
        int binCount = pcm8k.Length / SamplesPerEnvelopeBin;
        if (binCount <= 2)
        {
            return [];
        }

        var rms = new double[binCount];
        for (int b = 0; b < binCount; b++)
        {
            int offset = b * SamplesPerEnvelopeBin;
            double sumSq = 0.0;
            for (int j = 0; j < SamplesPerEnvelopeBin; j++)
            {
                double s = pcm8k[offset + j] / 32768.0;
                sumSq += s * s;
            }

            rms[b] = Math.Sqrt(sumSq / SamplesPerEnvelopeBin);
        }

        // Subtract local ~1s moving average so slow volume changes don't obscure crisp sync peaks
        const int halfWindowBins = EnvelopeRateHz / 2; // 0.5s on each side
        var prefix = new double[binCount + 1];
        for (int i = 0; i < binCount; i++)
        {
            prefix[i + 1] = prefix[i] + rms[i];
        }

        var env = new double[binCount];
        for (int i = 0; i < binCount; i++)
        {
            int lo = Math.Max(0, i - halfWindowBins);
            int hi = Math.Min(binCount - 1, i + halfWindowBins);
            double localMean = (prefix[hi + 1] - prefix[lo]) / (hi - lo + 1);
            env[i] = rms[i] - localMean;
        }

        return env;
    }

    /// <summary>
    /// Resamples an envelope by <paramref name="stretchFactor"/> so it aligns onto the master time scale
    /// (T = t_src * stretchFactor).
    /// </summary>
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

    private static (double Score, double MedianOffsetMs, List<AnchorSyncMatch> Anchors) ScoreHypothesis(
        IReadOnlyList<(double MasterStartSec, double[] Envelope)> masterEnvelopes,
        IReadOnlyList<(double SearchStartSec, double[] Envelope)> secondaryEnvelopes,
        double stretch)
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

            double matchedScaledSec = bestIdx / (double)EnvelopeRateHz;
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

        offsets.Sort();
        double medianOffsetMs = offsets[offsets.Count / 2];

        // Score rewards high Z-scores AND tight offset agreement across all anchor points
        double consistencyScore = 0.0;
        foreach (AnchorSyncMatch anchor in anchors)
        {
            double errorMs = Math.Abs(anchor.MeasuredOffsetMsAtAnchor - medianOffsetMs);
            double agreementWeight = Math.Exp(-errorMs / 250.0);
            consistencyScore += Math.Max(0.0, anchor.ZScore) * agreementWeight;
        }

        return (consistencyScore, medianOffsetMs, anchors);
    }

    private static (double OffsetMs, double Stretch) RefineLinearFit(
        IReadOnlyList<AnchorSyncMatch> anchors,
        double medianOffsetMs,
        double baseStretch)
    {
        // Filter outliers (> 400ms away from median offset at baseStretch)
        List<AnchorSyncMatch> inliers = anchors
            .Where(a => Math.Abs(a.MeasuredOffsetMsAtAnchor - medianOffsetMs) <= 400.0)
            .ToList();

        if (inliers.Count < 2)
        {
            return (medianOffsetMs, baseStretch);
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
            return (medianOffsetMs, baseStretch);
        }

        double slope = num / den;
        double interceptMs = (meanY - (slope * meanX)) * 1000.0;
        return (interceptMs, slope);
    }

    private static List<double> BuildCandidateStretchFactors(
        MediaTrack primaryAudio,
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
        double? primFps = primaryAudio.FrameRate; // usually null on audio, check duration ratio too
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

        // Deduplicate near-identical ratios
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
            if (Math.Abs(stretch - std) < 0.00035)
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
