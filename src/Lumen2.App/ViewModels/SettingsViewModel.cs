using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows.Input;
using Lumen2.App.Helpers;
using Lumen2.Core.Models;
using Lumen2.Services;
using Lumen2.Translation;
using Lumen2.Playback;
using Microsoft.Win32;

namespace Lumen2.App.ViewModels;

/// <summary>Represents one Numpad quick-move favorite folder slot (1 through 9).</summary>
public sealed class FavoriteSlotViewModel : ViewModelBase
{
    private string _folderPath;
    private readonly Action<int, string> _onPathChanged;

    /// <summary>Creates a favorite slot ViewModel for 1-based <paramref name="slotNumber"/>.</summary>
    public FavoriteSlotViewModel(int slotNumber, string? folderPath, Action<int, string> onPathChanged)
    {
        if (slotNumber is < 1 or > AppConfig.FavoriteSlotCount)
        {
            throw new ArgumentOutOfRangeException(nameof(slotNumber));
        }

        ArgumentNullException.ThrowIfNull(onPathChanged);
        SlotNumber = slotNumber;
        _folderPath = folderPath ?? string.Empty;
        _onPathChanged = onPathChanged;
    }

    /// <summary>1-based hotkey slot number (1..9).</summary>
    public int SlotNumber { get; }

    /// <summary>Display label rendered in Settings ("Numpad 1:" .. "Numpad 9:").</summary>
    public string DisplayLabel => string.Create(CultureInfo.InvariantCulture, $"Numpad {SlotNumber}:");

    /// <summary>Target folder path assigned to this slot.</summary>
    public string FolderPath
    {
        get => _folderPath;
        set
        {
            var normalized = value ?? string.Empty;
            if (SetField(ref _folderPath, normalized))
            {
                _onPathChanged(SlotNumber, normalized);
            }
        }
    }
}

/// <summary>Display item for a Whisper translation model in Settings.</summary>
public sealed class TranslationModelItemViewModel : ViewModelBase
{
    private bool _isInstalled;

    /// <summary>Initializes a model catalog entry.</summary>
    public TranslationModelItemViewModel(TranslationModelStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        FileName = status.Option.FileName;
        DisplayName = status.Option.DisplayName;
        SizeMegabytes = Math.Round(status.Option.ApproximateSizeBytes / 1_048_576.0, 0);
        _isInstalled = status.IsInstalled;
    }

    /// <summary>GGML model file name.</summary>
    public string FileName { get; }

    /// <summary>Human-readable model description.</summary>
    public string DisplayName { get; }

    /// <summary>Approximate download size in megabytes.</summary>
    public double SizeMegabytes { get; }

    /// <summary>True when model binary exists on disk.</summary>
    public bool IsInstalled
    {
        get => _isInstalled;
        set
        {
            if (SetField(ref _isInstalled, value))
            {
                OnPropertyChanged(nameof(StatusBadge));
            }
        }
    }

    /// <summary>Status badge shown beside model title.</summary>
    public string StatusBadge => IsInstalled
        ? string.Create(CultureInfo.InvariantCulture, $"Installed ({SizeMegabytes:0} MB)")
        : string.Create(CultureInfo.InvariantCulture, $"Not installed (~{SizeMegabytes:0} MB)");
}

/// <summary>Settings dialog ViewModel bound directly to the shared <see cref="ConfigService"/> singleton.</summary>
public sealed class SettingsViewModel : ViewModelBase, IDisposable
{
    private readonly ConfigService _configService;
    private readonly WhisperModelManager _modelManager;
    private readonly OcrModelManager _ocrModelManager;
    private readonly Func<string?, string?> _folderPicker;
    private readonly Action<Action>? _uiDispatch;
    private readonly Func<AssociationStatusSummary> _getAssociationStatus;
    private readonly Func<AssociationStatusSummary> _registerDefaultApps;
    private readonly Func<string, string, string?, string, CancellationToken, Task<string>> _testLlmFunc;
    private readonly Func<PipelineStatusSnapshot>? _pipelineStatusProvider;
    private readonly Action? _openStudioAction;
    private CancellationTokenSource? _downloadCts;
    private CancellationTokenSource? _llmTestCts;
    private DubAudioPlayer? _previewPlayer;
    private bool _isUpdatingFromConfig;
    private bool _disposed;

    private int _seekSeconds;
    private int _volumeStep;
    private bool _confirmBeforeMove;
    private int _thumbnailCacheMaxMb;
    private string _selectedGpuAdapter = "Auto";
    private PerformanceProfile _selectedProfile = PerformanceProfile.Balanced;
    private string _selectedTranslationModel = "ggml-medium-q5_0.bin";
    private bool _translationUseVulkan = true;
    private int _subFontSize;
    private string _subFontName = string.Empty;
    private string _subColor = string.Empty;
    private bool _subPositionTop;
    private bool _subBackgroundBox;
    private int _subMarginVertical;
    private int _subVerticalPositionPercent;
    private int _translationLookaheadSeconds = 20;
    private bool _translationKeepEnabledAcrossVideos;
    private bool _translationSpeechFilter = true;
    private bool _translationEnhancedAudio;
    private int _translationTimingOffsetMs;
    private string _translationGlossaryPrompt = string.Empty;
    private bool _translationShowBilingualOverlay;
    private TranslationInputMode _translationInputMode = TranslationInputMode.SpeechWhisper;
    private string _translationSourceLanguage = TranslationLanguages.DefaultSourceCode;
    private string _translationTargetLanguage = TranslationLanguages.DefaultTargetCode;
    private SecondaryTranslationBackend _translationSecondaryBackend = SecondaryTranslationBackend.Auto;
    private TranslationPivotMode _translationPivotMode = TranslationPivotMode.SmartNativeFirst;
    private string _translationLlmEndpoint = string.Empty;
    private string _translationLlmModel = string.Empty;
    private string _translationLlmKey = string.Empty;
    private bool _dialogueNormalize;
    private bool _dubbingEnabled;
    private string _dubbingOutputMode = "DubbingAndSubtitles";
    private string _dubbingBackend = "EdgeWs";
    private string _dubbingVoiceId = string.Empty;
    private int _dubbingDuckLevelPercent = 15;
    private int _dubbingVolumePercent = 100;
    private string _dubbingAudioProfile = "CinemaBroadcast";
    private double _dubbingMaxSpeed = 1.35;
    private string _dubbingRefAudioPath = string.Empty;
    private string _dubbingStylePrompt = string.Empty;
    private bool _dubbingEnableVocalSeparation = true;
    private string _dubbingVocalSeparatorPath = string.Empty;
    private bool _dubbingEnableSpeakerDiarization = true;
    private bool _dubbingEnablePerSpeakerCloning;
    private bool _dubbingPreprocessCinemaRewrite = true;
    private bool _dubbingAutoExtractGlossary = true;
    private string _dubbingOpenAiCompatEndpoint = OpenAiCompatTtsProvider.DefaultEndpoint;
    private string _dubbingOpenAiCompatModel = OpenAiCompatTtsProvider.DefaultModel;
    private string _dubbingOpenAiCompatApiKey = string.Empty;
    private string _openAiCompatVoicesStatusText = string.Empty;
    private string _testVoiceStatusText = string.Empty;
    private bool _isDownloading;
    private double _downloadProgress;
    private string _downloadStatusText = string.Empty;
    private bool _isTestingLlm;
    private string _llmTestStatusText = string.Empty;
    private bool _isVadInstalled;
    private bool _isOcrInstalled;
    private string _defaultAppStatusText = string.Empty;

    /// <summary>Tracks the most recent asynchronous model download operation for deterministic UI testing.</summary>
    internal Task? ActiveDownloadTask { get; private set; }

    /// <summary>Tracks the most recent asynchronous LLM probe for deterministic UI testing.</summary>
    internal Task? ActiveLlmTestTask { get; private set; }

