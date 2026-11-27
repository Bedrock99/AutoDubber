using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using AutoDubber.Core.Models;
using AutoDubber.Core.Tools;

namespace AutoDubber.Core.Inspection;

/// <summary>
/// Inspects media files via ffprobe and maps streams, metadata, dispositions, and chapters into <see cref="MediaSource"/>.
/// </summary>
public sealed class FFprobeInspector
{
    private readonly string _ffprobePath;

    public FFprobeInspector(string? ffprobePathOverride = null)
    {
        _ffprobePath = ToolLocator.FindExecutable("ffprobe", ffprobePathOverride)
            ?? throw new FileNotFoundException(
                "ffprobe executable was not found in PATH or at the configured override path.");
    }

    /// <summary>
    /// Executes ffprobe on <paramref name="filePath"/> and returns the parsed <see cref="MediaSource"/>.
    /// </summary>
    public async Task<MediaSource> InspectAsync(
        string filePath,
        bool isPrimary = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("File path must not be empty.", nameof(filePath));
        }

        string fullPath = Path.GetFullPath(filePath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Media file not found: {fullPath}", fullPath);
        }

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = _ffprobePath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        process.StartInfo.ArgumentList.Add("-v");
        process.StartInfo.ArgumentList.Add("quiet");
        process.StartInfo.ArgumentList.Add("-print_format");
        process.StartInfo.ArgumentList.Add("json");
        process.StartInfo.ArgumentList.Add("-show_format");
        process.StartInfo.ArgumentList.Add("-show_streams");
        process.StartInfo.ArgumentList.Add("-show_chapters");
        process.StartInfo.ArgumentList.Add(fullPath);

