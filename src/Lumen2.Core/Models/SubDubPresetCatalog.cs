namespace Lumen2.Core.Models;

/// <summary>Starter presets and safe projection helpers for Sub &amp; Dub Studio.</summary>
public static class SubDubPresetCatalog
{
    /// <summary>Creates four independent editable starter presets.</summary>
    public static IReadOnlyList<SubDubPreset> CreateDefaultPresets() =>
    [
        new SubDubPreset
        {
            Id = "fast-live-vi",
            Name = "Fast Live VI",
            Description = "Fast live Vietnamese dubbing with EdgeWs.",
            TranslationInputMode = TranslationInputMode.SpeechWhisper,
            TranslationSourceLanguage = "zh",
            TranslationTargetLanguage = "vi",
            DubbingEnabled = true,
            DubbingOutputMode = "DubbingAndSubtitles",
            DubbingBackend = "EdgeWs",
            DubbingVoiceId = "vi-VN-NamMinhNeural",
            DubbingAudioProfile = "CinemaBroadcast",
            DubbingVolumePercent = 150,
            DubbingDuckLevelPercent = 15,
            DubbingEnableVocalSeparation = false,
            DubbingEnablePerSpeakerCloning = false
        },
        new SubDubPreset
        {
            Id = "studio-live-vi",
            Name = "Studio Live VI",
            Description = "Expressive studio Vietnamese dubbing with Gemini TTS.",
            TranslationInputMode = TranslationInputMode.SpeechWhisper,
            TranslationSourceLanguage = "zh",
            TranslationTargetLanguage = "vi",
            DubbingEnabled = true,
            DubbingOutputMode = "DubbingAndSubtitles",
            DubbingBackend = "GeminiTts",
            DubbingVoiceId = "Charon",
            DubbingPreprocessCinemaRewrite = true,
            DubbingAutoExtractGlossary = true,
            DubbingEnableSpeakerDiarization = true,
            DubbingEnablePerSpeakerCloning = false
        },
        new SubDubPreset
        {
            Id = "preprocess-cinema",
            Name = "Pre-Process Cinema",
            Description = "OCR and speaker-aware pre-processing for cinema dubbing.",
            TranslationInputMode = TranslationInputMode.BurnedSubtitleOcr,
            TranslationSourceLanguage = "zh",
            TranslationTargetLanguage = "vi",
            DubbingEnabled = true,
            DubbingOutputMode = "DubbingAndSubtitles",
            DubbingBackend = "VieNeuLocal",
            DubbingVoiceId = "studio-calm",
            DubbingPreprocessCinemaRewrite = true,
            DubbingAutoExtractGlossary = true,
            DubbingEnableVocalSeparation = true,
            DubbingEnableSpeakerDiarization = true,
            DubbingEnablePerSpeakerCloning = true
        },
        new SubDubPreset
        {
            Id = "subtitles-only",
            Name = "Subtitles Only",
            Description = "Speech transcription and translation without dubbing.",
            TranslationInputMode = TranslationInputMode.SpeechWhisper,
            TranslationSourceLanguage = "zh",
            TranslationTargetLanguage = "vi",
            DubbingEnabled = false,
            DubbingOutputMode = "SubtitlesOnly",
            TranslationSecondaryBackend = SecondaryTranslationBackend.Auto,
            TranslationShowBilingualOverlay = false
        }
    ];

