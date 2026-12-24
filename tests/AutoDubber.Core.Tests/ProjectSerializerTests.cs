using AutoDubber.Core.Inspection;
using AutoDubber.Core.Models;
using AutoDubber.Core.Pipeline;
using AutoDubber.Core.Serialization;

namespace AutoDubber.Core.Tests;

public sealed class ProjectSerializerTests
{
    private const string ProbeTemplate = """
        {
          "streams": [
            { "index": 0, "codec_name": "hevc", "codec_type": "video", "width": 1920, "height": 1080, "avg_frame_rate": "24000/1001" },
            { "index": 1, "codec_name": "eac3", "codec_type": "audio", "sample_rate": "48000", "channels": 6, "disposition": { "default": 1 }, "tags": { "language": "eng", "title": "English" } },
            { "index": 2, "codec_name": "subrip", "codec_type": "subtitle", "tags": { "language": "deu", "title": "German" } }
          ],
          "chapters": [],
          "format": { "format_name": "matroska,webm", "duration": "1200.0" }
        }
        """;

    [Fact]
    public void SerializeAndDeserialize_PreservesSourcesTrackOrderFlagsAndSyncSettings()
    {
        MediaSource primary = FFprobeInspector.ParseJson(ProbeTemplate, "C:/videos/main.mkv", isPrimary: true);
        MediaSource additional = FFprobeInspector.ParseJson(ProbeTemplate, "C:/videos/de.mkv", isPrimary: false);

        var project = new DubProject();
        project.SetPrimarySource(primary);
        project.AddAdditionalSource(additional, new SyncSettings(OffsetMs: -350, StretchFactor: 1.0427, StretchMode.PreservePitch));

        // Move German audio above English audio and customize metadata
        OutputTrackConfig deAudio = project.OutputTracks.Single(t => t.SourceId == additional.Id && t.SourceStreamIndex == 1);
        deAudio.OutputLanguage = "ger";
        deAudio.OutputTitle = "Deutsch Custom";
        deAudio.IsDefault = true;
        deAudio.VolumePercent = 125.0;
        Assert.True(project.MoveOutputTrack(deAudio.Id, -2));

        var audioOptions = new AudioExportOptions("eac3", 640);
        string json = ProjectSerializer.Serialize(project, audioOptions, copyChapters: false, lastOutputPath: "C:/videos/out.mkv");

        (DubProject restored, AudioExportOptions restoredAudio, bool copyChapters, string? outPath) = ProjectSerializer.Deserialize(json);

        Assert.NotNull(restored.PrimarySource);
        Assert.Equal("C:/videos/main.mkv", restored.PrimarySource!.FilePath);
        Assert.Single(restored.AdditionalSources);
        Assert.Equal(-350, restored.AdditionalSources[0].Sync.OffsetMs);
        Assert.Equal(StretchMode.PreservePitch, restored.AdditionalSources[0].Sync.StretchMode);

        // Verify CutPoints round-trip cleanly too
        var syncWithCuts = new SyncSettings(
            OffsetMs: 8200,
            StretchFactor: 1.0427,
            StretchMode: StretchMode.PreservePitch,
            CutPoints: [new SyncCutPoint(760_000, 8980), new SyncCutPoint(1_200_000, 9400)]);
        project.AdditionalSources[0].Sync = syncWithCuts;
        string jsonCuts = ProjectSerializer.Serialize(project, audioOptions, copyChapters: false, lastOutputPath: null);
        (DubProject restoredCuts, _, _, _) = ProjectSerializer.Deserialize(jsonCuts);
        IReadOnlyList<SyncCutPoint>? cuts = restoredCuts.AdditionalSources[0].Sync.CutPoints;
        Assert.NotNull(cuts);
        Assert.Equal(2, cuts!.Count);
        Assert.Equal(760_000, cuts[0].MasterStartMs);
        Assert.Equal(8980, cuts[0].OffsetMs);
        Assert.Equal(1_200_000, cuts[1].MasterStartMs);
        Assert.Equal(9400, cuts[1].OffsetMs);

        Assert.Equal("eac3", restoredAudio.Codec);
        Assert.Equal(640, restoredAudio.BitrateKbps);
        Assert.False(copyChapters);
        Assert.Equal("C:/videos/out.mkv", outPath);

        OutputTrackConfig restoredDeAudio = restored.OutputTracks.Single(t => t.Id == deAudio.Id);
        Assert.Equal("Deutsch Custom", restoredDeAudio.OutputTitle);
        Assert.Equal("ger", restoredDeAudio.OutputLanguage);
        Assert.True(restoredDeAudio.IsDefault);
        Assert.Equal(125.0, restoredDeAudio.VolumePercent);
        Assert.Equal(deAudio.Order, restoredDeAudio.Order);
    }

    [Fact]
    public void RemoveAdditionalSource_RemovesTracksAndNormalizesOrder()
    {
        MediaSource primary = FFprobeInspector.ParseJson(ProbeTemplate, "main.mkv", isPrimary: true);
        MediaSource additional = FFprobeInspector.ParseJson(ProbeTemplate, "de.mkv", isPrimary: false);

        var project = new DubProject();
        project.SetPrimarySource(primary);
        project.AddAdditionalSource(additional);

        Assert.Equal(5, project.OutputTracks.Count);
        Assert.True(project.RemoveAdditionalSource(additional.Id));
        Assert.Empty(project.AdditionalSources);
        Assert.Equal(3, project.OutputTracks.Count);
        Assert.Equal([0, 1, 2], project.OutputTracks.Select(t => t.Order).ToArray());
    }

    [Fact]
    public void FindMissingMediaFiles_And_RemoveMissingAdditionalSources_DetectsAndPrunesMissingPaths()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"autodubber_missing_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            string existingPrim = Path.Combine(tempDir, "main.mkv");
            string existingAdd = Path.Combine(tempDir, "de_ok.mkv");
            string missingAdd = Path.Combine(tempDir, "de_deleted.mkv");

            File.WriteAllText(existingPrim, "x");
            File.WriteAllText(existingAdd, "y");

            MediaSource primSrc = FFprobeInspector.ParseJson(ProbeTemplate, existingPrim, isPrimary: true);
            MediaSource okAddSrc = FFprobeInspector.ParseJson(ProbeTemplate, existingAdd, isPrimary: false);
            MediaSource badAddSrc = FFprobeInspector.ParseJson(ProbeTemplate, missingAdd, isPrimary: false);

            var project = new DubProject();
            project.SetPrimarySource(primSrc);
            project.AddAdditionalSource(okAddSrc);
            project.AddAdditionalSource(badAddSrc);

            IReadOnlyList<string> missing = ProjectSerializer.FindMissingMediaFiles(project);
            Assert.Single(missing);
            Assert.Equal(missingAdd, missing[0]);

            int removed = ProjectSerializer.RemoveMissingAdditionalSources(project);
            Assert.Equal(1, removed);
            Assert.Empty(ProjectSerializer.FindMissingMediaFiles(project));
            Assert.Single(project.AdditionalSources);
            Assert.Equal(existingAdd, project.AdditionalSources[0].Source.FilePath);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
