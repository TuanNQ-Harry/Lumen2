using System.Globalization;
using System.Text;

namespace Lumen2.Translation;

public static class DubDurationEstimator
{
    public static double EstimateSeconds(string? text, string? targetLanguage)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0.0;

        string cleaned = StripStageDirections(text).Trim();
        if (cleaned.Length == 0) return 0.0;
        string language = (targetLanguage ?? string.Empty).Trim().ToLowerInvariant().Split('-', '_')[0];
        int cjk = 0, hangul = 0;
        foreach (char ch in cleaned)
        {
            if (IsCjkOrKana(ch)) cjk++;
            else if (IsHangul(ch)) hangul++;
        }

        double seconds;
        if (cjk > 0) seconds = cjk / 4.5;
        else if (hangul > 0) seconds = hangul / 4.0;
        else
        {
            int units = language is "vi" or "vie"
                ? CountVietnameseSyllables(cleaned)
                : CountWords(cleaned);
            seconds = units / (language is "vi" or "vie" ? 4.2 : 2.6);
        }

        foreach (char ch in cleaned)
        {
            if (ch is ',' or '，' or ';' or '；' or ':') seconds += 0.18;
            else if (ch is '.' or '。' or '!' or '！' or '?' or '？') seconds += 0.35;
        }

        return Math.Max(0.35, seconds);
    }

    public static bool ExceedsSlotBudget(string? text, string? targetLanguage, double slotSeconds, double maxDubSpeed = 1.35, double toleranceRatio = 1.05) =>
        slotSeconds > 0 && EstimateSeconds(text, targetLanguage) / Math.Max(1.0, maxDubSpeed) > slotSeconds * toleranceRatio;

    private static string StripStageDirections(string text)
    {
        var sb = new StringBuilder(text.Length);
        int depth = 0;
        foreach (char ch in text)
        {
            if (ch is '(' or '（' or '[') { depth++; continue; }
            if (ch is ')' or '）' or ']') { if (depth > 0) depth--; continue; }
            if (depth == 0) sb.Append(ch);
        }
        return sb.ToString();
    }

    private static bool IsCjkOrKana(char ch) =>
        ch is >= '\u3040' and <= '\u30ff' or >= '\u3400' and <= '\u4dbf' or >= '\u4e00' and <= '\u9fff' or >= '\uf900' and <= '\ufaff';

    private static bool IsHangul(char ch) => ch is >= '\uac00' and <= '\ud7af' or >= '\u1100' and <= '\u11ff' or >= '\u3130' and <= '\u318f';

    private static int CountWords(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    private static int CountVietnameseSyllables(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
}
