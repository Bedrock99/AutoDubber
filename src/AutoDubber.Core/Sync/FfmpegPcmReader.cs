using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace AutoDubber.Core.Sync;

/// <summary>
/// Shared helper for extracting mono 16-bit signed PCM slices via ffmpeg for waveform rendering and FFT sync analysis.
/// </summary>
internal static class FfmpegPcmReader
{
    public static async Task<short[]> ReadMonoS16Async(
        string ffmpegPath,
        string filePath,
        int streamIndex,
        double startSeconds,
        double durationSeconds,
        int sampleRate,
        CancellationToken cancellationToken,
        string? audioFilter = null)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        process.StartInfo.ArgumentList.Add("-nostdin");
        process.StartInfo.ArgumentList.Add("-v");
        process.StartInfo.ArgumentList.Add("quiet");
        if (startSeconds > 0.0005)
        {
            process.StartInfo.ArgumentList.Add("-ss");
            process.StartInfo.ArgumentList.Add(startSeconds.ToString("0.######", CultureInfo.InvariantCulture));
        }

        process.StartInfo.ArgumentList.Add("-t");
        process.StartInfo.ArgumentList.Add(durationSeconds.ToString("0.######", CultureInfo.InvariantCulture));
        process.StartInfo.ArgumentList.Add("-i");
        process.StartInfo.ArgumentList.Add(filePath);
        process.StartInfo.ArgumentList.Add("-map");
        process.StartInfo.ArgumentList.Add($"0:{streamIndex}");
        process.StartInfo.ArgumentList.Add("-vn");
        process.StartInfo.ArgumentList.Add("-sn");
        process.StartInfo.ArgumentList.Add("-dn");
        if (!string.IsNullOrWhiteSpace(audioFilter))
        {
            process.StartInfo.ArgumentList.Add("-af");
            process.StartInfo.ArgumentList.Add(audioFilter);
        }
        process.StartInfo.ArgumentList.Add("-ac");
        process.StartInfo.ArgumentList.Add("1");
        process.StartInfo.ArgumentList.Add("-ar");
        process.StartInfo.ArgumentList.Add(sampleRate.ToString(CultureInfo.InvariantCulture));
        process.StartInfo.ArgumentList.Add("-f");
        process.StartInfo.ArgumentList.Add("s16le");
        process.StartInfo.ArgumentList.Add("pipe:1");

        if (!process.Start())
        {
            throw new InvalidOperationException("Failed to start ffmpeg for PCM extraction.");
        }

        try { process.StandardInput.Close(); } catch { }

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

    public static async Task<float[]> ReadStereoF32Async(
        string ffmpegPath,
        string filePath,
        int streamIndex,
        double startSeconds,
        double durationSeconds,
        int sampleRate,
        CancellationToken cancellationToken)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        process.StartInfo.ArgumentList.Add("-nostdin");
        process.StartInfo.ArgumentList.Add("-v");
        process.StartInfo.ArgumentList.Add("quiet");
        if (startSeconds > 0.0005)
        {
            process.StartInfo.ArgumentList.Add("-ss");
            process.StartInfo.ArgumentList.Add(startSeconds.ToString("0.######", CultureInfo.InvariantCulture));
        }

        process.StartInfo.ArgumentList.Add("-t");
        process.StartInfo.ArgumentList.Add(durationSeconds.ToString("0.######", CultureInfo.InvariantCulture));
        process.StartInfo.ArgumentList.Add("-i");
        process.StartInfo.ArgumentList.Add(filePath);
        process.StartInfo.ArgumentList.Add("-map");
        process.StartInfo.ArgumentList.Add($"0:{streamIndex}");
        process.StartInfo.ArgumentList.Add("-vn");
        process.StartInfo.ArgumentList.Add("-sn");
        process.StartInfo.ArgumentList.Add("-dn");
        process.StartInfo.ArgumentList.Add("-ac");
        process.StartInfo.ArgumentList.Add("2");
        process.StartInfo.ArgumentList.Add("-ar");
        process.StartInfo.ArgumentList.Add(sampleRate.ToString(CultureInfo.InvariantCulture));
        process.StartInfo.ArgumentList.Add("-f");
        process.StartInfo.ArgumentList.Add("f32le");
        process.StartInfo.ArgumentList.Add("pipe:1");

        if (!process.Start())
        {
            throw new InvalidOperationException("Failed to start ffmpeg for stereo float PCM extraction.");
        }

        try { process.StandardInput.Close(); } catch { }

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
        int sampleCount = bytes.Length / sizeof(float);
        if (sampleCount == 0)
        {
            return [];
        }

        var samples = new float[sampleCount];
        MemoryMarshal.Cast<byte, float>(bytes[..(sampleCount * sizeof(float))]).CopyTo(samples);
        return samples;
    }
}
