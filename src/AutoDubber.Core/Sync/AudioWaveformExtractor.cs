using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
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

        short[] samples = await ReadMonoPcmAsync(
            source.FilePath,
            audioTrack.StreamIndex,
            extractStartSec,
            extractDurationSec,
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

    private async Task<short[]> ReadMonoPcmAsync(
        string filePath,
        int streamIndex,
        double extractStartSec,
        double extractDurationSec,
        CancellationToken cancellationToken)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = _ffmpegPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        process.StartInfo.ArgumentList.Add("-v");
        process.StartInfo.ArgumentList.Add("quiet");
        if (extractStartSec > 0.0005)
        {
            process.StartInfo.ArgumentList.Add("-ss");
            process.StartInfo.ArgumentList.Add(extractStartSec.ToString("0.######", CultureInfo.InvariantCulture));
        }
        process.StartInfo.ArgumentList.Add("-t");
        process.StartInfo.ArgumentList.Add(extractDurationSec.ToString("0.######", CultureInfo.InvariantCulture));
        process.StartInfo.ArgumentList.Add("-i");
        process.StartInfo.ArgumentList.Add(filePath);
        process.StartInfo.ArgumentList.Add("-map");
        process.StartInfo.ArgumentList.Add($"0:{streamIndex}");
        process.StartInfo.ArgumentList.Add("-vn");
        process.StartInfo.ArgumentList.Add("-sn");
        process.StartInfo.ArgumentList.Add("-dn");
        process.StartInfo.ArgumentList.Add("-ac");
        process.StartInfo.ArgumentList.Add("1");
        process.StartInfo.ArgumentList.Add("-ar");
        process.StartInfo.ArgumentList.Add(ExtractionSampleRate.ToString(CultureInfo.InvariantCulture));
        process.StartInfo.ArgumentList.Add("-f");
        process.StartInfo.ArgumentList.Add("s16le");
        process.StartInfo.ArgumentList.Add("pipe:1");

        if (!process.Start())
        {
            throw new InvalidOperationException("Failed to start ffmpeg for waveform extraction.");
        }

        using CancellationTokenRegistration cancelReg = cancellationToken.Register(() =>
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Best effort termination.
            }
        });

        Task<string> stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

        using var ms = new MemoryStream();
        await process.StandardOutput.BaseStream.CopyToAsync(ms, cancellationToken).ConfigureAwait(false);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        _ = await stderrTask.ConfigureAwait(false);

        ReadOnlySpan<byte> bytes = ms.GetBuffer().AsSpan(0, (int)ms.Length);
        int sampleCount = bytes.Length / sizeof(short);
        if (sampleCount == 0)
        {
            return [];
        }

        var samples = new short[sampleCount];
        MemoryMarshal.Cast<byte, short>(bytes[..(sampleCount * sizeof(short))]).CopyTo(samples);
        return samples;
    }
}
