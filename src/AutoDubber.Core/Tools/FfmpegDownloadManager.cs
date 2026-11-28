using System.IO.Compression;

namespace AutoDubber.Core.Tools;

/// <summary>
/// Downloads official Windows FFmpeg &amp; FFprobe essentials binaries on demand into the managed user tools directory.
/// </summary>
public static class FfmpegDownloadManager
{
    private static readonly string[] WindowsReleaseZipUrls =
    [
        "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip",
        "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip"
    ];

    public static async Task<(string FfmpegPath, string FfprobePath)> DownloadAndInstallWindowsAsync(
        IProgress<string>? statusProgress = null,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Automatic FFmpeg binary download is supported on Windows only.");
        }

        string targetDir = ToolLocator.GetManagedToolsDirectory();
        Directory.CreateDirectory(targetDir);

        string ffmpegDest = Path.Combine(targetDir, "ffmpeg.exe");
        string ffprobeDest = Path.Combine(targetDir, "ffprobe.exe");
        string tempZip = Path.Combine(Path.GetTempPath(), $"autodubber_ffmpeg_{Guid.NewGuid():N}.zip");

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("AutoDubber/1.0");

        try
        {
            Exception? lastError = null;
            bool downloaded = false;

            foreach (string url in WindowsReleaseZipUrls)
            {
                try
                {
                    statusProgress?.Report("Lade FFmpeg-Paket herunter…");
                    await DownloadFileAsync(http, url, tempZip, statusProgress, cancellationToken).ConfigureAwait(false);
                    downloaded = true;
                    break;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    TryDelete(tempZip);
                }
            }

            if (!downloaded)
            {
                throw new InvalidOperationException(
                    $"FFmpeg-Download fehlgeschlagen: {lastError?.Message ?? "Unbekannter Fehler"}",
                    lastError);
            }

            statusProgress?.Report("Entpacke ffmpeg.exe & ffprobe.exe…");
            await Task.Run(() => ExtractTools(tempZip, ffmpegDest, ffprobeDest), cancellationToken).ConfigureAwait(false);

            if (!File.Exists(ffmpegDest) || !File.Exists(ffprobeDest))
            {
                throw new FileNotFoundException("ffmpeg.exe oder ffprobe.exe wurde im heruntergeladenen Archiv nicht gefunden.");
            }

            statusProgress?.Report("FFmpeg erfolgreich eingerichtet.");
            return (ffmpegDest, ffprobeDest);
        }
        finally
        {
            TryDelete(tempZip);
        }
    }

    private static async Task DownloadFileAsync(
        HttpClient http,
        string url,
        string destinationZip,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        using HttpResponseMessage response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        long? totalBytes = response.Content.Headers.ContentLength;
        await using Stream src = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using FileStream dst = new(destinationZip, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true);

        byte[] buffer = new byte[128 * 1024];
        long totalRead = 0;
        int lastReportStep = -1;
        int read;

        while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            totalRead += read;

            if (totalBytes is > 0)
            {
                int pct = (int)((totalRead * 100L) / totalBytes.Value);
                if (pct / 5 != lastReportStep)
                {
                    lastReportStep = pct / 5;
                    progress?.Report($"Lade FFmpeg: {pct} % ({totalRead / (1024.0 * 1024.0):0.1} / {totalBytes.Value / (1024.0 * 1024.0):0.1} MB)…");
                }
            }
            else
            {
                int mbStep = (int)(totalRead / (5 * 1024 * 1024));
                if (mbStep != lastReportStep)
                {
                    lastReportStep = mbStep;
                    progress?.Report($"Lade FFmpeg: {totalRead / (1024.0 * 1024.0):0.1} MB…");
                }
            }
        }
    }

    private static void ExtractTools(string zipPath, string ffmpegDest, string ffprobeDest)
    {
        using ZipArchive archive = ZipFile.OpenRead(zipPath);
        ExtractSingleEntry(archive, "ffmpeg.exe", ffmpegDest);
        ExtractSingleEntry(archive, "ffprobe.exe", ffprobeDest);
    }

    private static void ExtractSingleEntry(ZipArchive archive, string exeName, string destinationPath)
    {
        ZipArchiveEntry? entry = archive.Entries.FirstOrDefault(e =>
            e.Name.Equals(exeName, StringComparison.OrdinalIgnoreCase) &&
            (e.FullName.Contains("/bin/", StringComparison.OrdinalIgnoreCase) ||
             e.FullName.Contains("\\bin\\", StringComparison.OrdinalIgnoreCase) ||
             e.FullName.Equals(exeName, StringComparison.OrdinalIgnoreCase)));

        entry ??= archive.Entries.FirstOrDefault(e => e.Name.Equals(exeName, StringComparison.OrdinalIgnoreCase));
        if (entry is null)
        {
            return;
        }

        string tempPath = destinationPath + ".tmp";
        entry.ExtractToFile(tempPath, overwrite: true);
        File.Move(tempPath, destinationPath, overwrite: true);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore temp cleanup errors.
        }
    }
}
