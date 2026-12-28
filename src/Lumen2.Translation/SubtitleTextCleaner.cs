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
    /// Default bottom-center ASS style override tag (<c>{\an2\fs42\bord2\shad1\1c&amp;H00FFFFFF&amp;\3c&amp;H000000&amp;}</c>).
    /// </summary>
    public const string DefaultAssStyleOverride = @"{\an2\fs42\bord2\shad1\1c&H00FFFFFF&\3c&H000000&}";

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
        "ご視聴ありがとうござ",
        "チャンネル登録よろしく",
        "チャンネル登録お願い",
        "字幕制作",
        "구독과 좋아요",
        "시청해주셔서 감사",
        "시청해 주셔서 감사",
        "한글자막",
        "자막 제공",
        "amara.org",
        "ming pao",
        "中文字幕",
        "字幕提供",
        "我们需要使用简体中文",
        "以下是普通话的句子",
        "subtitles by",
        "thanks for watching",
        "thank you for watching",
        "please subscribe",
        "like and subscribe",
        "subscribe to my channel",
        "captioned by",
        "translated by"
    ];

    [GeneratedRegex(@"<\|[^|>]+\|>", RegexOptions.Compiled)]
    private static partial Regex WhisperSpecialTokenRegex();

    [GeneratedRegex(@"\s+", RegexOptions.Compiled)]
    private static partial Regex MultiWhitespaceRegex();

    /// <summary>
    /// Cleans a raw Whisper output segment and returns <see langword="null"/> if it is a hallucination,
    /// non-speech SFX marker, repeat loop, or malformed token.
    /// </summary>
    public static string? CleanSegmentText(string? rawText, string? previousText = null) =>
        CleanSegmentText(rawText, previousText, allowNativeSourceScript: false, sourceLanguage: "zh", targetLanguage: "en");

    /// <summary>
    /// Cleans a raw Whisper/MT segment with language-aware script rules.
    /// When <paramref name="allowNativeSourceScript"/> is true (native Stage-1 ASR before Stage-2 translation),
    /// Han/Kana/Hangul script is retained while SFX brackets, repeats, and spam are still removed.
    /// </summary>
    public static string? CleanSegmentText(
        string? rawText,
        string? previousText,
        bool allowNativeSourceScript,
        string? sourceLanguage = "zh",
        string? targetLanguage = "en")
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return null;
        }

        string stripped = WhisperSpecialTokenRegex().Replace(rawText, " ");
        string prepared = StripDoubledQuotesAndUnwrapSpeechBrackets(NormalizeWhitespace(stripped));
        if (prepared.Length == 0)
        {
            return null;
        }

        bool isZhToEn = !allowNativeSourceScript &&
                        string.Equals(sourceLanguage, "zh", StringComparison.OrdinalIgnoreCase) &&
                        TranslationLanguages.IsEnglishTarget(targetLanguage);

        string normalized = isZhToEn
            ? NormalizeCommonMistranslations(prepared)
            : prepared;

        if (!allowNativeSourceScript && TranslationLanguages.IsLatinScriptTarget(targetLanguage))
        {
            normalized = StripResidualInlineCjkWhenPredominantlyEnglish(normalized);
        }

        if (IsHallucinationOrNoiseCore(normalized, previousText, allowNativeSourceScript, targetLanguage))
        {
            return null;
        }

        return normalized;
    }

    /// <summary>
    /// Returns true if <paramref name="text"/> contains musical-note markers commonly emitted over BGM.
    /// </summary>
    public static bool ContainsMusicSymbol(string? text) =>
        !string.IsNullOrEmpty(text) && (text.Contains('♪') || text.Contains('♫'));

    private static readonly string[] BracketedSfxKeywords =
    [
        "music",
        "applause",
        "laugh",
        "sigh",
        "breath",
        "pant",
        "groan",
        "moan",
        "gasp",
        "cry",
        "sob",
        "cough",
        "silence",
        "inaudible",
        "the end",
        "sfx",
        "sound",
        "audio",
        "noise",
        "cheer",
        "footstep",
        "door",
        "phone",
        "ring",
        "字幕",
        "音乐",
        "掌声",
        "笑",
        "呼吸",
        "喘息",
        "呻吟",
        "音效",
        "音楽",
        "効果音",
        "笑い",
        "拍手",
        "ため息",
        "음악",
        "박수",
        "웃음",
        "한숨",
        "효과음"
    ];

    private static string StripDoubledQuotesAndUnwrapSpeechBrackets(string text)
    {
        if (text.Length == 0)
        {
            return string.Empty;
        }

        string current = text;
        if (current.Length >= 4 &&
            current.StartsWith("\"\"", StringComparison.Ordinal) &&
            current.EndsWith("\"\"", StringComparison.Ordinal))
        {
            current = current[2..^2].Trim();
        }

        // Preserve rejection for CJK square-corner SFX brackets 【...】 and subtitle credits,
        // while unwrapping real multi-word dialogue wrapped in (...) / （...） / [...] by Whisper.
        if (current.Length >= 2)
        {
            char open = current[0];
            char close = current[^1];
            bool matchingBracket =
                (open == '(' && close == ')') ||
                (open == '[' && close == ']') ||
                (open == '（' && close == '）');

            if (matchingBracket)
            {
                string inner = current[1..^1].Trim();
                if (!IsBracketedSfxOrCredit(inner))
                {
                    return inner;
                }
            }
        }

        return current;
    }

    private static bool IsBracketedSfxOrCredit(string inner)
    {
        if (inner.Length == 0)
        {
            return true;
        }

        foreach (string kw in BracketedSfxKeywords)
        {
            if (inner.Contains(kw, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        foreach (string kw in HallucinationKeywords)
        {
            if (inner.Contains(kw, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // Short 1-3 word parenthesized/bracketed cues are overwhelmingly stage directions such as (The end), [Music], (sighs).
        int wordCount = inner.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        return wordCount <= 3;
    }

    private static readonly string[] NonLexicalVocalizations =
    [
        "ah",
        "aah",
        "aaah",
        "oh",
        "ooh",
        "ugh",
        "hmm",
        "hm",
        "mmm",
        "mm",
        "uh",
        "uhh",
        "eh",
        "ha",
        "haa"
    ];

    private static string NormalizeCommonMistranslations(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        // Fix high-frequency Mandarin homophone mistranslations in Whisper single-pass zh->en translate mode:
        // 1. 阳气 (yángqì, yang/vital energy) -> 氧气 (yǎngqì, "oxygen in your body")
        string result = Regex.Replace(
            text,
            @"\boxygen\s+(in|inside)\s+(your|my|his|her|the)\s+body\b",
            "yang energy $1 $2 body",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // 2. 失去贞洁 (shīqù zhēnjié, lose chastity) -> 失去针/真 ("lose the needle" / "lose the truth" before "die")
        result = Regex.Replace(
            result,
            @"\blose\s+the\s+(needle|truth)\b(?=,?\s*(you|they|she|we)\s+(will|must|shall)\s+die\b)",
            "lose your chastity",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // 3. 精液洗礼 (jīngyè, essence) -> 金叶 ("golden leaves of" / "gold leaf of")
        result = Regex.Replace(
            result,
            @"\b(golden\s+leaves|gold\s+leaf)\s+of\b",
            "yang essence of",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // 4. Inline untranslated CJK colloquialisms leaked inside an English sentence (e.g., "little当妇" / "little荡妇")
        result = Regex.Replace(
            result,
            @"little\s*[当荡]妇",
            "little vixen",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        return StripResidualInlineCjkWhenPredominantlyEnglish(result);
    }

    private static string StripResidualInlineCjkWhenPredominantlyEnglish(string text)
    {
        int sourceScriptCount = 0;
        int latinCount = 0;

        foreach (char ch in text)
        {
            if (IsEastAsianSourceScript(ch))
            {
                sourceScriptCount++;
            }
            else if (IsLatinLetter(ch))
            {
                latinCount++;
            }
        }

        // If the sentence is overwhelmingly Latin-script (latinCount >= 8 and >= sourceScriptCount * 2) with 1-6 stray leaked
        // Han/Kana/Hangul chars (e.g. a stray ending token like "ありがとう"), strip the stray glyphs cleanly.
        if (sourceScriptCount is >= 1 and <= 6 && latinCount >= 8 && latinCount >= sourceScriptCount * 2)
        {
            var sb = new StringBuilder(text.Length);
            foreach (char ch in text)
            {
                sb.Append(IsEastAsianSourceScript(ch) ? ' ' : ch);
            }

            return NormalizeWhitespace(sb.ToString());
        }

        return text;
    }

    private static bool IsEastAsianSourceScript(char ch) =>
        ch is (>= '\u4E00' and <= '\u9FFF') // CJK Unified Ideographs
            or (>= '\u3400' and <= '\u4DBF') // CJK Extension A
            or (>= '\u3040' and <= '\u309F') // Japanese Hiragana
            or (>= '\u30A0' and <= '\u30FF') // Japanese Katakana
            or (>= '\uAC00' and <= '\uD7AF') // Korean Hangul Syllables
            or (>= '\u1100' and <= '\u11FF') // Korean Hangul Jamo
            or (>= '\u3130' and <= '\u318F'); // Korean Hangul Compatibility Jamo

    private static bool IsLatinLetter(char ch) =>
        ch is (>= 'a' and <= 'z')
            or (>= 'A' and <= 'Z')
            or (>= '\u00C0' and <= '\u00D6')
            or (>= '\u00D8' and <= '\u00F6')
            or (>= '\u00F8' and <= '\u024F')
            or (>= '\u1E00' and <= '\u1EFF');

    /// <summary>
    /// Returns true if <paramref name="text"/> is empty, bracketed SFX, known spam,
    /// an unbroken overlong token, a character/phrase loop, or an immediate duplicate of <paramref name="previousText"/>.
    /// </summary>
    public static bool IsHallucinationOrNoise(string? text, string? previousText = null) =>
        IsHallucinationOrNoiseCore(text, previousText, allowNativeSourceScript: false, targetLanguage: "en");

    private static bool IsHallucinationOrNoiseCore(
        string? text,
        string? previousText,
        bool allowNativeSourceScript,
        string? targetLanguage)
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
            (trimmed.StartsWith('=') && trimmed.EndsWith('=') && trimmed.Length >= 3) ||
            ((trimmed.StartsWith('♪') || trimmed.StartsWith('♫')) && trimmed.Length >= 2) ||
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
        string[] vocalTokens = trimmed.Split([' ', '~', '-', '♪', '♫'], StringSplitOptions.RemoveEmptyEntries);
        if (vocalTokens.Length == 0 || IsAllNonLexicalVocalizations(vocalTokens))
        {
            return true;
        }

        foreach (string token in tokens)
        {
            // Unspaced Japanese/Chinese strings can legitimately exceed 30 characters without whitespace; only enforce token cap on space-delimited Latin tokens.
            if (token.Length > MaxUnbrokenTokenLength && !ContainsEastAsianChars(token))
            {
                return true;
            }
        }

        if (HasRepeatedPhraseLoop(tokens))
        {
            return true;
        }

        if (!allowNativeSourceScript &&
            TranslationLanguages.IsLatinScriptTarget(targetLanguage) &&
            IsPredominantlyUntranslatedCjk(trimmed))
        {
            return true;
        }

        return false;
    }

    private static bool ContainsEastAsianChars(string text)
    {
        foreach (char ch in text)
        {
            if (IsEastAsianSourceScript(ch))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsAllNonLexicalVocalizations(string[] tokens)
    {
        if (tokens.Length == 0)
        {
            return true;
        }

        foreach (string rawToken in tokens)
        {
            string normalized = NormalizeComparisonKey(rawToken);
            if (normalized.Length == 0)
            {
                continue;
            }

            bool matched = false;
            foreach (string groan in NonLexicalVocalizations)
            {
                if (string.Equals(normalized, groan, StringComparison.OrdinalIgnoreCase))
                {
                    matched = true;
                    break;
                }
            }

            if (!matched)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsPredominantlyUntranslatedCjk(string text)
    {
        int sourceScriptCount = 0;
        int latinCount = 0;

        foreach (char ch in text)
        {
            if (IsEastAsianSourceScript(ch))
            {
                sourceScriptCount++;
            }
            else if (IsLatinLetter(ch))
            {
                latinCount++;
            }
        }

        // Filter untranslated CJK/Japanese/Korean transcription leaks when targeting Latin scripts (English/Vietnamese/...).
        return (sourceScriptCount >= 2 && latinCount == 0) || (sourceScriptCount >= 4 && sourceScriptCount > latinCount);
    }

    /// <summary>
    /// Removes consecutive duplicate cues and applies anti-flicker timing optimization.
    /// </summary>
    public static IReadOnlyList<TranslatedCue> FilterAndNormalizeCues(IReadOnlyList<TranslatedCue> cues) =>
        FilterAndNormalizeCues(cues, sourceLanguage: "zh", targetLanguage: "en", allowNativeSourceScript: false);

    /// <summary>
    /// Removes consecutive duplicate cues, cleans using source/target language rules, capitalizes sentence starts,
    /// and applies anti-flicker timing optimization.
    /// </summary>
    public static IReadOnlyList<TranslatedCue> FilterAndNormalizeCues(
        IReadOnlyList<TranslatedCue> cues,
        string? sourceLanguage,
        string? targetLanguage,
        bool allowNativeSourceScript = false)
    {
        if (cues.Count == 0)
        {
            return [];
        }

        var filtered = new List<TranslatedCue>(cues.Count);
        string? previousKept = null;

        foreach (TranslatedCue cue in cues)
        {
            if (IsStrayLatinSourceCjkNoise(cue.EnglishText, sourceLanguage))
            {
                continue;
            }
            string? cleaned = CleanSegmentText(
                cue.EnglishText,
                previousKept,
                allowNativeSourceScript,
                sourceLanguage,
                targetLanguage);
            if (cleaned is null)
            {
                continue;
            }

            if (!allowNativeSourceScript)
            {
                cleaned = CapitalizeIfSentenceStart(cleaned, previousKept);
            }

            filtered.Add(cue with { EnglishText = cleaned });
            previousKept = cleaned;
        }

        return OptimizeTiming(filtered);
    }

    private static bool IsStrayLatinSourceCjkNoise(string? text, string? sourceLanguage)
    {
        if (string.IsNullOrWhiteSpace(text) || sourceLanguage is null ||
            !new[] { "en", "fr", "de", "es", "pl", "vi", "pt", "it", "nl" }.Contains(sourceLanguage.Trim().Split('-', '_')[0], StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        string compact = new(text.Where(ch => !char.IsWhiteSpace(ch)).ToArray());
        return compact.Length is >= 1 and <= 2 && compact.All(ch => ch is >= '\u4E00' and <= '\u9FFF');
    }

    private static string CapitalizeIfSentenceStart(string text, string? previousKept)
    {
        if (text.Length == 0 || !char.IsLower(text[0]))
        {
            return text;
        }

        bool isNewSentence = string.IsNullOrWhiteSpace(previousKept) ||
                             previousKept[^1] is '.' or '?' or '!' or '"' or '”' or '。' or '？' or '！';
        if (!isNewSentence)
        {
            return text;
        }

        return string.Concat(char.ToUpperInvariant(text[0]).ToString(), text.AsSpan(1));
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

        var sorted = SplitOverlongMultiSentenceCues(cues)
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
    /// Splits overlong multi-sentence cues (<c>&gt; 68</c> chars and <c>&gt;= 2.2s</c>) at sentence boundaries
    /// (<c>. </c>, <c>? </c>, <c>! </c>) with durations proportional to character count.
    /// </summary>
    public static IReadOnlyList<TranslatedCue> SplitOverlongMultiSentenceCues(
        IReadOnlyList<TranslatedCue> cues,
        int maxSingleCueChars = 68)
    {
        if (cues.Count == 0)
        {
            return [];
        }

        var result = new List<TranslatedCue>(cues.Count + 4);
        foreach (TranslatedCue cue in cues)
        {
            string text = cue.EnglishText?.Trim() ?? string.Empty;
            TimeSpan totalDuration = cue.Duration;
            if (text.Length <= maxSingleCueChars || totalDuration < TimeSpan.FromSeconds(2.2))
            {
                result.Add(cue);
                continue;
            }

            int splitPos = FindBestSentenceBoundarySplit(text);
            if (splitPos < 0)
            {
                result.Add(cue);
                continue;
            }

            string firstText = text[..splitPos].Trim();
            string secondText = text[splitPos..].Trim();
            if (firstText.Length < 10 || secondText.Length < 10)
            {
                result.Add(cue);
                continue;
            }

            double ratio = Math.Clamp((double)firstText.Length / (firstText.Length + secondText.Length), 0.25, 0.75);
            TimeSpan splitTime = cue.Start + TimeSpan.FromTicks((long)(totalDuration.Ticks * ratio));

            result.Add(cue with { End = splitTime, EnglishText = firstText });
            result.Add(cue with { Start = splitTime, EnglishText = secondText });
        }

        return result;
    }

    private static int FindBestSentenceBoundarySplit(string text)
    {
        int mid = text.Length / 2;
        int bestSplit = -1;
        int bestDist = int.MaxValue;

        for (int i = 10; i < text.Length - 10; i++)
        {
            if (text[i] is '.' or '?' or '!' &&
                i + 1 < text.Length &&
                char.IsWhiteSpace(text[i + 1]))
            {
                // Avoid splitting after an ellipsis "..."
                if (text[i] == '.' && ((i > 0 && text[i - 1] == '.') || (i + 1 < text.Length && text[i + 1] == '.')))
                {
                    continue;
                }

                int candidateStart = i + 1;
                int dist = Math.Abs(candidateStart - mid);
                if (dist < bestDist)
                {
                    bestDist = dist;
                    bestSplit = candidateStart;
                }
            }
        }

        return bestSplit;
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

        if (TrySplitDualSpeakerTurn(normalized, maxCharsPerLine, out string dualTurnWrapped))
        {
            return dualTurnWrapped;
        }

        if (normalized.Length <= maxCharsPerLine)
        {
            return EscapeAssText(normalized);
        }

        string[] words = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length <= 1)
        {
            if (ContainsUnspacedScript(normalized))
            {
                return WrapUnspacedBalanced(normalized);
            }

            return EscapeAssText(normalized);
        }

        if (normalized.Length > maxCharsPerLine * 2)
        {
            var longLines = new List<string>();
            var currentLine = new StringBuilder();
            foreach (string word in words)
            {
                if (currentLine.Length > 0 && currentLine.Length + 1 + word.Length > maxCharsPerLine)
                {
                    longLines.Add(EscapeAssText(currentLine.ToString()));
                    currentLine.Clear();
                }

                if (currentLine.Length > 0)
                {
                    currentLine.Append(' ');
                }

                currentLine.Append(word);
            }

            if (currentLine.Length > 0)
            {
                longLines.Add(EscapeAssText(currentLine.ToString()));
            }

            return string.Join(@"\N", longLines);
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

    private static bool TrySplitDualSpeakerTurn(string normalized, int maxCharsPerLine, out string formatted)
    {
        if (normalized.StartsWith('-'))
        {
            int secondTurn = normalized.IndexOf(" -", 1, StringComparison.Ordinal);
            if (secondTurn > 2 && secondTurn + 2 < normalized.Length)
            {
                string firstRaw = normalized[..secondTurn].Trim();
                string secondRaw = normalized[(secondTurn + 1)..].Trim();
                if (firstRaw.Length <= maxCharsPerLine + 8 && secondRaw.Length <= maxCharsPerLine + 8)
                {
                    string first = EscapeAssText(firstRaw.StartsWith("- ", StringComparison.Ordinal) ? firstRaw : $"- {firstRaw[1..].TrimStart()}");
                    string second = EscapeAssText(secondRaw.StartsWith("- ", StringComparison.Ordinal) ? secondRaw : $"- {secondRaw[1..].TrimStart()}");
                    formatted = $"{first}\\N{second}";
                    return true;
                }
            }
        }

        formatted = string.Empty;
        return false;
    }

    private static bool ContainsUnspacedScript(string text)
    {
        foreach (char ch in text)
        {
            if (IsEastAsianSourceScript(ch) || ch is >= '\u0E00' and <= '\u0E7F') // CJK/Kana/Hangul or Thai
            {
                return true;
            }
        }

        return false;
    }

    private static string WrapUnspacedBalanced(string normalized)
    {
        int mid = normalized.Length / 2;
        int split = mid;
        int bestDist = int.MaxValue;

        for (int i = Math.Max(4, mid - 8); i < Math.Min(normalized.Length - 3, mid + 8); i++)
        {
            char prev = normalized[i - 1];
            char next = normalized[i];
            if (next is '。' or '、' or '？' or '！' or ',' or '.' or '?' or '!' or '”' or '」')
            {
                continue;
            }

            int dist = Math.Abs(i - mid) - (prev is '。' or '、' or '，' or '？' or '！' or ',' ? 6 : 0);
            if (dist < bestDist)
            {
                bestDist = dist;
                split = i;
            }
        }

        if (split <= 0 || split >= normalized.Length)
        {
            return EscapeAssText(normalized);
        }

        // Guard UTF-16 surrogate pairs from splitting in half.
        if (char.IsLowSurrogate(normalized[split]))
        {
            split = Math.Min(normalized.Length - 1, split + 1);
        }

        return $"{EscapeAssText(normalized[..split])}\\N{EscapeAssText(normalized[split..])}";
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
    /// Builds an ASS inline override block matching <see cref="DefaultAssStyleOverride"/> with optional font size, color, font name, top placement, and high-contrast backing.
    /// </summary>
    public static string BuildAssStyleOverride(
        int fontSize = DefaultFontSize,
        string? subColor = null,
        string? subFontName = null,
        bool topPosition = false,
        bool highContrastBacking = false,
        int subMarginVertical = 0,
        int playResX = 1280,
        int playResY = 720,
        int verticalPositionPercent = 0)
    {
        int effectiveSize = fontSize > 0 ? fontSize : DefaultFontSize;
        string assColor = ToAssColorTag(subColor);
        string safeFont = SanitizeAssFontName(subFontName);
        int clampedMargin = Math.Max(0, subMarginVertical);

        if (effectiveSize == DefaultFontSize &&
            string.Equals(assColor, "&H00FFFFFF&", StringComparison.Ordinal) &&
            safeFont.Length == 0 &&
            !topPosition &&
            !highContrastBacking &&
            clampedMargin == 0 &&
            verticalPositionPercent == 0)
        {
            return DefaultAssStyleOverride;
        }

        int safeResXForPosition = Math.Max(320, playResX);
        int safeResYForPosition = Math.Max(240, playResY);
        int effectiveVerticalPercent = Math.Clamp(verticalPositionPercent, 0, 100);
        string alignTag = effectiveVerticalPercent is >= 1 and <= 50 || (effectiveVerticalPercent == 0 && topPosition)
            ? "\\an8"
            : "\\an2";
        string fontTag = safeFont.Length > 0 ? $"\\fn{safeFont}" : string.Empty;
        string borderShadowTag = highContrastBacking
            ? $"\\bord2\\shad1\\1c{assColor}\\3c&H000000&\\3a&H20&\\4c&H000000&\\4a&H50&"
            : $"\\bord2\\shad1\\1c{assColor}\\3c&H000000&";

        string posTag = string.Empty;
        if (effectiveVerticalPercent is >= 1 and <= 100)
        {
            int centerX = safeResXForPosition / 2;
            int rawPosY = (int)Math.Round(safeResYForPosition * (effectiveVerticalPercent / 100.0));
            int minY = effectiveVerticalPercent <= 50 ? 4 : effectiveSize + 4;
            int maxY = effectiveVerticalPercent <= 50
                ? Math.Max(4, safeResYForPosition - effectiveSize - 4)
                : Math.Max(effectiveSize + 4, safeResYForPosition - 4);
            int posY = Math.Clamp(rawPosY, minY, maxY);
            posTag = string.Create(CultureInfo.InvariantCulture, $"\\pos({centerX},{posY})");
        }
        else if (clampedMargin > 0)
        {
            int maxOffset = Math.Max(0, safeResYForPosition - 60);
            int boundedOffset = Math.Min(clampedMargin, maxOffset);
            int centerX = safeResXForPosition / 2;
            int posY = topPosition ? (24 + boundedOffset) : (safeResYForPosition - 24 - boundedOffset);
            posTag = string.Create(CultureInfo.InvariantCulture, $"\\pos({centerX},{posY})");
        }

        string alphaTag = GetAssAlphaTag(subColor);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{{{alignTag}{posTag}{fontTag}\\fs{effectiveSize}{alphaTag}{borderShadowTag}}}");
    }

    private static string GetAssAlphaTag(string? color)
    {
        if (string.IsNullOrWhiteSpace(color)) return string.Empty;
        string value = color.Trim();
        if (value.StartsWith('#') && value.Length == 9 && byte.TryParse(value.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte alpha) && alpha < 0xFF)
        {
            return $"\\1a&H{(byte)(0xFF - alpha):X2}&";
        }
        return string.Empty;
    }

    private static string SanitizeAssFontName(string? fontName)
    {
        if (string.IsNullOrWhiteSpace(fontName))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(fontName.Length);
        foreach (char ch in fontName.Trim())
        {
            if (ch is '\\' or '{' or '}' or '\r' or '\n')
            {
                continue;
            }

            sb.Append(ch);
        }

        return sb.ToString().Trim();
    }

    public static string GetDefaultSubtitleFont(string? targetLanguage) =>
        (targetLanguage ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            var l when l.StartsWith("zh", StringComparison.Ordinal) => "Microsoft YaHei UI",
            var l when l.StartsWith("ja", StringComparison.Ordinal) => "Yu Gothic UI",
            var l when l.StartsWith("ko", StringComparison.Ordinal) => "Malgun Gothic",
            var l when l.StartsWith("th", StringComparison.Ordinal) => "Leelawadee UI",
            _ => "Segoe UI"
        };

    public static int ComputeDynamicColumnBudget(int playResX, int fontSize, string? targetLanguage = null)
    {
        int width = Math.Max(320, playResX);
        int size = Math.Max(12, fontSize > 0 ? fontSize : DefaultFontSize);
        double glyphs = width * (width < 1000 ? 1.584 : 1.38) / size;
        bool wideScript = (targetLanguage ?? string.Empty).StartsWith("zh", StringComparison.OrdinalIgnoreCase) ||
                          (targetLanguage ?? string.Empty).StartsWith("ja", StringComparison.OrdinalIgnoreCase) ||
                          (targetLanguage ?? string.Empty).StartsWith("ko", StringComparison.OrdinalIgnoreCase);
        return Math.Clamp((int)Math.Floor(glyphs / (wideScript ? 1.15 : 1.0)), 18, 60);
    }

    /// <summary>
    /// Formats an English subtitle cue as an ASS <c>Dialogue:</c> event line ready for libmpv <c>osd-overlay</c>.
    /// </summary>
    public static string FormatAssDialogueEvent(
        string englishText,
        int fontSize = DefaultFontSize,
        string? subColor = null,
        int maxCharsPerLine = DefaultMaxCharsPerLine,
        string? subFontName = null,
        bool topPosition = false,
        bool highContrastBacking = false,
        int subMarginVertical = 0,
        int playResX = 1280,
        int playResY = 720,
        int verticalPositionPercent = 0)
    {
        string wrapped = WrapEnglishBalanced(englishText, maxCharsPerLine);
        if (wrapped.Length == 0)
        {
            return string.Empty;
        }

        string style = BuildAssStyleOverride(
            fontSize,
            subColor,
            subFontName,
            topPosition,
            highContrastBacking,
            subMarginVertical,
            playResX,
            playResY,
            verticalPositionPercent);
        if (highContrastBacking)
        {
            int safeResX = Math.Max(320, playResX);
            int safeResY = Math.Max(240, playResY);
            int size = Math.Max(12, fontSize > 0 ? fontSize : DefaultFontSize);
            string[] wrappedLines = wrapped.Split(@"\N", StringSplitOptions.None);
            int lineCount = Math.Max(1, wrappedLines.Length);
            double widestLine = wrappedLines.Max(line => line.Sum(ch => IsWideSubtitleGlyph(ch) ? 1.0 : 0.54));
            int width = Math.Clamp((int)Math.Ceiling(widestLine * size + 24), 120, Math.Max(120, safeResX - 24));
            int height = Math.Clamp((int)Math.Ceiling(lineCount * size * 1.25 + 16), 36, Math.Max(36, safeResY - 8));
            int centerX = safeResX / 2;
            int posY = ResolveSubtitlePositionY(size, topPosition, subMarginVertical, verticalPositionPercent, safeResY);
            int top = verticalPositionPercent is >= 1 and <= 50
                ? posY
                : verticalPositionPercent > 50
                    ? posY - height
                    : topPosition
                        ? (subMarginVertical > 0 ? posY : 0)
                        : (subMarginVertical > 0 ? posY - height : safeResY - height);
            top = Math.Clamp(top, 0, Math.Max(0, safeResY - height));
            int left = Math.Max(0, centerX - width / 2);
            string backing = $"{{\\an7\\pos({left},{top})\\p1\\bord0\\shad0\\1c&H000000&\\1a&H66&}}m 0 0 l {width} 0 l {width} {height} l 0 {height}{{\\p0}}";
            return $"{backing}\n{style}{wrapped}";
        }
        return $"{style}{wrapped}";
    }

    private static int ResolveSubtitlePositionY(int fontSize, bool topPosition, int subMarginVertical, int verticalPositionPercent, int safeResY)
    {
        if (verticalPositionPercent is >= 1 and <= 100)
        {
            int raw = (int)Math.Round(safeResY * (Math.Clamp(verticalPositionPercent, 1, 100) / 100.0));
            int min = verticalPositionPercent <= 50 ? 4 : fontSize + 4;
            int max = verticalPositionPercent <= 50 ? Math.Max(4, safeResY - fontSize - 4) : Math.Max(fontSize + 4, safeResY - 4);
            return Math.Clamp(raw, min, max);
        }

        int maxOffset = Math.Max(0, safeResY - 60);
        int boundedOffset = Math.Min(Math.Max(0, subMarginVertical), maxOffset);
        return topPosition ? 24 + boundedOffset : safeResY - 24 - boundedOffset;
    }

    private static bool IsWideSubtitleGlyph(char ch) =>
        ch is >= '\u1100' and <= '\u11FF' or
            >= '\u2E80' and <= '\uA4CF' or
            >= '\uAC00' and <= '\uD7AF' or
            >= '\uF900' and <= '\uFAFF' or
            >= '\uFE10' and <= '\uFE6F' or
            >= '\uFF01' and <= '\uFF60' or
            >= '\uFFE0' and <= '\uFFE6';

    /// <summary>
    /// Formats a <see cref="TranslatedCue"/> as an ASS <c>Dialogue:</c> event line ready for libmpv <c>osd-overlay</c>.
    /// </summary>
    public static string FormatAssDialogueEvent(
        TranslatedCue cue,
        int fontSize = DefaultFontSize,
        string? subColor = null,
        int maxCharsPerLine = DefaultMaxCharsPerLine,
        string? subFontName = null,
        bool topPosition = false,
        bool highContrastBacking = false,
        int subMarginVertical = 0,
        int playResX = 1280,
        int playResY = 720,
        int verticalPositionPercent = 0)
    {
        ArgumentNullException.ThrowIfNull(cue);
        return FormatAssDialogueEvent(
            cue.EnglishText,
            fontSize,
            subColor,
            maxCharsPerLine,
            subFontName,
            topPosition,
            highContrastBacking,
            subMarginVertical,
            playResX,
            playResY,
            verticalPositionPercent);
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

        // Check consecutive n-gram repeats: 1..2 word loops require >= 4 repeats; 3..4 word loops require >= 3 repeats.
        for (int gramLen = 1; gramLen <= 4; gramLen++)
        {
            int requiredRepeats = gramLen >= 3 ? 3 : 4;
            if (validCount < gramLen * requiredRepeats)
            {
                continue;
            }

            for (int start = 0; start <= validCount - gramLen * requiredRepeats; start++)
            {
                int consecutive = 1;
                int cursor = start + gramLen;
                while (cursor + gramLen <= validCount &&
                       TokensSliceEqual(tokens, start, cursor, gramLen))
                {
                    consecutive++;
                    cursor += gramLen;
                }

                if (consecutive >= requiredRepeats)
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

        string compact = string.Concat(tokens[..validCount]);
        for (int phraseLength = 1; phraseLength <= Math.Min(8, compact.Length / 4); phraseLength++)
        {
            string phrase = compact[..phraseLength];
            int repeats = 1;
            int cursor = phraseLength;
            while (cursor + phraseLength <= compact.Length &&
                   string.Equals(compact.Substring(cursor, phraseLength), phrase, StringComparison.Ordinal))
            {
                repeats++;
                cursor += phraseLength;
            }

            if (repeats >= 4)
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
                byte.TryParse(hex[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _) &&
                byte.TryParse(hex.Slice(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r8) &&
                byte.TryParse(hex.Slice(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g8) &&
                byte.TryParse(hex.Slice(6, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b8))
            {
                // Keep high byte 00 in \1c color tags so 32-bit signed strtol on Windows never overflows to 0x7FFFFFFF.
                return $"&H00{b8:X2}{g8:X2}{r8:X2}&";
            }
        }

        return "&H00FFFFFF&";
    }
}
