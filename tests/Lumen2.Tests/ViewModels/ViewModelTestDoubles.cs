using System.IO;
using System.Windows;
using Lumen2.App;
using Lumen2.App.Converters;
using Lumen2.App.Services;
using Lumen2.App.ViewModels;
using Lumen2.Core.Models;
using Lumen2.Services;
using Lumen2.Translation;

namespace Lumen2.Tests.ViewModels;

internal sealed class TempTestScope : IDisposable
{
    private readonly List<IDisposable> _disposables = new();

    public string RootDir { get; }

    public TempTestScope()
    {
        RootDir = Path.Combine(Path.GetTempPath(), "Lumen2Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(RootDir);
    }

    public T Track<T>(T disposable) where T : IDisposable
    {
        _disposables.Add(disposable);
        return disposable;
    }

    public string CreateSubDir(string name)
    {
        var dir = Path.Combine(RootDir, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    public string CreateDummyFile(string relativePath, long byteLength = 64)
    {
        var full = Path.Combine(RootDir, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var data = new byte[byteLength];
        Random.Shared.NextBytes(data);
        File.WriteAllBytes(full, data);
        return full;
    }

    public void Dispose()
    {
        for (var i = _disposables.Count - 1; i >= 0; i--)
        {
            try
            {
                _disposables[i].Dispose();
            }
            catch (Exception)
            {
            }
        }
        _disposables.Clear();

        try
        {
            if (Directory.Exists(RootDir))
            {
                Directory.Delete(RootDir, recursive: true);
            }
        }
        catch (Exception)
        {
        }
    }
}

internal sealed class FakePlaybackEngine : IMediaPlaybackEngine
{
    public bool IsInitialized { get; private set; }
    public bool LoopFile { get; private set; }
    public string? LastLoadedPath { get; private set; }
    public double LastVolume { get; private set; } = 100;
    public bool LastMuted { get; private set; }
    public double LastSpeed { get; private set; } = 1.0;
    public double SimulatedTimePos { get; set; }
    public int? SimulatedAudioStreamIndex { get; set; }
    public (int Width, int Height) SimulatedVideoDimensions { get; set; }
    public int StopCalls { get; private set; }
    public int PlayCalls { get; private set; }
    public int DisposeCalls { get; private set; }
    public bool IsDisposed { get; private set; }
    public List<string>? LifecycleLog { get; set; }
    public List<(int OverlayId, string Data, int ResX, int ResY)> SetOverlayCalls { get; } = [];
    public List<int> ClearedOverlayIds { get; } = [];

    public event Action? FileLoaded;
    public event Action<int, int>? FileEnded;
    public event Action? SeekOccurred;
    public event Action? PlaybackRestarted;
    public event Action<double>? TimePositionChanged;
    public event Action<double>? DurationChanged;
    public event Action<double>? VolumeChanged;
    public event Action<double>? SpeedChanged;
    public event Action<bool>? PauseChanged;
    public event Action<bool>? MuteChanged;
    public event Action<long>? AudioTrackChanged;
    public event Action<int, int>? VideoSizeChanged;

    public void Initialize(long windowHandle = 0, PerformanceProfile profile = PerformanceProfile.Balanced, string gpuAdapter = "Auto", bool headless = false) =>
        IsInitialized = true;

    public void LoadFile(string path)
    {
        LastLoadedPath = path;
        FileLoaded?.Invoke();
    }

    public void Stop()
    {
        StopCalls++;
        LifecycleLog?.Add("engine.Stop");
    }
    public void Play()
    {
        PlayCalls++;
        PauseChanged?.Invoke(false);
    }
    public void Pause() => PauseChanged?.Invoke(true);
    public void TogglePause() { }
    public void Seek(double relativeSeconds) => SimulatedTimePos = Math.Max(0, SimulatedTimePos + relativeSeconds);

    public void SeekTo(double positionSeconds)
    {
        SimulatedTimePos = Math.Max(0, positionSeconds);
        SeekOccurred?.Invoke();
        PlaybackRestarted?.Invoke();
    }

    public void FrameStep() { }
    public void FrameBackStep() { }

    public void SetVolume(double volume)
    {
        LastVolume = volume;
        VolumeChanged?.Invoke(volume);
    }

    public void SetMute(bool muted)
    {
        LastMuted = muted;
        MuteChanged?.Invoke(muted);
    }

    public void SetSpeed(double speed)
    {
        LastSpeed = speed;
        SpeedChanged?.Invoke(speed);
    }

    public void SetLoopFile(bool loop) => LoopFile = loop;
    public void CycleSubtitles() { }
    public void CycleAudio() { }
    public void AdjustSubtitleDelay(double deltaSeconds) { }
    public void AdjustAudioDelay(double deltaSeconds) { }
    public void Screenshot() { }
    public void LoadExternalSubtitle(string subtitlePath) { }
    public void ApplySubtitleStyle(int fontSize = 0, string? fontName = null, string? color = null, int subVerticalPositionPercent = 0) { }
    public void SetABLoop(double? startSeconds, double? endSeconds) { }
    public void ApplyPerformanceProfile(PerformanceProfile profile) { }
    public double GetPropertyDouble(string name) => name == "time-pos" ? SimulatedTimePos : double.NaN;
    public int? LastRotateDegrees { get; private set; }
    public double LastPanscan { get; private set; }
    public bool LastDialogueNormalize { get; private set; }
    public int ResetDelaysCalls { get; private set; }
    public long LastSelectedAudioTrack { get; private set; }
    public long LastSelectedSubtitleTrack { get; private set; }
    public List<MediaTrackInfo> SimulatedTracks { get; } = [];
    public Dictionary<string, string> SimulatedStats { get; } = [];

    public int? GetActiveAudioStreamIndex() => SimulatedAudioStreamIndex;
    public (int Width, int Height) GetVideoDimensions() => SimulatedVideoDimensions;
    public void SetVideoRotate(int degrees) => LastRotateDegrees = degrees;
    public void SetVideoPanscan(double panscan) => LastPanscan = panscan;
    public void SetDialogueNormalize(bool enabled) => LastDialogueNormalize = enabled;
    public void ResetDelays() => ResetDelaysCalls++;
    public void SelectAudioTrack(long trackId) => LastSelectedAudioTrack = trackId;
    public void SelectSubtitleTrack(long trackId) => LastSelectedSubtitleTrack = trackId;
    public IReadOnlyList<MediaTrackInfo> GetMediaTracks() => SimulatedTracks;
    public IReadOnlyDictionary<string, string> GetPlaybackStats() => SimulatedStats;

    public void EmitAudioTrackChanged(long aid) => AudioTrackChanged?.Invoke(aid);

    public void EmitVideoSizeChanged(int width, int height)
    {
        SimulatedVideoDimensions = (width, height);
        VideoSizeChanged?.Invoke(width, height);
    }

    public void SetAssOverlay(int overlayId, string assEventsData, int resX = 1280, int resY = 720) =>
        SetOverlayCalls.Add((overlayId, assEventsData, resX, resY));

    public void ClearAssOverlay(int overlayId) => ClearedOverlayIds.Add(overlayId);

    public void EmitPosition(double seconds)
    {
        SimulatedTimePos = seconds;
        TimePositionChanged?.Invoke(seconds);
    }

    public void EmitDuration(double seconds) => DurationChanged?.Invoke(seconds);

    public void EmitSeekCompleted(double newPosSeconds)
    {
        SimulatedTimePos = newPosSeconds;
        SeekOccurred?.Invoke();
        PlaybackRestarted?.Invoke();
    }

    public void EmitEof() => FileEnded?.Invoke(0, 0);

    public void Dispose()
    {
        DisposeCalls++;
        IsDisposed = true;
        LifecycleLog?.Add("engine.Dispose");
    }
}

internal sealed class FakeLiveTranslationSession : ILiveTranslationSession
{
    public bool IsRunning { get; private set; }
    public WhisperActiveRuntime ActiveRuntime { get; set; } = WhisperActiveRuntime.Vulkan;
    public string? StartedMediaPath { get; private set; }
    public TimeSpan StartedInitialPosition { get; private set; }
    public Exception? StartException { get; set; }
    public TimeSpan StopDelay { get; set; }
    public Func<Task>? OnBeforeStop { get; set; }
    public List<string>? LifecycleLog { get; set; }
    public int StopCalls { get; private set; }
    public int PlayCalls { get; private set; }
    public int DisposeCalls { get; private set; }
    public List<TimeSpan> ObservedPositions { get; } = [];
    public List<TimeSpan> SeekedPositions { get; } = [];
    public LiveTranslationOptions? LastUpdatedOptions { get; private set; }

    private IReadOnlyList<TranslatedCue> _lastCues = [];

    public event Action<Exception>? TranslationError;
    public event Action<LiveTranslationMetrics>? MetricsUpdated;
    public event Action<IReadOnlyList<TranslatedCue>>? CuesUpdated;
    public event Action<string?>? SecondaryStatusChanged;

    public Task StartAsync(string mediaPath, TimeSpan initialPosition, TimeSpan? mediaDuration = null, CancellationToken ct = default)
    {
        if (StartException is not null)
        {
            throw StartException;
        }

        StartedMediaPath = mediaPath;
        StartedInitialPosition = initialPosition;
        IsRunning = true;
        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        StopCalls++;
        LifecycleLog?.Add("session.StopAsync");
        if (OnBeforeStop is not null)
        {
            await OnBeforeStop().ConfigureAwait(false);
        }

        if (StopDelay > TimeSpan.Zero)
        {
            await Task.Delay(StopDelay).ConfigureAwait(false);
        }

        IsRunning = false;
    }

    public void OnPositionChanged(TimeSpan position) => ObservedPositions.Add(position);
    public void OnSeeked(TimeSpan position) => SeekedPositions.Add(position);
    public void UpdateOptions(LiveTranslationOptions options) => LastUpdatedOptions = options;
    public IReadOnlyList<TranslatedCue> GetBufferedCuesSnapshot() => _lastCues;
    public void RaiseError(Exception ex) => TranslationError?.Invoke(ex);
    public void RaiseMetrics(LiveTranslationMetrics metrics) => MetricsUpdated?.Invoke(metrics);
    public void RaiseCuesUpdated(IReadOnlyList<TranslatedCue> cues)
    {
        _lastCues = cues;
        CuesUpdated?.Invoke(cues);
    }
    public void RaiseSecondaryStatus(string? warning) => SecondaryStatusChanged?.Invoke(warning);

    public ValueTask DisposeAsync()
    {
        DisposeCalls++;
        LifecycleLog?.Add("session.DisposeAsync");
        IsRunning = false;
        return ValueTask.CompletedTask;
    }
}

internal sealed class FakeLiveTranslationSessionFactory : ILiveTranslationSessionFactory
{
    public List<FakeLiveTranslationSession> CreatedSessions { get; } = [];
    public List<(int? AudioStreamIndex, double PlaybackSpeed)> CreateRequests { get; } = [];
    public string? UnavailableReason { get; set; }
    public WhisperActiveRuntime RuntimeToReport { get; set; } = WhisperActiveRuntime.Vulkan;
    public Exception? NextStartException { get; set; }

    public (ILiveTranslationSession? Session, string? UnavailableReason) Create(AppConfig config, ISubtitleOverlayTarget overlayTarget)
    {
        if (!string.IsNullOrWhiteSpace(UnavailableReason))
        {
            return (null, UnavailableReason);
        }

        var session = new FakeLiveTranslationSession
        {
            ActiveRuntime = RuntimeToReport,
            StartException = NextStartException
        };
        NextStartException = null;
        CreatedSessions.Add(session);
        return (session, null);
    }

    public Task<(ILiveTranslationSession? Session, string? UnavailableReason)> CreateAsync(
        AppConfig config,
        ISubtitleOverlayTarget overlayTarget,
        int? audioStreamIndex,
        double playbackSpeed,
        CancellationToken ct = default)
    {
        CreateRequests.Add((audioStreamIndex, playbackSpeed));
        return Task.FromResult(Create(config, overlayTarget));
    }
}

internal static class TestFixtureFactory
{
    private static readonly object s_staLock = new();
    private static Thread? s_staThread;
    private static System.Windows.Threading.Dispatcher? s_staDispatcher;

    public static (MainViewModel MainVm, FakePlaybackEngine Engine, FakeLiveTranslationSessionFactory TranslationFactory, ConfigService Config, MediaLibraryStore Store)
        CreateMainViewModelGraph(TempTestScope scope, Func<string?>? folderPicker = null)
    {
        var configPath = Path.Combine(scope.RootDir, "config.json");
        var dbPath = Path.Combine(scope.RootDir, "library.db");
        var logPath = Path.Combine(scope.RootDir, "performance.log");
        var structuredPath = Path.Combine(scope.RootDir, "performance.jsonl");
        var cacheDir = scope.CreateSubDir("thumbcache");

        var config = new ConfigService(configPath);
        var store = scope.Track(new MediaLibraryStore(dbPath));
        var perf = scope.Track(new PerformanceLogService(logPath, structuredPath));
        var fileOps = new FileOperationService();
        var playlistIo = new PlaylistIoService();
        var scanner = new MediaScannerService();
        var probe = scope.Track(new MediaProbeService(store));
        var thumbSvc = scope.Track(new ThumbnailService(50, cacheDir));
        var watcher = scope.Track(new FolderWatcherService());
        var imageCache = scope.Track(new ImageCacheService(thumbSvc));

        var engine = new FakePlaybackEngine();
        engine.Initialize(headless: true);
        static void DirectDispatch(Action action) => action();
        var playback = new PlaybackViewModel(engine, config, perf, uiDispatch: DirectDispatch);
        var playlist = new PlaylistViewModel(config, fileOps, playlistIo, store, perf, uiDispatch: DirectDispatch);
        var folderTree = new FolderTreeViewModel();
        var translationFactory = new FakeLiveTranslationSessionFactory();

        var main = scope.Track(new MainViewModel(
            config,
            playback,
            playlist,
            folderTree,
            scanner,
            probe,
            store,
            watcher,
            thumbSvc,
            imageCache,
            perf,
            translationFactory,
            overlayTargetOverride: engine,
            folderPickerOverride: folderPicker,
            uiDispatch: DirectDispatch));

        return (main, engine, translationFactory, config, store);
    }

    private static void EnsureWpfApplicationWithThemeOnSta()
    {
        if (Application.Current is not null)
        {
            return;
        }

        var app = new Application
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown
        };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/Lumen2.App;component/Themes/DarkTheme.xaml", UriKind.Absolute)
        });
        app.Resources["BoolToVisibilityConverter"] = new BoolToVisibilityConverter();
        app.Resources["InverseBoolConverter"] = new InverseBoolConverter();
        app.Resources["ZeroToVisibleConverter"] = new ZeroToVisibleConverter();
        app.Resources["NonZeroToVisibleConverter"] = new NonZeroToVisibleConverter();
        app.Resources["NotNullToVisibilityConverter"] = new NotNullToVisibilityConverter();
        app.Resources["PlayingRowBrushConverter"] = new PlayingRowBrushConverter();
        app.Resources["PlayPauseGlyphConverter"] = new PlayPauseGlyphConverter();
        app.Resources["MuteGlyphConverter"] = new MuteGlyphConverter();
        app.Resources["BoolToExpandGlyphConverter"] = new BoolToExpandGlyphConverter();
        app.Resources["MediaTypeGlyphConverter"] = new MediaTypeGlyphConverter();
        app.Resources["TimeFormatConverter"] = new TimeFormatConverter();
        app.Resources["WatchProgressWidthConverter"] = new WatchProgressWidthConverter();
    }

    private static System.Windows.Threading.Dispatcher EnsureStaDispatcher()
    {
        lock (s_staLock)
        {
            if (s_staDispatcher is { HasShutdownStarted: false, HasShutdownFinished: false } existing &&
                s_staThread is { IsAlive: true })
            {
                return existing;
            }

            using var ready = new ManualResetEventSlim(false);
            Exception? initException = null;

            s_staThread = new Thread(() =>
            {
                try
                {
                    EnsureWpfApplicationWithThemeOnSta();
                    s_staDispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                }
                catch (Exception ex)
                {
                    initException = ex;
                }
                finally
                {
                    ready.Set();
                }

                if (initException is null)
                {
                    System.Windows.Threading.Dispatcher.Run();
                }
            })
            {
                IsBackground = true,
                Name = "Lumen2.WpfTestSta"
            };
            s_staThread.SetApartmentState(ApartmentState.STA);
            s_staThread.Start();
            ready.Wait();

            if (initException is not null)
            {
                throw new InvalidOperationException("Failed to initialize WPF test STA dispatcher.", initException);
            }

            return s_staDispatcher!;
        }
    }

    public static void RunOnSta(Action action)
    {
        var dispatcher = EnsureStaDispatcher();
        Exception? captured = null;

        dispatcher.Invoke(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });

        if (captured is not null)
        {
            throw new InvalidOperationException("STA UI test action failed.", captured);
        }
    }
}
