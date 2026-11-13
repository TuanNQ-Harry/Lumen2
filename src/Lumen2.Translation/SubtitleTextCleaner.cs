using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Lumen2.Core.Models;

namespace Lumen2.Translation;

/// <summary>
/// Cleans, filters, timing-optimizes, wraps, and ASS-formats Whisper ZH-to-EN subtitle cues.
/// Incorporates anti-hallucination, 3/4 gap extension, and balanced wrapping heuristics.
/// </summary>
public static partial class SubtitleTextCleaner
{
    /// <summary>
    /// Default bottom-center ASS style override tag (<c>{\an2\fs42\bord2\shad1\1c&amp;H00FFFFFF&amp;\3c&amp;H80000000&amp;}</c>).
    /// </summary>
    public const string DefaultAssStyleOverride = @"{\an2\fs42\bord2\shad1\1c&H00FFFFFF&\3c&H80000000&}";

    private const int DefaultFontSize = 42;
    private const int DefaultMaxCharsPerLine = 42;
    private const int MaxUnbrokenTokenLength = 30;
    private const int MinRepeatedCharRun = 8;

    private static readonly string[] HallucinationKeywords =
    [
        "请不吝点赞",
        "订阅",
        "转发",
        "打赏支持",
        "明镜",
        "字幕由",
        "优优独播剧场",
        "感谢观看",
        "谢谢收看",
        "amara.org",
        "subtitles by"
    ];

    [GeneratedRegex(@"<\|[^|>]+\|>", RegexOptions.Compiled)]
    private static partial Regex WhisperSpecialTokenRegex();

    [GeneratedRegex(@"\s+", RegexOptions.Compiled)]
    private static partial Regex MultiWhitespaceRegex();

