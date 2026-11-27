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
}
