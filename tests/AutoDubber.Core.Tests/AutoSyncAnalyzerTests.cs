using System.Diagnostics;
using AutoDubber.Core.Inspection;
using AutoDubber.Core.Models;
using AutoDubber.Core.Sync;
using AutoDubber.Core.Tools;

namespace AutoDubber.Core.Tests;

public sealed class AutoSyncAnalyzerTests
{
    [Fact]
    public void FastFft_FindBestNormalizedMatch_FindsExactLag()
    {
        var reference = new double[200];
        var search = new double[1000];

        var rng = new Random(42);
        for (int i = 0; i < search.Length; i++)
        {
            search[i] = (rng.NextDouble() - 0.5) * 0.2;
        }

        // Plant a distinct non-periodic broadband pattern at lag = 345
        for (int i = 0; i < reference.Length; i++)
        {
            double pattern = (rng.NextDouble() - 0.5) * 2.0;
            reference[i] = pattern;
            search[345 + i] = pattern * 2.5; // scaled amplitude to test normalization
        }

        (int bestIdx, double peakNcc, double zScore) = FastFft.FindBestNormalizedMatch(reference, search);

        Assert.Equal(345, bestIdx);
        Assert.True(peakNcc > 0.98);
        Assert.True(zScore > 5.0);
    }

    [Fact]
    public void FastFft_FindBestNormalizedMatchSubSample_InterpolatesFractionalPeak()
    {
        var reference = new double[120];
        var search = new double[400];

        // Smooth Gaussian pulse centered at sample 60.0 in reference, and at 210.35 in search -> lag = 150.35
        for (int i = 0; i < reference.Length; i++)
        {
            double d = i - 60.0;
            reference[i] = Math.Exp(-(d * d) / 18.0);
        }

        for (int i = 0; i < search.Length; i++)
        {
            double d = i - 210.35;
            search[i] = Math.Exp(-(d * d) / 18.0);
        }

        (int bestIdx, double subSampleIdx, double peakNcc, _) = FastFft.FindBestNormalizedMatchSubSample(reference, search);

        Assert.Equal(150, bestIdx);
        Assert.InRange(subSampleIdx, 150.25, 150.45);
        Assert.True(peakNcc > 0.99);
    }

    [Fact]
    public void DetectCommercialCutWarning_ReportsMidEpisodeSpliceWhenTwoConsistentClustersExist()
    {
        var anchors = new List<AnchorSyncMatch>
        {
            new(145, 131, 8235, 0.6, 8.0),
            new(315, 294, 8236, 0.7, 10.0),
            new(400, 375, 8234, 0.6, 7.5),
            new(995, 945, 8978, 0.5, 5.0),
            new(1250, 1190, 8978, 0.7, 11.5)
        };

        string? warning = AutoSyncAnalyzer.DetectCommercialCutWarning(anchors, primaryOffsetMs: 8235);
        Assert.NotNull(warning);
        Assert.Contains("Schnitt-Sprung", warning);
        Assert.Contains("8978", warning);
    }

    [Fact]
    public void EvaluateCandidates_DetectsConstantOffsetWithoutStretch()
    {
        // Simulate 45-minute show with 1800s+ timeline and +1750ms offset, stretch=1.0
        const double offsetMs = 1750.0;
        const double stretch = 1.0;

        (var masters, var secondaries) = BuildSyntheticAnchorEnvelopes(
            totalMasterDurationSec: 2700.0,
            trueOffsetMs: offsetMs,
            trueStretch: stretch);

        AutoSyncResult result = AutoSyncAnalyzer.EvaluateCandidatesFromEnvelopes(
            masters,
            secondaries,
            [1.0, SyncMath.Pal25ToNtsc23976Factor, SyncMath.Ntsc23976ToPal25Factor]);

        Assert.False(result.RequiresStretch);
        Assert.Equal(1.0, result.RecommendedSync.StretchFactor, precision: 6);
        Assert.InRange(result.RecommendedSync.OffsetMs, offsetMs - 15.0, offsetMs + 15.0);
    }

    [Fact]
    public void EvaluateCandidates_DetectsPalToNtscStretchAndNegativeOffsetAcross45Minutes()
    {
        const double offsetMs = -1200.0;
        double stretch = SyncMath.Pal25ToNtsc23976Factor;

        (var masters, var secondaries) = BuildSyntheticAnchorEnvelopes(
            totalMasterDurationSec: 2700.0,
            trueOffsetMs: offsetMs,
            trueStretch: stretch);

        AutoSyncResult result = AutoSyncAnalyzer.EvaluateCandidatesFromEnvelopes(
            masters,
            secondaries,
            [1.0, SyncMath.Pal25ToNtsc23976Factor, SyncMath.Ntsc23976ToPal25Factor]);

        Assert.True(result.RequiresStretch);
        Assert.Equal(stretch, result.RecommendedSync.StretchFactor, precision: 4);
        Assert.InRange(result.RecommendedSync.OffsetMs, offsetMs - 30.0, offsetMs + 30.0);
    }

