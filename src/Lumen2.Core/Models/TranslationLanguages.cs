namespace Lumen2.Core.Models;

/// <summary>
/// Stage-2 text translation backend mode used when the target subtitle language is not English.
/// </summary>
public enum SecondaryTranslationBackend
{
    /// <summary>Uses configured LLM dialogue translator when configured, else fast web neural MT with graceful offline fallback.</summary>
    Auto = 0,

    /// <summary>Uses zero-configuration fast neural machine translation over HTTPS.</summary>
    WebNeural = 1,

    /// <summary>Uses a configured OpenAI-compatible, Gemini, or local Ollama/LM Studio LLM endpoint with dialogue context.</summary>
    LlmEndpoint = 2
}

/// <summary>
/// Controls how Whisper Stage-1 feeds Stage-2 for non-English output languages (e.g. Japanese/Korean -&gt; Vietnamese).
/// </summary>
public enum TranslationPivotMode
{
    /// <summary>Transcribes native Japanese/Korean/Chinese text in Stage 1 for direct Stage-2 translation (preserves honorifics/nuance).</summary>
    SmartNativeFirst = 0,

    /// <summary>Translates to English via Whisper first, then translates English to the target language.</summary>
    AlwaysEnglishPivot = 1
}

/// <summary>
/// Selects whether Stage-1 live subtitle extraction listens to spoken audio (Whisper)
/// or reads burned-in on-screen subtitles (PP-OCR ONNX).
/// </summary>
public enum TranslationInputMode
{
    /// <summary>Extracts 16 kHz audio and runs Silero VAD + Whisper Vulkan/CPU speech recognition.</summary>
    SpeechWhisper = 0,

    /// <summary>Samples lower-frame video crops and runs PP-OCR ONNX on burned-in on-screen subtitles.</summary>
    BurnedSubtitleOcr = 1
}

/// <summary>Metadata for a selectable source audio or target subtitle language.</summary>
public sealed record LanguageOption(string Code, string DisplayName, string ShortBadge);

/// <summary>
/// Catalog of supported Stage-1 Whisper input languages and Stage-2 subtitle output languages.
/// </summary>
public static class TranslationLanguages
{
    public const string DefaultSourceCode = "zh";
    public const string DefaultTargetCode = "en";

    /// <summary>Curated source audio languages supported by multilingual Whisper models.</summary>
    public static IReadOnlyList<LanguageOption> SourceCatalog { get; } =
    [
        new("zh", "Chinese (Mandarin / \u4E2D\u6587)", "ZH"),
        new("ja", "Japanese (\u65E5\u672C\u8A9E)", "JA"),
        new("ko", "Korean (\uD55C\uAD6D\uC5B4)", "KO"),
        new("yue", "Cantonese (\u7CB5\u8A9E \u2022 Large-v3 best)", "YUE"),
        new("en", "English", "EN"),
        new("vi", "Vietnamese (Ti\u1EBFng Vi\u1EC7t)", "VI"),
        new("es", "Spanish (Espa\u00F1ol)", "ES"),
        new("fr", "French (Fran\u00E7ais)", "FR"),
        new("de", "German (Deutsch)", "DE"),
        new("th", "Thai (\u0E44\u0E17\u0E22)", "TH"),
        new("id", "Indonesian", "ID"),
        new("ru", "Russian (\u0420\u0443\u0441\u0441\u043A\u0438\u0439)", "RU"),
        new("auto", "Auto-Detect Spoken Language", "AUTO")
    ];

    /// <summary>Curated subtitle output languages (English uses single-stage local Whisper; others add Stage 2).</summary>
    public static IReadOnlyList<LanguageOption> TargetCatalog { get; } =
    [
        new("en", "English (100% Local Offline)", "EN"),
        new("vi", "Vietnamese (Ti\u1EBFng Vi\u1EC7t)", "VI"),
        new("zh-CN", "Chinese Simplified (\u7B80\u4F53\u4E2D\u6587)", "ZH-S"),
        new("zh-TW", "Chinese Traditional (\u7E41\u9AD4\u4E2D\u6587)", "ZH-T"),
        new("ja", "Japanese (\u65E5\u672C\u8A9E)", "JA"),
        new("ko", "Korean (\uD55C\uAD6D\uC5B4)", "KO"),
        new("es", "Spanish (Espa\u00F1ol)", "ES"),
        new("fr", "French (Fran\u00E7ais)", "FR"),
        new("de", "German (Deutsch)", "DE"),
        new("th", "Thai (\u0E44\u0E17\u0E22)", "TH"),
        new("id", "Indonesian", "ID"),
        new("ru", "Russian (\u0420\u0443\u0441\u0441\u043A\u0438\u0439)", "RU")
    ];

