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
/// Cached source-timeline audio peaks (100 Hz) allowing zero-latency re-slicing when scrolling, zooming,
/// or nudging offset/stretch without re-invoking ffmpeg.
/// </summary>
public sealed record WaveformSourceCache(
    string FilePath,
    int StreamIndex,
    double SourceStartSec,
    double SourceEndSec,
    int PeaksPerSecond,
    float[] RawPeaks)
{
    public bool CoversMasterWindow(TimeSpan windowStart, TimeSpan windowEnd, SyncSettings sync, double marginSec = 0.0)
    {
        double reqStart = Math.Max(0.0, SyncMath.ToSourceTime(windowStart, sync).TotalSeconds - marginSec);
        double reqEnd = SyncMath.ToSourceTime(windowEnd, sync).TotalSeconds + marginSec;

        if (sync.HasCuts)
        {
            double midStart = SyncMath.ToSourceTime(TimeSpan.FromSeconds((windowStart.TotalSeconds + windowEnd.TotalSeconds) * 0.5), sync).TotalSeconds;
            reqStart = Math.Max(0.0, Math.Min(reqStart, midStart - marginSec));
            reqEnd = Math.Max(reqEnd, midStart + marginSec);
        }

        if (reqEnd <= 0)
        {
            return true;
        }

        return reqStart >= SourceStartSec - 0.05 && reqEnd <= SourceEndSec + 0.05;
    }
}

/// <summary>
/// Extracts fast mono PCM windows via ffmpeg and maps them onto the master timeline
/// (accounting for offset and stretch) for smooth visual sync comparison.
/// </summary>
public sealed class AudioWaveformExtractor
{
    public const int ExtractionSampleRate = 4000;
    public const int CachePeaksPerSecond = 100; // 10 ms resolution per cached peak
    private readonly string _ffmpegPath;

    public AudioWaveformExtractor(string? ffmpegPathOverride = null)
    {
        _ffmpegPath = ToolLocator.FindExecutable("ffmpeg", ffmpegPathOverride)
            ?? throw new FileNotFoundException(
                "ffmpeg executable was not found in PATH or at the configured override path.");
    }

    public async Task<WaveformSourceCache> ExtractSourceCacheAsync(
        MediaSource source,
        MediaTrack audioTrack,
        double centerSourceSec,
        double bufferHalfSpanSec,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(audioTrack);

        double maxDuration = source.Duration?.TotalSeconds ?? double.MaxValue;
        double startSec = Math.Max(0.0, centerSourceSec - bufferHalfSpanSec);
        double endSec = Math.Min(maxDuration, centerSourceSec + bufferHalfSpanSec);
        double durationSec = endSec - startSec;

        if (durationSec <= 0.01)
        {
            return new WaveformSourceCache(source.FilePath, audioTrack.StreamIndex, startSec, startSec, CachePeaksPerSecond, []);
        }

        short[] samples = await FfmpegPcmReader.ReadMonoS16Async(
            _ffmpegPath,
            source.FilePath,
            audioTrack.StreamIndex,
            startSec,
            durationSec,
            ExtractionSampleRate,
            cancellationToken).ConfigureAwait(false);

        int samplesPerPeak = ExtractionSampleRate / CachePeaksPerSecond; // 40 samples
        int peakCount = samples.Length / samplesPerPeak;
        var peaks = new float[peakCount];

        for (int p = 0; p < peakCount; p++)
        {
            int off = p * samplesPerPeak;
            float maxAmp = 0f;
            for (int j = 0; j < samplesPerPeak; j++)
            {
                int raw = samples[off + j];
                float amp = raw == short.MinValue ? 1.0f : Math.Abs(raw) / 32768f;
                if (amp > maxAmp)
                {
                    maxAmp = amp;
                }
            }

            peaks[p] = maxAmp;
        }

        double actualEndSec = startSec + (peakCount / (double)CachePeaksPerSecond);
        return new WaveformSourceCache(
            source.FilePath,
            audioTrack.StreamIndex,
            startSec,
            actualEndSec,
            CachePeaksPerSecond,
            peaks);
    }

    public static WaveformEnvelope SliceFromCache(
        WaveformSourceCache? cache,
        SyncSettings sync,
        TimeSpan windowStart,
        TimeSpan windowEnd,
        int bucketCount = 280)
    {
        var peaks = new float[bucketCount];
        if (cache is null || cache.RawPeaks.Length == 0 || bucketCount <= 0)
        {
            return new WaveformEnvelope(windowStart, windowEnd, peaks, 0f);
        }

        double winStartSec = windowStart.TotalSeconds;
        double winSpanSec = (windowEnd - windowStart).TotalSeconds;
        if (winSpanSec <= 0)
        {
            return new WaveformEnvelope(windowStart, windowEnd, peaks, 0f);
        }

        float globalMax = 0f;

        for (int b = 0; b < bucketCount; b++)
        {
            double m0 = winStartSec + (winSpanSec * b / bucketCount);
            double m1 = winStartSec + (winSpanSec * (b + 1) / bucketCount);
            double offsetSec = sync.HasCuts
                ? sync.GetEffectiveOffsetMsAt(TimeSpan.FromSeconds((m0 + m1) * 0.5)) / 1000.0
                : sync.OffsetMs / 1000.0;

            double s0 = (m0 - offsetSec) / sync.StretchFactor;
            double s1 = (m1 - offsetSec) / sync.StretchFactor;

            int idx0 = Math.Max(0, (int)Math.Floor((s0 - cache.SourceStartSec) * cache.PeaksPerSecond));
            int idx1 = Math.Min(cache.RawPeaks.Length - 1, (int)Math.Floor((s1 - cache.SourceStartSec) * cache.PeaksPerSecond));

            if (idx1 < 0 || idx0 >= cache.RawPeaks.Length || idx0 > idx1)
            {
                continue;
            }

            float maxAmp = 0f;
            for (int i = idx0; i <= idx1; i++)
            {
                float v = cache.RawPeaks[i];
                if (v > maxAmp)
                {
                    maxAmp = v;
                }
            }

            peaks[b] = maxAmp;
            if (maxAmp > globalMax)
            {
                globalMax = maxAmp;
            }
        }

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
