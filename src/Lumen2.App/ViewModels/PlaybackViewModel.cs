using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Input;
using Lumen2.App.Helpers;
using Lumen2.App.Services;
using Lumen2.Core.Models;
using Lumen2.Playback.Interop;
using Lumen2.Services;

namespace Lumen2.App.ViewModels;

/// <summary>Coordinates active media playback state, transport controls, and libmpv event synchronization.</summary>
public sealed class PlaybackViewModel : ViewModelBase, IDisposable
{
    private static readonly double[] SpeedSteps = [0.5, 0.75, 1.0, 1.25, 1.5, 2.0, 3.0];

    private readonly IMediaPlaybackEngine _engine;
    private readonly ConfigService _configService;
    private readonly PerformanceLogService? _perfLog;
    private readonly Action<Action>? _uiDispatch;
    private bool _disposed;
    private bool _isSyncingFromEngine;
    private bool _isUserSeeking;

    private double _position;
    private double _duration;
    private double _volume = 100;
    private bool _isMuted;
    private bool _isPaused = true;
    private bool _hasActiveMedia;
    private bool _isGifLooping;
    private string? _pendingLoadPath;
    private bool _pendingLoopFile;
    private double _speed = 1.0;
    private double _subtitleDelay;
    private double _audioDelay;
    private double? _abLoopStart;
    private double? _abLoopEnd;
    private int _videoRotateDegrees;
    private bool _isCroppedFill;
    private bool _isDialogueNormalized;
    private string _currentMediaPath = string.Empty;
    private (PerformanceProfile Profile, int Size, string Name, string Color, bool Top, bool Box, int Margin, int PositionPercent)? _lastSubtitleConfig;

    /// <summary>Creates a PlaybackViewModel backed by <paramref name="engine"/> and shared <paramref name="configService"/>.</summary>
    public PlaybackViewModel(
        IMediaPlaybackEngine engine,
        ConfigService configService,
        PerformanceLogService? perfLog = null,
        Action<Action>? uiDispatch = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(configService);

        _engine = engine;
        _configService = configService;
        _perfLog = perfLog;
        _uiDispatch = uiDispatch;
        _isDialogueNormalized = _configService.GetSnapshot().DialogueNormalize;

        WireEngineEvents();
        _configService.ConfigChanged += OnConfigChanged;

        TogglePlayPauseCommand = new RelayCommand(TogglePlayPause);
        StopCommand = new RelayCommand(Stop);
        SeekForwardCommand = new RelayCommand(() => SeekRelative(_configService.GetSnapshot().SeekSeconds));
        SeekBackwardCommand = new RelayCommand(() => SeekRelative(-_configService.GetSnapshot().SeekSeconds));
        StepForwardCommand = new RelayCommand(() => _engine.FrameStep());
        StepBackwardCommand = new RelayCommand(() => _engine.FrameBackStep());
        ToggleMuteCommand = new RelayCommand(ToggleMute);
        CycleSpeedCommand = new RelayCommand(CycleSpeed);
        ResetSpeedCommand = new RelayCommand(() => SetSpeed(1.0));
        CycleSubtitlesCommand = new RelayCommand(() => _engine.CycleSubtitles());
        CycleAudioCommand = new RelayCommand(() => _engine.CycleAudio());
        IncreaseSubDelayCommand = new RelayCommand(() => AdjustSubDelay(0.1));
        DecreaseSubDelayCommand = new RelayCommand(() => AdjustSubDelay(-0.1));
        IncreaseAudioDelayCommand = new RelayCommand(() => AdjustAudioDelay(0.1));
        DecreaseAudioDelayCommand = new RelayCommand(() => AdjustAudioDelay(-0.1));
        ResetDelaysCommand = new RelayCommand(ResetDelays);
        RotateVideoCommand = new RelayCommand(RotateVideoClockwise);
        ToggleCropFillCommand = new RelayCommand(ToggleCropFill);
        ToggleDialogueNormalizeCommand = new RelayCommand(ToggleDialogueNormalize);
        ScreenshotCommand = new RelayCommand(() => _engine.Screenshot());
        ToggleAbLoopCommand = new RelayCommand(ToggleAbLoop);
    }

    /// <summary>Raised whenever playback time advances (seconds).</summary>
    public event Action<double>? PositionObserved;

    /// <summary>Raised when a seek completes with the new player timestamp (seconds).</summary>
    public event Action<double>? SeekCompleted;

