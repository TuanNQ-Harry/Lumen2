using System.Text.Json;
using FluentAssertions;
using Lumen2.Core.Models;
using Lumen2.Services;

namespace Lumen2.Tests.Core;

public sealed class SubDubPresetCatalogTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"lumen2_preset_{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void CreateDefaultPresets_ReturnsFourDistinctSeededPresets()
    {
        var presets = SubDubPresetCatalog.CreateDefaultPresets();

        presets.Should().HaveCount(4);
        presets.Select(p => p.Id).Should().Equal(
            "fast-live-vi",
            "studio-live-vi",
            "preprocess-cinema",
            "subtitles-only");
        presets.Select(p => p).Should().OnlyHaveUniqueItems();
        presets[0].DubbingBackend.Should().Be("EdgeWs");
        presets[0].DubbingVoiceId.Should().Be("vi-VN-NamMinhNeural");
        presets[0].DubbingVolumePercent.Should().Be(150);
        presets[1].DubbingBackend.Should().Be("GeminiTts");
        presets[1].DubbingVoiceId.Should().Be("Charon");
        presets[2].TranslationInputMode.Should().Be(TranslationInputMode.BurnedSubtitleOcr);
        presets[2].DubbingBackend.Should().Be("VieNeuLocal");
        presets[2].DubbingEnablePerSpeakerCloning.Should().BeTrue();
        presets[3].DubbingEnabled.Should().BeFalse();
        presets[3].DubbingOutputMode.Should().Be("SubtitlesOnly");
    }

    [Fact]
    public void CaptureAndApply_RoundTripsPresetFieldsWithoutTouchingProtectedConfig()
    {
        var original = new AppConfig
        {
            TranslationInputMode = TranslationInputMode.BurnedSubtitleOcr,
            TranslationSourceLanguage = "ja",
            TranslationTargetLanguage = "vi",
            TranslationModel = TranslationModelOption.FallbackModelFileName,
            TranslationUseVulkan = false,
            TranslationLookaheadSeconds = 45,
            TranslationSpeechFilter = false,
            TranslationEnhancedAudio = true,
            TranslationKeepEnabledAcrossVideos = false,
            TranslationSecondaryBackend = SecondaryTranslationBackend.LlmEndpoint,
            TranslationPivotMode = TranslationPivotMode.AlwaysEnglishPivot,
            DubbingPreprocessCinemaRewrite = false,
            DubbingAutoExtractGlossary = false,
            DubbingEnabled = true,
            DubbingOutputMode = "DubbingOnly",
            DubbingBackend = "OpenAiCompat",
            DubbingVoiceId = "voice-42",
            DubbingDuckLevelPercent = 4,
            DubbingVolumePercent = 175,
            DubbingAudioProfile = "CleanLoud",
            DubbingMaxSpeed = 1.65,
            DubbingEnableVocalSeparation = false,
            DubbingUseSeparatedBgmInPlayer = false,
            DubbingEnableSpeakerDiarization = false,
            DubbingEnablePerSpeakerCloning = true,
            SubFontSize = 48,
            SubFontName = "Noto Sans",
            SubColor = "#FFFFFFFF",
            SubPositionTop = true,
            SubBackgroundBox = true,
            SubMarginVertical = 120,
            SubVerticalPositionPercent = 25,
            TranslationShowBilingualOverlay = true,
            TranslationTimingOffsetMs = -1200,
            TranslationLlmEndpoint = "http://localhost:11434",
            TranslationLlmModel = "local-model",
            TranslationLlmKey = "translation-key-kept",
            DubbingOpenAiCompatApiKey = "dubbing-key-kept",
            WindowWidth = 1600,
            GpuAdapter = "GPU-1"
        };
        original.FavoriteFolders[0] = @"D:\Favorite";

        var captured = SubDubPresetCatalog.CaptureFromConfig(original, "captured", "Captured");
        var target = new AppConfig
        {
            TranslationLlmKey = original.TranslationLlmKey,
            DubbingOpenAiCompatApiKey = original.DubbingOpenAiCompatApiKey,
            WindowWidth = original.WindowWidth,
            GpuAdapter = original.GpuAdapter,
            FavoriteFolders = [.. original.FavoriteFolders]
        };
        target.TranslationInputMode = TranslationInputMode.SpeechWhisper;
        target.DubbingBackend = "EdgeWs";

        SubDubPresetCatalog.ApplyToConfig(captured, target);

        target.TranslationInputMode.Should().Be(original.TranslationInputMode);
        target.TranslationSourceLanguage.Should().Be(original.TranslationSourceLanguage);
        target.TranslationTargetLanguage.Should().Be(original.TranslationTargetLanguage);
        target.TranslationModel.Should().Be(original.TranslationModel);
        target.TranslationUseVulkan.Should().Be(original.TranslationUseVulkan);
        target.TranslationLookaheadSeconds.Should().Be(original.TranslationLookaheadSeconds);
        target.TranslationSpeechFilter.Should().Be(original.TranslationSpeechFilter);
        target.TranslationEnhancedAudio.Should().Be(original.TranslationEnhancedAudio);
        target.TranslationKeepEnabledAcrossVideos.Should().Be(original.TranslationKeepEnabledAcrossVideos);
        target.TranslationSecondaryBackend.Should().Be(original.TranslationSecondaryBackend);
        target.TranslationPivotMode.Should().Be(original.TranslationPivotMode);
        target.DubbingPreprocessCinemaRewrite.Should().Be(original.DubbingPreprocessCinemaRewrite);
        target.DubbingAutoExtractGlossary.Should().Be(original.DubbingAutoExtractGlossary);
        target.DubbingEnabled.Should().Be(original.DubbingEnabled);
        target.DubbingOutputMode.Should().Be(original.DubbingOutputMode);
        target.DubbingBackend.Should().Be(original.DubbingBackend);
        target.DubbingVoiceId.Should().Be(original.DubbingVoiceId);
        target.DubbingDuckLevelPercent.Should().Be(original.DubbingDuckLevelPercent);
        target.DubbingVolumePercent.Should().Be(original.DubbingVolumePercent);
        target.DubbingAudioProfile.Should().Be(original.DubbingAudioProfile);
        target.DubbingMaxSpeed.Should().Be(original.DubbingMaxSpeed);
        target.DubbingEnableVocalSeparation.Should().Be(original.DubbingEnableVocalSeparation);
        target.DubbingUseSeparatedBgmInPlayer.Should().Be(original.DubbingUseSeparatedBgmInPlayer);
        target.DubbingEnableSpeakerDiarization.Should().Be(original.DubbingEnableSpeakerDiarization);
        target.DubbingEnablePerSpeakerCloning.Should().Be(original.DubbingEnablePerSpeakerCloning);
        target.SubFontSize.Should().Be(original.SubFontSize);
        target.SubFontName.Should().Be(original.SubFontName);
        target.SubColor.Should().Be(original.SubColor);
        target.SubPositionTop.Should().Be(original.SubPositionTop);
        target.SubBackgroundBox.Should().Be(original.SubBackgroundBox);
        target.SubMarginVertical.Should().Be(original.SubMarginVertical);
        target.SubVerticalPositionPercent.Should().Be(original.SubVerticalPositionPercent);
        target.TranslationShowBilingualOverlay.Should().Be(original.TranslationShowBilingualOverlay);
        target.TranslationTimingOffsetMs.Should().Be(original.TranslationTimingOffsetMs);

        target.TranslationLlmKey.Should().Be(original.TranslationLlmKey);
        target.DubbingOpenAiCompatApiKey.Should().Be(original.DubbingOpenAiCompatApiKey);
        target.WindowWidth.Should().Be(original.WindowWidth);
        target.GpuAdapter.Should().Be(original.GpuAdapter);
        target.FavoriteFolders.Should().Equal(original.FavoriteFolders);
    }

    [Fact]
    public void SubDubPreset_HasNoSecretBearingProperties()
    {
        typeof(SubDubPreset)
            .GetProperties()
            .Select(property => property.Name)
            .Should().NotContain(name =>
                name.Contains("Key", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Secret", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Token", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ConfigService_SeedsMissingOrEmptyPresets_AndPersistsCustomPresets()
    {
        Directory.CreateDirectory(_tempDir);
        string missingPath = Path.Combine(_tempDir, "missing.json");
        File.WriteAllText(missingPath, "{}");
        var missing = new ConfigService(missingPath).GetSnapshot();
        missing.SubDubPresets.Select(p => p.Id).Should().Equal(
            "fast-live-vi", "studio-live-vi", "preprocess-cinema", "subtitles-only");

        string emptyPath = Path.Combine(_tempDir, "empty.json");
        File.WriteAllText(emptyPath, "{\"SubDubPresets\":[]}");
        var empty = new ConfigService(emptyPath).GetSnapshot();
        empty.SubDubPresets.Should().HaveCount(4);

        string customPath = Path.Combine(_tempDir, "custom.json");
        var custom = SubDubPresetCatalog.CreateDefaultPresets()[0].Clone();
        custom.Id = "custom-editable";
        custom.Name = "My Custom Preset";
        custom.DubbingBackend = "OpenAiCompat";
        custom.DubbingVolumePercent = 125;
        var service = new ConfigService(customPath);
        service.Save(new AppConfig { SubDubPresets = [custom] });

        string json = File.ReadAllText(customPath);
        string presetJson = JsonDocument.Parse(json).RootElement.GetProperty("SubDubPresets").GetRawText();
        presetJson.Should().NotContain("TranslationLlmKey");
        presetJson.Should().NotContain("DubbingOpenAiCompatApiKey");

        var reloaded = new ConfigService(customPath).GetSnapshot();
        reloaded.SubDubPresets.Should().ContainSingle();
        reloaded.SubDubPresets[0].Id.Should().Be("custom-editable");
        reloaded.SubDubPresets[0].Name.Should().Be("My Custom Preset");
        reloaded.SubDubPresets[0].DubbingBackend.Should().Be("OpenAiCompat");
        reloaded.SubDubPresets[0].DubbingVolumePercent.Should().Be(125);
    }

    [Fact]
    public void PipelineStatusSnapshot_OverallHealthReturnsWorstCardHealth()
    {
        foreach (var expected in new[]
                 {
                     PipelineCardHealth.Off,
                     PipelineCardHealth.Ok,
                     PipelineCardHealth.Fallback,
                     PipelineCardHealth.Error
                 })
        {
            var snapshot = CreateSnapshot(
                PipelineCardHealth.Off,
                expected,
                PipelineCardHealth.Ok,
                PipelineCardHealth.Off,
                PipelineCardHealth.Off);

            snapshot.OverallHealth.Should().Be(expected == PipelineCardHealth.Off
                ? PipelineCardHealth.Ok
                : expected);
        }

        CreateSnapshot(
                PipelineCardHealth.Ok,
                PipelineCardHealth.Fallback,
                PipelineCardHealth.Error,
                PipelineCardHealth.Off,
                PipelineCardHealth.Ok)
            .OverallHealth.Should().Be(PipelineCardHealth.Error);
    }

    [Fact]
    public void PipelineStatusSnapshot_CompactSummaryUsesInputAndActiveRoute()
    {
        var snapshot = new PipelineStatusSnapshot(
            Card("input", PipelineCardHealth.Ok, "ZH→VI"),
            Card("translator", PipelineCardHealth.Ok, "Gemini"),
            Card("dub", PipelineCardHealth.Ok, "EdgeWs"),
            Card("addons", PipelineCardHealth.Off, ""),
            Card("mix", PipelineCardHealth.Off, ""),
            DateTimeOffset.UtcNow);

        snapshot.CompactSummary.Should().Be("ZH→VI • Gemini → EdgeWs");
    }

    private static PipelineStatusSnapshot CreateSnapshot(params PipelineCardHealth[] health)
    {
        return new PipelineStatusSnapshot(
            Card("input", health[0], "Input"),
            Card("translator", health[1], "Translator"),
            Card("dub", health[2], "Dub"),
            Card("addons", health[3], "Addons"),
            Card("mix", health[4], "Mix"),
            DateTimeOffset.UtcNow);
    }

    private static PipelineCardStatus Card(string key, PipelineCardHealth health, string primaryLabel) =>
        new(key, key, health, primaryLabel, string.Empty);
}
