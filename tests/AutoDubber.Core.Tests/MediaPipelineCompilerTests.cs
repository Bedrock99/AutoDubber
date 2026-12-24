using AutoDubber.Core.Models;
using AutoDubber.Core.Pipeline;
using AutoDubber.Core.Sync;

namespace AutoDubber.Core.Tests;

public sealed class MediaPipelineCompilerTests
{
    private static MediaSource CreateMockSource(Guid id, string path, bool isPrimary, params MediaTrack[] tracks) =>
        new(
            Id: id,
            FilePath: path,
            IsPrimary: isPrimary,
            FormatName: "matroska,webm",
            Duration: TimeSpan.FromMinutes(45),
            FileSizeBytes: 1_000_000,
            BitRate: 5_000_000,
            Tracks: tracks,
            Chapters: isPrimary ? [new MediaChapter(1, TimeSpan.Zero, TimeSpan.FromMinutes(1), "Intro")] : []);

    private static MediaTrack VideoTrack(int index = 0) => new(
        StreamIndex: index, TypeStreamIndex: 0, Type: MediaTrackType.Video, CodecName: "hevc",
        CodecLongName: null, Profile: null, Language: "eng", Title: null,
        Width: 3840, Height: 2160, FrameRateRaw: "24000/1001", FrameRate: SyncMath.NtscFilmFps,
        SampleRate: null, Channels: null, ChannelLayout: null, BitRate: null,
        Duration: TimeSpan.FromMinutes(45), Disposition: new TrackDisposition(IsDefault: true));

    private static MediaTrack AudioTrack(int index, string lang, int sampleRate = 48000, bool isDefault = false) => new(
        StreamIndex: index, TypeStreamIndex: 0, Type: MediaTrackType.Audio, CodecName: "eac3",
        CodecLongName: null, Profile: null, Language: lang, Title: lang.ToUpperInvariant(),
        Width: null, Height: null, FrameRateRaw: null, FrameRate: null,
        SampleRate: sampleRate, Channels: 6, ChannelLayout: "5.1(side)", BitRate: 640000,
        Duration: TimeSpan.FromMinutes(45), Disposition: new TrackDisposition(IsDefault: isDefault));

    private static MediaTrack SubTrack(int index, string codec, string lang, bool isForced = false) => new(
        StreamIndex: index, TypeStreamIndex: 0, Type: MediaTrackType.Subtitle, CodecName: codec,
        CodecLongName: null, Profile: null, Language: lang, Title: null,
        Width: null, Height: null, FrameRateRaw: null, FrameRate: null,
        SampleRate: null, Channels: null, ChannelLayout: null, BitRate: null,
        Duration: TimeSpan.FromMinutes(45), Disposition: new TrackDisposition(IsForced: isForced));

    [Fact]
    public void Compile_PositiveOffsetOnly_UsesLosslessItsoffsetAndClearsUncheckedDefaultFlag()
    {
        MediaSource primary = CreateMockSource(Guid.NewGuid(), "main.mkv", true, VideoTrack(0), AudioTrack(1, "eng", isDefault: true));
        MediaSource additional = CreateMockSource(Guid.NewGuid(), "de.mkv", false, AudioTrack(0, "ger", isDefault: true));

        var project = new DubProject();
        project.SetPrimarySource(primary);
        project.AddAdditionalSource(additional, new SyncSettings(OffsetMs: 1250, StretchFactor: 1.0));

        // Ensure German audio is NOT default
        OutputTrackConfig deAudio = project.OutputTracks.Last();
        deAudio.IsDefault = false;

        var compiler = new MediaPipelineCompiler();
        PipelineSpec spec = compiler.Compile(project, new PipelineCompileOptions("C:/tmp/work"));

        Assert.Null(spec.FilterComplex);
        Assert.Equal(2, spec.Inputs.Count);
        Assert.Equal(1.25, spec.Inputs[1].InputTimestampOffset?.TotalSeconds ?? 0, precision: 3);
        Assert.Null(spec.Inputs[1].SeekBeforeInput);

        IReadOnlyList<string> args = spec.BuildFfmpegArguments("out.mkv");
        Assert.Contains("-c:v:0", args);
        Assert.Contains("-c:a:0", args);
        Assert.Contains("-c:a:1", args);

        // Explicitly reset inherited default disposition on audio track 1
        int dispIdx = args.ToList().IndexOf("-disposition:a:1");
        Assert.True(dispIdx >= 0);
        Assert.Equal("0", args[dispIdx + 1]);
    }