        if (!process.Start())
        {
            throw new InvalidOperationException("Failed to start ffprobe process.");
        }

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        string stdout = await stdoutTask.ConfigureAwait(false);
        string stderr = await stderrTask.ConfigureAwait(false);

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"ffprobe exited with code {process.ExitCode} for '{fullPath}': {stderr}".Trim());
        }

        return ParseJson(stdout, fullPath, isPrimary);
    }

    /// <summary>
    /// Parses raw ffprobe JSON output into a <see cref="MediaSource"/>.
    /// </summary>
    public static MediaSource ParseJson(string json, string filePath, bool isPrimary = false)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new ArgumentException("ffprobe JSON output is empty.", nameof(json));
        }

        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;

        (string formatName, TimeSpan? formatDuration, long? fileSize, long? formatBitRate) = ParseFormat(root);
        IReadOnlyList<MediaTrack> tracks = ParseStreams(root);
        IReadOnlyList<MediaChapter> chapters = ParseChapters(root);

        return new MediaSource(
            Id: Guid.NewGuid(),
            FilePath: filePath,
            IsPrimary: isPrimary,
            FormatName: formatName,
            Duration: formatDuration,
            FileSizeBytes: fileSize,
            BitRate: formatBitRate,
            Tracks: tracks,
            Chapters: chapters);
    }

    private static (string FormatName, TimeSpan? Duration, long? Size, long? BitRate) ParseFormat(JsonElement root)
    {
        if (!root.TryGetProperty("format", out JsonElement format) || format.ValueKind != JsonValueKind.Object)
        {
            return ("unknown", null, null, null);
        }

        string formatName = GetString(format, "format_name") ?? "unknown";
        TimeSpan? duration = ParseDurationSeconds(format, "duration");
        long? size = ParseLong(format, "size");
        long? bitRate = ParseLong(format, "bit_rate");

        return (formatName, duration, size, bitRate);
    }

    private static IReadOnlyList<MediaTrack> ParseStreams(JsonElement root)
    {
        if (!root.TryGetProperty("streams", out JsonElement streams) || streams.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var tracks = new List<MediaTrack>();
        var typeCounters = new Dictionary<MediaTrackType, int>();

        foreach (JsonElement stream in streams.EnumerateArray())
        {
            int streamIndex = ParseInt(stream, "index") ?? tracks.Count;
            MediaTrackType trackType = ParseTrackType(GetString(stream, "codec_type"));

            int typeIndex = typeCounters.GetValueOrDefault(trackType);
            typeCounters[trackType] = typeIndex + 1;

            Dictionary<string, string>? tags = ReadTags(stream);
            TrackDisposition disposition = ParseDisposition(stream);

            string? avgFpsRaw = GetString(stream, "avg_frame_rate");
            string? rFpsRaw = GetString(stream, "r_frame_rate");
            double? fps = ParseFrameRate(avgFpsRaw) ?? ParseFrameRate(rFpsRaw);
            string? fpsRaw = ParseFrameRate(avgFpsRaw) is not null ? avgFpsRaw : rFpsRaw;

            TimeSpan? duration = ParseDurationSeconds(stream, "duration")
                ?? ParseTagDuration(GetTag(tags, "DURATION"));

            long? bitRate = ParseLong(stream, "bit_rate")
                ?? ParseLongString(GetTag(tags, "BPS"));

            tracks.Add(new MediaTrack(
                StreamIndex: streamIndex,
                TypeStreamIndex: typeIndex,
                Type: trackType,
                CodecName: GetString(stream, "codec_name") ?? "unknown",
                CodecLongName: GetString(stream, "codec_long_name"),
                Profile: GetString(stream, "profile"),
                Language: GetTag(tags, "language"),
                Title: GetTag(tags, "title"),
                Width: ParseInt(stream, "width"),
                Height: ParseInt(stream, "height"),
                FrameRateRaw: fpsRaw,
                FrameRate: fps,
                SampleRate: ParseInt(stream, "sample_rate"),
                Channels: ParseInt(stream, "channels"),
                ChannelLayout: GetString(stream, "channel_layout"),
                BitRate: bitRate,
                Duration: duration,
                Disposition: disposition));
        }

        return tracks;
    }

    private static IReadOnlyList<MediaChapter> ParseChapters(JsonElement root)
    {
        if (!root.TryGetProperty("chapters", out JsonElement chapters) || chapters.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var result = new List<MediaChapter>();
        foreach (JsonElement chapter in chapters.EnumerateArray())
        {
            long id = ParseLong(chapter, "id") ?? result.Count;
            TimeSpan start = ParseDurationSeconds(chapter, "start_time") ?? TimeSpan.Zero;
            TimeSpan end = ParseDurationSeconds(chapter, "end_time") ?? start;
            Dictionary<string, string>? tags = ReadTags(chapter);

            result.Add(new MediaChapter(
                Id: id,
                StartTime: start,
                EndTime: end,
                Title: GetTag(tags, "title")));
        }

        return result;
    }

    private static MediaTrackType ParseTrackType(string? codecType) => codecType?.ToLowerInvariant() switch
    {
        "video" => MediaTrackType.Video,
        "audio" => MediaTrackType.Audio,
        "subtitle" => MediaTrackType.Subtitle,
        "attachment" => MediaTrackType.Attachment,
        "data" => MediaTrackType.Data,
        _ => MediaTrackType.Unknown
    };

    private static TrackDisposition ParseDisposition(JsonElement stream)
    {
        if (!stream.TryGetProperty("disposition", out JsonElement disp) || disp.ValueKind != JsonValueKind.Object)
        {
            return new TrackDisposition();
        }

        return new TrackDisposition(
            IsDefault: ParseFlag(disp, "default"),
            IsForced: ParseFlag(disp, "forced"),
            IsDub: ParseFlag(disp, "dub"),
            IsOriginal: ParseFlag(disp, "original"),
            IsCommentary: ParseFlag(disp, "comment"),
            IsHearingImpaired: ParseFlag(disp, "hearing_impaired"),
            IsAttachedPic: ParseFlag(disp, "attached_pic"));
    }

    private static Dictionary<string, string>? ReadTags(JsonElement obj)
    {
        if (!obj.TryGetProperty("tags", out JsonElement tagsElement) || tagsElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonProperty prop in tagsElement.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.String)
            {
                string? val = prop.Value.GetString();
                if (val is not null)
                {
                    tags[prop.Name] = val;
                }
            }
        }

        return tags;
    }

    private static string? GetTag(Dictionary<string, string>? tags, string key) =>
        tags is not null && tags.TryGetValue(key, out string? value) ? value : null;

    private static string? GetString(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out JsonElement val))
        {
            return null;
        }

        return val.ValueKind == JsonValueKind.String ? val.GetString() : null;
    }

    private static bool ParseFlag(JsonElement obj, string property) => (ParseInt(obj, property) ?? 0) != 0;

    private static int? ParseInt(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out JsonElement val))
        {
            return null;
        }

        if (val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out int num))
        {
            return num;
        }

        if (val.ValueKind == JsonValueKind.String &&
            int.TryParse(val.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            return parsed;
        }

        return null;
    }

    private static long? ParseLong(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out JsonElement val))
        {
            return null;
        }

        if (val.ValueKind == JsonValueKind.Number && val.TryGetInt64(out long num))
        {
            return num;
        }

        return val.ValueKind == JsonValueKind.String ? ParseLongString(val.GetString()) : null;
    }

    private static long? ParseLongString(string? raw) =>
        long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed) ? parsed : null;

    private static TimeSpan? ParseDurationSeconds(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out JsonElement val))
        {
            return null;
        }

        if (val.ValueKind == JsonValueKind.Number && val.TryGetDouble(out double num) && double.IsFinite(num) && num >= 0)
        {
            return TimeSpan.FromSeconds(num);
        }

        if (val.ValueKind == JsonValueKind.String &&
            double.TryParse(val.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
            double.IsFinite(parsed) && parsed >= 0)
        {
            return TimeSpan.FromSeconds(parsed);
        }

        return null;
    }

    private static TimeSpan? ParseTagDuration(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        // MKV DURATION tag often has 9 fractional digits (e.g. "00:52:16.064000000"),
        // whereas TimeSpan.TryParse supports up to 7 fractional digits.
        string normalized = raw.Trim();
        int dotIndex = normalized.IndexOf('.');
        if (dotIndex >= 0 && normalized.Length - dotIndex - 1 > 7)
        {
            normalized = normalized[..(dotIndex + 8)];
        }

        return TimeSpan.TryParse(normalized, CultureInfo.InvariantCulture, out TimeSpan ts) ? ts : null;
    }

    internal static double? ParseFrameRate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string[] parts = raw.Split('/');
        if (parts.Length == 2 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double num) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double den) &&
            den > 0 && num > 0)
        {
            return num / den;
        }

        if (parts.Length == 1 &&
            double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double direct) &&
            direct > 0)
        {
            return direct;
        }

        return null;
    }
}
