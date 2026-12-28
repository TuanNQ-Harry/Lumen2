using System.Collections.ObjectModel;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Lumen2.App.Helpers;
using Lumen2.App.Services;
using Lumen2.Core.Models;
using Lumen2.Services;
using Lumen2.Translation;
using Lumen2.Playback;
using Microsoft.Win32;

namespace Lumen2.App.ViewModels;

/// <summary>Single translated subtitle entry shown in the live transcript drawer.</summary>
/// <param name="Start">Timestamp where the cue begins playback.</param>
/// <param name="TimeLabel">Formatted timestamp string (<c>mm:ss</c> or <c>h:mm:ss</c>).</param>
/// <param name="Text">Translated subtitle text in the active output language.</param>
/// <param name="SourceText">Optional Stage-1 original or pivot line when bilingual Stage-2 translation runs.</param>
public sealed record LiveTranscriptEntry(
    TimeSpan Start,
    TimeSpan End,
    string TimeLabel,
    string Text,
    string? SourceText = null,
    CueDubStatus DubStatus = CueDubStatus.Pending,
    string? SpeakerId = null)
{
    public bool IsActive { get; init; }
    public string DubStatusGlyph => DubStatus switch
    {
        CueDubStatus.Playing => "▶", CueDubStatus.Ready => "●", CueDubStatus.Synthesizing => "◐",
        CueDubStatus.Played => "✓", CueDubStatus.Failed => "✕", CueDubStatus.Skipped => "–", _ => "○",
    };
    public string DubStatusColorHex => DubStatus switch
    {
        CueDubStatus.Playing => "#FF38BDF8", CueDubStatus.Ready => "#FF22C55E", CueDubStatus.Synthesizing => "#FFF59E0B",
        CueDubStatus.Played => "#FF86EFAC", CueDubStatus.Failed => "#FFEF4444", CueDubStatus.Skipped => "#FF94A3B8", _ => "#FF64748B",
    };
    public string DubStatusTooltip => DubStatus switch
    {
        CueDubStatus.Playing => "Currently speaking dub", CueDubStatus.Ready => "Dub ready — click to seek & hear",
        CueDubStatus.Synthesizing => "Synthesizing dub audio…", CueDubStatus.Played => "Dub ready (already played)",
        CueDubStatus.Failed => "Dub synthesis failed — click to retry", CueDubStatus.Skipped => "Skipped to catch up — click to hear",
        _ => "Queued for dubbing — click to prioritize",
    };
    public string SpeakerBadgeLabel
    {
        get
        {
            if (string.IsNullOrWhiteSpace(SpeakerId)) return string.Empty;
            string value = SpeakerId.Trim();
            if (value.StartsWith("spk", StringComparison.OrdinalIgnoreCase) && int.TryParse(value[3..], out int index)) return $"S{index + 1}";
            return value.StartsWith("S", StringComparison.OrdinalIgnoreCase) && int.TryParse(value[1..], out _)
                ? value.ToUpperInvariant() : string.Empty;
        }
    }
    public bool HasSpeakerBadge => !string.IsNullOrEmpty(SpeakerBadgeLabel);
}

/// <summary>Top-level application coordinator linking folder browsing, playlist, libmpv playback, and live ZH-to-EN translation.</summary>
public sealed class MainViewModel : ViewModelBase, IAsyncDisposable, IDisposable
{
    private const int TranslationOverlayId = 1;

    private readonly ConfigService _configService;
    private readonly MediaScannerService _scannerService;
    private readonly MediaProbeService _probeService;
    private readonly MediaLibraryStore _libraryStore;
    private readonly FolderWatcherService _folderWatcher;
    private readonly ThumbnailService _thumbnailService;
    private readonly ImageCacheService _imageCache;
    private readonly PerformanceLogService _perfLog;
    private readonly ILiveTranslationSessionFactory _translationFactory;
    private readonly ISubtitleOverlayTarget _overlayTarget;
    private readonly ISubtitleOverlayTarget _translationOverlayTarget;
    private readonly Func<string?> _folderPicker;
    private readonly Func<IReadOnlyList<string>> _filePicker;
    private readonly Action<Action>? _uiDispatch;

    private readonly DispatcherTimer? _osdTimer;
    private readonly DispatcherTimer? _positionSaveTimer;

    private CancellationTokenSource? _scanCts;
    private CancellationTokenSource? _probeCts;
    private CancellationTokenSource? _previewCts;
    private CancellationTokenSource? _playItemCts;
    private CancellationTokenSource? _translationStartCts;
    private CancellationTokenSource? _dubbingPreflightCts;
    private CancellationTokenSource? _dubPreprocessCts;
    private readonly DubPackStore _dubPackStore = new();
    private long? _externalBgmTrackId;
    private long? _originalAidBeforeBgmSwap;
    private int? _originalStreamBeforeBgmSwap;
    private string? _externalBgmMediaPath;
    private string? _externalBgmStemPath;
    private bool _mediaLoadedForBgm;
    private bool _isPreprocessingDub;
    private double _dubPreprocessProgressPercent;
    private string _dubPreprocessStatusText = string.Empty;
    private readonly SemaphoreSlim _translationLifecycleGate = new(1, 1);
    private ILiveTranslationSession? _translationSession;
    private Task? _activePlayTask;
    private long _playRequestGeneration;
    private long _translationGeneration;
    private bool _stickyTranslationIntent;
    private int _consecutiveTranslationErrors;

    private PlaylistItem? _currentMediaItem;
    private string _currentFolderPath = string.Empty;
    private string _statusText = "Ready";
    private string _osdText = string.Empty;
    private bool _isOsdVisible;
    private bool _isSidebarVisible = true;
    private bool _isPlaylistVisible = true;
    private bool _preMiniSidebarVisible = true;
    private bool _preMiniPlaylistVisible = true;
    private bool _preFullscreenSidebarVisible = true;
    private bool _preFullscreenPlaylistVisible = true;
    private bool _preFullscreenTranscriptOpen;
    private bool _isThumbnailGridVisible;
    private bool _isPhotoMode;
    private bool _isPdfMode;
    private bool _isFullscreen;
    private bool _isAlwaysOnTop;
    private bool _isMiniPlayer;
    private bool _isScanning;
    private bool _isLiveTranslationEnabled;
    private bool _isLiveDubbingEnabled;
    private LiveDubbingCoordinator? _dubbingCoordinator;
    private IDubbingTtsProvider? _dubbingProvider;
    private IDubAudioPlayer? _dubAudioPlayer;
    private DubbingClipCache? _dubClipCache;
    private string _activeDubbingBackend = string.Empty;
    private string? _dubbingFallbackNote;
    private bool _vocalSeparatorAvailable;
    private bool _acousticDiarizerAvailable;
    private AppConfig? _lastPipelineConfig;
    private string _dubbingBadgeText = "Off";
    private string _dubbingBadgeTooltip = "Live dubbing is off.";
    private readonly Dictionary<string, AudioPreflightProfile> _audioPreflightCache = new(StringComparer.OrdinalIgnoreCase);
    private AudioPreflightProfile? _activeAudioPreflight;
    private string _liveTranslationStatusText = "Off";
    private string? _liveTranslationErrorTooltip;
    private string? _liveTranslationStatsTooltip;
    private string _activeTranslationModel = string.Empty;
    private bool _activeTranslationUseVulkan = true;
    private int? _activeTranslationAudioStreamIndex;
    private bool _activeTranslationSpeechFilter = true;
    private bool _activeTranslationEnhancedAudio;
    private string _activeTranslationGlossary = string.Empty;
    private string _activeTranslationSourceLanguage = TranslationLanguages.DefaultSourceCode;
    private string _activeTranslationTargetLanguage = TranslationLanguages.DefaultTargetCode;
    private TranslationInputMode _activeTranslationInputMode = TranslationInputMode.SpeechWhisper;
    private SecondaryTranslationBackend _activeTranslationSecondaryBackend = SecondaryTranslationBackend.Auto;
    private TranslationPivotMode _activeTranslationPivotMode = TranslationPivotMode.SmartNativeFirst;
    private string _activeTranslationLlmEndpoint = string.Empty;
    private string _activeTranslationLlmModel = string.Empty;
    private string _activeTranslationLlmKey = string.Empty;
    private string? _secondaryTranslationWarning;
    private bool _isTranscriptDrawerOpen;
    private IReadOnlyList<LiveTranscriptEntry> _pendingTranscriptSnapshot = [];
    private bool _followTranscript = true;
    private WhisperActiveRuntime _activeTranslationRuntime = WhisperActiveRuntime.Unknown;
    private double? _pendingResumePositionSeconds;
    private bool _suppressGroupingRescan;
    private readonly object _pendingAddedPathsLock = new();
    private readonly HashSet<string> _pendingAddedPaths = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _fileAddedDebounceCts;
    private int _disposed;

    /// <summary>Creates the main ViewModel. Performs zero blocking DB dumps or ffprobe calls at startup.</summary>
    public MainViewModel(
        ConfigService configService,
        PlaybackViewModel playback,
        PlaylistViewModel playlist,
        FolderTreeViewModel folderTree,
        MediaScannerService scannerService,
        MediaProbeService probeService,
        MediaLibraryStore libraryStore,
        FolderWatcherService folderWatcher,
        ThumbnailService thumbnailService,
        ImageCacheService imageCache,
        PerformanceLogService perfLog,
        ILiveTranslationSessionFactory translationFactory,
        ISubtitleOverlayTarget? overlayTargetOverride = null,
        Func<string?>? folderPickerOverride = null,
        Action<Action>? uiDispatch = null,
        Func<IReadOnlyList<string>>? filePickerOverride = null)
    {
        ArgumentNullException.ThrowIfNull(configService);
        ArgumentNullException.ThrowIfNull(playback);
        ArgumentNullException.ThrowIfNull(playlist);
        ArgumentNullException.ThrowIfNull(folderTree);
        ArgumentNullException.ThrowIfNull(scannerService);
        ArgumentNullException.ThrowIfNull(probeService);
        ArgumentNullException.ThrowIfNull(libraryStore);
        ArgumentNullException.ThrowIfNull(folderWatcher);
        ArgumentNullException.ThrowIfNull(thumbnailService);
        ArgumentNullException.ThrowIfNull(imageCache);
        ArgumentNullException.ThrowIfNull(perfLog);
        ArgumentNullException.ThrowIfNull(translationFactory);

        _configService = configService;
        Playback = playback;
        Playlist = playlist;
        FolderTree = folderTree;
        _scannerService = scannerService;
        _probeService = probeService;
        _libraryStore = libraryStore;
        _folderWatcher = folderWatcher;
        _thumbnailService = thumbnailService;
        _imageCache = imageCache;
        _perfLog = perfLog;
        _translationFactory = translationFactory;
        _overlayTarget = overlayTargetOverride ?? playback.Engine;
        _translationOverlayTarget = new DubbingAwareOverlayTarget(_overlayTarget, () =>
        {
            var cfg = _configService.GetSnapshot();
            return cfg.DubbingEnabled && string.Equals(cfg.DubbingOutputMode, "DubbingOnly", StringComparison.OrdinalIgnoreCase);
        });
        _folderPicker = folderPickerOverride ?? DefaultOpenFolderDialog;
        _filePicker = filePickerOverride ?? DefaultOpenFileDialog;
        _uiDispatch = uiDispatch;
        PipelineLog = new PipelineEventLog(secretProvider: () =>
        {
            var snapshot = _configService.GetSnapshot();
            return new[] { snapshot.TranslationLlmKey, snapshot.DubbingOpenAiCompatApiKey };
        });

        WireSubViewModels();
        _configService.ConfigChanged += OnConfigChanged;
        ApplyDubbingConfig(_configService.GetSnapshot());
        RefreshPipelineStatus();

        if (_uiDispatch is null &&
            Application.Current?.Dispatcher is { HasShutdownStarted: false, HasShutdownFinished: false } appDispatcher &&
            appDispatcher.CheckAccess())
        {
            _osdTimer = new DispatcherTimer(DispatcherPriority.Normal, appDispatcher)
            {
                Interval = TimeSpan.FromSeconds(1.8)
            };
            _osdTimer.Tick += (_, _) =>
            {
                _osdTimer.Stop();
                IsOsdVisible = false;
            };

            _positionSaveTimer = new DispatcherTimer(DispatcherPriority.Background, appDispatcher)
            {
                Interval = TimeSpan.FromSeconds(5)
            };
            _positionSaveTimer.Tick += (_, _) => _ = SaveActivePlaybackPositionAsync();
            _positionSaveTimer.Start();
        }

        OpenFileCommand = new RelayCommand(ExecuteOpenFiles);
        OpenFolderCommand = new RelayCommand(ExecuteOpenFolder);
        OpenUrlCommand = new RelayCommand(() => OpenUrlRequested?.Invoke());
        NextCommand = new RelayCommand(() => PlayNext());
        PreviousCommand = new RelayCommand(() => PlayPrevious());
        StopCommand = new RelayCommand(StopPlayback);
        TogglePlayPauseCommand = Playback.TogglePlayPauseCommand;
        ToggleSidebarCommand = new RelayCommand(() => IsSidebarVisible = !IsSidebarVisible);
        TogglePlaylistCommand = new RelayCommand(() => IsPlaylistVisible = !IsPlaylistVisible);
        ToggleThumbnailGridCommand = new RelayCommand(ToggleThumbnailGrid);
        ToggleAlwaysOnTopCommand = new RelayCommand(() => IsAlwaysOnTop = !IsAlwaysOnTop);
        ToggleFullscreenCommand = new RelayCommand(() => IsFullscreen = !IsFullscreen);
        ToggleMiniPlayerCommand = new RelayCommand(() => IsMiniPlayer = !IsMiniPlayer);
        ToggleLiveTranslationCommand = new RelayCommand(() => _ = ToggleLiveTranslationAsync());
        ToggleLiveDubbingCommand = new RelayCommand(ToggleLiveDubbing);
        OpenSubDubStudioCommand = new RelayCommand(() => SubDubStudioRequested?.Invoke());
        SetDubbingDuckPresetCommand = new RelayCommand(parameter =>
        {
            if (int.TryParse(parameter?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int preset))
                SetDubbingDuckLevel(preset);
        });
        DubToViCommand = new RelayCommand(() => _ = StartDubToViAsync());
        PreDubNextFiveMinutesCommand = new RelayCommand(() => _ = PreDubAsync(300.0));
        PreDubAllBufferedCommand = new RelayCommand(() => _ = PreDubAsync(null));
        ToggleTranscriptDrawerCommand = new RelayCommand(() => IsTranscriptDrawerOpen = !IsTranscriptDrawerOpen);
        CopyTranscriptCommand = new RelayCommand(CopyTranscriptToClipboard);
        ExportTranscriptCommand = new RelayCommand(ExportTranscript);
        ExportDubbedAudioCommand = new RelayCommand(() => _ = ExportDubbedAudioAsync());
        PreprocessFullVideoCommand = new RelayCommand(() => _ = PreprocessVideoAsync(CurrentMediaItem?.FilePath));
        CancelPreprocessCommand = new RelayCommand(() => _dubPreprocessCts?.Cancel());
        MuxDubbedVideoCommand = new RelayCommand(() =>
        {
            string name = CurrentMediaItem is null ? "dubbed" : Path.GetFileNameWithoutExtension(CurrentMediaItem.FileName);
            RequestMuxDubbedVideo?.Invoke($"{name}.dub-{_configService.GetSnapshot().TranslationTargetLanguage}.mkv");
        });
        LoadPlaylistCommand = new RelayCommand(() => LoadPlaylistRequested?.Invoke());
        SavePlaylistCommand = new RelayCommand(() => SavePlaylistRequested?.Invoke());
        ShowShortcutsCommand = new RelayCommand(() => ShortcutsRequested?.Invoke());
        OpenSettingsCommand = new RelayCommand(() => SettingsRequested?.Invoke());
        ShowMediaInfoCommand = new RelayCommand(() =>
        {
            if (CurrentMediaItem is { } active)
            {
                MediaInfoRequested?.Invoke(active);
            }
        });
        UndoMoveCommand = Playlist.UndoMoveCommand;
    }

    /// <summary>Raised to load an image inside the pure-WPF PhotoViewer.</summary>
    public event Action<string, IReadOnlyList<string>>? PhotoLoadRequested;

    /// <summary>Raised when leaving photo viewer mode.</summary>
    public event Action? PhotoCleared;

    /// <summary>Raised to load a PDF document inside the integrated PdfViewer.</summary>
    public event Action<string>? PdfLoadRequested;

    /// <summary>Raised when leaving PDF document viewer mode.</summary>
    public event Action? PdfCleared;

    /// <summary>Raised when the thumbnail grid should synchronize with playlist items.</summary>
    public event Action? ThumbnailGridRefreshRequested;

    /// <summary>Raised when the user opens Settings.</summary>
    public event Action? SettingsRequested;

    /// <summary>Raised when the user requests the non-modal Sub &amp; Dub Studio window.</summary>
    public event Action? SubDubStudioRequested;

    /// <summary>Raised when the user requests the keyboard shortcuts reference dialog.</summary>
    public event Action? ShortcutsRequested;

    /// <summary>Raised when the user requests loading a saved M3U/M3U8 playlist file.</summary>
    public event Action? LoadPlaylistRequested;

    /// <summary>Raised when the user requests saving the current playlist as M3U8.</summary>
    public event Action? SavePlaylistRequested;

    /// <summary>Raised when the user opens Media Info for an item.</summary>
    public event Action<PlaylistItem>? MediaInfoRequested;

    /// <summary>Raised when the user triggers Open URL prompt.</summary>
    public event Action? OpenUrlRequested;

    public event Action<string>? RequestMuxDubbedVideo;

    /// <summary>Raised when fullscreen mode toggles.</summary>
    public event Action<bool>? FullscreenChanged;

    /// <summary>Raised when mini-player window sizing toggles.</summary>
    public event Action<bool>? MiniPlayerChanged;

    /// <summary>Raised when active playing item path updates.</summary>
    public event Action<string?>? PlayingPathChanged;

    /// <summary>Shared ConfigService singleton exposed for window bounds persistence.</summary>
    public ConfigService ConfigService => _configService;

    public PipelineEventLog PipelineLog { get; }

    public PipelineStatusSnapshot PipelineStatus { get; private set; } = new(
        new PipelineCardStatus("input", "Input", PipelineCardHealth.Off, "Off", "Disabled"),
        new PipelineCardStatus("translator", "Translator", PipelineCardHealth.Off, "Off", "Disabled"),
        new PipelineCardStatus("dub-tts", "Dub TTS", PipelineCardHealth.Off, "Off", "Disabled"),
        new PipelineCardStatus("studio-addons", "Studio Add-ons", PipelineCardHealth.Off, "Off", "Disabled"),
        new PipelineCardStatus("audio-mix", "Audio Mix", PipelineCardHealth.Off, "Off", "Disabled"),
        DateTimeOffset.UtcNow);

    public string StudioPillText => PipelineStatus.CompactSummary;
    public PipelineCardHealth StudioPillHealth => PipelineStatus.OverallHealth;
    public string StudioPillColorHex => HealthColor(StudioPillHealth);
    public string DubbingFallbackNote => _dubbingFallbackNote ?? string.Empty;

