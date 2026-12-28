using System.Reflection;
using FluentAssertions;
using Lumen2.App;
using Lumen2.App.ViewModels;
using Microsoft.Win32;
using Lumen2.Core.Models;
using Lumen2.Services;
using Lumen2.Translation;
using Whisper.net.Ggml;

namespace Lumen2.Tests.ViewModels;

public sealed class SettingsViewModelTests
{
    [Fact]
    public void OpenSubDubStudioCommand_InvokesCallbackAndReflectsPipelineSnapshot()
    {
        using var scope = new TempTestScope();
        var configService = new ConfigService(Path.Combine(scope.RootDir, "config.json"));
        var modelManager = new WhisperModelManager(scope.CreateSubDir("models"));
        var snapshot = new PipelineStatusSnapshot(
            new PipelineCardStatus("input", "Input", PipelineCardHealth.Ok, "SpeechWhisper", "Vulkan"),
            new PipelineCardStatus("translator", "Translator", PipelineCardHealth.Ok, "WebNeural", "EN → VI"),
            new PipelineCardStatus("dub-tts", "Dub TTS", PipelineCardHealth.Off, "Off", "Disabled"),
            new PipelineCardStatus("studio-addons", "Studio Add-ons", PipelineCardHealth.Off, "Off", "Disabled"),
            new PipelineCardStatus("audio-mix", "Audio Mix", PipelineCardHealth.Off, "Off", "Disabled"),
            DateTimeOffset.UtcNow);
        int openCalls = 0;

        using var vm = new SettingsViewModel(
            configService,
            modelManager,
            pipelineStatusProvider: () => snapshot,
            openStudioAction: () => openCalls++);

        vm.SubDubSummaryText.Should().Be(snapshot.CompactSummary);
        vm.SubDubSummaryHealthColorHex.Should().Be("#FF22C55E");
        vm.OpenSubDubStudioCommand.Execute(null);
        openCalls.Should().Be(1);
    }

    [Fact]
    public void FavoriteSlots_HaveOneThroughNineNumpadLabels()
    {
        using var scope = new TempTestScope();
        var configService = new ConfigService(Path.Combine(scope.RootDir, "config.json"));
        var modelManager = new WhisperModelManager(scope.CreateSubDir("models"));
        using var vm = new SettingsViewModel(configService, modelManager);

        vm.FavoriteSlots.Should().HaveCount(9);
        vm.FavoriteSlots.Select(s => s.SlotNumber).Should().Equal(1, 2, 3, 4, 5, 6, 7, 8, 9);
        vm.FavoriteSlots.Select(s => s.DisplayLabel).Should().Equal(
            "Numpad 1:", "Numpad 2:", "Numpad 3:",
            "Numpad 4:", "Numpad 5:", "Numpad 6:",
            "Numpad 7:", "Numpad 8:", "Numpad 9:");
    }

    [Fact]
    public void BrowseFavoriteFolderCommand_AcceptsBoxedIntAndStringParameters()
    {
        using var scope = new TempTestScope();
        var configService = new ConfigService(Path.Combine(scope.RootDir, "config.json"));
        var modelManager = new WhisperModelManager(scope.CreateSubDir("models"));

        var favDirA = scope.CreateSubDir("FavA");
        var favDirB = scope.CreateSubDir("FavB");
        var picks = new Queue<string?>([favDirA, favDirB]);

        using var vm = new SettingsViewModel(
            configService,
            modelManager,
            folderPicker: _ => picks.Count > 0 ? picks.Dequeue() : null);

        vm.BrowseFavoriteFolderCommand.Execute((object)2);
        vm.BrowseFavoriteFolderCommand.Execute("7");

        vm.FavoriteSlots[1].FolderPath.Should().Be(favDirA);
        vm.FavoriteSlots[6].FolderPath.Should().Be(favDirB);

        var snapshot = configService.GetSnapshot();
        snapshot.FavoriteFolders[1].Should().Be(favDirA);
        snapshot.FavoriteFolders[6].Should().Be(favDirB);
    }

