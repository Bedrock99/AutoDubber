using AutoDubber.Core.Models;
using AutoDubber.Core.Tools;

namespace AutoDubber.Core.Sync;

/// <summary>
/// Normalized audio peak envelope across a master-timeline window.
/// </summary>
public sealed record WaveformEnvelope(
    TimeSpan WindowStart,
    TimeSpan WindowEnd,
    float[] Peaks,
    float RawMaxAmplitude);

/// <summary>
/// Extracts fast mono PCM windows via ffmpeg and maps them onto the master timeline
/// (accounting for offset and stretch) for visual sync comparison.
/// </summary>
public sealed class AudioWaveformExtractor
{
    public const int ExtractionSampleRate = 4000;
    private readonly string _ffmpegPath;

    public AudioWaveformExtractor(string? ffmpegPathOverride = null)
    {
        _ffmpegPath = ToolLocator.FindExecutable("ffmpeg", ffmpegPathOverride)
            ?? throw new FileNotFoundException(
                "ffmpeg executable was not found in PATH or at the configured override path.");
    }

    public async Task<WaveformEnvelope> ExtractWindowAsync(
        MediaSource source,
        MediaTrack audioTrack,
        SyncSettings sync,
        TimeSpan centerMasterTime,
        TimeSpan halfWindow,
        int bucketCount = 300,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(audioTrack);
        ArgumentNullException.ThrowIfNull(sync);
        SyncMath.ValidateStretchFactor(sync.StretchFactor);

        if (bucketCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bucketCount));
        }

        TimeSpan windowStart = centerMasterTime - halfWindow;
        TimeSpan windowEnd = centerMasterTime + halfWindow;

        double srcStartSec = SyncMath.ToSourceTime(windowStart, sync).TotalSeconds;
        double srcEndSec = SyncMath.ToSourceTime(windowEnd, sync).TotalSeconds;

        if (srcEndSec <= 0)
        {
            return new WaveformEnvelope(windowStart, windowEnd, new float[bucketCount], 0f);
        }

        double extractStartSec = Math.Max(0.0, srcStartSec);
        double extractDurationSec = srcEndSec - extractStartSec;
        if (extractDurationSec <= 0.005)
        {
            return new WaveformEnvelope(windowStart, windowEnd, new float[bucketCount], 0f);
        }

        short[] samples = await FfmpegPcmReader.ReadMonoS16Async(
            _ffmpegPath,
            source.FilePath,
            audioTrack.StreamIndex,
            extractStartSec,
            extractDurationSec,
            ExtractionSampleRate,
            cancellationToken).ConfigureAwait(false);

        return BuildBuckets(
            samples,
            extractStartSec,
            ExtractionSampleRate,
            sync,
            windowStart,
            windowEnd,
            bucketCount);
    }

    public static WaveformEnvelope BuildBuckets(
        ReadOnlySpan<short> samples,
        double extractStartSec,
        int sampleRate,
        SyncSettings sync,
        TimeSpan windowStart,
        TimeSpan windowEnd,
        int bucketCount)
    {
        var peaks = new float[bucketCount];
        double windowStartSec = windowStart.TotalSeconds;
        double windowSpanSec = (windowEnd - windowStart).TotalSeconds;

        if (windowSpanSec <= 0 || samples.IsEmpty)
        {
            return new WaveformEnvelope(windowStart, windowEnd, peaks, 0f);
        }

        double offsetSec = sync.OffsetMs / 1000.0;
        float globalMax = 0f;

        for (int i = 0; i < samples.Length; i++)
        {
            double sourceSec = extractStartSec + (i / (double)sampleRate);
            double masterSec = sourceSec * sync.StretchFactor + offsetSec;
            double norm = (masterSec - windowStartSec) / windowSpanSec;
            if (norm < 0 || norm >= 1.0)
            {
                continue;
            }

            int bucket = (int)(norm * bucketCount);
            if ((uint)bucket >= (uint)bucketCount)
            {
                continue;
            }

            int raw = samples[i];
            float amp = raw == short.MinValue ? 1.0f : Math.Abs(raw) / 32768f;
            if (amp > peaks[bucket])
            {
                peaks[bucket] = amp;
            }

            if (amp > globalMax)
            {
                globalMax = amp;
            }
        }

        // Normalize quiet sections so dialogue peaks remain clearly visible, while keeping true silence flat.
        if (globalMax >= 0.002f)
        {
            for (int b = 0; b < bucketCount; b++)
            {
                peaks[b] = Math.Clamp(peaks[b] / globalMax, 0f, 1f);
            }
        }
        else
        {
            Array.Clear(peaks);
        }

        return new WaveformEnvelope(windowStart, windowEnd, peaks, globalMax);
    }
}