    public void RecordStudioEvent(string stage, string severity, string message) => PipelineLog.Add(stage, severity, message);

    private static string HealthColor(PipelineCardHealth health) => health switch
    {
        PipelineCardHealth.Ok => "#FF22C55E",
        PipelineCardHealth.Fallback => "#FFF59E0B",
        PipelineCardHealth.Error => "#FFEF4444",
        _ => "#FF64748B"
    };

    public void RefreshPipelineStatus()
    {
        var cfg = _configService.GetSnapshot();
        PipelineStatus = PipelineStatusBuilder.Build(cfg, IsLiveTranslationEnabled, LiveTranslationStatusText, LiveTranslationErrorTooltip,
            _secondaryTranslationWarning, IsLiveDubbingEnabled, _activeDubbingBackend, _dubbingFallbackNote,
            _dubbingCoordinator?.GetDiagnosticsSnapshot() ?? default, _vocalSeparatorAvailable, _acousticDiarizerAvailable,
            _activeAudioPreflight?.IsNearClipping == true, IsPreprocessingDub ? DubPreprocessStatusText : string.Empty);
        OnPropertyChanged(nameof(PipelineStatus));
        OnPropertyChanged(nameof(StudioPillText));
        OnPropertyChanged(nameof(StudioPillHealth));
        OnPropertyChanged(nameof(StudioPillColorHex));
        OnPropertyChanged(nameof(DubbingFallbackNote));
    }

    /// <summary>Playback state and libmpv coordinator.</summary>
    public PlaybackViewModel Playback { get; }

    /// <summary>Playlist and quick-move manager.</summary>
    public PlaylistViewModel Playlist { get; }

    /// <summary>Sidebar folder browser.</summary>
    public FolderTreeViewModel FolderTree { get; }

    /// <summary>Live translated cues shown in the interactive transcript drawer.</summary>
    public BulkObservableCollection<LiveTranscriptEntry> LiveTranscriptCues { get; } = [];

    /// <summary>Opens one or more media or PDF files directly via file dialog.</summary>
    public ICommand OpenFileCommand { get; }

    /// <summary>Opens a folder browser dialog.</summary>
    public ICommand OpenFolderCommand { get; }

    /// <summary>Prompts for a network stream URL.</summary>
    public ICommand OpenUrlCommand { get; }

    /// <summary>Plays next item in playlist.</summary>
    public ICommand NextCommand { get; }

    /// <summary>Plays previous item in playlist.</summary>
    public ICommand PreviousCommand { get; }

    /// <summary>Stops playback immediately and stops active live translation.</summary>
    public ICommand StopCommand { get; }

    /// <summary>Toggles play/pause.</summary>
    public ICommand TogglePlayPauseCommand { get; }

    /// <summary>Shows or hides the left folder sidebar.</summary>
    public ICommand ToggleSidebarCommand { get; }

    /// <summary>Shows or hides the right playlist panel.</summary>
    public ICommand TogglePlaylistCommand { get; }

    /// <summary>Toggles thumbnail grid browsing mode.</summary>
    public ICommand ToggleThumbnailGridCommand { get; }

    /// <summary>Toggles window topmost state.</summary>
    public ICommand ToggleAlwaysOnTopCommand { get; }

    /// <summary>Toggles borderless fullscreen state.</summary>
    public ICommand ToggleFullscreenCommand { get; }

    /// <summary>Toggles compact mini-player state.</summary>
    public ICommand ToggleMiniPlayerCommand { get; }

    /// <summary>Toggles real-time offline ZH-to-EN subtitle translation (shortcut: T).</summary>
    public ICommand ToggleLiveTranslationCommand { get; }

    /// <summary>Toggles live translated audio dubbing.</summary>
    public ICommand ToggleLiveDubbingCommand { get; }

    /// <summary>Sets a quick original-audio ducking preset for live dubbing.</summary>
    public ICommand SetDubbingDuckPresetCommand { get; }

    /// <summary>Enables Vietnamese live dubbing and starts live translation when needed.</summary>
    public ICommand DubToViCommand { get; }

    /// <summary>Pre-synthesizes the next five minutes of buffered dubbing cues.</summary>
    public ICommand PreDubNextFiveMinutesCommand { get; }

    /// <summary>Pre-synthesizes every currently buffered dubbing cue.</summary>
    public ICommand PreDubAllBufferedCommand { get; }

    /// <summary>Toggles the interactive Live Transcript drawer.</summary>
    public ICommand ToggleTranscriptDrawerCommand { get; }

    /// <summary>Copies currently buffered live translation lines to the system clipboard.</summary>
    public ICommand CopyTranscriptCommand { get; }

    public ICommand ExportTranscriptCommand { get; }

    /// <summary>Exports buffered translated cues as dubbed M4A or WAV audio.</summary>
    public ICommand ExportDubbedAudioCommand { get; }

    public ICommand PreprocessFullVideoCommand { get; }
    public ICommand CancelPreprocessCommand { get; }
    public ICommand MuxDubbedVideoCommand { get; }

    public bool IsPreprocessingDub
    {
        get => _isPreprocessingDub;
        private set => SetField(ref _isPreprocessingDub, value);
    }

    public double DubPreprocessProgressPercent
    {
        get => _dubPreprocessProgressPercent;
        private set => SetField(ref _dubPreprocessProgressPercent, Math.Clamp(value, 0, 100));
    }

    public string DubPreprocessStatusText
    {
        get => _dubPreprocessStatusText;
        private set => SetField(ref _dubPreprocessStatusText, value);
    }

    /// <summary>Prompts to load a saved M3U/M3U8 playlist file.</summary>
    public ICommand LoadPlaylistCommand { get; }

    /// <summary>Prompts to save the current playlist as M3U8.</summary>
    public ICommand SavePlaylistCommand { get; }

    /// <summary>Opens the keyboard shortcut reference modal (shortcut: F1 / ?).</summary>
    public ICommand ShowShortcutsCommand { get; }

    /// <summary>Opens Settings window.</summary>
    public ICommand OpenSettingsCommand { get; }

    /// <summary>Opens the shared non-modal Sub &amp; Dub Studio window.</summary>
    public ICommand OpenSubDubStudioCommand { get; }

    /// <summary>Opens Media Info dialog for the active item.</summary>
    public ICommand ShowMediaInfoCommand { get; }

