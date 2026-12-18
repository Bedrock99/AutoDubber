using System.Diagnostics;
using AutoDubber.Core.Execution;
using AutoDubber.Core.Inspection;
using AutoDubber.Core.Models;
using AutoDubber.Core.Pipeline;
using AutoDubber.Core.Tools;

namespace AutoDubber.Core.Tests;

public sealed class MkvExporterIntegrationTests
{
    [Fact]
    public async Task ExportAsync_And_PreviewPipe_ProduceValidSyncedMkv()
    {
        ToolEnvironmentInfo env = await ToolLocator.ProbeEnvironmentAsync();
        Assert.True(env.IsReady, "ffmpeg and ffprobe must be available on PATH.");

        string tempRoot = Path.Combine(Path.GetTempPath(), "AutoDubberTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            string primaryPath = Path.Combine(tempRoot, "primary_en.mkv");
            string secondaryPath = Path.Combine(tempRoot, "secondary_de.mkv");
            string srtPath = Path.Combine(tempRoot, "de.srt");
            string outputPath = Path.Combine(tempRoot, "final_output.mkv");

            await File.WriteAllTextAsync(srtPath, """
                1
                00:00:01,000 --> 00:00:03,000
                Hallo Welt
                """);

            // Create synthetic 6s primary MKV (video + English 1000Hz audio)
            await RunFfmpegAsync(env.FfmpegPath!, [
                "-y",
                "-f", "lavfi", "-i", "color=c=black:s=320x240:r=24:d=6",
                "-f", "lavfi", "-i", "sine=frequency=1000:sample_rate=48000:duration=6",
                "-c:v", "libx264", "-preset", "ultrafast",
                "-c:a", "aac", "-b:a", "128k",
                "-metadata:s:a:0", "language=eng",
                "-disposition:a:0", "default",
                primaryPath
            ]);

            // Create synthetic 5s secondary MKV (German 440Hz audio + embedded SRT subtitle)
            await RunFfmpegAsync(env.FfmpegPath!, [
                "-y",
                "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=5",
                "-i", srtPath,
                "-c:a", "aac", "-b:a", "128k",
                "-c:s", "srt",
                "-metadata:s:a:0", "language=ger",
                "-metadata:s:s:0", "language=ger",
                "-disposition:a:0", "default",
                secondaryPath
            ]);

            var inspector = new FFprobeInspector(env.FfprobePath);
            MediaSource primary = await inspector.InspectAsync(primaryPath, isPrimary: true);
            MediaSource secondary = await inspector.InspectAsync(secondaryPath, isPrimary: false);

            var project = new DubProject();
            project.SetPrimarySource(primary);
            project.AddAdditionalSource(secondary, new SyncSettings(
                OffsetMs: 500,
                StretchFactor: 1.04,
                StretchMode: StretchMode.SpeedAndPitch));

            // Configure exact metadata & flags on German tracks
            OutputTrackConfig deAudio = project.OutputTracks.Single(t => t.SourceId == secondary.Id && t.SourceStreamIndex == 0);
            deAudio.OutputLanguage = "deu";
            deAudio.OutputTitle = "Deutsch (Synced)";
            deAudio.IsDefault = false;

            OutputTrackConfig deSub = project.OutputTracks.Single(t => t.SourceId == secondary.Id && t.SourceStreamIndex == 1);
            deSub.OutputLanguage = "deu";
            deSub.OutputTitle = "Deutsch Forced";
            deSub.IsForced = true;

            var progressReports = new List<ExportProgress>();
            var exporter = new MkvExporter(env.FfmpegPath);
            ExportResult result = await exporter.ExportAsync(
                project,
                outputPath,
                audioOptions: new AudioExportOptions(Codec: "aac", BitrateKbps: 160),
                progress: new Progress<ExportProgress>(p => progressReports.Add(p)));

            Assert.True(File.Exists(result.OutputPath));
            Assert.NotEmpty(progressReports);

            MediaSource exported = await inspector.InspectAsync(result.OutputPath, isPrimary: true);
            Assert.Equal(4, exported.Tracks.Count);

            Assert.Equal(MediaTrackType.Video, exported.Tracks[0].Type);
            Assert.Equal("h264", exported.Tracks[0].CodecName);

            MediaTrack outEnAudio = exported.Tracks[1];
            Assert.Equal("eng", outEnAudio.Language);
            Assert.True(outEnAudio.Disposition.IsDefault);

            MediaTrack outDeAudio = exported.Tracks[2];
            Assert.Equal("deu", outDeAudio.Language);
            Assert.Equal("Deutsch (Synced)", outDeAudio.Title);
            Assert.False(outDeAudio.Disposition.IsDefault);
            // 5s * 1.04 + 0.5s delay ~= 5.7s
            Assert.True((outDeAudio.Duration?.TotalSeconds ?? 0) >= 5.5);

            MediaTrack outDeSub = exported.Tracks[3];
            Assert.Equal(MediaTrackType.Subtitle, outDeSub.Type);
            Assert.Equal("deu", outDeSub.Language);
            Assert.Equal("Deutsch Forced", outDeSub.Title);
            Assert.True(outDeSub.Disposition.IsForced);

            // Also verify Preview pipeline compilation + execution from t=2s produces a valid Matroska stream
            string previewWorkDir = Path.Combine(tempRoot, "preview_work");
            var compiler = new MediaPipelineCompiler();
            PipelineSpec previewSpec = compiler.Compile(project, new PipelineCompileOptions(
                WorkingDirectory: previewWorkDir,
                PreviewSeekTime: TimeSpan.FromSeconds(2),
                HasRubberband: env.HasRubberband,
                AudioOptions: new AudioExportOptions(Codec: "aac", BitrateKbps: 160)));

            await exporter.PrepareSubtitlesAsync(previewSpec.SubtitlePreparations);

            string previewMkv = Path.Combine(tempRoot, "preview_sample.mkv");
            IReadOnlyList<string> previewArgs = previewSpec.BuildFfmpegArguments(previewMkv, isMatroskaPipe: false);
            await RunFfmpegAsync(env.FfmpegPath!, previewArgs);

            MediaSource previewInspected = await inspector.InspectAsync(previewMkv, isPrimary: true);
            Assert.Equal(4, previewInspected.Tracks.Count);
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

    [Fact]
    public async Task ExportAsync_WithMidStreamCutPoint_ProducesValidMkvWithExactDuration()
    {
        ToolEnvironmentInfo env = await ToolLocator.ProbeEnvironmentAsync();
        if (!env.IsReady)
        {
            return;
        }

        string tempRoot = Path.Combine(Path.GetTempPath(), $"autodubber_cut_export_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            string primaryPath = Path.Combine(tempRoot, "master.mkv");
            string dubPath = Path.Combine(tempRoot, "dub.mkv");
            string outputPath = Path.Combine(tempRoot, "out_cut.mkv");

            await RunFfmpegAsync(env.FfmpegPath!, [
                "-y",
                "-f", "lavfi", "-i", "testsrc=size=320x180:rate=24:duration=6",
                "-f", "lavfi", "-i", "sine=frequency=440:duration=6",
                "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac",
                primaryPath
            ]);

            await RunFfmpegAsync(env.FfmpegPath!, [
                "-y",
                "-f", "lavfi", "-i", "sine=frequency=660:duration=6",
                "-c:a", "aac",
                dubPath
            ]);

            var inspector = new FFprobeInspector(env.FfprobePath);
            MediaSource primary = await inspector.InspectAsync(primaryPath, isPrimary: true);
            MediaSource dub = await inspector.InspectAsync(dubPath, isPrimary: false);

            var project = new DubProject();
            project.SetPrimarySource(primary);
            project.AddAdditionalSource(dub, new SyncSettings(
                OffsetMs: 0,
                StretchFactor: 1.0,
                CutPoints: [new SyncCutPoint(MasterStartMs: 3000, OffsetMs: 600)]));

            var exporter = new MkvExporter(env.FfmpegPath);
            await exporter.ExportAsync(
                project,
                outputPath,
                new AudioExportOptions(Codec: "aac", BitrateKbps: 128),
                copyChapters: false);

            Assert.True(File.Exists(outputPath));
            MediaSource exported = await inspector.InspectAsync(outputPath, isPrimary: true);
            Assert.Equal(3, exported.Tracks.Count); // Video + Master Audio + Synced Cut Dub
            Assert.True((exported.Tracks[2].Duration?.TotalSeconds ?? 0) >= 5.8);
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
    public async Task ExportAsync_WithFillGapsWithPrimaryAudio_FillsPrefixWithMasterAudioInsteadOfSilence()
    {
        ToolEnvironmentInfo env = await ToolLocator.ProbeEnvironmentAsync();
        if (!env.IsReady)
        {
            return;
        }

        string tempRoot = Path.Combine(Path.GetTempPath(), $"autodubber_gapfill_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            string primaryPath = Path.Combine(tempRoot, "master.mkv");
            string dubPath = Path.Combine(tempRoot, "dub.mkv");
            string outputPath = Path.Combine(tempRoot, "out_gapfill.mkv");

            await RunFfmpegAsync(env.FfmpegPath!, [
                "-y",
                "-f", "lavfi", "-i", "testsrc=size=320x180:rate=24:duration=6",
                "-f", "lavfi", "-i", "sine=frequency=440:duration=6",
                "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac",
                primaryPath
            ]);

            await RunFfmpegAsync(env.FfmpegPath!, [
                "-y",
                "-f", "lavfi", "-i", "sine=frequency=660:duration=4",
                "-c:a", "aac",
                dubPath
            ]);

            var inspector = new FFprobeInspector(env.FfprobePath);
            MediaSource primary = await inspector.InspectAsync(primaryPath, isPrimary: true);
            MediaSource dub = await inspector.InspectAsync(dubPath, isPrimary: false);

            var project = new DubProject();
            project.SetPrimarySource(primary);
            project.AddAdditionalSource(dub, new SyncSettings(
                OffsetMs: 2000, // 0..2s gap before dub starts!
                StretchFactor: 1.0,
                FillGapsWithPrimaryAudio: true));

            var exporter = new MkvExporter(env.FfmpegPath);
            await exporter.ExportAsync(
                project,
                outputPath,
                new AudioExportOptions(Codec: "aac", BitrateKbps: 128),
                copyChapters: false);

            MediaSource exported = await inspector.InspectAsync(outputPath, isPrimary: true);
            Assert.Equal(3, exported.Tracks.Count);

            // Verify first 1.5s of Track 2 (stream index 2) is NOT silent (filled from Master audio!)
            short[] prefixPcm = await AutoDubber.Core.Sync.FfmpegPcmReader.ReadMonoS16Async(
                env.FfmpegPath!,
                outputPath,
                streamIndex: 2,
                startSeconds: 0.2,
                durationSeconds: 1.2,
                sampleRate: 8000,
                CancellationToken.None);

            double rms = Math.Sqrt(prefixPcm.Average(s => (double)s * s));
            Assert.True(rms > 1500.0, $"Expected audible primary audio during 0..2s prefix gap, got RMS={rms:0.1}");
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
    public async Task PreviewVideoCompare_SideBySideAndWipe_WithGapStretchAndCut_ExecutesValidFfmpegOutput()
    {
        ToolEnvironmentInfo env = await ToolLocator.ProbeEnvironmentAsync();
        Assert.True(env.IsReady, "ffmpeg and ffprobe must be available on PATH.");

        string tempRoot = Path.Combine(Path.GetTempPath(), "AutoDubberTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            string primaryPath = Path.Combine(tempRoot, "main.mkv");
            string dubPath = Path.Combine(tempRoot, "dub.mkv");
            string sbsOut = Path.Combine(tempRoot, "preview_sbs.mkv");
            string wipeOut = Path.Combine(tempRoot, "preview_wipe.mkv");

            await RunFfmpegAsync(env.FfmpegPath!, [
                "-y",
                "-f", "lavfi", "-i", "testsrc=size=320x240:rate=24:duration=4",
                "-f", "lavfi", "-i", "sine=frequency=440:duration=4",
                "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac",
                primaryPath
            ]);

            await RunFfmpegAsync(env.FfmpegPath!, [
                "-y",
                "-f", "lavfi", "-i", "smptebars=size=320x240:rate=25:duration=4",
                "-f", "lavfi", "-i", "sine=frequency=660:duration=4",
                "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac",
                dubPath
            ]);

            var inspector = new FFprobeInspector(env.FfprobePath);
            MediaSource primary = await inspector.InspectAsync(primaryPath, isPrimary: true);
            MediaSource dub = await inspector.InspectAsync(dubPath, isPrimary: false);

            var project = new DubProject();
            project.SetPrimarySource(primary);
            project.AddAdditionalSource(dub, new SyncSettings(
                OffsetMs: 500, // 0..0.5s slate gap
                StretchFactor: 1.04,
                CutPoints: [new SyncCutPoint(MasterStartMs: 2000, OffsetMs: 900)], // cut jump gap
                FillGapsWithPrimaryAudio: false));

            var compiler = new MediaPipelineCompiler();
            PipelineSpec sbsSpec = compiler.Compile(project, new PipelineCompileOptions(
                WorkingDirectory: tempRoot,
                PreviewSeekTime: TimeSpan.Zero,
                PreviewCompare: new PreviewCompareOptions(
                    VideoMode: PreviewVideoCompareMode.SideBySide,
                    AdditionalSourceIdForVideo: dub.Id)));

            await RunFfmpegAsync(env.FfmpegPath!, ["-y", .. sbsSpec.BuildFfmpegArguments(sbsOut, isMatroskaPipe: false)]);
            MediaSource sbsInspected = await inspector.InspectAsync(sbsOut, isPrimary: true);
            MediaTrack sbsVideo = Assert.Single(sbsInspected.Tracks, t => t.Type == MediaTrackType.Video);
            Assert.Equal(640, sbsVideo.Width);
            Assert.Equal(240, sbsVideo.Height);

            PipelineSpec wipeSpec = compiler.Compile(project, new PipelineCompileOptions(
                WorkingDirectory: tempRoot,
                PreviewSeekTime: TimeSpan.Zero,
                PreviewCompare: new PreviewCompareOptions(
                    VideoMode: PreviewVideoCompareMode.OverlayWipe,
                    AdditionalSourceIdForVideo: dub.Id)));

            await RunFfmpegAsync(env.FfmpegPath!, ["-y", .. wipeSpec.BuildFfmpegArguments(wipeOut, isMatroskaPipe: false)]);
            MediaSource wipeInspected = await inspector.InspectAsync(wipeOut, isPrimary: true);
            MediaTrack wipeVideo = Assert.Single(wipeInspected.Tracks, t => t.Type == MediaTrackType.Video);
            Assert.Equal(320, wipeVideo.Width);
            Assert.Equal(480, wipeVideo.Height);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }
}