    [Fact]
    public void Compile_NegativeOffsetOnly_UsesPreInputSeekForLosslessPrefixTrim()
    {
        MediaSource primary = CreateMockSource(Guid.NewGuid(), "main.mkv", true, VideoTrack(0));
        MediaSource additional = CreateMockSource(Guid.NewGuid(), "de.mkv", false, AudioTrack(0, "ger"));

        var project = new DubProject();
        project.SetPrimarySource(primary);
        project.AddAdditionalSource(additional, new SyncSettings(OffsetMs: -2500, StretchFactor: 1.0));

        var compiler = new MediaPipelineCompiler();
        PipelineSpec spec = compiler.Compile(project, new PipelineCompileOptions("C:/tmp/work"));

        Assert.Null(spec.FilterComplex);
        Assert.Equal(2, spec.Inputs.Count);
        Assert.Equal(2.5, spec.Inputs[1].SeekBeforeInput?.TotalSeconds ?? 0, precision: 3);
        Assert.Null(spec.Inputs[1].InputTimestampOffset);
    }

    [Fact]
    public void Compile_AudioStretch_SpeedAndPitch_UsesAsetrateAndAresampleWithAdelay()
    {
        MediaSource primary = CreateMockSource(Guid.NewGuid(), "main.mkv", true, VideoTrack(0));
        MediaSource additional = CreateMockSource(Guid.NewGuid(), "de.mkv", false, AudioTrack(1, "ger", sampleRate: 48000));

        var project = new DubProject();
        project.SetPrimarySource(primary);
        project.AddAdditionalSource(additional, new SyncSettings(
            OffsetMs: 400,
            StretchFactor: SyncMath.Pal25ToNtsc23976Factor,
            StretchMode: StretchMode.SpeedAndPitch));

        var compiler = new MediaPipelineCompiler();
        PipelineSpec spec = compiler.Compile(project, new PipelineCompileOptions(
            WorkingDirectory: "C:/tmp/work",
            AudioOptions: new AudioExportOptions(Codec: "ac3", BitrateKbps: 640)));

        Assert.NotNull(spec.FilterComplex);
        Assert.Contains("asetrate=46033.966034,aresample=48000", spec.FilterComplex);
        Assert.Contains("adelay=delays=400:all=1", spec.FilterComplex);

        IReadOnlyList<string> args = spec.BuildFfmpegArguments("out.mkv");
        Assert.Contains("ac3", args);
        Assert.Contains("640k", args);
    }

    [Fact]
    public void Compile_AudioStretch_PreservePitch_UsesRubberbandOrChainedAtempoFallback()
    {
        MediaSource primary = CreateMockSource(Guid.NewGuid(), "main.mkv", true, VideoTrack(0));
        MediaSource additional = CreateMockSource(Guid.NewGuid(), "de.mkv", false, AudioTrack(0, "ger"));

        var project = new DubProject();
        project.SetPrimarySource(primary);
        project.AddAdditionalSource(additional, new SyncSettings(
            OffsetMs: 0,
            StretchFactor: 2.5, // tempo = 0.4 -> requires chained atempo=0.5,atempo=0.8 when no rubberband
            StretchMode: StretchMode.PreservePitch));

        var compiler = new MediaPipelineCompiler();

        PipelineSpec withRubberband = compiler.Compile(project, new PipelineCompileOptions("C:/tmp/work", HasRubberband: true));
        Assert.Contains("rubberband=tempo=0.4", withRubberband.FilterComplex);

        PipelineSpec withoutRubberband = compiler.Compile(project, new PipelineCompileOptions("C:/tmp/work", HasRubberband: false));
        Assert.Contains("atempo=0.5,atempo=0.8", withoutRubberband.FilterComplex);
    }

