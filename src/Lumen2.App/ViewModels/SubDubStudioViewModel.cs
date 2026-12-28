using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Input;
using Lumen2.Core.Models;
using Lumen2.Services;
using Lumen2.Translation;

namespace Lumen2.App.ViewModels;

/// <summary>Live, non-modal ViewModel for the Sub &amp; Dub Studio window.</summary>
public sealed class SubDubStudioViewModel : ViewModelBase, IDisposable
{
    private readonly ConfigService _configService;
    private readonly MainViewModel _mainViewModel;
    private readonly SettingsViewModel _settings;
    private readonly StudioDiagnosticsProbeService _probeService;
    private readonly Action<string>? _clipboardCallback;
    private readonly Func<string, string, string?, string, CancellationToken, Task<string>>? _testLlmFunc;
    private CancellationTokenSource? _probeCts;
    private CancellationTokenSource? _llmCts;
    private bool _isUpdatingFromConfig;
    private bool _disposed;
    private SubDubPreset? _selectedPreset;
    private string _presetNameDraft = string.Empty;
    private string _presetDescriptionDraft = string.Empty;
    private string _presetStatusText = string.Empty;
    private string _diagnosticsSummaryText = "No probes have run.";
    private string _llmTestStatusText = string.Empty;
    private string _openAiCompatVoicesStatusText = string.Empty;
    private string _testVoiceStatusText = string.Empty;
    private bool _isRunningProbes;
    private StudioDiagnosticsReport? _lastReport;

    public SubDubStudioViewModel(ConfigService configService, MainViewModel mainViewModel, WhisperModelManager modelManager,
        OcrModelManager? ocrModelManager = null,
        Func<string, string, string?, string, CancellationToken, Task<string>>? testLlmFunc = null,
        StudioDiagnosticsProbeService? probeService = null,
        Action<string>? clipboardCallback = null)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _mainViewModel = mainViewModel ?? throw new ArgumentNullException(nameof(mainViewModel));
        _testLlmFunc = testLlmFunc;
        _clipboardCallback = clipboardCallback;
        _probeService = probeService ?? new StudioDiagnosticsProbeService(() => modelManager, ocrModelManager is null ? null : () => ocrModelManager);
        _settings = new SettingsViewModel(_configService, modelManager, ocrModelManager: ocrModelManager, testLlmFunc: testLlmFunc);

        Presets = [];
        ProbeItems = [];
        LogEntries = [];
        ResetSubVerticalPositionCommand = new RelayCommand(() => SubVerticalPositionPercent = 0);
        DownloadModelCommand = _settings.DownloadModelCommand;
        DownloadOcrModelCommand = _settings.DownloadOcrModelCommand;
        CancelDownloadCommand = _settings.CancelDownloadCommand;
        TestLlmCommand = new RelayCommand(() => _ = TestLlmAsync());
        TestVoiceCommand = _settings.TestVoiceCommand;
        RefreshOpenAiCompatVoicesCommand = _settings.RefreshOpenAiCompatVoicesCommand;
        ToggleLiveTranslationCommand = _mainViewModel.ToggleLiveTranslationCommand;
        ToggleLiveDubbingCommand = _mainViewModel.ToggleLiveDubbingCommand;
        DubToViCommand = _mainViewModel.DubToViCommand;
        PreprocessFullVideoCommand = _mainViewModel.PreprocessFullVideoCommand;
        PreDubNextFiveMinutesCommand = _mainViewModel.PreDubNextFiveMinutesCommand;
        CancelPreprocessCommand = _mainViewModel.CancelPreprocessCommand;
        ExportDubCommand = new RelayCommand(() => ExportDubRequested?.Invoke());
        ApplySelectedPresetCommand = new RelayCommand(_ => ApplySelectedPreset());
        SaveNewPresetCommand = new RelayCommand(_ => SaveNewPreset());
        UpdateSelectedPresetCommand = new RelayCommand(_ => UpdateSelectedPreset());
        RenameSelectedPresetCommand = new RelayCommand(_ => RenameSelectedPreset());
        DuplicateSelectedPresetCommand = new RelayCommand(_ => DuplicateSelectedPreset());
        DeleteSelectedPresetCommand = new RelayCommand(_ => DeleteSelectedPreset());
        RestoreDefaultPresetsCommand = new RelayCommand(_ => RestoreDefaultPresets());
        ResetTabDefaultsCommand = new RelayCommand(parameter => ResetTabDefaults(parameter?.ToString() ?? string.Empty));
        RunProbesCommand = new RelayCommand(() => _ = RunProbesAsync());
        CopyDiagnosticsCommand = new RelayCommand(CopyDiagnostics);
        ClearLogCommand = new RelayCommand(() => _mainViewModel.PipelineLog.Clear());

