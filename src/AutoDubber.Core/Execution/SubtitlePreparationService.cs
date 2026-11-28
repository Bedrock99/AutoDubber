using System.Diagnostics;
using System.Text;
using AutoDubber.Core.Pipeline;
using AutoDubber.Core.Subtitles;

namespace AutoDubber.Core.Execution;

/// <summary>
/// Extracts container-embedded text subtitles when necessary and applies <see cref="SubtitleTimeTransformer"/>.
/// Shared by both <see cref="MkvExporter"/> and <see cref="PreviewStreamSession"/>.
/// </summary>
public sealed class SubtitlePreparationService(string ffmpegPath)
{
    private readonly string _ffmpegPath = ffmpegPath ?? throw new ArgumentNullException(nameof(ffmpegPath));

    public async Task PrepareAllAsync(
        IEnumerable<SubtitlePreparationTask> tasks,
        CancellationToken cancellationToken = default)
    {
        foreach (SubtitlePreparationTask task in tasks)
        {
            string? dir = Path.GetDirectoryName(task.OutputPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            bool isAss = task.OutputPath.EndsWith(".ass", StringComparison.OrdinalIgnoreCase);
            string rawContent = await ExtractSubtitleContentAsync(task, isAss, cancellationToken).ConfigureAwait(false);
            string transformed = isAss
                ? SubtitleTimeTransformer.TransformAss(rawContent, task.Sync)
                : SubtitleTimeTransformer.TransformSrt(rawContent, task.Sync);

            await File.WriteAllTextAsync(task.OutputPath, transformed, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<string> ExtractSubtitleContentAsync(
        SubtitlePreparationTask task,
        bool isAss,
        CancellationToken cancellationToken)
    {
        string ext = Path.GetExtension(task.SourceFilePath);
        bool isDirectTextFile =
            (isAss && (ext.Equals(".ass", StringComparison.OrdinalIgnoreCase) || ext.Equals(".ssa", StringComparison.OrdinalIgnoreCase))) ||
            (!isAss && ext.Equals(".srt", StringComparison.OrdinalIgnoreCase));

        if (isDirectTextFile)
        {
            return await File.ReadAllTextAsync(task.SourceFilePath, cancellationToken).ConfigureAwait(false);
        }

        string tempExtracted = task.OutputPath + ".raw" + (isAss ? ".ass" : ".srt");
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = _ffmpegPath,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };

            process.StartInfo.ArgumentList.Add("-nostdin");
            process.StartInfo.ArgumentList.Add("-y");
            process.StartInfo.ArgumentList.Add("-i");
            process.StartInfo.ArgumentList.Add(task.SourceFilePath);
            process.StartInfo.ArgumentList.Add("-map");
            process.StartInfo.ArgumentList.Add($"0:{task.SourceStreamIndex}");
            process.StartInfo.ArgumentList.Add("-c:s");
            process.StartInfo.ArgumentList.Add(isAss ? "ass" : "srt");
            process.StartInfo.ArgumentList.Add(tempExtracted);

            if (!process.Start())
            {
                throw new InvalidOperationException("Failed to start ffmpeg for subtitle extraction.");
            }

            Task<string> stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            string stderr = await stderrTask.ConfigureAwait(false);

            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"Failed to extract subtitle stream {task.SourceStreamIndex} from '{task.SourceFilePath}': {stderr}");
            }

            return await File.ReadAllTextAsync(tempExtracted, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (File.Exists(tempExtracted))
                {
                    File.Delete(tempExtracted);
                }
            }
            catch
            {
                // Ignore temp cleanup failure.
            }
        }
    }
}
