using System.Text.Json;
using System.Text.Json.Serialization;
using AutoDubber.Core.Models;
using AutoDubber.Core.Pipeline;

namespace AutoDubber.Core.Serialization;

/// <summary>
/// Full serializable snapshot of an AutoDubber workspace (.autodubber.json).
/// </summary>
public sealed record DubProjectDocument(
    int SchemaVersion,
    MediaSource? PrimarySource,
    IReadOnlyList<AdditionalSourceSnapshot> AdditionalSources,
    IReadOnlyList<OutputTrackConfig> OutputTracks,
    AudioExportOptions AudioOptions,
    bool CopyChapters,
    string? LastOutputPath);

public sealed record AdditionalSourceSnapshot(
    MediaSource Source,
    SyncSettings Sync);

/// <summary>
/// Saves and loads <see cref="DubProject"/> state as human-readable JSON (.autodubber.json).
/// </summary>
public static class ProjectSerializer
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string Serialize(
        DubProject project,
        AudioExportOptions? audioOptions = null,
        bool copyChapters = true,
        string? lastOutputPath = null,
        string? projectFilePath = null)
    {
        ArgumentNullException.ThrowIfNull(project);

        string? projectDir = !string.IsNullOrWhiteSpace(projectFilePath)
            ? Path.GetDirectoryName(Path.GetFullPath(projectFilePath))
            : null;
        string? primaryDir = project.PrimarySource is { } prim && !string.IsNullOrWhiteSpace(prim.FilePath)
            ? Path.GetDirectoryName(ResolveFullPath(prim.FilePath, projectDir))
            : null;

        bool storeRelative = !string.IsNullOrWhiteSpace(projectDir)
            && !string.IsNullOrWhiteSpace(primaryDir)
            && AreSameDirectory(projectDir, primaryDir);

        MediaSource? primaryForDoc = project.PrimarySource is { } p
            ? p with { FilePath = FormatRequiredPathForStorage(p.FilePath, projectDir, storeRelative) }
            : null;

        List<AdditionalSourceSnapshot> additionalForDoc = project.AdditionalSources
            .Select(a => new AdditionalSourceSnapshot(
                a.Source with { FilePath = FormatRequiredPathForStorage(a.Source.FilePath, projectDir, storeRelative) },
                a.Sync))
            .ToList();

        string? storedOutPath = FormatNullablePathForStorage(lastOutputPath, projectDir, storeRelative);

        var doc = new DubProjectDocument(
            SchemaVersion: 1,
            PrimarySource: primaryForDoc,
            AdditionalSources: additionalForDoc,
            OutputTracks: project.OutputTracks
                .OrderBy(t => t.Order)
                .ToList(),
            AudioOptions: audioOptions ?? AudioExportOptions.Default,
            CopyChapters: copyChapters,
            LastOutputPath: storedOutPath);

        return JsonSerializer.Serialize(doc, JsonOptions);
    }

    public static async Task SaveToFileAsync(
        string filePath,
        DubProject project,
        AudioExportOptions? audioOptions = null,
        bool copyChapters = true,
        string? lastOutputPath = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("File path must not be empty.", nameof(filePath));
        }

        string json = Serialize(project, audioOptions, copyChapters, lastOutputPath, projectFilePath: filePath);
        await File.WriteAllTextAsync(filePath, json, cancellationToken).ConfigureAwait(false);
    }

    public static (DubProject Project, AudioExportOptions AudioOptions, bool CopyChapters, string? LastOutputPath) Deserialize(
        string json,
        string? projectFilePath = null)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new ArgumentException("Project JSON must not be empty.", nameof(json));
        }

        DubProjectDocument doc = JsonSerializer.Deserialize<DubProjectDocument>(json, JsonOptions)
            ?? throw new InvalidDataException("Unable to deserialize AutoDubber project JSON.");

        string? projectDir = !string.IsNullOrWhiteSpace(projectFilePath)
            ? Path.GetDirectoryName(Path.GetFullPath(projectFilePath))
            : null;

        var project = new DubProject();
        if (doc.PrimarySource is not null)
        {
            MediaSource resolvedPrimary = doc.PrimarySource with
            {
                FilePath = ResolveRequiredPathFromStorage(doc.PrimarySource.FilePath, projectDir)
            };
            project.SetPrimarySource(resolvedPrimary, autoSelectAllTracks: false);
        }

        foreach (AdditionalSourceSnapshot add in doc.AdditionalSources)
        {
            MediaSource resolvedAdditional = add.Source with
            {
                FilePath = ResolveRequiredPathFromStorage(add.Source.FilePath, projectDir)
            };
            project.AddAdditionalSource(resolvedAdditional, add.Sync, autoSelectAudioAndSubtitles: false);
        }

        project.OutputTracks.Clear();
        project.OutputTracks.AddRange(doc.OutputTracks.OrderBy(t => t.Order));
        project.NormalizeTrackOrder();

        string? resolvedOutPath = ResolveNullablePathFromStorage(doc.LastOutputPath, projectDir);
        return (project, doc.AudioOptions ?? AudioExportOptions.Default, doc.CopyChapters, resolvedOutPath);
    }

    public static async Task<(DubProject Project, AudioExportOptions AudioOptions, bool CopyChapters, string? LastOutputPath)> LoadFromFileAsync(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("File path must not be empty.", nameof(filePath));
        }

        string json = await File.ReadAllTextAsync(filePath, cancellationToken).ConfigureAwait(false);
        return Deserialize(json, projectFilePath: filePath);
    }

    private static string ResolveFullPath(string path, string? baseDir)
    {
        string normalized = NormalizeSeparators(path);
        return !string.IsNullOrWhiteSpace(baseDir) && !Path.IsPathRooted(normalized)
            ? Path.GetFullPath(Path.Combine(baseDir, normalized))
            : Path.GetFullPath(normalized);
    }

    private static string FormatRequiredPathForStorage(string rawPath, string? projectDir, bool storeRelative)
    {
        if (string.IsNullOrWhiteSpace(rawPath) || string.IsNullOrWhiteSpace(projectDir))
        {
            return rawPath;
        }

        string fullPath = ResolveFullPath(rawPath, projectDir);
        return storeRelative ? Path.GetRelativePath(projectDir, fullPath) : fullPath;
    }

    private static string? FormatNullablePathForStorage(string? rawPath, string? projectDir, bool storeRelative) =>
        string.IsNullOrWhiteSpace(rawPath)
            ? rawPath
            : FormatRequiredPathForStorage(rawPath, projectDir, storeRelative);

    private static string ResolveRequiredPathFromStorage(string storedPath, string? projectDir)
    {
        if (string.IsNullOrWhiteSpace(storedPath) || string.IsNullOrWhiteSpace(projectDir))
        {
            return storedPath;
        }

        string normalized = NormalizeSeparators(storedPath);
        return Path.IsPathRooted(normalized)
            ? Path.GetFullPath(normalized)
            : Path.GetFullPath(Path.Combine(projectDir, normalized));
    }

    private static string? ResolveNullablePathFromStorage(string? storedPath, string? projectDir) =>
        string.IsNullOrWhiteSpace(storedPath)
            ? storedPath
            : ResolveRequiredPathFromStorage(storedPath, projectDir);

    private static string NormalizeSeparators(string path) =>
        path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);

    private static bool AreSameDirectory(string dirA, string dirB)
    {
        string a = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dirA));
        string b = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dirB));
        StringComparison cmp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(a, b, cmp);
    }

    /// <summary>
    /// Returns all media file paths referenced by <paramref name="project"/> that do not exist on disk.
    /// </summary>
    public static IReadOnlyList<string> FindMissingMediaFiles(DubProject project)
    {
        ArgumentNullException.ThrowIfNull(project);

        var missing = new List<string>();
        if (project.PrimarySource is not null &&
            (string.IsNullOrWhiteSpace(project.PrimarySource.FilePath) || !File.Exists(project.PrimarySource.FilePath)))
        {
            missing.Add(project.PrimarySource.FilePath);
        }

        foreach (AdditionalMediaSource add in project.AdditionalSources)
        {
            if (string.IsNullOrWhiteSpace(add.Source.FilePath) || !File.Exists(add.Source.FilePath))
            {
                missing.Add(add.Source.FilePath);
            }
        }

        return missing;
    }

    /// <summary>
    /// Removes any additional sources (and their output tracks) whose underlying media files no longer exist on disk.
    /// </summary>
    public static int RemoveMissingAdditionalSources(DubProject project)
    {
        ArgumentNullException.ThrowIfNull(project);

        List<Guid> missingIds = project.AdditionalSources
            .Where(a => string.IsNullOrWhiteSpace(a.Source.FilePath) || !File.Exists(a.Source.FilePath))
            .Select(a => a.Source.Id)
            .ToList();

        foreach (Guid id in missingIds)
        {
            project.RemoveAdditionalSource(id);
        }

        return missingIds.Count;
    }
}