    /// <summary>Raised when a non-looping file reaches end-of-file naturally.</summary>
    public event Action? EndOfFileReached;

    /// <summary>Raised when the engine finishes opening a media item.</summary>
    public event Action? MediaLoaded;

    /// <summary>Raised when the active audio track (<c>aid</c>) changes.</summary>
    public event Action<long>? AudioTrackChanged;

    /// <summary>Raised when active video dimensions (width, height) are observed.</summary>
    public event Action<int, int>? VideoSizeChanged;

    /// <summary>Underlying playback engine.</summary>
    public IMediaPlaybackEngine Engine => _engine;

    /// <summary>True once libmpv has been initialized against a window or headless context.</summary>
    public bool IsInitialized => _engine.IsInitialized;

    /// <summary>Current playback timestamp in seconds.</summary>
    public double Position
    {
        get => _position;
        set
        {
            if (SetField(ref _position, Math.Max(0, value)))
            {
                OnPropertyChanged(nameof(PositionText));
                if (!_isSyncingFromEngine && !_isUserSeeking && _engine.IsInitialized)
                {
                    _engine.SeekTo(_position);
                }
            }
        }
    }

    /// <summary>Total media duration in seconds.</summary>
    public double Duration
    {
        get => _duration;
        private set
        {
            if (SetField(ref _duration, Math.Max(0, value)))
            {
                OnPropertyChanged(nameof(DurationText));
            }
        }
    }

    /// <summary>Formatted position string ("MM:SS" or "H:MM:SS").</summary>
    public string PositionText => DisplayFormatHelper.FormatDuration(Position);

    /// <summary>Formatted duration string.</summary>
    public string DurationText => DisplayFormatHelper.FormatDuration(Duration);

    /// <summary>Audio volume (0..150).</summary>
    public double Volume
    {
        get => _volume;
        set
        {
            var clamped = Math.Clamp(value, 0, 150);
            if (SetField(ref _volume, clamped) && !_isSyncingFromEngine && _engine.IsInitialized)
            {
                _engine.SetVolume(clamped);
            }
        }
    }