    /// <summary>Shows Media Info for a playlist path without changing playback.</summary>
    public void ShowMediaInfoForPath(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        var item = Playlist.Model.Items.FirstOrDefault(i => string.Equals(i.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
        if (item is not null)
        {
            MediaInfoRequested?.Invoke(item);
        }
    }

    /// <summary>Undoes the last Numpad favorite move.</summary>
    public ICommand UndoMoveCommand { get; }

    /// <summary>Currently active playlist item, or null when idle/stopped.</summary>
    public PlaylistItem? CurrentMediaItem
    {
        get => _currentMediaItem;
        private set
        {
            string? previousPath = _currentMediaItem?.FilePath;
            if (SetField(ref _currentMediaItem, value))
            {
                if (!string.Equals(value?.FilePath, previousPath, StringComparison.OrdinalIgnoreCase))
                {
                    _dubbingPreflightCts?.Cancel();
                    _activeAudioPreflight = value is not null && _audioPreflightCache.TryGetValue(value.FilePath, out AudioPreflightProfile? cached)
                        ? cached : null;
                }
                OnPropertyChanged(nameof(WindowTitle));
                OnPropertyChanged(nameof(IsIdleMode));
                OnPropertyChanged(nameof(IsVideoSurfaceVisible));
                OnPropertyChanged(nameof(CanToggleLiveTranslation));
                PlayingPathChanged?.Invoke(value?.FilePath);
            }
        }
    }

    /// <summary>Currently opened folder path, if any.</summary>
    public string CurrentFolderPath
    {
        get => _currentFolderPath;
        private set => SetField(ref _currentFolderPath, value);
    }

    /// <summary>Window title reflecting active file name.</summary>
    public string WindowTitle => CurrentMediaItem is null
        ? "Lumen2"
        : $"{CurrentMediaItem.FileName} - Lumen2";

    /// <summary>Bottom-bar status text.</summary>
    public string StatusText
    {
        get => _statusText;
        set => SetField(ref _statusText, value);
    }

    /// <summary>Transient on-screen display banner message.</summary>
    public string OsdText
    {
        get => _osdText;
        private set => SetField(ref _osdText, value);
    }

    /// <summary>True while the transient OSD overlay is visible.</summary>
    public bool IsOsdVisible
    {
        get => _isOsdVisible;
        private set => SetField(ref _isOsdVisible, value);
    }

    /// <summary>Shows or hides the folder sidebar.</summary>
    public bool IsSidebarVisible
    {
        get => _isSidebarVisible;
        set => SetField(ref _isSidebarVisible, value);
    }

    /// <summary>Shows or hides the playlist drawer.</summary>
    public bool IsPlaylistVisible
    {
        get => _isPlaylistVisible;
        set => SetField(ref _isPlaylistVisible, value);
    }

    /// <summary>Shows the thumbnail card grid over the player stage.</summary>
    public bool IsThumbnailGridVisible
    {
        get => _isThumbnailGridVisible;
        set
        {
            if (SetField(ref _isThumbnailGridVisible, value))
            {
                OnPropertyChanged(nameof(IsVideoSurfaceVisible));
                OnPropertyChanged(nameof(IsIdleMode));
            }
        }
    }

    /// <summary>True when viewing a still or animated image in PhotoViewer.</summary>
    public bool IsPhotoMode
    {
        get => _isPhotoMode;
        private set
        {
            if (SetField(ref _isPhotoMode, value))
            {
                OnPropertyChanged(nameof(IsVideoSurfaceVisible));
                OnPropertyChanged(nameof(IsIdleMode));
                OnPropertyChanged(nameof(CanToggleLiveTranslation));
            }
        }
    }

    /// <summary>True when viewing a PDF document in PdfViewer.</summary>
    public bool IsPdfMode
    {
        get => _isPdfMode;
        private set
        {
            if (SetField(ref _isPdfMode, value))
            {
                OnPropertyChanged(nameof(IsVideoSurfaceVisible));
                OnPropertyChanged(nameof(IsIdleMode));
                OnPropertyChanged(nameof(CanToggleLiveTranslation));
            }
        }
    }

    /// <summary>True when neither active video nor photo nor PDF nor thumbnail grid is showing.</summary>
    public bool IsIdleMode => !IsThumbnailGridVisible && !IsPhotoMode && !IsPdfMode && CurrentMediaItem is null;

    /// <summary>True when the native Win32 libmpv surface should be displayed.</summary>
    public bool IsVideoSurfaceVisible => !IsThumbnailGridVisible && !IsPhotoMode && !IsPdfMode && CurrentMediaItem is not null;

    /// <summary>True when window is in borderless fullscreen mode.</summary>
    public bool IsFullscreen
    {
        get => _isFullscreen;
        set
        {
            if (SetField(ref _isFullscreen, value))
            {
                if (value)
                {
                    if (IsMiniPlayer)
                    {
                        IsMiniPlayer = false;
                    }

                    _preFullscreenSidebarVisible = IsSidebarVisible;
                    _preFullscreenPlaylistVisible = IsPlaylistVisible;
                    _preFullscreenTranscriptOpen = IsTranscriptDrawerOpen;
                    IsSidebarVisible = false;
                    IsPlaylistVisible = false;
                    IsTranscriptDrawerOpen = false;
                }
                else
                {
                    IsSidebarVisible = _preFullscreenSidebarVisible;
                    IsPlaylistVisible = _preFullscreenPlaylistVisible;
                    IsTranscriptDrawerOpen = _preFullscreenTranscriptOpen;
                }

                FullscreenChanged?.Invoke(value);
            }
        }
    }

    /// <summary>True when window stays topmost above other windows.</summary>
    public bool IsAlwaysOnTop
    {
        get => _isAlwaysOnTop;
        set
        {
            if (SetField(ref _isAlwaysOnTop, value))
            {
                ShowOsd(value ? "Always on Top: On" : "Always on Top: Off");
            }
        }
    }

    /// <summary>True when compact mini-player sizing is active.</summary>
    public bool IsMiniPlayer
    {
        get => _isMiniPlayer;
        set
        {
            if (SetField(ref _isMiniPlayer, value))
            {
                if (value && IsFullscreen)
                {
                    IsFullscreen = false;
                }

                if (value)
                {
                    _preMiniSidebarVisible = IsSidebarVisible;
                    _preMiniPlaylistVisible = IsPlaylistVisible;
                    IsSidebarVisible = false;
                    IsPlaylistVisible = false;
                }
                else
                {
                    IsSidebarVisible = _preMiniSidebarVisible;
                    IsPlaylistVisible = _preMiniPlaylistVisible;
                }

                MiniPlayerChanged?.Invoke(value);
            }
        }
    }

    /// <summary>True while scanning a folder on background threads.</summary>
    public bool IsScanning
    {
        get => _isScanning;
        private set => SetField(ref _isScanning, value);
    }

    /// <summary>True when live ZH-to-EN translation is active for the playing video/audio.</summary>
    public bool IsLiveTranslationEnabled
    {
        get => _isLiveTranslationEnabled;
        private set
        {
            if (SetField(ref _isLiveTranslationEnabled, value)) { OnPropertyChanged(nameof(ShowTimelineReadinessBar)); RefreshPipelineStatus(); }
        }
    }

    /// <summary>Shows or hides the interactive click-to-seek Live Transcript drawer.</summary>
    public bool IsTranscriptDrawerOpen
    {
        get => _isTranscriptDrawerOpen;
        set
        {
            if (SetField(ref _isTranscriptDrawerOpen, value) && value && _pendingTranscriptSnapshot.Count > 0)
            {
                LiveTranscriptCues.ReplaceAll(_pendingTranscriptSnapshot);
                _pendingTranscriptSnapshot = [];
            }
        }
    }

    public bool FollowTranscript
    {
        get => _followTranscript;
        set => SetField(ref _followTranscript, value);
    }

    public int ActiveTranscriptIndex
    {
        get
        {
            for (int i = 0; i < LiveTranscriptCues.Count; i++)
            {
                var cue = LiveTranscriptCues[i];
                if (Playback.Position >= cue.Start.TotalSeconds && Playback.Position < cue.End.TotalSeconds) return i;
            }
            return -1;
        }
    }

    /// <summary>Badge text shown beside the Live Translate button ("Off", "Translating (Vulkan)", "Translating (CPU)", etc.).</summary>
    public string LiveTranslationStatusText
    {
        get => _liveTranslationStatusText;
        private set => SetField(ref _liveTranslationStatusText, value);
    }

    /// <summary>Detailed tooltip message when live translation reports an error or missing model.</summary>
    public string? LiveTranslationErrorTooltip
    {
        get => _liveTranslationErrorTooltip;
        private set
        {
            if (SetField(ref _liveTranslationErrorTooltip, value))
            {
                OnPropertyChanged(nameof(LiveTranslationBadgeTooltip));
            }
        }
    }

    /// <summary>Tooltip rendered on the bottom status badge (error details when faulted, else buffered cache telemetry).</summary>
    public string LiveTranslationBadgeTooltip =>
        _secondaryTranslationWarning ??
        LiveTranslationErrorTooltip ??
        _liveTranslationStatsTooltip ??
        "Live translation status (Press T to toggle)";

    /// <summary>Short badge pair string for compact toggles (e.g. <c>ZH→EN</c>, <c>JA→VI</c>).</summary>
    public string LiveTranslationShortPair
    {
        get
        {
            var cfg = _configService.GetSnapshot();
            return $"{TranslationLanguages.GetShortBadge(cfg.TranslationSourceLanguage)}\u2192{TranslationLanguages.GetShortBadge(cfg.TranslationTargetLanguage)}";
        }
    }

    /// <summary>Dynamic toggle label displaying configured input -&gt; output languages (e.g. <c>Live Translate (JA→VI)</c>).</summary>
    public string LiveTranslationButtonLabel => $"Live Translate ({LiveTranslationShortPair})";

    /// <summary>True when live translation can be toggled for the active media.</summary>
    public bool CanToggleLiveTranslation =>
        CurrentMediaItem is not null && !CurrentMediaItem.IsImage && !CurrentMediaItem.IsDocument;

    /// <summary>True when live translated audio dubbing is enabled.</summary>
    public bool IsLiveDubbingEnabled
    {
        get => _isLiveDubbingEnabled;
        private set
        {
            if (SetField(ref _isLiveDubbingEnabled, value)) { OnPropertyChanged(nameof(ShowTimelineReadinessBar)); RefreshPipelineStatus(); }
        }
    }

    public IReadOnlyList<CueReadinessSpan> DubReadinessSpans { get; private set; } = [];
    public double TranslationBufferedStartSeconds { get; private set; }
    public double TranslationBufferedEndSeconds { get; private set; }
    public string DubReadinessSummaryText { get; private set; } = "Dub readiness unavailable";
    public bool ShowTimelineReadinessBar => IsLiveTranslationEnabled || IsLiveDubbingEnabled;

    /// <summary>Configured live dubbing volume in the range [0..200].</summary>
    public int DubbingVolumePercent
    {
        get => _configService.GetSnapshot().DubbingVolumePercent;
        set => SetDubbingVolumePercent(value);
    }

    /// <summary>Configured original-audio ducking level in the range [0..100].</summary>
    public int DubbingDuckLevelPercent
    {
        get => _configService.GetSnapshot().DubbingDuckLevelPercent;
        set => SetDubbingDuckLevel(value);
    }

    /// <summary>Compact live dubbing diagnostics badge text.</summary>
    public string DubbingBadgeText
    {
        get => _dubbingBadgeText;
        private set => SetField(ref _dubbingBadgeText, value);
    }

    /// <summary>Detailed live dubbing diagnostics tooltip.</summary>
    public string DubbingBadgeTooltip
    {
        get => _dubbingBadgeTooltip;
        private set => SetField(ref _dubbingBadgeTooltip, value);
    }

    /// <summary>Formats the compact diagnostics badge.</summary>
    public static string FormatDubbingBadgeText(DubbingDiagnosticsSnapshot snapshot)
    {
        if (snapshot.IsCircuitOpen) return "Dub: Cooldown";
        if (snapshot.ErrorCount > 0 && string.Equals(snapshot.State, "Error", StringComparison.OrdinalIgnoreCase)) return "Dub: Error";
        if (string.Equals(snapshot.State, "Playing", StringComparison.OrdinalIgnoreCase)) return "Dub: Playing";
        if (snapshot.PendingSynthesisCount > 0 || string.Equals(snapshot.State, "Synthesizing", StringComparison.OrdinalIgnoreCase))
            return $"Dub: Synth {snapshot.PendingSynthesisCount}";
        if (string.Equals(snapshot.State, "CacheHit", StringComparison.OrdinalIgnoreCase)) return "Dub: Cache";
        if (snapshot.ReadyCueCount > 0) return "Dub: Ready";
        return "Off";
    }

    /// <summary>Formats the detailed diagnostics tooltip, including cache and preflight information.</summary>
    internal static string FormatDubbingBadgeTooltip(DubbingDiagnosticsSnapshot snapshot, DubbingClipCache? cache, AudioPreflightProfile? preflight)
    {
        string circuit = snapshot.IsCircuitOpen ? "Open" : "Closed";
        string loudness = preflight is null
            ? "Preflight: pending"
            : $"Preflight: Mean {preflight.MeanVolumeDb.ToString("F1", CultureInfo.InvariantCulture)} dB / Peak {preflight.MaxVolumeDb.ToString("F1", CultureInfo.InvariantCulture)} dBFS (headroom -3 dB)";
        string cacheText = cache is null
            ? "Cache: unavailable"
            : $"Cache: {snapshot.CacheHits} hits / {snapshot.CacheMisses} misses / {(cache.TotalBytes / (1024d * 1024d)).ToString("F1", CultureInfo.InvariantCulture)} MB / {cache.EvictionCount} evictions";
        return string.Join(Environment.NewLine,
            $"Backend: {snapshot.BackendName}",
            $"State: {snapshot.State}",
            $"Pending: {snapshot.PendingSynthesisCount}  Ready: {snapshot.ReadyCueCount}  Played: {snapshot.PlayedCueCount}",
            cacheText,
            $"Errors: {snapshot.ErrorCount}  Circuit: {circuit}",
            $"Last error: {snapshot.LastError ?? "none"}",
            loudness);
    }

    public void ToggleLiveDubbing()
    {
        bool next = !IsLiveDubbingEnabled;
        _configService.Update(c => c.DubbingEnabled = next);
        if (next && !IsLiveTranslationEnabled && CurrentMediaItem is { IsImage: false, IsDocument: false })
        {
            _stickyTranslationIntent = true;
            _ = StartLiveTranslationForCurrentMediaAsync(TimeSpan.FromSeconds(Math.Max(0, Playback.Position)));
        }
        else if (!next)
        {
            RestoreOriginalAudioTrackIfSwapped();
            _dubbingCoordinator?.Stop();
        }
        ShowOsd(next ? "Live Dubbing: On" : "Live Dubbing: Off");
    }

    /// <summary>Sets Vietnamese dubbing atomically and starts or restarts live translation at the current position.</summary>
    public async Task StartDubToViAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (CurrentMediaItem is null || CurrentMediaItem.IsImage || CurrentMediaItem.IsDocument)
        {
            ShowOsd("Open a video to start Vietnamese dubbing");
            return;
        }

        _configService.Update(c =>
        {
            c.TranslationTargetLanguage = "vi";
            c.DubbingEnabled = true;
            if (!string.Equals(c.DubbingOutputMode, "DubbingOnly", StringComparison.OrdinalIgnoreCase))
                c.DubbingOutputMode = "DubbingAndSubtitles";
            if (string.IsNullOrWhiteSpace(c.DubbingVoiceId) || !c.DubbingVoiceId.StartsWith("vi-VN-", StringComparison.OrdinalIgnoreCase))
                c.DubbingVoiceId = "vi-VN-NamMinhNeural";
        });

        var cfg = _configService.GetSnapshot();
        ApplyDubbingConfig(cfg);
        _stickyTranslationIntent = true;
        if (_translationSession is null || !_activeTranslationTargetLanguage.StartsWith("vi", StringComparison.OrdinalIgnoreCase))
        {
            await StopTranslationSessionAsync().ConfigureAwait(true);
            ct.ThrowIfCancellationRequested();
            await StartLiveTranslationForCurrentMediaAsync(TimeSpan.FromSeconds(Math.Max(0, Playback.Position))).ConfigureAwait(true);
        }
        else
        {
            UpdateDubbingSettings(cfg);
        }

        ShowOsd($"Dub to VI: On ({_activeDubbingBackend})");
    }

    /// <summary>Pre-synthesizes currently buffered dubbing cues and displays a summary.</summary>
    public async Task PreDubAsync(double? durationSeconds, CancellationToken ct = default)
    {
        if (_dubbingCoordinator is null || !IsDubbingAudioActive)
        {
            ShowOsd("Enable live dubbing first");
            return;
        }

        var cues = _translationSession?.GetBufferedCuesSnapshot() ?? [];
        if (cues.Count == 0)
        {
            ShowOsd("No buffered cues to pre-dub");
            return;
        }

        double start = durationSeconds is null ? 0.0 : Math.Max(0.0, Playback.Position);
        var progress = new Progress<(int Done, int Total, string Status)>(p => StatusText = p.Total > 0 ? $"{p.Status} {p.Done}/{p.Total}" : p.Status);
        try
        {
            var result = await _dubbingCoordinator.PreDubWindowAsync(start, durationSeconds, progress, ct).ConfigureAwait(true);
            ShowOsd($"Pre-dub complete: {result.Synthesized} new, {result.Reused} cached, {result.Skipped} skipped");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ShowOsd("Pre-dub cancelled");
        }
        catch (Exception ex)
        {
            StatusText = $"Pre-dub failed: {ex.Message}";
            ShowOsd("Pre-dub failed");
        }
    }

    public async Task PreprocessVideoAsync(string? mediaPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(mediaPath) || !File.Exists(mediaPath)) { ShowOsd("Open a local video first"); return; }
        _dubPreprocessCts?.Cancel();
        _dubPreprocessCts?.Dispose();
        _dubPreprocessCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        CancellationToken token = _dubPreprocessCts.Token;
        IsPreprocessingDub = true;
        DubPreprocessProgressPercent = 0;
        RecordStudioEvent("PreProcess", "info", "Pre-process started");
        RefreshPipelineStatus();
        IDubbingTtsProvider? provider = null;
        bool ownsProvider = _dubbingProvider is null;
        try
        {
            var cfg = _configService.GetSnapshot();
            provider = _dubbingProvider ?? CreateDubbingProvider(cfg, out _);
            TimeSpan duration = TimeSpan.Zero;
                if (CurrentMediaItem is not null && string.Equals(CurrentMediaItem.FilePath, mediaPath, StringComparison.OrdinalIgnoreCase) && Playback.Duration > 0)
                    duration = TimeSpan.FromSeconds(Playback.Duration);
                if (duration <= TimeSpan.Zero)
                {
                    PlaylistItem? match = Playlist.Model.Items.FirstOrDefault(x => string.Equals(x.FilePath, mediaPath, StringComparison.OrdinalIgnoreCase) && x.Duration > 0);
                    if (match is not null) duration = TimeSpan.FromSeconds(match.Duration!.Value);
                }
                if (duration <= TimeSpan.Zero) duration = await VideoDubPreprocessor.ProbeDurationAsync(mediaPath, token).ConfigureAwait(false);
                if (duration <= TimeSpan.Zero) { UiDispatcher.Post(_uiDispatch, () => ShowOsd("Unable to determine video duration")); return; }
            await PreprocessVideoCoreAsync(mediaPath, duration, cfg, provider, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { RecordStudioEvent("PreProcess", "info", "Pre-process cancelled"); UiDispatcher.Post(_uiDispatch, () => ShowOsd("Dub preprocessing cancelled")); }
        catch (Exception ex) { UiDispatcher.Post(_uiDispatch, () => { DubPreprocessStatusText = $"Preprocessing failed: {ex.Message}"; ShowOsd("Dub preprocessing failed"); }); }
        finally
        {
            if (ownsProvider && provider is not null) await provider.DisposeAsync().ConfigureAwait(false);
            RecordStudioEvent("PreProcess", "info", "Pre-process complete");
            UiDispatcher.Post(_uiDispatch, () => { IsPreprocessingDub = false; RefreshPipelineStatus(); });
        }
    }

    private async Task PreprocessVideoCoreAsync(string mediaPath, TimeSpan duration, AppConfig cfg, IDubbingTtsProvider provider, CancellationToken token)
    {
        IOcrChunkExtractor? ocr = null;
        WhisperChineseTranslator? whisper = null;
        ITextTranslator? translator = null;
        try
        {
            string sourceLanguage = TranslationLanguages.NormalizeSourceLanguage(cfg.TranslationSourceLanguage);
            string targetLanguage = TranslationLanguages.NormalizeTargetLanguage(cfg.TranslationTargetLanguage);
            IReadOnlyList<TranslatedCue> buffered = _translationSession?.GetBufferedCuesSnapshot() ?? [];
            bool useOcr = cfg.TranslationInputMode == TranslationInputMode.BurnedSubtitleOcr;
            if (useOcr)
            {
                try { ocr = HardsubOcrTranslator.FromModelManager(new OcrModelManager(), sourceLanguage); }
                catch (Exception ex) when (ex is FileNotFoundException or InvalidOperationException)
                { ocr = null; }
            }
            else
            {
                var models = new WhisperModelManager();
                if (models.ResolveAvailableModelPath(cfg.TranslationModel) is { } modelPath)
                {
                    string? vadPath = models.IsVadModelInstalled() ? models.GetVadModelPath() : null;
                    whisper = new WhisperChineseTranslator(modelPath, vadPath, cfg.TranslationUseVulkan,
                        glossaryPrompt: cfg.TranslationGlossaryPrompt, sourceLanguage: sourceLanguage,
                        translateToEnglish: false, normalizeQuietSpeech: cfg.TranslationEnhancedAudio);
                }
            }
            bool sameMedia = CurrentMediaItem is not null && string.Equals(CurrentMediaItem.FilePath, mediaPath, StringComparison.OrdinalIgnoreCase);
            if (ocr is null && whisper is null && (!sameMedia || buffered.Count == 0))
            { UiDispatcher.Post(_uiDispatch, () => ShowOsd("Install Whisper or OCR models in Sub & Dub Studio (or buffer cues first) to pre-process this video")); return; }
            if ((ocr is not null || whisper is not null) && !string.Equals(sourceLanguage, targetLanguage, StringComparison.OrdinalIgnoreCase))
                translator = WhisperLiveTranslationSessionFactory.CreateSecondaryTranslator(cfg);
            var progress = new Progress<VideoDubPreprocessProgress>(p =>
            {
                UiDispatcher.Post(_uiDispatch, () => { double stages = Math.Max(1, p.StageCount); DubPreprocessProgressPercent = ((p.StageIndex - 1) + Math.Clamp(p.PercentComplete, 0, 100) / 100.0) / stages * 100.0; DubPreprocessStatusText = p.StatusText; StatusText = p.StatusText; });
            });
            var options = new VideoDubPreprocessOptions(mediaPath, duration, sourceLanguage, targetLanguage, cfg.DubbingBackend, string.IsNullOrWhiteSpace(cfg.DubbingVoiceId) ? null : cfg.DubbingVoiceId, string.IsNullOrWhiteSpace(cfg.DubbingRefAudioPath) ? null : cfg.DubbingRefAudioPath, cfg.TranslationGlossaryPrompt, EnableCinemaRewrite: cfg.DubbingPreprocessCinemaRewrite, AutoExtractGlossary: cfg.DubbingAutoExtractGlossary, EnableVocalSeparation: cfg.DubbingEnableVocalSeparation, EnableSpeakerDiarization: cfg.DubbingEnableSpeakerDiarization, EnablePerSpeakerCloning: cfg.DubbingEnablePerSpeakerCloning);
            var audioExtractor = whisper is null ? null : new FfmpegAudioExtractor();
            var result = await new VideoDubPreprocessor().PreprocessAsync(options, async (start, length, innerCt) =>
            {
                if (ocr is not null) return (await ocr.ExtractCuesFromChunkAsync(mediaPath, start, length, start + length >= duration, innerCt).ConfigureAwait(false)).Cues;
                return buffered.Where(c => c.Start < start + length && c.End > start).ToArray();
            }, translator, provider, _dubPackStore, progress, token,
                vocalSeparator: cfg.DubbingEnableVocalSeparation ? ExternalVocalSeparator.CreateDefault(cfg.DubbingVocalSeparatorPath) : null,
                diarizer: cfg.DubbingEnableSpeakerDiarization ? new SpeakerDiarizationService() : null,
                extractChunkCuesWithAudioAsync: whisper is null ? null : async (start, length, vocalsPath, innerCt) =>
                {
                    float[] pcm = await audioExtractor!.ExtractPcm16kMonoAsync(vocalsPath ?? mediaPath, start, length,
                        ffmpegStreamIndex: null, speechFilter: cfg.TranslationSpeechFilter,
                        enhancedVoice: cfg.TranslationEnhancedAudio, innerCt).ConfigureAwait(false);
                    return await whisper.TranslateChunkAsync(pcm, start, innerCt).ConfigureAwait(false);
                }).ConfigureAwait(false);
            UiDispatcher.Post(_uiDispatch, () => { if (sameMedia) TryHydrateDubPackForActiveMedia(); ShowOsd($"Pre-processed dub pack ready ({result.Manifest.Cues.Count} cues)"); });
        }
        finally
        {
            if (whisper is not null) await whisper.DisposeAsync().ConfigureAwait(false);
            if (ocr is not null) await ocr.DisposeAsync().ConfigureAwait(false);
            if (translator is not null) await translator.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void RestoreOriginalAudioTrackIfSwapped()
    {
        if (_externalBgmTrackId is not { } track) return;
        long original = _originalAidBeforeBgmSwap ?? 0;
        _externalBgmTrackId = _originalAidBeforeBgmSwap = null;
        _originalStreamBeforeBgmSwap = null;
        _externalBgmMediaPath = _externalBgmStemPath = null;
        if (Playback.Engine is MpvPlaybackEngine engine)
            engine.InnerPlayer.RemoveExternalAudioAndRestore(track, original);
        UpdateDubbingSettings(_configService.GetSnapshot());
    }

    private void SyncInstrumentalTrack(AppConfig cfg, string mediaPath, string? stem)
    {
        if (!_mediaLoadedForBgm || !cfg.DubbingUseSeparatedBgmInPlayer || !IsDubbingAudioActive ||
            stem is null || Playback.Engine is not MpvPlaybackEngine engine)
        {
            RestoreOriginalAudioTrackIfSwapped();
            return;
        }
        var player = engine.InnerPlayer;
        if (_externalBgmTrackId.HasValue && _externalBgmMediaPath == mediaPath && _externalBgmStemPath == stem) return;
        RestoreOriginalAudioTrackIfSwapped();
        long original = player.GetCurrentAudioTrackId();
        int? stream = Playback.GetActiveAudioStreamIndex();
        if (!player.TryAddAndSelectExternalAudioTrack(stem, out long track)) return;
        _originalAidBeforeBgmSwap = original;
        _originalStreamBeforeBgmSwap = stream;
        _externalBgmTrackId = track;
        _externalBgmMediaPath = mediaPath;
        _externalBgmStemPath = stem;
        UpdateDubbingSettings(cfg);
    }

    public void TryHydrateDubPackForActiveMedia()
    {
        if (_dubbingCoordinator is null || CurrentMediaItem is not { IsImage: false, IsDocument: false } item || !File.Exists(item.FilePath)) return;
        var cfg = _configService.GetSnapshot();
        string backend = _activeDubbingBackend.Length == 0 ? cfg.DubbingBackend : _activeDubbingBackend;
        string targetLang = TranslationLanguages.NormalizeTargetLanguage(cfg.TranslationTargetLanguage);
        string dir = _dubPackStore.GetPackDirectory(item.FilePath, targetLang, backend, cfg.DubbingVoiceId);
        if (!_dubPackStore.TryLoadManifest(dir, out DubPackManifest? manifest) || manifest is null)
        {
            RestoreOriginalAudioTrackIfSwapped();
            return;
        }
        var loaded = _dubPackStore.LoadReadyClips(dir, manifest);
        if (loaded.ReadyClips.Count == 0)
        {
            RestoreOriginalAudioTrackIfSwapped();
            return;
        }
        LiveTranscriptCues.ReplaceAll(loaded.Cues.Select(c => new LiveTranscriptEntry(c.Start, c.End, DisplayFormatHelper.FormatDuration(c.Start.TotalSeconds), c.EnglishText, c.SourceText)).ToArray());
        TranslationBufferedStartSeconds = 0; TranslationBufferedEndSeconds = manifest.DurationSeconds;
        OnPropertyChanged(nameof(TranslationBufferedStartSeconds)); OnPropertyChanged(nameof(TranslationBufferedEndSeconds));
        int ready = _dubbingCoordinator.HydrateFromPack(loaded.Cues, loaded.ReadyClips);
        SyncInstrumentalTrack(cfg, item.FilePath, ready > 0 ? _dubPackStore.ResolveStemPaths(dir, manifest).InstrumentalPath : null);
        ShowOsd($"Loaded pre-processed dub pack ({ready} cues ready)");
    }

    public async Task MuxDubbedVideoToFileAsync(string outputPath, CancellationToken ct = default)
    {
        var cfg = _configService.GetSnapshot();
        if (CurrentMediaItem is not { IsImage: false, IsDocument: false } item) { ShowOsd("Open a video first"); return; }

        IDubbingTtsProvider? temporaryProvider = null;
        try
        {
            IDubbingTtsProvider provider;
            if (_dubbingProvider is not null)
                provider = _dubbingProvider;
            else
            {
                provider = temporaryProvider = CreateDubbingProvider(cfg, out var fallbackNote);
                if (!string.IsNullOrWhiteSpace(fallbackNote)) StatusText = fallbackNote;
            }

            var cache = _dubClipCache ?? new DubbingClipCache();
            string targetLanguage = TranslationLanguages.NormalizeTargetLanguage(cfg.TranslationTargetLanguage);
            string backend = _activeDubbingBackend.Length == 0 ? cfg.DubbingBackend : _activeDubbingBackend;
            string? voiceId = string.IsNullOrWhiteSpace(cfg.DubbingVoiceId) ? null : cfg.DubbingVoiceId;
            string? referenceAudioPath = string.IsNullOrWhiteSpace(cfg.DubbingRefAudioPath) ? null : cfg.DubbingRefAudioPath;
            IReadOnlyList<TranslatedCue>? cues = null;
            string packDir = _dubPackStore.GetPackDirectory(item.FilePath, targetLanguage, backend, voiceId);
            string? instrumentalPath = null;
            if (_dubPackStore.TryLoadManifest(packDir, out DubPackManifest? manifest) && manifest is { Cues.Count: > 0 })
            {
                instrumentalPath = _dubPackStore.ResolveStemPaths(packDir, manifest).InstrumentalPath;
                var loaded = _dubPackStore.LoadReadyClips(packDir, manifest);
                cues = loaded.Cues;
                var voices = manifest.SpeakerVoiceMap is { Count: > 0 } ? manifest.SpeakerVoiceMap
                    : VoiceCatalog.BuildSpeakerVoiceMap(loaded.Cues, provider.BackendName, targetLanguage, voiceId);
                foreach (TranslatedCue cue in loaded.Cues)
                {
                    if (!loaded.ReadyClips.TryGetValue(LiveDubbingCoordinator.ComputeCueKey(cue, targetLanguage), out var ready)) continue;
                    string speechText = targetLanguage.StartsWith("vi", StringComparison.OrdinalIgnoreCase)
                        ? VietnameseSpeechNormalizer.NormalizeForSpeech(cue.EnglishText) : cue.EnglishText;
                    string resolvedVoice = cue.SpeakerId is not null && voices.TryGetValue(cue.SpeakerId, out string? mapped)
                        ? mapped : VoiceCatalog.ResolveVoiceId(targetLanguage, voiceId);
                    string key = DubbingClipCache.ComputeKey(provider.BackendName, resolvedVoice, targetLanguage, speechText, 1.0, referenceAudioPath);
                    cache.Register(key, ready.AudioPath);
                }
            }

            IReadOnlyList<TranslatedCue> buffered = _translationSession?.GetBufferedCuesSnapshot() ?? [];
            IReadOnlyList<TranslatedCue> live = LiveTranscriptCues.Select(c => new TranslatedCue(c.Start, c.End, c.Text, c.SourceText)).ToArray();
            cues ??= buffered.Count >= live.Count ? buffered : live;
            if (cues.Count == 0) { ShowOsd("No translated cues available"); return; }

            double durationSeconds = Playback.Duration;
            string? partialNote = null;
            if (durationSeconds > 30 && cues.Max(c => c.End.TotalSeconds) < durationSeconds * 0.8)
            {
                string end = TimeSpan.FromSeconds(Math.Max(0, cues.Max(c => c.End.TotalSeconds))).ToString(@"mm\:ss", CultureInfo.InvariantCulture);
                partialNote = $"Saving partial dub (00:00–{end} of full video); run Pre-process first for full-video dub";
                StatusText = partialNote;
            }

            var options = new DubbedAudioExportOptions(targetLanguage, voiceId, cfg.DubbingMaxSpeed, 1.0, referenceAudioPath, TotalDuration: durationSeconds > 0 ? TimeSpan.FromSeconds(durationSeconds) : null, SpeakerVoiceMap: manifest?.SpeakerVoiceMap);
            await new VideoDubPreprocessor().MuxDubbedVideoAsync(item.FilePath, cues, provider, cache, options, outputPath, new Progress<(int Done, int Total, string Status)>(p => StatusText = p.Status), ct, instrumentalPath).ConfigureAwait(true);
            if (partialNote is not null) StatusText = partialNote;
            ShowOsd("Dubbed video saved");
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { ShowOsd($"Video remux failed: {ex.Message}"); }
        finally
        {
            if (temporaryProvider is not null) await temporaryProvider.DisposeAsync().ConfigureAwait(true);
        }
    }

    public void SetDubbingOutputMode(string mode) => _configService.Update(c => c.DubbingOutputMode = mode);
    public void SetDubbingDuckLevel(int percent) => _configService.Update(c => c.DubbingDuckLevelPercent = Math.Clamp(percent, 0, 100));
    public void SetDubbingVoiceId(string voiceId) => _configService.Update(c => c.DubbingVoiceId = voiceId ?? string.Empty);
    public void SetDubbingVolumePercent(int percent) => _configService.Update(c => c.DubbingVolumePercent = Math.Clamp(percent, 0, 200));

    /// <summary>Shows a brief HUD overlay banner.</summary>
    public void ShowOsd(string message)
    {
        OsdText = message;
        IsOsdVisible = true;
        if (_osdTimer is not null)
        {
            _osdTimer.Stop();
            _osdTimer.Start();
        }
    }

    /// <summary>Opens command-line or dropped files/folders and starts playback cleanly.</summary>
    public async Task OpenPathsAsync(IEnumerable<string> rawPaths, bool autoplayFirst = true, CancellationToken ct = default, bool append = false)
    {
        ArgumentNullException.ThrowIfNull(rawPaths);
        var paths = rawPaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim().Trim('"'))
            .ToList();
        if (paths.Count == 0)
        {
            return;
        }

        _scanCts?.Cancel();
        _scanCts?.Dispose();
        _scanCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var scanCt = _scanCts.Token;
        IsScanning = true;

        if (paths.Count == 1 && await Task.Run(() => Directory.Exists(paths[0]), scanCt).ConfigureAwait(true))
        {
            try
            {
                await OpenFolderAsync(paths[0], autoplayFirst: autoplayFirst, ct: ct).ConfigureAwait(true);
            }
            finally
            {
                IsScanning = false;
            }
            return;
        }

        static bool IsPlaylistFile(string path) =>
            (Path.GetExtension(path).Equals(".m3u", StringComparison.OrdinalIgnoreCase) ||
             Path.GetExtension(path).Equals(".m3u8", StringComparison.OrdinalIgnoreCase));

        if (paths.Count == 1 && IsPlaylistFile(paths[0]) &&
            await Task.Run(() => File.Exists(paths[0]), scanCt).ConfigureAwait(true))
        {
            _probeCts?.Cancel();
            CurrentFolderPath = string.Empty;
            _folderWatcher.UnwatchAll();
            IsScanning = true;

            try
            {
                await Playlist.LoadPlaylistAsync(paths[0], scanCt).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            finally
            {
                IsScanning = false;
            }

            if (scanCt.IsCancellationRequested || _disposed != 0)
            {
                return;
            }

            RecordRecentPlaylist(paths[0]);
            ThumbnailGridRefreshRequested?.Invoke();
            StatusText = Playlist.ItemCountText;
            ShowOsd($"Playlist loaded: {Path.GetFileName(paths[0])} ({Playlist.Model.Count})");
            StartPlaylistMetadataPipeline(folderPath: null);
            if (autoplayFirst && Playlist.Model.Count > 0)
            {
                Playlist.PlayAt(0);
                await AwaitPendingPlayAsync().ConfigureAwait(true);
            }

            return;
        }

        try
        {
            IProgress<int> addProgress = new Progress<int>(count =>
            {
                if (count == 0 || count % 256 == 0)
                {
                    StatusText = $"Adding {count:n0} files...";
                }
            });
            IReadOnlyList<PlaylistItem> collected = await Task.Run(() =>
            {
                var result = new List<PlaylistItem>();
                var candidates = new List<string>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var input in paths.Select(Path.GetFullPath))
                {
                    scanCt.ThrowIfCancellationRequested();
                    var inputInfo = new FileInfo(input);
                    if (IsPlaylistFile(input) && inputInfo.Exists)
                    {
                        foreach (var entry in Playlist.ReadPlaylistEntries(input, verifyExists: false))
                        {
                            if (seen.Add(entry)) candidates.Add(entry);
                        }
                    }
                    else if (inputInfo.Exists && SupportedExtensions.IsSupported(input))
                    {
                        if (seen.Add(input)) candidates.Add(input);
                    }
                    else if (Directory.Exists(input))
                    {
                        foreach (var discovered in _scannerService.ScanFolder(input, recursive: false))
                        {
                            if (seen.Add(discovered)) candidates.Add(discovered);
                        }
                    }
                    addProgress.Report(candidates.Count);
                }

                var deferStats = candidates.Count > 10_000 && Playlist.SortMode is
                    SortMode.NameAsc or SortMode.NameDesc or SortMode.Manual or
                    SortMode.DurationAsc or SortMode.DurationDesc or
                    SortMode.ResolutionAsc or SortMode.ResolutionDesc;
                var resolved = new PlaylistItem?[candidates.Count];
                if (deferStats)
                {
                    for (var i = 0; i < candidates.Count; i++)
                    {
                        if ((i & 255) == 0) scanCt.ThrowIfCancellationRequested();
                        resolved[i] = new PlaylistItem(candidates[i], 0);
                    }
                }
                else
                {
                    var options = new ParallelOptions
                    {
                        CancellationToken = scanCt,
                        MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8)
                    };
                    Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(0, candidates.Count), options, range =>
                    {
                        for (var i = range.Item1; i < range.Item2; i++)
                        {
                            if ((i & 255) == 0) scanCt.ThrowIfCancellationRequested();
                            var info = new FileInfo(candidates[i]);
                            if (info.Exists)
                            {
                                resolved[i] = new PlaylistItem(candidates[i], info.Length)
                                {
                                    LastModifiedUtc = info.LastWriteTimeUtc
                                };
                            }
                        }
                    });
                }

                foreach (var item in resolved)
                {
                    if (item is not null) result.Add(item);
                }
                addProgress.Report(result.Count);
                return result;
            }, scanCt).ConfigureAwait(true);

        if (collected.Count == 0 && paths.Count == 1 && Uri.TryCreate(paths[0], UriKind.Absolute, out _))
        {
            await OpenStreamUrlAsync(paths[0]).ConfigureAwait(true);
            return;
        }

        if (collected.Count == 0)
        {
            return;
        }

        if (paths.Count > 1)
        {
            ResetFolderContext();
        }

        if (append)
            await Playlist.AddItemsAsync(collected, ct).ConfigureAwait(true);
        else
            await Playlist.SetItemsAsync(collected, ct).ConfigureAwait(true);
        ThumbnailGridRefreshRequested?.Invoke();
        StartPlaylistMetadataPipeline(folderPath: null);
        if (autoplayFirst && Playlist.Model.Count > 0)
        {
            Playlist.PlayAt(0);
            await AwaitPendingPlayAsync().ConfigureAwait(true);
        }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            IsScanning = false;
        }
    }

    /// <summary>Opens a stream URL directly in libmpv.</summary>
    public async Task OpenStreamUrlAsync(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        ResetFolderContext();
        var item = new PlaylistItem(url, 0);
        Playlist.SetItems([item]);
        await PlayItemAsync(item).ConfigureAwait(true);
    }

    /// <summary>Opens <paramref name="folderPath"/> with parent-folder nested subfolder grouping enabled.</summary>
    public async Task OpenParentFolderWithSubfoldersAsync(string folderPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
        {
            return;
        }

        _suppressGroupingRescan = true;
        try
        {
            Playlist.GroupByParentFolder = true;
        }
        finally
        {
            _suppressGroupingRescan = false;
        }

        await OpenFolderAsync(folderPath, autoplayFirst: false, ct: ct).ConfigureAwait(true);
    }

    /// <summary>Scans a folder incrementally without calling ffprobe eagerly.</summary>
    public async Task OpenFolderAsync(
        string folderPath,
        string? selectedFileToPlay = null,
        bool autoplayFirst = false,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
        {
            return;
        }

        bool includeSubfolders = Playlist.GroupByParentFolder;
        _scanCts?.Cancel();
        _scanCts?.Dispose();
        _scanCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var scanCt = _scanCts.Token;

        _probeCts?.Cancel();
        CurrentFolderPath = folderPath;
        _folderWatcher.WatchSingleFolder(folderPath, includeSubdirectories: includeSubfolders);
        IsScanning = true;
        StatusText = $"Scanning {folderPath}...";

        try
        {
            var allItems = new List<PlaylistItem>();
            await Task.Run(() => _scannerService.ScanPathsWithLengthsAsync(
                [folderPath],
                batchSize: 120,
                onBatch: (batchFiles, _) =>
                {
                    foreach (var (fullPath, length) in batchFiles)
                    {
                        allItems.Add(new PlaylistItem(fullPath, length));
                    }

                    return Task.CompletedTask;
                },
                progress: new Progress<MediaScanProgress>(p => StatusText = $"Scanning {p.FilesFound:n0} files..."),
                ct: scanCt,
                recursive: includeSubfolders), scanCt).ConfigureAwait(true);

            if (scanCt.IsCancellationRequested)
            {
                return;
            }

            await Playlist.SetFolderItemsAsync(folderPath, allItems, scanCt).ConfigureAwait(true);
            ThumbnailGridRefreshRequested?.Invoke();
            StatusText = Playlist.ItemCountText;

            StartPlaylistMetadataPipeline(folderPath);

            if (!string.IsNullOrWhiteSpace(selectedFileToPlay))
            {
                var idx = Playlist.FindIndexByPath(selectedFileToPlay);
                if (idx < 0 && File.Exists(selectedFileToPlay) && SupportedExtensions.IsSupported(selectedFileToPlay))
                {
                    Playlist.AddItems([DisplayFormatHelper.CreatePlaylistItem(selectedFileToPlay)]);
                    idx = Playlist.FindIndexByPath(selectedFileToPlay);
                }

                if (idx >= 0)
                {
                    Playlist.PlayAt(idx);
                    await AwaitPendingPlayAsync().ConfigureAwait(true);
                }
            }
            else if (autoplayFirst && Playlist.Model.Count > 0)
            {
                Playlist.PlayAt(0);
                await AwaitPendingPlayAsync().ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            IsScanning = false;
        }
    }

    /// <summary>Plays a <see cref="PlaylistItem"/> cleanly, stopping any prior live translation session first.</summary>
    public async Task PlayItemAsync(PlaylistItem item)
    {
        ArgumentNullException.ThrowIfNull(item);

        _playItemCts?.Cancel();
        _playItemCts?.Dispose();
        var itemCts = new CancellationTokenSource();
        _playItemCts = itemCts;
        var itemCt = itemCts.Token;
        var requestGeneration = Interlocked.Increment(ref _playRequestGeneration);
        var wasTranslationActive = _stickyTranslationIntent || IsLiveTranslationEnabled || _translationSession is not null;
        var keepTranslationAcrossVideos = wasTranslationActive && _configService.GetSnapshot().TranslationKeepEnabledAcrossVideos;
        if (keepTranslationAcrossVideos)
        {
            _stickyTranslationIntent = true;
        }

        await SaveActivePlaybackPositionAsync().ConfigureAwait(true);
        await StopTranslationSessionAsync().ConfigureAwait(true);
        _dubbingCoordinator?.ResetForNewMedia();
        DubReadinessSpans = [];
        TranslationBufferedStartSeconds = 0;
        TranslationBufferedEndSeconds = 0;
        DubReadinessSummaryText = "Dub readiness unavailable";
        OnPropertyChanged(nameof(DubReadinessSpans));
        OnPropertyChanged(nameof(TranslationBufferedStartSeconds));
        OnPropertyChanged(nameof(TranslationBufferedEndSeconds));
        OnPropertyChanged(nameof(DubReadinessSummaryText));

        if (itemCt.IsCancellationRequested ||
            requestGeneration != Volatile.Read(ref _playRequestGeneration) ||
            _disposed != 0)
        {
            return;
        }

        _mediaLoadedForBgm = false;
        RestoreOriginalAudioTrackIfSwapped();
        _pendingResumePositionSeconds = null;
        IsThumbnailGridVisible = false;

        bool treatAsPhoto = item.IsImage ||
                            (string.Equals(Path.GetExtension(item.FilePath), ".gif", StringComparison.OrdinalIgnoreCase) &&
                             MediaProbeService.LooksLikeWebP(item.FilePath));

        if (item.IsDocument)
        {
            if (Playback.HasActiveMedia)
            {
                Playback.Stop();
            }

            ClearOverlaySafely();
            if (IsPhotoMode)
            {
                IsPhotoMode = false;
                PhotoCleared?.Invoke();
            }

            IsPdfMode = true;
            CurrentMediaItem = item;
            Playlist.SyncCurrentItem(item.FilePath, item);
            PdfLoadRequested?.Invoke(item.FilePath);
            StatusText = item.FileName;
            return;
        }

        if (treatAsPhoto)
        {
            if (Playback.HasActiveMedia)
            {
                Playback.Stop();
            }

            ClearOverlaySafely();
            if (IsPdfMode)
            {
                IsPdfMode = false;
                PdfCleared?.Invoke();
            }

            IsPhotoMode = true;
            CurrentMediaItem = item;
            Playlist.SyncCurrentItem(item.FilePath, item);
            var siblingImages = Playlist.Model.Items
                .Where(x => x.IsImage)
                .Select(x => x.FilePath)
                .ToList();
            PhotoLoadRequested?.Invoke(item.FilePath, siblingImages);
            StatusText = item.FileName;
            return;
        }

        if (IsPhotoMode)
        {
            IsPhotoMode = false;
            PhotoCleared?.Invoke();
        }

        if (IsPdfMode)
        {
            IsPdfMode = false;
            PdfCleared?.Invoke();
        }

        CurrentMediaItem = item;
        Playlist.SyncCurrentItem(item.FilePath, item);

        string playableTarget = item.FilePath;
        if (SupportedExtensions.IsLoopingAnimation(item.FilePath) &&
            string.Equals(Path.GetExtension(item.FilePath), ".gifv", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                playableTarget = await ResolveGifvPlayableTargetAsync(item.FilePath, itemCt).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception)
            {
                playableTarget = item.FilePath;
            }
        }
        else if (Uri.TryCreate(item.FilePath, UriKind.Absolute, out Uri? streamUri) &&
                 (streamUri.Scheme == Uri.UriSchemeHttp || streamUri.Scheme == Uri.UriSchemeHttps) &&
                 string.Equals(Path.GetExtension(streamUri.AbsolutePath), ".gifv", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                playableTarget = await GifvSourceResolver.ResolveStreamUrlAsync(item.FilePath, itemCt).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception)
            {
                playableTarget = item.FilePath;
            }
        }

        try
        {
            var resumePos = await _libraryStore.GetPlaybackPositionAsync(item.FilePath, itemCt).ConfigureAwait(true);
            if (itemCt.IsCancellationRequested ||
                requestGeneration != Volatile.Read(ref _playRequestGeneration) ||
                _disposed != 0)
            {
                return;
            }

            var itemDur = item.Duration ?? 0d;
            if (resumePos > 3.0 && (itemDur <= 0 || resumePos < itemDur - 5.0))
            {
                _pendingResumePositionSeconds = resumePos;
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception)
        {
        }

        if (itemCt.IsCancellationRequested ||
            requestGeneration != Volatile.Read(ref _playRequestGeneration) ||
            _disposed != 0)
        {
            return;
        }

        bool shouldLoop = SupportedExtensions.IsLoopingAnimation(item.FilePath) ||
                          SupportedExtensions.IsLoopingAnimation(playableTarget);
        Playback.LoadMedia(playableTarget, forceLoop: shouldLoop);
        StatusText = item.FileName;

        // Auto-start is deferred until MediaLoaded, after the resume seek and audio stream discovery.
    }

    private static Task<string> ResolveGifvPlayableTargetAsync(string filePathOrUrl, CancellationToken ct)
    {
        if (File.Exists(filePathOrUrl))
        {
            var localResolution = GifvSourceResolver.ResolveLocalFile(filePathOrUrl);
            return Task.FromResult(localResolution.PlayableSource);
        }

        return GifvSourceResolver.ResolveStreamUrlAsync(filePathOrUrl, ct);
    }

    private Task AwaitPendingPlayAsync()
    {
        var task = _activePlayTask;
        return task is null || task.IsCompleted ? Task.CompletedTask : task;
    }

    /// <summary>Plays the next item in the playlist.</summary>
    public void PlayNext(bool fromEndOfFile = false) => Playlist.Next(fromEndOfFile);

    /// <summary>Plays the previous item in the playlist.</summary>
    public void PlayPrevious() => Playlist.Previous();

    /// <summary>Stops active playback, stops live translation, clears ASS overlay, and resets to idle.</summary>
    public void StopPlayback() => _ = StopPlaybackAsync();

    /// <summary>Asynchronously stops active live translation, clears ASS overlay, and unlocks playing media.</summary>
    public async Task StopPlaybackAsync()
    {
        await SaveActivePlaybackPositionAsync().ConfigureAwait(true);
        await StopTranslationSessionAsync().ConfigureAwait(true);

        _mediaLoadedForBgm = false;
        RestoreOriginalAudioTrackIfSwapped();
        Playback.Stop();
        ClearOverlaySafely();

        if (IsPhotoMode)
        {
            IsPhotoMode = false;
            PhotoCleared?.Invoke();
        }

        if (IsPdfMode)
        {
            IsPdfMode = false;
            PdfCleared?.Invoke();
        }

        CurrentMediaItem = null;
        StatusText = "Stopped";
    }

    /// <summary>Toggles offline live ZH-to-EN subtitle translation for the active media item.</summary>
    public async Task ToggleLiveTranslationAsync()
    {
        if (IsLiveTranslationEnabled ||
            (_stickyTranslationIntent &&
             (CurrentMediaItem is { IsImage: true } or { IsDocument: true })))
        {
            _stickyTranslationIntent = false;
            if (IsLiveTranslationEnabled)
            {
                await StopTranslationSessionAsync().ConfigureAwait(true);
            }
            ShowOsd("Live Translation: Off");
            return;
        }

        _stickyTranslationIntent = true;
        var initialPos = TimeSpan.FromSeconds(Math.Max(0, Playback.Position));
        await StartLiveTranslationForCurrentMediaAsync(initialPos).ConfigureAwait(true);
    }

    private async Task StartLiveTranslationForCurrentMediaAsync(TimeSpan initialPosition)
    {
        if (CurrentMediaItem is null || CurrentMediaItem.IsImage || CurrentMediaItem.IsDocument)
        {
            LiveTranslationStatusText = "Video required";
            ShowOsd("Open a video to start live translation");
            return;
        }

        var generation = Interlocked.Increment(ref _translationGeneration);
        await _translationLifecycleGate.WaitAsync().ConfigureAwait(true);
        try
        {
            if (generation != Volatile.Read(ref _translationGeneration) || _disposed != 0)
            {
                return;
            }

            _translationStartCts?.Cancel();
            _translationStartCts?.Dispose();
            _translationStartCts = new CancellationTokenSource();
            var startCt = _translationStartCts.Token;

        var cfg = _configService.GetSnapshot();
        var targetItem = CurrentMediaItem;
        var audioStreamIndex = _externalBgmTrackId.HasValue ? _originalStreamBeforeBgmSwap : Playback.GetActiveAudioStreamIndex();
        var playbackSpeed = Playback.Speed;

        IsLiveTranslationEnabled = true;
        LiveTranslationErrorTooltip = null;
        SetLiveTranslationStatsTooltip(null);
        LiveTranslationStatusText = "Loading model...";

            ILiveTranslationSession? session = null;
            try
            {
            var (createdSession, unavailableReason) = await _translationFactory
                .CreateAsync(cfg, _overlayTarget, audioStreamIndex, playbackSpeed, startCt)
                .ConfigureAwait(true);
            session = createdSession;

            if (startCt.IsCancellationRequested ||
                generation != Volatile.Read(ref _translationGeneration) ||
                !IsLiveTranslationEnabled ||
                !ReferenceEquals(CurrentMediaItem, targetItem) ||
                _disposed != 0)
            {
                if (session is not null)
                {
                    await CleanupSessionAsync(session).ConfigureAwait(true);
                }

                if (ReferenceEquals(_translationSession, null) &&
                    !startCt.IsCancellationRequested &&
                    generation == Volatile.Read(ref _translationGeneration))
                {
                    IsLiveTranslationEnabled = false;
                    LiveTranslationStatusText = "Off";
                    LiveTranslationErrorTooltip = null;
                    SetLiveTranslationStatsTooltip(null);
                }

                ClearOverlaySafely();
                return;
            }

            if (session is null)
            {
                IsLiveTranslationEnabled = false;
                LiveTranslationStatusText = "No model installed";
                LiveTranslationErrorTooltip = unavailableReason;
                StatusText = unavailableReason ?? "No Whisper model installed";
                ShowOsd(StatusText);
                return;
            }

            _translationSession = session;
            Playback.Engine.SetSubtitleVisibility(false);
            _activeTranslationModel = cfg.TranslationModel;
            _activeTranslationUseVulkan = cfg.TranslationUseVulkan;
            _activeTranslationAudioStreamIndex = audioStreamIndex;
            _activeTranslationSpeechFilter = cfg.TranslationSpeechFilter;
            _activeTranslationEnhancedAudio = cfg.TranslationEnhancedAudio;
            _activeTranslationSourceLanguage = TranslationLanguages.NormalizeSourceLanguage(cfg.TranslationSourceLanguage);
            _activeTranslationTargetLanguage = TranslationLanguages.NormalizeTargetLanguage(cfg.TranslationTargetLanguage);
            _activeTranslationInputMode = cfg.TranslationInputMode;
            _activeTranslationSecondaryBackend = cfg.TranslationSecondaryBackend;
            _activeTranslationPivotMode = cfg.TranslationPivotMode;
            _activeTranslationLlmEndpoint = cfg.TranslationLlmEndpoint ?? string.Empty;
            _activeTranslationLlmModel = cfg.TranslationLlmModel ?? string.Empty;
            _activeTranslationLlmKey = cfg.TranslationLlmKey ?? string.Empty;
            _activeTranslationGlossary = WhisperChineseTranslator.SanitizeUtf8GlossaryPrompt(cfg.TranslationGlossaryPrompt);
            _secondaryTranslationWarning = null;
            OnPropertyChanged(nameof(LiveTranslationBadgeTooltip));
            _activeTranslationRuntime = session.ActiveRuntime;
            session.TranslationError += OnTranslationSessionError;
            session.MetricsUpdated += OnTranslationMetricsUpdated;
            session.CuesUpdated += OnTranslationCuesUpdated;
            session.SecondaryStatusChanged += OnSecondaryTranslationStatusChanged;
            LiveTranslationStatusText = "Starting...";

            var durationSeconds = Playback.Duration > 0
                ? Playback.Duration
                : targetItem.Duration ?? 0d;
            TimeSpan? mediaDuration = durationSeconds > 0 ? TimeSpan.FromSeconds(durationSeconds) : null;

            await session.StartAsync(targetItem.FilePath, initialPosition, mediaDuration, startCt).ConfigureAwait(true);

            if (startCt.IsCancellationRequested ||
                generation != Volatile.Read(ref _translationGeneration) ||
                !ReferenceEquals(_translationSession, session))
            {
                if (ReferenceEquals(_translationSession, session))
                {
                    _translationSession = null;
                    if (generation == Volatile.Read(ref _translationGeneration))
                    {
                        IsLiveTranslationEnabled = false;
                        LiveTranslationStatusText = "Off";
                    }
                    LiveTranslationErrorTooltip = null;
                    SetLiveTranslationStatsTooltip(null);
                    UiDispatcher.Post(_uiDispatch, () => LiveTranscriptCues.Clear());
                }

                await CleanupSessionAsync(session).ConfigureAwait(true);
                ClearOverlaySafely();
                return;
            }

            if (IsPortraitVideoActive())
            {
                session.UpdateOptions(BuildLiveTranslationOptions(cfg));
            }

            _activeTranslationRuntime = session.ActiveRuntime;
            LiveTranslationStatusText = FormatActiveRuntimeBadge(session.ActiveRuntime);
            UpdateLiveTranscript(session.GetBufferedCuesSnapshot());
            ShowOsd($"Live Translation: {LiveTranslationStatusText}");
        }
            catch (OperationCanceledException)
            {
                if (generation == Volatile.Read(ref _translationGeneration) &&
                    (ReferenceEquals(_translationSession, session) || session is null))
            {
                _translationSession = null;
                IsLiveTranslationEnabled = false;
                LiveTranslationStatusText = "Off";
                LiveTranslationErrorTooltip = null;
                SetLiveTranslationStatsTooltip(null);
            }

            if (session is not null)
            {
                await CleanupSessionAsync(session).ConfigureAwait(true);
            }

            ClearOverlaySafely();
        }
            catch (Exception ex)
            {
                if (generation != Volatile.Read(ref _translationGeneration))
                {
                    if (session is not null)
                    {
                        await CleanupSessionAsync(session).ConfigureAwait(true);
                    }

                    return;
                }
            if (ReferenceEquals(_translationSession, session))
            {
                _translationSession = null;
            }

            LiveTranslationErrorTooltip = ex.Message;
            SetLiveTranslationStatsTooltip(null);
            LiveTranslationStatusText = "Translation Error";
            IsLiveTranslationEnabled = false;
            StatusText = $"Translation failed: {ex.Message}";
            ShowOsd("Live Translation failed (check tooltip / logs)");
            if (session is not null)
            {
                await CleanupSessionAsync(session).ConfigureAwait(true);
            }

            ClearOverlaySafely();
            }
        }
        finally
        {
            _translationLifecycleGate.Release();
        }
    }

    /// <summary>Stops and disposes the active live translation session and clears overlay cues immediately.</summary>
    public async Task StopTranslationSessionAsync(bool preserveErrorState = false)
    {
        Interlocked.Increment(ref _translationGeneration);
        _translationStartCts?.Cancel();
        if (!_translationLifecycleGate.Wait(0))
        {
            if (!preserveErrorState)
            {
                IsLiveTranslationEnabled = false;
                LiveTranslationStatusText = "Off";
                LiveTranslationErrorTooltip = null;
                SetLiveTranslationStatsTooltip(null);
            }

            ClearOverlaySafely();
            return;
        }

        try
        {
            var session = DetachTranslationSessionState(preserveErrorState);
            if (session is not null)
            {
                await CleanupSessionAsync(session).ConfigureAwait(true);
            }

            ClearOverlaySafely();
        }
        finally
        {
            _translationLifecycleGate.Release();
        }
    }

    private ILiveTranslationSession? DetachTranslationSessionState(bool preserveErrorState = false)
    {
        _translationStartCts?.Cancel();
        _translationStartCts?.Dispose();
        _translationStartCts = null;

        var session = _translationSession;
        _translationSession = null;
        IsLiveTranslationEnabled = false;
        ClearDubReadiness();
        if (!preserveErrorState)
        {
            _secondaryTranslationWarning = null;
            LiveTranslationStatusText = "Off";
            LiveTranslationErrorTooltip = null;
            SetLiveTranslationStatsTooltip(null);
            OnPropertyChanged(nameof(LiveTranslationBadgeTooltip));
        }

        if (session is not null)
        {
            session.TranslationError -= OnTranslationSessionError;
            session.MetricsUpdated -= OnTranslationMetricsUpdated;
            session.CuesUpdated -= OnTranslationCuesUpdated;
            session.SecondaryStatusChanged -= OnSecondaryTranslationStatusChanged;
        }

        if (!preserveErrorState && Playback.IsInitialized)
        {
            Playback.Engine.SetSubtitleVisibility(true);
        }

        return session;
    }

    /// <summary>Loads a seek-bar preview frame at <paramref name="timeSeconds"/> using the FULL active media path.</summary>
    public async Task<BitmapSource?> GetSeekPreviewBitmapAsync(double timeSeconds)
    {
        var activePath = Playback.CurrentMediaPath;
        if (string.IsNullOrWhiteSpace(activePath) || !File.Exists(activePath))
        {
            return null;
        }

        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = new CancellationTokenSource();
        var ct = _previewCts.Token;

        try
        {
            var previewImagePath = await _thumbnailService
                .GetPreviewFrameAsync(activePath, Math.Max(0, timeSeconds), ct)
                .ConfigureAwait(false);
            if (ct.IsCancellationRequested || string.IsNullOrWhiteSpace(previewImagePath))
            {
                return null;
            }

            return ImageHelper.LoadBitmap(previewImagePath, decodePixelWidth: 192);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Persists playback resume position for the current video safely to <see cref="MediaLibraryStore"/>.</summary>
    public Task SaveActivePlaybackPositionAsync()
    {
        var snapshot = CaptureActivePlaybackPosition();
        return snapshot is null
            ? Task.CompletedTask
            : PersistPlaybackPositionAsync(snapshot.Value);
    }

    private (string FilePath, double Position, double Duration)? CaptureActivePlaybackPosition()
    {
        var item = CurrentMediaItem;
        if (item is null || !item.IsVideo)
        {
            return null;
        }

        var pos = Playback.Position;
        var duration = Playback.Duration > 0 ? Playback.Duration : item.Duration ?? 0d;
        if ((duration > 10.0 && pos >= duration - 5.0) ||
            (duration > 0 && pos >= duration - 0.75))
        {
            return (item.FilePath, 0d, duration);
        }

        if (pos < 1.0)
        {
            return null;
        }

        return (item.FilePath, pos, duration);
    }

    private async Task PersistPlaybackPositionAsync((string FilePath, double Position, double Duration) snapshot)
    {
        try
        {
            await _libraryStore.SavePlaybackPositionAsync(snapshot.FilePath, snapshot.Position).ConfigureAwait(false);
            if (snapshot.Duration > 0 && _disposed == 0)
            {
                UiDispatcher.Post(_uiDispatch, () =>
                    Playlist.UpdateWatchProgress(snapshot.FilePath, snapshot.Position, snapshot.Duration));
            }
        }
        catch (Exception)
        {
        }
    }

    private void WireSubViewModels()
    {
        FolderTree.FolderSelected += folderPath => _ = OpenFolderAsync(folderPath);

        Playlist.PlayRequested += item => _activePlayTask = PlayItemAsync(item);
        Playlist.RepeatCurrentRequested += item =>
        {
            if (ReferenceEquals(CurrentMediaItem, item) && Playback.HasActiveMedia)
            {
                Playback.SeekTo(0);
                _translationSession?.OnSeeked(TimeSpan.Zero);
            }
        };
        Playlist.StopPlaybackBeforeFileActionAsync += StopPlaybackAsync;
        Playlist.PlaylistEmptied += () =>
        {
            ResetFolderContext();
            if (Playback.HasActiveMedia || IsLiveTranslationEnabled)
            {
                _ = StopPlaybackAsync();
            }
        };
        Playlist.StatusMessage += msg =>
        {
            StatusText = msg;
            ShowOsd(msg);
        };
        Playlist.SortMetadataNeeded += _ => StartPlaylistMetadataPipeline(folderPath: null);
        Playlist.PropertyChanged += (_, e) =>
        {
            if (!_suppressGroupingRescan &&
                e.PropertyName == nameof(PlaylistViewModel.GroupByParentFolder) &&
                !string.IsNullOrWhiteSpace(CurrentFolderPath) &&
                Directory.Exists(CurrentFolderPath))
            {
                _ = ReloadCurrentFolderForParentGroupingAsync(CurrentFolderPath);
            }
        };

        Playback.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PlaybackViewModel.HasActiveMedia) && !Playback.HasActiveMedia)
            {
                _mediaLoadedForBgm = false;
                RestoreOriginalAudioTrackIfSwapped();
            }
            if (e.PropertyName == nameof(PlaybackViewModel.Duration))
            {
                SyncActiveDurationMetadata();
            }
            else if (e.PropertyName == nameof(PlaybackViewModel.Speed) &&
                     _translationSession is not null &&
                     IsLiveTranslationEnabled)
            {
                _translationSession.UpdateOptions(BuildLiveTranslationOptions(_configService.GetSnapshot()));
            }

            if (e.PropertyName == nameof(PlaybackViewModel.Speed))
                UpdateDubbingSettings(_configService.GetSnapshot());
            else if (e.PropertyName == nameof(PlaybackViewModel.IsPaused))
                _dubbingCoordinator?.OnPauseChanged(Playback.IsPaused);
            else if (e.PropertyName == nameof(PlaybackViewModel.IsMuted))
                _dubbingCoordinator?.OnMuteChanged(Playback.IsMuted);
        };

        Playback.AudioTrackChanged += aid =>
        {
            if (_externalBgmTrackId == aid && _externalBgmTrackId.HasValue) return;
            if (IsLiveTranslationEnabled &&
                CurrentMediaItem is { IsImage: false, IsDocument: false } &&
                _translationSession is not null &&
                _activeTranslationInputMode != TranslationInputMode.BurnedSubtitleOcr)
            {
                var nextStream = Playback.GetActiveAudioStreamIndex();
                if (nextStream != _activeTranslationAudioStreamIndex)
                {
                    ShowOsd("Re-syncing live translation to audio track...");
                    _ = RestartLiveTranslationAsync();
                }
            }
        };

        Playback.VideoSizeChanged += (width, height) =>
        {
            if (CurrentMediaItem is { IsVideo: true } current && width > 0 && height > 0)
            {
                current.PixelWidth = width;
                current.PixelHeight = height;
                Playlist.RefreshRowMetadata([current.FilePath]);
                if (Playlist.SortMode is SortMode.ResolutionAsc or SortMode.ResolutionDesc)
                {
                    Playlist.Model.ReapplySort();
                    Playlist.RefreshPlaylistItems();
                }

                if (_disposed == 0 && File.Exists(current.FilePath))
                {
                    var entry = MediaEntryUpsert.FromPlaylistItem(current, TryGetLastWriteUtcTicks(current.FilePath));
                    _ = PersistMetadataSafelyAsync(entry);
                }
            }

            if (IsLiveTranslationEnabled && _translationSession is not null)
            {
                _translationSession.UpdateOptions(BuildLiveTranslationOptions(_configService.GetSnapshot()));
            }
        };

        Playback.PositionObserved += pos =>
        {
            _translationSession?.OnPositionChanged(TimeSpan.FromSeconds(pos));
            if (IsDubbingAudioActive && CurrentMediaItem is { IsImage: false, IsDocument: false })
                _dubbingCoordinator?.OnPositionChanged(pos);
        };

        Playback.SeekCompleted += pos =>
        {
            _translationSession?.OnSeeked(TimeSpan.FromSeconds(pos));
            if (IsDubbingAudioActive)
                _dubbingCoordinator?.OnSeeked(pos);
        };

        Playback.MediaLoaded += () =>
        {
            _mediaLoadedForBgm = true;
            if (IsLiveDubbingEnabled && CurrentMediaItem is { IsImage: false, IsDocument: false })
            {
                EnsureDubbingCoordinator(_configService.GetSnapshot());
                UpdateDubbingSettings(_configService.GetSnapshot());
                _dubbingCoordinator?.OnPauseChanged(Playback.IsPaused);
            }

            TimeSpan? resumedPosition = null;
            if (_pendingResumePositionSeconds is { } resumePos && resumePos > 3.0)
            {
                _pendingResumePositionSeconds = null;
                if (Playback.Duration <= 0 || resumePos < Playback.Duration - 5.0)
                {
                    resumedPosition = TimeSpan.FromSeconds(resumePos);
                    Playback.SeekTo(resumePos);
                    ShowOsd($"Resumed at {DisplayFormatHelper.FormatDuration(resumePos)}");
                }
            }

            if (IsLiveTranslationEnabled &&
                CurrentMediaItem is { IsImage: false, IsDocument: false } &&
                _translationSession is not null &&
                _activeTranslationInputMode != TranslationInputMode.BurnedSubtitleOcr)
            {
                var loadedStream = Playback.GetActiveAudioStreamIndex();
                if (loadedStream != _activeTranslationAudioStreamIndex)
                {
                    _ = RestartLiveTranslationAsync();
                }
            }
            else if (_stickyTranslationIntent &&
                     _configService.GetSnapshot().TranslationKeepEnabledAcrossVideos &&
                     CurrentMediaItem is { IsImage: false, IsDocument: false })
            {
                var startPosition = resumedPosition ?? TimeSpan.FromSeconds(Math.Max(0, Playback.Position));
                _ = StartLiveTranslationForCurrentMediaAsync(startPosition);
            }
            if (IsDubbingAudioActive) TryHydrateDubPackForActiveMedia();
        };

        Playback.EndOfFileReached += () => PlayNext(fromEndOfFile: true);

        _folderWatcher.FileAdded += addedPath =>
        {
            if (string.IsNullOrWhiteSpace(CurrentFolderPath) || !SupportedExtensions.IsSupported(addedPath))
            {
                return;
            }

            var folder = Path.GetDirectoryName(addedPath);
            var matchesFolder = Playlist.GroupByParentFolder
                ? PlaylistModel.IsSameOrDescendantFolder(folder, CurrentFolderPath)
                : string.Equals(folder, CurrentFolderPath, StringComparison.OrdinalIgnoreCase);
            if (!matchesFolder)
            {
                return;
            }

            CancellationToken debounceCt;
            lock (_pendingAddedPathsLock)
            {
                if (_disposed != 0)
                {
                    return;
                }

                _pendingAddedPaths.Add(addedPath);
                _fileAddedDebounceCts?.Cancel();
                _fileAddedDebounceCts?.Dispose();
                _fileAddedDebounceCts = new CancellationTokenSource();
                debounceCt = _fileAddedDebounceCts.Token;
            }

            _ = Task.Delay(250, debounceCt).ContinueWith(t =>
            {
                if (t.IsCanceled || _disposed != 0)
                {
                    return;
                }

                UiDispatcher.Post(_uiDispatch, FlushPendingAddedFiles);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        };
        _folderWatcher.FileRemoved += removedPath =>
        {
            if (string.IsNullOrWhiteSpace(CurrentFolderPath) ||
                !PlaylistModel.IsSameOrDescendantFolder(Path.GetDirectoryName(removedPath), CurrentFolderPath)) return;
            UiDispatcher.Post(_uiDispatch, () => Playlist.RemovePaths([removedPath]));
        };
        _folderWatcher.FileRenamed += (oldPath, newPath) =>
        {
            if (string.IsNullOrWhiteSpace(CurrentFolderPath)) return;
            UiDispatcher.Post(_uiDispatch, () =>
            {
                Playlist.RemovePaths([oldPath]);
                if (File.Exists(newPath) && SupportedExtensions.IsSupported(newPath))
                    Playlist.AddItems([DisplayFormatHelper.CreatePlaylistItem(newPath)]);
            });
        };
        _folderWatcher.Overflowed += () =>
        {
            if (!string.IsNullOrWhiteSpace(CurrentFolderPath) && Directory.Exists(CurrentFolderPath))
                _ = ReloadCurrentFolderForParentGroupingAsync(CurrentFolderPath);
        };
    }

    private async Task ReloadCurrentFolderForParentGroupingAsync(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath) || _disposed != 0)
        {
            return;
        }

        var includeSubfolders = Playlist.GroupByParentFolder;
        var activeItem = CurrentMediaItem;
        _scanCts?.Cancel();
        _scanCts?.Dispose();
        _scanCts = new CancellationTokenSource();
        var scanCt = _scanCts.Token;

        _folderWatcher.WatchSingleFolder(folderPath, includeSubdirectories: includeSubfolders);
        IsScanning = true;

        try
        {
            var allItems = new List<PlaylistItem>();
            await Task.Run(() => _scannerService.ScanPathsAsync(
                [folderPath],
                batchSize: 120,
                onBatch: (batchPaths, _) =>
                {
                    foreach (var p in batchPaths)
                    {
                        allItems.Add(DisplayFormatHelper.CreatePlaylistItem(p));
                    }

                    return Task.CompletedTask;
                },
                progress: new Progress<MediaScanProgress>(p => StatusText = $"Scanning {p.FilesFound:n0} files..."),
                ct: scanCt,
                recursive: includeSubfolders), scanCt).ConfigureAwait(true);

            if (scanCt.IsCancellationRequested || _disposed != 0)
            {
                return;
            }

            if (activeItem is not null &&
                !allItems.Any(i => string.Equals(i.FilePath, activeItem.FilePath, StringComparison.OrdinalIgnoreCase)))
            {
                allItems.Add(activeItem);
            }

            Playlist.SetFolderItems(folderPath, allItems);
            if (activeItem is not null)
            {
                Playlist.SyncCurrentItem(activeItem.FilePath, activeItem);
            }

            ThumbnailGridRefreshRequested?.Invoke();
            StatusText = Playlist.ItemCountText;
            StartPlaylistMetadataPipeline(folderPath);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            IsScanning = false;
        }
    }

    private void FlushPendingAddedFiles()
    {
        if (_disposed != 0)
        {
            return;
        }

        List<string> batch;
        lock (_pendingAddedPathsLock)
        {
            if (_pendingAddedPaths.Count == 0)
            {
                return;
            }

            batch = _pendingAddedPaths.ToList();
            _pendingAddedPaths.Clear();
        }

        var itemsToAdd = new List<PlaylistItem>(batch.Count);
        foreach (var path in batch)
        {
            if (Playlist.FindIndexByPath(path) < 0 && File.Exists(path))
            {
                itemsToAdd.Add(DisplayFormatHelper.CreatePlaylistItem(path));
            }
        }

        if (itemsToAdd.Count == 0)
        {
            return;
        }

        Playlist.AddItems(itemsToAdd);
        ThumbnailGridRefreshRequested?.Invoke();
        StartPlaylistMetadataPipeline(folderPath: null);
    }

    private void StartPlaylistMetadataPipeline(string? folderPath)
    {
        if (_disposed != 0)
        {
            return;
        }

        _probeCts?.Cancel();
        _probeCts?.Dispose();
        _probeCts = new CancellationTokenSource();
        var ct = _probeCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                List<string> cacheFolders = [];
                await UiDispatcher.InvokeAsync(_uiDispatch, () =>
                {
                    cacheFolders = CollectFoldersForCacheLookup(folderPath, maxFolders: 128);
                }).ConfigureAwait(false);

                if (ct.IsCancellationRequested)
                {
                    return;
                }

                if (cacheFolders.Count > 0)
                {
                    await Playlist.LoadFoldersWatchProgressAsync(cacheFolders, ct).ConfigureAwait(false);
                }

                if (ct.IsCancellationRequested)
                {
                    return;
                }

                await Playlist.HydrateMissingFileSizesAsync(ct).ConfigureAwait(false);

                List<PlaylistItem> unprobed = [];
                await UiDispatcher.InvokeAsync(_uiDispatch, () =>
                {
                    unprobed = SelectItemsToProbe();
                }).ConfigureAwait(false);

                if (ct.IsCancellationRequested || unprobed.Count == 0)
                {
                    return;
                }

                var anyUpdated = false;
                var pendingUiPaths = new List<string>(64);
                var lastUiFlushTicks = Environment.TickCount64;

                foreach (var chunk in unprobed.Chunk(16))
                {
                    if (ct.IsCancellationRequested)
                    {
                        return;
                    }

                    await _probeService.ProbeBatchAsync(chunk, ct).ConfigureAwait(false);
                    foreach (var item in chunk)
                    {
                        if ((!item.IsImage && item.Duration is > 0) || (item.PixelWidth is > 0 && item.PixelHeight is > 0))
                        {
                            anyUpdated = true;
                            pendingUiPaths.Add(item.FilePath);
                        }
                    }

                    var now = Environment.TickCount64;
                    if (pendingUiPaths.Count >= 64 || (pendingUiPaths.Count > 0 && now - lastUiFlushTicks >= 250))
                    {
                        var flush = pendingUiPaths.ToList();
                        pendingUiPaths.Clear();
                        lastUiFlushTicks = now;
                        UiDispatcher.Post(_uiDispatch, () => Playlist.RefreshRowMetadata(flush));
                    }
                }

                if (pendingUiPaths.Count > 0 && !ct.IsCancellationRequested)
                {
                    var finalFlush = pendingUiPaths.ToList();
                    UiDispatcher.Post(_uiDispatch, () => Playlist.RefreshRowMetadata(finalFlush));
                }

                if (anyUpdated && !ct.IsCancellationRequested)
                {
                    UiDispatcher.Post(_uiDispatch, () =>
                    {
                        if (Playlist.NeedsMetadataSort)
                        {
                            Playlist.Model.ReapplySort();
                            Playlist.RefreshPlaylistItems();
                        }

                        ThumbnailGridRefreshRequested?.Invoke();
                    });
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception)
            {
            }
        }, ct);
    }

    private List<string> CollectFoldersForCacheLookup(string? folderPath, int maxFolders)
    {
        var folders = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(folderPath) && seen.Add(folderPath))
        {
            folders.Add(folderPath);
            if (!Playlist.GroupByParentFolder)
            {
                return folders;
            }
        }

        foreach (var item in Playlist.Model.Items)
        {
            if (folders.Count >= maxFolders)
            {
                break;
            }

            if (!string.IsNullOrWhiteSpace(item.FolderPath) && seen.Add(item.FolderPath))
            {
                folders.Add(item.FolderPath);
            }
        }

        return folders;
    }

