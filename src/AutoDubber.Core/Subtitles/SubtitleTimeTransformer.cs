using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AutoDubber.Core.Models;
using AutoDubber.Core.Sync;

namespace AutoDubber.Core.Subtitles;

/// <summary>
/// Rewrites timestamps in text-based subtitle formats (SRT, ASS/SSA) using <see cref="SyncMath"/>.
/// </summary>
public static partial class SubtitleTimeTransformer
{
    private static readonly Regex SrtTimingRegex = MySrtTimingRegex();
    private static readonly Regex AssTimestampRegex = MyAssTimestampRegex();

    /// <summary>
    /// Transforms all cue timestamps in an SRT subtitle payload and drops cues ending at or before zero.
    /// </summary>
    public static string TransformSrt(string content, SyncSettings sync)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(sync);
        SyncMath.ValidateStretchFactor(sync.StretchFactor);

        if (sync.IsIdentity)
        {
            return content;
        }

        string normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        string[] blocks = normalized.Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        var output = new StringBuilder();
        int cueNumber = 1;

        foreach (string rawBlock in blocks)
        {
            string block = rawBlock.Trim('\n');
            if (string.IsNullOrWhiteSpace(block))
            {
                continue;
            }

            string[] lines = block.Split('\n');
            int timingLineIndex = Array.FindIndex(lines, line => SrtTimingRegex.IsMatch(line));
            if (timingLineIndex < 0)
            {
                continue;
            }

            Match match = SrtTimingRegex.Match(lines[timingLineIndex]);
            TimeSpan start = ParseSrtTimestamp(match.Groups[1].Value);
            TimeSpan end = ParseSrtTimestamp(match.Groups[2].Value);

            TimeSpan mappedStart = SyncMath.ToMasterTime(start, sync);
            TimeSpan mappedEnd = SyncMath.ToMasterTime(end, sync);

            if (mappedEnd <= TimeSpan.Zero)
            {
                continue;
            }

            if (mappedStart < TimeSpan.Zero)
            {
                mappedStart = TimeSpan.Zero;
            }

            if (mappedEnd <= mappedStart)
            {
                mappedEnd = mappedStart + TimeSpan.FromMilliseconds(1);
            }

            if (cueNumber > 1)
            {
                output.AppendLine();
            }

            output.AppendLine(cueNumber.ToString(CultureInfo.InvariantCulture));
            string suffix = match.Groups[3].Value;
            output.AppendLine($"{FormatSrtTimestamp(mappedStart)} --> {FormatSrtTimestamp(mappedEnd)}{suffix}");

            for (int i = timingLineIndex + 1; i < lines.Length; i++)
            {
                output.AppendLine(lines[i]);
            }

            cueNumber++;
        }

