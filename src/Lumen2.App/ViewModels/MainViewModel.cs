using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Lumen2.App.Helpers;
using Lumen2.App.Services;
using Lumen2.Core.Models;
using Lumen2.Services;
using Lumen2.Translation;
using Microsoft.Win32;

namespace Lumen2.App.ViewModels;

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
    private readonly Func<string?> _folderPicker;
    private readonly Action<Action>? _uiDispatch;

    private readonly DispatcherTimer? _osdTimer;
    private readonly DispatcherTimer? _positionSaveTimer;

    private CancellationTokenSource? _scanCts;
    private CancellationTokenSource? _probeCts;
    private CancellationTokenSource? _previewCts;
    private CancellationTokenSource? _translationStartCts;
    private ILiveTranslationSession? _translationSession;

    private PlaylistItem? _currentMediaItem;
    private string _currentFolderPath = string.Empty;
    private string _statusText = "Ready";
    private string _osdText = string.Empty;
    private bool _isOsdVisible;
    private bool _isSidebarVisible = true;
    private bool _isPlaylistVisible = true;
    private bool _isThumbnailGridVisible;
    private bool _isPhotoMode;
    private bool _isFullscreen;
    private bool _isAlwaysOnTop;
    private bool _isMiniPlayer;
    private bool _isScanning;
    private bool _isLiveTranslationEnabled;
    private string _liveTranslationStatusText = "Off";
    private string? _liveTranslationErrorTooltip;
    private double? _pendingResumePositionSeconds;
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
        Action<Action>? uiDispatch = null)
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
        _folderPicker = folderPickerOverride ?? DefaultOpenFolderDialog;
        _uiDispatch = uiDispatch;

        WireSubViewModels();
        _configService.ConfigChanged += OnConfigChanged;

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

    /// <summary>Raised when the thumbnail grid should synchronize with playlist items.</summary>
    public event Action? ThumbnailGridRefreshRequested;

    /// <summary>Raised when the user opens Settings.</summary>
    public event Action? SettingsRequested;

    /// <summary>Raised when the user opens Media Info for an item.</summary>
    public event Action<PlaylistItem>? MediaInfoRequested;

    /// <summary>Raised when the user triggers Open URL prompt.</summary>
    public event Action? OpenUrlRequested;

    /// <summary>Raised when fullscreen mode toggles.</summary>
    public event Action<bool>? FullscreenChanged;

    /// <summary>Raised when mini-player window sizing toggles.</summary>
    public event Action<bool>? MiniPlayerChanged;

    /// <summary>Raised when active playing item path updates.</summary>
    public event Action<string?>? PlayingPathChanged;

    /// <summary>Shared ConfigService singleton exposed for window bounds persistence.</summary>
    public ConfigService ConfigService => _configService;

    /// <summary>Playback state and libmpv coordinator.</summary>
    public PlaybackViewModel Playback { get; }

    /// <summary>Playlist and quick-move manager.</summary>
    public PlaylistViewModel Playlist { get; }

    /// <summary>Sidebar folder browser.</summary>
    public FolderTreeViewModel FolderTree { get; }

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

    /// <summary>Opens Settings window.</summary>
    public ICommand OpenSettingsCommand { get; }

    /// <summary>Opens Media Info dialog for the active item.</summary>
    public ICommand ShowMediaInfoCommand { get; }

    /// <summary>Undoes the last Numpad favorite move.</summary>
    public ICommand UndoMoveCommand { get; }

    /// <summary>Currently active playlist item, or null when idle/stopped.</summary>
    public PlaylistItem? CurrentMediaItem
    {
        get => _currentMediaItem;
        private set
        {
            if (SetField(ref _currentMediaItem, value))
            {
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

    /// <summary>True when viewing a still image in PhotoViewer.</summary>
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

    /// <summary>True when neither active video nor photo nor thumbnail grid is showing.</summary>
    public bool IsIdleMode => !IsThumbnailGridVisible && !IsPhotoMode && CurrentMediaItem is null;

    /// <summary>True when the native Win32 libmpv surface should be displayed.</summary>
    public bool IsVideoSurfaceVisible => !IsThumbnailGridVisible && !IsPhotoMode && CurrentMediaItem is not null;

    /// <summary>True when window is in borderless fullscreen mode.</summary>
    public bool IsFullscreen
    {
        get => _isFullscreen;
        set
        {
            if (SetField(ref _isFullscreen, value))
            {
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
                if (value)
                {
                    IsSidebarVisible = false;
                    IsPlaylistVisible = false;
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
        private set => SetField(ref _isLiveTranslationEnabled, value);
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
        private set => SetField(ref _liveTranslationErrorTooltip, value);
    }

    /// <summary>True when live translation can be toggled for the active media.</summary>
    public bool CanToggleLiveTranslation =>
        CurrentMediaItem is not null && !CurrentMediaItem.IsImage;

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
    public async Task OpenPathsAsync(IEnumerable<string> rawPaths, bool autoplayFirst = true, CancellationToken ct = default)
    {
        var paths = rawPaths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        if (paths.Count == 0)
        {
            return;
        }

        if (paths.Count == 1 && Directory.Exists(paths[0]))
        {
            await OpenFolderAsync(paths[0], autoplayFirst: autoplayFirst, ct: ct).ConfigureAwait(true);
            return;
        }

        var firstFile = paths.FirstOrDefault(File.Exists);
        if (firstFile is not null &&
            (Path.GetExtension(firstFile).Equals(".m3u", StringComparison.OrdinalIgnoreCase) ||
             Path.GetExtension(firstFile).Equals(".m3u8", StringComparison.OrdinalIgnoreCase)))
        {
            Playlist.LoadPlaylist(firstFile);
            ThumbnailGridRefreshRequested?.Invoke();
            StartPlaylistMetadataPipeline(folderPath: null);
            if (autoplayFirst && Playlist.Model.Count > 0)
            {
                Playlist.PlayAt(0);
            }

            return;
        }

        var collected = new List<PlaylistItem>();
        foreach (var path in paths)
        {
            if (File.Exists(path) && SupportedExtensions.IsSupported(path))
            {
                collected.Add(DisplayFormatHelper.CreatePlaylistItem(path));
            }
            else if (Directory.Exists(path))
            {
                var scanned = _scannerService.ScanFolder(path, recursive: false);
                foreach (var discovered in scanned)
                {
                    collected.Add(DisplayFormatHelper.CreatePlaylistItem(discovered));
                }
            }
        }

        if (collected.Count == 0 && paths.Count == 1 && Uri.TryCreate(paths[0], UriKind.Absolute, out _))
        {
            await OpenStreamUrlAsync(paths[0]).ConfigureAwait(true);
            return;
        }

        if (collected.Count == 0)
        {
            return;
        }

        if (paths.Count == 1 && File.Exists(paths[0]))
        {
            var parent = Path.GetDirectoryName(paths[0]);
            if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
            {
                await OpenFolderAsync(parent, selectedFileToPlay: paths[0], autoplayFirst: autoplayFirst, ct: ct)
                    .ConfigureAwait(true);
                return;
            }
        }

        Playlist.SetItems(collected);
        ThumbnailGridRefreshRequested?.Invoke();
        StartPlaylistMetadataPipeline(folderPath: null);
        if (autoplayFirst && Playlist.Model.Count > 0)
        {
            Playlist.PlayAt(0);
        }
    }

    /// <summary>Opens a stream URL directly in libmpv.</summary>
    public async Task OpenStreamUrlAsync(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        var item = new PlaylistItem(url, 0);
        Playlist.SetItems([item]);
        await PlayItemAsync(item).ConfigureAwait(true);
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

        _scanCts?.Cancel();
        _scanCts?.Dispose();
        _scanCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var scanCt = _scanCts.Token;

        _probeCts?.Cancel();
        CurrentFolderPath = folderPath;
        _folderWatcher.WatchFolder(folderPath);
        IsScanning = true;
        StatusText = $"Scanning {folderPath}...";

        try
        {
            var allItems = new List<PlaylistItem>();
            await _scannerService.ScanPathsAsync(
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
                progress: null,
                ct: scanCt,
                recursive: false).ConfigureAwait(true);

            if (scanCt.IsCancellationRequested)
            {
                return;
            }

            Playlist.SetItems(allItems);
            ThumbnailGridRefreshRequested?.Invoke();
            StatusText = Playlist.ItemCountText;

            StartPlaylistMetadataPipeline(folderPath);

            if (!string.IsNullOrWhiteSpace(selectedFileToPlay))
            {
                var idx = Playlist.FindIndexByPath(selectedFileToPlay);
                if (idx >= 0)
                {
                    Playlist.PlayAt(idx);
                }
            }
            else if (autoplayFirst && Playlist.Model.Count > 0)
            {
                Playlist.PlayAt(0);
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

        await SaveActivePlaybackPositionAsync().ConfigureAwait(true);
        await StopTranslationSessionAsync().ConfigureAwait(true);

        _pendingResumePositionSeconds = null;
        CurrentMediaItem = item;
        Playlist.SyncCurrentItem(item.FilePath);
        IsThumbnailGridVisible = false;

        if (item.IsImage)
        {
            if (Playback.HasActiveMedia)
            {
                Playback.Stop();
            }

            ClearOverlaySafely();
            IsPhotoMode = true;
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

        try
        {
            var resumePos = await _libraryStore.GetPlaybackPositionAsync(item.FilePath).ConfigureAwait(true);
            var itemDur = item.Duration ?? 0d;
            if (resumePos > 3.0 && (itemDur <= 0 || resumePos < itemDur - 5.0))
            {
                _pendingResumePositionSeconds = resumePos;
            }
        }
        catch (Exception)
        {
        }

        Playback.LoadMedia(item.FilePath);
        StatusText = item.FileName;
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

        Playback.Stop();
        ClearOverlaySafely();

        if (IsPhotoMode)
        {
            IsPhotoMode = false;
            PhotoCleared?.Invoke();
        }

        CurrentMediaItem = null;
        StatusText = "Stopped";
    }

    /// <summary>Toggles offline live ZH-to-EN subtitle translation for the active media item.</summary>
    public async Task ToggleLiveTranslationAsync()
    {
        if (IsLiveTranslationEnabled)
        {
            await StopTranslationSessionAsync().ConfigureAwait(true);
            ShowOsd("Live Translation: Off");
            return;
        }

        if (CurrentMediaItem is null || CurrentMediaItem.IsImage)
        {
            LiveTranslationStatusText = "Video required";
            ShowOsd("Open a video to start live translation");
            return;
        }

        var cfg = _configService.GetSnapshot();
        var (session, unavailableReason) = _translationFactory.Create(cfg, _overlayTarget);
        if (session is null)
        {
            IsLiveTranslationEnabled = false;
            LiveTranslationStatusText = "No model installed";
            LiveTranslationErrorTooltip = unavailableReason;
            StatusText = unavailableReason ?? "No Whisper model installed";
            ShowOsd(StatusText);
            return;
        }

        _translationStartCts?.Cancel();
        _translationStartCts?.Dispose();
        _translationStartCts = new CancellationTokenSource();
        var startCt = _translationStartCts.Token;

        _translationSession = session;
        session.TranslationError += OnTranslationSessionError;
        IsLiveTranslationEnabled = true;
        LiveTranslationErrorTooltip = null;
        LiveTranslationStatusText = "Starting...";

        try
        {
            var initialPos = TimeSpan.FromSeconds(Math.Max(0, Playback.Position));
            var durationSeconds = Playback.Duration > 0
                ? Playback.Duration
                : CurrentMediaItem.Duration ?? 0d;
            TimeSpan? mediaDuration = durationSeconds > 0 ? TimeSpan.FromSeconds(durationSeconds) : null;

            await session.StartAsync(CurrentMediaItem.FilePath, initialPos, mediaDuration, startCt).ConfigureAwait(true);

            if (startCt.IsCancellationRequested || !ReferenceEquals(_translationSession, session))
            {
                if (ReferenceEquals(_translationSession, session))
                {
                    _translationSession = null;
                    IsLiveTranslationEnabled = false;
                    LiveTranslationStatusText = "Off";
                    LiveTranslationErrorTooltip = null;
                }

                await CleanupSessionAsync(session).ConfigureAwait(true);
                ClearOverlaySafely();
                return;
            }

            LiveTranslationStatusText = FormatActiveRuntimeBadge(session.ActiveRuntime);
            ShowOsd($"Live Translation: {LiveTranslationStatusText}");
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_translationSession, session))
            {
                _translationSession = null;
                IsLiveTranslationEnabled = false;
                LiveTranslationStatusText = "Off";
                LiveTranslationErrorTooltip = null;
            }

            await CleanupSessionAsync(session).ConfigureAwait(true);
            ClearOverlaySafely();
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_translationSession, session))
            {
                _translationSession = null;
            }

            LiveTranslationErrorTooltip = ex.Message;
            LiveTranslationStatusText = "Translation Error";
            IsLiveTranslationEnabled = false;
            StatusText = $"Translation failed: {ex.Message}";
            ShowOsd("Live Translation failed (check tooltip / logs)");
            await CleanupSessionAsync(session).ConfigureAwait(true);
            ClearOverlaySafely();
        }
    }

    /// <summary>Stops and disposes the active live translation session and clears overlay cues immediately.</summary>
    public async Task StopTranslationSessionAsync()
    {
        var session = DetachTranslationSessionState();
        if (session is not null)
        {
            await CleanupSessionAsync(session).ConfigureAwait(true);
        }

        ClearOverlaySafely();
    }

    private ILiveTranslationSession? DetachTranslationSessionState()
    {
        _translationStartCts?.Cancel();
        _translationStartCts?.Dispose();
        _translationStartCts = null;

        var session = _translationSession;
        _translationSession = null;
        IsLiveTranslationEnabled = false;
        LiveTranslationStatusText = "Off";
        LiveTranslationErrorTooltip = null;

        if (session is not null)
        {
            session.TranslationError -= OnTranslationSessionError;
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
        if (pos < 1.0)
        {
            return null;
        }

        var duration = Playback.Duration > 0 ? Playback.Duration : item.Duration ?? 0d;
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

        Playlist.PlayRequested += item => _ = PlayItemAsync(item);
        Playlist.StopPlaybackBeforeFileActionAsync += StopPlaybackAsync;
        Playlist.PlaylistEmptied += () => _ = StopPlaybackAsync();
        Playlist.StatusMessage += msg =>
        {
            StatusText = msg;
            ShowOsd(msg);
        };
        Playlist.SortMetadataNeeded += _ => StartPlaylistMetadataPipeline(folderPath: null);

        Playback.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PlaybackViewModel.Duration))
            {
                SyncActiveDurationMetadata();
            }
        };

        Playback.PositionObserved += pos =>
        {
            _translationSession?.OnPositionChanged(TimeSpan.FromSeconds(pos));
        };

        Playback.SeekCompleted += pos =>
        {
            _translationSession?.OnSeeked(TimeSpan.FromSeconds(pos));
        };

        Playback.MediaLoaded += () =>
        {
            if (_pendingResumePositionSeconds is { } resumePos && resumePos > 3.0)
            {
                _pendingResumePositionSeconds = null;
                Playback.SeekTo(resumePos);
                ShowOsd($"Resumed at {DisplayFormatHelper.FormatDuration(resumePos)}");
            }
        };

        Playback.EndOfFileReached += () => PlayNext(fromEndOfFile: true);

        _folderWatcher.FileAdded += addedPath =>
        {
            if (string.IsNullOrWhiteSpace(CurrentFolderPath) || !SupportedExtensions.IsSupported(addedPath))
            {
                return;
            }

            var folder = Path.GetDirectoryName(addedPath);
            if (!string.Equals(folder, CurrentFolderPath, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            void AppendOnUi()
            {
                if (Playlist.FindIndexByPath(addedPath) < 0 && File.Exists(addedPath))
                {
                    Playlist.AddItems([DisplayFormatHelper.CreatePlaylistItem(addedPath)]);
                    ThumbnailGridRefreshRequested?.Invoke();
                    StartPlaylistMetadataPipeline(folderPath: null);
                }
            }

            UiDispatcher.Post(_uiDispatch, AppendOnUi);
        };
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
                if (!string.IsNullOrWhiteSpace(folderPath))
                {
                    await Playlist.LoadFolderWatchProgressAsync(folderPath, ct).ConfigureAwait(false);
                }

                List<PlaylistItem> unprobed = [];
                await UiDispatcher.InvokeAsync(_uiDispatch, () =>
                {
                    unprobed = Playlist.Model.Items
                        .Where(NeedsMetadataForPlaylist)
                        .ToList();
                }).ConfigureAwait(false);

                if (ct.IsCancellationRequested || unprobed.Count == 0)
                {
                    return;
                }

                var anyUpdated = false;
                foreach (var chunk in unprobed.Chunk(8))
                {
                    if (ct.IsCancellationRequested)
                    {
                        return;
                    }

                    await _probeService.ProbeBatchAsync(chunk, ct).ConfigureAwait(false);
                    var batchPaths = chunk
                        .Where(i => (!i.IsImage && i.Duration is > 0) || (i.PixelWidth is > 0 && i.PixelHeight is > 0))
                        .Select(i => i.FilePath)
                        .ToList();
                    if (batchPaths.Count > 0)
                    {
                        anyUpdated = true;
                        UiDispatcher.Post(_uiDispatch, () => Playlist.RefreshRowMetadata(batchPaths));
                    }
                }

                if (anyUpdated && !ct.IsCancellationRequested)
                {
                    UiDispatcher.Post(_uiDispatch, () =>
                    {
                        if (Playlist.SortMode is SortMode.DurationAsc or SortMode.DurationDesc or SortMode.ResolutionAsc or SortMode.ResolutionDesc)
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

    private static bool NeedsMetadataForPlaylist(PlaylistItem item) =>
        (!item.IsImage && item.Duration is not > 0) ||
        ((item.IsImage || item.IsVideo) && (item.PixelWidth is not > 0 || item.PixelHeight is not > 0));

    private void SyncActiveDurationMetadata()
    {
        var current = CurrentMediaItem;
        var dur = Playback.Duration;
        if (current is null || current.IsImage || !double.IsFinite(dur) || dur <= 0)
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
            LiveTranslationStatusText = "Translation Error";
            IsLiveTranslationEnabled = false;
            StatusText = $"Live translation error: {ex.Message}";
            _ = StopTranslationSessionAsync();
        }

        UiDispatcher.Post(_uiDispatch, ApplyError);
    }

    private void OnConfigChanged(object? sender, AppConfig cfg)
    {
        if (_disposed == 0 && _translationSession is not null)
        {
            _translationSession.UpdateOptions(new LiveTranslationOptions
            {
                OverlayId = TranslationOverlayId,
                LookaheadBuffer = TimeSpan.FromSeconds(Math.Clamp(cfg.TranslationLookaheadSeconds, 5, 60)),
                FontSize = cfg.SubFontSize > 0 ? cfg.SubFontSize : 42
            });
        }
    }

    private async Task CleanupSessionAsync(ILiveTranslationSession session)
    {
        session.TranslationError -= OnTranslationSessionError;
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
        DisposeOwnedResources();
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
        _folderWatcher.UnwatchAll();
    }

    private void DisposeOwnedResources()
    {
        Playback.Dispose();
        _imageCache.Dispose();
        _perfLog.Dispose();
    }
}
