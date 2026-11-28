using System.Diagnostics;
using System.Text.RegularExpressions;

namespace AutoDubber.Core.Tools;

/// <summary>
/// Resolved paths and detected capabilities for external media binaries.
/// </summary>
public sealed record ToolEnvironmentInfo(
    string? FfmpegPath,
    string? FfprobePath,
    string? FfmpegVersion,
    string? FfprobeVersion,
    bool HasRubberband,
    bool HasLibAss)
{
    public bool IsReady => !string.IsNullOrWhiteSpace(FfmpegPath) && !string.IsNullOrWhiteSpace(FfprobePath);
}

/// <summary>
/// Resolves cross-platform CLI tools (ffmpeg, ffprobe) from PATH or explicit overrides and checks capabilities.
/// </summary>
public static partial class ToolLocator
{
    private static readonly Regex VersionRegex = MyVersionRegex();

    /// <summary>
    /// Returns the managed user-local folder where AutoDubber stores optional downloaded ffmpeg/ffprobe binaries.
    /// </summary>
    public static string GetManagedToolsDirectory()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            localAppData = Path.GetTempPath();
        }

        return Path.Combine(localAppData, "AutoDubber", "tools");
    }

    /// <summary>
    /// Searches for an executable next to the running application, in the managed tools folder,
    /// and in the current PATH (or validates an explicit override path).
    /// </summary>
    public static string? FindExecutable(string toolName, string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return File.Exists(explicitPath) ? Path.GetFullPath(explicitPath) : null;
        }

        if (string.IsNullOrWhiteSpace(toolName))
        {
            return null;
        }

        string[] candidates = BuildPlatformCandidates(toolName);
        var searchDirs = new List<string>();

        // 1. Next to AutoDubber.exe (portable or manually placed)
        string baseDir = AppContext.BaseDirectory;
        if (!string.IsNullOrWhiteSpace(baseDir))
        {
            searchDirs.Add(baseDir);
            searchDirs.Add(Path.Combine(baseDir, "ffmpeg"));
            searchDirs.Add(Path.Combine(baseDir, "ffmpeg", "bin"));
            searchDirs.Add(Path.Combine(baseDir, "tools"));
        }

        // 2. Managed AutoDubber tools folder (%LOCALAPPDATA%\AutoDubber\tools)
        string managedDir = GetManagedToolsDirectory();
        searchDirs.Add(managedDir);
        searchDirs.Add(Path.Combine(managedDir, "bin"));

        // 3. System PATH
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            searchDirs.AddRange(pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        foreach (string directory in searchDirs)
        {
            string cleanDir = directory.Trim('"');
            if (string.IsNullOrWhiteSpace(cleanDir) || !Directory.Exists(cleanDir))
            {
                continue;
            }

            foreach (string candidate in candidates)
            {
                string fullPath = Path.Combine(cleanDir, candidate);
                if (File.Exists(fullPath))
                {
                    return fullPath;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Probes ffmpeg and ffprobe availability, version strings, and compiled filter support.
    /// </summary>
    public static async Task<ToolEnvironmentInfo> ProbeEnvironmentAsync(
        string? ffmpegOverride = null,
        string? ffprobeOverride = null,
        CancellationToken cancellationToken = default)
    {
        string? ffmpegPath = FindExecutable("ffmpeg", ffmpegOverride);
        string? ffprobePath = FindExecutable("ffprobe", ffprobeOverride);

        string? ffmpegBanner = ffmpegPath is not null
            ? await ReadVersionBannerAsync(ffmpegPath, cancellationToken).ConfigureAwait(false)
            : null;
        string? ffprobeBanner = ffprobePath is not null
            ? await ReadVersionBannerAsync(ffprobePath, cancellationToken).ConfigureAwait(false)
            : null;

        return new ToolEnvironmentInfo(
            FfmpegPath: ffmpegPath,
            FfprobePath: ffprobePath,
            FfmpegVersion: ExtractVersion(ffmpegBanner),
            FfprobeVersion: ExtractVersion(ffprobeBanner),
            HasRubberband: ffmpegBanner?.Contains("--enable-librubberband", StringComparison.OrdinalIgnoreCase) == true,
            HasLibAss: ffmpegBanner?.Contains("--enable-libass", StringComparison.OrdinalIgnoreCase) == true);
    }

    internal static string? ExtractVersion(string? banner)
    {
        if (string.IsNullOrWhiteSpace(banner))
        {
            return null;
        }

        Match match = VersionRegex.Match(banner);
        return match.Success ? match.Groups[1].Value : null;
    }

    private static string[] BuildPlatformCandidates(string toolName)
    {
        if (!OperatingSystem.IsWindows())
        {
            return [toolName];
        }

        if (Path.HasExtension(toolName))
        {
            return [toolName];
        }

        string pathExt = Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT";
        string[] extensions = pathExt.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var list = new List<string>(extensions.Length + 1) { toolName };
        foreach (string ext in extensions)
        {
            list.Add(toolName + ext.ToLowerInvariant());
        }

        return [.. list];
    }

    private static async Task<string?> ReadVersionBannerAsync(string executablePath, CancellationToken cancellationToken)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = executablePath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        process.StartInfo.ArgumentList.Add("-version");

        if (!process.Start())
        {
            return null;
        }

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        string stdout = await stdoutTask.ConfigureAwait(false);
        _ = await stderrTask.ConfigureAwait(false);

        return process.ExitCode == 0 ? stdout : null;
    }

    [GeneratedRegex(@"(?:ffmpeg|ffprobe)\s+version\s+([^\s]+)", RegexOptions.IgnoreCase)]
    private static partial Regex MyVersionRegex();
}