    /// <summary>Creates a settings ViewModel wired to shared configuration and Whisper/OCR model management.</summary>
    public SettingsViewModel(
        ConfigService configService,
        WhisperModelManager modelManager,
        GpuService? gpuService = null,
        Func<string?, string?>? folderPicker = null,
        Action<Action>? uiDispatch = null,
        Func<AssociationStatusSummary>? getAssociationStatus = null,
        Func<AssociationStatusSummary>? registerDefaultApps = null,
        OcrModelManager? ocrModelManager = null,
        Func<string, string, string?, string, CancellationToken, Task<string>>? testLlmFunc = null,
        Func<PipelineStatusSnapshot>? pipelineStatusProvider = null,
        Action? openStudioAction = null)
    {
        ArgumentNullException.ThrowIfNull(configService);
        ArgumentNullException.ThrowIfNull(modelManager);

        _configService = configService;
        _modelManager = modelManager;
        _ocrModelManager = ocrModelManager ?? new OcrModelManager();
        _folderPicker = folderPicker ?? DefaultPickFolder;
        _uiDispatch = uiDispatch;
        _getAssociationStatus = getAssociationStatus ?? FileAssociationHelper.GetAssociationStatus;
        _registerDefaultApps = registerDefaultApps ?? (() => FileAssociationHelper.RegisterAndOpenDefaultApps());
        _testLlmFunc = testLlmFunc ?? DefaultTestLlmAsync;
        _pipelineStatusProvider = pipelineStatusProvider;
        _openStudioAction = openStudioAction;

        GpuAdapters.Add("Auto");
        if (gpuService is not null)
        {
            foreach (var adapter in gpuService.EnumerateAdapters())
            {
                if (!string.IsNullOrWhiteSpace(adapter.Name) &&
                    !GpuAdapters.Contains(adapter.Name, StringComparer.OrdinalIgnoreCase))
                {
                    GpuAdapters.Add(adapter.Name);
                }
            }
        }

        var snapshot = _configService.GetSnapshot();
        for (var i = 0; i < AppConfig.FavoriteSlotCount; i++)
        {
            var initial = snapshot.FavoriteFolders is not null && i < snapshot.FavoriteFolders.Length
                ? snapshot.FavoriteFolders[i]
                : string.Empty;
            FavoriteSlots.Add(new FavoriteSlotViewModel(i + 1, initial, OnFavoriteSlotPathChanged));
        }

        BrowseFavoriteFolderCommand = new RelayCommand(ExecuteBrowseFavoriteFolder);
        ClearFavoriteFolderCommand = new RelayCommand(ExecuteClearFavoriteFolder);
        DownloadModelCommand = new RelayCommand(ExecuteDownloadModel, () => !IsDownloading);
        DownloadOcrModelCommand = new RelayCommand(ExecuteDownloadOcrModel, () => !IsDownloading);
        CancelDownloadCommand = new RelayCommand(ExecuteCancelDownload, () => IsDownloading);
        TestLlmCommand = new RelayCommand(ExecuteTestLlm, () => !IsTestingLlm);
        TestVoiceCommand = new RelayCommand(() => _ = ExecuteTestVoiceAsync());
        RefreshOpenAiCompatVoicesCommand = new RelayCommand(() => _ = ExecuteRefreshOpenAiCompatVoicesAsync());
        OpenSubDubStudioCommand = new RelayCommand(() => _openStudioAction?.Invoke());
        ResetSubVerticalPositionCommand = new RelayCommand(() => SubVerticalPositionPercent = 0);
        SetDefaultMediaAppCommand = new RelayCommand(ExecuteSetDefaultMediaApp);
        SaveCommand = new RelayCommand(() =>
        {
            PersistAll();
            CloseRequested?.Invoke();
        });

        _configService.ConfigChanged += OnExternalConfigChanged;
        ApplySnapshot(snapshot);
        RefreshModelStatuses();
        RefreshDefaultAppStatus();
    }

    /// <summary>Raised when the Settings window should close cleanly.</summary>
    public event Action? CloseRequested;

    /// <summary>Nine Numpad quick-move favorite slots ("Numpad 1:" .. "Numpad 9:").</summary>
    public ObservableCollection<FavoriteSlotViewModel> FavoriteSlots { get; } = [];

    /// <summary>Available GPU adapter names ("Auto" plus detected adapters).</summary>
    public ObservableCollection<string> GpuAdapters { get; } = [];

    /// <summary>Available performance profiles.</summary>
    public IReadOnlyList<PerformanceProfile> PerformanceProfiles { get; } = Enum.GetValues<PerformanceProfile>();

    /// <summary>Suggested subtitle font families (user can also enter any installed font name).</summary>
    public IReadOnlyList<string> SubtitleFontSuggestions { get; } =
        [string.Empty, "Segoe UI", "Microsoft YaHei UI", "Yu Gothic UI", "Malgun Gothic", "Leelawadee UI", "Arial", "Noto Sans"];

    /// <summary>Common subtitle color hex presets (#AARRGGBB).</summary>
    public IReadOnlyList<string> SubtitleColorPresets { get; } =
        [string.Empty, "#FFFFFFFF", "#FFFFFF00", "#FF00FFFF", "#FF7CFC00"];

    /// <summary>Whisper translation model catalog with installed status.</summary>
    public ObservableCollection<TranslationModelItemViewModel> TranslationModels { get; } = [];

    /// <summary>Opens a folder picker for the specified 1-based favorite slot (boxed int or string).</summary>
    public ICommand BrowseFavoriteFolderCommand { get; }

    /// <summary>Clears the specified 1-based favorite slot (boxed int or string).</summary>
    public ICommand ClearFavoriteFolderCommand { get; }

    /// <summary>Downloads the selected Whisper model and Silero VAD weights if absent.</summary>
    public ICommand DownloadModelCommand { get; }

    /// <summary>Downloads PP-OCR ONNX models required for Burned-In Subtitle OCR mode.</summary>
    public ICommand DownloadOcrModelCommand { get; }

    /// <summary>Cancels an in-flight model download.</summary>
    public ICommand CancelDownloadCommand { get; }

    /// <summary>Sends a lightweight test translation request to the configured LLM endpoint.</summary>
    public ICommand TestLlmCommand { get; }
    public ICommand TestVoiceCommand { get; }
    public ICommand RefreshOpenAiCompatVoicesCommand { get; }

    public IReadOnlyList<string> DubbingOutputModes { get; } = ["DubbingAndSubtitles", "DubbingOnly", "SubtitlesOnly"];
    public IReadOnlyList<string> DubbingBackends { get; } = ["EdgeWs", "VoxCpm2Local", "VieNeuLocal", "ChatterboxLocal", "GeminiTts", "OpenAiCompat"];
    public IReadOnlyList<string> DubbingAudioProfiles { get; } = ["CinemaBroadcast", "CleanLoud", "Raw"];
    public ObservableCollection<VoiceInfo> DubbingVoices { get; } = [];

