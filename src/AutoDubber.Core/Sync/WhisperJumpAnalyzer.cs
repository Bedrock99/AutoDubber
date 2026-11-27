using System.Text.RegularExpressions;
using AutoDubber.Core.Models;
using AutoDubber.Core.Tools;
using Whisper.net;
using Whisper.net.LibraryLoader;

namespace AutoDubber.Core.Sync;

public sealed record WhisperTimedSegment(
    double StartSec,
    double EndSec,
    string Text,
    string DetectedLanguageIso2);

public sealed record WhisperDetectedTrackLanguage(
    Guid SourceId,
    int StreamIndex,
    string TrackDisplayName,
    string DetectedIso3,
    string GermanDisplayName);

public sealed record WhisperCorridorHint(
    double MasterStartSec,
    double MasterEndSec,
    double EstimatedOffsetMs,
    double Confidence);

public sealed record WhisperJumpAnalysisResult(
    IReadOnlyList<WhisperCorridorHint> Corridors,
    IReadOnlyList<WhisperDetectedTrackLanguage> DetectedLanguages,
    string Summary);

/// <summary>
/// Stage 1 cross-language Whisper analyzer (via Whisper.net Vulkan/CPU) that discovers large jumps
/// (&gt; 45 s, missing recaps/intros, deleted scenes) and auto-detects missing track language tags.
/// </summary>
public sealed partial class WhisperJumpAnalyzer
{
    public const int WhisperSampleRate = 16000;

    private readonly string _ffmpegPath;

    public WhisperJumpAnalyzer(string? ffmpegPathOverride = null)
    {
        _ffmpegPath = ToolLocator.FindExecutable("ffmpeg", ffmpegPathOverride)
            ?? throw new FileNotFoundException(
                "ffmpeg executable was not found in PATH or at the configured override path.");
    }

    public async Task<WhisperJumpAnalysisResult> AnalyzeAsync(
        MediaSource primarySource,
        MediaTrack primaryAudioTrack,
        MediaSource additionalSource,
        MediaTrack additionalAudioTrack,
        double candidateStretchFactor,
        WhisperModelSize modelSize = WhisperModelSize.Small,
        IProgress<string>? statusProgress = null,
        CancellationToken cancellationToken = default)
    {
        RuntimeOptions.RuntimeLibraryOrder =
        [
            RuntimeLibrary.Vulkan,
            RuntimeLibrary.CoreML,
            RuntimeLibrary.Cpu,
            RuntimeLibrary.CpuNoAvx
        ];

        string modelPath = await AiModelManager
            .EnsureWhisperModelAsync(modelSize, statusProgress, cancellationToken)
            .ConfigureAwait(false);

        double masterDur = primarySource.Duration?.TotalSeconds ?? primaryAudioTrack.Duration?.TotalSeconds ?? 0;
        double secDur = additionalSource.Duration?.TotalSeconds ?? additionalAudioTrack.Duration?.TotalSeconds ?? masterDur;

        statusProgress?.Report($"Stufe 1 (Whisper {modelSize}): Lese 16-kHz-Audio parallel…");
        Task<short[]> primaryPcmTask = FfmpegPcmReader.ReadMonoS16Async(
            _ffmpegPath, primarySource.FilePath, primaryAudioTrack.StreamIndex,
            0.0, masterDur, WhisperSampleRate, cancellationToken);
        Task<short[]> secondaryPcmTask = FfmpegPcmReader.ReadMonoS16Async(
            _ffmpegPath, additionalSource.FilePath, additionalAudioTrack.StreamIndex,
            0.0, secDur, WhisperSampleRate, cancellationToken);

        short[][] pcms = await Task.WhenAll(primaryPcmTask, secondaryPcmTask).ConfigureAwait(false);

        using WhisperFactory factory = WhisperFactory.FromPath(modelPath);

        string primaryLangHint = LanguageCodeMapper.ToWhisperLanguageOrAuto(primaryAudioTrack.Language);
        statusProgress?.Report($"Stufe 1 (Whisper {modelSize}): Erkenne Sprachblöcke Hauptspur ({(primaryLangHint == "auto" ? "auto" : primaryLangHint)})…");
        (List<WhisperTimedSegment> masterSegs, string? masterDetectedIso2) = await TranscribeAsync(
            factory, pcms[0], primaryLangHint, cancellationToken).ConfigureAwait(false);

        string secondaryLangHint = LanguageCodeMapper.ToWhisperLanguageOrAuto(additionalAudioTrack.Language);
        statusProgress?.Report($"Stufe 1 (Whisper {modelSize}): Erkenne Sprachblöcke Zusatzspur ({(secondaryLangHint == "auto" ? "auto" : secondaryLangHint)})…");
        (List<WhisperTimedSegment> secSegs, string? secDetectedIso2) = await TranscribeAsync(
            factory, pcms[1], secondaryLangHint, cancellationToken).ConfigureAwait(false);

        var detectedLanguages = new List<WhisperDetectedTrackLanguage>();
        if (LanguageCodeMapper.IsUndefined(primaryAudioTrack.Language) && !string.IsNullOrWhiteSpace(masterDetectedIso2))
        {
            string iso3 = LanguageCodeMapper.ToIso639Dash2(masterDetectedIso2);
            if (!LanguageCodeMapper.IsUndefined(iso3))
            {
                detectedLanguages.Add(new WhisperDetectedTrackLanguage(
                    primarySource.Id,
                    primaryAudioTrack.StreamIndex,
                    string.IsNullOrWhiteSpace(primaryAudioTrack.Title) ? Path.GetFileName(primarySource.FilePath) : primaryAudioTrack.Title,
                    iso3,
                    LanguageCodeMapper.GetGermanDisplayName(iso3)));
            }
        }

        if (LanguageCodeMapper.IsUndefined(additionalAudioTrack.Language) && !string.IsNullOrWhiteSpace(secDetectedIso2))
        {
            string iso3 = LanguageCodeMapper.ToIso639Dash2(secDetectedIso2);
            if (!LanguageCodeMapper.IsUndefined(iso3))
            {
                detectedLanguages.Add(new WhisperDetectedTrackLanguage(
                    additionalSource.Id,
                    additionalAudioTrack.StreamIndex,
                    string.IsNullOrWhiteSpace(additionalAudioTrack.Title) ? Path.GetFileName(additionalSource.FilePath) : additionalAudioTrack.Title,
                    iso3,
                    LanguageCodeMapper.GetGermanDisplayName(iso3)));
            }
        }

        List<WhisperCorridorHint> corridors = MatchSegmentsAcrossTracks(
            masterSegs, secSegs, candidateStretchFactor, masterDur);

        string summary = corridors.Count > 0
            ? $"Whisper: {corridors.Count} Such-Korridor(e) gefunden ({masterSegs.Count}/{secSegs.Count} Sprachblöcke)"
            : $"Whisper: Keine sicheren Text-Anker ({masterSegs.Count}/{secSegs.Count} Blöcke), nutze Audio-Korridor";

        return new WhisperJumpAnalysisResult(corridors, detectedLanguages, summary);
    }

