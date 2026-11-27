using System.Diagnostics;
using AutoDubber.Core.Execution;
using AutoDubber.Core.Inspection;
using AutoDubber.Core.Models;
using AutoDubber.Core.Tools;

namespace AutoDubber.Core.Tests;

public sealed class PreviewStreamSessionTests
{
    [Fact]
    public async Task StartAsync_StreamsValidMatroskaOverLoopbackHttp_WithExactSelectedTracks()
    {
        ToolEnvironmentInfo env = await ToolLocator.ProbeEnvironmentAsync();
        Assert.True(env.IsReady);

        string tempRoot = Path.Combine(Path.GetTempPath(), "AutoDubberPreviewTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            string primaryPath = Path.Combine(tempRoot, "primary.mkv");
            string secondaryPath = Path.Combine(tempRoot, "secondary.mkv");

            await RunFfmpegAsync(env.FfmpegPath!, [
                "-y",
                "-f", "lavfi", "-i", "color=c=blue:s=320x240:r=24:d=5",
                "-f", "lavfi", "-i", "sine=frequency=1000:sample_rate=48000:duration=5",
                "-c:v", "libx264", "-preset", "ultrafast",
                "-c:a", "aac", "-b:a", "128k",
                "-metadata:s:a:0", "language=eng",
                primaryPath
            ]);

            await RunFfmpegAsync(env.FfmpegPath!, [
                "-y",
                "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=5",
                "-c:a", "aac", "-b:a", "128k",
                "-metadata:s:a:0", "language=deu",
                secondaryPath
            ]);

            var inspector = new FFprobeInspector(env.FfprobePath);
            MediaSource primary = await inspector.InspectAsync(primaryPath, isPrimary: true);
            MediaSource secondary = await inspector.InspectAsync(secondaryPath, isPrimary: false);

            var project = new DubProject();
            project.SetPrimarySource(primary);
            project.AddAdditionalSource(secondary, new SyncSettings(OffsetMs: 250, StretchFactor: 1.04));

            await using PreviewStreamSession session = await PreviewStreamSession.StartAsync(
                project,
                seekTime: TimeSpan.FromSeconds(1.5),
                ffmpegPathOverride: env.FfmpegPath);

            Assert.Equal(TimeSpan.FromSeconds(1.5), session.StartTime);
            Assert.Equal(3, session.Spec.OutputStreams.Count);

            using var http = new HttpClient();
            using HttpResponseMessage response = await http.GetAsync(session.StreamUrl, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();

            Assert.Equal("video/x-matroska", response.Content.Headers.ContentType?.MediaType);
            Assert.Contains("none", response.Headers.AcceptRanges);

            byte[] streamBytes = await response.Content.ReadAsByteArrayAsync();
            Assert.True(streamBytes.Length > 1024, "Expected non-empty Matroska stream from loopback pipe.");

            // EBML header magic bytes (0x1A 0x45 0xDF 0xA3)
            Assert.Equal(0x1A, streamBytes[0]);
            Assert.Equal(0x45, streamBytes[1]);
            Assert.Equal(0xDF, streamBytes[2]);
            Assert.Equal(0xA3, streamBytes[3]);

            string dumpedPreview = Path.Combine(tempRoot, "captured_preview.mkv");
            await File.WriteAllBytesAsync(dumpedPreview, streamBytes);
            MediaSource inspectedStream = await inspector.InspectAsync(dumpedPreview);
            Assert.Equal(3, inspectedStream.Tracks.Count);
            Assert.Equal("eng", inspectedStream.Tracks[1].Language);
            Assert.Equal("deu", inspectedStream.Tracks[2].Language);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task PreviewCoordinator_DebouncedReload_SupersedesEarlierRequestsAndDisposesCleanly()
    {
        ToolEnvironmentInfo env = await ToolLocator.ProbeEnvironmentAsync();
        Assert.True(env.IsReady);

        string tempRoot = Path.Combine(Path.GetTempPath(), "AutoDubberCoordinatorTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            string primaryPath = Path.Combine(tempRoot, "primary.mkv");
            await RunFfmpegAsync(env.FfmpegPath!, [
                "-y",
                "-f", "lavfi", "-i", "color=c=black:s=160x120:r=24:d=3",
                "-f", "lavfi", "-i", "sine=frequency=500:sample_rate=48000:duration=3",
                "-c:v", "libx264", "-preset", "ultrafast",
                "-c:a", "aac",
                primaryPath
            ]);

            var inspector = new FFprobeInspector(env.FfprobePath);
            MediaSource primary = await inspector.InspectAsync(primaryPath, isPrimary: true);
            var project = new DubProject();
            project.SetPrimarySource(primary);

            await using var coordinator = new PreviewCoordinator(env.FfmpegPath);
            int startedCount = 0;
            var secondStarted = new TaskCompletionSource<PreviewStreamSession>(TaskCreationOptions.RunContinuationsAsynchronously);

            coordinator.SessionStarted += session =>
            {
                Interlocked.Increment(ref startedCount);
                if (session.StartTime >= TimeSpan.FromSeconds(1))
                {
                    secondStarted.TrySetResult(session);
                }
            };

            coordinator.RequestDebouncedReload(project, TimeSpan.FromSeconds(0.2), TimeSpan.FromMilliseconds(120));
            coordinator.RequestDebouncedReload(project, TimeSpan.FromSeconds(1.0), TimeSpan.FromMilliseconds(80));

            PreviewStreamSession finalSession = await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(1, startedCount);
            Assert.Equal(TimeSpan.FromSeconds(1.0), finalSession.StartTime);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private static async Task RunFfmpegAsync(string ffmpegPath, IReadOnlyList<string> args)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                RedirectStandardOutput = true,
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
}
