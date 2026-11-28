using AutoDubber.Core.Inspection;
using AutoDubber.Core.Models;
using AutoDubber.Core.Tools;

namespace AutoDubber.Core.Tests;

public sealed class FFprobeInspectorTests
{
    private const string SampleProbeJson = """
        {
          "streams": [
            {
              "index": 0,
              "codec_name": "hevc",
              "codec_long_name": "H.265 / HEVC",
              "profile": "Main 10",
              "codec_type": "video",
              "width": 3840,
              "height": 2160,
              "r_frame_rate": "24000/1001",
              "avg_frame_rate": "24000/1001",
              "disposition": { "default": 1, "forced": 0, "attached_pic": 0 },
              "tags": { "language": "eng", "DURATION": "00:50:23.780000000" }
            },
            {
              "index": 1,
              "codec_name": "eac3",
              "codec_type": "audio",
              "sample_rate": "48000",
              "channels": 6,
              "channel_layout": "5.1(side)",
              "bit_rate": "640000",
              "r_frame_rate": "0/0",
              "avg_frame_rate": "0/0",
              "disposition": { "default": 1, "dub": 0 },
              "tags": { "language": "eng", "title": "English 5.1" }
            },
            {
              "index": 2,
              "codec_name": "aac",
              "codec_type": "audio",
              "sample_rate": 48000,
              "channels": 2,
              "disposition": { "default": 0, "comment": 1 },
              "tags": { "LANGUAGE": "ger", "title": "Commentary", "BPS": "192000" }
            },
            {
              "index": 3,
              "codec_name": "subrip",
              "codec_type": "subtitle",
              "disposition": { "default": 0, "forced": 1 },
              "tags": { "language": "ger", "title": "German Forced" }
            }
          ],
          "chapters": [
            {
              "id": 100,
              "start_time": "0.000000",
              "end_time": "65.500000",
              "tags": { "title": "Intro" }
            }
          ],
          "format": {
            "format_name": "matroska,webm",
            "duration": "3023.780000",
            "size": "14137811361",
            "bit_rate": "37404338"
          }
        }
        """;

    [Fact]
    public void ParseJson_ParsesStreamsChaptersAndTypeIndices()
    {
        MediaSource source = FFprobeInspector.ParseJson(SampleProbeJson, "C:/media/sample.mkv", isPrimary: true);

        Assert.True(source.IsPrimary);
        Assert.Equal("matroska,webm", source.FormatName);
        Assert.Equal(3023.78, source.Duration?.TotalSeconds ?? 0, precision: 3);
        Assert.Equal(14137811361L, source.FileSizeBytes);
        Assert.Equal(4, source.Tracks.Count);

        MediaTrack video = source.Tracks[0];
        Assert.Equal(MediaTrackType.Video, video.Type);
        Assert.Equal(0, video.TypeStreamIndex);
        Assert.Equal(3840, video.Width);
        Assert.Equal(2160, video.Height);
        Assert.NotNull(video.FrameRate);
        Assert.Equal(24000.0 / 1001.0, video.FrameRate!.Value, precision: 6);
        Assert.Equal(TimeSpan.Parse("00:50:23.7800000"), video.Duration);

        MediaTrack audio1 = source.Tracks[1];
        Assert.Equal(MediaTrackType.Audio, audio1.Type);
        Assert.Equal(0, audio1.TypeStreamIndex);
        Assert.Equal(48000, audio1.SampleRate);
        Assert.Equal(6, audio1.Channels);
        Assert.Equal(640000, audio1.BitRate);
        Assert.Null(audio1.FrameRate);

        MediaTrack audio2 = source.Tracks[2];
        Assert.Equal(1, audio2.TypeStreamIndex);
        Assert.Equal("ger", audio2.Language);
        Assert.Equal(192000, audio2.BitRate);
        Assert.True(audio2.Disposition.IsCommentary);

        MediaTrack sub = source.Tracks[3];
        Assert.Equal(0, sub.TypeStreamIndex);
        Assert.True(sub.IsTextSubtitle);
        Assert.True(sub.Disposition.IsForced);

        MediaChapter chapter = Assert.Single(source.Chapters);
        Assert.Equal(100, chapter.Id);
        Assert.Equal("Intro", chapter.Title);
        Assert.Equal(65.5, chapter.EndTime.TotalSeconds, precision: 3);
    }