    /// <summary>
    /// Cleans a raw Whisper output segment and returns <see langword="null"/> if it is a hallucination,
    /// non-speech SFX marker, repeat loop, or malformed token.
    /// </summary>
    public static string? CleanSegmentText(string? rawText, string? previousText = null)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return null;
        }

        string stripped = WhisperSpecialTokenRegex().Replace(rawText, " ");
        string normalized = NormalizeWhitespace(stripped);
        if (IsHallucinationOrNoise(normalized, previousText))
        {
            return null;
        }

        return normalized;
    }

    /// <summary>
    /// Returns true if <paramref name="text"/> is empty, bracketed SFX, known ZH spam,
    /// an unbroken overlong token, a character/phrase loop, or an immediate duplicate of <paramref name="previousText"/>.
    /// </summary>
    public static bool IsHallucinationOrNoise(string? text, string? previousText = null)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        string trimmed = NormalizeWhitespace(text);
        if (trimmed.Length == 0)
        {
            return true;
        }

        // Bracketed non-speech markers (VideoCaptioner faster_whisper.py / whisper_cpp.py & subtitleedit)
        if (trimmed.StartsWith('【') ||
            trimmed.StartsWith('[') ||
            trimmed.StartsWith('(') ||
            trimmed.StartsWith('（'))
        {
            return true;
        }

        if ((trimmed.StartsWith('*') && trimmed.EndsWith('*') && trimmed.Length >= 2) ||
            trimmed.All(static c => char.IsPunctuation(c) || char.IsSymbol(c) || char.IsWhiteSpace(c)))
        {
            return true;
        }

        foreach (string keyword in HallucinationKeywords)
        {
            if (trimmed.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(previousText) && AreEquivalentLines(trimmed, previousText))
        {
            return true;
        }

        if (HasRepeatedCharRun(trimmed, MinRepeatedCharRun))
        {
            return true;
        }

        string[] tokens = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (string token in tokens)
        {
            if (token.Length > MaxUnbrokenTokenLength)
            {
                return true;
            }
        }

        if (HasRepeatedPhraseLoop(tokens))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Removes consecutive duplicate cues and applies anti-flicker timing optimization.
    /// </summary>
    public static IReadOnlyList<TranslatedCue> FilterAndNormalizeCues(IReadOnlyList<TranslatedCue> cues)
    {
        if (cues.Count == 0)
        {
            return [];
        }

        var filtered = new List<TranslatedCue>(cues.Count);
        string? previousKept = null;

        foreach (TranslatedCue cue in cues)
        {
            string? cleaned = CleanSegmentText(cue.EnglishText, previousKept);
            if (cleaned is null)
            {
                continue;
            }

            filtered.Add(cue with { EnglishText = cleaned });
            previousKept = cleaned;
        }

        return OptimizeTiming(filtered);
    }

    /// <summary>
    /// Extends cue end times across gaps smaller than <paramref name="gapThreshold"/> (default 1000 ms)
    /// by 3/4 of the gap and enforces a minimum duration (default 600 ms) without overlapping neighbors.
    /// </summary>
    public static IReadOnlyList<TranslatedCue> OptimizeTiming(
        IReadOnlyList<TranslatedCue> cues,
        TimeSpan? gapThreshold = null,
        TimeSpan? minDuration = null)
    {
        if (cues.Count == 0)
        {
            return [];
        }

        TimeSpan threshold = gapThreshold ?? TimeSpan.FromMilliseconds(1000);
        TimeSpan minimum = minDuration ?? TimeSpan.FromMilliseconds(600);
        TimeSpan minPositive = TimeSpan.FromMilliseconds(1);

        var sorted = cues
            .Where(static c => !string.IsNullOrWhiteSpace(c.EnglishText))
            .OrderBy(static c => c.Start)
            .ThenBy(static c => c.End)
            .Select(c =>
            {
                TimeSpan start = c.Start < TimeSpan.Zero ? TimeSpan.Zero : c.Start;
                TimeSpan end = c.End > start ? c.End : start + TimeSpan.FromMilliseconds(100);
                return c with { Start = start, End = end };
            })
            .ToArray();

        if (sorted.Length == 0)
        {
            return [];
        }

        // Clamp any initial overlaps before extending across positive gaps.
        for (int i = 0; i < sorted.Length - 1; i++)
        {
            if (sorted[i].End > sorted[i + 1].Start)
            {
                TimeSpan clampedEnd = sorted[i + 1].Start;
                if (clampedEnd <= sorted[i].Start)
                {
                    clampedEnd = sorted[i].Start + minPositive;
                    sorted[i + 1] = sorted[i + 1] with
                    {
                        Start = clampedEnd,
                        End = sorted[i + 1].End > clampedEnd ? sorted[i + 1].End : clampedEnd + minPositive
                    };
                }

                sorted[i] = sorted[i] with { End = clampedEnd };
            }
        }

        for (int i = 0; i < sorted.Length; i++)
        {
            TranslatedCue current = sorted[i];
            TimeSpan targetEnd = current.End;

            if (i < sorted.Length - 1)
            {
                TimeSpan nextStart = sorted[i + 1].Start;
                TimeSpan gap = nextStart - current.End;

                if (gap > TimeSpan.Zero && gap < threshold)
                {
                    long extensionTicks = (gap.Ticks * 3) / 4;
                    targetEnd = current.End + TimeSpan.FromTicks(extensionTicks);
                }

                if (targetEnd - current.Start < minimum && nextStart > targetEnd)
                {
                    TimeSpan minTarget = current.Start + minimum;
                    targetEnd = minTarget <= nextStart ? minTarget : nextStart;
                }

                if (targetEnd > nextStart)
                {
                    targetEnd = nextStart;
                }
            }
            else if (targetEnd - current.Start < minimum)
            {
                targetEnd = current.Start + minimum;
            }

            if (targetEnd > current.End)
            {
                sorted[i] = current with { End = targetEnd };
            }
        }

        return sorted;
    }

    /// <summary>
    /// Wraps English subtitle text into at most two visually balanced lines joined with <c>\N</c>
    /// near <paramref name="maxCharsPerLine"/>, escaping ASS override delimiters.
    /// </summary>
    public static string WrapEnglishBalanced(string text, int maxCharsPerLine = DefaultMaxCharsPerLine)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCharsPerLine, 8);

        string normalized = NormalizeWhitespace(text);
        if (normalized.Length == 0)
        {
            return string.Empty;
        }

        if (normalized.Length <= maxCharsPerLine)
        {
            return EscapeAssText(normalized);
        }

        string[] words = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length <= 1)
        {
            return EscapeAssText(normalized);
        }

        int bestSplitIndex = -1;
        int bestBothFitDiff = int.MaxValue;
        int bestFallbackScore = int.MaxValue;
        int bestFallbackIndex = 1;

        for (int split = 1; split < words.Length; split++)
        {
            int len1 = ComputeJoinedLength(words, 0, split);
            int len2 = ComputeJoinedLength(words, split, words.Length);
            int diff = Math.Abs(len1 - len2);

            if (len1 <= maxCharsPerLine && len2 <= maxCharsPerLine)
            {
                if (diff < bestBothFitDiff)
                {
                    bestBothFitDiff = diff;
                    bestSplitIndex = split;
                }
            }
            else
            {
                int overflowPenalty = Math.Max(len1, len2) * 2 + diff;
                if (overflowPenalty < bestFallbackScore)
                {
                    bestFallbackScore = overflowPenalty;
                    bestFallbackIndex = split;
                }
            }
        }

        int chosenSplit = bestSplitIndex >= 1 ? bestSplitIndex : bestFallbackIndex;
        string line1 = EscapeAssText(string.Join(' ', words, 0, chosenSplit));
        string line2 = EscapeAssText(string.Join(' ', words, chosenSplit, words.Length - chosenSplit));

        return $"{line1}\\N{line2}";
    }

    /// <summary>
    /// Escapes ASS special characters (<c>\</c>, <c>{</c>, <c>}</c>) and normalizes embedded newlines.
    /// </summary>
    public static string EscapeAssText(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        string singleLine = NormalizeWhitespace(text);
        var sb = new StringBuilder(singleLine.Length + 8);
        foreach (char ch in singleLine)
        {
            switch (ch)
            {
                case '\\':
                    sb.Append(@"\\");
                    break;
                case '{':
                    sb.Append(@"\{");
                    break;
                case '}':
                    sb.Append(@"\}");
                    break;
                default:
                    sb.Append(ch);
                    break;
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Builds an ASS inline override block matching <see cref="DefaultAssStyleOverride"/> with optional font size and color.
    /// </summary>
    public static string BuildAssStyleOverride(int fontSize = DefaultFontSize, string? subColor = null)
    {
        int effectiveSize = fontSize > 0 ? fontSize : DefaultFontSize;
        string assColor = ToAssColorTag(subColor);

        if (effectiveSize == DefaultFontSize && string.Equals(assColor, "&H00FFFFFF&", StringComparison.Ordinal))
        {
            return DefaultAssStyleOverride;
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{{\\an2\\fs{effectiveSize}\\bord2\\shad1\\1c{assColor}\\3c&H80000000&}}");
    }

    /// <summary>
    /// Formats an English subtitle cue as an ASS <c>Dialogue:</c> event line ready for libmpv <c>osd-overlay</c>.
    /// </summary>
    public static string FormatAssDialogueEvent(
        string englishText,
        int fontSize = DefaultFontSize,
        string? subColor = null,
        int maxCharsPerLine = DefaultMaxCharsPerLine)
    {
        string wrapped = WrapEnglishBalanced(englishText, maxCharsPerLine);
        if (wrapped.Length == 0)
        {
            return string.Empty;
        }

        string style = BuildAssStyleOverride(fontSize, subColor);
        return $"Dialogue: 0,0:00:00.00,9:59:59.00,Default,,0,0,0,,{style}{wrapped}";
    }

    /// <summary>
    /// Formats a <see cref="TranslatedCue"/> as an ASS <c>Dialogue:</c> event line ready for libmpv <c>osd-overlay</c>.
    /// </summary>
    public static string FormatAssDialogueEvent(
        TranslatedCue cue,
        int fontSize = DefaultFontSize,
        string? subColor = null,
        int maxCharsPerLine = DefaultMaxCharsPerLine)
    {
        ArgumentNullException.ThrowIfNull(cue);
        return FormatAssDialogueEvent(cue.EnglishText, fontSize, subColor, maxCharsPerLine);
    }

    internal static bool AreEquivalentLines(string first, string second) =>
        string.Equals(NormalizeComparisonKey(first), NormalizeComparisonKey(second), StringComparison.OrdinalIgnoreCase);

    internal static string NormalizeComparisonKey(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(text.Length);
        bool prevSpace = true;

        foreach (char ch in text)
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
                prevSpace = false;
            }
            else if (char.IsWhiteSpace(ch) && !prevSpace)
            {
                sb.Append(' ');
                prevSpace = true;
            }
        }

        return sb.ToString().Trim();
    }

    private static string NormalizeWhitespace(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        return MultiWhitespaceRegex().Replace(text, " ").Trim();
    }

    private static int ComputeJoinedLength(string[] words, int startInclusive, int endExclusive)
    {
        int length = 0;
        for (int i = startInclusive; i < endExclusive; i++)
        {
            if (i > startInclusive)
            {
                length++;
            }

            length += words[i].Length;
        }

        return length;
    }

    private static bool HasRepeatedCharRun(string text, int minRunLength)
    {
        int run = 1;
        for (int i = 1; i < text.Length; i++)
        {
            if (text[i] == text[i - 1] && !char.IsWhiteSpace(text[i]))
            {
                run++;
                if (run >= minRunLength)
                {
                    return true;
                }
            }
            else
            {
                run = 1;
            }
        }

        return false;
    }

    private static bool HasRepeatedPhraseLoop(string[] rawTokens)
    {
        if (rawTokens.Length < 4)
        {
            return false;
        }

        string[] tokens = new string[rawTokens.Length];
        int validCount = 0;
        foreach (string raw in rawTokens)
        {
            string cleaned = NormalizeComparisonKey(raw);
            if (cleaned.Length > 0)
            {
                tokens[validCount++] = cleaned;
            }
        }

        if (validCount < 4)
        {
            return false;
        }

        // Check consecutive n-gram repeats of length 1..4 occurring >= 4 times in a row.
        for (int gramLen = 1; gramLen <= 4; gramLen++)
        {
            if (validCount < gramLen * 4)
            {
                continue;
            }

            for (int start = 0; start <= validCount - gramLen * 4; start++)
            {
                int consecutive = 1;
                int cursor = start + gramLen;
                while (cursor + gramLen <= validCount &&
                       TokensSliceEqual(tokens, start, cursor, gramLen))
                {
                    consecutive++;
                    cursor += gramLen;
                }

                if (consecutive >= 4)
                {
                    return true;
                }
            }
        }

        // Check extreme low lexical diversity on long outputs (e.g. "ok yes ok yes ok yes ok yes").
        if (validCount >= 8)
        {
            var unique = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < validCount; i++)
            {
                unique.Add(tokens[i]);
            }

            if ((double)unique.Count / validCount <= 0.28)
            {
                return true;
            }
        }

        return false;
    }

    private static bool TokensSliceEqual(string[] tokens, int firstStart, int secondStart, int length)
    {
        for (int i = 0; i < length; i++)
        {
            if (!string.Equals(tokens[firstStart + i], tokens[secondStart + i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static string ToAssColorTag(string? color)
    {
        if (string.IsNullOrWhiteSpace(color))
        {
            return "&H00FFFFFF&";
        }

        string trimmed = color.Trim();
        if (trimmed.StartsWith("&H", StringComparison.OrdinalIgnoreCase) && trimmed.EndsWith('&'))
        {
            return trimmed;
        }

        if (trimmed.StartsWith('#'))
        {
            ReadOnlySpan<char> hex = trimmed.AsSpan(1);
            if (hex.Length == 6 &&
                byte.TryParse(hex[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r6) &&
                byte.TryParse(hex.Slice(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g6) &&
                byte.TryParse(hex.Slice(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b6))
            {
                return $"&H00{b6:X2}{g6:X2}{r6:X2}&";
            }

            if (hex.Length == 8 &&
                byte.TryParse(hex[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte a8) &&
                byte.TryParse(hex.Slice(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r8) &&
                byte.TryParse(hex.Slice(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g8) &&
                byte.TryParse(hex.Slice(6, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b8))
            {
                // ASS alpha is inverted relative to ARGB (00 = opaque, FF = transparent).
                byte assAlpha = (byte)(255 - a8);
                return $"&H{assAlpha:X2}{b8:X2}{g8:X2}{r8:X2}&";
            }
        }

        return "&H00FFFFFF&";
    }
}
