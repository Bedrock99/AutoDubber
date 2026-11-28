using System.Text;
using System.Text.RegularExpressions;
using AutoDubber.Core.Models;

namespace AutoDubber.Core.Batch;

/// <summary>
/// Builds standardized scene-release style MKV filenames
/// (e.g. Series.Name.S01E01.GERMAN.DL.1080p.WEB-DL.x264-AutoDubber.mkv).
/// </summary>
public static partial class SceneReleaseNamer
{
    public const string DefaultReleaseGroup = "AutoDubber";

    private static readonly HashSet<string> GenericFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "files", "downloads", "download", "videos", "video", "movies", "movie",
        "filme", "film", "serien", "series", "tv", "output", "out", "master",
        "dub", "dubbed", "temp", "tmp", "desktop", "documents", "users"
    };

    public static string BuildDefaultOutputPath(
        string primaryPath,
        IReadOnlyList<string>? additionalPaths = null,
        MediaSource? primarySource = null,
        DubProject? project = null,
        string? outputDirectoryOverride = null,
        string releaseGroup = DefaultReleaseGroup)
    {
        if (string.IsNullOrWhiteSpace(primaryPath))
        {
            return string.Empty;
        }

        string targetDir = !string.IsNullOrWhiteSpace(outputDirectoryOverride)
            ? outputDirectoryOverride
            : (Path.GetDirectoryName(primaryPath) ?? string.Empty);

        string fileName = BuildSceneFileName(
            primaryPath,
            additionalPaths ?? [],
            primarySource ?? project?.PrimarySource,
            project,
            releaseGroup);

        return Path.Combine(targetDir, fileName);
    }

    public static string BuildSceneFileName(
        string primaryPath,
        IReadOnlyList<string> additionalPaths,
        MediaSource? primarySource = null,
        DubProject? project = null,
        string releaseGroup = DefaultReleaseGroup)
    {
        string primaryName = Path.GetFileNameWithoutExtension(primaryPath);
        string? episodeKey = FindBestEpisodeKey(primaryPath, additionalPaths);
        string title = ExtractCleanTitle(primaryPath, additionalPaths, episodeKey);
        string? languageTag = ResolveLanguageTag(project, additionalPaths);
        string? resolutionTag = ResolveResolutionTag(primarySource, primaryName);
        string? sourceTag = ResolveSourceTag(primaryName);
        string? codecTag = ResolveVideoCodecTag(primarySource, primaryName);

        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(title)) parts.Add(title);
        if (!string.IsNullOrWhiteSpace(episodeKey)) parts.Add(episodeKey);
        if (!string.IsNullOrWhiteSpace(languageTag)) parts.Add(languageTag);
        if (!string.IsNullOrWhiteSpace(resolutionTag)) parts.Add(resolutionTag);
        if (!string.IsNullOrWhiteSpace(sourceTag)) parts.Add(sourceTag);
        if (!string.IsNullOrWhiteSpace(codecTag)) parts.Add(codecTag);

        string stem = parts.Count > 0 ? string.Join('.', parts) : SanitizeDotTokens(primaryName);
        if (string.IsNullOrWhiteSpace(stem))
        {
            stem = "AutoDubber.Output";
        }

        string cleanGroup = SanitizeToken(releaseGroup);
        string finalName = string.IsNullOrWhiteSpace(cleanGroup)
            ? $"{stem}.mkv"
            : $"{stem}-{cleanGroup}.mkv";

        return StripInvalidFileChars(finalName);
    }

    private static string? FindBestEpisodeKey(string primaryPath, IReadOnlyList<string> additionalPaths)
    {
        // Prefer full SxxExx over plain Exx across primary, additional files, and parent episode folder
        List<string?> candidates =
        [
            EpisodeMatcher.ExtractEpisodeKey(Path.GetFileNameWithoutExtension(primaryPath)),
            .. additionalPaths.Select(p => EpisodeMatcher.ExtractEpisodeKey(Path.GetFileNameWithoutExtension(p))),
            EpisodeMatcher.ExtractEpisodeKey(Path.GetFileName(Path.GetDirectoryName(primaryPath) ?? string.Empty))
        ];

        string? fullSeasonEp = candidates.FirstOrDefault(k => k is not null && k.StartsWith('S'));
        if (fullSeasonEp is not null)
        {
            return fullSeasonEp;
        }

        return candidates.FirstOrDefault(k => !string.IsNullOrWhiteSpace(k));
    }

    private static string ExtractCleanTitle(
        string primaryPath,
        IReadOnlyList<string> additionalPaths,
        string? episodeKey)
    {
        // 1. Check primary filename before SxxExx / SxEE marker
        string primaryName = Path.GetFileNameWithoutExtension(primaryPath);
        string? fromPrimary = ExtractTitleBeforeEpisodeMarker(primaryName);
        if (!string.IsNullOrWhiteSpace(fromPrimary))
        {
            return fromPrimary;
        }

        // 2. Check additional filenames before SxxExx / SxEE marker (handles "01 Pilot.mkv" + "Show.S01E01...")
        foreach (string addPath in additionalPaths)
        {
            string? fromAdd = ExtractTitleBeforeEpisodeMarker(Path.GetFileNameWithoutExtension(addPath));
            if (!string.IsNullOrWhiteSpace(fromAdd))
            {
                return fromAdd;
            }
        }

        // 3. For episodes inside a series root (e.g. .../Example.Series/s01e01/01 Pilot.mkv)
        string? parentDir = Path.GetDirectoryName(primaryPath);
        string? parentName = parentDir is not null ? Path.GetFileName(parentDir) : null;
        if (!string.IsNullOrWhiteSpace(parentName) && EpisodeMatcher.ExtractEpisodeKey(parentName) is not null)
        {
            string? grandParentDir = Path.GetDirectoryName(parentDir);
            string? grandParentName = grandParentDir is not null ? Path.GetFileName(grandParentDir) : null;
            if (IsMeaningfulTitleFolder(grandParentName))
            {
                string cleaned = SanitizeDotTokens(SeasonFolderStripRegex().Replace(grandParentName!, string.Empty));
                if (!string.IsNullOrWhiteSpace(cleaned))
                {
                    return cleaned;
                }
            }
        }
        else if (episodeKey is not null && IsMeaningfulTitleFolder(parentName))
        {
            string cleaned = SanitizeDotTokens(SeasonFolderStripRegex().Replace(parentName!, string.Empty));
            if (!string.IsNullOrWhiteSpace(cleaned))
            {
                return cleaned;
            }
        }

        // 4. Standalone movie or unkeyed file: strip trailing release metadata tokens from filename
        string stripped = TrailingReleaseNoiseRegex().Replace(primaryName, string.Empty);
        stripped = LeadingEpNumberRegex().Replace(stripped, string.Empty);
        string fallback = SanitizeDotTokens(stripped);
        return string.IsNullOrWhiteSpace(fallback) ? SanitizeDotTokens(primaryName) : fallback;
    }

    private static string? ExtractTitleBeforeEpisodeMarker(string fileNameNoExt)
    {
        Match m = EpisodeBoundaryRegex().Match(fileNameNoExt);
        if (!m.Success || m.Index <= 1)
        {
            return null;
        }

        string prefix = fileNameNoExt[..m.Index];
        string cleaned = SanitizeDotTokens(prefix);
        return cleaned.Length >= 2 ? cleaned : null;
    }

    private static bool IsMeaningfulTitleFolder(string? folderName) =>
        !string.IsNullOrWhiteSpace(folderName) &&
        !GenericFolderNames.Contains(folderName.Trim()) &&
        folderName.Trim().Length >= 2;

    private static string? ResolveLanguageTag(DubProject? project, IReadOnlyList<string> additionalPaths)
    {
        if (project is not null)
        {
            List<string> langs = project.OutputTracks
                .Where(t => t.IsEnabled)
                .OrderBy(t => t.Order)
                .Select(t => (Config: t, Resolved: project.ResolveTrack(t)))
                .Where(x => x.Resolved is { Track.Type: MediaTrackType.Audio })
                .Select(x => NormalizeIso3(x.Config.OutputLanguage ?? x.Resolved!.Value.Track.Language))
                .ToList();

            if (langs.Count == 0)
            {
                return null;
            }

            bool hasGerman = langs.Any(l => l is "deu" or "ger");
            if (hasGerman)
            {
                bool hasOtherAudio = langs.Count > 1 && langs.Any(l => l is not ("deu" or "ger"));
                return hasOtherAudio || langs.Count > 1 ? "GERMAN.DL" : "GERMAN";
            }

            List<string> distinct = langs.Where(l => l != "und").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (distinct.Count > 1)
            {
                return "MULTI";
            }

            if (distinct.Count == 1)
            {
                return MapIso3ToSceneTag(distinct[0]);
            }

            return null;
        }

        if (additionalPaths.Count > 0)
        {
            bool anyGermanAdd = additionalPaths.Any(p => GermanDubHintRegex().IsMatch(Path.GetFileName(p)));
            return anyGermanAdd ? "GERMAN.DL" : "DL";
        }

        return null;
    }

    private static string? ResolveResolutionTag(MediaSource? primarySource, string primaryName)
    {
        MediaTrack? vid = primarySource?.Tracks.FirstOrDefault(t => t.Type == MediaTrackType.Video);
        if (vid is { Width: > 0 } or { Height: > 0 })
        {
            int w = vid.Width ?? 0;
            int h = vid.Height ?? 0;
            if (w >= 3800 || h >= 2000) return "2160p";
            if (w >= 1880 || h >= 1000) return "1080p";
            if (w >= 1240 || h >= 680) return "720p";
            return null; // SD releases normally omit resolution (or rely on WEB-DL/HDTV/etc.)
        }

        if (Regex.IsMatch(primaryName, @"\b2160p\b", RegexOptions.IgnoreCase)) return "2160p";
        if (Regex.IsMatch(primaryName, @"\b1080p\b", RegexOptions.IgnoreCase)) return "1080p";
        if (Regex.IsMatch(primaryName, @"\b720p\b", RegexOptions.IgnoreCase)) return "720p";
        return null;
    }

    private static string? ResolveSourceTag(string primaryName)
    {
        if (Regex.IsMatch(primaryName, @"\bWEB[\s._-]?DL\b", RegexOptions.IgnoreCase)) return "WEB-DL";
        if (Regex.IsMatch(primaryName, @"\bWEBRip\b", RegexOptions.IgnoreCase)) return "WEBRip";
        if (Regex.IsMatch(primaryName, @"\bBlu[\s._-]?Ray\b|\bBDRip\b|\bBRRip\b", RegexOptions.IgnoreCase)) return "BluRay";
        if (Regex.IsMatch(primaryName, @"\bHDTV\b", RegexOptions.IgnoreCase)) return "HDTV";
        if (Regex.IsMatch(primaryName, @"\biTunesSD\b", RegexOptions.IgnoreCase)) return "iTunesSD";
        if (Regex.IsMatch(primaryName, @"\bDVDRip\b", RegexOptions.IgnoreCase)) return "DVDRip";
        if (Regex.IsMatch(primaryName, @"\bWEB\b", RegexOptions.IgnoreCase)) return "WEB";
        return null;
    }

    private static string? ResolveVideoCodecTag(MediaSource? primarySource, string primaryName)
    {
        string? codec = primarySource?.Tracks.FirstOrDefault(t => t.Type == MediaTrackType.Video)?.CodecName;
        if (!string.IsNullOrWhiteSpace(codec))
        {
            if (codec.Equals("h264", StringComparison.OrdinalIgnoreCase) ||
                codec.Equals("avc", StringComparison.OrdinalIgnoreCase))
            {
                return "x264";
            }

            if (codec.Equals("hevc", StringComparison.OrdinalIgnoreCase) ||
                codec.Equals("h265", StringComparison.OrdinalIgnoreCase))
            {
                return "x265";
            }

            if (codec.Equals("av1", StringComparison.OrdinalIgnoreCase))
            {
                return "AV1";
            }

            if (codec.Equals("mpeg4", StringComparison.OrdinalIgnoreCase) ||
                codec.Equals("msmpeg4", StringComparison.OrdinalIgnoreCase))
            {
                return "XviD";
            }
        }

        if (Regex.IsMatch(primaryName, @"\b(x264|h\.?264|avc)\b", RegexOptions.IgnoreCase)) return "x264";
        if (Regex.IsMatch(primaryName, @"\b(x265|h\.?265|hevc)\b", RegexOptions.IgnoreCase)) return "x265";
        if (Regex.IsMatch(primaryName, @"\bav1\b", RegexOptions.IgnoreCase)) return "AV1";
        if (Regex.IsMatch(primaryName, @"\b(xvid|divx)\b", RegexOptions.IgnoreCase)) return "XviD";
        return null;
    }

    private static string NormalizeIso3(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return "und";
        string c = code.Trim().ToLowerInvariant();
        return c switch
        {
            "de" or "ger" or "deu" => "deu",
            "en" or "eng" => "eng",
            "ja" or "jpn" => "jpn",
            "es" or "spa" => "spa",
            "ru" or "rus" => "rus",
            "fr" or "fre" or "fra" => "fra",
            "it" or "ita" => "ita",
            _ => c
        };
    }

    private static string? MapIso3ToSceneTag(string iso3) => iso3 switch
    {
        "deu" => "GERMAN",
        "eng" => "ENGLISH",
        "jpn" => "JAPANESE",
        "spa" => "SPANISH",
        "rus" => "RUSSIAN",
        "fra" => "FRENCH",
        "ita" => "ITALIAN",
        _ when iso3.Length == 3 => iso3.ToUpperInvariant(),
        _ => null
    };

    private static string SanitizeDotTokens(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string[] tokens = TokenSplitRegex().Split(raw.Trim())
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .ToArray();
        return string.Join('.', tokens);
    }

    private static string SanitizeToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        return Regex.Replace(raw.Trim(), @"[^A-Za-z0-9]+", string.Empty);
    }

    private static string StripInvalidFileChars(string fileName)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(fileName.Length);
        foreach (char c in fileName)
        {
            if (!invalid.Contains(c))
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    [GeneratedRegex(@"(^|[\s._\-\[\(])(S\d{1,2}\s*E\d{1,3}|\d{1,2}x\d{1,3})", RegexOptions.IgnoreCase)]
    private static partial Regex EpisodeBoundaryRegex();

    [GeneratedRegex(@"^(Season|Staffel)\s*\d+$", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonFolderStripRegex();

    [GeneratedRegex(@"^(\d{1,3})[\s._-]+")]
    private static partial Regex LeadingEpNumberRegex();

    [GeneratedRegex(@"([\s._\-\(\[]+(2160p|1080p|720p|480p|WEB[\s._-]?DL|WEBRip|Blu[\s._-]?Ray|HDTV|iTunes\w*|x264|x265|H\.?264|H\.?265|HEVC|AV1|XviD|GERMAN|ENGLISH|DL|MULTI).*)$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingReleaseNoiseRegex();

    [GeneratedRegex(@"(^|[\s._\-\[\(])(german|deutsch|ger|deu|dl|dub|dubbed)([\s._\-\]\)]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex GermanDubHintRegex();

    [GeneratedRegex(@"[\s._\-/\\:()\[\]]+")]
    private static partial Regex TokenSplitRegex();
}