    [Fact]
    public void DubProject_AssignsPrimaryAndAdditionalTracksAndResolvesSync()
    {
        MediaSource primary = FFprobeInspector.ParseJson(SampleProbeJson, "main.mkv", isPrimary: true);
        MediaSource additional = FFprobeInspector.ParseJson(SampleProbeJson, "german.mkv", isPrimary: false);

        var project = new DubProject();
        project.SetPrimarySource(primary);
        var addEntry = project.AddAdditionalSource(
            additional,
            new SyncSettings(OffsetMs: 250, StretchFactor: 1.0427));

        // Primary adds all 4 tracks (1 video, 2 audio, 1 sub); additional adds non-video (2 audio, 1 sub) = 7
        Assert.Equal(7, project.OutputTracks.Count);
        Assert.Equal(1, project.OutputTracks.Count(t => project.ResolveTrack(t)?.Track.Type == MediaTrackType.Video));

        OutputTrackConfig primaryAudio = project.OutputTracks.First(t => t.SourceId == primary.Id && t.SourceStreamIndex == 1);
        Assert.True(project.GetEffectiveSync(primaryAudio).IsIdentity);

        OutputTrackConfig additionalAudio = project.OutputTracks.First(t => t.SourceId == addEntry.Source.Id && t.SourceStreamIndex == 1);
        Assert.Equal(250, project.GetEffectiveSync(additionalAudio).OffsetMs);

        additionalAudio.SyncOverride = new SyncSettings(OffsetMs: -120, StretchFactor: 1.0);
        Assert.Equal(-120, project.GetEffectiveSync(additionalAudio).OffsetMs);
    }

    [Fact]
    public async Task ToolLocator_And_RealSampleInspection_WorkIfSampleMediaPresent()
    {
        ToolEnvironmentInfo env = await ToolLocator.ProbeEnvironmentAsync();
        Assert.True(env.IsReady, "Expected ffmpeg and ffprobe to be available on PATH.");
        Assert.False(string.IsNullOrWhiteSpace(env.FfmpegVersion));
        Assert.False(string.IsNullOrWhiteSpace(env.FfprobeVersion));

        string? repoRoot = FindRepoRoot();
        if (repoRoot is null)
        {
            return;
        }

        string filesDir = Path.Combine(repoRoot, "files");
        if (!Directory.Exists(filesDir))
        {
            return;
        }

        string? sampleFile = Directory.EnumerateFiles(filesDir, "*.mkv", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

        if (sampleFile is null)
        {
            return;
        }

        var inspector = new FFprobeInspector(env.FfprobePath);
        MediaSource inspected = await inspector.InspectAsync(sampleFile, isPrimary: true);

        Assert.NotEmpty(inspected.Tracks);
        Assert.Contains(inspected.Tracks, t => t.Type == MediaTrackType.Video);
        Assert.Contains(inspected.Tracks, t => t.Type == MediaTrackType.Audio);
        Assert.NotNull(inspected.Duration);
    }

    [Fact]
    public void ToolLocator_FindsExecutableNextToAppBaseDirectory_AndResolvesManagedDir()
    {
        string managedDir = ToolLocator.GetManagedToolsDirectory();
        Assert.False(string.IsNullOrWhiteSpace(managedDir));
        Assert.Contains("AutoDubber", managedDir);

        string dummyName = $"autodubber_probe_test_{Guid.NewGuid():N}";
        string ext = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
        string tempBin = Path.Combine(AppContext.BaseDirectory, dummyName + ext);
        try
        {
            File.WriteAllText(tempBin, "stub");
            string? resolved = ToolLocator.FindExecutable(dummyName);
            Assert.NotNull(resolved);
            Assert.Equal(Path.GetFullPath(tempBin), Path.GetFullPath(resolved!));
        }
        finally
        {
            if (File.Exists(tempBin)) File.Delete(tempBin);
        }
    }

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AutoDubber.slnx")) ||
                File.Exists(Path.Combine(dir.FullName, "AutoDubber.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        return null;
    }
}
