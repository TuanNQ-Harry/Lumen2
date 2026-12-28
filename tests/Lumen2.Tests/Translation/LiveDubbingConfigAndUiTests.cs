using FluentAssertions;
using Lumen2.App.ViewModels;
using Lumen2.Core.Models;
using Lumen2.Services;
using Lumen2.Translation;
using Whisper.net.Ggml;
using Lumen2.Tests.ViewModels;

namespace Lumen2.Tests.Translation;

public sealed class LiveDubbingConfigAndUiTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lumen2_dubbing_{Guid.NewGuid():N}");

    [Fact]
    public void AppConfig_DubbingDefaults_MatchConfirmedSpecification()
    {
        var config = new AppConfig();
        config.DubbingEnabled.Should().BeFalse();
        config.DubbingOutputMode.Should().Be("DubbingAndSubtitles");
        config.DubbingBackend.Should().Be("EdgeWs");
        config.DubbingDuckLevelPercent.Should().Be(15);
        config.DubbingVolumePercent.Should().Be(100);
        config.DubbingAudioProfile.Should().Be("CinemaBroadcast");
        config.DubbingMaxSpeed.Should().Be(1.35);
    }

    [Fact]
    public void ConfigService_RoundTripsDubbingSettings()
    {
        var path = Path.Combine(_root, "config.json");
        var service = new ConfigService(path);
        service.Update(c =>
        {
            c.DubbingEnabled = true;
            c.DubbingOutputMode = "DubbingOnly";
            c.DubbingBackend = "VoxCpm2Local";
            c.DubbingVoiceId = "vi-VN-NamMinhNeural";
            c.DubbingDuckLevelPercent = 4;
            c.DubbingVolumePercent = 125;
            c.DubbingAudioProfile = "CleanLoud";
            c.DubbingMaxSpeed = 1.8;
            c.DubbingRefAudioPath = @"C:\voice\ref.wav";
        });

        var loaded = new ConfigService(path).GetSnapshot();
        loaded.DubbingEnabled.Should().BeTrue();
        loaded.DubbingOutputMode.Should().Be("DubbingOnly");
        loaded.DubbingBackend.Should().Be("VoxCpm2Local");
        loaded.DubbingVoiceId.Should().Be("vi-VN-NamMinhNeural");
        loaded.DubbingDuckLevelPercent.Should().Be(4);
        loaded.DubbingVolumePercent.Should().Be(125);
        loaded.DubbingAudioProfile.Should().Be("CleanLoud");
        loaded.DubbingMaxSpeed.Should().Be(1.8);
        loaded.DubbingRefAudioPath.Should().Be(@"C:\voice\ref.wav");
    }

    [Fact]
    public void ConfigService_SanitizesDubbingVolumeAndAudioProfile()
    {
        var service = new ConfigService(Path.Combine(_root, "sanitize.json"));
        service.Update(c => { c.DubbingVolumePercent = 999; c.DubbingAudioProfile = "Unknown"; });
        service.GetSnapshot().DubbingVolumePercent.Should().Be(200);
        service.GetSnapshot().DubbingAudioProfile.Should().Be("CinemaBroadcast");
        service.Update(c => { c.DubbingVolumePercent = -5; c.DubbingAudioProfile = "Raw"; });
        service.GetSnapshot().DubbingVolumePercent.Should().Be(0);
        service.GetSnapshot().DubbingAudioProfile.Should().Be("Raw");
    }

    [Fact]
    public void SettingsViewModel_DubbingProperties_UpdateAndSave()
    {
        Directory.CreateDirectory(_root);
        var configService = new ConfigService(Path.Combine(_root, "config.json"));
        using var vm = new SettingsViewModel(configService, new WhisperModelManager(Path.Combine(_root, "models")));

        vm.DubbingEnabled = true;
        vm.DubbingOutputMode = "DubbingOnly";
        vm.DubbingDuckLevelPercent = 4;
        vm.DubbingVolumePercent = 120;
        vm.DubbingMaxSpeed = 1.5;
        vm.TranslationTargetLanguage = "vi";
        vm.DubbingVoiceId = "vi-VN-NamMinhNeural";

        configService.GetSnapshot().DubbingEnabled.Should().BeTrue();
        configService.GetSnapshot().DubbingOutputMode.Should().Be("DubbingOnly");
        vm.DubbingVoices.Should().Contain(v => v.VoiceId == "vi-VN-NamMinhNeural");
        configService.GetSnapshot().DubbingVoiceId.Should().Be("vi-VN-NamMinhNeural");
    }

    [Fact]
    public void MainViewModel_DubbingVolumeAndDuckPresetCommand_UpdateConfig()
    {
        using var scope = new TempTestScope();
        var graph = TestFixtureFactory.CreateMainViewModelGraph(scope);
        graph.MainVm.DubbingVolumePercent = 200;
        graph.MainVm.SetDubbingDuckPresetCommand.Execute("5");
        graph.Config.GetSnapshot().DubbingVolumePercent.Should().Be(200);
        graph.Config.GetSnapshot().DubbingDuckLevelPercent.Should().Be(5);
        graph.MainVm.SetDubbingDuckPresetCommand.Execute(0);
        graph.Config.GetSnapshot().DubbingDuckLevelPercent.Should().Be(0);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
