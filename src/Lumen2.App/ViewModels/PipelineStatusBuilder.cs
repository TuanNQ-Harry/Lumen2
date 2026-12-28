using System.IO;
using Lumen2.Core.Models;
using Lumen2.Translation;

namespace Lumen2.App.ViewModels;

/// <summary>Pure projection of live Studio state into the five pipeline cards.</summary>
public static class PipelineStatusBuilder
{
    public static PipelineStatusSnapshot Build(
        AppConfig cfg,
        bool isTranslationEnabled,
        string translationStatusText,
        string? translationErrorTooltip,
        string? secondaryWarning,
        bool isDubbingEnabled,
        string activeDubbingBackend,
        string? dubbingFallbackNote,
        DubbingDiagnosticsSnapshot dubSnapshot,
        bool vocalSeparatorAvailable,
        bool acousticDiarizerAvailable,
        bool isNearClipping,
        string preprocessStatusText)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        string status = translationStatusText ?? string.Empty;
        string src = TranslationLanguages.NormalizeSourceLanguage(cfg.TranslationSourceLanguage);
        string tgt = TranslationLanguages.NormalizeTargetLanguage(cfg.TranslationTargetLanguage);
        string model = string.IsNullOrWhiteSpace(cfg.TranslationModel)
            ? "default"
            : Path.GetFileNameWithoutExtension(cfg.TranslationModel);
        string runtime = status.Contains("OCR", StringComparison.OrdinalIgnoreCase)
            ? "OCR"
            : status.Contains("CPU", StringComparison.OrdinalIgnoreCase) ? "CPU" : "Vulkan";

        PipelineCardHealth inputHealth = !isTranslationEnabled ? PipelineCardHealth.Off
            : !string.IsNullOrWhiteSpace(translationErrorTooltip) && LooksLikeError(status) ? PipelineCardHealth.Error
            : (cfg.TranslationUseVulkan && status.Contains("CPU", StringComparison.OrdinalIgnoreCase)) || status.Contains("Fallback", StringComparison.OrdinalIgnoreCase)
                ? PipelineCardHealth.Fallback : PipelineCardHealth.Ok;
        var input = new PipelineCardStatus(
            "input", "Input", inputHealth,
            isTranslationEnabled ? $"{cfg.TranslationInputMode switch { TranslationInputMode.BurnedSubtitleOcr => "OCR", _ => "SpeechWhisper" }} • {model}" : "Off",
            isTranslationEnabled ? runtime : "Disabled",
            isTranslationEnabled ? runtime : null);

        bool llmSelected = cfg.TranslationSecondaryBackend == SecondaryTranslationBackend.LlmEndpoint ||
            (cfg.TranslationSecondaryBackend == SecondaryTranslationBackend.Auto &&
             !string.IsNullOrWhiteSpace(cfg.TranslationLlmEndpoint) && CountKeys(cfg.TranslationLlmKey) > 0);
        PipelineCardHealth translatorHealth = !isTranslationEnabled || string.Equals(src, tgt, StringComparison.OrdinalIgnoreCase)
            ? PipelineCardHealth.Off
            : !string.IsNullOrWhiteSpace(secondaryWarning) ? PipelineCardHealth.Fallback : PipelineCardHealth.Ok;
        var translator = new PipelineCardStatus(
            "translator", "Translator", translatorHealth,
            translatorHealth == PipelineCardHealth.Off ? "Off" : llmSelected ? $"LLM ({DisplayModel(cfg.TranslationLlmModel)})" : "WebNeural",
            translatorHealth == PipelineCardHealth.Fallback ? secondaryWarning!.Trim() : $"{src} → {tgt}",
            translatorHealth == PipelineCardHealth.Fallback ? "FALLBACK" : null);

