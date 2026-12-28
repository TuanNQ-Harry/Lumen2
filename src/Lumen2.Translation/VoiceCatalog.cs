using System.Text.RegularExpressions;

namespace Lumen2.Translation;

public sealed record StudioReferencePreset(string Id, string DisplayName, string FilePath, string Description);

/// <summary>Curated neural voices supported by the Edge speech service.</summary>
public static class VoiceCatalog
{
    private static readonly IReadOnlyList<StudioReferencePreset> StudioPresets =
    [
        new("studio-calm", "Studio Calm Narrator", @"C:\Users\quoct\.gemini\PROJECTS\ocado-video-engine\refs\v2_studio\locked\vi_calm_48k.wav", "Warm broadcast narrator"),
        new("studio-hook", "Dramatic Hook / Intense", @"C:\Users\quoct\.gemini\PROJECTS\ocado-video-engine\refs\v2_studio\locked\vi_hook_48k.wav", "Energetic dramatic delivery"),
        new("studio-encouraging", "Warm / Conversational", @"C:\Users\quoct\.gemini\PROJECTS\ocado-video-engine\refs\v2_studio\locked\vi_encouraging_48k.wav", "Natural warm conversational tone")
    ];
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

    public static IReadOnlyList<StudioReferencePreset> GetVieNeuStudioPresets() => StudioPresets;

    public static string? ResolveStudioPresetPath(string? voiceOrPresetId)
    {
        var preset = StudioPresets.FirstOrDefault(p => string.Equals(p.Id, voiceOrPresetId?.Trim(), StringComparison.OrdinalIgnoreCase));
        return preset is not null && File.Exists(preset.FilePath) ? preset.FilePath : null;
    }

    public static string? ResolveVoxCpm2VoiceDesignPrompt(string? voiceId) => voiceId?.Trim().ToLowerInvariant() switch
    {
        "vox-cinema-male" => "A warm, deep cinematic male narrator with expressive movie dubbing delivery",
        "vox-cinema-female" => "A clear, warm cinematic female actress with expressive movie dubbing delivery",
        "vox-dramatic" => "An intense, dramatic cinema voice actor with rich emotion and clear articulation",
        _ => null
    };

    public static IReadOnlyList<VoiceInfo> GetVoicesForBackendAndLanguage(string? backend, string? targetLanguage)
    {
        return backend?.Trim() switch
        {
            "GeminiTts" => [
                new("Charon", "Charon (Deep Cinema Male)", "multi", "Male"), new("Fenrir", "Fenrir (Dramatic Male)", "multi", "Male"), new("Orus", "Orus (Warm Male)", "multi", "Male"),
                new("Kore", "Kore (Clear Cinema Female)", "multi", "Female"), new("Aoede", "Aoede (Expressive Female)", "multi", "Female"), new("Puck", "Puck (Lively Narrator)", "multi", "Neutral")],
            "VieNeuLocal" => StudioPresets.Select(p => new VoiceInfo(p.Id, p.DisplayName, "vi", "Male")).ToArray(),
            "VoxCpm2Local" => [
                new("vox-cinema-male", "Cinema Narrator (Male, Best for Pre-Process)", "multi", "Male"),
                new("vox-cinema-female", "Cinema Actress (Female, Best for Pre-Process)", "multi", "Female"),
                new("vox-dramatic", "Dramatic Actor (Intense, Best for Pre-Process)", "multi", "Male")],
            "OpenAiCompat" => [
                new("alloy", "Alloy (OpenAI Default)", "multi", "Neutral"),
                new("nova", "Nova", "multi", "Female"),
                new("onyx", "Onyx", "multi", "Male")],
            _ => GetVoicesForLanguage(targetLanguage)
        };
    }

