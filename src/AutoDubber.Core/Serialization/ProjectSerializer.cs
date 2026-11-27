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
        string? lastOutputPath = null)
    {
        ArgumentNullException.ThrowIfNull(project);

        var doc = new DubProjectDocument(
            SchemaVersion: 1,
            PrimarySource: project.PrimarySource,
            AdditionalSources: project.AdditionalSources
                .Select(a => new AdditionalSourceSnapshot(a.Source, a.Sync))
                .ToList(),
            OutputTracks: project.OutputTracks
                .OrderBy(t => t.Order)
                .ToList(),
            AudioOptions: audioOptions ?? AudioExportOptions.Default,
            CopyChapters: copyChapters,
            LastOutputPath: lastOutputPath);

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

        string json = Serialize(project, audioOptions, copyChapters, lastOutputPath);
        await File.WriteAllTextAsync(filePath, json, cancellationToken).ConfigureAwait(false);
    }

    public static (DubProject Project, AudioExportOptions AudioOptions, bool CopyChapters, string? LastOutputPath) Deserialize(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new ArgumentException("Project JSON must not be empty.", nameof(json));
        }

        DubProjectDocument doc = JsonSerializer.Deserialize<DubProjectDocument>(json, JsonOptions)
            ?? throw new InvalidDataException("Unable to deserialize AutoDubber project JSON.");

        var project = new DubProject();
        if (doc.PrimarySource is not null)
        {
            project.SetPrimarySource(doc.PrimarySource, autoSelectAllTracks: false);
        }

        foreach (AdditionalSourceSnapshot add in doc.AdditionalSources)
        {
            project.AddAdditionalSource(add.Source, add.Sync, autoSelectAudioAndSubtitles: false);
        }

        project.OutputTracks.Clear();
        project.OutputTracks.AddRange(doc.OutputTracks.OrderBy(t => t.Order));
        project.NormalizeTrackOrder();

        return (project, doc.AudioOptions ?? AudioExportOptions.Default, doc.CopyChapters, doc.LastOutputPath);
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
        return Deserialize(json);
    }
}