    private List<PlaylistItem> SelectItemsToProbe()
    {
        const int MaxUnprioritizedProbeCount = 500;

        var items = Playlist.Model.Items;
        bool probeAll = Playlist.NeedsMetadataSort;
        if (probeAll || items.Count <= MaxUnprioritizedProbeCount)
        {
            return items.Where(NeedsMetadataForPlaylist).ToList();
        }

        // For large name/size-sorted playlists, probe only a window around the active item and list head
        // so background ffprobe work and DB writes stay bounded.
        var result = new List<PlaylistItem>(MaxUnprioritizedProbeCount);
        var added = new HashSet<PlaylistItem>();

        int currentIndex = Math.Clamp(Playlist.Model.CurrentIndex, 0, items.Count - 1);
        int windowStart = Math.Max(0, currentIndex - 100);
        int windowEnd = Math.Min(items.Count - 1, currentIndex + 200);

        for (int i = windowStart; i <= windowEnd && result.Count < MaxUnprioritizedProbeCount; i++)
        {
            var item = items[i];
            if (NeedsMetadataForPlaylist(item) && added.Add(item))
            {
                result.Add(item);
            }
        }

        for (int i = 0; i < items.Count && result.Count < MaxUnprioritizedProbeCount; i++)
        {
            var item = items[i];
            if (NeedsMetadataForPlaylist(item) && added.Add(item))
            {
                result.Add(item);
            }
        }

        return result;
    }

