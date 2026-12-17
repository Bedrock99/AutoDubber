using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using AutoDubber.Core.Models;

namespace AutoDubber.Core.Sync;

internal sealed record VideoBlackFade(double StartSec, double EndSec)
{
    public double MidSec => (StartSec + EndSec) * 0.5;
}

internal sealed record VideoTransitionWindow(
    IReadOnlyList<VideoBlackFade> BlackFades,
    IReadOnlyList<double> SceneCutsSec);

/// <summary>
/// Probes short video windows around candidate cut points using FFmpeg to snap cut boundaries
/// precisely onto black fades or verified scene transitions.
/// </summary>
internal static partial class VideoCutSnapper
{
    [GeneratedRegex(@"black_start:(?<start>[0-9]+(?:\.[0-9]+)?)\s+black_end:(?<end>[0-9]+(?:\.[0-9]+)?)", RegexOptions.CultureInvariant)]
    private static partial Regex BlackDetectRegex();

    [GeneratedRegex(@"pts_time:(?<pts>[0-9]+(?:\.[0-9]+)?)\b", RegexOptions.CultureInvariant)]
    private static partial Regex ShowInfoPtsRegex();

    public static VideoTransitionWindow ParseTransitionsFromFfmpegOutput(string stderr, double windowOffsetSec)
    {
        var blacks = new List<VideoBlackFade>();
        var scenes = new List<double>();

        if (string.IsNullOrWhiteSpace(stderr))
        {
            return new VideoTransitionWindow(blacks, scenes);
        }

        foreach (Match m in BlackDetectRegex().Matches(stderr))
        {
            if (double.TryParse(m.Groups["start"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double s) &&
                double.TryParse(m.Groups["end"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double e) &&
                e >= s)
            {
                blacks.Add(new VideoBlackFade(windowOffsetSec + s, windowOffsetSec + e));
            }
        }

        foreach (Match m in ShowInfoPtsRegex().Matches(stderr))
        {
            if (double.TryParse(m.Groups["pts"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double pts) &&
                pts >= 0.0)
            {
                double absTime = windowOffsetSec + pts;
                if (scenes.Count == 0 || Math.Abs(absTime - scenes[^1]) >= 0.15)
                {
                    scenes.Add(absTime);
                }
            }
        }

        return new VideoTransitionWindow(blacks, scenes);
    }

    public static double SelectBestVideoCutTime(
        double audioCutSec,
        double oldOffsetMs,
        double newOffsetMs,
        double stretch,
        VideoTransitionWindow masterTransitions,
        VideoTransitionWindow? secondaryBeforeTransitions,
        VideoTransitionWindow? secondaryAfterTransitions,
        short[]? fullMasterPcm)
    {
        double oldOffsetSec = oldOffsetMs / 1000.0;
        double newOffsetSec = newOffsetMs / 1000.0;
        double safeStretch = stretch > 0.1 ? stretch : 1.0;

        bool HasSecondaryBlackNear(double masterTimeSec, double offsetSec, VideoTransitionWindow? secWin, double tolSec)
        {
            if (secWin is null || secWin.BlackFades.Count == 0) return false;
            double expectedSrc = (masterTimeSec - offsetSec) / safeStretch;
            return secWin.BlackFades.Any(b => expectedSrc >= b.StartSec - tolSec && expectedSrc <= b.EndSec + tolSec);
        }

        bool HasSecondarySceneNear(double masterTimeSec, double offsetSec, VideoTransitionWindow? secWin, double tolSec)
        {
            if (secWin is null) return false;
            double expectedSrc = (masterTimeSec - offsetSec) / safeStretch;
            return secWin.SceneCutsSec.Any(s => Math.Abs(s - expectedSrc) <= tolSec) ||
                   secWin.BlackFades.Any(b => Math.Abs(b.StartSec - expectedSrc) <= tolSec || Math.Abs(b.EndSec - expectedSrc) <= tolSec);
        }

        // Priority 1: Cross-file confirmed black fade within ±4.5s of the audio transition
        VideoBlackFade? confirmedBlack = masterTransitions.BlackFades
            .Where(b => Math.Abs(b.MidSec - audioCutSec) <= 4.5 &&
                        (HasSecondaryBlackNear(b.MidSec, oldOffsetSec, secondaryBeforeTransitions, 1.2) ||
                         HasSecondaryBlackNear(b.MidSec, newOffsetSec, secondaryAfterTransitions, 1.2)))
            .OrderBy(b => Math.Abs(b.MidSec - audioCutSec))
            .FirstOrDefault();

        if (confirmedBlack is not null)
        {
            return AutoSyncAnalyzer.FindQuietestPauseInRange(
                fullMasterPcm,
                confirmedBlack.StartSec,
                confirmedBlack.EndSec,
                expandTailSec: 0.0);
        }

        // Priority 2: Clear black fade on master within ±4.0s of the audio transition
        VideoBlackFade? masterBlack = masterTransitions.BlackFades
            .Where(b => Math.Abs(b.MidSec - audioCutSec) <= 4.0)
            .OrderBy(b => Math.Abs(b.MidSec - audioCutSec))
            .FirstOrDefault();

        if (masterBlack is not null)
        {
            return AutoSyncAnalyzer.FindQuietestPauseInRange(
                fullMasterPcm,
                masterBlack.StartSec,
                masterBlack.EndSec,
                expandTailSec: 0.0);
        }

        // Priority 3: Hard scene cut verified on both master and at least one side of the additional video
        double? confirmedScene = masterTransitions.SceneCutsSec
            .Where(t => Math.Abs(t - audioCutSec) <= 3.5 &&
                        (HasSecondarySceneNear(t, oldOffsetSec, secondaryBeforeTransitions, 0.6) ||
                         HasSecondarySceneNear(t, newOffsetSec, secondaryAfterTransitions, 0.6)))
            .OrderBy(t => Math.Abs(t - audioCutSec))
            .Cast<double?>()
            .FirstOrDefault();

        if (confirmedScene is { } snapSec)
        {
            return snapSec;
        }

        return audioCutSec;
    }

    public static async Task<List<(double StartMs, double CoarseOffsetMs, List<AnchorSyncMatch> SegmentAnchors)>> SnapSegmentBoundariesAsync(
        string ffmpegPath,
        MediaSource primarySource,
        MediaSource additionalSource,
        List<(double StartMs, double CoarseOffsetMs, List<AnchorSyncMatch> SegmentAnchors)> segments,
        double stretch,
        short[]? fullMasterPcm,
        IProgress<string>? statusProgress,
        CancellationToken cancellationToken)
    {
        if (segments.Count <= 1 ||
            !File.Exists(primarySource.FilePath) ||
            !primarySource.Tracks.Any(t => t.Type == MediaTrackType.Video))
        {
            return segments;
        }

        bool hasSecondaryVideo = File.Exists(additionalSource.FilePath) &&
                                 additionalSource.Tracks.Any(t => t.Type == MediaTrackType.Video);

        double masterDurSec = primarySource.Duration?.TotalSeconds ?? double.MaxValue;
        double secDurSec = additionalSource.Duration?.TotalSeconds ?? double.MaxValue;
        var result = new List<(double StartMs, double CoarseOffsetMs, List<AnchorSyncMatch> SegmentAnchors)>(segments);

        statusProgress?.Report($"Schnittfassungen: Prüfe {segments.Count - 1} Schnittgrenze(n) im Videobild…");

        using var throttle = new SemaphoreSlim(4, 4);
        Task[] tasks = new Task[segments.Count - 1];

        for (int idx = 1; idx < segments.Count; idx++)
        {
            int segIdx = idx;
            tasks[idx - 1] = Task.Run(async () =>
            {
                await throttle.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    double audioCutSec = segments[segIdx].StartMs / 1000.0;
                    double oldOffsetMs = segments[segIdx - 1].CoarseOffsetMs;
                    double newOffsetMs = segments[segIdx].CoarseOffsetMs;

                    double mWinStart = Math.Max(0.0, audioCutSec - 5.5);
                    double mWinDur = Math.Min(11.0, Math.Max(0.5, masterDurSec - mWinStart));
                    Task<VideoTransitionWindow> masterTask = DetectTransitionsInWindowAsync(
                        ffmpegPath, primarySource.FilePath, mWinStart, mWinDur, cancellationToken);

                    Task<VideoTransitionWindow>? secBeforeTask = null;
                    Task<VideoTransitionWindow>? secAfterTask = null;
                    if (hasSecondaryVideo)
                    {
                        double srcBefore = ((audioCutSec - (oldOffsetMs / 1000.0)) / stretch);
                        double srcAfter = ((audioCutSec - (newOffsetMs / 1000.0)) / stretch);

                        if (srcBefore >= -4.0 && srcBefore < secDurSec)
                        {
                            double sbStart = Math.Max(0.0, srcBefore - 5.5);
                            double sbDur = Math.Min(11.0, Math.Max(0.5, secDurSec - sbStart));
                            secBeforeTask = DetectTransitionsInWindowAsync(
                                ffmpegPath, additionalSource.FilePath, sbStart, sbDur, cancellationToken);
                        }

                        if (srcAfter >= -4.0 && srcAfter < secDurSec)
                        {
                            double saStart = Math.Max(0.0, srcAfter - 5.5);
                            double saDur = Math.Min(11.0, Math.Max(0.5, secDurSec - saStart));
                            secAfterTask = DetectTransitionsInWindowAsync(
                                ffmpegPath, additionalSource.FilePath, saStart, saDur, cancellationToken);
                        }
                    }

                    VideoTransitionWindow masterWin = await masterTask.ConfigureAwait(false);
                    VideoTransitionWindow? secBeforeWin = secBeforeTask is not null ? await secBeforeTask.ConfigureAwait(false) : null;
                    VideoTransitionWindow? secAfterWin = secAfterTask is not null ? await secAfterTask.ConfigureAwait(false) : null;

                    double snappedSec = SelectBestVideoCutTime(
                        audioCutSec,
                        oldOffsetMs,
                        newOffsetMs,
                        stretch,
                        masterWin,
                        secBeforeWin,
                        secAfterWin,
                        fullMasterPcm);

                    double clampedMs = Math.Clamp(Math.Round(snappedSec * 1000.0), 500.0, Math.Max(500.0, masterDurSec * 1000.0 - 500.0));
                    result[segIdx] = (clampedMs, segments[segIdx].CoarseOffsetMs, segments[segIdx].SegmentAnchors);
                }
                finally
                {
                    throttle.Release();
                }
            }, cancellationToken);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return result;
    }

    private static async Task<VideoTransitionWindow> DetectTransitionsInWindowAsync(
        string ffmpegPath,
        string filePath,
        double startSec,
        double durationSec,
        CancellationToken cancellationToken)
    {
        if (durationSec < 0.4)
        {
            return new VideoTransitionWindow([], []);
        }

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        process.StartInfo.ArgumentList.Add("-nostdin");
        process.StartInfo.ArgumentList.Add("-hide_banner");
        process.StartInfo.ArgumentList.Add("-ss");
        process.StartInfo.ArgumentList.Add(startSec.ToString("0.###", CultureInfo.InvariantCulture));
        process.StartInfo.ArgumentList.Add("-t");
        process.StartInfo.ArgumentList.Add(durationSec.ToString("0.###", CultureInfo.InvariantCulture));
        process.StartInfo.ArgumentList.Add("-i");
        process.StartInfo.ArgumentList.Add(filePath);
        process.StartInfo.ArgumentList.Add("-vf");
        process.StartInfo.ArgumentList.Add("blackdetect=d=0.15:pix_th=0.12,select='gt(scene,0.32)',showinfo");
        process.StartInfo.ArgumentList.Add("-an");
        process.StartInfo.ArgumentList.Add("-f");
        process.StartInfo.ArgumentList.Add("null");
        process.StartInfo.ArgumentList.Add("-");

        if (!process.Start())
        {
            return new VideoTransitionWindow([], []);
        }

        process.StandardInput.Close();
        using CancellationTokenRegistration reg = cancellationToken.Register(() =>
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Best-effort cleanup
            }
        });

        string stderr = await process.StandardError.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return ParseTransitionsFromFfmpegOutput(stderr, startSec);
    }
}
