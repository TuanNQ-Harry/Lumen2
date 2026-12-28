using FluentAssertions;
using Lumen2.Core.Models;

namespace Lumen2.Tests.Core;

public sealed class AppConfigTests
{
    [Fact]
    public void Defaults_MatchLumen2Specification()
    {
        var config = new AppConfig();

        config.SeekSeconds.Should().Be(5);
        config.VolumeStep.Should().Be(5);
        config.LastSortMode.Should().Be(SortMode.NameAsc);
        config.GpuAdapter.Should().Be("Auto");
        config.PlaybackProfile.Should().Be(PerformanceProfile.Balanced);
        config.FavoriteFolders.Should().HaveCount(9).And.OnlyContain(f => f == null);
        config.ConfirmBeforeMove.Should().BeFalse();
        config.ThumbnailCacheMaxMB.Should().Be(500);
        config.SubFontSize.Should().Be(0);
        config.SubFontName.Should().BeEmpty();
        config.SubColor.Should().BeEmpty();
        config.SubPositionTop.Should().BeFalse();
        config.SubBackgroundBox.Should().BeFalse();
        double.IsNaN(config.WindowLeft).Should().BeTrue();
        double.IsNaN(config.WindowTop).Should().BeTrue();
        config.WindowWidth.Should().Be(1280);
        config.WindowHeight.Should().Be(720);
        config.FolderTreeWidth.Should().Be(200);
        config.PlaylistWidth.Should().Be(300);
        double.IsNaN(config.StudioWindowLeft).Should().BeTrue();
        double.IsNaN(config.StudioWindowTop).Should().BeTrue();
        config.StudioWindowWidth.Should().Be(980);
        config.StudioWindowHeight.Should().Be(700);
        config.SubDubPresets.Should().BeEmpty();

        config.TranslationModel.Should().Be("ggml-medium-q5_0.bin");
        config.TranslationUseVulkan.Should().BeTrue();
        config.TranslationLookaheadSeconds.Should().Be(20);
        config.TranslationKeepEnabledAcrossVideos.Should().BeTrue();
        config.TranslationSpeechFilter.Should().BeTrue();
        config.SubMarginVertical.Should().Be(0);
        config.PlaylistShuffle.Should().BeFalse();
        config.LastGroupSortMode.Should().BeNull();
        config.PlaylistRepeatMode.Should().Be(1);
        config.PlaylistGroupByFolder.Should().BeFalse();
        config.PlaylistGroupByParentFolder.Should().BeFalse();
        config.RecentPlaylists.Should().BeEmpty();
        config.DialogueNormalize.Should().BeFalse();
        config.TranslationEnhancedAudio.Should().BeFalse();
        config.TranslationTimingOffsetMs.Should().Be(0);
        config.TranslationGlossaryPrompt.Should().BeEmpty();
        config.TranslationSourceLanguage.Should().Be("zh");
        config.TranslationTargetLanguage.Should().Be("en");
        config.TranslationInputMode.Should().Be(TranslationInputMode.SpeechWhisper);
        config.TranslationSecondaryBackend.Should().Be(SecondaryTranslationBackend.Auto);
        config.TranslationPivotMode.Should().Be(TranslationPivotMode.SmartNativeFirst);
        config.TranslationLlmEndpoint.Should().BeEmpty();
        config.TranslationLlmModel.Should().BeEmpty();
        config.TranslationLlmKey.Should().BeEmpty();
        config.DubbingEnableVocalSeparation.Should().BeTrue();
        config.DubbingVocalSeparatorPath.Should().BeEmpty();
        config.DubbingUseSeparatedBgmInPlayer.Should().BeTrue();
        config.DubbingEnableSpeakerDiarization.Should().BeTrue();
        config.DubbingEnablePerSpeakerCloning.Should().BeFalse();
        config.DubbingOpenAiCompatEndpoint.Should().Be("http://127.0.0.1:17493/v1");
        config.DubbingOpenAiCompatModel.Should().Be("tts-1");
        config.DubbingOpenAiCompatApiKey.Should().BeEmpty();
    }