    [Fact]
    public void SharedConfigService_UpdatesLiveWithoutClobberingWindowBounds()
    {
        using var scope = new TempTestScope();
        var configPath = Path.Combine(scope.RootDir, "config.json");
        var configService = new ConfigService(configPath);
        configService.Update(cfg =>
        {
            cfg.WindowLeft = 140;
            cfg.WindowTop = 75;
            cfg.WindowWidth = 1640;
            cfg.WindowHeight = 920;
            cfg.FolderTreeWidth = 235;
            cfg.PlaylistWidth = 360;
        });

        var modelManager = new WhisperModelManager(scope.CreateSubDir("models"));
        using var vm = new SettingsViewModel(configService, modelManager);

        vm.SelectedTranslationModel = TranslationModelOption.LargeModelFileName;
        vm.TranslationUseVulkan = false;
        vm.SubFontSize = 36;
        vm.SubFontName = "Segoe UI";
        vm.SubColor = "#FFFFFF00";
        vm.SubPositionTop = true;
        vm.SubBackgroundBox = true;
        vm.TranslationLookaheadSeconds = 28;
        vm.TranslationKeepEnabledAcrossVideos = true;
        vm.TranslationSpeechFilter = false;
        vm.ConfirmBeforeMove = true;

        var reloaded = new ConfigService(configPath).GetSnapshot();
        reloaded.TranslationModel.Should().Be(TranslationModelOption.LargeModelFileName);
        reloaded.TranslationUseVulkan.Should().BeFalse();
        reloaded.SubFontSize.Should().Be(36);
        reloaded.SubFontName.Should().Be("Segoe UI");
        reloaded.SubColor.Should().Be("#FFFFFF00");
        reloaded.SubPositionTop.Should().BeTrue();
        reloaded.SubBackgroundBox.Should().BeTrue();
        reloaded.TranslationLookaheadSeconds.Should().Be(28);
        reloaded.TranslationKeepEnabledAcrossVideos.Should().BeTrue();
        reloaded.TranslationSpeechFilter.Should().BeFalse();
        reloaded.ConfirmBeforeMove.Should().BeTrue();

        reloaded.WindowLeft.Should().Be(140);
        reloaded.WindowTop.Should().Be(75);
        reloaded.WindowWidth.Should().Be(1640);
        reloaded.WindowHeight.Should().Be(920);
        reloaded.FolderTreeWidth.Should().Be(235);
        reloaded.PlaylistWidth.Should().Be(360);
    }

    [Fact]
    public void RefreshModelStatuses_ReflectsInstalledModelWeights()
    {
        using var scope = new TempTestScope();
        var modelsDir = scope.CreateSubDir("models");
        File.WriteAllBytes(Path.Combine(modelsDir, TranslationModelOption.DefaultModelFileName), new byte[128]);
        File.WriteAllBytes(Path.Combine(modelsDir, TranslationModelOption.VadModelFileName), new byte[64]);

        var configService = new ConfigService(Path.Combine(scope.RootDir, "config.json"));
        var modelManager = new WhisperModelManager(modelsDir);
        using var vm = new SettingsViewModel(configService, modelManager);

        vm.IsVadInstalled.Should().BeTrue();
        var defaultEntry = vm.TranslationModels.Single(m => m.FileName == TranslationModelOption.DefaultModelFileName);
        defaultEntry.IsInstalled.Should().BeTrue();
        defaultEntry.StatusBadge.Should().Contain("Installed");

        var fallbackEntry = vm.TranslationModels.Single(m => m.FileName == TranslationModelOption.FallbackModelFileName);
        fallbackEntry.IsInstalled.Should().BeFalse();
        fallbackEntry.StatusBadge.Should().Contain("Not installed");
    }