    private static async Task<(List<WhisperTimedSegment> Segments, string? DominantIso2)> TranscribeAsync(
        WhisperFactory factory,
        short[] pcm16k,
        string languageOrAuto,
        CancellationToken cancellationToken)
    {
        if (pcm16k.Length < WhisperSampleRate)
        {
            return ([], null);
        }

        var floatSamples = new float[pcm16k.Length];
        for (int i = 0; i < pcm16k.Length; i++)
        {
            floatSamples[i] = pcm16k[i] / 32768f;
        }

        WhisperProcessorBuilder builder = factory.CreateBuilder()
            .WithLanguage(languageOrAuto)
            .WithLanguageDetection()
            .WithTranslate();

        await using WhisperProcessor processor = builder.Build();

        var segments = new List<WhisperTimedSegment>();
        var langVotes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        await foreach (SegmentData seg in processor.ProcessAsync(floatSamples, cancellationToken).ConfigureAwait(false))
        {
            string text = seg.Text?.Trim() ?? string.Empty;
            string lang = seg.Language?.Trim() ?? string.Empty;

            if (!string.IsNullOrWhiteSpace(lang) && !LanguageCodeMapper.IsUndefined(lang))
            {
                langVotes[lang] = langVotes.TryGetValue(lang, out int c) ? c + 1 : 1;
            }

            if (text.Length >= 2)
            {
                segments.Add(new WhisperTimedSegment(
                    seg.Start.TotalSeconds,
                    seg.End.TotalSeconds,
                    text,
                    lang));
            }
        }

        string? dominant = langVotes.Count > 0
            ? langVotes.OrderByDescending(kv => kv.Value).First().Key
            : null;

        return (segments, dominant);
    }

