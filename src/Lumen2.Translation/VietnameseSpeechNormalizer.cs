using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Lumen2.Translation;

/// <summary>Normalizes translated Vietnamese text into compact, natural TTS input.</summary>
public static partial class VietnameseSpeechNormalizer
{
    [GeneratedRegex(@"https?://\S+|(?:TG|Telegram|VX|WX|QQ)\s*[:：]?\s*@?[A-Za-z0-9_.-]+|@[A-Za-z0-9_.-]{3,}", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex SocialAndUrlRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:www\.)?[A-Za-z0-9-]+\.(?:com|net|org|cn|info|app|io|me|top|xyz|vip|cc|tv|icu|pw|club|site|live|fun|win|la|kim|lol|bid|mom|shop)(?![A-Za-z0-9])", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex BareDomainRegex();

    [GeneratedRegex(@"\[(?:music|applause|laugh(?:ter)?|sound effects?|ui|watermark)[^\]]*\]|\((?:music|applause|laugh(?:ter)?|sound effects?)[^)]*\)", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex StandaloneTagRegex();

    [GeneratedRegex(@"\([^()]{1,40}\)|（[^（）]{1,40}）|\[(?!(?:spk|s)\d+(?:\|[MF])?\])[^\[\]]{1,40}\]", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex BracketedDirectionRegex();

    [GeneratedRegex(@"(?<!\d)(\d{1,2})/(\d{1,2})/(\d{4})(?!\d)|(?<!\d)(\d{1,2})/(\d{1,2})(?!\d)", RegexOptions.Compiled)]
    private static partial Regex DateRegex();

    [GeneratedRegex(@"(?<!\d)(\d{1,2}):(\d{2})(?!\d)", RegexOptions.Compiled)]
    private static partial Regex TimeRegex();

    /// <summary>Normalizes Vietnamese cue text and limits it at a natural boundary.</summary>
    public static string NormalizeForSpeech(string? text, int maxCharacters = 220)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        maxCharacters = Math.Max(1, maxCharacters);
        string value = LlmDialogueTextTranslator.StripLeadingBatchBracketPrefix(text).Normalize(NormalizationForm.FormC);
        value = SocialAndUrlRegex().Replace(value, " ");
        value = BareDomainRegex().Replace(value, " ");
        value = StandaloneTagRegex().Replace(value, " ");
        value = BracketedDirectionRegex().Replace(value, " ");
        value = DateRegex().Replace(value, static m => m.Groups[3].Success
            ? $"ngày {m.Groups[1].Value} tháng {m.Groups[2].Value} năm {m.Groups[3].Value}"
            : $"ngày {m.Groups[4].Value} tháng {m.Groups[5].Value}");
        value = TimeRegex().Replace(value, "$1 giờ $2");

        value = Regex.Replace(value, @"(?<=\d)°\s*C\b", " độ C", RegexOptions.IgnoreCase);
        value = Regex.Replace(value, @"\$(\d+(?:[.,]\d+)?)", "$1 đô la");
        value = Regex.Replace(value, @"(\d+(?:[.,]\d+)?)\s*(?:USD)\b", "$1 đô la Mỹ", RegexOptions.IgnoreCase);
        value = Regex.Replace(value, @"(\d+(?:[.,]\d+)?)\s*(?:VND|đ)\b", "$1 đồng", RegexOptions.IgnoreCase);
        value = Regex.Replace(value, @"\s*km\s*/\s*h\b", " ki lô mét mỗi giờ", RegexOptions.IgnoreCase);
        value = Regex.Replace(value, @"(?<=\d)°F\b", " độ F", RegexOptions.IgnoreCase);
        value = Regex.Replace(value, @"(?<=\d)km\b", " ki lô mét", RegexOptions.IgnoreCase);
        value = Regex.Replace(value, @"(?<=\d)cm\b", " xen ti mét", RegexOptions.IgnoreCase);
        value = Regex.Replace(value, @"(?<=\d)mm\b", " mi li mét", RegexOptions.IgnoreCase);
        value = Regex.Replace(value, @"(?<=\d)kg\b", " ki lô gam", RegexOptions.IgnoreCase);
        value = Regex.Replace(value, @"(?<=\d)GB\b", " ghi ga bai", RegexOptions.IgnoreCase);
        value = Regex.Replace(value, @"(?<=\d)MB\b", " mê ga bai", RegexOptions.IgnoreCase);
        value = Regex.Replace(value, @"(?<=\d)%", " phần trăm");

        // A separator between digit groups of three is a thousands separator; otherwise it is decimal punctuation.
        value = Regex.Replace(value, @"(?<=\d)[.,](?=\d{3}(?!\d))", "");
        value = Regex.Replace(value, @"(?<=\d)[.,](?=\d)(?!\d{3}(?!\d))", " phẩy ");
        value = Regex.Replace(value, @"([!?])\1+", "$1");
        value = Regex.Replace(value, @"\.{4,}", "...");
        value = Regex.Replace(value, @"~+", " ");
        value = Regex.Replace(value, @"\s+", " ").Trim();
        value = Regex.Replace(value, @"\s+([,.;!?])", "$1");
        return TrimAtSpeechBoundary(value, maxCharacters);
    }

    private static string TrimAtSpeechBoundary(string value, int maxCharacters)
    {
        if (value.Length <= maxCharacters) return value;
        int cut = value.LastIndexOfAny(['.', '!', '?', ';', ','], maxCharacters - 1);
        if (cut < maxCharacters / 3) cut = value.LastIndexOf(' ', maxCharacters - 1);
        if (cut <= 0) cut = Math.Min(maxCharacters, value.Length);
        return value[..(cut + 1)].TrimEnd();
    }
}