    [Fact]
    public async Task AnalyzeAsync_RecoversOffsetAndPalStretchOnRealFfmpegAudio()
    {
        ToolEnvironmentInfo env = await ToolLocator.ProbeEnvironmentAsync();
        Assert.True(env.IsReady);

        string tempRoot = Path.Combine(Path.GetTempPath(), "AutoDubberAutoSyncTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            string primaryPath = Path.Combine(tempRoot, "master_23976.mkv");
            string secondaryPath = Path.Combine(tempRoot, "pal_25.mkv");

            // Irregular cadence bursts (same envelope cadence, different carrier frequencies: 500Hz vs 850Hz)
            // Primary bursts at t = 2.0s, 5.5s, 8.2s, 12.7s, 17.1s, 21.4s
            const string burstExprMaster =
                "(between(t,2.0,2.6)+between(t,5.5,6.0)+between(t,8.2,8.9)+between(t,12.7,13.4)+between(t,17.1,17.8)+between(t,21.4,22.0))";

            // Generate 25s master audio (500Hz)
            await RunFfmpegAsync(env.FfmpegPath!, [
                "-y",
                "-f", "lavfi", "-i", $"aevalsrc='0.7*sin(2*PI*500*t)*{burstExprMaster}':s=48000:d=25",
                "-c:a", "aac", "-b:a", "128k",
                primaryPath
            ]);

            // Generate secondary PAL audio (850Hz) speeded up (inverse of Pal25ToNtsc23976) and delayed so that:
            // T_master = t_src * Pal25ToNtsc23976 + 0.8s  =>  t_src = (T_master - 0.8s) / Pal25ToNtsc23976
            double invStretch = 1.0 / SyncMath.Pal25ToNtsc23976Factor;
            string tMapped = $"(t*{SyncMath.Pal25ToNtsc23976Factor.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture)}+0.8)";
            string burstExprSec =
                $"(between({tMapped},2.0,2.6)+between({tMapped},5.5,6.0)+between({tMapped},8.2,8.9)+between({tMapped},12.7,13.4)+between({tMapped},17.1,17.8)+between({tMapped},21.4,22.0))";

            await RunFfmpegAsync(env.FfmpegPath!, [
                "-y",
                "-f", "lavfi", "-i", $"aevalsrc='0.7*sin(2*PI*850*t)*{burstExprSec}':s=48000:d={(25.0 * invStretch).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}",
                "-c:a", "aac", "-b:a", "128k",
                secondaryPath
            ]);

            var inspector = new FFprobeInspector(env.FfprobePath);
            MediaSource primary = await inspector.InspectAsync(primaryPath, isPrimary: true);
            MediaSource secondary = await inspector.InspectAsync(secondaryPath, isPrimary: false);

            var analyzer = new AutoSyncAnalyzer(env.FfmpegPath);
            AutoSyncResult result = await analyzer.AnalyzeAsync(
                primary,
                primary.Tracks[0],
                secondary,
                secondary.Tracks[0]);

            Assert.True(result.RequiresStretch);
            Assert.InRange(result.RecommendedSync.StretchFactor, 1.040, 1.045);
            Assert.InRange(result.RecommendedSync.OffsetMs, 740.0, 860.0);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private static (List<(double MasterStartSec, double[] Envelope)> Masters, List<(double SearchStartSec, double[] Envelope)> Secondaries)
        BuildSyntheticAnchorEnvelopes(double totalMasterDurationSec, double trueOffsetMs, double trueStretch)
    {
        const int rate = AutoSyncAnalyzer.EnvelopeRateHz;
        double[] anchorFractions = [0.10, 0.35, 0.65, 0.90];
        const double snippetSec = 10.0;
        const double searchHalfMarginSec = 150.0;

        var masters = new List<(double, double[])>();
        var secondaries = new List<(double, double[])>();
        var rng = new Random(1234);

        for (int a = 0; a < anchorFractions.Length; a++)
        {
            double masterStart = totalMasterDurationSec * anchorFractions[a];
            double searchStart = Math.Max(0.0, masterStart - searchHalfMarginSec);
            double searchDur = snippetSec + (2.0 * searchHalfMarginSec);

            var refEnv = new double[(int)(snippetSec * rate)];
            var secEnv = new double[(int)(searchDur * rate)];

            // Unique cadence per anchor using deterministic pseudo-random sparse events
            var events = Enumerable.Range(0, 12)
                .Select(_ => rng.NextDouble() * (snippetSec - 0.5))
                .ToArray();

            for (int i = 0; i < refEnv.Length; i++)
            {
                double tLocal = i / (double)rate;
                refEnv[i] = EvaluateCadence(tLocal, events);
            }

            // Fill secondary envelope so that at T_master = t_src * trueStretch + offset, cadence matches!
            double offsetSec = trueOffsetMs / 1000.0;
            for (int i = 0; i < secEnv.Length; i++)
            {
                double tSrc = searchStart + (i / (double)rate);
                double tMaster = (tSrc * trueStretch) + offsetSec;
                double tLocal = tMaster - masterStart;
                if (tLocal >= 0 && tLocal < snippetSec)
                {
                    secEnv[i] = EvaluateCadence(tLocal, events) * 0.8;
                }
            }

            masters.Add((masterStart, refEnv));
            secondaries.Add((searchStart, secEnv));
        }

        return (masters, secondaries);
    }

    private static double EvaluateCadence(double tLocal, double[] events)
    {
        double sum = 0.0;
        foreach (double ev in events)
        {
            double d = tLocal - ev;
            sum += Math.Exp(-(d * d) / 0.002);
        }
        return sum - 0.1;
    }

    private static async Task RunFfmpegAsync(string ffmpegPath, IReadOnlyList<string> args)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        foreach (string arg in args)
        {
            process.StartInfo.ArgumentList.Add(arg);
        }

        Assert.True(process.Start());
        string stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, $"ffmpeg failed ({process.ExitCode}): {stderr}");
    }

