using System.Text.RegularExpressions;
using AutoDubber.Core.Inspection;
using AutoDubber.Core.Models;
using AutoDubber.Core.Serialization;

namespace AutoDubber.Core.Batch;

/// <summary>
/// Discovers episode pairs across subfolder-per-episode or flat season directories,
/// and applies track-selection rules from a template <see cref="DubProject"/>.
/// </summary>
public static partial class EpisodeMatcher
{
    private static readonly HashSet<string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".m4v", ".avi", ".mov", ".ts", ".m2ts", ".webm"
    };

    /// <summary>
    /// Scans a season root directory supporting both per-episode subfolders (e.g. s01e01/, s08e01/)
    /// and flat directories containing matched SxxExx primary/additional video files.
    /// </summary>
    public static async Task<IReadOnlyList<BatchQueueItem>> ScanSeasonDirectoryAsync(
        string seasonDirectory,
        string? outputDirectoryOverride = null,
        FFprobeInspector? inspector = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(seasonDirectory) || !Directory.Exists(seasonDirectory))
        {
            throw new DirectoryNotFoundException($"Ordner nicht gefunden: {seasonDirectory}");
        }

        inspector ??= new FFprobeInspector();
        var items = new List<BatchQueueItem>();

        List<string> subDirs = Directory.EnumerateDirectories(seasonDirectory)
            .OrderBy(d => d, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (string dir in subDirs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            BatchQueueItem? item = await TryCreateItemFromEpisodeDirectoryAsync(
                dir, outputDirectoryOverride, inspector, cancellationToken).ConfigureAwait(false);
            if (item is not null)
            {
                items.Add(item);
            }
        }

        if (items.Count > 0)
        {
            return items;
        }

        // Fallback: flat folder with multiple SxxExx pairs
        return await ScanFlatDirectoryAsync(seasonDirectory, outputDirectoryOverride, inspector, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Pairs primary episode files from <paramref name="primaryDirectory"/> with matching additional dub files
    /// from <paramref name="additionalDirectory"/> using extracted episode keys (e.g. S01E01).
    /// </summary>
    public static async Task<IReadOnlyList<BatchQueueItem>> PairTwoDirectoriesAsync(
        string primaryDirectory,
        string additionalDirectory,
        string? outputDirectoryOverride = null,
        CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(primaryDirectory))
            throw new DirectoryNotFoundException($"Hauptordner nicht gefunden: {primaryDirectory}");
        if (!Directory.Exists(additionalDirectory))
            throw new DirectoryNotFoundException($"Zusatzordner nicht gefunden: {additionalDirectory}");

        List<string> primFiles = EnumerateMediaFiles(primaryDirectory);
        List<string> addFiles = EnumerateMediaFiles(additionalDirectory);

        var addByKey = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (string f in addFiles)
        {
            string? key = ExtractEpisodeKey(Path.GetFileNameWithoutExtension(f));
            if (key is null) continue;
            if (!addByKey.TryGetValue(key, out List<string>? list))
            {
                list = [];
                addByKey[key] = list;
            }
            list.Add(f);
        }

        var items = new List<BatchQueueItem>();
        foreach (string prim in primFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string nameNoExt = Path.GetFileNameWithoutExtension(prim);
            string? key = ExtractEpisodeKey(nameNoExt);
            List<string> matchedAdds = key is not null && addByKey.TryGetValue(key, out List<string>? hits)
                ? hits
                : [];

            items.Add(new BatchQueueItem
            {
                DisplayName = key ?? nameNoExt,
                PrimaryFilePath = prim,
                AdditionalFilePaths = matchedAdds,
                OutputMkvPath = BuildDefaultOutputPath(prim, outputDirectoryOverride, matchedAdds),
                IsSelected = matchedAdds.Count > 0
            });
        }

        return await Task.FromResult(items).ConfigureAwait(false);
    }

    /// <summary>
    /// Extracts reusable track rules from an already configured <see cref="DubProject"/>.
    /// </summary>
    public static IReadOnlyList<BatchTrackRule> ExtractTrackRules(DubProject templateProject)
    {
        ArgumentNullException.ThrowIfNull(templateProject);
        var rules = new List<BatchTrackRule>();
        var occurrenceCounter = new Dictionary<(bool FromPrimary, MediaTrackType Type), int>();

        foreach (OutputTrackConfig cfg in templateProject.OutputTracks.OrderBy(t => t.Order))
        {
            (MediaSource Source, MediaTrack Track)? resolved = templateProject.ResolveTrack(cfg);
            if (resolved is null) continue;

            bool fromPrimary = resolved.Value.Source.IsPrimary;
            MediaTrackType type = resolved.Value.Track.Type;
            var key = (fromPrimary, type);
            int occ = occurrenceCounter.GetValueOrDefault(key);
            occurrenceCounter[key] = occ + 1;

            rules.Add(new BatchTrackRule(
                FromPrimary: fromPrimary,
                TrackType: type,
                TypeOccurrenceIndex: occ,
                IsEnabled: cfg.IsEnabled,
                OutputLanguage: cfg.OutputLanguage,
                OutputTitle: cfg.OutputTitle,
                IsDefault: cfg.IsDefault,
                IsForced: cfg.IsForced,
                VolumePercent: cfg.VolumePercent));
        }

        return rules;
    }

    /// <summary>
    /// Applies <paramref name="rules"/> to a freshly populated <paramref name="targetProject"/>,
    /// matching by role (primary/additional), stream type, and occurrence order.
    /// </summary>
    public static void ApplyTrackRules(DubProject targetProject, IReadOnlyList<BatchTrackRule> rules)
    {
        if (rules.Count == 0 || targetProject.OutputTracks.Count == 0)
        {
            return;
        }

        // Index each target track by (FromPrimary, MediaTrackType, TypeOccurrenceIndex)
        var occ = new Dictionary<(bool FromPrimary, MediaTrackType Type), int>();
        var indexedTracks = new List<(OutputTrackConfig Config, bool FromPrimary, MediaTrackType Type, int OccIndex)>();

        foreach (OutputTrackConfig cfg in targetProject.OutputTracks.OrderBy(t => t.Order))
        {
            (MediaSource Source, MediaTrack Track)? resolved = targetProject.ResolveTrack(cfg);
            if (resolved is null) continue;

            bool fromPrimary = resolved.Value.Source.IsPrimary;
            MediaTrackType type = resolved.Value.Track.Type;
            var key = (fromPrimary, type);
            int idx = occ.GetValueOrDefault(key);
            occ[key] = idx + 1;

            indexedTracks.Add((cfg, fromPrimary, type, idx));
        }

        var usedIds = new HashSet<Guid>();
        var reordered = new List<OutputTrackConfig>();

        foreach (BatchTrackRule rule in rules)
        {
            (OutputTrackConfig Config, bool FromPrimary, MediaTrackType Type, int OccIndex) match = indexedTracks.FirstOrDefault(t =>
                !usedIds.Contains(t.Config.Id) &&
                t.FromPrimary == rule.FromPrimary &&
                t.Type == rule.TrackType &&
                t.OccIndex == rule.TypeOccurrenceIndex);

            if (match.Config is null) continue;

            usedIds.Add(match.Config.Id);
            match.Config.IsEnabled = rule.IsEnabled;
            match.Config.IsDefault = rule.IsDefault;
            match.Config.IsForced = rule.IsForced;
            match.Config.VolumePercent = rule.VolumePercent;
            if (!string.IsNullOrWhiteSpace(rule.OutputLanguage))
            {
                match.Config.OutputLanguage = rule.OutputLanguage;
            }
            if (!string.IsNullOrWhiteSpace(rule.OutputTitle))
            {
                match.Config.OutputTitle = rule.OutputTitle;
            }

            reordered.Add(match.Config);
        }

        // Any extra streams in this episode not covered by template rules stay disabled
        foreach (var remaining in indexedTracks.Where(t => !usedIds.Contains(t.Config.Id)))
        {
            remaining.Config.IsEnabled = false;
            remaining.Config.IsDefault = false;
            remaining.Config.IsForced = false;
            reordered.Add(remaining.Config);
        }

        targetProject.OutputTracks.Clear();
        targetProject.OutputTracks.AddRange(reordered);
        targetProject.NormalizeTrackOrder();
    }

    public static string? ExtractEpisodeKey(string fileNameOrFolder)
    {
        Match m = EpisodeRegex().Match(fileNameOrFolder);
        if (m.Success)
        {
            int season = int.Parse(m.Groups["s"].Value);
            int ep = int.Parse(m.Groups["e"].Value);
            return $"S{season:00}E{ep:00}";
        }

        Match xMatch = AltEpisodeRegex().Match(fileNameOrFolder);
        if (xMatch.Success)
        {
            int season = int.Parse(xMatch.Groups["s"].Value);
            int ep = int.Parse(xMatch.Groups["e"].Value);
            return $"S{season:00}E{ep:00}";
        }

        Match leadMatch = LeadingNumRegex().Match(fileNameOrFolder);
        if (leadMatch.Success)
        {
            int ep = int.Parse(leadMatch.Groups["e"].Value);
            return $"E{ep:00}";
        }

        return null;
    }

    internal static async Task<string> SelectPrimaryFileAsync(
        IReadOnlyList<string> candidates,
        FFprobeInspector inspector,
        CancellationToken ct)
    {
        (string path, _) = await SelectPrimaryWithMetadataAsync(candidates, inspector, ct).ConfigureAwait(false);
        return path;
    }

    internal static async Task<(string Path, MediaSource? Source)> SelectPrimaryWithMetadataAsync(
        IReadOnlyList<string> candidates,
        FFprobeInspector inspector,
        CancellationToken ct)
    {
        if (candidates.Count == 1)
        {
            MediaSource? singleSrc = null;
            try
            {
                singleSrc = await inspector.InspectAsync(candidates[0], isPrimary: true, ct).ConfigureAwait(false);
            }
            catch
            {
                // Ignore ffprobe failures on optional single candidate
            }

            return (candidates[0], singleSrc);
        }

        var scored = new List<(string Path, MediaSource? Source, long Score)>(candidates.Count);
        foreach (string path in candidates)
        {
            long score = 0;
            MediaSource? src = null;
            string? videoCodec = null;
            long pixels = 0;
            try
            {
                src = await inspector.InspectAsync(path, isPrimary: false, ct).ConfigureAwait(false);
                MediaTrack? vid = src.Tracks.FirstOrDefault(t => t.Type == MediaTrackType.Video);
                pixels = (long)(vid?.Width ?? 0) * (vid?.Height ?? 0);
                videoCodec = vid?.CodecName;
            }
            catch
            {
                // Fall back to filename + file size heuristics if ffprobe fails on one file
            }

            string fileName = Path.GetFileName(path);
            string lowerName = fileName.ToLowerInvariant();

            // Weight major resolution tiers strongly without letting small SD autocrop diffs override container/dub hints
            if (pixels >= 3840L * 1600 || lowerName.Contains("2160p")) score += 50_000_000;
            else if (pixels >= 1920L * 800 || lowerName.Contains("1080p")) score += 30_000_000;
            else if (pixels >= 1280L * 540 || lowerName.Contains("720p")) score += 15_000_000;
            else if (pixels > 0) score += 5_000_000 + (pixels / 100);

            if (GermanDubTokenRegex().IsMatch(fileName)) score -= 10_000_000;

            if (path.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase)) score += 3_000_000;
            else if (path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".m4v", StringComparison.OrdinalIgnoreCase)) score += 1_500_000;
            else if (path.EndsWith(".avi", StringComparison.OrdinalIgnoreCase)) score -= 3_000_000;

            if (videoCodec is not null)
            {
                if (videoCodec.Equals("hevc", StringComparison.OrdinalIgnoreCase) ||
                    videoCodec.Equals("av1", StringComparison.OrdinalIgnoreCase) ||
                    videoCodec.Equals("h264", StringComparison.OrdinalIgnoreCase) ||
                    videoCodec.Equals("vp9", StringComparison.OrdinalIgnoreCase))
                {
                    score += 2_000_000;
                }
                else if (videoCodec.Equals("mpeg4", StringComparison.OrdinalIgnoreCase) ||
                         videoCodec.Equals("msmpeg4", StringComparison.OrdinalIgnoreCase))
                {
                    score -= 2_000_000;
                }
            }

            score += Math.Clamp(new FileInfo(path).Length / (1024 * 1024), 0, 5_000) * 100;

            scored.Add((path, src, score));
        }

        (string bestPath, MediaSource? bestSrc, _) = scored.OrderByDescending(s => s.Score).First();
        return (bestPath, bestSrc);
    }

    private static async Task<BatchQueueItem?> TryCreateItemFromEpisodeDirectoryAsync(
        string episodeDir,
        string? outputDirectoryOverride,
        FFprobeInspector inspector,
        CancellationToken ct)
    {
        List<string> mediaFiles = EnumerateMediaFiles(episodeDir)
            .Where(f => !IsGeneratedOutputFile(f))
            .ToList();

        if (mediaFiles.Count == 0)
        {
            return null;
        }

        string? existingProject = Directory.EnumerateFiles(episodeDir, "*.autodubber.json")
            .FirstOrDefault();

        string? primary = null;
        MediaSource? primarySource = null;
        DubProject? savedProj = null;
        List<string>? additional = null;

        if (existingProject is not null)
        {
            try
            {
                (savedProj, _, _, _) = await ProjectSerializer.LoadFromFileAsync(existingProject, ct).ConfigureAwait(false);
                if (savedProj.PrimarySource is not null &&
                    ProjectSerializer.FindMissingMediaFiles(savedProj).Count == 0)
                {
                    primary = savedProj.PrimarySource.FilePath;
                    primarySource = savedProj.PrimarySource;
                    additional = savedProj.AdditionalSources
                        .Select(a => a.Source.FilePath)
                        .ToList();
                }
                else
                {
                    existingProject = null;
                    savedProj = null;
                }
            }
            catch
            {
                // Ignore corrupt or broken project file during directory scan and fall back to auto detection
                existingProject = null;
                savedProj = null;
            }
        }

        if (primary is null)
        {
            (primary, primarySource) = await SelectPrimaryWithMetadataAsync(mediaFiles, inspector, ct).ConfigureAwait(false);
            additional = mediaFiles
                .Where(f => !string.Equals(f, primary, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        additional ??= [];

        string dirName = Path.GetFileName(episodeDir);
        string epDisplay = ExtractEpisodeKey(dirName)
            ?? ExtractEpisodeKey(Path.GetFileNameWithoutExtension(primary))
            ?? dirName;

        return new BatchQueueItem
        {
            DisplayName = epDisplay,
            PrimaryFilePath = primary,
            AdditionalFilePaths = additional,
            ExistingProjectPath = existingProject,
            OutputMkvPath = BuildDefaultOutputPath(primary, outputDirectoryOverride, additional, primarySource, savedProj),
            IsSelected = additional.Count > 0 || existingProject is not null,
            StatusDetail = existingProject is not null ? "Projekt (.autodubber.json) vorhanden" : "Bereit"
        };
    }

    private static async Task<IReadOnlyList<BatchQueueItem>> ScanFlatDirectoryAsync(
        string directory,
        string? outputDirectoryOverride,
        FFprobeInspector inspector,
        CancellationToken ct)
    {
        List<string> mediaFiles = EnumerateMediaFiles(directory)
            .Where(f => !IsGeneratedOutputFile(f))
            .ToList();

        var grouped = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (string f in mediaFiles)
        {
            string key = ExtractEpisodeKey(Path.GetFileNameWithoutExtension(f)) ?? Path.GetFileNameWithoutExtension(f);
            if (!grouped.TryGetValue(key, out List<string>? list))
            {
                list = [];
                grouped[key] = list;
            }
            list.Add(f);
        }

        var items = new List<BatchQueueItem>();
        foreach ((string epKey, List<string> group) in grouped.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            (string primary, MediaSource? primarySrc) = await SelectPrimaryWithMetadataAsync(group, inspector, ct).ConfigureAwait(false);
            List<string> additional = group.Where(f => !string.Equals(f, primary, StringComparison.OrdinalIgnoreCase)).ToList();

            items.Add(new BatchQueueItem
            {
                DisplayName = epKey,
                PrimaryFilePath = primary,
                AdditionalFilePaths = additional,
                OutputMkvPath = BuildDefaultOutputPath(primary, outputDirectoryOverride, additional, primarySrc),
                IsSelected = additional.Count > 0,
                StatusDetail = additional.Count > 0 ? "Bereit" : "Keine Zusatzdatei"
            });
        }

        return items;
    }

    public static string BuildDefaultOutputPath(
        string primaryPath,
        string? outputDirectoryOverride,
        IReadOnlyList<string>? additionalPaths = null,
        MediaSource? primarySource = null,
        DubProject? project = null) =>
        SceneReleaseNamer.BuildDefaultOutputPath(
            primaryPath,
            additionalPaths,
            primarySource,
            project,
            outputDirectoryOverride);

    private static bool IsGeneratedOutputFile(string filePath) =>
        filePath.EndsWith(".dubbed.mkv", StringComparison.OrdinalIgnoreCase) ||
        filePath.EndsWith($"-{SceneReleaseNamer.DefaultReleaseGroup}.mkv", StringComparison.OrdinalIgnoreCase);

    private static List<string> EnumerateMediaFiles(string directory) =>
        Directory.EnumerateFiles(directory)
            .Where(f => MediaExtensions.Contains(Path.GetExtension(f)))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

    [GeneratedRegex(@"S(?<s>\d{1,2})\s*E(?<e>\d{1,3})", RegexOptions.IgnoreCase)]
    private static partial Regex EpisodeRegex();

    [GeneratedRegex(@"(?<s>\d{1,2})x(?<e>\d{1,3})", RegexOptions.IgnoreCase)]
    private static partial Regex AltEpisodeRegex();

    [GeneratedRegex(@"^(?<e>\d{1,3})[\s._-]+")]
    private static partial Regex LeadingNumRegex();

    [GeneratedRegex(@"(^|[\s._\-\[\(])(german|deutsch|ger|deu|dl|dub|dubbed)([\s._\-\]\)]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex GermanDubTokenRegex();
}
