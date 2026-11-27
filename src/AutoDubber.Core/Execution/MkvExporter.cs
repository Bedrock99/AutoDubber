using System.Diagnostics;
using System.Globalization;
using System.Text;
using AutoDubber.Core.Models;
using AutoDubber.Core.Pipeline;
using AutoDubber.Core.Subtitles;
using AutoDubber.Core.Tools;

namespace AutoDubber.Core.Execution;

/// <summary>
/// Live progress update emitted during MKV export.
/// </summary>
public sealed record ExportProgress(
    TimeSpan ProcessedTime,
    TimeSpan? TotalDuration,
    double? ProgressRatio,
    string? Speed,
    string StatusText);

/// <summary>
/// Final result of an MKV export run.
/// </summary>
public sealed record ExportResult(
    string OutputPath,
    TimeSpan Elapsed,
    IReadOnlyList<string> FfmpegArguments);

/// <summary>
/// Prepares transformed subtitle files and executes ffmpeg to produce the final MKV file.
/// </summary>
public sealed class MkvExporter
{
    private readonly string _ffmpegPath;
    private readonly MediaPipelineCompiler _compiler;

    public MkvExporter(string? ffmpegPathOverride = null, MediaPipelineCompiler? compiler = null)
    {
        _ffmpegPath = ToolLocator.FindExecutable("ffmpeg", ffmpegPathOverride)
            ?? throw new FileNotFoundException(
                "ffmpeg executable was not found in PATH or at the configured override path.");
        _compiler = compiler ?? new MediaPipelineCompiler();
    }

    /// <summary>
    /// Prepares temporary subtitle artifacts on disk (extracting from container if needed and resyncing timestamps).
    /// </summary>
    public async Task PrepareSubtitlesAsync(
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

    /// <summary>
    /// Compiles and executes the full MKV export for <paramref name="project"/>.
    /// </summary>
    public async Task<ExportResult> ExportAsync(
        DubProject project,
        string outputMkvPath,
        AudioExportOptions? audioOptions = null,
        bool copyChapters = true,
        IProgress<ExportProgress>? progress = null,
        Action<string>? onFfmpegLogLine = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (string.IsNullOrWhiteSpace(outputMkvPath))
        {
            throw new ArgumentException("Output MKV path must not be empty.", nameof(outputMkvPath));
        }

        string fullOutputPath = Path.GetFullPath(outputMkvPath);
        string? outputDir = Path.GetDirectoryName(fullOutputPath);
        if (!string.IsNullOrEmpty(outputDir))
        {
            Directory.CreateDirectory(outputDir);
        }

        string workDir = Path.Combine(Path.GetTempPath(), "AutoDubber", $"export_{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        string tempOutputPath = Path.Combine(outputDir ?? workDir, $".{Path.GetFileName(fullOutputPath)}.tmp.{Guid.NewGuid():N}.mkv");

        var stopwatch = Stopwatch.StartNew();
        try
        {
            ToolEnvironmentInfo env = await ToolLocator.ProbeEnvironmentAsync(_ffmpegPath, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            var compileOptions = new PipelineCompileOptions(
                WorkingDirectory: workDir,
                PreviewSeekTime: null,
                HasRubberband: env.HasRubberband,
                AudioOptions: audioOptions,
                CopyChapters: copyChapters);

            PipelineSpec spec = _compiler.Compile(project, compileOptions);
            TimeSpan? totalDuration = project.PrimarySource?.Duration;

            if (spec.SubtitlePreparations.Count > 0)
            {
                progress?.Report(new ExportProgress(TimeSpan.Zero, totalDuration, 0, null, "Preparing subtitles..."));
                await PrepareSubtitlesAsync(spec.SubtitlePreparations, cancellationToken).ConfigureAwait(false);
            }

            IReadOnlyList<string> args = spec.BuildFfmpegArguments(tempOutputPath, isMatroskaPipe: false, includeProgressPipe: true);
            progress?.Report(new ExportProgress(TimeSpan.Zero, totalDuration, 0, null, "Muxing MKV..."));

            await RunFfmpegWithProgressAsync(args, totalDuration, progress, onFfmpegLogLine, cancellationToken)
                .ConfigureAwait(false);

            File.Move(tempOutputPath, fullOutputPath, overwrite: true);
            stopwatch.Stop();

            progress?.Report(new ExportProgress(
                totalDuration ?? TimeSpan.Zero,
                totalDuration,
                1.0,
                null,
                "Export completed."));

            return new ExportResult(fullOutputPath, stopwatch.Elapsed, args);
        }
        finally
        {
            TryDeleteFile(tempOutputPath);
            TryDeleteDirectory(workDir);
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
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };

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

            Task<string> stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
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
            TryDeleteFile(tempExtracted);
        }
    }

    private async Task RunFfmpegWithProgressAsync(
        IReadOnlyList<string> args,
        TimeSpan? totalDuration,
        IProgress<ExportProgress>? progress,
        Action<string>? onFfmpegLogLine,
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

        foreach (string arg in args)
        {
            process.StartInfo.ArgumentList.Add(arg);
        }

        if (!process.Start())
        {
            throw new InvalidOperationException("Failed to start ffmpeg process.");
        }

        var stderrLines = new List<string>();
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
                // Best-effort process termination on cancellation.
            }
        });

        Task stderrTask = Task.Run(async () =>
        {
            while (await process.StandardError.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
            {
                lock (stderrLines)
                {
                    stderrLines.Add(line);
                    if (stderrLines.Count > 200)
                    {
                        stderrLines.RemoveAt(0);
                    }
                }

                onFfmpegLogLine?.Invoke(line);
            }
        }, CancellationToken.None);

        TimeSpan processed = TimeSpan.Zero;
        string? speed = null;

        while (await process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            int eq = line.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            string key = line[..eq].Trim();
            string value = line[(eq + 1)..].Trim();

            if (key == "out_time_us" && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long us) && us >= 0)
            {
                processed = TimeSpan.FromTicks(us * 10);
            }
            else if (key == "speed" && value != "N/A")
            {
                speed = value;
            }
            else if (key == "progress")
            {
                double? ratio = totalDuration is { TotalMilliseconds: > 0 } dur
                    ? Math.Clamp(processed.TotalMilliseconds / dur.TotalMilliseconds, 0.0, 1.0)
                    : null;

                progress?.Report(new ExportProgress(processed, totalDuration, ratio, speed, "Muxing MKV..."));
            }
        }

        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        await stderrTask.ConfigureAwait(false);

        if (process.ExitCode != 0)
        {
            string tail;
            lock (stderrLines)
            {
                tail = string.Join(Environment.NewLine, stderrLines.TakeLast(20));
            }

            throw new InvalidOperationException($"ffmpeg exited with code {process.ExitCode}:{Environment.NewLine}{tail}");
        }
    }

    private static void TryDeleteFile(string path)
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
            // Ignore cleanup errors.
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }
}
