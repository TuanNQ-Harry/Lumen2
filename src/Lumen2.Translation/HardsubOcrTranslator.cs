using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Lumen2.Core.Models;
using RapidOcrNet;
using SkiaSharp;

namespace Lumen2.Translation;

/// <summary>One recognized OCR text box with normalized frame geometry (<c>0..1</c>).</summary>
internal sealed record OcrDetectedBlock(
    float TopY,
    float BottomY,
    float LeftX,
    float RightX,
    string Text,
    float Score)
{
    public float CenterY => (TopY + BottomY) * 0.5f;
    public float CenterX => (LeftX + RightX) * 0.5f;
    public float Height => Math.Max(0f, BottomY - TopY);
}

/// <summary>One timestamped OCR reading emitted from a sampled video frame (internal pipeline unit).</summary>
internal sealed record OcrFrameObservation(TimeSpan Timestamp, string Text, float Confidence);

/// <summary>
/// Recognizes burned-in on-screen subtitles using <see cref="RapidOcr"/> ONNX models
/// with high-luminance pixel-diff deduplication, 3-layer watermark exclusion, and temporal line coalescing.
/// </summary>
public sealed partial class HardsubOcrTranslator : IOcrChunkExtractor
{
    private const double FrameSampleFps = FfmpegSubtitleFrameExtractor.DefaultSampleFps;
    private const double PixelDiffSkipThreshold = 2.5;
    private const float MinCharScore = 0.70f;

    [GeneratedRegex(@"(?:https?://|www\.|t\.me/)\S+", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex ExplicitUrlRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])[A-Za-z0-9][A-Za-z0-9-]{1,}\.(?:top|xyz|vip|cc|tv|icu|pw|club|site|live|fun|win|la|kim|lol|bid|mom|shop)(?![A-Za-z0-9])", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex HighRiskDomainRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?<host>[A-Za-z0-9][A-Za-z0-9-]{1,})\.(?:com|net|org|cn|info|app|io|me)(?![A-Za-z0-9])", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex GeneralDomainRegex();

    [GeneratedRegex(@"(?:最新发布地址|最新发布|永久地址|永久域名|防走丢(?:地址|网址)?|备用(?:地址|网址)|最新(?:地址|网址|域名)|回家地址|迷路地址|官方唯一|永久免费观看|全网免费|免翻墙|请记住网址|收藏本页|认准唯一|欢迎关注频道|字幕组出品)", RegexOptions.Compiled)]
    private static partial Regex PromoPhraseRegex();