    [Fact]
    public void CompileForPreview_ComputesPerInputSeekAndPipeMatroskaArgs()
    {
        MediaSource primary = CreateMockSource(Guid.NewGuid(), "main.mkv", true, VideoTrack(0), AudioTrack(1, "eng"));
        MediaSource additional = CreateMockSource(
            Guid.NewGuid(),
            "de.mkv",
            false,
            AudioTrack(0, "ger"),
            SubTrack(1, "subrip", "ger", isForced: true));

        var project = new DubProject();
        project.SetPrimarySource(primary);
        project.AddAdditionalSource(additional, new SyncSettings(OffsetMs: 2000, StretchFactor: 1.05));

        // Disable primary audio to verify only enabled tracks enter the pipeline
        project.OutputTracks[1].IsEnabled = false;

        var compiler = new MediaPipelineCompiler();
        PipelineSpec previewSpec = compiler.Compile(project, new PipelineCompileOptions(
            WorkingDirectory: "C:/tmp/work",
            PreviewSeekTime: TimeSpan.FromSeconds(107)));

        Assert.True(previewSpec.IsPreview);
        Assert.Equal(2, previewSpec.OutputStreams.Count(s => s.SourceTrack.Type != MediaTrackType.Video)); // DE audio + DE sub

        // Master sought to 107s
        Assert.Equal(107.0, previewSpec.Inputs[0].SeekBeforeInput?.TotalSeconds ?? 0, precision: 3);

        // DE audio sought to (107 - 2) / 1.05 = 100.0s
        Assert.Equal(100.0, previewSpec.Inputs[1].SeekBeforeInput?.TotalSeconds ?? 0, precision: 3);

        // DE text sub gets prepared on master timeline and sought to 107s
        SubtitlePreparationTask subTask = Assert.Single(previewSpec.SubtitlePreparations);
        Assert.Equal(1, subTask.SourceStreamIndex);
        PipelineInput subInput = previewSpec.Inputs.Single(i => i.FilePath == subTask.OutputPath);
        Assert.Equal(107.0, subInput.SeekBeforeInput?.TotalSeconds ?? 0, precision: 3);

        IReadOnlyList<string> pipeArgs = previewSpec.BuildFfmpegArguments("pipe:1", isMatroskaPipe: true);
        Assert.DoesNotContain("-y", pipeArgs);
        Assert.Equal(["-f", "matroska", "pipe:1"], pipeArgs.TakeLast(3).ToArray());
    }

    [Fact]
    public void Compile_PreviewCompare_ThrowsDuringExportAndBuildsStereoJoinOnlyInPreview()
    {
        MediaSource primary = CreateMockSource(Guid.NewGuid(), "main.mkv", true, VideoTrack(0), AudioTrack(1, "eng", isDefault: true));
        MediaSource additional = CreateMockSource(Guid.NewGuid(), "de.mkv", false, AudioTrack(0, "ger"));

        var project = new DubProject();
        project.SetPrimarySource(primary);
        project.AddAdditionalSource(additional, new SyncSettings(OffsetMs: 300, StretchFactor: 1.04));

        OutputTrackConfig enAudio = project.OutputTracks.Single(t => t.SourceId == primary.Id && t.SourceStreamIndex == 1);
        OutputTrackConfig deAudio = project.OutputTracks.Single(t => t.SourceId == additional.Id && t.SourceStreamIndex == 0);

        var compiler = new MediaPipelineCompiler();
        var compare = new PreviewCompareOptions(enAudio.Id, deAudio.Id);

        // Guard: must NEVER be allowed when PreviewSeekTime is null (export path)
        Assert.Throws<InvalidOperationException>(() =>
            compiler.Compile(project, new PipelineCompileOptions("C:/tmp/work", PreviewSeekTime: null, PreviewCompare: compare)));

        PipelineSpec previewCompareSpec = compiler.Compile(project, new PipelineCompileOptions(
            WorkingDirectory: "C:/tmp/work",
            PreviewSeekTime: TimeSpan.FromSeconds(10),
            PreviewCompare: compare));

        Assert.NotNull(previewCompareSpec.FilterComplex);
        Assert.Contains("join=inputs=2:channel_layout=stereo", previewCompareSpec.FilterComplex);
        Assert.Contains("aformat=sample_rates=48000:channel_layouts=mono", previewCompareSpec.FilterComplex);
        Assert.Contains(previewCompareSpec.OutputStreams, s => s.Config.OutputTitle == "A/B Compare (L=Haupt / R=Zusatz)");
    }