    [Fact]
    public void SegmentDenseMatches_SplitsAtConfirmedOffsetJumpAndSnapsToSilence()
    {
        // Build 17 dense anchors: 8 at +1000ms, 1 single outlier at -5000ms, 8 at +1750ms
        var matches = new List<AnchorSyncMatch>();
        for (int i = 0; i < 8; i++)
        {
            matches.Add(new AnchorSyncMatch(60 + (i * 6), 59 + (i * 6), 1000.0, 0.72, 6.5));
        }

        // Single outlier that must be ignored rather than splitting
        matches.Add(new AnchorSyncMatch(108, 113, -5000.0, 0.45, 3.8));

        for (int i = 0; i < 8; i++)
        {
            double mSec = 120 + (i * 6);
            matches.Add(new AnchorSyncMatch(mSec, mSec - 1.75, 1750.0, 0.75, 6.8));
        }

        // 180 seconds of 8kHz audio with loud audio everywhere EXCEPT dead silence around t = 114.0s
        var pcm = new short[180 * 8000];
        Array.Fill(pcm, (short)12000);
        int silentStart = (int)(113.5 * 8000);
        int silentEnd = (int)(114.5 * 8000);
        Array.Clear(pcm, silentStart, silentEnd - silentStart);

        List<(double StartMs, double CoarseOffsetMs, List<AnchorSyncMatch> SegmentAnchors)> segments =
            AutoSyncAnalyzer.SegmentDenseMatches(matches, pcm, 1000.0);

        Assert.Equal(2, segments.Count);
        Assert.Equal(0.0, segments[0].StartMs);
        Assert.InRange(segments[0].CoarseOffsetMs, 990.0, 1010.0);
        Assert.InRange(segments[1].StartMs, 113_300.0, 114_700.0);
        Assert.InRange(segments[1].CoarseOffsetMs, 1740.0, 1760.0);
    }

    [Fact]
    public void BuildVocalSuppressionFilter_SelectsStereoCenterCancelOrMonoNotch()
    {
        var stereoTrack = new MediaTrack(
            0, 0, MediaTrackType.Audio, "aac", null, null, "eng", null,
            null, null, null, null, 48000, Channels: 2, "stereo", null, null, new TrackDisposition());
        var monoTrack = stereoTrack with { Channels = 1, ChannelLayout = "mono" };

        Assert.Null(AutoSyncAnalyzer.BuildVocalSuppressionFilter(stereoTrack, suppressVocals: false));
        Assert.Equal("pan=mono|c0=c0-c1", AutoSyncAnalyzer.BuildVocalSuppressionFilter(stereoTrack, suppressVocals: true));
        Assert.Equal("bandreject=f=1100:t=h:w=1600", AutoSyncAnalyzer.BuildVocalSuppressionFilter(monoTrack, suppressVocals: true));
    }