    /// <summary>Normalizes a persisted or user-supplied source language code against <see cref="SourceCatalog"/>.</summary>
    public static string NormalizeSourceLanguage(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return DefaultSourceCode;
        }

        string trimmed = code.Trim();
        foreach (LanguageOption opt in SourceCatalog)
        {
            if (string.Equals(opt.Code, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return opt.Code;
            }
        }

        return trimmed.Length <= 8 ? trimmed.ToLowerInvariant() : DefaultSourceCode;
    }

    /// <summary>Normalizes a persisted or user-supplied target language code against <see cref="TargetCatalog"/>.</summary>
    public static string NormalizeTargetLanguage(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return DefaultTargetCode;
        }

        string trimmed = code.Trim();
        foreach (LanguageOption opt in TargetCatalog)
        {
            if (string.Equals(opt.Code, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return opt.Code;
            }
        }

        return trimmed.Length <= 10 ? trimmed : DefaultTargetCode;
    }

    /// <summary>True when target language is English (handled directly by Whisper translate mode).</summary>
    public static bool IsEnglishTarget(string? targetCode)
    {
        string normalized = NormalizeTargetLanguage(targetCode);
        return string.Equals(normalized, "en", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith("en-", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when target script primarily uses Latin characters (including Vietnamese diacritics) vs unspaced East Asian/Thai glyphs.</summary>
    public static bool IsLatinScriptTarget(string? targetCode)
    {
        string normalized = NormalizeTargetLanguage(targetCode).ToLowerInvariant();
        return !(normalized.StartsWith("zh", StringComparison.Ordinal) ||
                 normalized is "ja" or "ko" or "th" or "ru");
    }

    /// <summary>Returns short badge code such as <c>ZH</c>, <c>JA</c>, <c>KO</c>, <c>VI</c>, <c>EN</c>.</summary>
    public static string GetShortBadge(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return "?";
        }

        foreach (LanguageOption opt in SourceCatalog)
        {
            if (string.Equals(opt.Code, code, StringComparison.OrdinalIgnoreCase))
            {
                return opt.ShortBadge;
            }
        }

        foreach (LanguageOption opt in TargetCatalog)
        {
            if (string.Equals(opt.Code, code, StringComparison.OrdinalIgnoreCase))
            {
                return opt.ShortBadge;
            }
        }

        return code.Trim().ToUpperInvariant();
    }

    /// <summary>Returns human-readable English name for prompting NMT/LLM translators.</summary>
    public static string GetPromptLanguageName(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return "English";
        }

        return code.Trim().ToLowerInvariant() switch
        {
            "zh" or "zh-cn" => "Chinese (Simplified)",
            "zh-tw" => "Chinese (Traditional)",
            "yue" => "Cantonese Chinese",
            "ja" => "Japanese",
            "ko" => "Korean",
            "vi" => "Vietnamese",
            "en" => "English",
            "es" => "Spanish",
            "fr" => "French",
            "de" => "German",
            "th" => "Thai",
            "id" => "Indonesian",
            "ru" => "Russian",
            "auto" => "the spoken language",
            _ => code.Trim()
        };
    }

    /// <summary>Maps internal language codes to Google Translate REST API <c>sl</c>/<c>tl</c> codes.</summary>
    public static string ToWebTranslateLanguageCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return "auto";
        }

        return code.Trim().ToLowerInvariant() switch
        {
            "zh" => "zh-CN",
            "zh-cn" => "zh-CN",
            "zh-tw" or "yue" => "zh-TW",
            "ja" => "ja",
            "ko" => "ko",
            "vi" => "vi",
            "en" => "en",
            "es" => "es",
            "fr" => "fr",
            "de" => "de",
            "th" => "th",
            "id" => "id",
            "ru" => "ru",
            "auto" => "auto",
            _ => code.Trim()
        };
    }
}
