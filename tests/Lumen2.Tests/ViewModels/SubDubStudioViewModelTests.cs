using FluentAssertions;
using Lumen2.App.ViewModels;
using Lumen2.App.Views;
using Lumen2.Core.Models;
using Lumen2.Tests.ViewModels;
using Lumen2.Translation;
using System.IO;

namespace Lumen2.Tests.ViewModels;

public sealed class SubDubStudioViewModelTests
{
    [Fact]
    public void PresetCrud_AndApplyPreserveCredentials()
    {
        using var scope = new TempTestScope();
        var (main, _, _, config, _) = TestFixtureFactory.CreateMainViewModelGraph(scope);
        var models = new WhisperModelManager(scope.CreateSubDir("models"));
        config.Update(c => { c.TranslationLlmKey = "keep-me"; c.DubbingOpenAiCompatApiKey = "also-keep"; });
        using var vm = new SubDubStudioViewModel(config, main, models);
        int initial = vm.Presets.Count;
        vm.PresetNameDraft = "Test Preset";
        vm.PresetDescriptionDraft = "test";
        vm.SaveNewPresetCommand.Execute(null);
        vm.Presets.Should().HaveCount(initial + 1);
        vm.SelectedPreset.Should().NotBeNull();
        vm.RenameSelectedPresetCommand.Execute(null);
        vm.DuplicateSelectedPresetCommand.Execute(null);
        vm.DeleteSelectedPresetCommand.Execute(null);
        vm.ApplySelectedPresetCommand.Execute(null);
        config.GetSnapshot().TranslationLlmKey.Should().Be("keep-me");
        config.GetSnapshot().DubbingOpenAiCompatApiKey.Should().Be("also-keep");
        vm.RestoreDefaultPresetsCommand.Execute(null);
        vm.Presets.Should().HaveCount(4);
    }

    [Fact]
    public void ResetTabDefaults_ChangesOnlyRequestedTab()
    {
        using var scope = new TempTestScope();
        var (main, _, _, config, _) = TestFixtureFactory.CreateMainViewModelGraph(scope);
        var models = new WhisperModelManager(scope.CreateSubDir("models"));
        config.Update(c => { c.TranslationLookaheadSeconds = 55; c.TranslationLlmKey = "secret"; c.DubbingVolumePercent = 180; c.SubMarginVertical = 88; });
        using var vm = new SubDubStudioViewModel(config, main, models);
        vm.ResetTabDefaultsCommand.Execute("Input");
        var after = config.GetSnapshot();
        after.TranslationLookaheadSeconds.Should().Be(20);
        after.TranslationLlmKey.Should().Be("secret");
        after.DubbingVolumePercent.Should().Be(180);
        after.SubMarginVertical.Should().Be(88);
    }

    [Theory]
    [InlineData("EdgeWs", "Fast, reliable neural voice")]
    [InlineData("OpenAiCompat", "Voicebox/OpenAI-compatible")]
    [InlineData("VoxCpm2Local", "Pre-process recommended")]
    [InlineData("ChatterboxLocal", "does not support Vietnamese")]
    public void BackendHint_UsesCurrentBackend(string backend, string expected)
    {
        using var scope = new TempTestScope();
        var (main, _, _, config, _) = TestFixtureFactory.CreateMainViewModelGraph(scope);
        using var vm = new SubDubStudioViewModel(config, main, new WhisperModelManager(scope.CreateSubDir("models")));
        vm.TranslationTargetLanguage = "vi";
        vm.DubbingBackend = backend;
        vm.DubbingBackendHintText.Should().Contain(expected);
    }

    [Fact]
    public void DiagnosticsAndLogCommandsPopulateAndClearCollections()
    {
        using var scope = new TempTestScope();
        var (main, _, _, config, _) = TestFixtureFactory.CreateMainViewModelGraph(scope);
        using var vm = new SubDubStudioViewModel(config, main, new WhisperModelManager(scope.CreateSubDir("models")), probeService: new StudioDiagnosticsProbeService(ramProbe: () => (8, 16)));
        main.RecordStudioEvent("Test", "Info", "hello");
        vm.LogEntries.Should().ContainSingle();
        vm.ClearLogCommand.Execute(null);
        vm.LogEntries.Should().BeEmpty();
        vm.RunProbesCommand.Execute(null);
        SpinWait.SpinUntil(() => !vm.IsRunningProbes, TimeSpan.FromSeconds(5)).Should().BeTrue();
        vm.ProbeItems.Should().NotBeEmpty();
    }

    [Fact]
    public void StudioWindow_InstantiatesCleanlyOnStaThread()
    {
        TestFixtureFactory.RunOnSta(() =>
        {
            using var scope = new TempTestScope();
            var (main, _, _, config, _) = TestFixtureFactory.CreateMainViewModelGraph(scope);
            using var vm = new SubDubStudioViewModel(config, main, new WhisperModelManager(scope.CreateSubDir("models")));
            var window = new SubDubStudioWindow(vm);
            window.Title.Should().Be("Lumen2 Sub & Dub Studio");
            window.MinWidth.Should().Be(820);
            window.Close();
        });
    }

    [Fact]
    public void StudioWindow_XamlUsesVoiceIdAndHasNoUnboundPasswordBox()
    {
        var directory = Directory.GetCurrentDirectory();
        while (!string.IsNullOrEmpty(directory) && !File.Exists(Path.Combine(directory, "Lumen2.sln")))
        {
            directory = Directory.GetParent(directory)?.FullName ?? string.Empty;
        }

        var xamlPath = Path.Combine(directory, "src", "Lumen2.App", "Views", "SubDubStudioWindow.xaml");
        var xaml = File.ReadAllText(xamlPath);
        xaml.Should().Contain("SelectedValuePath=\"VoiceId\"");
        xaml.Should().NotContain("SelectedValuePath=\"Id\"");
        xaml.Should().NotContain("<PasswordBox");
    }
}