        bool fallbackActive = !string.IsNullOrWhiteSpace(dubbingFallbackNote) || dubSnapshot.IsCircuitOpen ||
            (!string.IsNullOrWhiteSpace(activeDubbingBackend) && !string.Equals(activeDubbingBackend, cfg.DubbingBackend, StringComparison.OrdinalIgnoreCase));
        PipelineCardHealth dubHealth = !isDubbingEnabled || string.Equals(cfg.DubbingOutputMode, "SubtitlesOnly", StringComparison.OrdinalIgnoreCase)
            ? PipelineCardHealth.Off
            : string.Equals(dubSnapshot.State, "Error", StringComparison.OrdinalIgnoreCase) && !fallbackActive ? PipelineCardHealth.Error
            : fallbackActive ? PipelineCardHealth.Fallback : PipelineCardHealth.Ok;
        string dubLabel = dubHealth == PipelineCardHealth.Off ? "Off" :
            !string.IsNullOrWhiteSpace(activeDubbingBackend) && !string.Equals(activeDubbingBackend, cfg.DubbingBackend, StringComparison.OrdinalIgnoreCase)
                ? $"{cfg.DubbingBackend} → {activeDubbingBackend}" : DisplayBackend(activeDubbingBackend, cfg.DubbingBackend);
        var dub = new PipelineCardStatus("dub-tts", "Dub TTS", dubHealth, dubLabel,
            dubHealth == PipelineCardHealth.Fallback ? (dubbingFallbackNote ?? "Circuit open; using fallback") : (string.IsNullOrWhiteSpace(cfg.DubbingVoiceId) ? "Auto voice" : cfg.DubbingVoiceId),
            dubHealth == PipelineCardHealth.Fallback ? "FALLBACK" : null);

        bool addonsOn = cfg.DubbingEnableVocalSeparation || cfg.DubbingEnableSpeakerDiarization || cfg.DubbingEnablePerSpeakerCloning;
        bool explicitSeparatorMissing = !string.IsNullOrWhiteSpace(cfg.DubbingVocalSeparatorPath) && !vocalSeparatorAvailable;
        bool separationFallback = cfg.DubbingEnableVocalSeparation && !vocalSeparatorAvailable;
        bool diarizerFallback = cfg.DubbingEnableSpeakerDiarization && !acousticDiarizerAvailable;
        PipelineCardHealth addonHealth = !addonsOn ? PipelineCardHealth.Off : explicitSeparatorMissing ? PipelineCardHealth.Error
            : separationFallback || diarizerFallback ? PipelineCardHealth.Fallback : PipelineCardHealth.Ok;
        string addonDetail = explicitSeparatorMissing ? "Configured separator not found" : string.Join(" • ", new[]
        {
            separationFallback ? "Ducking fallback" : null,
            diarizerFallback ? "Tag fallback" : null,
            !separationFallback && !diarizerFallback ? "Separator and diarizer ready" : null
        }.Where(x => !string.IsNullOrWhiteSpace(x)));
        var addons = new PipelineCardStatus("studio-addons", "Studio Add-ons", addonHealth, addonHealth == PipelineCardHealth.Off ? "Off" : "Add-ons", addonDetail,
            addonHealth == PipelineCardHealth.Fallback ? "FALLBACK" : null);

        PipelineCardHealth mixHealth = !isDubbingEnabled ? PipelineCardHealth.Off : isNearClipping ? PipelineCardHealth.Fallback : PipelineCardHealth.Ok;
        string mixDetail = $"Dub {Math.Clamp(cfg.DubbingVolumePercent, 0, 200)}% • Orig {Math.Clamp(cfg.DubbingDuckLevelPercent, 0, 100)}% • {cfg.DubbingAudioProfile}";
        if (!string.IsNullOrWhiteSpace(preprocessStatusText)) mixDetail += $" • {preprocessStatusText}";
        var mix = new PipelineCardStatus("audio-mix", "Audio Mix", mixHealth, mixHealth == PipelineCardHealth.Off ? "Off" : "Mix", mixDetail,
            isNearClipping && isDubbingEnabled ? "-3 dB" : null);
        return new PipelineStatusSnapshot(input, translator, dub, addons, mix, DateTimeOffset.UtcNow);
    }

    private static bool LooksLikeError(string text) => text.Contains("error", StringComparison.OrdinalIgnoreCase) || text.Contains("missing", StringComparison.OrdinalIgnoreCase);
    private static int CountKeys(string? raw) => string.IsNullOrWhiteSpace(raw) ? 0 : raw.Split(new[] { ',', ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length;
    private static string DisplayModel(string? model) => string.IsNullOrWhiteSpace(model) ? "configured model" : model.Trim();
    private static string DisplayBackend(string active, string configured) => string.IsNullOrWhiteSpace(active) ? configured : active;
}
