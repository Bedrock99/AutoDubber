using System.Diagnostics;
using AutoDubber.Core.Inspection;
using AutoDubber.Core.Models;
using AutoDubber.Core.Sync;
using AutoDubber.Core.Tools;

namespace AutoDubber.Core.Tests;

public sealed class AudioWaveformExtractorTests
{
    [Fact]
    public void BuildBuckets_MapsImpulseWithOffsetAndStretchIntoExpectedMasterBucket()
    {
        // 10s of 4000Hz mono silence with a full-scale impulse at source t = 2.0s (sample 8000).
        const int sampleRate = 4000;
        var samples = new short[sampleRate * 10];
        samples[sampleRate * 2] = short.MaxValue;

        // With Stretch=1.5 and Offset=+1000ms: master time T = 2.0 * 1.5 + 1.0 = 4.0s
        var sync = new SyncSettings(OffsetMs: 1000, StretchFactor: 1.5);
        WaveformEnvelope env = AudioWaveformExtractor.BuildBuckets(
            samples,
            extractStartSec: 0.0,
            sampleRate: sampleRate,
            sync: sync,
            windowStart: TimeSpan.FromSeconds(0),
            windowEnd: TimeSpan.FromSeconds(10),
            bucketCount: 100);

        // 4.0s in a 0..10s window of 100 buckets -> bucket index 40
        Assert.Equal(1.0f, env.Peaks[40], precision: 3);
        Assert.Equal(0.0f, env.Peaks[20], precision: 3);
    }

    [Fact]
    public async Task ExtractWindowAsync_ExtractsRealAudioPeaksFromGeneratedFile()
    {
        ToolEnvironmentInfo env = await ToolLocator.ProbeEnvironmentAsync();
        Assert.True(env.IsReady);

        string tempRoot = Path.Combine(Path.GetTempPath(), "AutoDubberWaveformTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            string audioMkv = Path.Combine(tempRoot, "tone.mkv");
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = env.FfmpegPath!,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            foreach (string arg in new[]
            {
                "-y",
                "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=4",
                "-c:a", "aac",
                audioMkv
            })
            {
                process.StartInfo.ArgumentList.Add(arg);
            }

            Assert.True(process.Start());
            string stderr = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.True(process.ExitCode == 0, stderr);

            var inspector = new FFprobeInspector(env.FfprobePath);
            MediaSource source = await inspector.InspectAsync(audioMkv);

            var extractor = new AudioWaveformExtractor(env.FfmpegPath);
            WaveformEnvelope waveform = await extractor.ExtractWindowAsync(
                source,
                source.Tracks[0],
                new SyncSettings(OffsetMs: 500, StretchFactor: 1.0),
                centerMasterTime: TimeSpan.FromSeconds(2),
                halfWindow: TimeSpan.FromSeconds(2),
                bucketCount: 40);

            Assert.Equal(40, waveform.Peaks.Length);
            Assert.True(waveform.RawMaxAmplitude > 0.1f);
            // Window is [0s .. 4s]. With +0.5s offset, [0..0.5s) is empty and [0.5..4s) has signal.
            Assert.Equal(0f, waveform.Peaks[1], precision: 3);
            Assert.True(waveform.Peaks[20] > 0.5f);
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
    public void SliceFromCache_MapsOffsetStretchAndZoomWithoutReextraction()
    {
        // 60 seconds cached at 100 Hz with a single impulse at source t = 20.0s
        const int peaksPerSec = 100;
        var rawPeaks = new float[60 * peaksPerSec];
        rawPeaks[20 * peaksPerSec] = 0.9f;

        var cache = new WaveformSourceCache("test.mkv", 0, 0.0, 60.0, peaksPerSec, rawPeaks);
        var sync = new SyncSettings(OffsetMs: 1000.0, StretchFactor: 1.5); // T_master = 20*1.5 + 1 = 31.0s

        Assert.True(cache.CoversMasterWindow(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(40), sync));
        Assert.False(cache.CoversMasterWindow(TimeSpan.FromSeconds(80), TimeSpan.FromSeconds(100), sync));

        // 10s view centered at 31s: [26s .. 36s] -> impulse sits right in the middle (bucket 50 of 100)
        WaveformEnvelope sliced10s = AudioWaveformExtractor.SliceFromCache(
            cache,
            sync,
            TimeSpan.FromSeconds(26),
            TimeSpan.FromSeconds(36),
            bucketCount: 100);

        Assert.Equal(1.0f, sliced10s.Peaks[50], precision: 3);
        Assert.Equal(0.0f, sliced10s.Peaks[10], precision: 3);
    }
}