    [Fact]
    public void LanguageCodeMapper_MapsBetweenIso3AndIso2_IncludingRussianJapaneseSpanish()
    {
        Assert.True(LanguageCodeMapper.IsUndefined(null));
        Assert.True(LanguageCodeMapper.IsUndefined("und"));
        Assert.False(LanguageCodeMapper.IsUndefined("rus"));

        Assert.Equal("auto", LanguageCodeMapper.ToWhisperLanguageOrAuto("und"));
        Assert.Equal("de", LanguageCodeMapper.ToWhisperLanguageOrAuto("ger"));
        Assert.Equal("ru", LanguageCodeMapper.ToWhisperLanguageOrAuto("rus"));
        Assert.Equal("ja", LanguageCodeMapper.ToWhisperLanguageOrAuto("jpn"));
        Assert.Equal("es", LanguageCodeMapper.ToWhisperLanguageOrAuto("spa"));

        Assert.Equal("rus", LanguageCodeMapper.ToIso639Dash2("ru"));
        Assert.Equal("jpn", LanguageCodeMapper.ToIso639Dash2("ja"));
        Assert.Equal("spa", LanguageCodeMapper.ToIso639Dash2("es"));
        Assert.Equal("deu", LanguageCodeMapper.ToIso639Dash2("de"));
        Assert.Equal("Russisch", LanguageCodeMapper.GetGermanDisplayName("rus"));
    }

    [Fact]
    public void MdxVocalSeparator_StftAndIstft_ReconstructsStereoChunkAndDownmixes()
    {
        int chunkLen = MdxVocalSeparator.HopLength * (MdxVocalSeparator.DimT - 1);
        var left = new float[chunkLen];
        var right = new float[chunkLen];

        // Use frequencies inside [0..dim_f) (< 17.6 kHz at 44.1 kHz) so cropped bins hold full signal energy
        for (int i = 0; i < chunkLen; i++)
        {
            double t = i / (double)MdxVocalSeparator.ModelSampleRate;
            left[i] = (float)(0.4 * Math.Sin(2 * Math.PI * 440.0 * t));
            right[i] = (float)(0.4 * Math.Sin(2 * Math.PI * 880.0 * t));
        }

        var tensor = new float[4 * MdxVocalSeparator.DimF * MdxVocalSeparator.DimT];
        MdxVocalSeparator.ComputeStereoStftIntoTensor(left, right, tensor);
        (float[] recL, float[] recR) = MdxVocalSeparator.ReconstructStereoIstftFromTensor(tensor, chunkLen);

        // Verify interior frames match input signal with minimal reconstruction error
        double maxErrL = 0.0;
        double maxErrR = 0.0;
        for (int i = 8192; i < chunkLen - 8192; i++)
        {
            maxErrL = Math.Max(maxErrL, Math.Abs(recL[i] - left[i]));
            maxErrR = Math.Max(maxErrR, Math.Abs(recR[i] - right[i]));
        }

        Assert.True(maxErrL < 0.01, $"Left STFT->ISTFT max reconstruction error was {maxErrL}");
        Assert.True(maxErrR < 0.01, $"Right STFT->ISTFT max reconstruction error was {maxErrR}");

        short[] mono8k = MdxVocalSeparator.Downmix44kToMono8kS16(recL, recR);
        Assert.InRange(mono8k.Length, (int)(chunkLen / 5.52) - 5, (int)(chunkLen / 5.51) + 5);
    }

    [Fact]
    public void WhisperJumpAnalyzer_MatchSegmentsAcrossTracks_DetectsLargeSceneJumpCorridors()
    {
        var master = new List<WhisperTimedSegment>
        {
            new(10, 14, "Inspector Morales check the hallway cameras immediately.", "es"),
            new(15, 19, "Nobody leaves the apartment building tonight.", "es"),
            new(20, 24, "Keep the flashlight pointed toward the stairwell.", "es"),
            // Master has an extra 120s scene before continuing!
            new(200, 204, "Wait the attic door just slammed behind Manuel.", "es"),
            new(205, 209, "Bring the heavy fire axe before something climbs down.", "es"),
            new(210, 214, "Stay close to Pablo near the broken generator.", "es")
        };

        var secondary = new List<WhisperTimedSegment>
        {
            new(10, 14, "Inspector Morales check the hallway cameras immediately.", "ru"),
            new(15, 19, "Nobody leaves the apartment building tonight.", "ru"),
            new(20, 24, "Keep the flashlight pointed toward the stairwell.", "ru"),
            // Secondary jumps ahead 120 seconds (master=200s matches secondary=80s => +120,000 ms offset)
            new(80, 84, "Wait the attic door just slammed behind Manuel.", "ru"),
            new(85, 89, "Bring the heavy fire axe before something climbs down.", "ru"),
            new(90, 94, "Stay close to Pablo near the broken generator.", "ru")
        };

        List<WhisperCorridorHint> corridors = WhisperJumpAnalyzer.MatchSegmentsAcrossTracks(
            master, secondary, stretchFactor: 1.0, masterDurationSec: 250.0);

        Assert.NotEmpty(corridors);
        Assert.Contains(corridors, c => Math.Abs(c.EstimatedOffsetMs - 120_000.0) < 2000.0);
    }