    [Fact]
    public void AppConfig_DoesNotContainDroppedAutoVolumeProperties()
    {
        var propertyNames = typeof(AppConfig)
            .GetProperties()
            .Select(p => p.Name)
            .ToArray();

        propertyNames.Should().NotContain(name =>
            name.Contains("AutoVolume", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("VolumeTarget", StringComparison.OrdinalIgnoreCase));

        propertyNames.Should().BeEquivalentTo(new[]
        {
            nameof(AppConfig.SeekSeconds),
            nameof(AppConfig.VolumeStep),
            nameof(AppConfig.LastSortMode),
            nameof(AppConfig.LastGroupSortMode),
            nameof(AppConfig.GpuAdapter),
            nameof(AppConfig.PlaybackProfile),
            nameof(AppConfig.FavoriteFolders),
            nameof(AppConfig.ConfirmBeforeMove),
            nameof(AppConfig.ThumbnailCacheMaxMB),
            nameof(AppConfig.SubFontSize),
            nameof(AppConfig.SubFontName),
            nameof(AppConfig.SubColor),
            nameof(AppConfig.SubPositionTop),
            nameof(AppConfig.SubBackgroundBox),
            nameof(AppConfig.SubMarginVertical),
            nameof(AppConfig.SubVerticalPositionPercent),
            nameof(AppConfig.WindowLeft),
            nameof(AppConfig.WindowTop),
            nameof(AppConfig.WindowWidth),
            nameof(AppConfig.WindowHeight),
            nameof(AppConfig.FolderTreeWidth),
            nameof(AppConfig.PlaylistWidth),
            nameof(AppConfig.StudioWindowLeft),
            nameof(AppConfig.StudioWindowTop),
            nameof(AppConfig.StudioWindowWidth),
            nameof(AppConfig.StudioWindowHeight),
            nameof(AppConfig.PlaylistShuffle),
            nameof(AppConfig.PlaylistRepeatMode),
            nameof(AppConfig.PlaylistGroupByFolder),
            nameof(AppConfig.PlaylistGroupByParentFolder),
            nameof(AppConfig.RecentPlaylists),
            nameof(AppConfig.DialogueNormalize),
            nameof(AppConfig.TranslationModel),
            nameof(AppConfig.TranslationUseVulkan),
            nameof(AppConfig.TranslationLookaheadSeconds),
            nameof(AppConfig.TranslationKeepEnabledAcrossVideos),
            nameof(AppConfig.TranslationSpeechFilter),
            nameof(AppConfig.TranslationEnhancedAudio),
            nameof(AppConfig.TranslationTimingOffsetMs),
            nameof(AppConfig.TranslationGlossaryPrompt),
            nameof(AppConfig.TranslationInputMode),
            nameof(AppConfig.TranslationSourceLanguage),
            nameof(AppConfig.TranslationTargetLanguage),
            nameof(AppConfig.TranslationSecondaryBackend),
            nameof(AppConfig.TranslationPivotMode),
            nameof(AppConfig.TranslationLlmEndpoint),
            nameof(AppConfig.TranslationLlmModel),
            nameof(AppConfig.TranslationLlmKey),
            nameof(AppConfig.TranslationShowBilingualOverlay),
            nameof(AppConfig.DubbingEnabled),
            nameof(AppConfig.DubbingOutputMode),
            nameof(AppConfig.DubbingBackend),
            nameof(AppConfig.DubbingVoiceId),
            nameof(AppConfig.DubbingDuckLevelPercent),
            nameof(AppConfig.DubbingVolumePercent),
            nameof(AppConfig.DubbingMaxSpeed),
            nameof(AppConfig.DubbingAudioProfile),
            nameof(AppConfig.DubbingRefAudioPath),
            nameof(AppConfig.DubbingStylePrompt),
            nameof(AppConfig.DubbingPreprocessCinemaRewrite),
            nameof(AppConfig.DubbingAutoExtractGlossary),
            nameof(AppConfig.DubbingEnableVocalSeparation),
            nameof(AppConfig.DubbingVocalSeparatorPath),
            nameof(AppConfig.DubbingUseSeparatedBgmInPlayer),
            nameof(AppConfig.DubbingEnableSpeakerDiarization),
            nameof(AppConfig.DubbingEnablePerSpeakerCloning),
            nameof(AppConfig.DubbingOpenAiCompatEndpoint),
            nameof(AppConfig.DubbingOpenAiCompatModel),
            nameof(AppConfig.DubbingOpenAiCompatApiKey),
            nameof(AppConfig.SubDubPresets)
        });
    }

    [Fact]
    public void Clone_DeepCopiesAndNormalizesFavoriteSlots()
    {
        var original = new AppConfig
        {
            TranslationModel = TranslationModelOption.FallbackModelFileName,
            TranslationUseVulkan = false,
            TranslationLookaheadSeconds = 25,
            SubMarginVertical = 40,
            TranslationTimingOffsetMs = -400,
            TranslationGlossaryPrompt = "Qiu Yu, Jiang Lin",
            TranslationInputMode = TranslationInputMode.BurnedSubtitleOcr,
            TranslationSourceLanguage = "ja",
            TranslationTargetLanguage = "vi",
            TranslationSecondaryBackend = SecondaryTranslationBackend.LlmEndpoint,
            TranslationPivotMode = TranslationPivotMode.AlwaysEnglishPivot,
            TranslationLlmEndpoint = "http://localhost:11434",
            TranslationLlmModel = "qwen2.5:3b",
            TranslationEnhancedAudio = true,
            PlaylistShuffle = true,
            PlaylistRepeatMode = 2,
            PlaylistGroupByFolder = true,
            DialogueNormalize = true,
            FavoriteFolders = new string?[] { @"D:\Fav1", @"D:\Fav2" },
            DubbingEnableVocalSeparation = false,
            DubbingVocalSeparatorPath = @" C:\tools\UVR_CLI.exe ",
            DubbingUseSeparatedBgmInPlayer = false
            ,DubbingEnableSpeakerDiarization = false,
            DubbingEnablePerSpeakerCloning = true,
            DubbingOpenAiCompatEndpoint = " http://localhost:17493/v1 ",
            DubbingOpenAiCompatModel = " voice-model ",
            DubbingOpenAiCompatApiKey = " secret ",
            SubDubPresets =
            [
                new SubDubPreset
                {
                    Id = "custom",
                    Name = "Custom",
                    TranslationTargetLanguage = "vi",
                    DubbingBackend = "GeminiTts",
                    DubbingVolumePercent = 150
                }
            ]
        };

        var clone = original.Clone();
        clone.FavoriteFolders[0] = @"E:\Modified";

        original.FavoriteFolders[0].Should().Be(@"D:\Fav1");
        clone.FavoriteFolders.Should().HaveCount(9);
        clone.FavoriteFolders[1].Should().Be(@"D:\Fav2");
        clone.TranslationModel.Should().Be("ggml-base.bin");
        clone.TranslationUseVulkan.Should().BeFalse();
        clone.TranslationLookaheadSeconds.Should().Be(25);
        clone.SubMarginVertical.Should().Be(40);
        clone.TranslationTimingOffsetMs.Should().Be(-400);
        clone.TranslationGlossaryPrompt.Should().Be("Qiu Yu, Jiang Lin");
        clone.TranslationInputMode.Should().Be(TranslationInputMode.BurnedSubtitleOcr);
        clone.TranslationSourceLanguage.Should().Be("ja");
        clone.TranslationTargetLanguage.Should().Be("vi");
        clone.TranslationSecondaryBackend.Should().Be(SecondaryTranslationBackend.LlmEndpoint);
        clone.TranslationPivotMode.Should().Be(TranslationPivotMode.AlwaysEnglishPivot);
        clone.TranslationLlmEndpoint.Should().Be("http://localhost:11434");
        clone.TranslationLlmModel.Should().Be("qwen2.5:3b");
        clone.TranslationEnhancedAudio.Should().BeTrue();
        clone.PlaylistShuffle.Should().BeTrue();
        clone.PlaylistRepeatMode.Should().Be(2);
        clone.PlaylistGroupByFolder.Should().BeTrue();
        clone.DialogueNormalize.Should().BeTrue();
        clone.DubbingEnableVocalSeparation.Should().BeFalse();
        clone.DubbingVocalSeparatorPath.Should().Be(@" C:\tools\UVR_CLI.exe ");
        clone.DubbingUseSeparatedBgmInPlayer.Should().BeFalse();
        clone.DubbingEnableSpeakerDiarization.Should().BeFalse();
        clone.DubbingEnablePerSpeakerCloning.Should().BeTrue();
        clone.DubbingOpenAiCompatEndpoint.Should().Be(" http://localhost:17493/v1 ");
        clone.DubbingOpenAiCompatModel.Should().Be(" voice-model ");
        clone.DubbingOpenAiCompatApiKey.Should().Be(" secret ");
        clone.SubDubPresets.Should().HaveCount(1);
        clone.SubDubPresets[0].Should().NotBeSameAs(original.SubDubPresets[0]);
        clone.SubDubPresets[0].DubbingVolumePercent = 25;
        original.SubDubPresets[0].DubbingVolumePercent.Should().Be(150);
    }
}
