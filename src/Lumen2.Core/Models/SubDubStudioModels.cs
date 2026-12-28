namespace Lumen2.Core.Models;

/// <summary>Health state for one Sub &amp; Dub Studio pipeline card.</summary>
public enum PipelineCardHealth
{
    Off = 0,
    Ok = 1,
    Fallback = 2,
    Error = 3
}

/// <summary>Display state for one Sub &amp; Dub Studio pipeline card.</summary>
public sealed record PipelineCardStatus(
    string Key,
    string Title,
    PipelineCardHealth Health,
    string PrimaryLabel,
    string DetailLabel,
    string? BadgeText = null);

/// <summary>
/// Current health and compact display summary for the five Studio pipeline cards.
/// <see cref="CompactSummary"/> uses the input label followed by the translator-to-TTS route
/// when those cards are active, for example <c>ZH→VI • Gemini → EdgeWs</c>.
/// </summary>
public sealed record PipelineStatusSnapshot(
    PipelineCardStatus Input,
    PipelineCardStatus Translator,
    PipelineCardStatus DubTts,
    PipelineCardStatus StudioAddons,
    PipelineCardStatus AudioMix,
    DateTimeOffset UpdatedUtc)
{
    /// <summary>
    /// Returns the worst card health. Off is neutral whenever another card is active;
    /// when every card is Off, the result is Off.
    /// </summary>
    public PipelineCardHealth OverallHealth =>
        new[] { Input.Health, Translator.Health, DubTts.Health, StudioAddons.Health, AudioMix.Health }.Max();

    /// <summary>Returns a concise single-line label suitable for a main-window pill or settings summary.</summary>
    public string CompactSummary
    {
        get
        {
            if (OverallHealth == PipelineCardHealth.Off)
            {
                return "OFF";
            }

            string inputLabel = GetCompactLabel(Input);
            string translatorLabel = GetCompactLabel(Translator);
            string dubLabel = GetCompactLabel(DubTts);

            if (string.Equals(inputLabel, translatorLabel, StringComparison.OrdinalIgnoreCase))
            {
                translatorLabel = string.Empty;
            }

            string route = translatorLabel.Length > 0 && dubLabel.Length > 0
                ? $"{translatorLabel} → {dubLabel}"
                : FirstNonEmpty(translatorLabel, dubLabel);

            if (inputLabel.Length > 0 && route.Length > 0)
            {
                return $"{inputLabel} • {route}";
            }

            return FirstNonEmpty(inputLabel, route, GetCompactLabel(StudioAddons), GetCompactLabel(AudioMix), "ON");
        }
    }

    private static string GetCompactLabel(PipelineCardStatus card)
    {
        if (card.Health == PipelineCardHealth.Off)
        {
            return string.Empty;
        }

        string[] candidates = [card.PrimaryLabel, card.BadgeText ?? string.Empty, card.DetailLabel];
        return candidates.FirstOrDefault(candidate =>
                   !string.IsNullOrWhiteSpace(candidate) && candidate.Contains('→', StringComparison.Ordinal))?.Trim()
               ?? candidates.FirstOrDefault(candidate => !string.IsNullOrWhiteSpace(candidate))?.Trim()
               ?? string.Empty;
    }

    private static string FirstNonEmpty(params string[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? string.Empty;
}

/// <summary>One redacted diagnostic event emitted by a Studio pipeline stage.</summary>
public sealed record PipelineLogEntry(DateTimeOffset TimestampUtc, string Stage, string Severity, string Message);

/// <summary>
/// Editable, JSON-serializable Sub &amp; Dub Studio preset. Credentials and API-key settings are
/// intentionally not part of this model.
/// </summary>
public sealed class SubDubPreset
{
    public SubDubPreset()
    {
    }

    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;

    // Input
    public TranslationInputMode TranslationInputMode { get; set; } = TranslationInputMode.SpeechWhisper;
    public string TranslationSourceLanguage { get; set; } = TranslationLanguages.DefaultSourceCode;
    public string TranslationTargetLanguage { get; set; } = TranslationLanguages.DefaultTargetCode;
    public string TranslationModel { get; set; } = TranslationModelOption.DefaultModelFileName;
    public bool TranslationUseVulkan { get; set; } = true;
    public int TranslationLookaheadSeconds { get; set; } = 20;
    public bool TranslationSpeechFilter { get; set; } = true;
    public bool TranslationEnhancedAudio { get; set; } = false;
    public bool TranslationKeepEnabledAcrossVideos { get; set; } = true;

    // Translation
    public SecondaryTranslationBackend TranslationSecondaryBackend { get; set; } = SecondaryTranslationBackend.Auto;
    public TranslationPivotMode TranslationPivotMode { get; set; } = TranslationPivotMode.SmartNativeFirst;
    public bool DubbingPreprocessCinemaRewrite { get; set; } = true;
    public bool DubbingAutoExtractGlossary { get; set; } = true;

    // Dubbing
    public bool DubbingEnabled { get; set; } = false;
    public string DubbingOutputMode { get; set; } = "DubbingAndSubtitles";
    public string DubbingBackend { get; set; } = "EdgeWs";
    public string DubbingVoiceId { get; set; } = string.Empty;
    public int DubbingDuckLevelPercent { get; set; } = 15;
    public int DubbingVolumePercent { get; set; } = 100;
    public string DubbingAudioProfile { get; set; } = "CinemaBroadcast";
    public double DubbingMaxSpeed { get; set; } = 1.35;
    public bool DubbingEnableVocalSeparation { get; set; } = true;
    public bool DubbingUseSeparatedBgmInPlayer { get; set; } = true;
    public bool DubbingEnableSpeakerDiarization { get; set; } = true;
    public bool DubbingEnablePerSpeakerCloning { get; set; } = false;

    // Subtitle look
    public int SubFontSize { get; set; } = 0;
    public string SubFontName { get; set; } = string.Empty;
    public string SubColor { get; set; } = string.Empty;
    public bool SubPositionTop { get; set; } = false;
    public bool SubBackgroundBox { get; set; } = false;
    public int SubMarginVertical { get; set; } = 0;
    public int SubVerticalPositionPercent { get; set; } = 0;
    public bool TranslationShowBilingualOverlay { get; set; } = false;
    public int TranslationTimingOffsetMs { get; set; } = 0;

    /// <summary>Returns an independent copy of this editable preset.</summary>
    public SubDubPreset Clone() => new()
    {
        Id = Id,
        Name = Name,
        Description = Description,
        TranslationInputMode = TranslationInputMode,
        TranslationSourceLanguage = TranslationSourceLanguage,
        TranslationTargetLanguage = TranslationTargetLanguage,
        TranslationModel = TranslationModel,
        TranslationUseVulkan = TranslationUseVulkan,
        TranslationLookaheadSeconds = TranslationLookaheadSeconds,
        TranslationSpeechFilter = TranslationSpeechFilter,
        TranslationEnhancedAudio = TranslationEnhancedAudio,
        TranslationKeepEnabledAcrossVideos = TranslationKeepEnabledAcrossVideos,
        TranslationSecondaryBackend = TranslationSecondaryBackend,
        TranslationPivotMode = TranslationPivotMode,
        DubbingPreprocessCinemaRewrite = DubbingPreprocessCinemaRewrite,
        DubbingAutoExtractGlossary = DubbingAutoExtractGlossary,
        DubbingEnabled = DubbingEnabled,
        DubbingOutputMode = DubbingOutputMode,
        DubbingBackend = DubbingBackend,
        DubbingVoiceId = DubbingVoiceId,
        DubbingDuckLevelPercent = DubbingDuckLevelPercent,
        DubbingVolumePercent = DubbingVolumePercent,
        DubbingAudioProfile = DubbingAudioProfile,
        DubbingMaxSpeed = DubbingMaxSpeed,
        DubbingEnableVocalSeparation = DubbingEnableVocalSeparation,
        DubbingUseSeparatedBgmInPlayer = DubbingUseSeparatedBgmInPlayer,
        DubbingEnableSpeakerDiarization = DubbingEnableSpeakerDiarization,
        DubbingEnablePerSpeakerCloning = DubbingEnablePerSpeakerCloning,
        SubFontSize = SubFontSize,
        SubFontName = SubFontName,
        SubColor = SubColor,
        SubPositionTop = SubPositionTop,
        SubBackgroundBox = SubBackgroundBox,
        SubMarginVertical = SubMarginVertical,
        SubVerticalPositionPercent = SubVerticalPositionPercent,
        TranslationShowBilingualOverlay = TranslationShowBilingualOverlay,
        TranslationTimingOffsetMs = TranslationTimingOffsetMs
    };
}