    [Fact]
    public void TryEstimateLinearDriftFromDenseMatches_RecoversMissedStretchInsteadOfStaircaseDelays()
    {
        // Simulate 42-minute episode scanned with stretch=1.0 when true stretch is 1.003 (~7.5s drift => ~20+ delays)
        const double trueStretch = 1.003;
        const double trueOffsetSec = 1.2;

        var matches = new List<AnchorSyncMatch>();
        for (double masterSec = 30.0; masterSec <= 2500.0; masterSec += 6.0)
        {
            double trueSrcSec = (masterSec - trueOffsetSec) / trueStretch;
            // What ScanDenseGrid with stretch=1.0 sees: Offset(T) = (T - 1.0 * trueSrcSec) * 1000
            double measuredAt1xMs = (masterSec - trueSrcSec) * 1000.0;
            matches.Add(new AnchorSyncMatch(masterSec, trueSrcSec, measuredAt1xMs, 0.75, 7.2));
        }

        // Verify SegmentDenseMatches at 1.0 triggers staircase detection with many cuts
        List<(double StartMs, double CoarseOffsetMs, List<AnchorSyncMatch> SegmentAnchors)> segments =
            AutoSyncAnalyzer.SegmentDenseMatches(matches, null, matches[0].MeasuredOffsetMsAtAnchor);
        Assert.True(segments.Count >= 10);
        Assert.True(AutoSyncAnalyzer.HasMonotonicDriftStaircase(segments));

        (bool detected, double correctedStretch, double correctedOffsetMs, double inlierRatio, _) =
            AutoSyncAnalyzer.TryEstimateLinearDriftFromDenseMatches(
                matches,
                currentStretch: 1.0,
                relaxedForStaircase: true);

        Assert.True(detected);
        Assert.InRange(correctedStretch, trueStretch - 0.0002, trueStretch + 0.0002);
        Assert.InRange(correctedOffsetMs, (trueOffsetSec * 1000.0) - 50.0, (trueOffsetSec * 1000.0) + 50.0);
        Assert.True(inlierRatio >= 0.95);
    }

    [Fact]
    public void TryEstimateLinearDriftFromDenseMatches_DoesNotAlterStretchOnGenuineCommercialCuts()
    {
        // Simulate 40-minute episode at true stretch=1.0 with 2 real abrupt commercial cuts (plateaus)
        var matches = new List<AnchorSyncMatch>();
        for (double masterSec = 30.0; masterSec <= 2400.0; masterSec += 6.0)
        {
            double offsetMs = masterSec switch
            {
                < 800.0 => 500.0,
                < 1600.0 => 4200.0,
                _ => -900.0
            };
            double srcSec = masterSec - (offsetMs / 1000.0);
            matches.Add(new AnchorSyncMatch(masterSec, srcSec, offsetMs, 0.78, 8.0));
        }

        List<(double StartMs, double CoarseOffsetMs, List<AnchorSyncMatch> SegmentAnchors)> segments =
            AutoSyncAnalyzer.SegmentDenseMatches(matches, null, 500.0);
        Assert.Equal(3, segments.Count);
        Assert.False(AutoSyncAnalyzer.HasMonotonicDriftStaircase(segments));

        (bool detected, _, _, _, _) =
            AutoSyncAnalyzer.TryEstimateLinearDriftFromDenseMatches(matches, currentStretch: 1.0);
        Assert.False(detected);
    }

    [Fact]
    public void TryEstimateLinearDriftFromDenseMatches_RecoversStretchEvenWithMidEpisodeCut()
    {
        // 40-minute episode with PAL->NTSC stretch AND a 50/50 split commercial cut (+6s in second half), scanned at 1.0
        double trueStretch = SyncMath.Pal25ToNtsc23976Factor;
        var matches = new List<AnchorSyncMatch>();

        for (double masterSec = 700.0; masterSec <= 1850.0; masterSec += 6.0)
        {
            double trueOffsetSec = masterSec < 1275.0 ? 2.0 : 8.0;
            double trueSrcSec = (masterSec - trueOffsetSec) / trueStretch;
            double measuredAt1xMs = (masterSec - trueSrcSec) * 1000.0;
            matches.Add(new AnchorSyncMatch(masterSec, trueSrcSec, measuredAt1xMs, 0.72, 7.0));
        }

        (bool detected, double correctedStretch, _, _, _) =
            AutoSyncAnalyzer.TryEstimateLinearDriftFromDenseMatches(matches, currentStretch: 1.0, relaxedForStaircase: true);

        Assert.True(detected);
        Assert.Equal(trueStretch, correctedStretch, precision: 4);
    }