    /// <summary>Gets voices matching an exact or base language tag.</summary>
    public static IReadOnlyList<VoiceInfo> GetVoicesForLanguage(string? targetLanguage)
    {
        var language = targetLanguage?.Trim().Split('-', StringSplitOptions.RemoveEmptyEntries)[0].ToLowerInvariant();
        return string.IsNullOrEmpty(language) ? Array.Empty<VoiceInfo>() : Voices.Where(v => v.LanguageCode == language).ToArray();
    }

    /// <summary>Resolves a preferred voice or the language default.</summary>
    public static string ResolveVoiceId(string? targetLanguage, string? preferredVoiceId = null)
        => !string.IsNullOrWhiteSpace(preferredVoiceId) ? preferredVoiceId.Trim() : GetVoicesForLanguage(targetLanguage).FirstOrDefault()?.VoiceId ?? "en-US-EmmaMultilingualNeural";

    public static IReadOnlyDictionary<string, string> BuildSpeakerVoiceMap(IReadOnlyList<Lumen2.Core.Models.TranslatedCue> cues, string backend, string targetLanguage, string? primaryVoiceId = null, IReadOnlyDictionary<string, string>? speakerGenderHints = null)
    {
        ArgumentNullException.ThrowIfNull(cues);
        var speakers = cues.Select(c => c.SpeakerId).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.Ordinal).ToArray();
        if (speakers.Length == 0) return new Dictionary<string, string>(StringComparer.Ordinal);
        speakerGenderHints ??= new Dictionary<string, string>(StringComparer.Ordinal);
        IReadOnlyList<string> male, female, neutral;
        if (string.Equals(backend, "GeminiTts", StringComparison.OrdinalIgnoreCase)) { male = ["Charon", "Fenrir", "Orus"]; female = ["Kore", "Aoede"]; neutral = ["Puck"]; }
        else if (string.Equals(backend, "VoxCpm2Local", StringComparison.OrdinalIgnoreCase)) { male = ["vox-cinema-male", "vox-dramatic"]; female = ["vox-cinema-female"]; neutral = []; }
        else if (string.Equals(backend, "VieNeuLocal", StringComparison.OrdinalIgnoreCase)) { male = ["studio-calm"]; female = ["studio-hook"]; neutral = ["studio-encouraging"]; }
        else if (string.Equals(backend, "EdgeWs", StringComparison.OrdinalIgnoreCase) && targetLanguage.StartsWith("vi", StringComparison.OrdinalIgnoreCase)) { male = ["vi-VN-NamMinhNeural"]; female = ["vi-VN-HoaiMyNeural"]; neutral = []; }
        else { var voices = GetVoicesForLanguage(targetLanguage); male = voices.Where(v => v.Gender.Equals("Male", StringComparison.OrdinalIgnoreCase)).Select(v => v.VoiceId).ToArray(); female = voices.Where(v => v.Gender.Equals("Female", StringComparison.OrdinalIgnoreCase)).Select(v => v.VoiceId).ToArray(); neutral = voices.Where(v => !v.Gender.Equals("Male", StringComparison.OrdinalIgnoreCase) && !v.Gender.Equals("Female", StringComparison.OrdinalIgnoreCase)).Select(v => v.VoiceId).ToArray(); }
        var all = male.Concat(female).Concat(neutral).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var map = new Dictionary<string, string>(StringComparer.Ordinal); int mi = 0, fi = 0, ni = 0;
        for (int i = 0; i < speakers.Length; i++)
        {
            string? hint = speakerGenderHints.TryGetValue(speakers[i]!, out string? h) ? h?.Trim().ToUpperInvariant() : null;
            string voice;
            if (hint == "M" && male.Count > 0) voice = male[mi++ % male.Count];
            else if (hint == "F" && female.Count > 0) voice = female[fi++ % female.Count];
            else if (all.Length > 0) voice = all[i % all.Length];
            else if (neutral.Count > 0) voice = neutral[ni++ % neutral.Count];
            else voice = ResolveVoiceId(targetLanguage, primaryVoiceId);
            map[speakers[i]!] = voice;
        }
        return map;
    }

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