        _configService.ConfigChanged += OnConfigChanged;
        _mainViewModel.PropertyChanged += OnMainPropertyChanged;
        _mainViewModel.PipelineLog.Changed += OnPipelineLogChanged;
        ApplySnapshot(_configService.GetSnapshot());
        RefreshPresets();
        RefreshLogEntries();
    }

    public event Action? ExportDubRequested;
    public ConfigService ConfigService => _configService;
    public ObservableCollection<SubDubPreset> Presets { get; }
    public ObservableCollection<DiagnosticProbeItem> ProbeItems { get; }
    public ObservableCollection<PipelineLogEntry> LogEntries { get; }
    public SubDubPreset? SelectedPreset { get => _selectedPreset; set { if (SetField(ref _selectedPreset, value)) { PresetNameDraft = value?.Name ?? string.Empty; PresetDescriptionDraft = value?.Description ?? string.Empty; } } }
    public string PresetNameDraft { get => _presetNameDraft; set => SetField(ref _presetNameDraft, value ?? string.Empty); }
    public string PresetDescriptionDraft { get => _presetDescriptionDraft; set => SetField(ref _presetDescriptionDraft, value ?? string.Empty); }
    public string PresetStatusText { get => _presetStatusText; private set => SetField(ref _presetStatusText, value); }
    public string DiagnosticsSummaryText { get => _diagnosticsSummaryText; private set => SetField(ref _diagnosticsSummaryText, value); }
    public bool IsRunningProbes { get => _isRunningProbes; private set => SetField(ref _isRunningProbes, value); }
    public string LlmTestStatusText { get => _llmTestStatusText; private set => SetField(ref _llmTestStatusText, value); }
    public string OpenAiCompatVoicesStatusText => _settings.OpenAiCompatVoicesStatusText;
    public string TestVoiceStatusText => _settings.TestVoiceStatusText;

    public PipelineStatusSnapshot PipelineStatus => _mainViewModel.PipelineStatus;
    public PipelineCardStatus InputCard => PipelineStatus.Input;
    public PipelineCardStatus TranslatorCard => PipelineStatus.Translator;
    public PipelineCardStatus DubTtsCard => PipelineStatus.DubTts;
    public PipelineCardStatus StudioAddonsCard => PipelineStatus.StudioAddons;
    public PipelineCardStatus AudioMixCard => PipelineStatus.AudioMix;
    public static string HealthColor(PipelineCardHealth health) => health switch { PipelineCardHealth.Ok => "#FF22C55E", PipelineCardHealth.Fallback => "#FFF59E0B", PipelineCardHealth.Error => "#FFEF4444", _ => "#FF64748B" };
    public string InputHealthColor => HealthColor(InputCard.Health);
    public string TranslatorHealthColor => HealthColor(TranslatorCard.Health);
    public string DubTtsHealthColor => HealthColor(DubTtsCard.Health);
    public string StudioAddonsHealthColor => HealthColor(StudioAddonsCard.Health);
    public string AudioMixHealthColor => HealthColor(AudioMixCard.Health);

    public ICommand DownloadModelCommand { get; }
    public ICommand DownloadOcrModelCommand { get; }
    public ICommand CancelDownloadCommand { get; }
    public ICommand TestLlmCommand { get; }
    public ICommand TestVoiceCommand { get; }
    public ICommand RefreshOpenAiCompatVoicesCommand { get; }
    public ICommand ToggleLiveTranslationCommand { get; }
    public ICommand ToggleLiveDubbingCommand { get; }
    public ICommand DubToViCommand { get; }
    public ICommand PreprocessFullVideoCommand { get; }
    public ICommand PreDubNextFiveMinutesCommand { get; }
    public ICommand CancelPreprocessCommand { get; }
    public ICommand ExportDubCommand { get; }
    public ICommand ApplySelectedPresetCommand { get; }
    public ICommand SaveNewPresetCommand { get; }
    public ICommand UpdateSelectedPresetCommand { get; }
    public ICommand RenameSelectedPresetCommand { get; }
    public ICommand DuplicateSelectedPresetCommand { get; }
    public ICommand DeleteSelectedPresetCommand { get; }
    public ICommand RestoreDefaultPresetsCommand { get; }
    public ICommand ResetTabDefaultsCommand { get; }
    public ICommand RunProbesCommand { get; }
    public ICommand CopyDiagnosticsCommand { get; }
    public ICommand ClearLogCommand { get; }
    public ICommand ResetSubVerticalPositionCommand { get; }

    public bool IsLiveTranslationEnabled => _mainViewModel.IsLiveTranslationEnabled;
    public bool IsLiveDubbingEnabled => _mainViewModel.IsLiveDubbingEnabled;
    public bool IsPreprocessingDub => _mainViewModel.IsPreprocessingDub;
    public double DubPreprocessProgressPercent => _mainViewModel.DubPreprocessProgressPercent;
    public string DubPreprocessStatusText => _mainViewModel.DubPreprocessStatusText;
    public string DubReadinessSummaryText => _mainViewModel.DubReadinessSummaryText;
    public bool IsDownloading => _settings.IsDownloading;
    public double DownloadProgress => _settings.DownloadProgress;
    public string DownloadStatusText => _settings.DownloadStatusText;
    public string VadStatusText => _settings.VadStatusText;
    public string OcrStatusText => _settings.OcrStatusText;
    public IReadOnlyList<TranslationInputMode> InputModes => _settings.InputModes;
    public IReadOnlyList<LanguageOption> SourceLanguages => _settings.SourceLanguages;
    public IReadOnlyList<LanguageOption> TargetLanguages => _settings.TargetLanguages;
    public ObservableCollection<TranslationModelItemViewModel> TranslationModels => _settings.TranslationModels;
    public IReadOnlyList<SecondaryTranslationBackend> SecondaryBackends => _settings.SecondaryBackends;
    public IReadOnlyList<TranslationPivotMode> PivotModes => _settings.PivotModes;
    public IReadOnlyList<string> DubbingOutputModes => _settings.DubbingOutputModes;
    public IReadOnlyList<string> DubbingBackends => _settings.DubbingBackends;
    public IReadOnlyList<string> DubbingAudioProfiles => _settings.DubbingAudioProfiles;
    public ObservableCollection<VoiceInfo> DubbingVoices => _settings.DubbingVoices;
    public IReadOnlyList<string> SubtitleFontSuggestions => _settings.SubtitleFontSuggestions;
    public IReadOnlyList<string> SubtitleColorPresets => _settings.SubtitleColorPresets;

    public TranslationInputMode TranslationInputMode { get => _settings.TranslationInputMode; set => _settings.TranslationInputMode = value; }
    public string TranslationSourceLanguage { get => _settings.TranslationSourceLanguage; set => _settings.TranslationSourceLanguage = value; }
    public string TranslationTargetLanguage { get => _settings.TranslationTargetLanguage; set => _settings.TranslationTargetLanguage = value; }
    public string TranslationModel { get => _settings.SelectedModelOption?.FileName ?? string.Empty; set => _settings.SelectedModelOption = _settings.TranslationModels.FirstOrDefault(x => string.Equals(x.FileName, value, StringComparison.OrdinalIgnoreCase)); }
    public bool TranslationUseVulkan { get => _settings.TranslationUseVulkan; set => _settings.TranslationUseVulkan = value; }
    public int TranslationLookaheadSeconds { get => _settings.TranslationLookaheadSeconds; set => _settings.TranslationLookaheadSeconds = value; }
    public bool TranslationSpeechFilter { get => _settings.TranslationSpeechFilter; set => _settings.TranslationSpeechFilter = value; }
    public bool TranslationEnhancedAudio { get => _settings.TranslationEnhancedAudio; set => _settings.TranslationEnhancedAudio = value; }
    public bool TranslationKeepEnabledAcrossVideos { get => _settings.TranslationKeepEnabledAcrossVideos; set => _settings.TranslationKeepEnabledAcrossVideos = value; }
    public SecondaryTranslationBackend TranslationSecondaryBackend { get => _settings.TranslationSecondaryBackend; set => _settings.TranslationSecondaryBackend = value; }
    public TranslationPivotMode TranslationPivotMode { get => _settings.TranslationPivotMode; set => _settings.TranslationPivotMode = value; }
    public string TranslationLlmEndpoint { get => _settings.TranslationLlmEndpoint; set => _settings.TranslationLlmEndpoint = value; }
    public string TranslationLlmModel { get => _settings.TranslationLlmModel; set => _settings.TranslationLlmModel = value; }
    public string TranslationLlmKey { get => _settings.TranslationLlmKey; set => _settings.TranslationLlmKey = value; }
    public string LlmKeyPoolSummary => _settings.LlmKeyPoolSummary;
    public string TranslationGlossaryPrompt { get => _settings.TranslationGlossaryPrompt; set => _settings.TranslationGlossaryPrompt = value; }
    public bool DubbingPreprocessCinemaRewrite { get => _settings.DubbingPreprocessCinemaRewrite; set => _settings.DubbingPreprocessCinemaRewrite = value; }
    public bool DubbingAutoExtractGlossary { get => _settings.DubbingAutoExtractGlossary; set => _settings.DubbingAutoExtractGlossary = value; }
    public bool DubbingEnabled { get => _settings.DubbingEnabled; set => _settings.DubbingEnabled = value; }
    public string DubbingOutputMode { get => _settings.DubbingOutputMode; set => _settings.DubbingOutputMode = value; }
    public string DubbingBackend { get => _settings.DubbingBackend; set => _settings.DubbingBackend = value; }
    public string DubbingBackendHintText => DubbingBackend switch
    {
        "VoxCpm2Local" => "Local Vulkan GGUF. Pre-process recommended; not live playback.",
        "ChatterboxLocal" when string.Equals(TranslationTargetLanguage, "vi", StringComparison.OrdinalIgnoreCase) => "ChatterboxLocal does not support Vietnamese (vi). Choose EdgeWs, GeminiTts, or VieNeuLocal.",
        _ => _settings.DubbingBackendHintText
    };
    public string DubbingVoiceId { get => _settings.DubbingVoiceId; set => _settings.DubbingVoiceId = value; }
    public int DubbingDuckLevelPercent { get => _settings.DubbingDuckLevelPercent; set => _settings.DubbingDuckLevelPercent = value; }
    public int DubbingVolumePercent { get => _settings.DubbingVolumePercent; set => _settings.DubbingVolumePercent = value; }
    public string DubbingAudioProfile { get => _settings.DubbingAudioProfile; set => _settings.DubbingAudioProfile = value; }
    public double DubbingMaxSpeed { get => _settings.DubbingMaxSpeed; set => _settings.DubbingMaxSpeed = value; }
    public string DubbingRefAudioPath { get => _settings.DubbingRefAudioPath; set => _settings.DubbingRefAudioPath = value; }
    public string DubbingStylePrompt { get => _settings.DubbingStylePrompt; set => _settings.DubbingStylePrompt = value; }
    public bool DubbingEnableVocalSeparation { get => _settings.DubbingEnableVocalSeparation; set => _settings.DubbingEnableVocalSeparation = value; }
    public string DubbingVocalSeparatorPath { get => _settings.DubbingVocalSeparatorPath; set => _settings.DubbingVocalSeparatorPath = value; }
    public bool DubbingUseSeparatedBgmInPlayer { get => _configService.GetSnapshot().DubbingUseSeparatedBgmInPlayer; set => _configService.Update(c => c.DubbingUseSeparatedBgmInPlayer = value); }
    public bool DubbingEnableSpeakerDiarization { get => _settings.DubbingEnableSpeakerDiarization; set => _settings.DubbingEnableSpeakerDiarization = value; }
    public bool DubbingEnablePerSpeakerCloning { get => _settings.DubbingEnablePerSpeakerCloning; set => _settings.DubbingEnablePerSpeakerCloning = value; }
    public string DubbingOpenAiCompatEndpoint { get => _settings.DubbingOpenAiCompatEndpoint; set => _settings.DubbingOpenAiCompatEndpoint = value; }
    public string DubbingOpenAiCompatModel { get => _settings.DubbingOpenAiCompatModel; set => _settings.DubbingOpenAiCompatModel = value; }
    public string DubbingOpenAiCompatApiKey { get => _settings.DubbingOpenAiCompatApiKey; set => _settings.DubbingOpenAiCompatApiKey = value; }
    public int SubFontSize { get => _settings.SubFontSize; set => _settings.SubFontSize = value; }
    public string SubFontName { get => _settings.SubFontName; set => _settings.SubFontName = value; }
    public string SubColor { get => _settings.SubColor; set => _settings.SubColor = value; }
    public int SubMarginVertical { get => _settings.SubMarginVertical; set => _settings.SubMarginVertical = value; }
    public int SubVerticalPositionPercent { get => _settings.SubVerticalPositionPercent; set => _settings.SubVerticalPositionPercent = value; }
    public string SubVerticalPositionLabel => SubVerticalPositionPercent == 0 ? "Auto" : $"{SubVerticalPositionPercent}%";
    public bool SubPositionTop { get => _settings.SubPositionTop; set => _settings.SubPositionTop = value; }
    public bool SubBackgroundBox { get => _settings.SubBackgroundBox; set => _settings.SubBackgroundBox = value; }
    public bool TranslationShowBilingualOverlay { get => _settings.TranslationShowBilingualOverlay; set => _settings.TranslationShowBilingualOverlay = value; }
    public int TranslationTimingOffsetMs { get => _settings.TranslationTimingOffsetMs; set => _settings.TranslationTimingOffsetMs = value; }

    private void OnConfigChanged(object? sender, AppConfig snapshot) { if (!_isUpdatingFromConfig) ApplySnapshot(snapshot); RefreshPresets(); }
    private void ApplySnapshot(AppConfig snapshot)
    {
        _isUpdatingFromConfig = true;
        try { _settings.RefreshModelStatuses(); }
        finally { _isUpdatingFromConfig = false; }
        foreach (var name in new[] { nameof(DubbingBackendHintText), nameof(LlmKeyPoolSummary), nameof(SubVerticalPositionLabel), nameof(OpenAiCompatVoicesStatusText), nameof(TestVoiceStatusText), nameof(DubbingUseSeparatedBgmInPlayer) }) OnPropertyChanged(name);
    }
    private void OnMainPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.PipelineStatus) or nameof(MainViewModel.IsLiveTranslationEnabled) or nameof(MainViewModel.IsLiveDubbingEnabled) or nameof(MainViewModel.IsPreprocessingDub) or nameof(MainViewModel.DubPreprocessProgressPercent) or nameof(MainViewModel.DubPreprocessStatusText) or nameof(MainViewModel.DubReadinessSummaryText))
        {
            OnPropertyChanged(e.PropertyName == nameof(MainViewModel.PipelineStatus) ? null : e.PropertyName);
            OnPropertyChanged(nameof(PipelineStatus)); OnPropertyChanged(nameof(InputCard)); OnPropertyChanged(nameof(TranslatorCard)); OnPropertyChanged(nameof(DubTtsCard)); OnPropertyChanged(nameof(StudioAddonsCard)); OnPropertyChanged(nameof(AudioMixCard));
        }
    }
    private void OnPipelineLogChanged() => RefreshLogEntries();
    private void RefreshLogEntries() { LogEntries.Clear(); foreach (var entry in _mainViewModel.PipelineLog.GetSnapshot()) LogEntries.Add(entry); }
    private void RefreshPresets()
    {
        var snapshot = _configService.GetSnapshot(); var selectedId = SelectedPreset?.Id;
        Presets.Clear(); foreach (var preset in snapshot.SubDubPresets) Presets.Add(preset);
        SelectedPreset = Presets.FirstOrDefault(x => x.Id == selectedId) ?? Presets.FirstOrDefault();
    }
    private static string NewId(string name) => (name.Trim().ToLowerInvariant().Replace(' ', '-').Replace("--", "-")) + "-" + Guid.NewGuid().ToString("N")[..6];
    private void ApplySelectedPreset() { if (SelectedPreset is null) return; _configService.Update(c => SubDubPresetCatalog.ApplyToConfig(SelectedPreset, c)); _mainViewModel.RecordStudioEvent("Preset", "Info", $"Applied preset '{SelectedPreset.Name}'."); PresetStatusText = $"Applied {SelectedPreset.Name}"; }
    private void SaveNewPreset() { string name = string.IsNullOrWhiteSpace(PresetNameDraft) ? "Custom Preset" : PresetNameDraft.Trim(); var p = SubDubPresetCatalog.CaptureFromConfig(_configService.GetSnapshot(), NewId(name), name, PresetDescriptionDraft); _configService.Update(c => c.SubDubPresets.Add(p.Clone())); RefreshPresets(); SelectedPreset = Presets.First(x => x.Id == p.Id); PresetStatusText = $"Saved {name}"; }
    private void UpdateSelectedPreset() { if (SelectedPreset is null) return; var id = SelectedPreset.Id; var updated = SubDubPresetCatalog.CaptureFromConfig(_configService.GetSnapshot(), id, SelectedPreset.Name, SelectedPreset.Description); _configService.Update(c => { var i = c.SubDubPresets.FindIndex(x => x.Id == id); if (i >= 0) c.SubDubPresets[i] = updated; }); RefreshPresets(); PresetStatusText = "Preset updated"; }
    private void RenameSelectedPreset() { if (SelectedPreset is null) return; var id = SelectedPreset.Id; var name = string.IsNullOrWhiteSpace(PresetNameDraft) ? SelectedPreset.Name : PresetNameDraft.Trim(); _configService.Update(c => { var p = c.SubDubPresets.FirstOrDefault(x => x.Id == id); if (p is not null) { p.Name = name; p.Description = PresetDescriptionDraft.Trim(); } }); RefreshPresets(); PresetStatusText = "Preset renamed"; }
    private void DuplicateSelectedPreset() { if (SelectedPreset is null) return; var copy = SelectedPreset.Clone(); copy.Id = NewId(copy.Name + "-copy"); copy.Name += " Copy"; _configService.Update(c => c.SubDubPresets.Add(copy)); RefreshPresets(); SelectedPreset = Presets.First(x => x.Id == copy.Id); PresetStatusText = "Preset duplicated"; }
    private void DeleteSelectedPreset() { if (SelectedPreset is null) return; var id = SelectedPreset.Id; _configService.Update(c => c.SubDubPresets.RemoveAll(x => x.Id == id)); RefreshPresets(); PresetStatusText = "Preset deleted"; }
    private void RestoreDefaultPresets() { _configService.Update(c => c.SubDubPresets = SubDubPresetCatalog.CreateDefaultPresets().Select(x => x.Clone()).ToList()); RefreshPresets(); PresetStatusText = "Default presets restored"; }

    private void ResetTabDefaults(string tab)
    {
        var d = new AppConfig();
        _configService.Update(c => {
            if (tab.Equals("Input", StringComparison.OrdinalIgnoreCase)) { c.TranslationInputMode = d.TranslationInputMode; c.TranslationSourceLanguage = d.TranslationSourceLanguage; c.TranslationModel = d.TranslationModel; c.TranslationUseVulkan = d.TranslationUseVulkan; c.TranslationLookaheadSeconds = d.TranslationLookaheadSeconds; c.TranslationSpeechFilter = d.TranslationSpeechFilter; c.TranslationEnhancedAudio = d.TranslationEnhancedAudio; c.TranslationKeepEnabledAcrossVideos = d.TranslationKeepEnabledAcrossVideos; }
            else if (tab.Equals("Translation", StringComparison.OrdinalIgnoreCase)) { c.TranslationSecondaryBackend = d.TranslationSecondaryBackend; c.TranslationPivotMode = d.TranslationPivotMode; c.TranslationLlmEndpoint = d.TranslationLlmEndpoint; c.TranslationLlmModel = d.TranslationLlmModel; c.TranslationGlossaryPrompt = d.TranslationGlossaryPrompt; c.DubbingPreprocessCinemaRewrite = d.DubbingPreprocessCinemaRewrite; c.DubbingAutoExtractGlossary = d.DubbingAutoExtractGlossary; }
            else if (tab.Equals("Dubbing", StringComparison.OrdinalIgnoreCase)) { c.DubbingEnabled = d.DubbingEnabled; c.DubbingOutputMode = d.DubbingOutputMode; c.DubbingBackend = d.DubbingBackend; c.DubbingVoiceId = d.DubbingVoiceId; c.DubbingDuckLevelPercent = d.DubbingDuckLevelPercent; c.DubbingVolumePercent = d.DubbingVolumePercent; c.DubbingAudioProfile = d.DubbingAudioProfile; c.DubbingMaxSpeed = d.DubbingMaxSpeed; c.DubbingRefAudioPath = d.DubbingRefAudioPath; c.DubbingStylePrompt = d.DubbingStylePrompt; c.DubbingEnableVocalSeparation = d.DubbingEnableVocalSeparation; c.DubbingVocalSeparatorPath = d.DubbingVocalSeparatorPath; c.DubbingUseSeparatedBgmInPlayer = d.DubbingUseSeparatedBgmInPlayer; c.DubbingEnableSpeakerDiarization = d.DubbingEnableSpeakerDiarization; c.DubbingEnablePerSpeakerCloning = d.DubbingEnablePerSpeakerCloning; c.DubbingOpenAiCompatEndpoint = d.DubbingOpenAiCompatEndpoint; c.DubbingOpenAiCompatModel = d.DubbingOpenAiCompatModel; }
            else if (tab.Equals("Subtitle", StringComparison.OrdinalIgnoreCase)) { c.SubFontSize = d.SubFontSize; c.SubFontName = d.SubFontName; c.SubColor = d.SubColor; c.SubMarginVertical = d.SubMarginVertical; c.SubVerticalPositionPercent = d.SubVerticalPositionPercent; c.SubPositionTop = d.SubPositionTop; c.SubBackgroundBox = d.SubBackgroundBox; c.TranslationShowBilingualOverlay = d.TranslationShowBilingualOverlay; c.TranslationTimingOffsetMs = d.TranslationTimingOffsetMs; }
        });
    }

    private async Task TestLlmAsync()
    {
        if (_testLlmFunc is null) { LlmTestStatusText = "No LLM test function configured."; return; }
        _llmCts?.Cancel(); _llmCts = new CancellationTokenSource(TimeSpan.FromSeconds(15)); LlmTestStatusText = "Testing LLM endpoint...";
        try { var c = _configService.GetSnapshot(); var result = await _testLlmFunc(c.TranslationLlmEndpoint, c.TranslationLlmModel, c.TranslationLlmKey, c.TranslationTargetLanguage, _llmCts.Token); LlmTestStatusText = result; } catch (Exception ex) { LlmTestStatusText = $"LLM test failed: {ex.Message}"; }
    }
    private async Task RunProbesAsync()
    {
        _probeCts?.Cancel(); _probeCts = new CancellationTokenSource(); IsRunningProbes = true;
        try { _lastReport = await _probeService.RunAllProbesAsync(_configService.GetSnapshot(), _probeCts.Token); ProbeItems.Clear(); foreach (var item in _lastReport.Items) ProbeItems.Add(item); DiagnosticsSummaryText = $"{ProbeItems.Count} checks • {_lastReport.FreeRamGb:0.00} GB free RAM / {_lastReport.TotalRamGb:0.00} GB total"; }
        catch (OperationCanceledException) { DiagnosticsSummaryText = "Probes cancelled."; } catch (Exception ex) { DiagnosticsSummaryText = $"Probe error: {ex.Message}"; } finally { IsRunningProbes = false; }
    }
    private void CopyDiagnostics()
    {
        var report = _lastReport?.FormatAsText() ?? DiagnosticsSummaryText; var text = report + Environment.NewLine + _mainViewModel.PipelineLog.FormatAsText();
        if (_clipboardCallback is not null) _clipboardCallback(text); else if (Application.Current?.Dispatcher?.CheckAccess() == true) Clipboard.SetText(text);
    }
    public void DisposePreviewPlayer() => _settings.DisposePreviewPlayer();
    public void Dispose()
    {
        if (_disposed) return; _disposed = true; _configService.ConfigChanged -= OnConfigChanged; _mainViewModel.PropertyChanged -= OnMainPropertyChanged; _mainViewModel.PipelineLog.Changed -= OnPipelineLogChanged; _probeCts?.Cancel(); _probeCts?.Dispose(); _llmCts?.Cancel(); _llmCts?.Dispose(); DisposePreviewPlayer(); _settings.Dispose();
    }
}