    /// <summary>True when audio output is muted.</summary>
    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            if (SetField(ref _isMuted, value) && !_isSyncingFromEngine && _engine.IsInitialized)
            {
                _engine.SetMute(value);
            }
        }
    }

    /// <summary>True when playback is paused or idle.</summary>
    public bool IsPaused
    {
        get => _isPaused;
        private set => SetField(ref _isPaused, value);
    }

    /// <summary>True while a video or audio track is loaded.</summary>
    public bool HasActiveMedia
    {
        get => _hasActiveMedia;
        private set => SetField(ref _hasActiveMedia, value);
    }

    /// <summary>True when single-file infinite looping is active (e.g. for animated GIFs).</summary>
    public bool IsGifLooping
    {
        get => _isGifLooping;
        private set => SetField(ref _isGifLooping, value);
    }

    /// <summary>Playback rate multiplier (0.25x..4.0x).</summary>
    public double Speed
    {
        get => _speed;
        private set
        {
            if (SetField(ref _speed, value))
            {
                OnPropertyChanged(nameof(SpeedText));
            }
        }
    }

    /// <summary>Formatted playback speed indicator ("1.0x").</summary>
    public string SpeedText => string.Create(CultureInfo.InvariantCulture, $"{Speed:0.##}x");

    /// <summary>Active A-B loop indicator badge.</summary>
    public string AbLoopText => (_abLoopStart, _abLoopEnd) switch
    {
        (null, null) => string.Empty,
        (not null, null) => string.Create(CultureInfo.InvariantCulture, $"A: {DisplayFormatHelper.FormatDuration(_abLoopStart.Value)}"),
        (not null, not null) => string.Create(CultureInfo.InvariantCulture, $"A-B: {DisplayFormatHelper.FormatDuration(_abLoopStart.Value)}-{DisplayFormatHelper.FormatDuration(_abLoopEnd.Value)}"),
        _ => string.Empty
    };

    /// <summary>Full path or URI currently loaded in the player.</summary>
    public string CurrentMediaPath => _currentMediaPath;

    /// <summary>Toggles play and pause.</summary>
    public ICommand TogglePlayPauseCommand { get; }

    /// <summary>Stops playback immediately and unlocks any open media file.</summary>
    public ICommand StopCommand { get; }

    /// <summary>Seeks forward by configured interval.</summary>
    public ICommand SeekForwardCommand { get; }

    /// <summary>Seeks backward by configured interval.</summary>
    public ICommand SeekBackwardCommand { get; }

    /// <summary>Steps forward one frame.</summary>
    public ICommand StepForwardCommand { get; }

    /// <summary>Steps backward one frame.</summary>
    public ICommand StepBackwardCommand { get; }

    /// <summary>Toggles audio mute.</summary>
    public ICommand ToggleMuteCommand { get; }

    /// <summary>Cycles playback speed presets.</summary>
    public ICommand CycleSpeedCommand { get; }

    /// <summary>Resets playback speed to 1.0x.</summary>
    public ICommand ResetSpeedCommand { get; }

    /// <summary>Cycles active embedded subtitle stream.</summary>
    public ICommand CycleSubtitlesCommand { get; }

    /// <summary>Cycles active audio track.</summary>
    public ICommand CycleAudioCommand { get; }

    /// <summary>Shifts subtitles +100ms.</summary>
    public ICommand IncreaseSubDelayCommand { get; }

    /// <summary>Shifts subtitles -100ms.</summary>
    public ICommand DecreaseSubDelayCommand { get; }

    /// <summary>Shifts audio +100ms.</summary>
    public ICommand IncreaseAudioDelayCommand { get; }

    /// <summary>Shifts audio -100ms.</summary>
    public ICommand DecreaseAudioDelayCommand { get; }

    /// <summary>Captures a screenshot via libmpv.</summary>
    public ICommand ScreenshotCommand { get; }

    /// <summary>Cycles A -> A-B -> Clear loop markers.</summary>
    public ICommand ToggleAbLoopCommand { get; }

    /// <summary>Resets subtitle and audio timing delays to 0 seconds.</summary>
    public ICommand ResetDelaysCommand { get; }

    /// <summary>Rotates active video clockwise in 90-degree steps.</summary>
    public ICommand RotateVideoCommand { get; }

    /// <summary>Toggles between fit-inside and cropped fill (<c>panscan = 1.0</c>).</summary>
    public ICommand ToggleCropFillCommand { get; }

    /// <summary>Toggles dynamic dialogue normalization (<c>dynaudnorm</c>).</summary>
    public ICommand ToggleDialogueNormalizeCommand { get; }

    /// <summary>Current cumulative subtitle delay adjustment in seconds.</summary>
    public double SubtitleDelay => _subtitleDelay;

    /// <summary>Current cumulative audio delay adjustment in seconds.</summary>
    public double AudioDelay => _audioDelay;

    /// <summary>Current clockwise video rotation angle in degrees (<c>0, 90, 180, 270</c>).</summary>
    public int VideoRotateDegrees => _videoRotateDegrees;

    /// <summary>True when video pan-and-scan crop-to-fill is enabled.</summary>
    public bool IsCroppedFill => _isCroppedFill;

    /// <summary>True when dynamic dialogue audio normalization is enabled.</summary>
    public bool IsDialogueNormalized => _isDialogueNormalized;

    /// <summary>Initializes the playback engine against a child window handle or headless mode.</summary>
    public void Initialize(long windowHandle, bool headless = false)
    {
        if (_engine.IsInitialized)
        {
            return;
        }

        using var scope = _perfLog?.Measure("playback", "mpv_initialize");
        var cfg = _configService.GetSnapshot();
        _engine.Initialize(windowHandle, cfg.PlaybackProfile, cfg.GpuAdapter, headless);
        ApplyConfiguredSubtitleStyle(cfg);
        _engine.SetDialogueNormalize(_isDialogueNormalized);

        if (!string.IsNullOrWhiteSpace(_pendingLoadPath))
        {
            var pendingPath = _pendingLoadPath;
            var pendingLoop = _pendingLoopFile;
            _pendingLoadPath = null;
            _pendingLoopFile = false;
            ApplyMediaLoadToEngine(pendingPath, pendingLoop);
        }
    }

    /// <summary>Loads and plays a media file or stream URL, applying infinite loop automatically for .gif and .gifv.</summary>
    public void LoadMedia(string path, bool? forceLoop = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var isLooping = forceLoop ?? SupportedExtensions.IsLoopingAnimation(path);
        _currentMediaPath = path;
        _abLoopStart = null;
        _abLoopEnd = null;
        OnPropertyChanged(nameof(AbLoopText));

        IsGifLooping = isLooping;
        SetPositionFromEngine(0);
        Duration = 0;
        HasActiveMedia = true;
        IsPaused = false;

        if (!_engine.IsInitialized)
        {
            _pendingLoadPath = path;
            _pendingLoopFile = isLooping;
            return;
        }

        _pendingLoadPath = null;
        _pendingLoopFile = false;
        ApplyMediaLoadToEngine(path, isLooping);
    }

    private void ApplyMediaLoadToEngine(string path, bool loopFile)
    {
        _engine.SetLoopFile(loopFile);
        _engine.SetABLoop(null, null);
        _engine.LoadFile(path);
        // keep-open=yes leaves pause=yes after the previous track hits EOF, so explicitly unpause the loaded item.
        _engine.Play();
        IsPaused = false;
    }

    /// <summary>Stops playback immediately, clears looping/overlays, and releases OS file handles.</summary>
    public void Stop()
    {
        _currentMediaPath = string.Empty;
        _pendingLoadPath = null;
        _pendingLoopFile = false;
        _abLoopStart = null;
        _abLoopEnd = null;
        OnPropertyChanged(nameof(AbLoopText));

        IsGifLooping = false;
        if (_engine.IsInitialized)
        {
            _engine.SetLoopFile(false);
            _engine.SetABLoop(null, null);
            _engine.ClearAssOverlay(1);
            _engine.Stop();
        }

        HasActiveMedia = false;
        IsPaused = true;
        SetPositionFromEngine(0);
        Duration = 0;
    }

    /// <summary>Toggles play/pause.</summary>
    public void TogglePlayPause()
    {
        if (_engine.IsInitialized)
        {
            _engine.TogglePause();
        }
    }

    /// <summary>Seeks relative to current playback time.</summary>
    public void SeekRelative(double deltaSeconds)
    {
        if (_engine.IsInitialized && HasActiveMedia)
        {
            _engine.Seek(deltaSeconds);
        }
    }

    /// <summary>Seeks to an absolute timestamp in seconds.</summary>
    public void SeekTo(double positionSeconds)
    {
        if (!_engine.IsInitialized)
        {
            return;
        }

        var clamped = Math.Max(0, positionSeconds);
        SetPositionFromEngine(clamped);
        _engine.SeekTo(clamped);
    }

    /// <summary>Marks slider thumb drag start so periodic engine updates do not snap the slider.</summary>
    public void BeginSeekDrag() => _isUserSeeking = true;

    /// <summary>Commits slider thumb drag target to the playback engine.</summary>
    public void EndSeekDrag(double targetSeconds)
    {
        _isUserSeeking = false;
        SeekTo(targetSeconds);
    }

    /// <summary>Adjusts audio volume relative to the current level.</summary>
    public void AdjustVolume(double delta) => Volume += delta;

    /// <summary>Toggles mute state.</summary>
    public void ToggleMute() => IsMuted = !IsMuted;

    /// <summary>Sets playback rate multiplier.</summary>
    public void SetSpeed(double rate)
    {
        var clamped = Math.Clamp(rate, 0.25, 4.0);
        Speed = clamped;
        if (_engine.IsInitialized)
        {
            _engine.SetSpeed(clamped);
        }
    }

    /// <summary>Cycles to the next standard playback speed preset.</summary>
    public void CycleSpeed()
    {
        var idx = Array.FindIndex(SpeedSteps, s => s > Speed + 0.01);
        SetSpeed(idx >= 0 ? SpeedSteps[idx] : SpeedSteps[0]);
    }

    /// <summary>Steps playback speed down to the previous preset (symmetric with <see cref="CycleSpeed"/>).</summary>
    public void StepSpeedDown()
    {
        var idx = Array.FindLastIndex(SpeedSteps, s => s < Speed - 0.01);
        SetSpeed(idx >= 0 ? SpeedSteps[idx] : SpeedSteps[^1]);
    }

    /// <summary>Cycles A-B loop state (Set A -> Set B -> Clear).</summary>
    public void ToggleAbLoop()
    {
        if (!HasActiveMedia || !_engine.IsInitialized)
        {
            return;
        }

        if (_abLoopStart is null)
        {
            _abLoopStart = Position;
            _abLoopEnd = null;
            _engine.SetABLoop(_abLoopStart, null);
        }
        else if (_abLoopEnd is null)
        {
            var end = Math.Max(Position, _abLoopStart.Value + 0.2);
            _abLoopEnd = end;
            _engine.SetABLoop(_abLoopStart, _abLoopEnd);
        }
        else
        {
            _abLoopStart = null;
            _abLoopEnd = null;
            _engine.SetABLoop(null, null);
        }

        OnPropertyChanged(nameof(AbLoopText));
    }

    /// <summary>Loads an external subtitle file into mpv.</summary>
    public void LoadExternalSubtitle(string subtitlePath)
    {
        if (_engine.IsInitialized && !string.IsNullOrWhiteSpace(subtitlePath))
        {
            _engine.LoadExternalSubtitle(subtitlePath);
        }
    }

    /// <summary>Returns the active 0-based FFmpeg stream index reported by the engine, or <see langword="null"/>.</summary>
    public int? GetActiveAudioStreamIndex() =>
        _engine.IsInitialized ? _engine.GetActiveAudioStreamIndex() : null;

    /// <summary>Returns the current video dimensions (width, height) from the engine, or <c>(0, 0)</c>.</summary>
    public (int Width, int Height) GetVideoDimensions() =>
        _engine.IsInitialized ? _engine.GetVideoDimensions() : (0, 0);

    private void AdjustSubDelay(double delta)
    {
        _subtitleDelay += delta;
        OnPropertyChanged(nameof(SubtitleDelay));
        if (_engine.IsInitialized)
        {
            _engine.AdjustSubtitleDelay(delta);
        }
    }

    private void AdjustAudioDelay(double delta)
    {
        _audioDelay += delta;
        OnPropertyChanged(nameof(AudioDelay));
        if (_engine.IsInitialized)
        {
            _engine.AdjustAudioDelay(delta);
        }
    }

    /// <summary>Resets subtitle and audio timing offsets back to zero seconds.</summary>
    public void ResetDelays()
    {
        _subtitleDelay = 0;
        _audioDelay = 0;
        OnPropertyChanged(nameof(SubtitleDelay));
        OnPropertyChanged(nameof(AudioDelay));
        if (_engine.IsInitialized)
        {
            _engine.ResetDelays();
        }
    }

    /// <summary>Rotates video output clockwise in 90-degree increments.</summary>
    public void RotateVideoClockwise()
    {
        _videoRotateDegrees = (_videoRotateDegrees + 90) % 360;
        OnPropertyChanged(nameof(VideoRotateDegrees));
        if (_engine.IsInitialized)
        {
            _engine.SetVideoRotate(_videoRotateDegrees);
        }
    }

    /// <summary>Toggles between fit-inside and cropped pan-and-scan fill.</summary>
    public void ToggleCropFill()
    {
        _isCroppedFill = !_isCroppedFill;
        OnPropertyChanged(nameof(IsCroppedFill));
        if (_engine.IsInitialized)
        {
            _engine.SetVideoPanscan(_isCroppedFill ? 1.0 : 0.0);
        }
    }

    /// <summary>Toggles dynamic dialogue audio normalization and saves it to configuration.</summary>
    public void ToggleDialogueNormalize()
    {
        _isDialogueNormalized = !_isDialogueNormalized;
        OnPropertyChanged(nameof(IsDialogueNormalized));
        if (_engine.IsInitialized)
        {
            _engine.SetDialogueNormalize(_isDialogueNormalized);
        }

        _configService.Update(c => c.DialogueNormalize = _isDialogueNormalized);
    }

    /// <summary>Returns available audio tracks reported by the playback backend.</summary>
    public IReadOnlyList<MediaTrackInfo> GetAudioTracks() =>
        _engine.IsInitialized
            ? _engine.GetMediaTracks().Where(static t => string.Equals(t.Type, "audio", StringComparison.OrdinalIgnoreCase)).ToList()
            : [];

    /// <summary>Returns available subtitle tracks reported by the playback backend.</summary>
    public IReadOnlyList<MediaTrackInfo> GetSubtitleTracks() =>
        _engine.IsInitialized
            ? _engine.GetMediaTracks().Where(static t => string.Equals(t.Type, "sub", StringComparison.OrdinalIgnoreCase)).ToList()
            : [];

    /// <summary>Selects an embedded audio track ID (<c>aid</c>).</summary>
    public void SelectAudioTrack(long trackId)
    {
        if (_engine.IsInitialized)
        {
            _engine.SelectAudioTrack(trackId);
        }
    }

    /// <summary>Selects an embedded subtitle track ID (<c>sid</c>), or disables subtitles when &lt;= 0.</summary>
    public void SelectSubtitleTrack(long trackId)
    {
        if (_engine.IsInitialized)
        {
            _engine.SelectSubtitleTrack(trackId);
        }
    }

    /// <summary>Collects live playback stats from the active backend when initialized.</summary>
    public IReadOnlyDictionary<string, string> GetPlaybackStats() =>
        _engine.IsInitialized ? _engine.GetPlaybackStats() : new Dictionary<string, string>();

    private void WireEngineEvents()
    {
        _engine.TimePositionChanged += pos => Dispatch(() =>
        {
            if (!_isUserSeeking)
            {
                SetPositionFromEngine(pos);
            }

            PositionObserved?.Invoke(pos);
        });

        _engine.DurationChanged += dur => Dispatch(() => Duration = dur);

        _engine.VolumeChanged += vol => Dispatch(() =>
        {
            _isSyncingFromEngine = true;
            try
            {
                Volume = vol;
            }
            finally
            {
                _isSyncingFromEngine = false;
            }
        });

        _engine.MuteChanged += muted => Dispatch(() =>
        {
            _isSyncingFromEngine = true;
            try
            {
                IsMuted = muted;
            }
            finally
            {
                _isSyncingFromEngine = false;
            }
        });

        _engine.SpeedChanged += spd => Dispatch(() => Speed = spd);
        _engine.PauseChanged += paused => Dispatch(() => IsPaused = paused);
        _engine.AudioTrackChanged += aid => Dispatch(() => AudioTrackChanged?.Invoke(aid));
        _engine.VideoSizeChanged += (w, h) => Dispatch(() => VideoSizeChanged?.Invoke(w, h));

        _engine.FileLoaded += () => Dispatch(() =>
        {
            HasActiveMedia = true;
            MediaLoaded?.Invoke();
        });

        _engine.SeekOccurred += () => Dispatch(() =>
        {
            // MPV_EVENT_SEEK is only the seek request; completion is published by PlaybackRestarted.
        });
        _engine.PlaybackRestarted += () => Dispatch(() =>
        {
            var pos = _engine.IsInitialized ? _engine.GetPropertyDouble("time-pos") : Position;
            if (double.IsFinite(pos) && pos >= 0) SetPositionFromEngine(pos);
            SeekCompleted?.Invoke(double.IsFinite(pos) && pos >= 0 ? pos : Position);
        });

        _engine.FileEnded += (reason, _) => Dispatch(() =>
        {
            if ((MpvEndFileReason)reason == MpvEndFileReason.Eof && !IsGifLooping)
            {
                EndOfFileReached?.Invoke();
            }
        });
    }

    private void SetPositionFromEngine(double value)
    {
        _isSyncingFromEngine = true;
        try
        {
            Position = value;
        }
        finally
        {
            _isSyncingFromEngine = false;
        }
    }

    private void OnConfigChanged(object? sender, AppConfig cfg)
    {
        if (!_engine.IsInitialized)
        {
            return;
        }

        var style = (cfg.PlaybackProfile, cfg.SubFontSize, cfg.SubFontName ?? string.Empty, cfg.SubColor ?? string.Empty, cfg.SubPositionTop, cfg.SubBackgroundBox, cfg.SubMarginVertical, cfg.SubVerticalPositionPercent);
        if (_lastSubtitleConfig is not { Profile: var oldProfile } || oldProfile != cfg.PlaybackProfile)
            _engine.ApplyPerformanceProfile(cfg.PlaybackProfile);
        if (_lastSubtitleConfig != style) ApplyConfiguredSubtitleStyle(cfg);
        _lastSubtitleConfig = style;
        if (_isDialogueNormalized != cfg.DialogueNormalize)
        {
            _isDialogueNormalized = cfg.DialogueNormalize;
            _engine.SetDialogueNormalize(_isDialogueNormalized);
            OnPropertyChanged(nameof(IsDialogueNormalized));
        }
    }

    private void ApplyConfiguredSubtitleStyle(AppConfig cfg) =>
        _engine.ApplySubtitleStyle(
            cfg.SubFontSize,
            string.IsNullOrWhiteSpace(cfg.SubFontName) ? null : cfg.SubFontName,
            string.IsNullOrWhiteSpace(cfg.SubColor) ? null : cfg.SubColor,
            cfg.SubVerticalPositionPercent is >= 1 and <= 100 ? cfg.SubVerticalPositionPercent : (cfg.SubPositionTop ? 0 : 100));

    private void Dispatch(Action action) => UiDispatcher.Post(_uiDispatch, action);

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _configService.ConfigChanged -= OnConfigChanged;
        _engine.Dispose();
    }
}
