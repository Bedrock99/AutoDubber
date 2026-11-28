using System.Diagnostics;
using AutoDubber.Core.Batch;
using AutoDubber.Core.Inspection;
using AutoDubber.Core.Models;
using AutoDubber.Core.Pipeline;
using AutoDubber.Core.Sync;
using AutoDubber.Core.Tools;

namespace AutoDubber.Core.Tests;

public sealed class BatchWorkflowTests
{
    [Fact]
    public void ExtractEpisodeKey_ParsesStandardAltAndLeadingNumbers()
    {
        Assert.Equal("S01E01", EpisodeMatcher.ExtractEpisodeKey("Sample.Series.S01E01.Pilot"));
        Assert.Equal("S08E05", EpisodeMatcher.ExtractEpisodeKey("Formula.1.S08E05.2160p"));
        Assert.Equal("S02E14", EpisodeMatcher.ExtractEpisodeKey("Show.2x14.HDTV"));
        Assert.Equal("E03", EpisodeMatcher.ExtractEpisodeKey("03 The Picture"));
    }

    [Fact]
    public void SceneReleaseNamer_BuildsStandardGermanAndDualLanguageFilenames()
    {
        // Case 1: German-only WEB-DL h264 SD -> Mystery.Tales.S01E01.GERMAN.WEB-DL.x264-AutoDubber.mkv
        var xPrim = CreateMockSource(true, 1) with
        {
            FilePath = @"D:\Serien\Mystery Tales\Mystery.Tales.S01E01.WEB-DL.mkv",
            Tracks = [
                new MediaTrack(0, 0, MediaTrackType.Video, "h264", null, null, "eng", null, 720, 540, "25/1", 25, null, null, null, null, null, new TrackDisposition(IsDefault: true))
            ]
        };
        var xDub = CreateMockSource(false, 2) with { FilePath = @"D:\Serien\Mystery.Tales.S01E01.German.avi" };
        var xProj = new DubProject();
        xProj.SetPrimarySource(xPrim);
        xProj.AddAdditionalSource(xDub);
        xProj.OutputTracks.Single(t => t.SourceId == xDub.Id).OutputLanguage = "deu";

        string singleLangName = SceneReleaseNamer.BuildSceneFileName(xPrim.FilePath, [xDub.FilePath], xPrim, xProj);
        Assert.Equal("Mystery.Tales.S01E01.GERMAN.WEB-DL.x264-AutoDubber.mkv", singleLangName);

        // Case 2: 2160p HEVC Master + German + English -> GERMAN.DL.2160p.WEB-DL.x265-AutoDubber.mkv
        var dtsPrim = CreateMockSource(true, 3) with
        {
            FilePath = @"D:\Drive\Racing.Docs.S08E01.New.Kids.2160p.ATVP.WEB-DL.HEVC-GRP.mkv",
            Tracks = [
                new MediaTrack(0, 0, MediaTrackType.Video, "hevc", null, null, "eng", null, 3840, 2160, "24000/1001", 23.976, null, null, null, null, null, new TrackDisposition(IsDefault: true)),
                new MediaTrack(1, 0, MediaTrackType.Audio, "eac3", null, null, "eng", "English", null, null, null, null, 48000, 6, "5.1", null, null, new TrackDisposition(IsDefault: true))
            ]
        };
        var dtsDub = CreateMockSource(false, 4);
        var dtsProj = new DubProject();
        dtsProj.SetPrimarySource(dtsPrim);
        dtsProj.AddAdditionalSource(dtsDub);
        dtsProj.OutputTracks.Single(t => t.SourceId == dtsDub.Id).OutputLanguage = "deu";

        string dlName = SceneReleaseNamer.BuildSceneFileName(dtsPrim.FilePath, [dtsDub.FilePath], dtsPrim, dtsProj);
        Assert.Equal("Racing.Docs.S08E01.GERMAN.DL.2160p.WEB-DL.x265-AutoDubber.mkv", dlName);

        // Case 3: Short numbered primary filename ("01 Pilot.mkv") paired with named German dub
        var uPrim = CreateMockSource(true, 5) with
        {
            FilePath = @"D:\files\Sample.Series\s01e01\01 Pilot.mkv",
            Tracks = [
                new MediaTrack(0, 0, MediaTrackType.Video, "h264", null, null, "eng", null, 622, 472, "2997/100", 29.97, null, null, null, null, null, new TrackDisposition(IsDefault: true))
            ]
        };
        string Sample.SeriesName = SceneReleaseNamer.BuildSceneFileName(
            uPrim.FilePath,
            [@"D:\files\Sample.Series\s01e01\Sample.Series.S01E01.German.avi"],
            uPrim);
        Assert.Equal("Sample.Series.S01E01.GERMAN.DL.x264-AutoDubber.mkv", Sample.SeriesName);
    }