    private static bool IsMetadataSortMode(SortMode mode) =>
        mode is SortMode.DurationAsc or SortMode.DurationDesc or SortMode.ResolutionAsc or SortMode.ResolutionDesc;

    private static bool NeedsMetadataForPlaylist(PlaylistItem item) =>
        (!item.IsImage && !item.IsDocument && item.Duration is not > 0) ||
        ((item.IsImage || item.IsVideo || item.IsDocument) && (item.PixelWidth is not > 0 || item.PixelHeight is not > 0));

    private void SyncActiveDurationMetadata()
    {
        var current = CurrentMediaItem;
        var dur = Playback.Duration;
        if (current is null || current.IsImage || current.IsDocument || !double.IsFinite(dur) || dur <= 0)
        {
            return;
        }

        if (current.Duration is > 0 && Math.Abs(current.Duration.Value - dur) <= 0.5)
        {
            return;
        }

        current.Duration = dur;
        Playlist.RefreshRowMetadata([current.FilePath]);

        var pos = Playback.Position;
        if (pos > 0)
        {
            Playlist.UpdateWatchProgress(current.FilePath, pos, dur);
        }

        if (_disposed == 0 && File.Exists(current.FilePath))
        {
            var ticks = TryGetLastWriteUtcTicks(current.FilePath);
            var entry = MediaEntryUpsert.FromPlaylistItem(current, ticks);
            _ = PersistMetadataSafelyAsync(entry);
        }
    }

