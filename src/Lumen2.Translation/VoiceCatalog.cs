using System.Text.RegularExpressions;

namespace Lumen2.Translation;

/// <summary>Curated neural voices supported by the Edge speech service.</summary>
public static class VoiceCatalog
{
    private static readonly HashSet<string> VietnameseFemaleSpeakerTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "f", "nu", "nữ", "female", "woman", "girl", "speaker_b", "spk2"
    };

    private static readonly IReadOnlyList<VoiceInfo> Voices =
    [
        new("en-US-EmmaMultilingualNeural", "Emma", "en", "Female"), new("en-US-GuyNeural", "Guy", "en", "Male"),
        new("en-US-AvaMultilingualNeural", "Ava", "en", "Female"), new("en-US-AriaNeural", "Aria", "en", "Female"),
        new("vi-VN-NamMinhNeural", "Nam Minh", "vi", "Male"), new("vi-VN-HoaiMyNeural", "Hoai My", "vi", "Female"),
        new("zh-CN-YunxiNeural", "Yunxi", "zh", "Male"), new("zh-CN-XiaoxiaoNeural", "Xiaoxiao", "zh", "Female"),
        new("ja-JP-KeitaNeural", "Keita", "ja", "Male"), new("ja-JP-NanamiNeural", "Nanami", "ja", "Female"),
        new("ko-KR-InJoonNeural", "InJoon", "ko", "Male"), new("ko-KR-SunHiNeural", "SunHi", "ko", "Female"),
        new("pl-PL-MarekNeural", "Marek", "pl", "Male"), new("pl-PL-ZofiaNeural", "Zofia", "pl", "Female"),
        new("fr-FR-HenriNeural", "Henri", "fr", "Male"), new("fr-FR-DeniseNeural", "Denise", "fr", "Female"),
        new("de-DE-ConradNeural", "Conrad", "de", "Male"), new("de-DE-KatjaNeural", "Katja", "de", "Female"),
        new("es-ES-AlvaroNeural", "Alvaro", "es", "Male"), new("es-ES-ElviraNeural", "Elvira", "es", "Female")
    ];

    /// <summary>Gets all curated voices.</summary>
    public static IReadOnlyList<VoiceInfo> AllVoices => Voices;

    /// <summary>Gets voices matching an exact or base language tag.</summary>
    public static IReadOnlyList<VoiceInfo> GetVoicesForLanguage(string? targetLanguage)
    {
        var language = targetLanguage?.Trim().Split('-', StringSplitOptions.RemoveEmptyEntries)[0].ToLowerInvariant();
        return string.IsNullOrEmpty(language) ? Array.Empty<VoiceInfo>() : Voices.Where(v => v.LanguageCode == language).ToArray();
    }

    /// <summary>Resolves a preferred voice or the language default.</summary>
    public static string ResolveVoiceId(string? targetLanguage, string? preferredVoiceId = null)
        => !string.IsNullOrWhiteSpace(preferredVoiceId) ? preferredVoiceId.Trim() : GetVoicesForLanguage(targetLanguage).FirstOrDefault()?.VoiceId ?? "en-US-EmmaMultilingualNeural";

    /// <summary>Selects a deterministic Vietnamese voice from an explicit voice or speaker hint.</summary>
    public static string SelectVietnameseVoice(string? preferredVoiceId = null, string? speakerHint = null)
    {
        if (!string.IsNullOrWhiteSpace(preferredVoiceId) && preferredVoiceId.Trim().StartsWith("vi-VN-", StringComparison.OrdinalIgnoreCase))
            return preferredVoiceId.Trim();

        string hint = speakerHint ?? string.Empty;
        if (Regex.Split(hint, @"[^_\p{L}\p{Nd}]+").Any(VietnameseFemaleSpeakerTokens.Contains))
            return "vi-VN-HoaiMyNeural";

        return "vi-VN-NamMinhNeural";
    }

    /// <summary>Extracts the locale portion of an Edge voice identifier.</summary>
    public static string ResolveXmlLang(string voiceId)
    {
        if (!string.IsNullOrWhiteSpace(voiceId))
        {
            var parts = voiceId.Trim().Split('-');
            if (parts.Length >= 2 && parts[0].Length == 2 && parts[1].Length == 2)
                return $"{parts[0]}-{parts[1]}";
        }
        return "en-US";
    }
}
