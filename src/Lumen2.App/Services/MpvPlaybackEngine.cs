using Lumen2.Core.Models;
using Lumen2.Playback;
using Lumen2.Translation;

namespace Lumen2.App.Services;

/// <summary>Abstraction over video/audio playback backend enabling clean ViewModel testing.</summary>
public interface IMediaPlaybackEngine : ISubtitleOverlayTarget, IDisposable
{
    /// <summary>True once the underlying playback context is initialized.</summary>
    bool IsInitialized { get; }

    /// <summary>Raised when mpv finishes opening a file.</summary>
    event Action? FileLoaded;

    /// <summary>Raised when playback stops or reaches end-of-file (reason == 0 is EOF).</summary>
    event Action<int, int>? FileEnded;

    /// <summary>Raised after a seek completes.</summary>
    event Action? SeekOccurred;

    /// <summary>Raised periodically as playback position advances (seconds).</summary>
    event Action<double>? TimePositionChanged;

    /// <summary>Raised when media duration changes (seconds).</summary>
    event Action<double>? DurationChanged;

    /// <summary>Raised when volume changes (0..150).</summary>
    event Action<double>? VolumeChanged;

    /// <summary>Raised when playback speed changes.</summary>
    event Action<double>? SpeedChanged;

    /// <summary>Raised when pause state changes.</summary>
    event Action<bool>? PauseChanged;

    /// <summary>Raised when mute state changes.</summary>
    event Action<bool>? MuteChanged;

    /// <summary>Initializes the player backend.</summary>
    void Initialize(long windowHandle = 0, PerformanceProfile profile = PerformanceProfile.Balanced, string gpuAdapter = "Auto", bool headless = false);

    /// <summary>Loads and starts playing a file or stream URL.</summary>
    void LoadFile(string path);

    /// <summary>Stops playback immediately and releases any OS file lock.</summary>
    void Stop();

    /// <summary>Resumes playback.</summary>
    void Play();

    /// <summary>Pauses playback.</summary>
    void Pause();

    /// <summary>Toggles play/pause state.</summary>
    void TogglePause();

    /// <summary>Seeks relative to the current position in seconds.</summary>
    void Seek(double relativeSeconds);

    /// <summary>Seeks to an absolute timestamp in seconds.</summary>
    void SeekTo(double positionSeconds);

    /// <summary>Steps forward one video frame.</summary>
    void FrameStep();

    /// <summary>Steps backward one video frame.</summary>
    void FrameBackStep();

    /// <summary>Sets volume (0..150).</summary>
    void SetVolume(double volume);

    /// <summary>Sets mute state.</summary>
    void SetMute(bool muted);

    /// <summary>Sets playback rate multiplier.</summary>
    void SetSpeed(double speed);

    /// <summary>Enables or disables single-file looping (used for animated GIFs).</summary>
    void SetLoopFile(bool loop);

    /// <summary>Cycles active embedded subtitle track.</summary>
    void CycleSubtitles();

    /// <summary>Cycles active audio track.</summary>
    void CycleAudio();

    /// <summary>Adjusts subtitle delay in seconds.</summary>
    void AdjustSubtitleDelay(double deltaSeconds);

    /// <summary>Adjusts audio delay in seconds.</summary>
    void AdjustAudioDelay(double deltaSeconds);

    /// <summary>Saves a screenshot of the current frame.</summary>
    void Screenshot();

    /// <summary>Loads an external subtitle track (.srt, .ass, .vtt).</summary>
    void LoadExternalSubtitle(string subtitlePath);

    /// <summary>Applies OSD subtitle font size, family, and color.</summary>
    void ApplySubtitleStyle(int fontSize = 0, string? fontName = null, string? color = null);

    /// <summary>Sets A-B loop points (null clears).</summary>
    void SetABLoop(double? startSeconds, double? endSeconds);

    /// <summary>Applies a hardware decoding / scaling performance profile.</summary>
    void ApplyPerformanceProfile(PerformanceProfile profile);

    /// <summary>Reads a numeric property from the player.</summary>
    double GetPropertyDouble(string name);
}

/// <summary>Production <see cref="IMediaPlaybackEngine"/> delegating directly to <see cref="MpvPlayer"/>.</summary>
public sealed class MpvPlaybackEngine : IMediaPlaybackEngine
{
    private readonly MpvPlayer _player;

    /// <summary>Wraps a concrete <see cref="MpvPlayer"/> instance.</summary>
    public MpvPlaybackEngine(MpvPlayer player)
    {
        ArgumentNullException.ThrowIfNull(player);
        _player = player;
        _player.FileLoaded += () => FileLoaded?.Invoke();
        _player.FileEnded += (reason, err) => FileEnded?.Invoke(reason, err);
        _player.SeekOccurred += () => SeekOccurred?.Invoke();
        _player.TimePositionChanged += pos => TimePositionChanged?.Invoke(pos);
        _player.DurationChanged += dur => DurationChanged?.Invoke(dur);
        _player.VolumeChanged += vol => VolumeChanged?.Invoke(vol);
        _player.SpeedChanged += spd => SpeedChanged?.Invoke(spd);
        _player.PauseChanged += paused => PauseChanged?.Invoke(paused);
    }