    [Fact]
    public void Compile_WithCutPoints_BuildsAsplitAtrimAdelayConcatFiltergraphForExportAndPreview()
    {
        MediaSource primary = CreateMockSource(Guid.NewGuid(), "main.mkv", true, VideoTrack(0), AudioTrack(1, "eng", isDefault: true));
        MediaSource additional = CreateMockSource(Guid.NewGuid(), "de.mkv", false, AudioTrack(0, "ger"));

        var syncWithCut = new SyncSettings(
            OffsetMs: 500,
            StretchFactor: 1.0,
            CutPoints: [new SyncCutPoint(MasterStartMs: 120_000, OffsetMs: 1250)]); // +750 ms jump at 02:00

        var project = new DubProject();
        project.SetPrimarySource(primary);
        project.AddAdditionalSource(additional, syncWithCut);

        var compiler = new MediaPipelineCompiler();
        PipelineSpec exportSpec = compiler.Compile(project, new PipelineCompileOptions("C:/tmp/work"));

        Assert.NotNull(exportSpec.FilterComplex);
        Assert.Contains("asplit=2", exportSpec.FilterComplex);
        Assert.Contains("atrim=", exportSpec.FilterComplex);
        Assert.Contains("adelay=delays=750:all=1", exportSpec.FilterComplex);
        Assert.Contains("concat=n=2:v=0:a=1", exportSpec.FilterComplex);

        // Preview seeking PAST the cut uses segment 2 only cleanly
        PipelineSpec afterCutPreview = compiler.Compile(project, new PipelineCompileOptions(
            WorkingDirectory: "C:/tmp/work",
            PreviewSeekTime: TimeSpan.FromSeconds(150)));
        Assert.Null(afterCutPreview.FilterComplex);
        Assert.Equal(TimeSpan.FromSeconds(148.75), afterCutPreview.Inputs[1].SeekBeforeInput);

        // Preview seeking BEFORE the cut includes the upcoming cut filtergraph
        PipelineSpec beforeCutPreview = compiler.Compile(project, new PipelineCompileOptions(
            WorkingDirectory: "C:/tmp/work",
            PreviewSeekTime: TimeSpan.FromSeconds(60)));
        Assert.NotNull(beforeCutPreview.FilterComplex);
        Assert.Contains("asplit=2", beforeCutPreview.FilterComplex);
        Assert.Contains("adelay=delays=750:all=1", beforeCutPreview.FilterComplex);
    }