    private async Task PersistMetadataSafelyAsync(MediaEntryUpsert entry)
    {
        try
        {
            await _libraryStore.UpsertMetadataAsync(entry).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    private static long TryGetLastWriteUtcTicks(string filePath)
    {
        try
        {
            return File.GetLastWriteTimeUtc(filePath).Ticks;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private void ExecuteOpenFiles()
    {
        var chosen = _filePicker();
        if (chosen is { Count: > 0 })
        {
            _ = OpenPathsAsync(chosen, autoplayFirst: true);
        }
    }

    private void ExecuteOpenFolder()
    {
        var chosen = _folderPicker();
        if (!string.IsNullOrWhiteSpace(chosen))
        {
            _ = OpenFolderAsync(chosen);
        }
    }

    private void ToggleThumbnailGrid()
    {
        IsThumbnailGridVisible = !IsThumbnailGridVisible;
        if (IsThumbnailGridVisible)
        {
            ThumbnailGridRefreshRequested?.Invoke();
        }
    }

    private void OnTranslationSessionError(Exception ex)
    {
        void ApplyError()
        {
            LiveTranslationErrorTooltip = ex.Message;
            int errorCount = Interlocked.Increment(ref _consecutiveTranslationErrors);
            if (errorCount >= 3)
            {
                LiveTranslationStatusText = "Translation Error";
                IsLiveTranslationEnabled = false;
                StatusText = $"Live translation error: {ex.Message}";
                ShowOsd("Live Translation error (see badge tooltip)");
                _ = StopTranslationSessionAsync(preserveErrorState: true);
            }
            else
            {
                LiveTranslationStatusText = $"Translation retry {errorCount}/3";
            }
        }

        UiDispatcher.Post(_uiDispatch, ApplyError);
    }

    private void OnConfigChanged(object? sender, AppConfig cfg)
    {
        if (_disposed != 0)
        {
            return;
        }

        if (_lastPipelineConfig is not null)
        {
            if (!string.Equals(_lastPipelineConfig.DubbingBackend, cfg.DubbingBackend, StringComparison.OrdinalIgnoreCase))
                RecordStudioEvent("Config", "info", $"Dubbing backend changed to {cfg.DubbingBackend}");
            if (_lastPipelineConfig.TranslationInputMode != cfg.TranslationInputMode)
                RecordStudioEvent("Config", "info", $"Translation input mode changed to {cfg.TranslationInputMode}");
        }
        _lastPipelineConfig = cfg.Clone();

        OnPropertyChanged(nameof(LiveTranslationShortPair));
        OnPropertyChanged(nameof(LiveTranslationButtonLabel));
        OnPropertyChanged(nameof(DubbingVolumePercent));
        OnPropertyChanged(nameof(DubbingDuckLevelPercent));
        ApplyDubbingConfig(cfg);
        RefreshPipelineStatus();
        if (_translationSession is null)
        {
            if ((IsLiveTranslationEnabled || _stickyTranslationIntent) &&
                CurrentMediaItem is { IsImage: false, IsDocument: false } &&
                cfg.TranslationKeepEnabledAcrossVideos)
            {
                _ = RestartLiveTranslationAsync();
            }
            return;
        }

        var modelChanged = !string.Equals(_activeTranslationModel, cfg.TranslationModel, StringComparison.OrdinalIgnoreCase);
        var vulkanChanged = _activeTranslationUseVulkan != cfg.TranslationUseVulkan;
        var speechFilterChanged = _activeTranslationSpeechFilter != cfg.TranslationSpeechFilter;
        var enhancedChanged = _activeTranslationEnhancedAudio != cfg.TranslationEnhancedAudio;
        var normalizedGlossary = WhisperChineseTranslator.SanitizeUtf8GlossaryPrompt(cfg.TranslationGlossaryPrompt);
        var glossaryChanged = !string.Equals(_activeTranslationGlossary, normalizedGlossary, StringComparison.Ordinal);
        var sourceLangChanged = !string.Equals(_activeTranslationSourceLanguage, TranslationLanguages.NormalizeSourceLanguage(cfg.TranslationSourceLanguage), StringComparison.OrdinalIgnoreCase);
        var targetLangChanged = !string.Equals(_activeTranslationTargetLanguage, TranslationLanguages.NormalizeTargetLanguage(cfg.TranslationTargetLanguage), StringComparison.OrdinalIgnoreCase);
        var inputModeChanged = _activeTranslationInputMode != cfg.TranslationInputMode;
        var secondaryBackendChanged = _activeTranslationSecondaryBackend != cfg.TranslationSecondaryBackend;
        var pivotModeChanged = _activeTranslationPivotMode != cfg.TranslationPivotMode;
        var endpointChanged = !string.Equals(_activeTranslationLlmEndpoint, cfg.TranslationLlmEndpoint ?? string.Empty, StringComparison.Ordinal);
        var llmModelChanged = !string.Equals(_activeTranslationLlmModel, cfg.TranslationLlmModel ?? string.Empty, StringComparison.Ordinal);
        var llmKeyChanged = !string.Equals(_activeTranslationLlmKey, cfg.TranslationLlmKey ?? string.Empty, StringComparison.Ordinal);

        if ((modelChanged || vulkanChanged || speechFilterChanged || enhancedChanged || glossaryChanged ||
             sourceLangChanged || targetLangChanged || inputModeChanged || secondaryBackendChanged || pivotModeChanged ||
             endpointChanged || llmModelChanged || llmKeyChanged) &&
            IsLiveTranslationEnabled &&
            CurrentMediaItem is { IsImage: false, IsDocument: false })
        {
            _ = RestartLiveTranslationAsync();
            return;
        }

        _translationSession.UpdateOptions(BuildLiveTranslationOptions(cfg));
    }

    private LiveTranslationOptions BuildLiveTranslationOptions(AppConfig cfg)
    {
        (int w, int h) = GetEffectiveVideoDimensions();
        bool isPortrait = w > 0 && h > w;
        bool isUltraTallPortrait = isPortrait && (double)h / w >= 1.9;
        int resX = isPortrait ? 720 : 1280;
        int resY = isPortrait ? 1280 : 720;
        int defaultFontSize = isPortrait ? 38 : 42;
        var (sourceLang, targetLang, _, translateToEnglish) = WhisperLiveTranslationSessionFactory.ResolveTranslationRouting(cfg);
        bool stage1IsNative = !translateToEnglish;

        return new LiveTranslationOptions
        {
            OverlayId = TranslationOverlayId,
            InitialChunkDuration = TimeSpan.FromSeconds(8),
            ChunkDuration = TimeSpan.FromSeconds(20),
            ChunkOverlap = TimeSpan.FromSeconds(3),
            LookaheadBuffer = TimeSpan.FromSeconds(Math.Clamp(cfg.TranslationLookaheadSeconds, 5, 60)),
            FontSize = cfg.SubFontSize > 0 ? cfg.SubFontSize : defaultFontSize,
            SubColor = cfg.SubColor,
            SubFontName = string.IsNullOrWhiteSpace(cfg.SubFontName) ? SubtitleTextCleaner.GetDefaultSubtitleFont(targetLang) : cfg.SubFontName,
            SubPositionTop = cfg.SubPositionTop,
            SubBackgroundBox = cfg.SubBackgroundBox,
            SubMarginVertical = Math.Clamp(cfg.SubMarginVertical, 0, 300),
            SubVerticalPositionPercent = cfg.SubVerticalPositionPercent > 0 ? Math.Clamp(cfg.SubVerticalPositionPercent, 1, 100) : 0,
            TimingOffset = TimeSpan.FromMilliseconds(Math.Clamp(cfg.TranslationTimingOffsetMs, -5000, 5000)),
            OverlayResX = resX,
            OverlayResY = resY,
            MaxCharsPerLine = SubtitleTextCleaner.ComputeDynamicColumnBudget(resX, cfg.SubFontSize > 0 ? cfg.SubFontSize : defaultFontSize, targetLang),
            AudioStreamIndex = _activeTranslationAudioStreamIndex,
            SpeechFilter = cfg.TranslationSpeechFilter,
            EnhancedVoiceFilter = cfg.TranslationEnhancedAudio,
            PlaybackSpeed = Playback.Speed > 0 && double.IsFinite(Playback.Speed) ? Playback.Speed : 1.0,
            SourceLanguage = sourceLang,
            TargetLanguage = targetLang,
            Stage1IsNativeTranscript = stage1IsNative,
            GlossaryPrompt = cfg.TranslationGlossaryPrompt,
            ShowBilingualOverlay = cfg.TranslationShowBilingualOverlay
        };
    }

    private (int Width, int Height) GetEffectiveVideoDimensions()
    {
        (int w, int h) = Playback.GetVideoDimensions();
        if (w <= 0 || h <= 0)
        {
            w = CurrentMediaItem?.PixelWidth ?? 0;
            h = CurrentMediaItem?.PixelHeight ?? 0;
        }

        return (w, h);
    }

    /// <summary>True when active media or video surface has portrait aspect ratio (height &gt; width).</summary>
    internal bool IsPortraitVideoActive()
    {
        (int w, int h) = GetEffectiveVideoDimensions();
        return w > 0 && h > w;
    }

    /// <summary>Seeks playback to the start timestamp of a clicked live transcript cue.</summary>
    public void SeekToTranscriptCue(TimeSpan start)
    {
        if (!Playback.IsInitialized || !Playback.HasActiveMedia)
        {
            return;
        }

        double seconds = Math.Max(0, start.TotalSeconds);
        _dubbingCoordinator?.PrioritizeCueAt(seconds);
        Playback.SeekTo(seconds);
    }

    /// <summary>Formats all currently buffered transcript cues into plain copyable timestamped lines.</summary>
    public string BuildTranscriptPlainText()
    {
        if (LiveTranscriptCues.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(LiveTranscriptCues.Count * 48);
        foreach (var entry in LiveTranscriptCues)
        {
            sb.Append('[').Append(entry.TimeLabel).Append("] ").AppendLine(entry.Text);
        }

        return sb.ToString().TrimEnd();
    }

    public string BuildTranscriptSrt()
    {
        var sb = new StringBuilder();
        int index = 1;
        foreach (var entry in LiveTranscriptCues)
        {
            sb.AppendLine(index++.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine($"{FormatSrtTime(entry.Start)} --> {FormatSrtTime(entry.End)}");
            sb.AppendLine(entry.Text.Replace("\\N", Environment.NewLine, StringComparison.Ordinal));
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static string FormatSrtTime(TimeSpan value) => value.ToString(@"hh\:mm\:ss\,fff", CultureInfo.InvariantCulture);

    private void ExportTranscript()
    {
        var dialog = new SaveFileDialog { Filter = "SubRip (*.srt)|*.srt|ASS subtitles (*.ass)|*.ass", FileName = "transcript.srt" };
        if (dialog.ShowDialog() != true) return;
        string content = Path.GetExtension(dialog.FileName).Equals(".ass", StringComparison.OrdinalIgnoreCase)
            ? BuildTranscriptAss() : BuildTranscriptSrt();
        File.WriteAllText(dialog.FileName, content, Encoding.UTF8);
    }

    /// <summary>Exports the currently buffered translated cues to a caller-supplied path.</summary>
    public async Task ExportDubbedAudioToPathAsync(string outputPath, CancellationToken ct = default)
    {
        var cues = _translationSession?.GetBufferedCuesSnapshot()
            ?? LiveTranscriptCues.Select(entry => new TranslatedCue(entry.Start, entry.End, entry.Text)).ToArray();
        if (cues.Count == 0)
        {
            ShowOsd("No translated cues buffered yet");
            return;
        }

        var cfg = _configService.GetSnapshot();
        IDubbingTtsProvider? temporaryProvider = null;
        try
        {
            IDubbingTtsProvider provider;
            if (_dubbingProvider is not null)
            {
                provider = _dubbingProvider;
            }
            else
            {
                provider = temporaryProvider = CreateDubbingProvider(cfg, out var fallbackNote);
                if (!string.IsNullOrWhiteSpace(fallbackNote)) StatusText = fallbackNote;
            }

            var cache = _dubClipCache ?? new DubbingClipCache();
            var options = new DubbedAudioExportOptions(
                TargetLanguage: TranslationLanguages.NormalizeTargetLanguage(cfg.TranslationTargetLanguage),
                VoiceId: string.IsNullOrWhiteSpace(cfg.DubbingVoiceId) ? null : cfg.DubbingVoiceId,
                MaxDubSpeed: Math.Clamp(cfg.DubbingMaxSpeed, 1.0, 2.0),
                BaseRate: 1.0,
                ReferenceAudioPath: string.IsNullOrWhiteSpace(cfg.DubbingRefAudioPath) ? null : cfg.DubbingRefAudioPath,
                TotalDuration: Playback.Duration > 0 ? TimeSpan.FromSeconds(Playback.Duration) : null);
            StatusText = "Exporting dubbed audio...";
            var progress = new Progress<(int Done, int Total, string Status)>(p => StatusText = p.Status);
            var result = await new DubbedAudioExporter().ExportAsync(cues, provider, cache, options, outputPath, progress, ct).ConfigureAwait(true);
            StatusText = $"Exported dubbed audio ({result.SynthesizedCount + result.ReusedCacheCount} cues)";
            ShowOsd(StatusText);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            StatusText = "Dubbed audio export cancelled";
            ShowOsd(StatusText);
        }
        catch (Exception ex)
        {
            StatusText = $"Dubbed audio export failed: {ex.Message}";
            ShowOsd("Dubbed audio export failed");
        }
        finally
        {
            if (temporaryProvider is not null)
                await temporaryProvider.DisposeAsync().ConfigureAwait(true);
        }
    }

    private async Task ExportDubbedAudioAsync()
    {
        string baseName = CurrentMediaItem is { } item
            ? Path.GetFileNameWithoutExtension(item.FileName)
            : "dubbed";
        var dialog = new SaveFileDialog
        {
            Filter = "M4A audio (*.m4a)|*.m4a|WAV audio (*.wav)|*.wav",
            FileName = string.IsNullOrWhiteSpace(baseName) ? "dubbed.m4a" : $"{baseName}.dub.m4a"
        };
        if (dialog.ShowDialog() == true)
            await ExportDubbedAudioToPathAsync(dialog.FileName).ConfigureAwait(true);
    }

    private string BuildTranscriptAss()
    {
        var sb = new StringBuilder("[Script Info]\nScriptType: v4.00+\n\n[Events]\nFormat: Layer, Start, End, Style, Text\n");
        foreach (var entry in LiveTranscriptCues)
            sb.Append("Dialogue: 0,").Append(entry.Start.ToString(@"h\:mm\:ss\.ff", CultureInfo.InvariantCulture)).Append(',').Append(entry.End.ToString(@"h\:mm\:ss\.ff", CultureInfo.InvariantCulture)).Append(",Default,,").AppendLine(entry.Text);
        return sb.ToString();
    }

    /// <summary>Copies currently buffered transcript text to the Windows clipboard safely.</summary>
    public void CopyTranscriptToClipboard()
    {
        string text = BuildTranscriptPlainText();
        if (string.IsNullOrEmpty(text))
        {
            ShowOsd("No transcript cues buffered yet");
            return;
        }

        try
        {
            Clipboard.SetText(text);
            ShowOsd($"Copied {LiveTranscriptCues.Count} transcript lines");
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            ShowOsd("Clipboard busy; try again");
        }
    }

    /// <summary>Returns recently played media entries sorted by newest playback timestamp.</summary>
    public Task<IReadOnlyList<MediaEntryRecord>> GetRecentlyPlayedAsync(int limit = 15, CancellationToken ct = default) =>
        _libraryStore.GetRecentlyPlayedAsync(Math.Max(1, limit), ct);

    /// <summary>Returns recently saved or opened playlist files that still exist on disk.</summary>
    public IReadOnlyList<string> GetRecentPlaylists(int limit = 8) =>
        (_configService.GetSnapshot().RecentPlaylists ?? [])
            .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p))
            .Take(Math.Max(1, limit))
            .ToList();

    /// <summary>Saves the current playlist items to an M3U8 file.</summary>
    public void SavePlaylist(string m3uPath)
    {
        if (string.IsNullOrWhiteSpace(m3uPath))
        {
            return;
        }

        Playlist.SavePlaylist(m3uPath);
        RecordRecentPlaylist(m3uPath);
        ShowOsd($"Playlist saved: {Path.GetFileName(m3uPath)}");
    }

    private void RecordRecentPlaylist(string m3uPath)
    {
        if (string.IsNullOrWhiteSpace(m3uPath))
        {
            return;
        }

        string normalized = Path.GetFullPath(m3uPath.Trim());
        _configService.Update(cfg =>
        {
            cfg.RecentPlaylists ??= [];
            cfg.RecentPlaylists.RemoveAll(p => string.Equals(p, normalized, StringComparison.OrdinalIgnoreCase));
            cfg.RecentPlaylists.Insert(0, normalized);
            if (cfg.RecentPlaylists.Count > 10)
            {
                cfg.RecentPlaylists.RemoveRange(10, cfg.RecentPlaylists.Count - 10);
            }
        });
    }

    /// <summary>Shifts live translation display offset in milliseconds (<c>-5000..5000</c>).</summary>
    public void AdjustLiveTranslationTimingOffset(int deltaMs)
    {
        int current = _configService.GetSnapshot().TranslationTimingOffsetMs;
        int next = Math.Clamp(current + deltaMs, -5000, 5000);
        _configService.Update(c => c.TranslationTimingOffsetMs = next);
        ShowOsd(string.Create(CultureInfo.InvariantCulture, $"Live Subtitle Sync: {next / 1000.0:+0.0;-0.0;0.0}s"));
    }

    public void ResetLiveTranslationTimingOffset() => _configService.Update(c => c.TranslationTimingOffsetMs = 0);

    public void AdjustLiveTranslationFontSize(int delta)
    {
        int next = Math.Clamp(_configService.GetSnapshot().SubFontSize + delta, 0, 96);
        _configService.Update(c => c.SubFontSize = next);
    }

    /// <summary>Adjusts vertical subtitle margin offset in pixels (<c>0..300</c>).</summary>
    public void AdjustSubtitleVerticalMargin(int deltaPx)
    {
        var cfg = _configService.GetSnapshot();
        if (cfg.SubVerticalPositionPercent is >= 1 and <= 100)
        {
            AdjustSubtitleVerticalPositionPercent(deltaPx > 0 ? -2 : 2);
            return;
        }

        int current = cfg.SubMarginVertical;
        int next = Math.Clamp(current + (cfg.SubPositionTop ? -deltaPx : deltaPx), 0, 300);
        _configService.Update(c => c.SubMarginVertical = next);
        ShowOsd(string.Create(CultureInfo.InvariantCulture, $"Subtitle Vertical Margin: {next} px"));
    }

    public void AdjustSubtitleVerticalPositionPercent(int deltaPercent)
    {
        var cfg = _configService.GetSnapshot();
        int current = cfg.SubVerticalPositionPercent is >= 1 and <= 100
            ? cfg.SubVerticalPositionPercent
            : (cfg.SubPositionTop ? 10 : 92);
        int next = Math.Clamp(current + deltaPercent, 1, 100);
        _configService.Update(c => c.SubVerticalPositionPercent = next);
        ShowOsd(string.Create(CultureInfo.InvariantCulture, $"Subtitle Position: {next}%"));
    }

    public void SetSubtitleVerticalPositionPercent(int percent)
    {
        int next = percent == 0 ? 0 : Math.Clamp(percent, 1, 100);
        _configService.Update(c => c.SubVerticalPositionPercent = next);
        ShowOsd(next == 0 ? "Subtitle Position: Auto" : string.Create(CultureInfo.InvariantCulture, $"Subtitle Position: {next}%"));
    }

    private void OnTranslationCuesUpdated(IReadOnlyList<TranslatedCue> cues)
    {
        Interlocked.Exchange(ref _consecutiveTranslationErrors, 0);
        UpdateLiveTranscript(cues);
        if (IsDubbingAudioActive)
            _dubbingCoordinator?.UpdateCues(cues);
    }

    private void RefreshAddonAvailability(AppConfig cfg)
    {
        // These are file/configuration checks only; subprocess diagnostics remain background work.
        _vocalSeparatorAvailable = ExternalVocalSeparator.CreateDefault(cfg.DubbingVocalSeparatorPath) is not null;
        _acousticDiarizerAvailable = new SpeakerDiarizationService().IsAcousticAvailable;
    }

    private void ApplyDubbingConfig(AppConfig cfg)
    {
        RefreshAddonAvailability(cfg);
        if (_dubbingCoordinator is not null &&
            !string.Equals(_activeDubbingBackend, cfg.DubbingBackend, StringComparison.OrdinalIgnoreCase))
        {
            DisposeDubbingResources();
        }

        bool enabled = cfg.DubbingEnabled;
        IsLiveDubbingEnabled = enabled;
        if (!IsDubbingAudioActive || !cfg.DubbingUseSeparatedBgmInPlayer)
            RestoreOriginalAudioTrackIfSwapped();
        if (!enabled || CurrentMediaItem is not { IsImage: false, IsDocument: false } || string.Equals(cfg.DubbingOutputMode, "SubtitlesOnly", StringComparison.OrdinalIgnoreCase))
        {
            _dubbingCoordinator?.Stop();
            if (enabled && string.Equals(cfg.DubbingOutputMode, "DubbingOnly", StringComparison.OrdinalIgnoreCase))
                _overlayTarget.ClearAssOverlay(TranslationOverlayId);
            return;
        }

        EnsureDubbingCoordinator(cfg);
        UpdateDubbingSettings(cfg);
        StartAudioPreflightIfNeeded();
        if (enabled && string.Equals(cfg.DubbingOutputMode, "DubbingOnly", StringComparison.OrdinalIgnoreCase))
            _overlayTarget.ClearAssOverlay(TranslationOverlayId);
        if (_translationSession is not null)
            _dubbingCoordinator?.UpdateCues(_translationSession.GetBufferedCuesSnapshot());
        TryHydrateDubPackForActiveMedia();
    }

    private bool IsDubbingAudioActive => IsLiveDubbingEnabled &&
        !string.Equals(_configService.GetSnapshot().DubbingOutputMode, "SubtitlesOnly", StringComparison.OrdinalIgnoreCase);

    private void EnsureDubbingCoordinator(AppConfig cfg)
    {
        if (_dubbingCoordinator is not null) return;
        _dubbingProvider = CreateDubbingProvider(cfg, out var fallbackNote);
        _dubbingFallbackNote = fallbackNote;
        if (!string.IsNullOrWhiteSpace(fallbackNote)) { StatusText = fallbackNote; RecordStudioEvent("DubTTS", "warn", fallbackNote); }

        _activeDubbingBackend = _dubbingProvider.BackendName;
        var dubAudioPlayer = new DubAudioPlayer();
        dubAudioPlayer.Initialize();
        _dubAudioPlayer = dubAudioPlayer;
        _dubClipCache = new DubbingClipCache();
        var duckTarget = _overlayTarget as IDuckingVolumeTarget ?? new PassiveDuckTarget();
        _dubbingCoordinator = new LiveDubbingCoordinator(_dubbingProvider, _dubClipCache, _dubAudioPlayer, duckTarget);
        _dubbingCoordinator.OnMuteChanged(Playback.IsMuted);
        _dubbingCoordinator.DiagnosticMessage += message => StatusText = message;
        _dubbingCoordinator.DiagnosticsChanged += OnDubbingDiagnosticsChanged;
        RefreshPipelineStatus();
        _dubbingCoordinator.ReadinessChanged += OnDubbingReadinessChanged;
        StartAudioPreflightIfNeeded();
    }

    private void OnDubbingDiagnosticsChanged(DubbingDiagnosticsSnapshot snapshot)
    {
        UiDispatcher.Post(_uiDispatch, () =>
        {
            DubbingBadgeText = FormatDubbingBadgeText(snapshot);
            DubbingBadgeTooltip = FormatDubbingBadgeTooltip(snapshot, _dubClipCache, _activeAudioPreflight);
            if (string.Equals(snapshot.State, "Error", StringComparison.OrdinalIgnoreCase)) RecordStudioEvent("DubTTS", "error", snapshot.LastError ?? "Dubbing error");
            RefreshPipelineStatus();
        });
    }

    private void OnDubbingReadinessChanged(IReadOnlyList<CueReadinessSpan> spans)
    {
        UiDispatcher.Post(_uiDispatch, () =>
        {
            DubReadinessSpans = spans;
            OnPropertyChanged(nameof(DubReadinessSpans));
            DubReadinessSummaryText = FormatDubReadinessSummary(
                TimeSpan.FromSeconds(TranslationBufferedStartSeconds),
                TimeSpan.FromSeconds(TranslationBufferedEndSeconds), spans, IsLiveDubbingEnabled);
            OnPropertyChanged(nameof(DubReadinessSummaryText));
            RefreshTranscriptStatuses();
        });
    }

    public static string FormatDubReadinessSummary(TimeSpan bufferedStart, TimeSpan bufferedEnd,
        IReadOnlyList<CueReadinessSpan> spans, bool dubbingEnabled)
    {
        int ready = spans.Count(s => s.Status is CueDubStatus.Ready or CueDubStatus.Playing or CueDubStatus.Played);
        int synthesizing = spans.Count(s => s.Status == CueDubStatus.Synthesizing);
        int queued = spans.Count(s => s.Status == CueDubStatus.Pending);
        string buffer = bufferedEnd > bufferedStart
            ? $"{DisplayFormatHelper.FormatDuration(bufferedStart.TotalSeconds)}–{DisplayFormatHelper.FormatDuration(bufferedEnd.TotalSeconds)}"
            : "not scanned";
        return dubbingEnabled
            ? $"{buffer} • {ready} ready • {synthesizing} synthesizing • {queued} queued"
            : $"{buffer} • subtitles ready";
    }

    public string DescribeTimelineReadinessAt(double seconds) => LiveDubbingCoordinator.DescribeReadinessAt(
        seconds, DubReadinessSpans, TimeSpan.FromSeconds(TranslationBufferedStartSeconds),
        TimeSpan.FromSeconds(TranslationBufferedEndSeconds), IsLiveDubbingEnabled);

    private CueDubStatus GetDubStatus(TimeSpan start, TimeSpan end)
    {
        CueReadinessSpan? span = DubReadinessSpans.FirstOrDefault(s =>
            (s.Start == start && s.End == end) || Math.Abs((s.Start - start).TotalSeconds) <= 0.05);
        return span?.Status ?? CueDubStatus.Pending;
    }

    private void RefreshTranscriptStatuses()
    {
        IReadOnlyList<LiveTranscriptEntry> current = LiveTranscriptCues.Count > 0 ? LiveTranscriptCues.ToArray() : _pendingTranscriptSnapshot;
        if (current.Count == 0) return;
        var updated = current.Select(entry => entry with { DubStatus = GetDubStatus(entry.Start, entry.End) }).ToArray();
        if (current.Select(e => e.DubStatus).SequenceEqual(updated.Select(e => e.DubStatus))) return;
        if (LiveTranscriptCues.Count > 0) LiveTranscriptCues.ReplaceAll(updated);
        else _pendingTranscriptSnapshot = updated;
    }

    private void StartAudioPreflightIfNeeded()
    {
        if (!IsDubbingAudioActive || CurrentMediaItem is not { IsImage: false, IsDocument: false } item || !IsLocalMediaPath(item.FilePath)) return;
        if (_audioPreflightCache.TryGetValue(item.FilePath, out AudioPreflightProfile? cached))
        {
            _activeAudioPreflight = cached;
            UpdateDubbingSettings(_configService.GetSnapshot());
            DubbingBadgeTooltip = FormatDubbingBadgeTooltip(_dubbingCoordinator?.GetDiagnosticsSnapshot() ?? default, _dubClipCache, cached);
            return;
        }

        _dubbingPreflightCts?.Cancel();
        _dubbingPreflightCts?.Dispose();
        _dubbingPreflightCts = new CancellationTokenSource();
        CancellationToken preflightToken = _dubbingPreflightCts.Token;
        string path = item.FilePath;
        double duration = Playback.Duration > 0 ? Playback.Duration : item.Duration ?? 0;
        _ = Task.Run(async () =>
        {
            AudioPreflightProfile? profile = await new AudioPreflightAnalyzer().AnalyzeAsync(path, TimeSpan.FromSeconds(duration), preflightToken).ConfigureAwait(false);
            if (profile is null || _disposed != 0) return;
            UiDispatcher.Post(_uiDispatch, () =>
            {
                if (CurrentMediaItem is null || !string.Equals(CurrentMediaItem.FilePath, path, StringComparison.OrdinalIgnoreCase)) return;
                _audioPreflightCache[path] = profile;
                _activeAudioPreflight = profile;
                UpdateDubbingSettings(_configService.GetSnapshot());
                DubbingBadgeTooltip = FormatDubbingBadgeTooltip(_dubbingCoordinator?.GetDiagnosticsSnapshot() ?? default, _dubClipCache, profile);
            });
        }, preflightToken);
    }

    private static bool IsLocalMediaPath(string path) =>
        !Uri.TryCreate(path, UriKind.Absolute, out Uri? uri) || uri.IsFile;

    private IDubbingTtsProvider CreateDubbingProvider(AppConfig cfg, out string? fallbackNote)
    {
        fallbackNote = null;
        IDubbingTtsProvider provider = cfg.DubbingBackend switch
        {
            "VoxCpm2Local" => new VoxCpm2CliTtsProvider(),
            "VieNeuLocal" => new LocalPythonTtsProvider(LocalPythonTtsEngine.VieNeu),
            "ChatterboxLocal" => new LocalPythonTtsProvider(LocalPythonTtsEngine.Chatterbox),
            "GeminiTts" => new GeminiTtsProvider(cfg.TranslationLlmKey, cfg.TranslationLlmEndpoint),
            "OpenAiCompat" => new OpenAiCompatTtsProvider(cfg.DubbingOpenAiCompatEndpoint, cfg.DubbingOpenAiCompatModel, cfg.DubbingOpenAiCompatApiKey),
            _ => new EdgeWsTtsProvider()
        };
        if (cfg.DubbingBackend == "OpenAiCompat" && provider is OpenAiCompatTtsProvider openAi && !openAi.ProbeReachable(TimeSpan.FromMilliseconds(350)))
        {
            provider.DisposeAsync().AsTask().GetAwaiter().GetResult();
            fallbackNote = $"Voicebox / OpenAI-compatible server is not reachable at {cfg.DubbingOpenAiCompatEndpoint}; falling back to EdgeWs.";
            return new EdgeWsTtsProvider();
        }
        if (cfg.DubbingBackend == "ChatterboxLocal" && !LocalPythonTtsProvider.SupportsLanguage(LocalPythonTtsEngine.Chatterbox, TranslationLanguages.NormalizeTargetLanguage(cfg.TranslationTargetLanguage)))
        {
            provider.DisposeAsync().AsTask().GetAwaiter().GetResult();
            fallbackNote = $"ChatterboxLocal does not support '{cfg.TranslationTargetLanguage}'; falling back to EdgeWs.";
            return new EdgeWsTtsProvider();
        }
        if (cfg.DubbingBackend == "GeminiTts" && provider.IsAvailable)
            provider = new ResilientDubbingTtsProvider(provider, new EdgeWsTtsProvider(), msg => { _dubbingFallbackNote = msg; RecordStudioEvent("DubTTS", "warn", msg); StatusText = msg; RefreshPipelineStatus(); });
        if (cfg.DubbingBackend == "VoxCpm2Local" && provider.IsAvailable)
            fallbackNote = "VoxCPM2 loads models per cue (~2.5 GB RAM + GPU); Pre-process is recommended over live playback.";
        if (provider.IsAvailable) return provider;

        fallbackNote = provider.BackendName switch
        {
            "VoxCpm2Local" => "VoxCPM2 binary/weights not found; falling back to EdgeWs.",
            "VieNeuLocal" => "VieNeu Python or reference WAV not found; falling back to EdgeWs.",
            "ChatterboxLocal" => "Chatterbox Python or reference WAV not found; falling back to EdgeWs.",
            "GeminiTts" => "Gemini API key not configured in Translation LLM settings; falling back to EdgeWs.",
            "OpenAiCompat" => "OpenAI-compatible endpoint is invalid; falling back to EdgeWs.",
            _ => null
        };
        provider.DisposeAsync().AsTask().GetAwaiter().GetResult();
        return new EdgeWsTtsProvider();
    }

    private void UpdateDubbingSettings(AppConfig cfg)
    {
        if (_dubbingCoordinator is null) return;
        _dubbingCoordinator.UpdateSettings(new LiveDubbingSettings(
            TargetLanguage: TranslationLanguages.NormalizeTargetLanguage(cfg.TranslationTargetLanguage),
            VoiceId: string.IsNullOrWhiteSpace(cfg.DubbingVoiceId) ? null : cfg.DubbingVoiceId,
            DuckLevel: _externalBgmTrackId.HasValue ? 0.75 : Math.Clamp(cfg.DubbingDuckLevelPercent, 0, 100) / 100.0,
            DubVolumePercent: Math.Clamp(cfg.DubbingVolumePercent, 0, 200),
            MaxDubSpeed: Math.Clamp(cfg.DubbingMaxSpeed, 1.0, 2.0),
            PlaybackSpeed: Playback.Speed,
            ReferenceAudioPath: string.IsNullOrWhiteSpace(cfg.DubbingRefAudioPath) ? null : cfg.DubbingRefAudioPath,
            StylePrompt: string.IsNullOrWhiteSpace(cfg.DubbingStylePrompt) ? null : cfg.DubbingStylePrompt,
            MediaCacheNamespace: CurrentMediaItem is { IsImage: false, IsDocument: false } item && IsLocalMediaPath(item.FilePath)
                ? DubbingClipCache.ComputeVideoNamespace(item.FilePath) : null,
            SourceAttenuationDb: _activeAudioPreflight?.IsNearClipping == true ? -3.0 : 0.0,
            AudioProfile: cfg.DubbingAudioProfile));
        DubbingBadgeTooltip = FormatDubbingBadgeTooltip(_dubbingCoordinator.GetDiagnosticsSnapshot(), _dubClipCache, _activeAudioPreflight);
    }

    private sealed class PassiveDuckTarget : IDuckingVolumeTarget
    {
        public double DuckFactor { get; private set; } = 1.0;
        public void SetDuckFactor(double factor) => DuckFactor = factor;
        public void ResetDuck() => DuckFactor = 1.0;
    }

    private sealed class DubbingAwareOverlayTarget(ISubtitleOverlayTarget inner, Func<bool> suppress) : ISubtitleOverlayTarget
    {
        public void SetAssOverlay(int overlayId, string assEventsData, int resX = 1280, int resY = 720)
        {
            if (suppress()) inner.ClearAssOverlay(overlayId);
            else inner.SetAssOverlay(overlayId, assEventsData, resX, resY);
        }

        public void ClearAssOverlay(int overlayId) => inner.ClearAssOverlay(overlayId);
    }

    private void UpdateLiveTranscript(IReadOnlyList<TranslatedCue> cues)
    {
        var snapshot = cues.Select(cue =>
        {
            string timeLabel = DisplayFormatHelper.FormatDuration(cue.Start.TotalSeconds);
            string? sourceText = !string.IsNullOrWhiteSpace(cue.RawChineseText) &&
                                 !string.Equals(cue.RawChineseText, cue.EnglishText, StringComparison.Ordinal)
                ? cue.RawChineseText : null;
            return new LiveTranscriptEntry(cue.Start, cue.End, timeLabel, cue.EnglishText, sourceText, SpeakerId: cue.SpeakerId)
            { DubStatus = GetDubStatus(cue.Start, cue.End), IsActive = Playback.Position >= cue.Start.TotalSeconds && Playback.Position < cue.End.TotalSeconds };
        }).ToArray();
        if (!IsTranscriptDrawerOpen)
        {
            _pendingTranscriptSnapshot = snapshot;
            return;
        }
        UiDispatcher.Post(_uiDispatch, () =>
        {
            LiveTranscriptCues.ReplaceAll(snapshot);
        });
    }

    private void OnSecondaryTranslationStatusChanged(string? warning)
    {
        UiDispatcher.Post(_uiDispatch, () =>
        {
            _secondaryTranslationWarning = warning;
            if (!string.IsNullOrWhiteSpace(warning)) RecordStudioEvent("Translator", "warn", warning);
            RefreshPipelineStatus();
            OnPropertyChanged(nameof(LiveTranslationBadgeTooltip));
            if (IsLiveTranslationEnabled && _translationSession is not null)
            {
                var baseBadge = FormatActiveRuntimeBadge(_activeTranslationRuntime);
                LiveTranslationStatusText = string.IsNullOrWhiteSpace(warning)
                    ? baseBadge
                    : $"{baseBadge} • Fallback";
            }
        });
    }

    private void OnTranslationMetricsUpdated(LiveTranslationMetrics metrics)
    {
        Interlocked.Exchange(ref _consecutiveTranslationErrors, 0);
        void ApplyMetrics()
        {
            var startStr = DisplayFormatHelper.FormatDuration(metrics.BufferedStart.TotalSeconds);
            var endStr = DisplayFormatHelper.FormatDuration(metrics.BufferedEnd.TotalSeconds);
            TranslationBufferedStartSeconds = metrics.BufferedStart.TotalSeconds;
            TranslationBufferedEndSeconds = metrics.BufferedEnd.TotalSeconds;
            OnPropertyChanged(nameof(TranslationBufferedStartSeconds));
            OnPropertyChanged(nameof(TranslationBufferedEndSeconds));
            DubReadinessSummaryText = FormatDubReadinessSummary(metrics.BufferedStart, metrics.BufferedEnd, DubReadinessSpans, IsLiveDubbingEnabled);
            OnPropertyChanged(nameof(DubReadinessSummaryText));
            var runtimeLabel = _activeTranslationRuntime switch
            {
                WhisperActiveRuntime.Vulkan => "Vulkan",
                WhisperActiveRuntime.OcrOnnx => "OCR",
                _ => "CPU"
            };
            var timingPart = metrics.LastChunkElapsedMs is { } ms
                ? string.Create(CultureInfo.InvariantCulture, $" \u2022 Last chunk: {Math.Round(ms):0} ms")
                : string.Empty;
            var cacheNote = metrics.CacheHitOnLastSeek ? " (seek cache hit)" : string.Empty;
            var summary = string.Create(
                CultureInfo.InvariantCulture,
                $"{runtimeLabel} active \u2022 Cached {startStr}-{endStr} ({metrics.CachedSegmentCount} seg){timingPart}{cacheNote}");
            SetLiveTranslationStatsTooltip(summary);
        }

        UiDispatcher.Post(_uiDispatch, ApplyMetrics);
    }

    private void SetLiveTranslationStatsTooltip(string? text)
    {
        if (!string.Equals(_liveTranslationStatsTooltip, text, StringComparison.Ordinal))
        {
            _liveTranslationStatsTooltip = text;
            OnPropertyChanged(nameof(LiveTranslationBadgeTooltip));
        }
    }

    private async Task RestartLiveTranslationAsync()
    {
        if (_disposed != 0 || (!IsLiveTranslationEnabled && !_stickyTranslationIntent) ||
            CurrentMediaItem is not { IsImage: false, IsDocument: false })
        {
            return;
        }

        _stickyTranslationIntent = true;
        await StopTranslationSessionAsync().ConfigureAwait(true);
        if (_disposed == 0 && CurrentMediaItem is { IsImage: false, IsDocument: false })
        {
            await StartLiveTranslationForCurrentMediaAsync(TimeSpan.FromSeconds(Math.Max(0, Playback.Position))).ConfigureAwait(true);
        }
    }

    private async Task CleanupSessionAsync(ILiveTranslationSession session)
    {
        session.TranslationError -= OnTranslationSessionError;
        session.MetricsUpdated -= OnTranslationMetricsUpdated;
        session.CuesUpdated -= OnTranslationCuesUpdated;
        session.SecondaryStatusChanged -= OnSecondaryTranslationStatusChanged;
        try
        {
            await session.StopAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        try
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    private static string FormatActiveRuntimeBadge(WhisperActiveRuntime runtime) => runtime switch
    {
        WhisperActiveRuntime.Vulkan => "Translating (Vulkan)",
        WhisperActiveRuntime.Cpu => "Translating (CPU)",
        WhisperActiveRuntime.OcrOnnx => "Translating (OCR)",
        _ => "Translating"
    };

    private static string? DefaultOpenFolderDialog()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Open Media Folder",
            Multiselect = false
        };
        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    }

    private static IReadOnlyList<string> DefaultOpenFileDialog()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Open Media, PDF, or Playlist File",
            Filter = SupportedExtensions.OpenFileDialogFilter,
            Multiselect = true
        };
        return dialog.ShowDialog() == true ? dialog.FileNames : [];
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var positionSnapshot = CaptureActivePlaybackPosition();
        CancelBackgroundOperations();
        var session = DetachTranslationSessionState();

        if (positionSnapshot is not null)
        {
            await PersistPlaybackPositionAsync(positionSnapshot.Value).ConfigureAwait(false);
        }

        if (session is not null)
        {
            await CleanupSessionAsync(session).ConfigureAwait(false);
        }

        ClearOverlaySafely();
        DisposeDubbingResources();
        DisposeOwnedResources();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var positionSnapshot = CaptureActivePlaybackPosition();
        CancelBackgroundOperations();
        var session = DetachTranslationSessionState();

        if (positionSnapshot is not null || session is not null)
        {
            try
            {
                // Run async flush/teardown off WPF SynchronizationContext so synchronous Dispose never deadlocks UI thread.
                Task.Run(async () =>
                {
                    if (positionSnapshot is not null)
                    {
                        await PersistPlaybackPositionAsync(positionSnapshot.Value).ConfigureAwait(false);
                    }

                    if (session is not null)
                    {
                        await CleanupSessionAsync(session).ConfigureAwait(false);
                    }
                }).Wait(TimeSpan.FromSeconds(2));
            }
            catch (Exception)
            {
            }
        }

        ClearOverlaySafely();
        DisposeDubbingResources();
        DisposeOwnedResources();
    }

    private void DisposeDubbingResources()
    {
        RestoreOriginalAudioTrackIfSwapped();
        _dubbingPreflightCts?.Cancel();
        _dubbingPreflightCts?.Dispose();
        _dubbingPreflightCts = null;
        _activeAudioPreflight = null;
        try { _dubbingCoordinator?.Stop(); } catch { }
        if (_dubbingCoordinator is not null)
        {
            _dubbingCoordinator.DiagnosticsChanged -= OnDubbingDiagnosticsChanged;
            _dubbingCoordinator.ReadinessChanged -= OnDubbingReadinessChanged;
        }
        try { _dubbingCoordinator?.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
        try { _dubAudioPlayer?.Dispose(); } catch { }
        try { _dubbingProvider?.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
        _dubbingCoordinator = null;
        _dubAudioPlayer = null;
        _dubbingProvider = null;
        _dubClipCache = null;
        _activeDubbingBackend = string.Empty;
        _dubbingFallbackNote = null;
        DubbingBadgeText = "Off";
        DubbingBadgeTooltip = "Live dubbing is off.";
        RefreshPipelineStatus();
    }

    private void ClearDubReadiness()
    {
        DubReadinessSpans = [];
        TranslationBufferedStartSeconds = 0;
        TranslationBufferedEndSeconds = 0;
        DubReadinessSummaryText = "Dub readiness unavailable";
        OnPropertyChanged(nameof(DubReadinessSpans));
        OnPropertyChanged(nameof(TranslationBufferedStartSeconds));
        OnPropertyChanged(nameof(TranslationBufferedEndSeconds));
        OnPropertyChanged(nameof(DubReadinessSummaryText));
        RefreshTranscriptStatuses();
    }

    private void ClearOverlaySafely()
    {
        try
        {
            _overlayTarget.ClearAssOverlay(TranslationOverlayId);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
        }
    }

    public void ResetFolderContext()
    {
        _scanCts?.Cancel();
        _probeCts?.Cancel();
        CurrentFolderPath = string.Empty;
        lock (_pendingAddedPathsLock)
        {
            _fileAddedDebounceCts?.Cancel();
            _fileAddedDebounceCts?.Dispose();
            _fileAddedDebounceCts = null;
            _pendingAddedPaths.Clear();
        }

        _folderWatcher.UnwatchAll();
    }

    private void CancelBackgroundOperations()
    {
        _configService.ConfigChanged -= OnConfigChanged;
        _osdTimer?.Stop();
        _positionSaveTimer?.Stop();
        _scanCts?.Cancel();
        _scanCts?.Dispose();
        _scanCts = null;
        _probeCts?.Cancel();
        _probeCts?.Dispose();
        _probeCts = null;
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = null;
        _playItemCts?.Cancel();
        _playItemCts?.Dispose();
        _playItemCts = null;
        Interlocked.Increment(ref _translationGeneration);
        _translationStartCts?.Cancel();
        _translationStartCts?.Dispose();
        _translationStartCts = null;
        lock (_pendingAddedPathsLock)
        {
            _fileAddedDebounceCts?.Cancel();
            _fileAddedDebounceCts?.Dispose();
            _fileAddedDebounceCts = null;
            _pendingAddedPaths.Clear();
        }
        _folderWatcher.UnwatchAll();
    }

    private void DisposeOwnedResources()
    {
        Playback.Dispose();
        _imageCache.Dispose();
        _perfLog.Dispose();
    }
}