    [Fact]
    public void GetVideoFpsStretchHint_AndPreferredStretch_KeepsFpsFactorOverMarginalTie()
    {
        var trackVideoNtsc = new MediaTrack(
            0, 0, MediaTrackType.Video, "h264", null, null, null, null, 1920, 1080, "24000/1001", 24000.0 / 1001.0,
            null, null, null, null, null, new TrackDisposition());
        var trackVideoPal = trackVideoNtsc with { FrameRateRaw = "25/1", FrameRate = 25.0 };

        var primary = new MediaSource(
            Guid.NewGuid(), "master.mkv", true, "matroska", TimeSpan.FromMinutes(40),
            null, null, [trackVideoNtsc], []);
        var additional = new MediaSource(
            Guid.NewGuid(), "dub.mkv", false, "matroska", TimeSpan.FromMinutes(38.4),
            null, null, [trackVideoPal], []);

        double? hint = AutoSyncAnalyzer.GetVideoFpsStretchHint(primary, additional);
        Assert.NotNull(hint);
        Assert.Equal(SyncMath.Pal25ToNtsc23976Factor, hint.Value, precision: 6);

        // When true audio actually follows PAL->NTSC, preferredStretch retains it cleanly
        (var masters, var secondaries) = BuildSyntheticAnchorEnvelopes(
            totalMasterDurationSec: 2700.0,
            trueOffsetMs: 500.0,
            trueStretch: SyncMath.Pal25ToNtsc23976Factor);

        AutoSyncResult res = AutoSyncAnalyzer.EvaluateCandidatesFromEnvelopes(
            masters,
            secondaries,
            [1.0, SyncMath.Pal25ToNtsc23976Factor],
            AutoSyncAnalyzer.EnvelopeRateHz,
            StretchMode.SpeedAndPitch,
            consistencyToleranceMs: 250.0,
            allowFreeSlopeOverride: false,
            preferredStretch: hint);

        Assert.Equal(SyncMath.Pal25ToNtsc23976Factor, res.RecommendedSync.StretchFactor, precision: 4);
    }

    [Fact]
    public void MergeIndistinctRefinedSegments_DropsRedundantMicroTransitions()
    {
        var raw = new List<(double StartMs, double FineOffsetMs)>
        {
            (0.0, 1000.0),
            (300_000.0, 1095.0),  // < 160ms diff -> drop
            (900_000.0, 3200.0),  // real cut -> keep
            (1_200_000.0, 3260.0) // < 160ms diff -> drop
        };

        List<(double StartMs, double FineOffsetMs)> merged =
            AutoSyncAnalyzer.MergeIndistinctRefinedSegments(raw, minDeltaMs: 160.0);

        Assert.Equal(2, merged.Count);
        Assert.Equal(0.0, merged[0].StartMs);
        Assert.Equal(900_000.0, merged[1].StartMs);
        Assert.Equal(3200.0, merged[1].FineOffsetMs);
    }

    [Fact]
    public void ScanDenseGrid_EvaluatesAllOverlappingWhisperCorridors_WhenFirstHintIsBogus()
    {
        const int rate = AutoSyncAnalyzer.CoarseEnvelopeRateHz; // 25 Hz
        const double durSec = 260.0;
        const double trueOffsetSec = -95.0; // outside +-45s of base 0ms corridor

        var rng = new Random(77);
        var masterEnv = new double[(int)(durSec * rate)];
        var secEnv = new double[(int)((durSec + 130.0) * rate)];
        for (int i = 0; i < secEnv.Length; i++)
        {
            secEnv[i] = (rng.NextDouble() - 0.5) * 0.25;
        }

        for (int i = 0; i < masterEnv.Length; i++)
        {
            double signal = (rng.NextDouble() - 0.5) * 3.0;
            masterEnv[i] = signal;
            int secIdx = i - (int)Math.Round(trueOffsetSec * rate);
            if (secIdx >= 0 && secIdx < secEnv.Length)
            {
                secEnv[secIdx] = signal;
            }
        }

        // First corridor at t=[50..130] is completely bogus (-210s), second corridor is the real -95s!
        var corridors = new List<WhisperCorridorHint>
        {
            new(50.0, 130.0, -210_000.0, 0.55),
            new(50.0, 130.0, -95_000.0, 0.75)
        };

        List<AnchorSyncMatch> matches = AutoSyncAnalyzer.ScanDenseGrid(
            masterEnv,
            secEnv,
            durSec,
            stretch: 1.0,
            centerOffsetMs: 0.0,
            gridStepSec: 12.0,
            windowSec: 20.0,
            corridorHalfSec: 30.0,
            whisperCorridors: corridors,
            ct: CancellationToken.None);

        List<AnchorSyncMatch> inWindow = matches
            .Where(m => m.MasterTimeSeconds is >= 50.0 and <= 105.0)
            .ToList();
        Assert.NotEmpty(inWindow);
        Assert.All(inWindow, m => Assert.InRange(m.MeasuredOffsetMsAtAnchor, -95_500.0, -94_500.0));
    }