    [Fact]
    public void Compile_WithFillGapsWithPrimaryAudio_FillsPrefixCutAndTailGapsWithoutAdelay_AndPreservesLosslessWhenNoGapsExist()
    {
        MediaSource primary = CreateMockSource(Guid.NewGuid(), "main.mkv", true, VideoTrack(0), AudioTrack(1, "eng", isDefault: true));
        MediaSource additional = CreateMockSource(Guid.NewGuid(), "de.mkv", false, AudioTrack(0, "ger"));

        // Case 1: No gaps (offset=0, stretch=1, same duration) => still lossless stream copy!
        var noGapProject = new DubProject();
        noGapProject.SetPrimarySource(primary);
        noGapProject.AddAdditionalSource(additional, new SyncSettings(OffsetMs: 0, StretchFactor: 1.0, FillGapsWithPrimaryAudio: true));

        var compiler = new MediaPipelineCompiler();
        PipelineSpec losslessSpec = compiler.Compile(noGapProject, new PipelineCompileOptions("C:/tmp/work"));
        Assert.Null(losslessSpec.FilterComplex);

        // Case 2: +2000ms prefix gap AND +750ms cut jump at 02:00 => fills BOTH with primary [0:1] + concat=n=4
        var gapProject = new DubProject();
        gapProject.SetPrimarySource(primary);
        gapProject.AddAdditionalSource(additional, new SyncSettings(
            OffsetMs: 2000,
            StretchFactor: 1.0,
            CutPoints: [new SyncCutPoint(MasterStartMs: 120_000, OffsetMs: 2750)],
            FillGapsWithPrimaryAudio: true));

        PipelineSpec gapSpec = compiler.Compile(gapProject, new PipelineCompileOptions("C:/tmp/work", PreviewSeekTime: TimeSpan.Zero));
        Assert.NotNull(gapSpec.FilterComplex);
        // Critical regression check: Segment 0 starts at actualStartSrc=0 -> additional input MUST start at 0 (no SeekBeforeInput!)
        Assert.Null(gapSpec.Inputs[1].SeekBeforeInput);
        Assert.DoesNotContain("adelay=", gapSpec.FilterComplex);
        Assert.Contains("[0:1]asplit=2", gapSpec.FilterComplex);
        Assert.Contains("atrim=start=0:end=2", gapSpec.FilterComplex);
        Assert.Contains("atrim=start=120:end=120.75", gapSpec.FilterComplex);
        Assert.Contains("concat=n=4:v=0:a=1", gapSpec.FilterComplex);
    }

    [Fact]
    public void Compile_VideoCompareSideBySide_WithStretchCutAndGap_BuildsSyncedHstackPreviewOnly()
    {
        MediaSource primary = CreateMockSource(Guid.NewGuid(), "main.mkv", true, VideoTrack(0), AudioTrack(1, "eng", isDefault: true));
        MediaSource additional = CreateMockSource(Guid.NewGuid(), "de.mkv", false, VideoTrack(0), AudioTrack(1, "ger"));

        var project = new DubProject();
        project.SetPrimarySource(primary);
        project.AddAdditionalSource(additional, new SyncSettings(
            OffsetMs: 1500,
            StretchFactor: 1.04,
            CutPoints: [new SyncCutPoint(MasterStartMs: 60_000, OffsetMs: 2500)],
            FillGapsWithPrimaryAudio: false));

        var compiler = new MediaPipelineCompiler();
        PipelineSpec spec = compiler.Compile(project, new PipelineCompileOptions(
            WorkingDirectory: "C:/tmp/work",
            PreviewSeekTime: TimeSpan.FromSeconds(10),
            PreviewCompare: new PreviewCompareOptions(
                VideoMode: PreviewVideoCompareMode.SideBySide,
                AdditionalSourceIdForVideo: additional.Id)));

        Assert.Equal(PreviewVideoCompareMode.SideBySide, spec.VideoCompareMode);
        Assert.Null(spec.PreviewVideoAspectOverride);
        Assert.NotNull(spec.FilterComplex);
        Assert.Contains("hstack=inputs=2:shortest=1[vout_cmp_0]", spec.FilterComplex);
        Assert.Contains("fps=24000/1001", spec.FilterComplex);
        Assert.Contains("setpts=(PTS-STARTPTS)*", spec.FilterComplex);
        Assert.Contains("color=c=#12141A", spec.FilterComplex);
        Assert.DoesNotContain("join=inputs=2", spec.FilterComplex);

        OutputStreamPlan videoOut = Assert.Single(spec.OutputStreams, s => s.SourceTrack.Type == MediaTrackType.Video);
        Assert.Equal("[vout_cmp_0]", videoOut.MapSelector);

        IReadOnlyList<string> args = spec.BuildFfmpegArguments("pipe:1", isMatroskaPipe: true);
        Assert.Contains("libx264", args);
        Assert.Contains("ultrafast", args);
        Assert.Contains("yuv420p", args);
    }