    /// <summary>Captures the preset-owned Sub &amp; Dub settings without copying credentials.</summary>
    public static SubDubPreset CaptureFromConfig(AppConfig config, string id, string name, string description = "")
    {
        ArgumentNullException.ThrowIfNull(config);

        var preset = new SubDubPreset
        {
            Id = id,
            Name = name,
            Description = description,
            TranslationInputMode = config.TranslationInputMode,
            TranslationSourceLanguage = config.TranslationSourceLanguage,
            TranslationTargetLanguage = config.TranslationTargetLanguage,
            TranslationModel = config.TranslationModel,
            TranslationUseVulkan = config.TranslationUseVulkan,
            TranslationLookaheadSeconds = config.TranslationLookaheadSeconds,
            TranslationSpeechFilter = config.TranslationSpeechFilter,
            TranslationEnhancedAudio = config.TranslationEnhancedAudio,
            TranslationKeepEnabledAcrossVideos = config.TranslationKeepEnabledAcrossVideos,
            TranslationSecondaryBackend = config.TranslationSecondaryBackend,
            TranslationPivotMode = config.TranslationPivotMode,
            DubbingPreprocessCinemaRewrite = config.DubbingPreprocessCinemaRewrite,
            DubbingAutoExtractGlossary = config.DubbingAutoExtractGlossary,
            DubbingEnabled = config.DubbingEnabled,
            DubbingOutputMode = config.DubbingOutputMode,
            DubbingBackend = config.DubbingBackend,
            DubbingVoiceId = config.DubbingVoiceId,
            DubbingDuckLevelPercent = config.DubbingDuckLevelPercent,
            DubbingVolumePercent = config.DubbingVolumePercent,
            DubbingAudioProfile = config.DubbingAudioProfile,
            DubbingMaxSpeed = config.DubbingMaxSpeed,
            DubbingEnableVocalSeparation = config.DubbingEnableVocalSeparation,
            DubbingUseSeparatedBgmInPlayer = config.DubbingUseSeparatedBgmInPlayer,
            DubbingEnableSpeakerDiarization = config.DubbingEnableSpeakerDiarization,
            DubbingEnablePerSpeakerCloning = config.DubbingEnablePerSpeakerCloning,
            SubFontSize = config.SubFontSize,
            SubFontName = config.SubFontName,
            SubColor = config.SubColor,
            SubPositionTop = config.SubPositionTop,
            SubBackgroundBox = config.SubBackgroundBox,
            SubMarginVertical = config.SubMarginVertical,
            SubVerticalPositionPercent = config.SubVerticalPositionPercent,
            TranslationShowBilingualOverlay = config.TranslationShowBilingualOverlay,
            TranslationTimingOffsetMs = config.TranslationTimingOffsetMs
        };

        NormalizePreset(preset);
        return preset;
    }

    /// <summary>Applies only preset-owned Sub &amp; Dub settings; credentials and unrelated app state are untouched.</summary>
    public static void ApplyToConfig(SubDubPreset preset, AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(preset);
        ArgumentNullException.ThrowIfNull(config);

        var normalized = preset.Clone();
        NormalizePreset(normalized);

        config.TranslationInputMode = normalized.TranslationInputMode;
        config.TranslationSourceLanguage = normalized.TranslationSourceLanguage;
        config.TranslationTargetLanguage = normalized.TranslationTargetLanguage;
        config.TranslationModel = normalized.TranslationModel;
        config.TranslationUseVulkan = normalized.TranslationUseVulkan;
        config.TranslationLookaheadSeconds = normalized.TranslationLookaheadSeconds;
        config.TranslationSpeechFilter = normalized.TranslationSpeechFilter;
        config.TranslationEnhancedAudio = normalized.TranslationEnhancedAudio;
        config.TranslationKeepEnabledAcrossVideos = normalized.TranslationKeepEnabledAcrossVideos;
        config.TranslationSecondaryBackend = normalized.TranslationSecondaryBackend;
        config.TranslationPivotMode = normalized.TranslationPivotMode;
        config.DubbingPreprocessCinemaRewrite = normalized.DubbingPreprocessCinemaRewrite;
        config.DubbingAutoExtractGlossary = normalized.DubbingAutoExtractGlossary;
        config.DubbingEnabled = normalized.DubbingEnabled;
        config.DubbingOutputMode = normalized.DubbingOutputMode;
        config.DubbingBackend = normalized.DubbingBackend;
        config.DubbingVoiceId = normalized.DubbingVoiceId;
        config.DubbingDuckLevelPercent = normalized.DubbingDuckLevelPercent;
        config.DubbingVolumePercent = normalized.DubbingVolumePercent;
        config.DubbingAudioProfile = normalized.DubbingAudioProfile;
        config.DubbingMaxSpeed = normalized.DubbingMaxSpeed;
        config.DubbingEnableVocalSeparation = normalized.DubbingEnableVocalSeparation;
        config.DubbingUseSeparatedBgmInPlayer = normalized.DubbingUseSeparatedBgmInPlayer;
        config.DubbingEnableSpeakerDiarization = normalized.DubbingEnableSpeakerDiarization;
        config.DubbingEnablePerSpeakerCloning = normalized.DubbingEnablePerSpeakerCloning;
        config.SubFontSize = normalized.SubFontSize;
        config.SubFontName = normalized.SubFontName;
        config.SubColor = normalized.SubColor;
        config.SubPositionTop = normalized.SubPositionTop;
        config.SubBackgroundBox = normalized.SubBackgroundBox;
        config.SubMarginVertical = normalized.SubMarginVertical;
        config.SubVerticalPositionPercent = normalized.SubVerticalPositionPercent;
        config.TranslationShowBilingualOverlay = normalized.TranslationShowBilingualOverlay;
        config.TranslationTimingOffsetMs = normalized.TranslationTimingOffsetMs;
    }