    public bool DubbingEnabled { get => _dubbingEnabled; set { if (SetField(ref _dubbingEnabled, value) && !_isUpdatingFromConfig) _configService.Update(c => c.DubbingEnabled = value); } }
    public string DubbingOutputMode { get => _dubbingOutputMode; set { if (SetField(ref _dubbingOutputMode, value) && !_isUpdatingFromConfig) _configService.Update(c => c.DubbingOutputMode = value); } }
    public string DubbingBackend { get => _dubbingBackend; set { if (SetField(ref _dubbingBackend, value)) { RefreshDubbingVoices(); OnPropertyChanged(nameof(DubbingBackendHintText)); if (!_isUpdatingFromConfig) _configService.Update(c => c.DubbingBackend = value); } } }
    public string DubbingVoiceId { get => _dubbingVoiceId; set { if (SetField(ref _dubbingVoiceId, value ?? string.Empty) && !_isUpdatingFromConfig) _configService.Update(c => c.DubbingVoiceId = _dubbingVoiceId); } }
    public int DubbingDuckLevelPercent { get => _dubbingDuckLevelPercent; set { var v = Math.Clamp(value, 0, 100); if (SetField(ref _dubbingDuckLevelPercent, v) && !_isUpdatingFromConfig) _configService.Update(c => c.DubbingDuckLevelPercent = v); } }
    public int DubbingVolumePercent { get => _dubbingVolumePercent; set { var v = Math.Clamp(value, 0, 200); if (SetField(ref _dubbingVolumePercent, v) && !_isUpdatingFromConfig) _configService.Update(c => c.DubbingVolumePercent = v); } }
    public string DubbingAudioProfile { get => _dubbingAudioProfile; set { var v = value is "CinemaBroadcast" or "CleanLoud" or "Raw" ? value : "CinemaBroadcast"; if (SetField(ref _dubbingAudioProfile, v) && !_isUpdatingFromConfig) _configService.Update(c => c.DubbingAudioProfile = v); } }
    public double DubbingMaxSpeed { get => _dubbingMaxSpeed; set { var v = double.IsFinite(value) ? Math.Clamp(value, 1.0, 2.0) : 1.35; if (SetField(ref _dubbingMaxSpeed, v) && !_isUpdatingFromConfig) _configService.Update(c => c.DubbingMaxSpeed = v); } }
    public string DubbingRefAudioPath { get => _dubbingRefAudioPath; set { if (SetField(ref _dubbingRefAudioPath, value ?? string.Empty) && !_isUpdatingFromConfig) _configService.Update(c => c.DubbingRefAudioPath = _dubbingRefAudioPath); } }
    public string DubbingStylePrompt { get => _dubbingStylePrompt; set { if (SetField(ref _dubbingStylePrompt, value ?? string.Empty) && !_isUpdatingFromConfig) _configService.Update(c => c.DubbingStylePrompt = _dubbingStylePrompt); } }
    public bool DubbingEnableVocalSeparation { get => _dubbingEnableVocalSeparation; set { if (SetField(ref _dubbingEnableVocalSeparation, value) && !_isUpdatingFromConfig) _configService.Update(c => c.DubbingEnableVocalSeparation = value); } }
    public string DubbingVocalSeparatorPath { get => _dubbingVocalSeparatorPath; set { if (SetField(ref _dubbingVocalSeparatorPath, value ?? string.Empty) && !_isUpdatingFromConfig) _configService.Update(c => c.DubbingVocalSeparatorPath = _dubbingVocalSeparatorPath); } }
    public bool DubbingEnableSpeakerDiarization { get => _dubbingEnableSpeakerDiarization; set { if (SetField(ref _dubbingEnableSpeakerDiarization, value) && !_isUpdatingFromConfig) _configService.Update(c => c.DubbingEnableSpeakerDiarization = value); } }
    public bool DubbingEnablePerSpeakerCloning { get => _dubbingEnablePerSpeakerCloning; set { if (SetField(ref _dubbingEnablePerSpeakerCloning, value) && !_isUpdatingFromConfig) _configService.Update(c => c.DubbingEnablePerSpeakerCloning = value); } }
    public bool DubbingPreprocessCinemaRewrite { get => _dubbingPreprocessCinemaRewrite; set { if (SetField(ref _dubbingPreprocessCinemaRewrite, value) && !_isUpdatingFromConfig) _configService.Update(c => c.DubbingPreprocessCinemaRewrite = value); } }
    public bool DubbingAutoExtractGlossary { get => _dubbingAutoExtractGlossary; set { if (SetField(ref _dubbingAutoExtractGlossary, value) && !_isUpdatingFromConfig) _configService.Update(c => c.DubbingAutoExtractGlossary = value); } }
    public string DubbingOpenAiCompatEndpoint { get => _dubbingOpenAiCompatEndpoint; set { if (SetField(ref _dubbingOpenAiCompatEndpoint, value ?? string.Empty) && !_isUpdatingFromConfig) _configService.Update(c => c.DubbingOpenAiCompatEndpoint = _dubbingOpenAiCompatEndpoint); } }
    public string DubbingOpenAiCompatModel { get => _dubbingOpenAiCompatModel; set { if (SetField(ref _dubbingOpenAiCompatModel, value ?? string.Empty) && !_isUpdatingFromConfig) _configService.Update(c => c.DubbingOpenAiCompatModel = _dubbingOpenAiCompatModel); } }
    public string DubbingOpenAiCompatApiKey { get => _dubbingOpenAiCompatApiKey; set { if (SetField(ref _dubbingOpenAiCompatApiKey, value ?? string.Empty) && !_isUpdatingFromConfig) _configService.Update(c => c.DubbingOpenAiCompatApiKey = _dubbingOpenAiCompatApiKey); } }
    public string OpenAiCompatVoicesStatusText { get => _openAiCompatVoicesStatusText; private set => SetField(ref _openAiCompatVoicesStatusText, value); }
    public string TestVoiceStatusText { get => _testVoiceStatusText; private set => SetField(ref _testVoiceStatusText, value); }
    public string DubbingBackendHintText => DubbingBackend switch
    {
        "EdgeWs" => "Fast, reliable neural voice — recommended for live playback.",
        "GeminiTts" => "Expressive studio voice via Gemini API key; auto-falls back to EdgeWs during HTTP 429 cooldown.",
        "VieNeuLocal" => "Local Vietnamese CPU cloning. Best for Pre-process; keep >4 GB free RAM.",
        "VoxCpm2Local" => "Local Vulkan GGUF (~2.5 GB RAM + GPU, reloads per cue). Recommended for Pre-process only, not live playback.",
        "ChatterboxLocal" => !LocalPythonTtsProvider.SupportsLanguage(LocalPythonTtsEngine.Chatterbox, TranslationTargetLanguage)
            ? "ChatterboxLocal does not support Vietnamese (vi). Choose EdgeWs, GeminiTts, or VieNeuLocal."
            : "Local multilingual CPU cloning. Recommended for Pre-process only.",
        "OpenAiCompat" => "Requires a running Voicebox/OpenAI-compatible server (default http://127.0.0.1:17493/v1). Auto-falls back to EdgeWs if unreachable.",
        _ => string.Empty
    };

    public ICommand ResetSubVerticalPositionCommand { get; }

    /// <summary>Registers Lumen2 file associations and opens Windows Default Apps settings when needed.</summary>
    public ICommand SetDefaultMediaAppCommand { get; }

    /// <summary>Saves settings and requests dialog closure.</summary>
    public ICommand SaveCommand { get; }

    /// <summary>Opens the shared non-modal Sub &amp; Dub Studio surface.</summary>
    public ICommand OpenSubDubStudioCommand { get; }

    /// <summary>Compact live summary of the shared Sub &amp; Dub Studio pipeline.</summary>
    public string SubDubSummaryText => _pipelineStatusProvider?.Invoke().CompactSummary ?? "OFF";

    /// <summary>ARGB color for the shared Sub &amp; Dub Studio status indicator.</summary>
    public string SubDubSummaryHealthColorHex => HealthColor(_pipelineStatusProvider?.Invoke().OverallHealth ?? PipelineCardHealth.Off);

    private static string HealthColor(PipelineCardHealth health) => health switch
    {
        PipelineCardHealth.Ok => "#FF22C55E",
        PipelineCardHealth.Fallback => "#FFF59E0B",
        PipelineCardHealth.Error => "#FFEF4444",
        _ => "#FF64748B"
    };

    /// <summary>Human-readable summary of HKCU file association coverage.</summary>
    public string DefaultAppStatusText
    {
        get => _defaultAppStatusText;
        private set => SetField(ref _defaultAppStatusText, value);
    }

    /// <summary>Seek interval in seconds.</summary>
    public int SeekSeconds
    {
        get => _seekSeconds;
        set
        {
            var clamped = Math.Clamp(value, 1, 120);
            if (SetField(ref _seekSeconds, clamped) && !_isUpdatingFromConfig)
            {
                _configService.Update(cfg => cfg.SeekSeconds = clamped);
            }
        }
    }

    /// <summary>Volume increment percentage step.</summary>
    public int VolumeStep
    {
        get => _volumeStep;
        set
        {
            var clamped = Math.Clamp(value, 1, 25);
            if (SetField(ref _volumeStep, clamped) && !_isUpdatingFromConfig)
            {
                _configService.Update(cfg => cfg.VolumeStep = clamped);
            }
        }
    }

    /// <summary>Confirm before moving files via Numpad favorites.</summary>
    public bool ConfirmBeforeMove
    {
        get => _confirmBeforeMove;
        set
        {
            if (SetField(ref _confirmBeforeMove, value) && !_isUpdatingFromConfig)
            {
                _configService.Update(cfg => cfg.ConfirmBeforeMove = value);
            }
        }
    }