    /// <summary>Exposes the underlying <see cref="MpvPlayer"/> for advanced diagnostics.</summary>
    public MpvPlayer InnerPlayer => _player;

    /// <inheritdoc />
    public bool IsInitialized => _player.IsInitialized;

    /// <inheritdoc />
    public event Action? FileLoaded;

    /// <inheritdoc />
    public event Action<int, int>? FileEnded;

    /// <inheritdoc />
    public event Action? SeekOccurred;

    /// <inheritdoc />
    public event Action<double>? TimePositionChanged;

    /// <inheritdoc />
    public event Action<double>? DurationChanged;

    /// <inheritdoc />
    public event Action<double>? VolumeChanged;

    /// <inheritdoc />
    public event Action<double>? SpeedChanged;

    /// <inheritdoc />
    public event Action<bool>? PauseChanged;

    /// <inheritdoc />
    public event Action<bool>? MuteChanged;

    /// <inheritdoc />
    public void Initialize(long windowHandle = 0, PerformanceProfile profile = PerformanceProfile.Balanced, string gpuAdapter = "Auto", bool headless = false) =>
        _player.Initialize(windowHandle, profile, gpuAdapter, headless);

    /// <inheritdoc />
    public void LoadFile(string path) => _player.LoadFile(path);

    /// <inheritdoc />
    public void Stop() => _player.Stop();

    /// <inheritdoc />
    public void Play() => _player.Play();

    /// <inheritdoc />
    public void Pause() => _player.Pause();

    /// <inheritdoc />
    public void TogglePause() => _player.TogglePause();

    /// <inheritdoc />
    public void Seek(double relativeSeconds) => _player.Seek(relativeSeconds);

    /// <inheritdoc />
    public void SeekTo(double positionSeconds) => _player.SeekTo(positionSeconds);

    /// <inheritdoc />
    public void FrameStep() => _player.FrameStep();

    /// <inheritdoc />
    public void FrameBackStep() => _player.FrameBackStep();

    /// <inheritdoc />
    public void SetVolume(double volume) => _player.SetVolume(volume);

    /// <inheritdoc />
    public void SetMute(bool muted)
    {
        _player.CommandArray("set", "mute", muted ? "yes" : "no");
        MuteChanged?.Invoke(muted);
    }

    /// <inheritdoc />
    public void SetSpeed(double speed) => _player.SetSpeed(speed);

    /// <inheritdoc />
    public void SetLoopFile(bool loop) => _player.SetLoopFile(loop);

    /// <inheritdoc />
    public void CycleSubtitles() => _player.CycleSubtitles();

    /// <inheritdoc />
    public void CycleAudio() => _player.CycleAudio();

    /// <inheritdoc />
    public void AdjustSubtitleDelay(double deltaSeconds) => _player.AdjustSubtitleDelay(deltaSeconds);

    /// <inheritdoc />
    public void AdjustAudioDelay(double deltaSeconds) => _player.AdjustAudioDelay(deltaSeconds);

    /// <inheritdoc />
    public void Screenshot() => _player.Screenshot();

    /// <inheritdoc />
    public void LoadExternalSubtitle(string subtitlePath) => _player.LoadExternalSubtitle(subtitlePath);

    /// <inheritdoc />
    public void ApplySubtitleStyle(int fontSize = 0, string? fontName = null, string? color = null) =>
        _player.ApplySubtitleStyle(fontSize, fontName, color);

    /// <inheritdoc />
    public void SetABLoop(double? startSeconds, double? endSeconds) => _player.SetABLoop(startSeconds, endSeconds);

    /// <inheritdoc />
    public void ApplyPerformanceProfile(PerformanceProfile profile) => _player.ApplyPerformanceProfile(profile);

    /// <inheritdoc />
    public double GetPropertyDouble(string name) => _player.GetPropertyDouble(name) ?? double.NaN;

    /// <inheritdoc />
    public void SetAssOverlay(int overlayId, string assEventsData, int resX = 1280, int resY = 720)
    {
        if (_player.IsInitialized)
        {
            _player.SetAssOverlay(overlayId, assEventsData, resX, resY);
        }
    }

    /// <inheritdoc />
    public void ClearAssOverlay(int overlayId)
    {
        if (_player.IsInitialized)
        {
            _player.ClearAssOverlay(overlayId);
        }
    }

    /// <inheritdoc />
    public void Dispose() => _player.Dispose();
}