    [Fact]
    public void Compile_VideoCompareTopBottomAndOverlayWipe_WithAudioCompare_BuildsVstackAndAspectOverride()
    {
        MediaSource primary = CreateMockSource(Guid.NewGuid(), "main.mkv", true, VideoTrack(0), AudioTrack(1, "eng", isDefault: true));
        MediaSource additional = CreateMockSource(Guid.NewGuid(), "de.mkv", false, VideoTrack(0), AudioTrack(1, "ger"));

        var project = new DubProject();
        project.SetPrimarySource(primary);
        project.AddAdditionalSource(additional, SyncSettings.Identity);

        OutputTrackConfig priAudio = project.OutputTracks.Single(t => t.SourceId == primary.Id && t.SourceStreamIndex == 1);
        OutputTrackConfig addAudio = project.OutputTracks.Single(t => t.SourceId == additional.Id && t.SourceStreamIndex == 1);

        var compiler = new MediaPipelineCompiler();
        PipelineSpec topBottom = compiler.Compile(project, new PipelineCompileOptions(
            WorkingDirectory: "C:/tmp/work",
            PreviewSeekTime: TimeSpan.Zero,
            PreviewCompare: new PreviewCompareOptions(
                LeftOutputTrackId: priAudio.Id,
                RightOutputTrackId: addAudio.Id,
                VideoMode: PreviewVideoCompareMode.TopBottom,
                AdditionalSourceIdForVideo: additional.Id)));

        Assert.Equal(PreviewVideoCompareMode.TopBottom, topBottom.VideoCompareMode);
        Assert.Null(topBottom.PreviewVideoAspectOverride);
        Assert.NotNull(topBottom.FilterComplex);
        Assert.Contains("vstack=inputs=2:shortest=1[vout_cmp_0]", topBottom.FilterComplex);
        Assert.Contains("join=inputs=2:channel_layout=stereo", topBottom.FilterComplex);

        PipelineSpec wipe = compiler.Compile(project, new PipelineCompileOptions(
            WorkingDirectory: "C:/tmp/work",
            PreviewSeekTime: TimeSpan.Zero,
            PreviewCompare: new PreviewCompareOptions(
                VideoMode: PreviewVideoCompareMode.OverlayWipe,
                AdditionalSourceIdForVideo: additional.Id)));

        Assert.Equal(PreviewVideoCompareMode.OverlayWipe, wipe.VideoCompareMode);
        Assert.NotNull(wipe.PreviewVideoAspectOverride);
        Assert.InRange(wipe.PreviewVideoAspectOverride!.Value, 1.77, 1.79);
        Assert.NotNull(wipe.FilterComplex);
        Assert.Contains("vstack=inputs=2:shortest=1[vout_cmp_0]", wipe.FilterComplex);
    }

    [Fact]
    public void Compile_VideoCompareWithoutPreviewSeek_ThrowsInvalidOperationException()
    {
        MediaSource primary = CreateMockSource(Guid.NewGuid(), "main.mkv", true, VideoTrack(0), AudioTrack(1, "eng", isDefault: true));
        MediaSource additional = CreateMockSource(Guid.NewGuid(), "de.mkv", false, VideoTrack(0), AudioTrack(1, "ger"));

        var project = new DubProject();
        project.SetPrimarySource(primary);
        project.AddAdditionalSource(additional, SyncSettings.Identity);

        var compiler = new MediaPipelineCompiler();
        Assert.Throws<InvalidOperationException>(() => compiler.Compile(project, new PipelineCompileOptions(
            WorkingDirectory: "C:/tmp/work",
            PreviewSeekTime: null,
            PreviewCompare: new PreviewCompareOptions(
                VideoMode: PreviewVideoCompareMode.OverlayWipe,
                AdditionalSourceIdForVideo: additional.Id))));
    }