    [Fact]
    public void SegmentDenseMatches_DropsExtremeTransientExcursionSpike_BetweenDifferentCutPlateaus()
    {
        var matches = new List<AnchorSyncMatch>();
        // Plateau 1: -13,000 ms
        for (int i = 0; i < 8; i++)
        {
            double t = 60.0 + (i * 6.0);
            matches.Add(new AnchorSyncMatch(t, t + 13.0, -13_000.0, 0.72, 6.8));
        }
        // Extreme spurious Whisper excursion spike (< 6 anchors): -120,000 ms
        for (int i = 0; i < 4; i++)
        {
            double t = 114.0 + (i * 6.0);
            matches.Add(new AnchorSyncMatch(t, t + 120.0, -120_000.0, 0.48, 4.2));
        }
        // Plateau 2 after a real 4.6s cut: -17,600 ms
        for (int i = 0; i < 8; i++)
        {
            double t = 144.0 + (i * 6.0);
            matches.Add(new AnchorSyncMatch(t, t + 17.6, -17_600.0, 0.75, 7.1));
        }

        List<(double StartMs, double CoarseOffsetMs, List<AnchorSyncMatch> SegmentAnchors)> segments =
            AutoSyncAnalyzer.SegmentDenseMatches(matches, null, -13_000.0);

        Assert.Equal(2, segments.Count);
        Assert.InRange(segments[0].CoarseOffsetMs, -13_100.0, -12_900.0);
        Assert.InRange(segments[1].CoarseOffsetMs, -17_700.0, -17_500.0);
    }

    [Fact]
    public void RefineCutBoundaryAndSilence_NarrowsCutToTrueTransitionInsteadOfFarQuietPause()
    {
        const int rate = AutoSyncAnalyzer.CoarseEnvelopeRateHz; // 25 Hz
        const double durSec = 160.0;
        const double cutTrueSec = 113.0;
        const double oldOffsetSec = 1.0;
        const double newOffsetSec = 5.0;

        var rng = new Random(99);
        var masterEnv = new double[(int)(durSec * rate)];
        var secEnv = new double[(int)(durSec * rate)];

        for (int i = 0; i < masterEnv.Length; i++)
        {
            masterEnv[i] = Math.Sin(i * 0.27) + (0.8 * Math.Cos(i * 0.71)) + ((rng.NextDouble() - 0.5) * 1.2);
        }

        for (int tBin = 0; tBin < masterEnv.Length; tBin++)
        {
            double t = tBin / (double)rate;
            double off = t < cutTrueSec ? oldOffsetSec : newOffsetSec;
            int sBin = tBin - (int)Math.Round(off * rate);
            if (sBin >= 0 && sBin < secEnv.Length)
            {
                secEnv[sBin] = masterEnv[tBin];
            }
        }

        // Loud PCM everywhere EXCEPT two silent pauses:
        // - True pause right at the audio cut (113.0s)
        // - Decoy deeper/longer silence far after the cut (125.0s), which the old broad finder would pick!
        var pcm = new short[(int)(durSec * AutoSyncAnalyzer.AnalysisSampleRate)];
        Array.Fill(pcm, (short)12000);
        int trueSilentStart = (int)(112.8 * AutoSyncAnalyzer.AnalysisSampleRate);
        Array.Clear(pcm, trueSilentStart, (int)(0.4 * AutoSyncAnalyzer.AnalysisSampleRate));
        int decoySilentStart = (int)(124.5 * AutoSyncAnalyzer.AnalysisSampleRate);
        Array.Clear(pcm, decoySilentStart, (int)(1.0 * AutoSyncAnalyzer.AnalysisSampleRate));

        double refinedCutSec = AutoSyncAnalyzer.RefineCutBoundaryAndSilence(
            masterEnv,
            secEnv,
            pcm,
            oldOffsetMs: oldOffsetSec * 1000.0,
            newOffsetMs: newOffsetSec * 1000.0,
            prevOldAnchorSec: 100.0,
            nextNewAnchorSec: 118.0);

        Assert.InRange(refinedCutSec, 112.5, 113.5);
    }

