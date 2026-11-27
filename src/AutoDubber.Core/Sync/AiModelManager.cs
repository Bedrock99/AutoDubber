using System.Collections.Concurrent;
using System.Globalization;
using Whisper.net.Ggml;

namespace AutoDubber.Core.Sync;

public enum WhisperModelSize
{
    Base,
    Small
}

/// <summary>
/// Downloads and caches local AI models (Whisper GGML &amp; UVR MDX-Net ONNX) inside %LOCALAPPDATA%\AutoDubber\models.
/// </summary>
public static class AiModelManager
{
    public const string MdxInstHq5FileName = "UVR-MDX-NET-Inst_HQ_5.onnx";

    private static readonly string[] MdxInstHq5Urls =
    [
        "https://huggingface.co/k2-fsa/sherpa-onnx-models/resolve/main/source-separation-models/UVR-MDX-NET-Inst_HQ_5.onnx",
        "https://huggingface.co/Derur/UVR-models/resolve/main/UVR-MDX-NET-Inst_HQ_5.onnx"
    ];

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> DownloadLocks = new(StringComparer.OrdinalIgnoreCase);

    public static string DefaultModelsDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AutoDubber",
        "models");

    public static string GetWhisperModelFileName(WhisperModelSize size) => size switch
    {
        WhisperModelSize.Base => "ggml-base.bin",
        WhisperModelSize.Small => "ggml-small.bin",
        _ => "ggml-small.bin"
    };

    public static async Task<string> EnsureMdxInstHq5ModelAsync(
        IProgress<string>? statusProgress = null,
        CancellationToken cancellationToken = default,
        string? modelsDirectoryOverride = null)
    {
        string dir = modelsDirectoryOverride ?? DefaultModelsDirectory;
        Directory.CreateDirectory(dir);
        string targetPath = Path.Combine(dir, MdxInstHq5FileName);
        if (IsValidModelFile(targetPath, minBytes: 10 * 1024 * 1024))
        {
            return targetPath;
        }

        SemaphoreSlim gate = DownloadLocks.GetOrAdd(targetPath, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsValidModelFile(targetPath, minBytes: 10 * 1024 * 1024))
            {
                return targetPath;
            }

            Exception? lastEx = null;
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };

            foreach (string url in MdxInstHq5Urls)
            {
                try
                {
                    statusProgress?.Report("Lade KI-Modell UVR-MDX-NET-Inst_HQ_5 (~56 MB) herunter…");
                    await DownloadHttpFileAsync(http, url, targetPath, "MDX-Net Inst_HQ_5", statusProgress, cancellationToken).ConfigureAwait(false);
                    if (IsValidModelFile(targetPath, minBytes: 10 * 1024 * 1024))
                    {
                        return targetPath;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    lastEx = ex;
                }
            }

            throw new InvalidOperationException($"Download von {MdxInstHq5FileName} fehlgeschlagen: {lastEx?.Message}", lastEx);
        }
        finally
        {
            gate.Release();
        }
    }

    public static async Task<string> EnsureWhisperModelAsync(
        WhisperModelSize size,
        IProgress<string>? statusProgress = null,
        CancellationToken cancellationToken = default,
        string? modelsDirectoryOverride = null)
    {
        string dir = modelsDirectoryOverride ?? DefaultModelsDirectory;
        Directory.CreateDirectory(dir);
        string fileName = GetWhisperModelFileName(size);
        string targetPath = Path.Combine(dir, fileName);

        long minBytes = size == WhisperModelSize.Base ? 50L * 1024 * 1024 : 150L * 1024 * 1024;
        if (IsValidModelFile(targetPath, minBytes))
        {
            return targetPath;
        }

        SemaphoreSlim gate = DownloadLocks.GetOrAdd(targetPath, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsValidModelFile(targetPath, minBytes))
            {
                return targetPath;
            }

            GgmlType ggmlType = size == WhisperModelSize.Base ? GgmlType.Base : GgmlType.Small;
            string label = size == WhisperModelSize.Base ? "Whisper Base (~142 MB)" : "Whisper Small (~466 MB)";
            statusProgress?.Report($"Lade KI-Modell {label} herunter (einmalig)…");

            string tmpPath = targetPath + $".{Guid.NewGuid():N}.part";
            try
            {
                await using Stream src = await WhisperGgmlDownloader.Default
                    .GetGgmlModelAsync(ggmlType, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                await using (var dst = File.Create(tmpPath))
                {
                    var buffer = new byte[128 * 1024];
                    long totalRead = 0;
                    int lastReportedMb = -1;
                    int read;
                    while ((read = await src.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        await dst.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        totalRead += read;
                        int mb = (int)(totalRead / (10 * 1024 * 1024));
                        if (mb > lastReportedMb)
                        {
                            lastReportedMb = mb;
                            statusProgress?.Report(string.Create(
                                CultureInfo.InvariantCulture,
                                $"Lade {label}: {totalRead / (1024.0 * 1024.0):0.0} MB…"));
                        }
                    }
                }

                File.Move(tmpPath, targetPath, overwrite: true);
                return targetPath;
            }
            finally
            {
                if (File.Exists(tmpPath))
                {
                    try { File.Delete(tmpPath); } catch { }
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task DownloadHttpFileAsync(
        HttpClient http,
        string url,
        string targetPath,
        string label,
        IProgress<string>? statusProgress,
        CancellationToken cancellationToken)
    {
        string tmpPath = targetPath + $".{Guid.NewGuid():N}.part";
        try
        {
            using HttpResponseMessage response = await http
                .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            long? contentLength = response.Content.Headers.ContentLength;
            await using Stream src = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (var dst = File.Create(tmpPath))
            {
                var buffer = new byte[128 * 1024];
                long totalRead = 0;
                int lastPercent = -1;
                int read;
                while ((read = await src.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    totalRead += read;

                    if (contentLength is > 0)
                    {
                        int pct = (int)((totalRead * 100) / contentLength.Value);
                        if (pct >= lastPercent + 10)
                        {
                            lastPercent = pct;
                            statusProgress?.Report($"Lade {label}: {pct} %…");
                        }
                    }
                }
            }

            File.Move(tmpPath, targetPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmpPath))
            {
                try { File.Delete(tmpPath); } catch { }
            }
        }
    }

    private static bool IsValidModelFile(string path, long minBytes)
    {
        if (!File.Exists(path)) return false;
        var info = new FileInfo(path);
        return info.Length >= minBytes;
    }
}