    /// <summary>
    /// Matches sliding 3-segment translated text windows across master and secondary tracks
    /// to locate piecewise coarse offset corridors even when scenes/intros are missing (&gt; 45s jumps).
    /// </summary>
    internal static List<WhisperCorridorHint> MatchSegmentsAcrossTracks(
        IReadOnlyList<WhisperTimedSegment> masterSegments,
        IReadOnlyList<WhisperTimedSegment> secondarySegments,
        double stretchFactor,
        double masterDurationSec)
    {
        if (masterSegments.Count < 2 || secondarySegments.Count < 2)
        {
            return [];
        }

        const int windowSegs = 2;
        List<(double StartSec, HashSet<string> Tokens)> mWindows = BuildTokenWindows(masterSegments, windowSegs);
        List<(double StartSec, HashSet<string> Tokens)> sWindows = BuildTokenWindows(secondarySegments, windowSegs);

        var rawMatches = new List<(double MasterSec, double OffsetMs, double Score)>();

        for (int mi = 0; mi < mWindows.Count; mi++)
        {
            HashSet<string> mTok = mWindows[mi].Tokens;
            if (mTok.Count < 4)
            {
                continue;
            }

            double bestScore = 0.0;
            int bestSi = -1;
            double bestSecStart = 0.0;
            var scores = new double[sWindows.Count];

            for (int si = 0; si < sWindows.Count; si++)
            {
                double sim = ComputeTokenSimilarity(mTok, sWindows[si].Tokens);
                scores[si] = sim;
                if (sim > bestScore)
                {
                    bestScore = sim;
                    bestSi = si;
                    bestSecStart = sWindows[si].StartSec;
                }
            }

            double distantSecondScore = 0.0;
            for (int si = 0; si < sWindows.Count; si++)
            {
                if (Math.Abs(si - bestSi) >= windowSegs && scores[si] > distantSecondScore)
                {
                    distantSecondScore = scores[si];
                }
            }

            // Require clear uniqueness margin over non-overlapping windows elsewhere in the episode
            if (bestScore >= 0.28 && bestScore >= distantSecondScore * 1.25)
            {
                double offsetMs = (mWindows[mi].StartSec - (bestSecStart * stretchFactor)) * 1000.0;
                rawMatches.Add((mWindows[mi].StartSec, offsetMs, bestScore));
            }
        }

        if (rawMatches.Count < 2)
        {
            return rawMatches.Select(r => new WhisperCorridorHint(0, Math.Max(masterDurationSec, r.MasterSec + 60), r.OffsetMs, r.Score)).ToList();
        }

        // Cluster temporally adjacent matches whose implied offsets agree within ±2500 ms
        var corridors = new List<WhisperCorridorHint>();
        var cluster = new List<(double MasterSec, double OffsetMs, double Score)> { rawMatches[0] };
        double clusterStartSec = 0.0;

        for (int i = 1; i < rawMatches.Count; i++)
        {
            double medianOffset = Median(cluster.Select(c => c.OffsetMs));
            if (Math.Abs(rawMatches[i].OffsetMs - medianOffset) <= 2500.0)
            {
                cluster.Add(rawMatches[i]);
            }
            else
            {
                if (cluster.Count >= 2 || cluster.Max(c => c.Score) >= 0.45)
                {
                    double splitSec = (cluster[^1].MasterSec + rawMatches[i].MasterSec) * 0.5;
                    corridors.Add(new WhisperCorridorHint(
                        clusterStartSec,
                        splitSec,
                        Median(cluster.Select(c => c.OffsetMs)),
                        cluster.Average(c => c.Score)));
                    clusterStartSec = splitSec;
                }

                cluster = [rawMatches[i]];
            }
        }

        if (cluster.Count >= 2 || cluster.Max(c => c.Score) >= 0.45 || corridors.Count == 0)
        {
            double endSec = Math.Max(masterDurationSec, cluster[^1].MasterSec + 30.0);
            corridors.Add(new WhisperCorridorHint(
                clusterStartSec,
                endSec,
                Median(cluster.Select(c => c.OffsetMs)),
                cluster.Average(c => c.Score)));
        }

        return corridors;
    }

    private static List<(double StartSec, HashSet<string> Tokens)> BuildTokenWindows(
        IReadOnlyList<WhisperTimedSegment> segments,
        int windowCount)
    {
        var result = new List<(double, HashSet<string>)>();
        for (int i = 0; i <= segments.Count - windowCount; i++)
        {
            var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int j = 0; j < windowCount; j++)
            {
                foreach (Match m in WordRegex().Matches(segments[i + j].Text))
                {
                    string w = m.Value.ToLowerInvariant();
                    if (w.Length >= 3 && !StopWords.Contains(w))
                    {
                        tokens.Add(w);
                    }
                }
            }

            result.Add((segments[i].StartSec, tokens));
        }
        return result;
    }

    private static double ComputeTokenSimilarity(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0) return 0.0;
        int overlap = 0;
        foreach (string w in a)
        {
            if (b.Contains(w)) overlap++;
        }

        if (overlap == 0) return 0.0;
        return overlap / Math.Sqrt((double)a.Count * b.Count);
    }

    private static double Median(IEnumerable<double> values)
    {
        List<double> sorted = values.OrderBy(v => v).ToList();
        return sorted[sorted.Count / 2];
    }

    [GeneratedRegex(@"[a-zA-Z0-9']+")]
    private static partial Regex WordRegex();

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "that", "have", "for", "not", "with", "you", "this", "but",
        "his", "from", "they", "say", "her", "she", "will", "one", "all", "would",
        "there", "their", "what", "out", "about", "who", "get", "which", "when",
        "make", "can", "like", "just", "know", "take", "into", "your", "are", "was"
    };
}