    [Fact]
    public async Task PairTwoDirectoriesAndApplyTrackRules_MatchesEpisodesAndMapsMetadata()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"autodubber_batch_rules_{Guid.NewGuid():N}");
        string primDir = Path.Combine(tempRoot, "master");
        string dubDir = Path.Combine(tempRoot, "dub");
        Directory.CreateDirectory(primDir);
        Directory.CreateDirectory(dubDir);

        try
        {
            await File.WriteAllTextAsync(Path.Combine(primDir, "Show.S01E01.2160p.mkv"), "");
            await File.WriteAllTextAsync(Path.Combine(primDir, "Show.S01E02.2160p.mkv"), "");
            await File.WriteAllTextAsync(Path.Combine(dubDir, "Show.S01E02.GERMAN.avi"), "");
            await File.WriteAllTextAsync(Path.Combine(dubDir, "Show.S01E01.GERMAN.avi"), "");

            IReadOnlyList<BatchQueueItem> pairs = await EpisodeMatcher.PairTwoDirectoriesAsync(primDir, dubDir);
            Assert.Equal(2, pairs.Count);
            Assert.Equal("S01E01", pairs[0].DisplayName);
            Assert.EndsWith("Show.S01E01.GERMAN.avi", pairs[0].AdditionalFilePaths[0]);
            Assert.Equal("S01E02", pairs[1].DisplayName);
            Assert.EndsWith("Show.S01E02.GERMAN.avi", pairs[1].AdditionalFilePaths[0]);

            // Template rule test
            var ep1Prim = CreateMockSource(true, 1);
            var ep1Dub = CreateMockSource(false, 2);
            var templateProject = new DubProject();
            templateProject.SetPrimarySource(ep1Prim);
            templateProject.AddAdditionalSource(ep1Dub);

            // Customize template: disable primary audio, rename dub audio to "Deutsch Batch" + Default
            OutputTrackConfig ep1PrimAudio = templateProject.OutputTracks.Single(t => t.SourceId == ep1Prim.Id && t.SourceStreamIndex == 1);
            ep1PrimAudio.IsEnabled = false;
            ep1PrimAudio.IsDefault = false;

            OutputTrackConfig ep1DubAudio = templateProject.OutputTracks.Single(t => t.SourceId == ep1Dub.Id && t.SourceStreamIndex == 0);
            ep1DubAudio.OutputTitle = "Deutsch Batch";
            ep1DubAudio.OutputLanguage = "deu";
            ep1DubAudio.IsDefault = true;

            IReadOnlyList<BatchTrackRule> rules = EpisodeMatcher.ExtractTrackRules(templateProject);

            // Apply to Episode 2
            var ep2Prim = CreateMockSource(true, 10);
            var ep2Dub = CreateMockSource(false, 20);
            var ep2Project = new DubProject();
            ep2Project.SetPrimarySource(ep2Prim);
            ep2Project.AddAdditionalSource(ep2Dub);

            EpisodeMatcher.ApplyTrackRules(ep2Project, rules);

            OutputTrackConfig ep2PrimAudio = ep2Project.OutputTracks.Single(t => t.SourceId == ep2Prim.Id && t.SourceStreamIndex == 1);
            OutputTrackConfig ep2DubAudio = ep2Project.OutputTracks.Single(t => t.SourceId == ep2Dub.Id && t.SourceStreamIndex == 0);

            Assert.False(ep2PrimAudio.IsEnabled);
            Assert.Equal("Deutsch Batch", ep2DubAudio.OutputTitle);
            Assert.Equal("deu", ep2DubAudio.OutputLanguage);
            Assert.True(ep2DubAudio.IsDefault);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void ApplyTrackRules_DisablesUnmatchedExtraTracks_AndPreservesRuleOrder()
    {
        var ep1Prim = CreateMockSource(true, 1);
        var ep1Dub = CreateMockSource(false, 2);
        var templateProject = new DubProject();
        templateProject.SetPrimarySource(ep1Prim);
        templateProject.AddAdditionalSource(ep1Dub);

        IReadOnlyList<BatchTrackRule> rules = EpisodeMatcher.ExtractTrackRules(templateProject);

        // Episode 2 has an extra enabled subtitle stream on Primary that did not exist in Episode 1
        var ep2Prim = CreateMockSource(true, 10) with
        {
            Tracks = [
                .. CreateMockSource(true, 10).Tracks,
                new MediaTrack(2, 0, MediaTrackType.Subtitle, "subrip", null, null, "eng", "English Sub", null, null, null, null, null, null, null, null, null, new TrackDisposition(IsDefault: true))
            ]
        };
        var ep2Dub = CreateMockSource(false, 20);
        var ep2Project = new DubProject();
        ep2Project.SetPrimarySource(ep2Prim);
        ep2Project.AddAdditionalSource(ep2Dub);

        EpisodeMatcher.ApplyTrackRules(ep2Project, rules);

        OutputTrackConfig extraSub = ep2Project.OutputTracks.Single(t => t.SourceId == ep2Prim.Id && t.SourceStreamIndex == 2);
        Assert.False(extraSub.IsEnabled);
        Assert.False(extraSub.IsDefault);
    }

    [Fact]
    public async Task SelectPrimaryFileAsync_PrefersMkvH264Master_OverSlightlyLargerGermanXvidAvi()
    {
        ToolEnvironmentInfo env = await ToolLocator.ProbeEnvironmentAsync();
        if (!env.IsReady)
        {
            return;
        }

        string tempRoot = Path.Combine(Path.GetTempPath(), $"autodubber_batch_pri_{Guid.NewGuid():N}");
        string epDir = Path.Combine(tempRoot, "s01e02");
        Directory.CreateDirectory(epDir);

        try
        {
            string masterMkv = Path.Combine(epDir, "02 The Secret.mkv");
            string germanAvi = Path.Combine(epDir, "Show.S01E02.German.dTV.XviD-GRP.avi");

            await RunFfmpegAsync(env.FfmpegPath!, [
                "-y", "-f", "lavfi", "-i", "testsrc=size=632x472:rate=24:duration=1",
                "-f", "lavfi", "-i", "sine=frequency=440:duration=1",
                "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", masterMkv
            ]);

            await RunFfmpegAsync(env.FfmpegPath!, [
                "-y", "-f", "lavfi", "-i", "testsrc=size=640x480:rate=25:duration=1",
                "-f", "lavfi", "-i", "sine=frequency=660:duration=1",
                "-c:v", "mpeg4", "-c:a", "mp3", germanAvi
            ]);

            IReadOnlyList<BatchQueueItem> queue = await EpisodeMatcher.ScanSeasonDirectoryAsync(tempRoot);
            Assert.Single(queue);
            Assert.Equal(masterMkv, queue[0].PrimaryFilePath);

            // Also verify PipelineSpec emits -fflags +genpts for legacy .avi inputs
            var compiler = new MediaPipelineCompiler();
            var project = new DubProject();
            project.SetPrimarySource(CreateMockSource(true, 1) with { FilePath = germanAvi });
            PipelineSpec spec = compiler.Compile(project, new PipelineCompileOptions(tempRoot));
            IReadOnlyList<string> args = spec.BuildFfmpegArguments(Path.Combine(tempRoot, "out.mkv"));
            int genIdx = args.ToList().IndexOf("+genpts");
            Assert.True(genIdx > 0 && args[genIdx - 1] == "-fflags");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task BatchQueueRunner_ScansEpisodeSubfoldersAndExportsTwoEpisodesSequentially()
    {
        ToolEnvironmentInfo env = await ToolLocator.ProbeEnvironmentAsync();
        if (!env.IsReady)
        {
            return;
        }

        string tempRoot = Path.Combine(Path.GetTempPath(), $"autodubber_batch_e2e_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            for (int ep = 1; ep <= 2; ep++)
            {
                string epDir = Path.Combine(tempRoot, $"s01e0{ep}");
                Directory.CreateDirectory(epDir);

                string primPath = Path.Combine(epDir, $"Ep.S01E0{ep}.Master.1080p.mkv");
                string dubPath = Path.Combine(epDir, $"Ep.S01E0{ep}.GERMAN.avi");

                await RunFfmpegAsync(env.FfmpegPath!, [
                    "-y",
                    "-f", "lavfi", "-i", "testsrc=size=320x180:rate=24:duration=3",
                    "-f", "lavfi", "-i", "sine=frequency=440:duration=3",
                    "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac",
                    "-metadata:s:a:0", "language=eng",
                    primPath
                ]);

                await RunFfmpegAsync(env.FfmpegPath!, [
                    "-y",
                    "-f", "lavfi", "-i", "testsrc=size=160x90:rate=24:duration=3",
                    "-f", "lavfi", "-i", "sine=frequency=660:duration=3",
                    "-c:v", "mpeg4", "-c:a", "mp3",
                    dubPath
                ]);
            }

            IReadOnlyList<BatchQueueItem> queue = await EpisodeMatcher.ScanSeasonDirectoryAsync(tempRoot);
            Assert.Equal(2, queue.Count);
            Assert.Equal("S01E01", queue[0].DisplayName);
            Assert.Contains("1080p.mkv", queue[0].PrimaryFilePath);
            Assert.Single(queue[0].AdditionalFilePaths);

            var template = new BatchProjectTemplate(
                AudioOptions: new AudioExportOptions("aac", 128),
                CopyChapters: false,
                DefaultSync: new SyncSettings(OffsetMs: 250, StretchFactor: 1.0, FillGapsWithPrimaryAudio: true),
                RunAutoSyncPerEpisode: false,
                AutoSyncOptions: new AutoSyncOptions(AutoSyncPrecision.Standard, VocalSuppressionMode.None),
                PreferExistingEpisodeProject: false,
                SaveEpisodeProjectFile: true,
                TrackRules: [
                    new BatchTrackRule(true, MediaTrackType.Video, 0, true, "und", null, true, false),
                    new BatchTrackRule(true, MediaTrackType.Audio, 0, true, "eng", "English", false, false),
                    new BatchTrackRule(false, MediaTrackType.Audio, 0, true, "deu", "Deutsch", true, false)
                ]);

            var runner = new BatchQueueRunner(env.FfmpegPath, env.FfprobePath);
            (int succeeded, int failed) = await runner.RunAsync(queue, template, exportMkv: true);

            Assert.Equal(2, succeeded);
            Assert.Equal(0, failed);

            var inspector = new FFprobeInspector(env.FfprobePath);
            foreach (BatchQueueItem item in queue)
            {
                Assert.Equal(BatchItemStatus.Completed, item.Status);
                Assert.True(File.Exists(item.OutputMkvPath));
                Assert.NotNull(item.ExistingProjectPath);
                Assert.True(File.Exists(item.ExistingProjectPath));

                MediaSource exported = await inspector.InspectAsync(item.OutputMkvPath, isPrimary: true);
                Assert.Equal(3, exported.Tracks.Count);
                Assert.Contains(exported.Tracks, t => t.Type == MediaTrackType.Audio && t.Language == "deu" && t.Title == "Deutsch");
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static MediaSource CreateMockSource(bool isPrimary, int seed) => new(
        Id: Guid.NewGuid(),
        FilePath: isPrimary ? $"master_{seed}.mkv" : $"dub_{seed}.avi",
        IsPrimary: isPrimary,
        FormatName: "matroska",
        Duration: TimeSpan.FromMinutes(22),
        FileSizeBytes: 1_000_000,
        BitRate: 4_000_000,
        Tracks: isPrimary
            ? [
                new MediaTrack(0, 0, MediaTrackType.Video, "hevc", null, null, "eng", null, 1920, 1080, "24000/1001", 23.976, null, null, null, null, null, new TrackDisposition(IsDefault: true)),
                new MediaTrack(1, 0, MediaTrackType.Audio, "aac", null, null, "eng", "English", null, null, null, null, 48000, 2, "stereo", null, null, new TrackDisposition(IsDefault: true))
              ]
            : [
                new MediaTrack(0, 0, MediaTrackType.Audio, "mp3", null, null, "ger", "German", null, null, null, null, 48000, 2, "stereo", null, null, new TrackDisposition())
              ],
        Chapters: []);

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
        foreach (string a in args) process.StartInfo.ArgumentList.Add(a);
        Assert.True(process.Start());
        string stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, $"ffmpeg failed: {stderr}");
    }
}