    /// <summary>Disk thumbnail cache budget in MB.</summary>
    public int ThumbnailCacheMaxMb
    {
        get => _thumbnailCacheMaxMb;
        set
        {
            var clamped = Math.Clamp(value, 50, 10240);
            if (SetField(ref _thumbnailCacheMaxMb, clamped) && !_isUpdatingFromConfig)
            {
                _configService.Update(cfg => cfg.ThumbnailCacheMaxMB = clamped);
            }
        }
    }

    /// <summary>Selected GPU adapter or "Auto".</summary>
    public string SelectedGpuAdapter
    {
        get => _selectedGpuAdapter;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? "Auto" : value;
            if (SetField(ref _selectedGpuAdapter, normalized) && !_isUpdatingFromConfig)
            {
                _configService.Update(cfg => cfg.GpuAdapter = normalized);
            }
        }
    }

    /// <summary>Selected playback performance profile.</summary>
    public PerformanceProfile SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            if (SetField(ref _selectedProfile, value) && !_isUpdatingFromConfig)
            {
                _configService.Update(cfg => cfg.PlaybackProfile = value);
            }
        }
    }

    /// <summary>Selected Whisper GGML model filename for ZH-to-EN translation.</summary>
    public string SelectedTranslationModel
    {
        get => _selectedTranslationModel;
        set
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            if (SetField(ref _selectedTranslationModel, value))
            {
                OnPropertyChanged(nameof(SelectedModelOption));
                if (!_isUpdatingFromConfig)
                {
                    _configService.Update(cfg => cfg.TranslationModel = value);
                }
            }
        }
    }

    /// <summary>Currently selected model option matching <see cref="SelectedTranslationModel"/>.</summary>
    public TranslationModelItemViewModel? SelectedModelOption
    {
        get => TranslationModels.FirstOrDefault(m =>
                   string.Equals(m.FileName, _selectedTranslationModel, StringComparison.OrdinalIgnoreCase))
               ?? TranslationModels.FirstOrDefault();
        set
        {
            if (value is not null)
            {
                SelectedTranslationModel = value.FileName;
            }
        }
    }

    /// <summary>Enables Vulkan GPU acceleration for Whisper translation inference.</summary>
    public bool TranslationUseVulkan
    {
        get => _translationUseVulkan;
        set
        {
            if (SetField(ref _translationUseVulkan, value) && !_isUpdatingFromConfig)
            {
                _configService.Update(cfg => cfg.TranslationUseVulkan = value);
            }
        }
    }

    /// <summary>Subtitle / live-translation font size (0 uses default scaled size).</summary>
    public int SubFontSize
    {
        get => _subFontSize;
        set
        {
            var clamped = Math.Clamp(value, 0, 96);
            if (SetField(ref _subFontSize, clamped) && !_isUpdatingFromConfig)
            {
                _configService.Update(cfg => cfg.SubFontSize = clamped);
            }
        }
    }

    /// <summary>Subtitle / live-translation font family (empty uses player default).</summary>
    public string SubFontName
    {
        get => _subFontName;
        set
        {
            var normalized = value?.Trim() ?? string.Empty;
            if (SetField(ref _subFontName, normalized) && !_isUpdatingFromConfig)
            {
                _configService.Update(cfg => cfg.SubFontName = normalized);
            }
        }
    }

    /// <summary>Subtitle / live-translation primary text color (#RRGGBB, #AARRGGBB, or empty for white).</summary>
    public string SubColor
    {
        get => _subColor;
        set
        {
            var normalized = value?.Trim() ?? string.Empty;
            if (SetField(ref _subColor, normalized) && !_isUpdatingFromConfig)
            {
                _configService.Update(cfg => cfg.SubColor = normalized);
            }
        }
    }

    /// <summary>Places live-translated subtitles at top-center (<c>\an8</c>) instead of bottom-center.</summary>
    public bool SubPositionTop
    {
        get => _subPositionTop;
        set
        {
            if (SetField(ref _subPositionTop, value) && !_isUpdatingFromConfig)
            {
                _configService.Update(cfg => cfg.SubPositionTop = value);
            }
        }
    }

    /// <summary>Uses heavier outline and shadow backing on live subtitles for busy scenes.</summary>
    public bool SubBackgroundBox
    {
        get => _subBackgroundBox;
        set
        {
            if (SetField(ref _subBackgroundBox, value) && !_isUpdatingFromConfig)
            {
                _configService.Update(cfg => cfg.SubBackgroundBox = value);
            }
        }
    }

    /// <summary>Lookahead audio buffer horizon (seconds) for live translation.</summary>
    public int TranslationLookaheadSeconds
    {
        get => _translationLookaheadSeconds;
        set
        {
            var clamped = Math.Clamp(value, 5, 60);
            if (SetField(ref _translationLookaheadSeconds, clamped) && !_isUpdatingFromConfig)
            {
                _configService.Update(cfg => cfg.TranslationLookaheadSeconds = clamped);
            }
        }
    }

    /// <summary>Automatically continues live translation when advancing to the next playlist video.</summary>
    public bool TranslationKeepEnabledAcrossVideos
    {
        get => _translationKeepEnabledAcrossVideos;
        set
        {
            if (SetField(ref _translationKeepEnabledAcrossVideos, value) && !_isUpdatingFromConfig)
            {
                _configService.Update(cfg => cfg.TranslationKeepEnabledAcrossVideos = value);
            }
        }
    }

    /// <summary>Applies speech-band filtering (80 Hz–7.6 kHz) cleanly without gain distortion during extraction.</summary>
    public bool TranslationSpeechFilter
    {
        get => _translationSpeechFilter;
        set
        {
            if (SetField(ref _translationSpeechFilter, value) && !_isUpdatingFromConfig)
            {
                _configService.Update(cfg => cfg.TranslationSpeechFilter = value);
            }
        }
    }

    /// <summary>Enables extra voice denoising and level normalization (<c>afftdn</c> + <c>dynaudnorm</c>) during audio extraction.</summary>
    public bool TranslationEnhancedAudio
    {
        get => _translationEnhancedAudio;
        set
        {
            if (SetField(ref _translationEnhancedAudio, value) && !_isUpdatingFromConfig)
            {
                _configService.Update(cfg => cfg.TranslationEnhancedAudio = value);
            }
        }
    }

    /// <summary>Vertical margin offset in pixels pushed toward screen center (<c>0..300</c>).</summary>
    public int SubMarginVertical
    {
        get => _subMarginVertical;
        set
        {
            var clamped = Math.Clamp(value, 0, 300);
            if (SetField(ref _subMarginVertical, clamped) && !_isUpdatingFromConfig)
            {
                _configService.Update(cfg => cfg.SubMarginVertical = clamped);
            }
        }
    }

    public int SubVerticalPositionPercent
    {
        get => _subVerticalPositionPercent;
        set
        {
            int clamped = value == 0 ? 0 : Math.Clamp(value, 1, 100);
            if (SetField(ref _subVerticalPositionPercent, clamped) && !_isUpdatingFromConfig)
            {
                _configService.Update(cfg => cfg.SubVerticalPositionPercent = clamped);
            }
            OnPropertyChanged(nameof(SubVerticalPositionLabel));
        }
    }

    public string SubVerticalPositionLabel => _subVerticalPositionPercent == 0
        ? "Auto"
        : string.Create(CultureInfo.InvariantCulture, $"{_subVerticalPositionPercent}%");

    /// <summary>Live subtitle timing offset in milliseconds (<c>-5000..5000</c>).</summary>
    public int TranslationTimingOffsetMs
    {
        get => _translationTimingOffsetMs;
        set
        {
            var clamped = Math.Clamp(value, -5000, 5000);
            if (SetField(ref _translationTimingOffsetMs, clamped) && !_isUpdatingFromConfig)
            {
                _configService.Update(cfg => cfg.TranslationTimingOffsetMs = clamped);
            }
        }
    }

    /// <summary>Optional UTF-8 character names or domain vocabulary hints for live translation.</summary>
    public string TranslationGlossaryPrompt
    {
        get => _translationGlossaryPrompt;
        set
        {
            var normalized = Translation.WhisperChineseTranslator.SanitizeUtf8GlossaryPrompt(value);
            if (SetField(ref _translationGlossaryPrompt, normalized) && !_isUpdatingFromConfig)
            {
                _configService.Update(cfg => cfg.TranslationGlossaryPrompt = normalized);
            }
        }
    }

    public bool TranslationShowBilingualOverlay
    {
        get => _translationShowBilingualOverlay;
        set
        {
            if (SetField(ref _translationShowBilingualOverlay, value) && !_isUpdatingFromConfig)
                _configService.Update(cfg => cfg.TranslationShowBilingualOverlay = value);
        }
    }

    /// <summary>Available Stage-1 subtitle recognition modes (Speech Whisper vs Burned-In OCR).</summary>
    public IReadOnlyList<TranslationInputMode> InputModes { get; } = Enum.GetValues<TranslationInputMode>();

    /// <summary>Selected Stage-1 recognition source.</summary>
    public TranslationInputMode TranslationInputMode
    {
        get => _translationInputMode;
        set
        {
            if (SetField(ref _translationInputMode, value) && !_isUpdatingFromConfig)
            {
                _configService.Update(cfg => cfg.TranslationInputMode = value);
            }
        }
    }

    /// <summary>Selectable Whisper input audio language options (Chinese, Japanese, Korean, Auto, etc.).</summary>
    public IReadOnlyList<LanguageOption> SourceLanguages => TranslationLanguages.SourceCatalog;

    /// <summary>Selectable subtitle output language options (English, Vietnamese, Chinese, Japanese, Korean, etc.).</summary>
    public IReadOnlyList<LanguageOption> TargetLanguages => TranslationLanguages.TargetCatalog;

    /// <summary>Available Stage-2 target translation backends for non-English output.</summary>
    public IReadOnlyList<SecondaryTranslationBackend> SecondaryBackends { get; } = Enum.GetValues<SecondaryTranslationBackend>();

    /// <summary>Available Stage-1/Stage-2 pivot strategies for non-English output.</summary>
    public IReadOnlyList<TranslationPivotMode> PivotModes { get; } = Enum.GetValues<TranslationPivotMode>();

    /// <summary>Selected spoken audio ISO language code (<c>zh</c>, <c>ja</c>, <c>ko</c>, <c>auto</c>, etc.).</summary>
    public string TranslationSourceLanguage
    {
        get => _translationSourceLanguage;
        set
        {
            var normalized = TranslationLanguages.NormalizeSourceLanguage(value);
            if (SetField(ref _translationSourceLanguage, normalized))
            {
                RefreshOcrStatus();
                if (!_isUpdatingFromConfig)
                {
                    _configService.Update(cfg => cfg.TranslationSourceLanguage = normalized);
                }
            }
        }
    }

    /// <summary>Selected target subtitle ISO language code (<c>en</c>, <c>vi</c>, etc.).</summary>
    public string TranslationTargetLanguage
    {
        get => _translationTargetLanguage;
        set
        {
            var normalized = TranslationLanguages.NormalizeTargetLanguage(value);
            if (SetField(ref _translationTargetLanguage, normalized))
            {
                RefreshDubbingVoices();
                OnPropertyChanged(nameof(DubbingBackendHintText));
                if (!_isUpdatingFromConfig) _configService.Update(cfg => cfg.TranslationTargetLanguage = normalized);
            }
        }
    }

    /// <summary>Selected Stage-2 text translation backend mode.</summary>
    public SecondaryTranslationBackend TranslationSecondaryBackend
    {
        get => _translationSecondaryBackend;
        set
        {
            if (SetField(ref _translationSecondaryBackend, value) && !_isUpdatingFromConfig)
            {
                _configService.Update(cfg => cfg.TranslationSecondaryBackend = value);
            }
        }
    }

    /// <summary>Selected pivot strategy for non-English subtitle output.</summary>
    public TranslationPivotMode TranslationPivotMode
    {
        get => _translationPivotMode;
        set
        {
            if (SetField(ref _translationPivotMode, value) && !_isUpdatingFromConfig)
            {
                _configService.Update(cfg => cfg.TranslationPivotMode = value);
            }
        }
    }

    /// <summary>Optional OpenAI-compatible, Gemini, Ollama, or LM Studio endpoint URL for Stage-2 dialogue translation.</summary>
    public string TranslationLlmEndpoint
    {
        get => _translationLlmEndpoint;
        set
        {
            var trimmed = value?.Trim() ?? string.Empty;
            if (SetField(ref _translationLlmEndpoint, trimmed) && !_isUpdatingFromConfig)
            {
                _configService.Update(cfg => cfg.TranslationLlmEndpoint = trimmed);
            }
        }
    }

    /// <summary>Model name for optional LLM Stage-2 translation (e.g., <c>qwen2.5:3b</c>, <c>gemini-2.5-flash</c>, <c>gpt-4o-mini</c>).</summary>
    public string TranslationLlmModel
    {
        get => _translationLlmModel;
        set
        {
            var trimmed = value?.Trim() ?? string.Empty;
            if (SetField(ref _translationLlmModel, trimmed) && !_isUpdatingFromConfig)
            {
                _configService.Update(cfg => cfg.TranslationLlmModel = trimmed);
            }
        }
    }

    /// <summary>Optional API key pool for Stage-2 cloud LLM endpoints (comma- or newline-separated; auto-rotates on 429).</summary>
    public string TranslationLlmKey
    {
        get => _translationLlmKey;
        set
        {
            var trimmed = value?.Trim() ?? string.Empty;
            if (SetField(ref _translationLlmKey, trimmed))
            {
                OnPropertyChanged(nameof(LlmKeyPoolSummary));
                if (!_isUpdatingFromConfig)
                {
                    _configService.Update(cfg => cfg.TranslationLlmKey = trimmed);
                }
            }
        }
    }

    /// <summary>Safe summary showing how many spare LLM API keys are configured (never reveals key text).</summary>
    public string LlmKeyPoolSummary
    {
        get
        {
            int count = LlmDialogueTextTranslator.ParseApiKeys(TranslationLlmKey).Count;
            return count switch
            {
                0 => "0 keys entered (uses LUMEN2_TRANSLATE_API_KEY env var if set, or keyless local LLM)",
                1 => "1 key active (add another line or comma-separated key to auto-rotate on HTTP 429)",
                _ => string.Create(CultureInfo.InvariantCulture, $"{count} keys configured — auto-rotates automatically on HTTP 429 rate limits")
            };
        }
    }

    /// <summary>Enables dynamic dialogue audio normalization (<c>dynaudnorm</c>) in playback.</summary>
    public bool DialogueNormalize
    {
        get => _dialogueNormalize;
        set
        {
            if (SetField(ref _dialogueNormalize, value) && !_isUpdatingFromConfig)
            {
                _configService.Update(cfg => cfg.DialogueNormalize = value);
            }
        }
    }

    /// <summary>True while downloading a Whisper or Silero VAD model.</summary>
    public bool IsDownloading
    {
        get => _isDownloading;
        private set
        {
            if (SetField(ref _isDownloading, value))
            {
                (DownloadModelCommand as RelayCommand)?.RaiseCanExecuteChanged();
                (DownloadOcrModelCommand as RelayCommand)?.RaiseCanExecuteChanged();
                (CancelDownloadCommand as RelayCommand)?.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>Download completion percentage (0..100).</summary>
    public double DownloadProgress
    {
        get => _downloadProgress;
        private set => SetField(ref _downloadProgress, value);
    }

    /// <summary>Human-readable status for active or finished downloads.</summary>
    public string DownloadStatusText
    {
        get => _downloadStatusText;
        private set => SetField(ref _downloadStatusText, value);
    }

    /// <summary>True while testing connectivity to the configured LLM endpoint.</summary>
    public bool IsTestingLlm
    {
        get => _isTestingLlm;
        private set
        {
            if (SetField(ref _isTestingLlm, value))
            {
                (TestLlmCommand as RelayCommand)?.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>Human-readable result of the latest LLM connectivity test.</summary>
    public string LlmTestStatusText
    {
        get => _llmTestStatusText;
        private set => SetField(ref _llmTestStatusText, value);
    }

    /// <summary>True when Silero VAD weights are present in the model directory.</summary>
    public bool IsVadInstalled
    {
        get => _isVadInstalled;
        private set
        {
            if (SetField(ref _isVadInstalled, value))
            {
                OnPropertyChanged(nameof(VadStatusText));
            }
        }
    }

    /// <summary>Silero VAD availability label.</summary>
    public string VadStatusText => IsVadInstalled ? "Silero VAD: Installed" : "Silero VAD: Missing (auto-downloaded)";

    /// <summary>True when PP-OCR ONNX models are installed for the selected source language.</summary>
    public bool IsOcrInstalled
    {
        get => _isOcrInstalled;
        private set
        {
            if (SetField(ref _isOcrInstalled, value))
            {
                OnPropertyChanged(nameof(OcrStatusText));
            }
        }
    }

    /// <summary>Human-readable OCR model pack status.</summary>
    public string OcrStatusText
    {
        get
        {
            var pack = OcrModelManager.SelectPackForLanguage(TranslationSourceLanguage);
            return IsOcrInstalled
                ? $"OCR: Ready ({pack.DisplayName})"
                : $"OCR: Not downloaded (~{pack.ApproximateSizeBytes / 1_048_576.0:0} MB)";
        }
    }

    /// <summary>Refreshes installed/missing badges from <see cref="WhisperModelManager"/> and <see cref="OcrModelManager"/>.</summary>
    public void RefreshModelStatuses()
    {
        var statuses = _modelManager.GetModelStatuses();
        TranslationModels.Clear();
        foreach (var status in statuses)
        {
            TranslationModels.Add(new TranslationModelItemViewModel(status));
        }

        IsVadInstalled = _modelManager.IsVadModelInstalled();
        RefreshOcrStatus();
        OnPropertyChanged(nameof(SelectedModelOption));
    }

    private void RefreshOcrStatus()
    {
        IsOcrInstalled = _ocrModelManager.IsModelPackInstalled(TranslationSourceLanguage);
        OnPropertyChanged(nameof(OcrStatusText));
    }

    internal static int ParseSlotNumber(object? parameter)
    {
        if (parameter is null)
        {
            return -1;
        }

        try
        {
            var slot = Convert.ToInt32(parameter, CultureInfo.InvariantCulture);
            return slot is >= 1 and <= AppConfig.FavoriteSlotCount ? slot : -1;
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            return -1;
        }
    }

    private void ExecuteBrowseFavoriteFolder(object? parameter)
    {
        var slotNumber = ParseSlotNumber(parameter);
        if (slotNumber < 1)
        {
            return;
        }

        var slot = FavoriteSlots[slotNumber - 1];
        var chosen = _folderPicker(string.IsNullOrWhiteSpace(slot.FolderPath) ? null : slot.FolderPath);
        if (!string.IsNullOrWhiteSpace(chosen))
        {
            slot.FolderPath = chosen;
        }
    }

    private void ExecuteClearFavoriteFolder(object? parameter)
    {
        var slotNumber = ParseSlotNumber(parameter);
        if (slotNumber >= 1)
        {
            FavoriteSlots[slotNumber - 1].FolderPath = string.Empty;
        }
    }

    private void OnFavoriteSlotPathChanged(int slotNumber, string path)
    {
        if (_isUpdatingFromConfig)
        {
            return;
        }

        _configService.Update(cfg =>
        {
            cfg.FavoriteFolders ??= new string?[AppConfig.FavoriteSlotCount];
            if (slotNumber >= 1 && slotNumber <= cfg.FavoriteFolders.Length)
            {
                cfg.FavoriteFolders[slotNumber - 1] = string.IsNullOrWhiteSpace(path) ? null : path;
            }
        });
    }

    private void ExecuteDownloadModel() => ActiveDownloadTask = DownloadSelectedModelAsync();

    private void ExecuteDownloadOcrModel() => ActiveDownloadTask = DownloadOcrModelsAsync();

    private void ExecuteTestLlm() => ActiveLlmTestTask = TestLlmEndpointAsync();

    internal async Task TestLlmEndpointAsync()
    {
        if (IsTestingLlm)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(TranslationLlmEndpoint))
        {
            LlmTestStatusText = "Enter an LLM Endpoint first (e.g. Ollama, Gemini, or OpenAI).";
            return;
        }

        _llmTestCts?.Cancel();
        _llmTestCts?.Dispose();
        _llmTestCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        CancellationToken ct = _llmTestCts.Token;

        IsTestingLlm = true;
        LlmTestStatusText = "Testing LLM endpoint...";
        var sw = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            string result = await _testLlmFunc(
                TranslationLlmEndpoint,
                TranslationLlmModel,
                TranslationLlmKey,
                TranslationTargetLanguage,
                ct).ConfigureAwait(true);

            sw.Stop();
            LlmTestStatusText = $"OK ({sw.ElapsedMilliseconds} ms): {result}";
        }
        catch (OperationCanceledException)
        {
            LlmTestStatusText = "LLM test timed out or was cancelled.";
        }
        catch (Exception ex)
        {
            LlmTestStatusText = $"Failed: {ex.Message}";
        }
        finally
        {
            IsTestingLlm = false;
        }
    }

    private static async Task<string> DefaultTestLlmAsync(
        string endpoint,
        string model,
        string? apiKey,
        string targetLanguage,
        CancellationToken ct)
    {
        await using var translator = new LlmDialogueTextTranslator(endpoint, model, apiKey);
        string target = TranslationLanguages.NormalizeTargetLanguage(targetLanguage);
        IReadOnlyList<string> translated = await translator
            .TranslateBatchAsync(["我靠要是现在出声"], "zh", target, ct: ct)
            .ConfigureAwait(false);
        string line = translated.Count > 0 ? translated[0] : string.Empty;
        string keySlot = translator.KeyCount > 1
            ? string.Create(CultureInfo.InvariantCulture, $", key {translator.ActiveKeyIndex + 1}/{translator.KeyCount}")
            : string.Empty;
        return $"{translator.BackendName}{keySlot} -> \"{line}\"";
    }

    private void RefreshDubbingVoices()
    {
        var selected = DubbingVoiceId;
        DubbingVoices.Clear();
        DubbingVoices.Add(new VoiceInfo(string.Empty, "Auto (Language Default)", TranslationTargetLanguage, string.Empty));
        foreach (var voice in VoiceCatalog.GetVoicesForBackendAndLanguage(DubbingBackend, TranslationTargetLanguage))
            DubbingVoices.Add(voice);
        if (!string.IsNullOrWhiteSpace(selected) && DubbingVoices.All(v => !string.Equals(v.VoiceId, selected, StringComparison.OrdinalIgnoreCase)))
            DubbingVoiceId = string.Empty;
        OnPropertyChanged(nameof(DubbingVoices));
    }

    private async Task ExecuteTestVoiceAsync()
    {
        TestVoiceStatusText = "Synthesizing voice preview...";
        string path = Path.Combine(Path.GetTempPath(), "Lumen2", $"dubbing-preview-{Guid.NewGuid():N}.{(DubbingBackend is "EdgeWs" ? "mp3" : "wav")}");
        try
        {
            await using IDubbingTtsProvider provider = DubbingBackend switch
            {
                "GeminiTts" => new GeminiTtsProvider(TranslationLlmKey, TranslationLlmEndpoint),
                "OpenAiCompat" => new OpenAiCompatTtsProvider(DubbingOpenAiCompatEndpoint, DubbingOpenAiCompatModel, DubbingOpenAiCompatApiKey),
                "VoxCpm2Local" => new VoxCpm2CliTtsProvider(),
                "VieNeuLocal" => new LocalPythonTtsProvider(LocalPythonTtsEngine.VieNeu),
                "ChatterboxLocal" => new LocalPythonTtsProvider(LocalPythonTtsEngine.Chatterbox),
                _ => new EdgeWsTtsProvider()
            };
            if (DubbingBackend == "OpenAiCompat" && provider is OpenAiCompatTtsProvider openAi && !openAi.ProbeReachable(TimeSpan.FromMilliseconds(350)))
            {
                TestVoiceStatusText = $"Voice test failed: no server listening at {DubbingOpenAiCompatEndpoint}. Start Voicebox or switch Backend to EdgeWs/GeminiTts.";
                return;
            }
            string phrase = string.Equals(TranslationTargetLanguage, "vi", StringComparison.OrdinalIgnoreCase)
                ? "Xin chào, đây là giọng lồng tiếng trực tiếp."
                : "Hello, this is a live dubbing preview.";
            await provider.SynthesizeAsync(new DubbingOptions(
                phrase,
                TranslationTargetLanguage,
                string.IsNullOrWhiteSpace(DubbingVoiceId) ? null : DubbingVoiceId,
                ReferenceAudioPath: string.IsNullOrWhiteSpace(DubbingRefAudioPath) ? null : DubbingRefAudioPath,
                StylePrompt: string.IsNullOrWhiteSpace(DubbingStylePrompt) ? null : DubbingStylePrompt), path).ConfigureAwait(true);
            DisposePreviewPlayer();
            _previewPlayer = new DubAudioPlayer();
            _previewPlayer.Initialize();
            _previewPlayer.SetAudioProfile(DubbingAudioProfile);
            _previewPlayer.PlayClip(path, DubbingVolumePercent, 1.0);
            TestVoiceStatusText = "Playing voice preview.";
        }
        catch (Exception ex)
        {
            TestVoiceStatusText = $"Voice test failed: {ex.Message}";
        }
    }

    public void DisposePreviewPlayer()
    {
        try { _previewPlayer?.Stop(); } catch { }
        try { _previewPlayer?.Dispose(); } catch { }
        _previewPlayer = null;
    }

    private async Task ExecuteRefreshOpenAiCompatVoicesAsync()
    {
        OpenAiCompatVoicesStatusText = "Refreshing voices...";
        try
        {
            await using var provider = new OpenAiCompatTtsProvider(DubbingOpenAiCompatEndpoint, DubbingOpenAiCompatModel, DubbingOpenAiCompatApiKey);
            var voices = await provider.FetchVoicesAsync().ConfigureAwait(true);
            DubbingVoices.Clear();
            DubbingVoices.Add(new VoiceInfo(string.Empty, "Auto (Language Default)", TranslationTargetLanguage, string.Empty));
            foreach (var voice in voices) DubbingVoices.Add(voice);
            OpenAiCompatVoicesStatusText = $"Loaded {voices.Count} voice{(voices.Count == 1 ? string.Empty : "s")}.";
        }
        catch (Exception ex) { OpenAiCompatVoicesStatusText = $"Voice refresh failed: {ex.Message}"; }
    }

    internal async Task DownloadOcrModelsAsync()
    {
        if (IsDownloading)
        {
            return;
        }

        var pack = OcrModelManager.SelectPackForLanguage(TranslationSourceLanguage);
        _downloadCts?.Dispose();
        _downloadCts = new CancellationTokenSource();
        var ct = _downloadCts.Token;

        IsDownloading = true;
        DownloadProgress = 0;
        DownloadStatusText = $"Downloading OCR: {pack.DisplayName}...";

        try
        {
            var progress = new InlineProgress(pct =>
                UiDispatcher.Post(_uiDispatch, () => DownloadProgress = Math.Clamp(pct * 100.0, 0, 100)));
            await _ocrModelManager.DownloadModelPackAsync(TranslationSourceLanguage, progress, ct).ConfigureAwait(true);

            DownloadProgress = 100;
            DownloadStatusText = $"Ready: {pack.DisplayName}";
            RefreshOcrStatus();
        }
        catch (OperationCanceledException)
        {
            DownloadStatusText = "Download cancelled.";
        }
        catch (Exception ex)
        {
            DownloadStatusText = $"OCR download failed: {ex.Message}";
        }
        finally
        {
            IsDownloading = false;
        }
    }

    internal async Task DownloadSelectedModelAsync()
    {
        if (IsDownloading)
        {
            return;
        }

        var targetModel = SelectedTranslationModel;
        if (string.IsNullOrWhiteSpace(targetModel))
        {
            return;
        }

        _downloadCts?.Dispose();
        _downloadCts = new CancellationTokenSource();
        var ct = _downloadCts.Token;

        IsDownloading = true;
        DownloadProgress = 0;
        DownloadStatusText = $"Downloading {targetModel}...";

        try
        {
            var progress = new InlineProgress(pct =>
                UiDispatcher.Post(_uiDispatch, () => DownloadProgress = Math.Clamp(pct * 100.0, 0, 100)));
            await _modelManager.DownloadModelAsync(targetModel, progress, ct).ConfigureAwait(true);

            if (!_modelManager.IsVadModelInstalled())
            {
                DownloadStatusText = "Downloading Silero VAD v6.2.0...";
                DownloadProgress = 0;
                await _modelManager.DownloadVadModelAsync(progress, ct).ConfigureAwait(true);
            }

            DownloadProgress = 100;
            DownloadStatusText = $"Ready: {targetModel}";
            RefreshModelStatuses();
        }
        catch (OperationCanceledException)
        {
            DownloadStatusText = "Download cancelled.";
        }
        catch (Exception ex)
        {
            DownloadStatusText = $"Download failed: {ex.Message}";
        }
        finally
        {
            IsDownloading = false;
        }
    }

    private sealed class InlineProgress(Action<double> handler) : IProgress<double>
    {
        public void Report(double value) => handler(value);
    }

    private void ExecuteSetDefaultMediaApp()
    {
        try
        {
            var status = _registerDefaultApps();
            ApplyDefaultAppStatus(status);
        }
        catch (Exception ex)
        {
            DefaultAppStatusText = $"Could not update file associations: {ex.Message}";
        }
    }

    private void RefreshDefaultAppStatus()
    {
        try
        {
            ApplyDefaultAppStatus(_getAssociationStatus());
        }
        catch (Exception)
        {
            DefaultAppStatusText = "Windows default association status unavailable.";
        }
    }

    private void ApplyDefaultAppStatus(AssociationStatusSummary status)
    {
        DefaultAppStatusText = status.OverriddenByUserChoiceCount > 0
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"{status.DefaultCount}/{status.TotalCount} extensions active in Lumen2 ({status.OverriddenByUserChoiceCount} managed by Windows UserChoice — click \"Set default\" for Lumen2 Media Player in Windows Settings).")
            : status.DefaultCount >= status.TotalCount
                ? string.Create(CultureInfo.InvariantCulture, $"Lumen2 is registered as default for all {status.TotalCount} supported media formats.")
                : string.Create(CultureInfo.InvariantCulture, $"{status.DefaultCount}/{status.TotalCount} supported media formats defaulted to Lumen2.");
    }

    private void ExecuteCancelDownload() => _downloadCts?.Cancel();

    private void PersistAll()
    {
        _configService.Update(cfg =>
        {
            cfg.SeekSeconds = SeekSeconds;
            cfg.VolumeStep = VolumeStep;
            cfg.ConfirmBeforeMove = ConfirmBeforeMove;
            cfg.ThumbnailCacheMaxMB = ThumbnailCacheMaxMb;
            cfg.GpuAdapter = SelectedGpuAdapter;
            cfg.PlaybackProfile = SelectedProfile;
            cfg.TranslationModel = SelectedTranslationModel;
            cfg.TranslationUseVulkan = TranslationUseVulkan;
            cfg.SubFontSize = SubFontSize;
            cfg.SubFontName = SubFontName;
            cfg.SubColor = SubColor;
            cfg.SubPositionTop = SubPositionTop;
            cfg.SubBackgroundBox = SubBackgroundBox;
            cfg.SubMarginVertical = SubMarginVertical;
            cfg.SubVerticalPositionPercent = SubVerticalPositionPercent;
            cfg.TranslationLookaheadSeconds = TranslationLookaheadSeconds;
            cfg.TranslationKeepEnabledAcrossVideos = TranslationKeepEnabledAcrossVideos;
            cfg.TranslationSpeechFilter = TranslationSpeechFilter;
            cfg.TranslationEnhancedAudio = TranslationEnhancedAudio;
            cfg.TranslationTimingOffsetMs = TranslationTimingOffsetMs;
            cfg.TranslationGlossaryPrompt = TranslationGlossaryPrompt;
            cfg.TranslationShowBilingualOverlay = TranslationShowBilingualOverlay;
            cfg.TranslationInputMode = TranslationInputMode;
            cfg.TranslationSourceLanguage = TranslationSourceLanguage;
            cfg.TranslationTargetLanguage = TranslationTargetLanguage;
            cfg.TranslationSecondaryBackend = TranslationSecondaryBackend;
            cfg.TranslationPivotMode = TranslationPivotMode;
            cfg.TranslationLlmEndpoint = TranslationLlmEndpoint;
            cfg.TranslationLlmModel = TranslationLlmModel;
            cfg.TranslationLlmKey = TranslationLlmKey;
            cfg.DialogueNormalize = DialogueNormalize;
            cfg.DubbingEnabled = DubbingEnabled;
            cfg.DubbingOutputMode = DubbingOutputMode;
            cfg.DubbingBackend = DubbingBackend;
            cfg.DubbingVoiceId = DubbingVoiceId;
            cfg.DubbingDuckLevelPercent = DubbingDuckLevelPercent;
            cfg.DubbingVolumePercent = DubbingVolumePercent;
            cfg.DubbingAudioProfile = DubbingAudioProfile;
            cfg.DubbingMaxSpeed = DubbingMaxSpeed;
            cfg.DubbingRefAudioPath = DubbingRefAudioPath;
            cfg.DubbingStylePrompt = DubbingStylePrompt;
            cfg.DubbingEnableVocalSeparation = DubbingEnableVocalSeparation;
            cfg.DubbingVocalSeparatorPath = DubbingVocalSeparatorPath;
            cfg.DubbingEnableSpeakerDiarization = DubbingEnableSpeakerDiarization;
            cfg.DubbingEnablePerSpeakerCloning = DubbingEnablePerSpeakerCloning;
            cfg.DubbingPreprocessCinemaRewrite = DubbingPreprocessCinemaRewrite;
            cfg.DubbingAutoExtractGlossary = DubbingAutoExtractGlossary;
            cfg.DubbingOpenAiCompatEndpoint = DubbingOpenAiCompatEndpoint;
            cfg.DubbingOpenAiCompatModel = DubbingOpenAiCompatModel;
            cfg.DubbingOpenAiCompatApiKey = DubbingOpenAiCompatApiKey;
            cfg.FavoriteFolders ??= new string?[AppConfig.FavoriteSlotCount];
            for (var i = 0; i < AppConfig.FavoriteSlotCount && i < FavoriteSlots.Count; i++)
            {
                var path = FavoriteSlots[i].FolderPath;
                cfg.FavoriteFolders[i] = string.IsNullOrWhiteSpace(path) ? null : path;
            }
        });
    }

    private void OnExternalConfigChanged(object? sender, AppConfig snapshot) => ApplySnapshot(snapshot);

    private void ApplySnapshot(AppConfig snapshot)
    {
        _isUpdatingFromConfig = true;
        try
        {
            SeekSeconds = snapshot.SeekSeconds;
            VolumeStep = snapshot.VolumeStep;
            ConfirmBeforeMove = snapshot.ConfirmBeforeMove;
            ThumbnailCacheMaxMb = snapshot.ThumbnailCacheMaxMB;
            SelectedGpuAdapter = string.IsNullOrWhiteSpace(snapshot.GpuAdapter) ? "Auto" : snapshot.GpuAdapter;
            SelectedProfile = snapshot.PlaybackProfile;
            SelectedTranslationModel = string.IsNullOrWhiteSpace(snapshot.TranslationModel)
                ? "ggml-medium-q5_0.bin"
                : snapshot.TranslationModel;
            TranslationUseVulkan = snapshot.TranslationUseVulkan;
            SubFontSize = snapshot.SubFontSize;
            SubFontName = snapshot.SubFontName ?? string.Empty;
            SubColor = snapshot.SubColor ?? string.Empty;
            SubPositionTop = snapshot.SubPositionTop;
            SubBackgroundBox = snapshot.SubBackgroundBox;
            SubMarginVertical = snapshot.SubMarginVertical;
            SubVerticalPositionPercent = snapshot.SubVerticalPositionPercent > 0 ? Math.Clamp(snapshot.SubVerticalPositionPercent, 1, 100) : 0;
            TranslationLookaheadSeconds = snapshot.TranslationLookaheadSeconds;
            TranslationKeepEnabledAcrossVideos = snapshot.TranslationKeepEnabledAcrossVideos;
            TranslationSpeechFilter = snapshot.TranslationSpeechFilter;
            TranslationEnhancedAudio = snapshot.TranslationEnhancedAudio;
            TranslationTimingOffsetMs = snapshot.TranslationTimingOffsetMs;
            TranslationGlossaryPrompt = snapshot.TranslationGlossaryPrompt ?? string.Empty;
            TranslationShowBilingualOverlay = snapshot.TranslationShowBilingualOverlay;
            TranslationInputMode = snapshot.TranslationInputMode;
            TranslationSourceLanguage = snapshot.TranslationSourceLanguage;
            TranslationTargetLanguage = snapshot.TranslationTargetLanguage;
            TranslationSecondaryBackend = snapshot.TranslationSecondaryBackend;
            TranslationPivotMode = snapshot.TranslationPivotMode;
            TranslationLlmEndpoint = snapshot.TranslationLlmEndpoint ?? string.Empty;
            TranslationLlmModel = snapshot.TranslationLlmModel ?? string.Empty;
            TranslationLlmKey = snapshot.TranslationLlmKey ?? string.Empty;
            DialogueNormalize = snapshot.DialogueNormalize;
            DubbingEnabled = snapshot.DubbingEnabled;
            DubbingOutputMode = snapshot.DubbingOutputMode;
            DubbingBackend = snapshot.DubbingBackend;
            DubbingVoiceId = snapshot.DubbingVoiceId ?? string.Empty;
            DubbingDuckLevelPercent = snapshot.DubbingDuckLevelPercent;
            DubbingVolumePercent = snapshot.DubbingVolumePercent;
            DubbingAudioProfile = snapshot.DubbingAudioProfile;
            DubbingMaxSpeed = snapshot.DubbingMaxSpeed;
            DubbingRefAudioPath = snapshot.DubbingRefAudioPath ?? string.Empty;
            DubbingStylePrompt = snapshot.DubbingStylePrompt ?? string.Empty;
            DubbingEnableVocalSeparation = snapshot.DubbingEnableVocalSeparation;
            DubbingVocalSeparatorPath = snapshot.DubbingVocalSeparatorPath ?? string.Empty;
            DubbingEnableSpeakerDiarization = snapshot.DubbingEnableSpeakerDiarization;
            DubbingEnablePerSpeakerCloning = snapshot.DubbingEnablePerSpeakerCloning;
            DubbingPreprocessCinemaRewrite = snapshot.DubbingPreprocessCinemaRewrite;
            DubbingAutoExtractGlossary = snapshot.DubbingAutoExtractGlossary;
            DubbingOpenAiCompatEndpoint = snapshot.DubbingOpenAiCompatEndpoint ?? OpenAiCompatTtsProvider.DefaultEndpoint;
            DubbingOpenAiCompatModel = snapshot.DubbingOpenAiCompatModel ?? OpenAiCompatTtsProvider.DefaultModel;
            DubbingOpenAiCompatApiKey = snapshot.DubbingOpenAiCompatApiKey ?? string.Empty;
            RefreshDubbingVoices();

            for (var i = 0; i < AppConfig.FavoriteSlotCount && i < FavoriteSlots.Count; i++)
            {
                var path = snapshot.FavoriteFolders is not null && i < snapshot.FavoriteFolders.Length
                    ? snapshot.FavoriteFolders[i] ?? string.Empty
                    : string.Empty;
                FavoriteSlots[i].FolderPath = path;
            }
        }
        finally
        {
            _isUpdatingFromConfig = false;
        }
    }

    private static string? DefaultPickFolder(string? initialDirectory)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select Favorite Target Folder",
            Multiselect = false
        };

        if (!string.IsNullOrWhiteSpace(initialDirectory))
        {
            dialog.InitialDirectory = initialDirectory;
        }

        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _configService.ConfigChanged -= OnExternalConfigChanged;
        _downloadCts?.Cancel();
        _downloadCts?.Dispose();
        _llmTestCts?.Cancel();
        _llmTestCts?.Dispose();
        DisposePreviewPlayer();
    }
}