    [Fact]
    public void SettingsViewModel_ExposesZeroDiscontinuedCommandsOrProperties()
    {
        var members = typeof(SettingsViewModel)
            .GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
            .Select(m => m.Name)
            .ToList();

        var disallowedFragments = new[]
        {
            string.Concat("Auto", "Volume"),
            string.Concat("Export", "Srt"),
            string.Concat("Duplicate", "Detector"),
            string.Concat("FindSubtitles", "Online")
        };

        foreach (var fragment in disallowedFragments)
        {
            members.Should().NotContain(m => m.Contains(fragment, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public async Task DownloadModelCommand_DownloadsModelAndVad_UpdatesProgressAndStatus_AndSupportsCancel()
    {
        using var scope = new TempTestScope();
        var modelsDir = scope.CreateSubDir("models");
        var config = new ConfigService(Path.Combine(scope.RootDir, "config.json"));

        var modelRequested = false;
        var vadRequested = false;
        var manager = new WhisperModelManager(
            modelsDir,
            modelStreamFactory: (type, quant, _) =>
            {
                modelRequested = type == GgmlType.Base && quant == QuantizationType.NoQuantization;
                return Task.FromResult<Stream>(new MemoryStream(new byte[128 * 1024]));
            },
            vadStreamFactory: _ =>
            {
                vadRequested = true;
                return Task.FromResult<Stream>(new MemoryStream(new byte[32 * 1024]));
            });

        using var vm = new SettingsViewModel(config, manager, uiDispatch: a => a());
        vm.SelectedTranslationModel = TranslationModelOption.FallbackModelFileName;

        var observedProgress = new List<double>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SettingsViewModel.DownloadProgress))
            {
                observedProgress.Add(vm.DownloadProgress);
            }
        };

        vm.DownloadModelCommand.Execute(null);
        vm.ActiveDownloadTask.Should().NotBeNull();
        await vm.ActiveDownloadTask!;

        modelRequested.Should().BeTrue();
        vadRequested.Should().BeTrue();
        observedProgress.Should().NotBeEmpty();
        vm.IsDownloading.Should().BeFalse();
        vm.DownloadProgress.Should().Be(100);
        vm.DownloadStatusText.Should().Be($"Ready: {TranslationModelOption.FallbackModelFileName}");
        vm.IsVadInstalled.Should().BeTrue();
        vm.SelectedModelOption!.IsInstalled.Should().BeTrue();

        // Now verify CancelDownloadCommand cancels an in-flight download cleanly
        var cancelModelsDir = scope.CreateSubDir("models_cancel");
        var streamStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellableManager = new WhisperModelManager(
            cancelModelsDir,
            modelStreamFactory: async (_, _, ct) =>
            {
                streamStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return Stream.Null;
            });

        using var cancelVm = new SettingsViewModel(config, cancellableManager, uiDispatch: a => a());
        cancelVm.SelectedTranslationModel = TranslationModelOption.FallbackModelFileName;

        cancelVm.DownloadModelCommand.Execute(null);
        await streamStarted.Task;

        cancelVm.IsDownloading.Should().BeTrue();
        cancelVm.DownloadModelCommand.CanExecute(null).Should().BeFalse();
        cancelVm.CancelDownloadCommand.CanExecute(null).Should().BeTrue();

        cancelVm.CancelDownloadCommand.Execute(null);
        await cancelVm.ActiveDownloadTask!;

        cancelVm.IsDownloading.Should().BeFalse();
        cancelVm.DownloadStatusText.Should().Be("Download cancelled.");
        cancellableManager.IsModelInstalled(TranslationModelOption.FallbackModelFileName).Should().BeFalse();
    }

    [Fact]
    public void SetDefaultMediaAppCommand_UpdatesStatusSummaryFromRegistrationResult()
    {
        using var scope = new TempTestScope();
        var config = new ConfigService(Path.Combine(scope.RootDir, "config.json"));
        var modelManager = new WhisperModelManager(scope.CreateSubDir("models"));
        var registeredCalls = 0;

        using var vm = new SettingsViewModel(
            config,
            modelManager,
            getAssociationStatus: () => new AssociationStatusSummary(27, 19, 8),
            registerDefaultApps: () =>
            {
                registeredCalls++;
                return new AssociationStatusSummary(27, 27, 0);
            });

        vm.DefaultAppStatusText.Should().Contain("19/27").And.Contain("8 managed by Windows UserChoice");

        vm.SetDefaultMediaAppCommand.Execute(null);

        registeredCalls.Should().Be(1);
        vm.DefaultAppStatusText.Should().Contain("all 27 supported media formats");
    }

    [Fact]
    public void FileAssociationHelper_RegistersExtensionsApplicationTypesAndDetectsUserChoice()
    {
        var tempSubKey = $@"Software\Lumen2\TestTempAssoc_{Guid.NewGuid():N}";
        try
        {
            using var root = Registry.CurrentUser.CreateSubKey(tempSubKey);
            using var classesRoot = root.CreateSubKey(@"Software\Classes");
            using var fileAssocs = root.CreateSubKey(@"Software\Lumen2\Capabilities\FileAssociations");

            var fakeExe = @"C:\Program Files\Lumen2\Lumen2.App.exe";
            FileAssociationHelper.RegisterApplicationEntryCore(fakeExe, classesRoot);

            foreach (var ext in SupportedExtensions.All.Concat(SupportedExtensions.Playlist))
            {
                FileAssociationHelper.RegisterExtensionCore(
                    ext,
                    FileAssociationHelper.GetProgIdForExtension(ext),
                    classesRoot,
                    fileAssocs);
            }

            FileAssociationHelper.GetProgIdForExtension(".gif").Should().Be("Lumen2.MediaPlayer.Video");
            FileAssociationHelper.GetProgIdForExtension(".gifv").Should().Be("Lumen2.MediaPlayer.Video");
            FileAssociationHelper.GetProgIdForExtension(".mp3").Should().Be("Lumen2.MediaPlayer.Audio");
            FileAssociationHelper.GetProgIdForExtension(".png").Should().Be("Lumen2.MediaPlayer.Image");
            FileAssociationHelper.GetProgIdForExtension(".pdf").Should().Be("Lumen2.MediaPlayer.Document");
            FileAssociationHelper.GetProgIdForExtension(".m3u").Should().Be("Lumen2.MediaPlayer.Playlist");
            FileAssociationHelper.GetProgIdForExtension(".m3u8").Should().Be("Lumen2.MediaPlayer.Playlist");

            using (var appSupported = classesRoot.OpenSubKey(@"Applications\Lumen2.App.exe\SupportedTypes"))
            {
                appSupported.Should().NotBeNull();
                appSupported!.GetValue(".mp4").Should().Be("");
                appSupported.GetValue(".heic").Should().Be("");
                appSupported.GetValue(".m3u8").Should().Be("");
            }

            using (var mp4Class = classesRoot.OpenSubKey(".mp4"))
            {
                mp4Class.Should().NotBeNull();
                mp4Class!.GetValue(null).Should().Be("Lumen2.MediaPlayer.Video");
            }

            // Simulate a Windows Explorer UserChoice override on .mp4 only
            using (var userChoice = root.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.mp4\UserChoice"))
            {
                userChoice.SetValue("ProgId", "OtherPlayer.mp4");
            }

            var status = FileAssociationHelper.GetAssociationStatusCore(root);
            status.TotalCount.Should().Be(SupportedExtensions.All.Count);
            status.OverriddenByUserChoiceCount.Should().Be(1);
            status.DefaultCount.Should().Be(SupportedExtensions.All.Count - 1);
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(tempSubKey, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void ExtendedTranslationAndAudioSettings_PersistAndClampCorrectly()
    {
        using var scope = new TempTestScope();
        var configPath = Path.Combine(scope.RootDir, "config.json");
        var config = new ConfigService(configPath);
        var modelManager = new WhisperModelManager(scope.CreateSubDir("models"));

        using var vm = new SettingsViewModel(config, modelManager);
        vm.SubMarginVertical = 999; // clamped to 300
        vm.TranslationTimingOffsetMs = -9000; // clamped to -5000
        vm.TranslationGlossaryPrompt = "  Qiu Yu,\r\n  中文\t Jiang Lin  ";
        vm.TranslationEnhancedAudio = true;
        vm.DialogueNormalize = true;

        var snap = config.GetSnapshot();
        snap.SubMarginVertical.Should().Be(300);
        snap.TranslationTimingOffsetMs.Should().Be(-5000);
        snap.TranslationGlossaryPrompt.Should().Be("Qiu Yu, 中文 Jiang Lin");
        snap.TranslationEnhancedAudio.Should().BeTrue();
        snap.DialogueNormalize.Should().BeTrue();
    }

    [Fact]
    public async Task TestLlmCommand_ValidatesEndpointAndSurfacesResultOrFailure()
    {
        using var scope = new TempTestScope();
        var config = new ConfigService(Path.Combine(scope.RootDir, "config.json"));
        var modelManager = new WhisperModelManager(scope.CreateSubDir("models"));
        bool shouldFail = false;

        using var vm = new SettingsViewModel(
            config,
            modelManager,
            testLlmFunc: (endpoint, model, _, tgt, _) =>
            {
                if (shouldFail)
                {
                    throw new HttpRequestException("HTTP 404: models/bad-model is not found");
                }

                return Task.FromResult($"LLM ({model}) [{tgt}] -> \"Damn it if I speak out now\"");
            });

        vm.TestLlmCommand.Execute(null);
        await vm.ActiveLlmTestTask!;
        vm.LlmTestStatusText.Should().StartWith("Enter an LLM Endpoint first");

        vm.TranslationLlmEndpoint = "https://generativelanguage.googleapis.com";
        vm.TranslationLlmModel = "gemini-2.5-flash";
        vm.TranslationTargetLanguage = "en";
        vm.TestLlmCommand.Execute(null);
        await vm.ActiveLlmTestTask!;
        vm.LlmTestStatusText.Should().StartWith("OK (").And.Contain("Damn it if I speak out now");

        shouldFail = true;
        vm.TestLlmCommand.Execute(null);
        await vm.ActiveLlmTestTask!;
        vm.LlmTestStatusText.Should().Be("Failed: HTTP 404: models/bad-model is not found");
        vm.IsTestingLlm.Should().BeFalse();
    }

    [Fact]
    public void LlmKeyPoolSummary_ReflectsUniqueMultiKeyPoolCountAndPersistsMultilineKeys()
    {
        using var scope = new TempTestScope();
        var configPath = Path.Combine(scope.RootDir, "config.json");
        var config = new ConfigService(configPath);
        var modelManager = new WhisperModelManager(scope.CreateSubDir("models"));

        using var vm = new SettingsViewModel(config, modelManager);
        vm.LlmKeyPoolSummary.Should().StartWith("0 keys entered");

        vm.TranslationLlmKey = "key-one";
        vm.LlmKeyPoolSummary.Should().StartWith("1 key active");

        vm.TranslationLlmKey = "key-one\r\nkey-two, key-three; key-one";
        vm.LlmKeyPoolSummary.Should().StartWith("3 keys configured");

        var reloaded = new ConfigService(configPath).GetSnapshot();
        LlmDialogueTextTranslator.ParseApiKeys(reloaded.TranslationLlmKey)
            .Should().Equal("key-one", "key-two", "key-three");
    }

    [Fact]
    public void DubbingBackendHintText_TracksBackendAndVietnameseCompatibility()
    {
        using var scope = new TempTestScope();
        using var vm = new SettingsViewModel(new ConfigService(Path.Combine(scope.RootDir, "config.json")), new WhisperModelManager(scope.CreateSubDir("models")));
        vm.DubbingBackend = "EdgeWs";
        vm.DubbingBackendHintText.Should().Contain("recommended for live playback");
        vm.DubbingBackend = "VoxCpm2Local";
        vm.DubbingBackendHintText.Should().Contain("not live playback");
        vm.DubbingBackend = "OpenAiCompat";
        vm.DubbingBackendHintText.Should().Contain("Voicebox");
        vm.TranslationTargetLanguage = "vi";
        vm.DubbingBackend = "ChatterboxLocal";
        vm.DubbingBackendHintText.Should().Contain("does not support Vietnamese");
    }
}