    [Fact]
    public void PreparedSearchEnvelope_FindTopMatches_ReturnsMultipleDistinctGlobalPeaks()
    {
        var rng = new Random(123);
        var query = new double[160];
        var search = new double[2000];
        for (int i = 0; i < search.Length; i++)
        {
            search[i] = (rng.NextDouble() - 0.5) * 0.3;
        }

        for (int i = 0; i < query.Length; i++)
        {
            double v = (rng.NextDouble() - 0.5) * 2.5;
            query[i] = v;
            search[300 + i] = v;
            search[1450 + i] = v * 0.85;
        }

        var prepared = new FastFft.PreparedSearchEnvelope(search, maxReferenceLength: query.Length);
        List<(int Index, double PeakNcc, double ZScore)> peaks = prepared.FindTopMatches(
            query,
            maxCandidates: 4,
            minSeparationBins: 50);

        Assert.True(peaks.Count >= 2);
        Assert.Contains(peaks, p => Math.Abs(p.Index - 300) <= 1 && p.PeakNcc > 0.90);
        Assert.Contains(peaks, p => Math.Abs(p.Index - 1450) <= 1 && p.PeakNcc > 0.85);
    }

    [Fact]
    public void SolveGlobalMonotonicPath_FollowsLargeExtendedCutJumpsAndRejectsBackwardsMusicDecoy()
    {
        var stepTimes = new List<double>();
        var candidates = new List<IReadOnlyList<AnchorSyncMatch>>();

        for (int i = 0; i < 30; i++)
        {
            double t = 10.0 + (i * 4.0);
            stepTimes.Add(t);

            if (i < 10)
            {
                // First section: offset 0 ms + recurring theme decoy far ahead (+500s) with slightly higher single-step noise at i=5
                var list = new List<AnchorSyncMatch> { new(t, t, 0.0, 0.72, 6.8) };
                if (i == 5)
                {
                    list.Add(new AnchorSyncMatch(t, t + 900.0, -900_000.0, 0.85, 8.2));
                }
                candidates.Add(list);
            }
            else if (i < 14)
            {
                // Master has a 16-second Extended Cut deleted scene (no true match in Additional)
                candidates.Add([new AnchorSyncMatch(t, 2000.0, t - 2000.0, 0.10, 1.5)]);
            }
            else if (i < 22)
            {
                // After deleted scene in Master, Additional resumes cleanly at offset +16,000 ms
                candidates.Add([new AnchorSyncMatch(t, t - 16.0, 16_000.0, 0.74, 7.0)]);
            }
            else
            {
                // Followed by a 10-minute cut removed from Master => Additional jumps forward (-600,000 ms)
                candidates.Add([new AnchorSyncMatch(t, t + 600.0, -600_000.0, 0.76, 7.4)]);
            }
        }

        List<(double MasterSec, double OffsetMs)> path =
            AutoSyncAnalyzer.SolveGlobalMonotonicPath(stepTimes, candidates);

        Assert.Equal(30, path.Count);
        Assert.Equal(0.0, path[5].OffsetMs); // Ignored stray decoy jump at step 5
        Assert.Equal(16_000.0, path[16].OffsetMs); // Handled Extended Master deleted scene cleanly
        Assert.Equal(-600_000.0, path[26].OffsetMs); // Tracked huge -10 min cut cleanly
    }

    [Fact]
    public void VideoCutSnapper_ParseTransitionsAndSelectBestCut_SnapsToConfirmedBlackFadeOrScene()
    {
        const string sampleStderr = """
            [Parsed_blackdetect_0 @ 00000180b1877340] black_start:5.672 black_end:6.882 black_duration:1.21
            [Parsed_showinfo_2 @ 00000180b174eec0] n: 0 pts: 5672 pts_time:5.672 duration: 42
            [Parsed_showinfo_2 @ 00000180b174eec0] n: 1 pts: 8400 pts_time:8.400 duration: 42
            """;

        VideoTransitionWindow masterWin = VideoCutSnapper.ParseTransitionsFromFfmpegOutput(sampleStderr, windowOffsetSec: 125.0);
        Assert.Single(masterWin.BlackFades);
        Assert.InRange(masterWin.BlackFades[0].StartSec, 130.67, 130.68);
        Assert.InRange(masterWin.BlackFades[0].EndSec, 131.88, 131.89);
        Assert.Equal(2, masterWin.SceneCutsSec.Count);

        // Secondary has matching black fade near (131.2 - (-13.0)) = 144.2s
        var secWin = new VideoTransitionWindow([new VideoBlackFade(143.5, 144.8)], [143.5]);
        double snapped = VideoCutSnapper.SelectBestVideoCutTime(
            audioCutSec: 132.5,
            oldOffsetMs: -13_000.0,
            newOffsetMs: -17_600.0,
            stretch: 1.0,
            masterTransitions: masterWin,
            secondaryBeforeTransitions: secWin,
            secondaryAfterTransitions: null,
            fullMasterPcm: null);

        Assert.InRange(snapped, 130.67, 131.90);
    }
}