    /// <summary>Normalizes persisted or user-edited preset values without accessing credentials.</summary>
    public static void NormalizePreset(SubDubPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);

        preset.Id = string.IsNullOrWhiteSpace(preset.Id)
            ? $"preset-{Guid.NewGuid():N}"
            : preset.Id.Trim();
        preset.Name = string.IsNullOrWhiteSpace(preset.Name) ? "Untitled Preset" : preset.Name.Trim();
        preset.Description = preset.Description?.Trim() ?? string.Empty;

        if (!Enum.IsDefined(preset.TranslationInputMode))
        {
            preset.TranslationInputMode = TranslationInputMode.SpeechWhisper;
        }

        preset.TranslationSourceLanguage = TranslationLanguages.NormalizeSourceLanguage(preset.TranslationSourceLanguage);
        preset.TranslationTargetLanguage = TranslationLanguages.NormalizeTargetLanguage(preset.TranslationTargetLanguage);
        preset.TranslationModel = string.IsNullOrWhiteSpace(preset.TranslationModel)
            ? TranslationModelOption.DefaultModelFileName
            : preset.TranslationModel.Trim();
        preset.TranslationLookaheadSeconds = Math.Clamp(preset.TranslationLookaheadSeconds, 5, 60);

        if (!Enum.IsDefined(preset.TranslationSecondaryBackend))
        {
            preset.TranslationSecondaryBackend = SecondaryTranslationBackend.Auto;
        }

        if (!Enum.IsDefined(preset.TranslationPivotMode))
        {
            preset.TranslationPivotMode = TranslationPivotMode.SmartNativeFirst;
        }

        preset.DubbingOutputMode = NormalizeChoice(
            preset.DubbingOutputMode,
            "DubbingAndSubtitles",
            "SubtitlesOnly",
            "DubbingOnly");
        preset.DubbingBackend = NormalizeChoice(
            preset.DubbingBackend,
            "EdgeWs",
            "VoxCpm2Local",
            "VieNeuLocal",
            "ChatterboxLocal",
            "GeminiTts",
            "OpenAiCompat");
        preset.DubbingVoiceId = preset.DubbingVoiceId?.Trim() ?? string.Empty;
        preset.DubbingDuckLevelPercent = Math.Clamp(preset.DubbingDuckLevelPercent, 0, 100);
        preset.DubbingVolumePercent = Math.Clamp(preset.DubbingVolumePercent, 0, 200);
        preset.DubbingAudioProfile = NormalizeChoice(
            preset.DubbingAudioProfile,
            "CinemaBroadcast",
            "CleanLoud",
            "Raw");
        preset.DubbingMaxSpeed = double.IsFinite(preset.DubbingMaxSpeed)
            ? Math.Clamp(preset.DubbingMaxSpeed, 1.0, 2.0)
            : 1.35;

        preset.SubFontSize = Math.Clamp(preset.SubFontSize, 0, 96);
        preset.SubFontName = preset.SubFontName?.Trim() ?? string.Empty;
        preset.SubColor = preset.SubColor?.Trim() ?? string.Empty;
        preset.SubMarginVertical = Math.Clamp(preset.SubMarginVertical, 0, 300);
        preset.SubVerticalPositionPercent = preset.SubVerticalPositionPercent == 0
            ? 0
            : Math.Clamp(preset.SubVerticalPositionPercent, 1, 100);
        preset.TranslationTimingOffsetMs = Math.Clamp(preset.TranslationTimingOffsetMs, -5000, 5000);
    }

    private static string NormalizeChoice(string? value, params string[] choices)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            string trimmed = value.Trim();
            string? match = choices.FirstOrDefault(choice =>
                string.Equals(choice, trimmed, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match;
            }
        }

        return choices[0];
    }
}
