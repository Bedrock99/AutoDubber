namespace AutoDubber.Core.Sync;

/// <summary>
/// Maps between MKV/FFprobe 3-letter ISO-639-2 language tags and Whisper 2-letter ISO-639-1 codes.
/// </summary>
public static class LanguageCodeMapper
{
    private sealed record LangEntry(string Iso3, string Iso2, string GermanName, string[] Aliases3);

    private static readonly LangEntry[] Entries =
    [
        new("eng", "en", "Englisch", ["eng", "en"]),
        new("deu", "de", "Deutsch", ["deu", "ger", "de"]),
        new("spa", "es", "Spanisch", ["spa", "es"]),
        new("jpn", "ja", "Japanisch", ["jpn", "ja"]),
        new("rus", "ru", "Russisch", ["rus", "ru"]),
        new("fra", "fr", "Französisch", ["fra", "fre", "fr"]),
        new("ita", "it", "Italienisch", ["ita", "it"]),
        new("por", "pt", "Portugiesisch", ["por", "pt"]),
        new("kor", "ko", "Koreanisch", ["kor", "ko"]),
        new("zho", "zh", "Chinesisch", ["zho", "chi", "zh"]),
        new("nld", "nl", "Niederländisch", ["nld", "dut", "nl"]),
        new("pol", "pl", "Polnisch", ["pol", "pl"]),
        new("tur", "tr", "Türkisch", ["tur", "tr"]),
        new("ara", "ar", "Arabisch", ["ara", "ar"]),
        new("hin", "hi", "Hindi", ["hin", "hi"]),
        new("ces", "cs", "Tschechisch", ["ces", "cze", "cs"]),
        new("swe", "sv", "Schwedisch", ["swe", "sv"]),
        new("nor", "no", "Norwegisch", ["nor", "nob", "nno", "no"]),
        new("dan", "da", "Dänisch", ["dan", "da"]),
        new("fin", "fi", "Finnisch", ["fin", "fi"]),
        new("hun", "hu", "Ungarisch", ["hun", "hu"]),
        new("ron", "ro", "Rumänisch", ["ron", "rum", "ro"]),
        new("ukr", "uk", "Ukrainisch", ["ukr", "uk"]),
        new("ell", "el", "Griechisch", ["ell", "gre", "el"]),
        new("heb", "he", "Hebräisch", ["heb", "he", "iw"]),
        new("tha", "th", "Thailändisch", ["tha", "th"]),
        new("vie", "vi", "Vietnamesisch", ["vie", "vi"]),
        new("ind", "id", "Indonesisch", ["ind", "id"])
    ];

    public static bool IsUndefined(string? languageTag)
    {
        if (string.IsNullOrWhiteSpace(languageTag))
        {
            return true;
        }

        string norm = languageTag.Trim().ToLowerInvariant();
        return norm is "und" or "unknown" or "unk" or "zxx" or "mis" or "mul";
    }

    /// <summary>
    /// Converts a track metadata tag (e.g. "deu", "ger", "rus", "jpn") to a Whisper ISO-639-1 code (or "auto" if unknown/undefined).
    /// </summary>
    public static string ToWhisperLanguageOrAuto(string? trackLanguageTag)
    {
        if (IsUndefined(trackLanguageTag))
        {
            return "auto";
        }

        string clean = trackLanguageTag!.Trim().ToLowerInvariant();
        int dash = clean.IndexOf('-');
        if (dash > 0)
        {
            clean = clean[..dash];
        }

        foreach (LangEntry entry in Entries)
        {
            if (entry.Aliases3.Contains(clean, StringComparer.OrdinalIgnoreCase))
            {
                return entry.Iso2;
            }
        }

        return clean.Length == 2 ? clean : "auto";
    }

    /// <summary>
    /// Converts a Whisper-detected 2-letter code (e.g. "ru", "ja", "es") into MKV-standard 3-letter ISO-639-2 code.
    /// </summary>
    public static string ToIso639Dash2(string? whisperCode)
    {
        if (string.IsNullOrWhiteSpace(whisperCode))
        {
            return "und";
        }

        string clean = whisperCode.Trim().ToLowerInvariant();
        foreach (LangEntry entry in Entries)
        {
            if (entry.Iso2.Equals(clean, StringComparison.OrdinalIgnoreCase) ||
                entry.Aliases3.Contains(clean, StringComparer.OrdinalIgnoreCase))
            {
                return entry.Iso3;
            }
        }

        return clean.Length == 3 ? clean : "und";
    }

    public static string GetGermanDisplayName(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return "Unbekannt";
        }

        string clean = code.Trim().ToLowerInvariant();
        foreach (LangEntry entry in Entries)
        {
            if (entry.Iso2.Equals(clean, StringComparison.OrdinalIgnoreCase) ||
                entry.Aliases3.Contains(clean, StringComparer.OrdinalIgnoreCase))
            {
                return entry.GermanName;
            }
        }

        return code.ToUpperInvariant();
    }
}