        return output.ToString();
    }

    /// <summary>
    /// Transforms Start and End timestamps of [Events] lines in an ASS/SSA subtitle payload.
    /// </summary>
    public static string TransformAss(string content, SyncSettings sync)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(sync);
        SyncMath.ValidateStretchFactor(sync.StretchFactor);

        if (sync.IsIdentity)
        {
            return content;
        }

        string lineEnding = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        string[] lines = content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');

        var output = new List<string>(lines.Length);
        bool inEvents = false;
        int startFieldIndex = 1;
        int endFieldIndex = 2;
        int fieldCount = 10;

        foreach (string line in lines)
        {
            string trimmed = line.Trim();
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                inEvents = trimmed.Equals("[Events]", StringComparison.OrdinalIgnoreCase);
                output.Add(line);
                continue;
            }

            if (inEvents && trimmed.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
            {
                string[] cols = trimmed["Format:".Length..].Split(',', StringSplitOptions.TrimEntries);
                fieldCount = cols.Length;
                int sIdx = Array.FindIndex(cols, c => c.Equals("Start", StringComparison.OrdinalIgnoreCase));
                int eIdx = Array.FindIndex(cols, c => c.Equals("End", StringComparison.OrdinalIgnoreCase));
                if (sIdx >= 0) startFieldIndex = sIdx;
                if (eIdx >= 0) endFieldIndex = eIdx;
                output.Add(line);
                continue;
            }

            if (inEvents && TrySplitAssEventLine(line, fieldCount, out string prefix, out string[] fields))
            {
                if (startFieldIndex < fields.Length &&
                    endFieldIndex < fields.Length &&
                    TryParseAssTimestamp(fields[startFieldIndex].Trim(), out TimeSpan start) &&
                    TryParseAssTimestamp(fields[endFieldIndex].Trim(), out TimeSpan end))
                {
                    TimeSpan mappedStart = SyncMath.ToMasterTime(start, sync);
                    TimeSpan mappedEnd = SyncMath.ToMasterTime(end, sync);

                    if (mappedEnd <= TimeSpan.Zero)
                    {
                        continue;
                    }

                    if (mappedStart < TimeSpan.Zero)
                    {
                        mappedStart = TimeSpan.Zero;
                    }

                    if (mappedEnd <= mappedStart)
                    {
                        mappedEnd = mappedStart + TimeSpan.FromMilliseconds(10);
                    }

                    fields[startFieldIndex] = FormatAssTimestamp(mappedStart);
                    fields[endFieldIndex] = FormatAssTimestamp(mappedEnd);
                    output.Add($"{prefix}{string.Join(',', fields)}");
                    continue;
                }
            }

            output.Add(line);
        }

        return string.Join(lineEnding, output);
    }

    private static bool TrySplitAssEventLine(string line, int fieldCount, out string prefix, out string[] fields)
    {
        int colonIndex = line.IndexOf(':');
        if (colonIndex <= 0)
        {
            prefix = string.Empty;
            fields = [];
            return false;
        }

        string descriptor = line[..colonIndex].Trim();
        if (!descriptor.Equals("Dialogue", StringComparison.OrdinalIgnoreCase) &&
            !descriptor.Equals("Comment", StringComparison.OrdinalIgnoreCase))
        {
            prefix = string.Empty;
            fields = [];
            return false;
        }

        int valueStart = colonIndex + 1;
        while (valueStart < line.Length && line[valueStart] == ' ')
        {
            valueStart++;
        }

        prefix = line[..valueStart];
        string rest = line[valueStart..];
        // Split into at most fieldCount parts so commas in the final Text field stay intact.
        fields = rest.Split(',', Math.Max(fieldCount, 3));
        return fields.Length >= 3;
    }

    internal static TimeSpan ParseSrtTimestamp(string raw)
    {
        Match m = SrtSingleTimestampRegex().Match(raw.Trim());
        if (!m.Success)
        {
            throw new FormatException($"Invalid SRT timestamp: '{raw}'");
        }

        int hours = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        int minutes = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        int seconds = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
        int millis = int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture);

        return new TimeSpan(0, hours, minutes, seconds, millis);
    }

    internal static string FormatSrtTimestamp(TimeSpan ts)
    {
        if (ts < TimeSpan.Zero) ts = TimeSpan.Zero;
        long totalMillis = (long)Math.Round(ts.TotalMilliseconds, MidpointRounding.AwayFromZero);
        long hours = totalMillis / 3_600_000;
        long minutes = (totalMillis % 3_600_000) / 60_000;
        long seconds = (totalMillis % 60_000) / 1_000;
        long millis = totalMillis % 1_000;

        return string.Create(CultureInfo.InvariantCulture, $"{hours:00}:{minutes:00}:{seconds:00},{millis:000}");
    }

    internal static bool TryParseAssTimestamp(string raw, out TimeSpan result)
    {
        Match m = AssTimestampRegex.Match(raw);
        if (!m.Success)
        {
            result = default;
            return false;
        }

        int hours = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        int minutes = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        int seconds = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
        int centis = int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture);

        result = new TimeSpan(0, hours, minutes, seconds, centis * 10);
        return true;
    }

    internal static string FormatAssTimestamp(TimeSpan ts)
    {
        if (ts < TimeSpan.Zero) ts = TimeSpan.Zero;
        long totalCentis = (long)Math.Round(ts.TotalMilliseconds / 10.0, MidpointRounding.AwayFromZero);
        long hours = totalCentis / 360_000;
        long minutes = (totalCentis % 360_000) / 6_000;
        long seconds = (totalCentis % 6_000) / 100;
        long centis = totalCentis % 100;

        return string.Create(CultureInfo.InvariantCulture, $"{hours}:{minutes:00}:{seconds:00}.{centis:00}");
    }

    [GeneratedRegex(@"^(\d{1,3}:\d{2}:\d{2}[,\.]\d{3})\s*-->\s*(\d{1,3}:\d{2}:\d{2}[,\.]\d{3})(.*)$")]
    private static partial Regex MySrtTimingRegex();

    [GeneratedRegex(@"^(\d{1,3}):(\d{2}):(\d{2})[,\.](\d{3})$")]
    private static partial Regex SrtSingleTimestampRegex();

    [GeneratedRegex(@"^(\d{1,2}):(\d{2}):(\d{2})\.(\d{2})$")]
    private static partial Regex MyAssTimestampRegex();
}