    [GeneratedRegex(@"(?:(?:联系|加|进)?(?:微信号?|QQ群?|Q群|电报|Telegram|TG|VX)\s*[:：]?\s*[@A-Za-z0-9_-]{4,})", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex PromoContactRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:TG|Telegram|VX|WX|QQ)\s*[:：]?\s*@?[A-Za-z0-9_.-]{3,}", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex SocialHandleRegex();

    private readonly IVideoSubtitleFrameExtractor _frameExtractor;
    private readonly Func<VideoSubtitleFrame, CancellationToken, IReadOnlyList<OcrDetectedBlock>> _recognizeFrameBlocks;
    private readonly WatermarkPersistenceTracker _watermarkTracker = new();
    private readonly RapidOcr? _ownedOcr;
    private readonly SemaphoreSlim _ocrGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private int _disposed;

    public HardsubOcrTranslator(
        OcrModelSetDescriptor config,
        IVideoSubtitleFrameExtractor? frameExtractor = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        _frameExtractor = frameExtractor ?? new FfmpegSubtitleFrameExtractor();

        var ocr = new RapidOcr();
        int threads = Math.Clamp(Environment.ProcessorCount * 2 / 3, 2, 8);
        using var sessionOptions = RapidOcr.GetDefaultSessionOptions(threads);
        ocr.InitModels(config.ModelSet, sessionOptions);
        _ownedOcr = ocr;

        RapidOcrOptions ocrOpts = config.UsesPPOCRv6
            // LimitSideLen = 480 prevents DB-Net word-box fragmentation and keeps CPU OCR faster than realtime.
            ? RapidOcrOptions.PPOCRv6 with { LimitSideLen = 480, DoAngle = false, TextScore = MinCharScore }
            : RapidOcrOptions.Default with { ImgResize = 480, Padding = 20, DoAngle = false, TextScore = MinCharScore };

        _recognizeFrameBlocks = (frame, ct) => RunRapidOcrOnFrame(ocr, ocrOpts, frame, ct);
    }

    internal HardsubOcrTranslator(
        IVideoSubtitleFrameExtractor frameExtractor,
        Func<VideoSubtitleFrame, CancellationToken, (string Text, float Confidence)> recognizeFrame)
    {
        ArgumentNullException.ThrowIfNull(frameExtractor);
        ArgumentNullException.ThrowIfNull(recognizeFrame);
        _frameExtractor = frameExtractor;
        _recognizeFrameBlocks = (frame, ct) =>
        {
            (string text, float confidence) = recognizeFrame(frame, ct);
            return string.IsNullOrWhiteSpace(text)
                ? []
                : [new OcrDetectedBlock(0.75f, 0.85f, 0.25f, 0.75f, text.Trim(), confidence)];
        };
    }

    internal HardsubOcrTranslator(
        IVideoSubtitleFrameExtractor frameExtractor,
        Func<VideoSubtitleFrame, CancellationToken, IReadOnlyList<OcrDetectedBlock>> recognizeFrameBlocks)
    {
        ArgumentNullException.ThrowIfNull(frameExtractor);
        ArgumentNullException.ThrowIfNull(recognizeFrameBlocks);
        _frameExtractor = frameExtractor;
        _recognizeFrameBlocks = recognizeFrameBlocks;
    }

    /// <summary>Convenience factory loading PP-OCR ONNX weights cleanly for <paramref name="sourceLanguage"/>.</summary>
    public static HardsubOcrTranslator FromModelManager(
        OcrModelManager modelManager,
        string? sourceLanguage,
        IVideoSubtitleFrameExtractor? frameExtractor = null)
    {
        ArgumentNullException.ThrowIfNull(modelManager);
        if (!modelManager.TryResolveModelSet(sourceLanguage, out RapidOcrModelSet modelSet, out bool usesV6))
        {
            throw new FileNotFoundException(
                $"Required OCR models for '{sourceLanguage ?? "zh"}' are not installed under '{modelManager.ModelsDirectory}'.");
        }

        return new HardsubOcrTranslator(new OcrModelSetDescriptor(modelSet, usesV6), frameExtractor);
    }

    /// <inheritdoc />
    public WhisperActiveRuntime ActiveRuntime => WhisperActiveRuntime.OcrOnnx;

    /// <inheritdoc />
    public async Task<OcrChunkExtractionResult> ExtractCuesFromChunkAsync(
        string mediaPath,
        TimeSpan chunkStart,
        TimeSpan chunkDuration,
        bool isFinalChunk,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        IReadOnlyList<VideoSubtitleFrame> frames = await _frameExtractor
            .ExtractFramesAsync(mediaPath, chunkStart, chunkDuration, FrameSampleFps, ct)
            .ConfigureAwait(false);

        if (frames.Count == 0)
        {
            return new OcrChunkExtractionResult([], HitEndOfMedia: true);
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        CancellationToken effectiveCt = linkedCts.Token;

        await _ocrGate.WaitAsync(effectiveCt).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            _watermarkTracker.BeginMedia(mediaPath);

            var frameRecords = new List<(TimeSpan Timestamp, IReadOnlyList<OcrDetectedBlock> Blocks)>(frames.Count);
            VideoSubtitleFrame? lastEvaluatedFrame = null;
            IReadOnlyList<OcrDetectedBlock> lastKeptBlocks = [];

            foreach (VideoSubtitleFrame frame in frames)
            {
                effectiveCt.ThrowIfCancellationRequested();

                if (lastEvaluatedFrame is not null &&
                    lastEvaluatedFrame.Width == frame.Width &&
                    lastEvaluatedFrame.Height == frame.Height &&
                    ComputeHighLumaDiff(lastEvaluatedFrame.BgraPixels, frame.BgraPixels) < PixelDiffSkipThreshold)
                {
                    frameRecords.Add((frame.Timestamp, lastKeptBlocks));
                    continue;
                }

                IReadOnlyList<OcrDetectedBlock> rawBlocks = _recognizeFrameBlocks(frame, effectiveCt);
                IReadOnlyList<OcrDetectedBlock> keptBlocks = _watermarkTracker.FilterAndTrackFrameBlocks(frame.Timestamp, rawBlocks);
                lastEvaluatedFrame = frame;
                lastKeptBlocks = keptBlocks;
                frameRecords.Add((frame.Timestamp, keptBlocks));
            }

            // Re-apply newly promoted static/corner watermarks retroactively across earlier frames of this chunk.
            var observations = new List<OcrFrameObservation>(frameRecords.Count);
            foreach ((TimeSpan timestamp, IReadOnlyList<OcrDetectedBlock> blocks) in frameRecords)
            {
                IReadOnlyList<OcrDetectedBlock> cleanBlocks = _watermarkTracker.FilterSuppressedBlocks(blocks);
                (string assembled, float avgConf) = AssembleSubtitleWithConfidence(cleanBlocks);
                if (!string.IsNullOrEmpty(assembled))
                {
                    observations.Add(new OcrFrameObservation(timestamp, assembled, avgConf));
                }
            }

            TimeSpan frameInterval = TimeSpan.FromSeconds(1.0 / FrameSampleFps);
            IReadOnlyList<TranslatedCue> cues = CoalesceFrameObservations(observations, frameInterval);
            return new OcrChunkExtractionResult(cues, HitEndOfMedia: false);
        }
        finally
        {
            _ocrGate.Release();
        }
    }

    /// <summary>
    /// Computes sampled difference focused on bright pixels (luma &gt;= 165) where burned subtitles sit,
    /// skipping redundant OCR when shifting background pixels are dark.
    /// </summary>
    internal static double ComputeHighLumaDiff(byte[] prevBgra, byte[] currBgra)
    {
        int len = Math.Min(prevBgra.Length, currBgra.Length);
        if (len < 4)
        {
            return 0;
        }

        long diff = 0;
        int samples = 0;
        for (int i = 0; i + 2 < len; i += 16)
        {
            int prevLuma = (prevBgra[i + 2] + prevBgra[i + 1] + prevBgra[i + 1] + prevBgra[i]) >> 2;
            int currLuma = (currBgra[i + 2] + currBgra[i + 1] + currBgra[i + 1] + currBgra[i]) >> 2;
            int prevMax = Math.Max(prevBgra[i], Math.Max(prevBgra[i + 1], prevBgra[i + 2]));
            int currMax = Math.Max(currBgra[i], Math.Max(currBgra[i + 1], currBgra[i + 2]));
            bool subtitleLike = prevLuma >= 100 || currLuma >= 100 || prevMax >= 140 || currMax >= 140;
            if (subtitleLike)
            {
                diff += Math.Abs(currLuma - prevLuma) + Math.Abs(currMax - prevMax) / 2;
            }
            samples++;
        }

        return samples > 0 ? (double)diff / samples : 0;
    }

    internal static IReadOnlyList<TranslatedCue> CoalesceFrameObservations(
        IReadOnlyList<OcrFrameObservation> observations,
        TimeSpan frameInterval)
    {
        if (observations.Count == 0)
        {
            return [];
        }

        var cues = new List<TranslatedCue>();
        TimeSpan maxContinuationGap = frameInterval + TimeSpan.FromMilliseconds(250);

        TimeSpan activeStart = observations[0].Timestamp;
        TimeSpan activeLast = observations[0].Timestamp;
        string activeText = observations[0].Text;
        float activeScore = observations[0].Confidence;
        var activeVotes = new Dictionary<string, (int Count, float Score, string Text)>(StringComparer.OrdinalIgnoreCase)
        {
            [StripPunctuationAndSpaces(activeText)] = (1, activeScore, activeText)
        };

        for (int i = 1; i < observations.Count; i++)
        {
            OcrFrameObservation obs = observations[i];
            TimeSpan gap = obs.Timestamp - activeLast;
            if (gap <= maxContinuationGap && AreMatchingOcrLines(activeText, obs.Text))
            {
                activeLast = obs.Timestamp;
                string voteKey = StripPunctuationAndSpaces(obs.Text);
                activeVotes.TryGetValue(voteKey, out (int Count, float Score, string Text) vote);
                activeVotes[voteKey] = (vote.Count + 1, vote.Score + obs.Confidence, obs.Text);
                var winner = activeVotes.Values
                    .OrderByDescending(static v => v.Count)
                    .ThenByDescending(static v => v.Score / v.Count)
                    .ThenByDescending(static v => OcrTextQualityScore(v.Text))
                    .ThenByDescending(static v => v.Text.Length)
                    .First();
                if (!string.Equals(winner.Text, activeText, StringComparison.Ordinal))
                {
                    activeText = winner.Text;
                    activeScore = winner.Score / winner.Count;
                }
            }
            else
            {
                TimeSpan end = activeLast + frameInterval;
                cues.Add(new TranslatedCue(activeStart, end, activeText, activeText));

                activeStart = obs.Timestamp;
                activeLast = obs.Timestamp;
                activeText = obs.Text;
                activeScore = obs.Confidence;
                activeVotes = new Dictionary<string, (int Count, float Score, string Text)>(StringComparer.OrdinalIgnoreCase)
                {
                    [StripPunctuationAndSpaces(activeText)] = (1, activeScore, activeText)
                };
            }
        }

        cues.Add(new TranslatedCue(activeStart, activeLast + frameInterval, activeText, activeText));
        return MergeNearDuplicateOcrCues(cues);
    }

    private static IReadOnlyList<TranslatedCue> MergeNearDuplicateOcrCues(IReadOnlyList<TranslatedCue> input)
    {
        var merged = new List<TranslatedCue>();
        TranslatedCue[] ordered = input.OrderBy(static c => c.Start).ToArray();
        for (int cueIndex = 0; cueIndex < ordered.Length; cueIndex++)
        {
            TranslatedCue cue = ordered[cueIndex];
            if (cue.Duration < TimeSpan.FromSeconds(0.6) && IsGarbageTransitionText(cue.EnglishText) &&
                !((cueIndex > 0 && AreNearDuplicateOcrText(cue.EnglishText, ordered[cueIndex - 1].EnglishText)) ||
                  (cueIndex + 1 < ordered.Length && AreNearDuplicateOcrText(cue.EnglishText, ordered[cueIndex + 1].EnglishText))) &&
                ((cueIndex > 0 && cue.Start - ordered[cueIndex - 1].End <= TimeSpan.FromSeconds(1.5)) ||
                 (cueIndex + 1 < ordered.Length && ordered[cueIndex + 1].Start - cue.End <= TimeSpan.FromSeconds(1.5))))
            {
                continue;
            }
            int match = -1;
            for (int i = merged.Count - 1; i >= 0; i--)
            {
                TranslatedCue prior = merged[i];
                if (cue.Start - prior.End > TimeSpan.FromSeconds(2.0)) break;
                if (AreNearDuplicateOcrText(prior.EnglishText, cue.EnglishText))
                {
                    match = i;
                    break;
                }
            }

            if (match < 0)
            {
                merged.Add(cue);
                continue;
            }

            TranslatedCue existing = merged[match];
            string winner = PreferCleanerOcrText(existing.EnglishText, cue.EnglishText);
            merged[match] = existing with
            {
                Start = existing.Start < cue.Start ? existing.Start : cue.Start,
                End = existing.End > cue.End ? existing.End : cue.End,
                EnglishText = winner,
                RawChineseText = winner
            };
        }

        return merged;
    }

    private static bool AreNearDuplicateOcrText(string first, string second)
    {
        string a = StripPunctuationAndSpaces(first);
        string b = StripPunctuationAndSpaces(second);
        if (a.Length == 0 || b.Length == 0) return false;
        if (string.Equals(a, b, StringComparison.Ordinal)) return true;
        string shorterText = a.Length <= b.Length ? a : b;
        string longerText = a.Length <= b.Length ? b : a;
        if (shorterText.Length >= 8 && longerText.Contains(shorterText, StringComparison.Ordinal)) return true;
        int maxLen = Math.Max(a.Length, b.Length);
        if (1.0 - (double)LevenshteinDistance(a, b) / maxLen >= 0.70) return true;

        HashSet<string> firstTokens = TokenSet(first);
        HashSet<string> secondTokens = TokenSet(second);
        if (firstTokens.Count == 0 || secondTokens.Count == 0) return false;

        HashSet<string> smaller = firstTokens.Count <= secondTokens.Count ? firstTokens : secondTokens;
        HashSet<string> larger = ReferenceEquals(smaller, firstTokens) ? secondTokens : firstTokens;
        var matchedLargerTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int matchedCount = 0;
        foreach (string token in smaller.OrderByDescending(static token => token.Length))
        {
            string? match = larger
                .Where(candidate => !matchedLargerTokens.Contains(candidate))
                .OrderByDescending(candidate => string.Equals(token, candidate, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(candidate => 1.0 - (double)LevenshteinDistance(token, candidate) /
                    Math.Max(token.Length, candidate.Length))
                .FirstOrDefault(candidate => TokensRoughlyMatch(token, candidate));
            if (match is null) continue;
            matchedLargerTokens.Add(match);
            matchedCount++;
        }

        double fuzzyJaccard = (double)matchedCount / (firstTokens.Count + secondTokens.Count - matchedCount);
        double containment = (double)matchedCount / Math.Min(firstTokens.Count, secondTokens.Count);
        return fuzzyJaccard >= 0.50 ||
            (Math.Min(firstTokens.Count, secondTokens.Count) >= 3 && containment >= 0.60);
    }

    private static bool TokensRoughlyMatch(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;

        string shorter = a.Length <= b.Length ? a : b;
        string longer = a.Length <= b.Length ? b : a;
        if (shorter.Length >= 4 && longer.Contains(shorter, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (shorter.Length >= 5 &&
            (double)shorter.Length / longer.Length >= 0.70 &&
            IsSubsequence(shorter, longer))
        {
            return true;
        }

        return a.Length >= 5 && b.Length >= 5 &&
            1.0 - (double)LevenshteinDistance(a, b) / Math.Max(a.Length, b.Length) >= 0.60;
    }

    private static bool IsSubsequence(string shorter, string longer)
    {
        int shorterIndex = 0;
        foreach (char character in longer)
        {
            if (shorterIndex < shorter.Length &&
                char.ToLowerInvariant(character) == char.ToLowerInvariant(shorter[shorterIndex]))
            {
                shorterIndex++;
            }
        }

        return shorterIndex == shorter.Length;
    }

    private static string PreferCleanerOcrText(string first, string second)
    {
        bool firstGarbage = IsGarbageTransitionText(first);
        bool secondGarbage = IsGarbageTransitionText(second);
        if (firstGarbage != secondGarbage) return firstGarbage ? second : first;
        double Score(string text) => OcrTextQualityScore(text);
        return Score(second) > Score(first) ? second : first;
    }

    private static double OcrTextQualityScore(string text) =>
        TokenSet(text).Count + text.Count(char.IsLetter) * 0.01 - GarbagePenalty(text) * 3.0;

    private static bool IsGarbageTransitionText(string text) => GarbagePenalty(text) >= 0.16;

    private static HashSet<string> TokenSet(string text) =>
        text.Normalize().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(static token => new string(token.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant())
            .Where(static token => token.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    internal static string AssembleSubtitleTextFromBlocks(IEnumerable<(float TopY, string Text, float Score)> blocks)
    {
        var adapted = blocks
            .Select(static b => new OcrDetectedBlock(b.TopY, b.TopY, 0.25f, 0.75f, b.Text, b.Score))
            .ToArray();
        return AssembleSubtitleWithConfidence(adapted).Text;
    }

    internal static (string Text, float Confidence) AssembleSubtitleWithConfidence(IReadOnlyList<OcrDetectedBlock> blocks)
    {
        if (blocks.Count == 0)
        {
            return (string.Empty, 0f);
        }

        var kept = new List<OcrDetectedBlock>(blocks.Count);
        foreach (OcrDetectedBlock block in blocks)
        {
            if (string.IsNullOrWhiteSpace(block.Text))
            {
                continue;
            }

            string clean = block.Text.Trim();
            if (IsTransientOcrArtifact(clean, block.Score) || IsLikelyWatermarkText(clean))
            {
                continue;
            }

            kept.Add(block with { Text = clean });
        }

        if (kept.Count == 0)
        {
            return (string.Empty, 0f);
        }

        var lines = new List<(float CenterY, float Height, List<OcrDetectedBlock> Blocks)>();
        foreach (var block in kept)
        {
            int lineIndex = lines.FindIndex(line =>
                Math.Abs(block.CenterY - line.CenterY) <=
                0.55f * Math.Min(Math.Max(0.001f, block.Height), Math.Max(0.001f, line.Height)));
            if (lineIndex < 0)
            {
                lines.Add((block.CenterY, block.Height, [block]));
            }
            else
            {
                var line = lines[lineIndex];
                // RapidOCR can emit a full word and a noisy substring at the same location.
                // Retain the cleaner representative instead of joining both into one cue.
                int duplicateIndex = line.Blocks.FindIndex(existing =>
                {
                    string existingNorm = NormalizedTokenText(existing.Text);
                    string blockNorm = NormalizedTokenText(block.Text);
                    return Math.Abs(existing.CenterY - block.CenterY) <= 0.55f * Math.Min(existing.Height, block.Height) &&
                        Math.Max(existing.LeftX, block.LeftX) <= Math.Min(existing.RightX, block.RightX) &&
                        existingNorm.Length > 0 && blockNorm.Length > 0 &&
                        (existingNorm.Contains(blockNorm, StringComparison.Ordinal) ||
                         blockNorm.Contains(existingNorm, StringComparison.Ordinal));
                });
                if (duplicateIndex >= 0)
                {
                    OcrDetectedBlock existing = line.Blocks[duplicateIndex];
                    line.Blocks[duplicateIndex] = ScoreOcrRepresentative(existing, block);
                }
                else
                {
                    line.Blocks.Add(block);
                }
                line.CenterY = line.Blocks.Average(static b => b.CenterY);
                line.Height = line.Blocks.Average(static b => Math.Max(0.001f, b.Height));
                lines[lineIndex] = line;
            }
        }

        lines.Sort(static (a, b) => a.CenterY.CompareTo(b.CenterY));
        var sb = new StringBuilder();
        float scoreSum = 0f;
        int keptCount = 0;
        foreach (var line in lines)
        {
            line.Blocks.Sort(static (a, b) => a.LeftX.CompareTo(b.LeftX));
            foreach (OcrDetectedBlock block in line.Blocks)
            {
                string text = block.Text;
                float score = block.Score;
                if (sb.Length > 0)
                {
                    char prevLast = sb[^1];
                    char nextFirst = text[0];
                    bool bothEastAsian = IsCjkOrKanaOrHangul(prevLast) && IsCjkOrKanaOrHangul(nextFirst);
                    if (!bothEastAsian)
                    {
                        sb.Append(' ');
                    }
                }

                sb.Append(text);
                scoreSum += score;
                keptCount++;
            }
        }

        return (sb.ToString().Trim(), keptCount > 0 ? scoreSum / keptCount : 0f);
    }

    private static OcrDetectedBlock ScoreOcrRepresentative(OcrDetectedBlock first, OcrDetectedBlock second)
    {
        double FirstScore(OcrDetectedBlock block) => block.Score + 0.02 * Math.Min(1.0, block.Text.Length / 24.0) - GarbagePenalty(block.Text);
        return FirstScore(second) > FirstScore(first) ? second : first;
    }

    private static double GarbagePenalty(string text)
    {
        int clusters = Regex.Matches(text, "[bcdfghjklmnpqrstvwxyz]{4,}", RegexOptions.IgnoreCase).Count;
        int smearTokens = text.Normalize().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Count(token => token.Length >= 10 &&
                Regex.IsMatch(token, "[bcdfghjklmnpqrstvwxyz]{4,}", RegexOptions.IgnoreCase) &&
                Regex.Matches(token, "([a-z])\\1", RegexOptions.IgnoreCase).Count >= 2);
        return clusters * 0.08 + smearTokens * 0.12;
    }

    private static string NormalizedTokenText(string text) =>
        string.Concat(text.Normalize().Where(char.IsLetterOrDigit)).ToLowerInvariant();

    internal static bool IsLikelyWatermarkText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        string trimmed = text.Trim();
        if (ExplicitUrlRegex().IsMatch(trimmed) ||
            HighRiskDomainRegex().IsMatch(trimmed) ||
            PromoPhraseRegex().IsMatch(trimmed) ||
            PromoContactRegex().IsMatch(trimmed) ||
            SocialHandleRegex().IsMatch(trimmed))
        {
            return true;
        }

        Match generalDomain = GeneralDomainRegex().Match(trimmed);
        if (!generalDomain.Success)
        {
            return false;
        }

        bool hasEastAsian = trimmed.Any(IsCjkOrKanaOrHangul);
        bool hostHasDigit = generalDomain.Groups["host"].Value.Any(char.IsDigit);
        int wordCount = trimmed.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).Length;
        return hasEastAsian || hostHasDigit || wordCount <= 2;
    }

    /// <summary>Returns true when short identical OCR text persists at one spatial location.</summary>
    internal static bool IsPersistentRepeatedText(
        IReadOnlyList<(TimeSpan Timestamp, float CenterY, float CenterX, string Text)> samples)
    {
        if (samples is null || samples.Count < 4) return false;
        foreach (var group in samples.Where(s => !string.IsNullOrWhiteSpace(s.Text))
                     .GroupBy(s => StripPunctuationAndSpaces(s.Text), StringComparer.OrdinalIgnoreCase))
        {
            if (group.Key.Length is 0 or > 64 || group.Count() < 4) continue;
            var items = group.ToArray();
            bool fixedPosition = items.Max(s => s.CenterY) - items.Min(s => s.CenterY) <= 0.08f &&
                                 items.Max(s => s.CenterX) - items.Min(s => s.CenterX) <= 0.16f;
            bool spansTenSeconds = items.Max(s => s.Timestamp) - items.Min(s => s.Timestamp) >= TimeSpan.FromSeconds(10);
            if (fixedPosition && (spansTenSeconds || items.Length >= 4)) return true;
        }
        return false;
    }

    internal static bool IsEdgeOrCornerPinned(
        OcrDetectedBlock candidate,
        IReadOnlyList<OcrDetectedBlock> frameBlocks)
    {
        if (candidate.CenterX is < 0.28f or > 0.72f)
        {
            return true;
        }

        foreach (OcrDetectedBlock other in frameBlocks)
        {
            if (ReferenceEquals(other, candidate))
            {
                continue;
            }

            bool otherCentered = other.CenterX is >= 0.33f and <= 0.67f;
            bool verticallySeparated = Math.Abs(other.CenterY - candidate.CenterY) >= 0.16f;
            if (!otherCentered || !verticallySeparated)
            {
                continue;
            }

            bool inEdgeBand = candidate.BottomY <= 0.24f || candidate.TopY >= 0.85f;
            bool noticeablySmaller = candidate.Height > 0f && other.Height > 0f &&
                                     candidate.Height < other.Height * 0.72f;
            if (inEdgeBand || noticeablySmaller)
            {
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<OcrDetectedBlock> RunRapidOcrOnFrame(
        RapidOcr ocr,
        RapidOcrOptions options,
        VideoSubtitleFrame frame,
        CancellationToken ct)
    {
        using var bmp = new SKBitmap(frame.Width, frame.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        int expectedBytes = frame.Width * frame.Height * 4;
        if (frame.BgraPixels.Length < expectedBytes || frame.Width <= 0 || frame.Height <= 0)
        {
            return [];
        }

        Marshal.Copy(frame.BgraPixels, 0, bmp.GetPixels(), expectedBytes);
        OcrResult result = ocr.Detect(bmp, options);
        ct.ThrowIfCancellationRequested();

        if (result.TextBlocks is not { Length: > 0 })
        {
            return [];
        }

        float invWidth = 1f / frame.Width;
        float invHeight = 1f / frame.Height;
        var blocks = new List<OcrDetectedBlock>(result.TextBlocks.Length);
        foreach (TextBlock block in result.TextBlocks)
        {
            float blockScore = block.CharScores is { Length: > 0 }
                ? block.CharScores.Average()
                : 0f;
            if (blockScore < MinCharScore || string.IsNullOrWhiteSpace(block.Text))
            {
                continue;
            }

            float minY = 0f;
            float maxY = 0f;
            float minX = 0.25f;
            float maxX = 0.75f;
            if (block.BoxPoints is { Length: > 0 })
            {
                minY = Math.Clamp(block.BoxPoints.Min(static p => p.Y) * invHeight, 0f, 1f);
                maxY = Math.Clamp(block.BoxPoints.Max(static p => p.Y) * invHeight, 0f, 1f);
                minX = Math.Clamp(block.BoxPoints.Min(static p => p.X) * invWidth, 0f, 1f);
                maxX = Math.Clamp(block.BoxPoints.Max(static p => p.X) * invWidth, 0f, 1f);
            }

            blocks.Add(new OcrDetectedBlock(minY, maxY, minX, maxX, block.Text.Trim(), blockScore));
        }

        return blocks;
    }

    private sealed class WatermarkPersistenceTracker
    {
        private const int MaxCandidates = 64;
        private const int MaxSuppressed = 32;
        private static readonly TimeSpan CenteredPersistenceDuration = TimeSpan.FromSeconds(12);
        private static readonly TimeSpan EdgePersistenceDuration = TimeSpan.FromSeconds(6);
        private static readonly TimeSpan CoOccurringSwitchMinDuration = TimeSpan.FromSeconds(4);

        private string? _mediaKey;
        private readonly List<CandidateEntry> _candidates = [];
        private readonly List<SuppressedSignature> _suppressed = [];

        public void BeginMedia(string mediaPath)
        {
            string normalizedKey = NormalizeMediaKey(mediaPath);
            if (!string.Equals(_mediaKey, normalizedKey, StringComparison.OrdinalIgnoreCase))
            {
                _mediaKey = normalizedKey;
                _candidates.Clear();
                _suppressed.Clear();
            }
        }

        public IReadOnlyList<OcrDetectedBlock> FilterAndTrackFrameBlocks(
            TimeSpan timestamp,
            IReadOnlyList<OcrDetectedBlock> rawBlocks)
        {
            if (_candidates.Count > 0 && timestamp - _candidates.Max(static c => c.MaxTimestamp) > TimeSpan.FromSeconds(30))
            {
                _candidates.Clear();
                _suppressed.Clear();
            }

            if (rawBlocks.Count == 0)
            {
                return [];
            }

            var validNonPromo = new List<OcrDetectedBlock>(rawBlocks.Count);
            foreach (OcrDetectedBlock block in rawBlocks)
            {
                if (string.IsNullOrWhiteSpace(block.Text) || block.Score < MinCharScore)
                {
                    continue;
                }

                string clean = block.Text.Trim();
                if (IsTransientOcrArtifact(clean, block.Score) || IsLikelyWatermarkText(clean))
                {
                    continue;
                }

                validNonPromo.Add(clean == block.Text ? block : block with { Text = clean });
            }

            if (validNonPromo.Count == 0)
            {
                return [];
            }

            for (int i = 0; i < validNonPromo.Count; i++)
            {
                OcrDetectedBlock block = validNonPromo[i];
                if (MatchesAnySuppressed(block))
                {
                    continue;
                }

                bool isEdgePinned = IsEdgeOrCornerPinned(block, validNonPromo);
                CandidateEntry entry = FindOrAddCandidate(block, timestamp);
                if (timestamp < entry.MinTimestamp) entry.MinTimestamp = timestamp;
                if (timestamp > entry.MaxTimestamp) entry.MaxTimestamp = timestamp;
                entry.EvaluatedSightings++;
                if (StripPunctuationAndSpaces(entry.Text).Length <= 64 &&
                    string.Equals(StripPunctuationAndSpaces(entry.Text), StripPunctuationAndSpaces(block.Text), StringComparison.OrdinalIgnoreCase))
                {
                    entry.ExactSightings++;
                }
                if (isEdgePinned)
                {
                    entry.EdgePinnedSightings++;
                }

                for (int j = 0; j < validNonPromo.Count; j++)
                {
                    if (i == j)
                    {
                        continue;
                    }

                    OcrDetectedBlock other = validNonPromo[j];
                    if (Math.Abs(other.CenterY - block.CenterY) > 0.10f &&
                        !MatchesAnySuppressed(other))
                    {
                        string otherNorm = StripPunctuationAndSpaces(other.Text);
                        if (otherNorm.Length > 0 && entry.CoOccurringOtherTexts.Count < 16)
                        {
                            entry.CoOccurringOtherTexts.Add(otherNorm);
                        }
                    }
                }

                if (ShouldPromoteCandidate(entry))
                {
                    AddSuppressed(new SuppressedSignature(entry.CenterY, entry.CenterX, entry.Text));
                    _candidates.Remove(entry);
                }
            }

            return FilterSuppressedBlocks(validNonPromo);
        }

        public IReadOnlyList<OcrDetectedBlock> FilterSuppressedBlocks(IReadOnlyList<OcrDetectedBlock> blocks)
        {
            if (blocks.Count == 0 || _suppressed.Count == 0)
            {
                return blocks;
            }

            List<OcrDetectedBlock>? kept = null;
            for (int i = 0; i < blocks.Count; i++)
            {
                OcrDetectedBlock block = blocks[i];
                if (MatchesAnySuppressed(block))
                {
                    kept ??= blocks.Take(i).ToList();
                }
                else
                {
                    kept?.Add(block);
                }
            }

            return kept ?? blocks;
        }

        private CandidateEntry FindOrAddCandidate(OcrDetectedBlock block, TimeSpan timestamp)
        {
            foreach (CandidateEntry existing in _candidates)
            {
                if (MatchesSpatiallyAndTextually(existing.CenterY, existing.CenterX, existing.Text, block))
                {
                    if (block.Text.Length > existing.Text.Length)
                    {
                        existing.Text = block.Text;
                    }

                    return existing;
                }
            }

            if (_candidates.Count >= MaxCandidates)
            {
                _candidates.RemoveAt(0);
            }

            var created = new CandidateEntry(block.CenterY, block.CenterX, block.Text, timestamp);
            _candidates.Add(created);
            return created;
        }

        private bool MatchesAnySuppressed(OcrDetectedBlock block)
        {
            foreach (SuppressedSignature sig in _suppressed)
            {
                if (MatchesSpatiallyAndTextually(sig.CenterY, sig.CenterX, sig.Text, block))
                {
                    return true;
                }
            }

            return false;
        }

        private void AddSuppressed(SuppressedSignature signature)
        {
            if (_suppressed.Count >= MaxSuppressed)
            {
                _suppressed.RemoveAt(0);
            }

            _suppressed.Add(signature);
        }

        private static bool ShouldPromoteCandidate(CandidateEntry entry)
        {
            TimeSpan span = entry.MaxTimestamp - entry.MinTimestamp;
            if (entry.ExactSightings >= 4 && (span >= TimeSpan.FromSeconds(10) || entry.EdgePinnedSightings > 0))
            {
                return true;
            }
            if (entry.EvaluatedSightings >= 10 && span >= CenteredPersistenceDuration)
            {
                return true;
            }

            if (entry.EdgePinnedSightings >= 4 && entry.EvaluatedSightings >= 5 && span >= EdgePersistenceDuration)
            {
                return true;
            }

            return entry.CoOccurringOtherTexts.Count >= 3 &&
                   (entry.EdgePinnedSightings >= 1 || span >= CoOccurringSwitchMinDuration);
        }

        private static bool MatchesSpatiallyAndTextually(
            float refCenterY,
            float refCenterX,
            string refText,
            OcrDetectedBlock block)
        {
            if (Math.Abs(refCenterY - block.CenterY) > 0.08f ||
                Math.Abs(refCenterX - block.CenterX) > 0.16f)
            {
                return false;
            }

            return AreWatermarkTextsSimilar(refText, block.Text);
        }

        private static bool AreWatermarkTextsSimilar(string aRaw, string bRaw)
        {
            if (string.Equals(aRaw, bRaw, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string a = StripPunctuationAndSpaces(aRaw);
            string b = StripPunctuationAndSpaces(bRaw);
            if (a.Length == 0 || b.Length == 0)
            {
                return false;
            }

            if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            int maxLen = Math.Max(a.Length, b.Length);
            return maxLen > 2 && (1.0 - ((double)LevenshteinDistance(a, b) / maxLen)) >= 0.78;
        }

        private static string NormalizeMediaKey(string mediaPath)
        {
            if (string.IsNullOrWhiteSpace(mediaPath))
            {
                return string.Empty;
            }

            try
            {
                return Uri.TryCreate(mediaPath, UriKind.Absolute, out Uri? uri) && !uri.IsFile
                    ? mediaPath.Trim()
                    : Path.GetFullPath(mediaPath);
            }
            catch
            {
                return mediaPath.Trim();
            }
        }

        private sealed class CandidateEntry(float centerY, float centerX, string text, TimeSpan timestamp)
        {
            public float CenterY { get; } = centerY;
            public float CenterX { get; } = centerX;
            public string Text { get; set; } = text;
            public TimeSpan MinTimestamp { get; set; } = timestamp;
            public TimeSpan MaxTimestamp { get; set; } = timestamp;
            public int EvaluatedSightings { get; set; }
            public int EdgePinnedSightings { get; set; }
            public int ExactSightings { get; set; }
            public HashSet<string> CoOccurringOtherTexts { get; } = new(StringComparer.OrdinalIgnoreCase);
        }

        private readonly record struct SuppressedSignature(float CenterY, float CenterX, string Text);
    }

    private static bool AreMatchingOcrLines(string first, string second)
    {
        if (string.Equals(first, second, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string a = StripPunctuationAndSpaces(first);
        string b = StripPunctuationAndSpaces(second);
        if (a.Length == 0 || b.Length == 0)
        {
            return false;
        }

        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        int maxLen = Math.Max(a.Length, b.Length);
        if (maxLen <= 2)
        {
            return false;
        }

        int dist = LevenshteinDistance(a, b);
        if (1.0 - ((double)dist / maxLen) >= 0.70) return true;
        HashSet<string> firstTokens = TokenSet(first);
        HashSet<string> secondTokens = TokenSet(second);
        if (firstTokens.Count == 0 || secondTokens.Count == 0) return false;
        int intersection = firstTokens.Intersect(secondTokens, StringComparer.OrdinalIgnoreCase).Count();
        double union = firstTokens.Union(secondTokens, StringComparer.OrdinalIgnoreCase).Count();
        if (intersection / union >= 0.55) return true;
        HashSet<string> shorter = firstTokens.Count <= secondTokens.Count ? firstTokens : secondTokens;
        HashSet<string> longer = ReferenceEquals(shorter, firstTokens) ? secondTokens : firstTokens;
        return shorter.Count >= 3 && (double)shorter.Count(longer.Contains) / shorter.Count >= 0.75;
    }

    private static bool IsTransientOcrArtifact(string text, float score)
    {
        int cjkCount = 0;
        int alphaNumCount = 0;
        foreach (char ch in text)
        {
            if (IsCjkOrKanaOrHangul(ch))
            {
                cjkCount++;
            }
            else if (char.IsLetterOrDigit(ch))
            {
                alphaNumCount++;
            }
        }

        if (cjkCount == 0 && alphaNumCount <= 2 && score < 0.94f)
        {
            return true;
        }

        return cjkCount == 0 && alphaNumCount == 0;
    }

    private static bool IsCjkOrKanaOrHangul(char ch) =>
        ch is (>= '\u4E00' and <= '\u9FFF')
            or (>= '\u3400' and <= '\u4DBF')
            or (>= '\u3040' and <= '\u30FF')
            or (>= '\uAC00' and <= '\uD7AF');

    private static string StripPunctuationAndSpaces(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char ch in text)
        {
            if (!char.IsWhiteSpace(ch) && !char.IsPunctuation(ch) && !char.IsSymbol(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
            }
        }

        return sb.ToString();
    }

    private static int LevenshteinDistance(string a, string b)
    {
        int[] prev = new int[b.Length + 1];
        int[] curr = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++)
        {
            prev[j] = j;
        }

        for (int i = 1; i <= a.Length; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }

            (prev, curr) = (curr, prev);
        }

        return prev[b.Length];
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _disposeCts.Cancel();
        await _ocrGate.WaitAsync().ConfigureAwait(false);
        try
        {
            _ownedOcr?.Dispose();
        }
        finally
        {
            _ocrGate.Release();
            _ocrGate.Dispose();
            _disposeCts.Dispose();
        }
    }
}

/// <summary>Resolved ONNX model bundle passed to <see cref="HardsubOcrTranslator"/>.</summary>
public sealed record OcrModelSetDescriptor(RapidOcrModelSet ModelSet, bool UsesPPOCRv6);