    [Fact]
    public void Compile_AudioVolumeWithinFivePercentDeadzone_PreservesLosslessCopy()
    {
        MediaSource primary = CreateMockSource(Guid.NewGuid(), "main.mkv", true, VideoTrack(0), AudioTrack(1, "eng", isDefault: true));
        MediaSource additional = CreateMockSource(Guid.NewGuid(), "de.mkv", false, AudioTrack(0, "ger"));

        var project = new DubProject();
        project.SetPrimarySource(primary);
        project.AddAdditionalSource(additional, SyncSettings.Identity);

        OutputTrackConfig enAudio = project.OutputTracks.Single(t => t.SourceId == primary.Id && t.SourceStreamIndex == 1);
        OutputTrackConfig deAudio = project.OutputTracks.Single(t => t.SourceId == additional.Id && t.SourceStreamIndex == 0);
        enAudio.VolumePercent = 96.0;  // -4% -> ignored
        deAudio.VolumePercent = 104.5; // +4.5% -> ignored

        var compiler = new MediaPipelineCompiler();
        PipelineSpec exportSpec = compiler.Compile(project, new PipelineCompileOptions("C:/tmp/work"));
        Assert.Null(exportSpec.FilterComplex);
        Assert.All(exportSpec.OutputStreams, s => Assert.Contains("copy", s.CodecArgs));
    }

    [Fact]
    public void Compile_AudioVolumeAtOrAboveFivePercent_AppliesVolumeInExportPreviewGapFillAndAbCompare()
    {
        MediaSource primary = CreateMockSource(Guid.NewGuid(), "main.mkv", true, VideoTrack(0), AudioTrack(1, "eng", isDefault: true));
        MediaSource additional = CreateMockSource(Guid.NewGuid(), "de.mkv", false, AudioTrack(0, "ger"));

        var project = new DubProject();
        project.SetPrimarySource(primary);
        project.AddAdditionalSource(additional, new SyncSettings(OffsetMs: 1500, FillGapsWithPrimaryAudio: true));

        OutputTrackConfig enAudio = project.OutputTracks.Single(t => t.SourceId == primary.Id && t.SourceStreamIndex == 1);
        OutputTrackConfig deAudio = project.OutputTracks.Single(t => t.SourceId == additional.Id && t.SourceStreamIndex == 0);
        enAudio.VolumePercent = 95.0;  // -5% -> active
        deAudio.VolumePercent = 135.0; // +35% -> active

        var compiler = new MediaPipelineCompiler();
        PipelineSpec exportSpec = compiler.Compile(project, new PipelineCompileOptions("C:/tmp/work"));

        Assert.NotNull(exportSpec.FilterComplex);
        Assert.Contains("volume=0.95", exportSpec.FilterComplex);
        Assert.Contains("volume=1.35", exportSpec.FilterComplex);
        // Dub volume scales dub stream BEFORE concat so prefix gap stays untouched
        Assert.Contains("volume=1.35[str_out_1]", exportSpec.FilterComplex);

        PipelineSpec previewSpec = compiler.Compile(project, new PipelineCompileOptions(
            WorkingDirectory: "C:/tmp/work",
            PreviewSeekTime: TimeSpan.FromSeconds(5),
            PreviewCompare: new PreviewCompareOptions(enAudio.Id, deAudio.Id)));

        Assert.NotNull(previewSpec.FilterComplex);
        Assert.Contains("volume=0.95,aformat=sample_rates=48000:channel_layouts=mono", previewSpec.FilterComplex);
        Assert.Contains("volume=1.35,aformat=sample_rates=48000:channel_layouts=mono", previewSpec.FilterComplex);
    }
}
