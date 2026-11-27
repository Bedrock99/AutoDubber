using AutoDubber.Core.Models;
using AutoDubber.Core.Subtitles;

namespace AutoDubber.Core.Tests;

public sealed class SubtitleTimeTransformerTests
{
    [Fact]
    public void TransformSrt_AppliesNegativeOffset_DropsExpiredAndClampsAndRenumbers()
    {
        const string input = """
            1
            00:00:01,000 --> 00:00:03,000
            Dropped line

            2
            00:00:04,000 --> 00:00:07,500
            Partially clamped line

            3
            00:00:10,000 --> 00:00:12,250
            Normal shifted line
            Second line
            """;

        var sync = new SyncSettings(OffsetMs: -5000, StretchFactor: 1.0);
        string result = SubtitleTimeTransformer.TransformSrt(input, sync);

        Assert.DoesNotContain("Dropped line", result);
        Assert.Contains("1\r\n00:00:00,000 --> 00:00:02,500\r\nPartially clamped line", result.Replace("\r\n", "\r\n").Replace("\n", "\r\n").Replace("\r\r\n", "\r\n"));
        Assert.Contains("00:00:05,000 --> 00:00:07,250", result);
        Assert.Contains("Second line", result);
    }

    [Fact]
    public void TransformSrt_AppliesStretchAndOffset()
    {
        const string input = """
            1
            00:01:40,000 --> 00:01:45,000
            Hello world
            """;

        // 100s * 1.05 + 2.0s = 107.0s = 00:01:47,000
        // 105s * 1.05 + 2.0s = 112.25s = 00:01:52,250
        var sync = new SyncSettings(OffsetMs: 2000, StretchFactor: 1.05);
        string result = SubtitleTimeTransformer.TransformSrt(input, sync);

        Assert.Contains("00:01:47,000 --> 00:01:52,250", result);
    }

    [Fact]
    public void TransformAss_PreservesHeaderCommasAndTransformsDialogueTimes()
    {
        const string input = """
            [Script Info]
            Title: Test ASS

            [V4+ Styles]
            Format: Name, Fontname, Fontsize
            Style: Default,Arial,20

            [Events]
            Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
            Dialogue: 0,0:00:01.00,0:00:02.00,Default,,0,0,0,,Too early
            Dialogue: 0,0:00:10.00,0:00:14.50,Default,,0,0,0,,{\i1}Hello, world!{\i0}
            """;

        // Offset -3s, Stretch 1.1:
        // cue 1: end = 2*1.1 - 3 = -0.8 -> dropped
        // cue 2: start = 10*1.1 - 3 = 8.0s -> 0:00:08.00; end = 14.5*1.1 - 3 = 12.95s -> 0:00:12.95
        var sync = new SyncSettings(OffsetMs: -3000, StretchFactor: 1.1);
        string result = SubtitleTimeTransformer.TransformAss(input, sync);

        Assert.Contains("[Script Info]", result);
        Assert.Contains("Style: Default,Arial,20", result);
        Assert.DoesNotContain("Too early", result);
        Assert.Contains(@"Dialogue: 0,0:00:08.00,0:00:12.95,Default,,0,0,0,,{\i1}Hello, world!{\i0}", result);
    }
}
