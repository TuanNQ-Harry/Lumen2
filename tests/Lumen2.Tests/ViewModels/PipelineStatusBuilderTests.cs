using FluentAssertions;
using Lumen2.App.ViewModels;
using Lumen2.Core.Models;
using Lumen2.Translation;

namespace Lumen2.Tests.ViewModels;

public sealed class PipelineStatusBuilderTests
{
    [Fact]
    public void DisabledPipeline_ReportsAllCardsOff()
    {
        var snapshot = Build(new AppConfig { DubbingEnableVocalSeparation = false, DubbingEnableSpeakerDiarization = false }, false, false, null, false, false, false, false);
        snapshot.Input.Health.Should().Be(PipelineCardHealth.Off);
        snapshot.Translator.Health.Should().Be(PipelineCardHealth.Off);
        snapshot.DubTts.Health.Should().Be(PipelineCardHealth.Off);
        snapshot.StudioAddons.Health.Should().Be(PipelineCardHealth.Off);
        snapshot.AudioMix.Health.Should().Be(PipelineCardHealth.Off);
    }

    [Fact]
    public void TranslationCpuAndWarning_ReportsInputFallbackAndTranslatorFallback()
    {
        var cfg = new AppConfig { TranslationUseVulkan = true, TranslationSecondaryBackend = SecondaryTranslationBackend.LlmEndpoint, TranslationLlmModel = "stage2" };
        var snapshot = Build(cfg, true, false, null, false, false, false, false, "LLM unavailable", translationText: "CPU active");
        snapshot.Input.Health.Should().Be(PipelineCardHealth.Fallback);
        snapshot.Translator.Health.Should().Be(PipelineCardHealth.Fallback);
        snapshot.Translator.BadgeText.Should().Be("FALLBACK");
    }

    [Fact]
    public void DubbingOpenAiToEdgeWs_ReportsFallbackRoute()
    {
        var cfg = new AppConfig { DubbingEnabled = true, DubbingBackend = "OpenAiCompat" };
        var snapshot = Build(cfg, false, true, "EdgeWs", false, false, false, false, dubbingFallback: "Will auto-fall back to EdgeWs");
        snapshot.DubTts.Health.Should().Be(PipelineCardHealth.Fallback);
        snapshot.DubTts.PrimaryLabel.Should().Be("OpenAiCompat → EdgeWs");
    }

    [Fact]
    public void AddonsAndMix_ReportExplicitErrorFallbackAndClipping()
    {
        var cfg = new AppConfig { DubbingEnabled = true, DubbingVocalSeparatorPath = "missing.exe", DubbingEnableVocalSeparation = true, DubbingEnableSpeakerDiarization = true };
        var snapshot = Build(cfg, false, true, "EdgeWs", false, false, true, false);
        snapshot.StudioAddons.Health.Should().Be(PipelineCardHealth.Error);
        snapshot.AudioMix.Health.Should().Be(PipelineCardHealth.Fallback);
        snapshot.AudioMix.BadgeText.Should().Be("-3 dB");
    }

    [Fact]
    public void HealthyCards_ShowWebNeuralAndAutoVoice()
    {
        var cfg = new AppConfig { DubbingEnabled = true, DubbingBackend = "GeminiTts", TranslationSourceLanguage = "en", TranslationTargetLanguage = "vi" };
        var snapshot = Build(cfg, true, true, "GeminiTts", true, true, false, false);
        snapshot.Input.Health.Should().Be(PipelineCardHealth.Ok);
        snapshot.Translator.PrimaryLabel.Should().Be("WebNeural");
        snapshot.DubTts.DetailLabel.Should().Be("Auto voice");
        snapshot.StudioAddons.Health.Should().Be(PipelineCardHealth.Ok);
        snapshot.AudioMix.Health.Should().Be(PipelineCardHealth.Ok);
    }

    private static PipelineStatusSnapshot Build(AppConfig cfg, bool translation, bool dubbing, string? activeBackend,
        bool vocalAvailable, bool acousticAvailable, bool nearClipping, bool separatorExplicit, string? translationWarning = null,
        string? dubbingFallback = null, string translationText = "Vulkan active")
    {
        if (separatorExplicit) cfg.DubbingVocalSeparatorPath = "missing.exe";
        return PipelineStatusBuilder.Build(cfg, translation, translationText, null, translationWarning, dubbing,
            activeBackend ?? string.Empty, dubbingFallback, new DubbingDiagnosticsSnapshot("Ready", activeBackend ?? "", 0, 0, 0, 0, 0, 0, false, null),
            vocalAvailable, acousticAvailable, nearClipping, string.Empty);
    }
}
