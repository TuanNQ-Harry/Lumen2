using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Lumen2.Core.Models;
using Lumen2.Playback.Interop;

namespace Lumen2.Playback;

/// <summary>
/// Managed wrapper for <c>libmpv-2.dll</c> lifecycle, playback control, typed property observation,
/// and native ASS <c>osd-overlay</c> rendering.
/// </summary>
public sealed class MpvPlayer : IDisposable, IDuckingVolumeTarget
{
    private const ulong ObserveIdPause = 1;
    private const ulong ObserveIdTimePos = 2;
    private const ulong ObserveIdDuration = 3;
    private const ulong ObserveIdVolume = 4;
    private const ulong ObserveIdSpeed = 5;
    private const ulong ObserveIdVideoWidth = 6;
    private const ulong ObserveIdVideoHeight = 7;
    private const ulong ObserveIdAid = 8;
    private const ulong ObserveIdEofReached = 9;

    private const int EventThreadJoinTimeoutMs = 3000;
    private const double WaitEventTimeoutSeconds = 0.5;

    private readonly object _lifecycleLock = new();
    private readonly object _callLock = new();
    private readonly object _teardownLock = new();
    private readonly object _volumeLock = new();

    private IntPtr _mpvHandle;
    private IntPtr _pendingDestroyHandle;
    private Thread? _eventThread;
    private volatile bool _running;
    private volatile bool _loopFileEnabled;
    private int _disposed;
    private int _activeCalls;
    private int _lastEofReached;
    private int _eofEmittedForCurrentFile;
    private double _baseVolume = 100.0;
    private double _duckFactor = 1.0;
    private double? _pendingVolumeEcho;

    /// <summary>Raised when mpv finishes reading headers and starts decoding a media file.</summary>
    public event Action? FileLoaded;

    /// <summary>Raised when playback of the current file ends, passing (reason, error).</summary>
    public event Action<int, int>? FileEnded;

    /// <summary>Raised when mpv posts <c>MPV_EVENT_SHUTDOWN</c>.</summary>
    public event Action? Shutdown;

    /// <summary>Raised immediately when mpv posts <c>MPV_EVENT_SEEK</c>.</summary>
    public event Action? SeekOccurred;

    /// <summary>Raised when mpv posts <c>MPV_EVENT_PLAYBACK_RESTART</c> (playback start or seek completion).</summary>
    public event Action? PlaybackRestarted;

    /// <summary>Raised when observed <c>time-pos</c> (<c>MPV_FORMAT_DOUBLE</c>) updates with a finite value.</summary>
    public event Action<double>? TimePositionChanged;

    /// <summary>Raised when observed <c>duration</c> (<c>MPV_FORMAT_DOUBLE</c>) updates with a finite value.</summary>
    public event Action<double>? DurationChanged;

    /// <summary>Raised when observed <c>volume</c> (<c>MPV_FORMAT_DOUBLE</c>) updates with a finite value.</summary>
    public event Action<double>? VolumeChanged;

    /// <summary>Raised when observed <c>speed</c> (<c>MPV_FORMAT_DOUBLE</c>) updates with a finite value.</summary>
    public event Action<double>? SpeedChanged;

    /// <summary>Raised when observed <c>pause</c> (<c>MPV_FORMAT_FLAG</c>) updates.</summary>
    public event Action<bool>? PauseChanged;

    /// <summary>Raised when observed <c>video-params/w</c> (<c>MPV_FORMAT_INT64</c>) updates.</summary>
    public event Action<long>? VideoWidthChanged;

    /// <summary>Raised when observed <c>video-params/h</c> (<c>MPV_FORMAT_INT64</c>) updates.</summary>
    public event Action<long>? VideoHeightChanged;

    /// <summary>Raised when observed <c>aid</c> (<c>MPV_FORMAT_INT64</c>) active audio track ID changes.</summary>
    public event Action<long>? AudioTrackChanged;

    /// <summary>Whether the underlying libmpv handle has been initialized and not disposed.</summary>
    public bool IsInitialized =>
        Volatile.Read(ref _mpvHandle) != IntPtr.Zero && Volatile.Read(ref _disposed) == 0;

    /// <summary>Raw <c>mpv_handle*</c> pointer, or <see cref="IntPtr.Zero"/> when uninitialized or disposed.</summary>
    public IntPtr Handle => Volatile.Read(ref _mpvHandle);

    /// <summary>Gets the temporary ducking multiplier applied to the base volume.</summary>
    public double DuckFactor { get { lock (_volumeLock) return _duckFactor; } }

    /// <summary>
    /// Initializes the underlying libmpv instance, configures options, observes key properties,
    /// and starts the dedicated event loop thread. Serialized with <see cref="Dispose"/>.
    /// </summary>
    /// <param name="windowHandle">HWND to embed video output in, or <c>0</c> for off-screen/headless.</param>
    /// <param name="profile">Performance/quality profile.</param>
    /// <param name="gpuAdapter">D3D11 GPU adapter name or <c>"Auto"</c>.</param>
    /// <param name="headless">When <see langword="true"/>, forces <c>vo="null"</c>, <c>ao="null"</c>, and <c>hwdec="no"</c> for windowless tests.</param>
    public void Initialize(
        long windowHandle = 0,
        PerformanceProfile profile = PerformanceProfile.Balanced,
        string gpuAdapter = "Auto",
        bool headless = false)
    {
        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (Volatile.Read(ref _mpvHandle) != IntPtr.Zero)
            {
                throw new InvalidOperationException("MpvPlayer is already initialized.");
            }

            IntPtr handle = MpvNative.mpv_create();
            if (handle == IntPtr.Zero)
            {
                throw new InvalidOperationException(
                    "Failed to create mpv instance. Is libmpv-2.dll in the application directory?");
            }

            try
            {
                ConfigurePreInitOptions(handle, windowHandle, profile, gpuAdapter, headless);

                int err = MpvNative.mpv_initialize(handle);
                if (err < 0)
                {
                    throw new InvalidOperationException($"mpv_initialize failed: {MpvNative.GetError(err)}");
                }

                ApplyPerformanceProfileCore(handle, profile);
                ObserveCoreProperties(handle);

                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

                lock (_callLock)
                {
                    ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                    Volatile.Write(ref _mpvHandle, handle);
                }

                _running = true;
                var eventThread = new Thread(() => EventLoop(handle))
                {
                    IsBackground = true,
                    Name = "MpvEventLoop",
                };
                _eventThread = eventThread;
                eventThread.Start();
            }
            catch
            {
                _running = false;
                lock (_callLock)
                {
                    Volatile.Write(ref _mpvHandle, IntPtr.Zero);
                }

                _eventThread = null;
                MpvNative.mpv_terminate_destroy(handle);
                throw;
            }
        }
    }

    /// <summary>
    /// Overload accepting a numeric <see cref="PerformanceProfile"/> integer value.
    /// </summary>
    public void Initialize(long windowHandle, int profile, string gpuAdapter = "Auto", bool headless = false) =>
        Initialize(windowHandle, (PerformanceProfile)profile, gpuAdapter, headless);

    /// <summary>
    /// Applies post-initialization scaling, debanding, sync, and cache properties for <paramref name="profile"/>.
    /// </summary>
    public void ApplyPerformanceProfile(PerformanceProfile profile)
    {
        IntPtr handle = AcquireHandleOrThrow();
        try
        {
            ApplyPerformanceProfileCore(handle, profile);
        }
        finally
        {
            ReleaseHandle();
        }
    }

    /// <summary>
    /// Overload accepting a numeric <see cref="PerformanceProfile"/> integer value.
    /// </summary>
    public void ApplyPerformanceProfile(int profile) =>
        ApplyPerformanceProfile((PerformanceProfile)profile);

    /// <summary>Loads a media file into mpv using the array command API.</summary>
    public void LoadFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Volatile.Write(ref _lastEofReached, 0);
        Volatile.Write(ref _eofEmittedForCurrentFile, 0);
        CommandArray("loadfile", path);
    }

    /// <summary>Resumes playback.</summary>
    public void Play() => SetPropertyWithLease("pause", "no");

    /// <summary>Pauses playback.</summary>
    public void Pause() => SetPropertyWithLease("pause", "yes");

    /// <summary>Toggles pause state.</summary>
    public void TogglePause() => Command("cycle pause");

    /// <summary>Stops playback and clears the playlist so Windows file handles release immediately.</summary>
    public void Stop()
    {
        Volatile.Write(ref _lastEofReached, 0);
        Volatile.Write(ref _eofEmittedForCurrentFile, 0);
        IntPtr handle = AcquireHandleOrThrow();
        try
        {
            StopCore(handle);
        }
        finally
        {
            ReleaseHandle();
        }
    }

    /// <summary>Seeks relative to the current playback position by <paramref name="seconds"/>.</summary>
    public void Seek(double seconds) =>
        CommandArray(BuildSeekArgs(seconds, absolute: false));

    /// <summary>Seeks to an absolute timestamp in <paramref name="seconds"/>.</summary>
    public void SeekTo(double seconds) =>
        CommandArray(BuildSeekArgs(seconds, absolute: true));

    /// <summary>Seeks relative to duration by a percentage offset.</summary>
    public void SeekPercent(double percent)
    {
        ValidateFinite(percent, nameof(percent));
        IntPtr handle = AcquireHandleOrThrow();
        try
        {
            int err = MpvNative.mpv_get_property(handle, "duration", MpvNative.MPV_FORMAT_DOUBLE, out double duration);
            if (err >= 0 && duration > 0 && double.IsFinite(duration))
            {
                double offset = duration * (percent / 100.0);
                CommandArrayCore(handle, BuildSeekArgs(offset, absolute: false));
            }
        }
        finally
        {
            ReleaseHandle();
        }
    }

    /// <summary>Sets volume clamped to <c>[0, 150]</c> using invariant formatting.</summary>
    public void SetVolume(double volume)
    {
        ValidateFinite(volume, nameof(volume));
        double effective;
        lock (_volumeLock)
        {
            _baseVolume = Math.Clamp(volume, 0.0, 150.0);
            effective = EffectiveVolumeUnsafe();
            _pendingVolumeEcho = _duckFactor >= 0.999 && Volatile.Read(ref _mpvHandle) != IntPtr.Zero
                ? effective
                : null;
        }

        SetPropertyWithLease("volume", FormatDouble(effective));
    }

    /// <summary>Adjusts current volume by <paramref name="delta"/>.</summary>
    public void AdjustVolume(double delta)
    {
        ValidateFinite(delta, nameof(delta));
        double effective;
        lock (_volumeLock)
        {
            _baseVolume = Math.Clamp(_baseVolume + delta, 0.0, 150.0);
            effective = EffectiveVolumeUnsafe();
            _pendingVolumeEcho = _duckFactor >= 0.999 && Volatile.Read(ref _mpvHandle) != IntPtr.Zero
                ? effective
                : null;
        }

        SetPropertyWithLease("volume", FormatDouble(effective));
    }

    /// <summary>Applies a temporary ducking multiplier without changing the user's base volume.</summary>
    public void SetDuckFactor(double factor)
    {
        ValidateFinite(factor, nameof(factor));
        double effective;
        lock (_volumeLock)
        {
            _duckFactor = Math.Clamp(factor, 0.0, 1.0);
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _mpvHandle) == IntPtr.Zero)
            {
                return;
            }

            effective = EffectiveVolumeUnsafe();
            _pendingVolumeEcho = _duckFactor >= 0.999 ? effective : null;
        }

        try
        {
            SetPropertyWithLease("volume", FormatDouble(effective));
        }
        catch (ObjectDisposedException)
        {
            // Dispose may race with the lease acquisition; the requested volume is no longer relevant.
        }
    }

    /// <summary>Restores the temporary ducking multiplier to 1.0.</summary>
    public void ResetDuck() => SetDuckFactor(1.0);

    /// <summary>Sets playback speed clamped to <c>[0.25, 4.0]</c> using invariant formatting.</summary>
    public void SetSpeed(double speed)
    {
        ValidateFinite(speed, nameof(speed));
        double clamped = Math.Clamp(speed, 0.25, 4.0);
        SetPropertyWithLease("speed", FormatDouble(clamped));
    }

    /// <summary>Advances playback by one frame.</summary>
    public void FrameStep() => Command("frame-step");

    /// <summary>Steps playback backward by one frame.</summary>
    public void FrameBackStep() => Command("frame-back-step");

    /// <summary>Cycles through available subtitle tracks.</summary>
    public void CycleSubtitles() => Command("cycle sub");

    /// <summary>Cycles through available audio tracks.</summary>
    public void CycleAudio() => Command("cycle audio");

    /// <summary>
    /// Returns the 0-based FFmpeg stream index (<c>ff-index</c>) of the currently selected audio track,
    /// or <see langword="null"/> when unavailable or no audio track is active.
    /// </summary>
    public int? GetActiveAudioFfStreamIndex()
    {
        if (!IsInitialized)
        {
            return null;
        }

        long? direct = GetPropertyLong("current-tracks/audio/ff-index");
        if (direct is >= 0 and <= int.MaxValue)
        {
            return (int)direct.Value;
        }

        long? trackCount = GetPropertyLong("track-list/count");
        if (trackCount is <= 0 or null)
        {
            return null;
        }

        long count = Math.Min(trackCount.Value, 64);
        for (long i = 0; i < count; i++)
        {
            string? type = GetPropertyString($"track-list/{i}/type");
            if (!string.Equals(type, "audio", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (GetPropertyBool($"track-list/{i}/selected") == true)
            {
                long? ffIndex = GetPropertyLong($"track-list/{i}/ff-index");
                if (ffIndex is >= 0 and <= int.MaxValue)
                {
                    return (int)ffIndex.Value;
                }
            }
        }

        return null;
    }

    /// <summary>Adjusts subtitle delay by <paramref name="delta"/> seconds.</summary>
    public void AdjustSubtitleDelay(double delta) => AdjustNumericDelay("sub-delay", delta);

    /// <summary>Adjusts audio delay by <paramref name="delta"/> seconds.</summary>
    public void AdjustAudioDelay(double delta) => AdjustNumericDelay("audio-delay", delta);

    /// <summary>Takes a screenshot and returns the configured screenshot directory.</summary>
    public string? Screenshot()
    {
        IntPtr handle = AcquireHandleOrThrow();
        try
        {
            MpvNative.mpv_command_string(handle, "screenshot");
            return MpvNative.GetPropertyString(handle, "screenshot-directory");
        }
        finally
        {
            ReleaseHandle();
        }
    }

    /// <summary>Loads an external subtitle file via <c>sub-add</c>.</summary>
    public void LoadExternalSubtitle(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        CommandArray("sub-add", path);
    }

    /// <summary>Applies subtitle font size, font family, and color overrides.</summary>
    public void ApplySubtitleStyle(int fontSize = 0, string? fontName = null, string? color = null, int subVerticalPositionPercent = 0)
    {
        IntPtr handle = AcquireHandleOrThrow();
        try
        {
            SetPropertyCore(handle, "sub-font-size", (fontSize > 0 ? fontSize : 55).ToString(CultureInfo.InvariantCulture));
            SetPropertyCore(handle, "sub-font", fontName ?? string.Empty);
            SetPropertyCore(handle, "sub-color", string.IsNullOrWhiteSpace(color) ? "#FFFFFFFF" : color);
            SetPropertyCore(handle, "sub-pos", Math.Clamp(subVerticalPositionPercent, 0, 100).ToString(CultureInfo.InvariantCulture));
        }
        finally
        {
            ReleaseHandle();
        }
    }

    /// <summary>Sets A-B loop points. Pass <see langword="null"/> or <see cref="double.NaN"/> to clear a point.</summary>
    public void SetABLoop(double? a, double? b)
    {
        string formattedA = FormatLoopPoint(a);
        string formattedB = FormatLoopPoint(b);
        IntPtr handle = AcquireHandleOrThrow();
        try
        {
            SetPropertyCore(handle, "ab-loop-a", formattedA);
            SetPropertyCore(handle, "ab-loop-b", formattedB);
        }
        finally
        {
            ReleaseHandle();
        }
    }

    /// <summary>Enables or disables infinite looping of the current file (e.g., for GIF playback).</summary>
    public void SetLoopFile(bool loop)
    {
        _loopFileEnabled = loop;
        SetPropertyWithLease("loop-file", loop ? "inf" : "no");
    }

    /// <summary>Sets video rotation angle in degrees (normalized into <c>0..359</c>).</summary>
    public void SetVideoRotate(int degrees)
    {
        int normalized = ((degrees % 360) + 360) % 360;
        SetPropertyWithLease("video-rotate", normalized.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>Sets pan-and-scan crop factor (<c>0.0</c> uncropped to <c>1.0</c> zoomed to fill).</summary>
    public void SetVideoPanscan(double panscan)
    {
        ValidateFinite(panscan, nameof(panscan));
        SetPropertyDouble("panscan", Math.Clamp(panscan, 0.0, 1.0));
    }

    /// <summary>Toggles FFmpeg dynamic audio normalization (<c>dynaudnorm</c>) for quiet dialogue clarity.</summary>
    public void SetDialogueNormalize(bool enabled) =>
        SetPropertyWithLease("af", enabled ? "lavfi=[dynaudnorm=f=150:g=15]" : string.Empty);

    /// <summary>Resets both subtitle and audio timing delays to zero seconds.</summary>
    public void ResetDelays()
    {
        SetPropertyDouble("sub-delay", 0.0);
        SetPropertyDouble("audio-delay", 0.0);
    }

    /// <summary>Returns the current subtitle timing delay in seconds.</summary>
    public double GetSubtitleDelay() => GetPropertyDouble("sub-delay") ?? 0.0;

    /// <summary>Returns the current audio timing delay in seconds.</summary>
    public double GetAudioDelay() => GetPropertyDouble("audio-delay") ?? 0.0;

    /// <summary>Selects a specific audio track by 1-based libmpv <c>aid</c>, or disables audio when <paramref name="trackId"/> &lt;= 0.</summary>
    public void SelectAudioTrack(long trackId) =>
        SetPropertyWithLease("aid", trackId <= 0 ? "no" : trackId.ToString(CultureInfo.InvariantCulture));

    public long GetCurrentAudioTrackId() => GetPropertyLong("aid") ?? 0;

    public bool TryAddAndSelectExternalAudioTrack(string audioPath, out long addedTrackId)
    {
        addedTrackId = 0;
        if (!IsInitialized || string.IsNullOrWhiteSpace(audioPath) || !File.Exists(audioPath)) return false;
        const string title = "Dub BGM (Instrumental)";
        long original = 0;
        long? added = null;
        bool attached = false;
        try
        {
            original = GetCurrentAudioTrackId();
            var before = GetMediaTracks().Where(t => t.Type == "audio").Select(t => t.Id).ToHashSet();
            if (!TryCommandArray(out _, "audio-add", audioPath, "select", title)) return false;
            attached = true;
            long selected = GetCurrentAudioTrackId();
            added = selected > 0 && selected != original && !before.Contains(selected)
                ? selected
                : GetMediaTracks().FirstOrDefault(t => t.Type == "audio" && t.Title == title && !before.Contains(t.Id))?.Id;
            if (added is not > 0) return false;
            if (selected != added)
            {
                SelectAudioTrack(added.Value);
                if (GetCurrentAudioTrackId() != added) return false;
            }
            addedTrackId = added.Value;
            return true;
        }
        catch (Exception) { return false; }
        finally
        {
            if (attached && addedTrackId == 0) RemoveExternalAudioAndRestore(added, original);
        }
    }

    public void RemoveExternalAudioAndRestore(long? addedTrackId, long restoreAid)
    {
        if (!IsInitialized) return;
        try
        {
            if (restoreAid > 0) SelectAudioTrack(restoreAid);
            else SetPropertyWithLease("aid", "auto");
        }
        catch (Exception) { /* The handle can close during shutdown. */ }
        if (addedTrackId is > 0)
        {
            try { TryCommandArray(out _, "audio-remove", addedTrackId.Value.ToString(CultureInfo.InvariantCulture)); }
            catch (Exception) { /* Best effort during shutdown. */ }
        }
    }

    /// <summary>Selects a specific subtitle track by 1-based libmpv <c>sid</c>, or disables subtitles when <paramref name="trackId"/> &lt;= 0.</summary>
    public void SelectSubtitleTrack(long trackId) =>
        SetPropertyWithLease("sid", trackId <= 0 ? "no" : trackId.ToString(CultureInfo.InvariantCulture));

    public void SetSubtitleVisibility(bool visible) => SetPropertyWithLease("sub-visibility", visible ? "yes" : "no");

    /// <summary>Enumerates all tracks reported by libmpv <c>track-list</c>.</summary>
    public IReadOnlyList<Lumen2.Core.Models.MediaTrackInfo> GetMediaTracks()
    {
        if (!IsInitialized)
        {
            return [];
        }

        long? trackCount = GetPropertyLong("track-list/count");
        if (trackCount is <= 0 or null)
        {
            return [];
        }

        long count = Math.Min(trackCount.Value, 64);
        var tracks = new List<Lumen2.Core.Models.MediaTrackInfo>((int)count);
        for (long i = 0; i < count; i++)
        {
            long? id = GetPropertyLong($"track-list/{i}/id");
            if (id is null)
            {
                continue;
            }

            string type = GetPropertyString($"track-list/{i}/type") ?? string.Empty;
            string lang = GetPropertyString($"track-list/{i}/lang") ?? string.Empty;
            string title = GetPropertyString($"track-list/{i}/title") ?? string.Empty;
            bool selected = GetPropertyBool($"track-list/{i}/selected") == true;
            tracks.Add(new Lumen2.Core.Models.MediaTrackInfo(id.Value, type, lang, title, selected));
        }

        return tracks;
    }

    /// <summary>
    /// Renders ASS event lines on a native libmpv <c>osd-overlay</c> slot using positional command arguments,
    /// or clears the slot if <paramref name="assEventsData"/> is empty/whitespace.
    /// </summary>
    public void SetAssOverlay(int overlayId, string? assEventsData, int resX = 1280, int resY = 720)
    {
        string[] args = BuildOverlayInvocationArgs(overlayId, assEventsData, resX, resY);
        CommandArray(args);
    }

    /// <summary>
    /// Attempts to render ASS event lines on a native libmpv <c>osd-overlay</c> slot (or clear when blank),
    /// returning whether libmpv succeeded and reporting the native <see cref="MpvError"/> code.
    /// </summary>
    public bool TrySetAssOverlay(int overlayId, string? assEventsData, out MpvError error, int resX = 1280, int resY = 720)
    {
        string[] args = BuildOverlayInvocationArgs(overlayId, assEventsData, resX, resY);
        return TryCommandArray(out error, args);
    }

    /// <summary>Clears an <c>osd-overlay</c> slot using positional command arguments.</summary>
    public void ClearAssOverlay(int overlayId) =>
        CommandArray(BuildClearOsdOverlayArgs(overlayId));

    /// <summary>
    /// Attempts to clear an <c>osd-overlay</c> slot using positional command arguments,
    /// returning whether libmpv succeeded and reporting the native <see cref="MpvError"/> code.
    /// </summary>
    public bool TryClearAssOverlay(int overlayId, out MpvError error) =>
        TryCommandArray(out error, BuildClearOsdOverlayArgs(overlayId));

    /// <summary>Sets a numeric property using <see cref="CultureInfo.InvariantCulture"/> formatting.</summary>
    public void SetPropertyDouble(string name, double value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ValidateFinite(value, nameof(value));
        SetPropertyWithLease(name, FormatDouble(value));
    }

    /// <summary>Returns the libmpv error description for <paramref name="errorCode"/>.</summary>
    public static string GetError(int errorCode) => MpvNative.GetError(errorCode);

    /// <summary>Reads a property as <see cref="double"/> via <c>MPV_FORMAT_DOUBLE</c>.</summary>
    public double? GetPropertyDouble(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!TryAcquireHandle(out IntPtr handle))
        {
            return null;
        }

        try
        {
            int err = MpvNative.mpv_get_property(handle, name, MpvNative.MPV_FORMAT_DOUBLE, out double value);
            return err >= 0 && double.IsFinite(value) ? value : null;
        }
        finally
        {
            ReleaseHandle();
        }
    }

    /// <summary>Reads a property as 64-bit integer via <c>MPV_FORMAT_INT64</c>.</summary>
    public long? GetPropertyLong(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!TryAcquireHandle(out IntPtr handle))
        {
            return null;
        }

        try
        {
            int err = MpvNative.mpv_get_property(handle, name, MpvNative.MPV_FORMAT_INT64, out long value);
            return err >= 0 ? value : null;
        }
        finally
        {
            ReleaseHandle();
        }
    }

    /// <summary>Reads a boolean property safely via 4-byte <c>MPV_FORMAT_FLAG</c>.</summary>
    public bool? GetPropertyBool(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!TryAcquireHandle(out IntPtr handle))
        {
            return null;
        }

        try
        {
            // MPV_FORMAT_FLAG writes a 4-byte int (never read as double).
            int err = MpvNative.mpv_get_property(handle, name, MpvNative.MPV_FORMAT_FLAG, out int value);
            return err >= 0 ? value != 0 : null;
        }
        finally
        {
            ReleaseHandle();
        }
    }

    /// <summary>Reads a property as managed string via <c>mpv_get_property_string</c>.</summary>
    public string? GetPropertyString(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!TryAcquireHandle(out IntPtr handle))
        {
            return null;
        }

        try
        {
            return MpvNative.GetPropertyString(handle, name);
        }
        finally
        {
            ReleaseHandle();
        }
    }

    /// <summary>Executes an mpv command string.</summary>
    public void Command(string command)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        IntPtr handle = AcquireHandleOrThrow();
        try
        {
            MpvNative.mpv_command_string(handle, command);
        }
        finally
        {
            ReleaseHandle();
        }
    }

    /// <summary>
    /// Executes an mpv command using the null-terminated UTF-8 string array API (<c>mpv_command</c>).
    /// Safer than <see cref="Command"/> for paths and multiline ASS data because no shell quoting is involved.
    /// </summary>
    public void CommandArray(params string[] args)
    {
        ValidateCommandArgs(args);
        IntPtr handle = AcquireHandleOrThrow();
        try
        {
            _ = CommandArrayCore(handle, args);
        }
        finally
        {
            ReleaseHandle();
        }
    }

    /// <summary>
    /// Attempts to execute an mpv command using <c>mpv_command</c> and returns the native <see cref="MpvError"/> code.
    /// Returns <see langword="false"/> cleanly with <see cref="MpvError.Uninitialized"/> if uninitialized or disposed.
    /// </summary>
    public bool TryCommandArray(out MpvError error, params string[] args)
    {
        ValidateCommandArgs(args);
        if (!TryAcquireHandle(out IntPtr handle))
        {
            error = MpvError.Uninitialized;
            return false;
        }

        try
        {
            int rc = CommandArrayCore(handle, args);
            error = (MpvError)rc;
            return rc >= 0;
        }
        finally
        {
            ReleaseHandle();
        }
    }

    /// <summary>Formats a finite floating-point value using <see cref="CultureInfo.InvariantCulture"/>.</summary>
    public static string FormatDouble(double value)
    {
        ValidateFinite(value, nameof(value));
        return value.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Parses a finite floating-point string using <see cref="CultureInfo.InvariantCulture"/>.</summary>
    public static bool TryParseDoubleInvariant(string? text, out double value)
    {
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
            && double.IsFinite(parsed))
        {
            value = parsed;
            return true;
        }

        value = 0;
        return false;
    }

    /// <summary>Builds culture-invariant arguments for mpv's <c>seek</c> command.</summary>
    public static string[] BuildSeekArgs(double seconds, bool absolute = false)
    {
        ValidateFinite(seconds, nameof(seconds));
        return ["seek", FormatDouble(seconds), absolute ? "absolute" : "relative"];
    }

    /// <summary>
    /// Builds positional arguments for mpv's <c>osd-overlay</c> command in <c>ass-events</c> mode.
    /// Upstream mpv positional signature: <c>osd-overlay, id=Integer64, format=Choice, data=String, res_x=Integer, res_y=Integer</c>.
    /// </summary>
    public static string[] BuildOsdOverlayAssArgs(int overlayId, string assEventsData, int resX = 1280, int resY = 720)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(overlayId);
        ArgumentException.ThrowIfNullOrWhiteSpace(assEventsData);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(resX, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(resY, 0);

        return
        [
            "osd-overlay",
            overlayId.ToString(CultureInfo.InvariantCulture),
            "ass-events",
            assEventsData,
            resX.ToString(CultureInfo.InvariantCulture),
            resY.ToString(CultureInfo.InvariantCulture),
        ];
    }

    /// <summary>
    /// Builds positional arguments to clear a native <c>osd-overlay</c> slot (<c>format="none"</c>).
    /// </summary>
    public static string[] BuildClearOsdOverlayArgs(int overlayId)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(overlayId);

        return
        [
            "osd-overlay",
            overlayId.ToString(CultureInfo.InvariantCulture),
            "none",
            string.Empty,
        ];
    }

    /// <summary>
    /// Reads a 4-byte <c>MPV_FORMAT_FLAG</c> boolean from an unmanaged <c>mpv_event_property.data</c> pointer
    /// (verified against <c>LibMpv.Client/MpvProperty.cs:43</c> and <c>LibMpvDynamicPlayer.cs:226-234, 720</c>).
    /// </summary>
    public static bool TryReadFlag(IntPtr data, out bool value)
    {
        if (data == IntPtr.Zero)
        {
            value = false;
            return false;
        }

        value = Marshal.ReadInt32(data) != 0;
        return true;
    }

    /// <summary>
    /// Reads an 8-byte signed integer (<c>MPV_FORMAT_INT64</c>) from an unmanaged <c>mpv_event_property.data</c> pointer
    /// (verified against <c>LibMpv.Client/MpvProperty.cs:41</c>).
    /// </summary>
    public static bool TryReadInt64(IntPtr data, out long value)
    {
        if (data == IntPtr.Zero)
        {
            value = 0;
            return false;
        }

        value = Marshal.ReadInt64(data);
        return true;
    }

    /// <summary>
    /// Reads an 8-byte IEEE 754 floating-point value (<c>MPV_FORMAT_DOUBLE</c>) from an unmanaged
    /// <c>mpv_event_property.data</c> pointer and validates <see cref="double.IsFinite"/>.
    /// </summary>
    public static bool TryReadDouble(IntPtr data, out double value)
    {
        if (data == IntPtr.Zero)
        {
            value = 0;
            return false;
        }

        double parsed = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(data));
        if (!double.IsFinite(parsed))
        {
            value = 0;
            return false;
        }

        value = parsed;
        return true;
    }

    /// <summary>
    /// Stops playback, wakes up and joins the mpv event loop thread, waits for all in-flight native calls
    /// to drain, and destroys the native mpv handle only after the event thread has exited <c>mpv_wait_event</c>.
    /// Safe to call multiple times, concurrently, or from inside an event callback.
    /// </summary>
    public void Dispose()
    {
        IntPtr handle;
        Thread? eventThread;

        lock (_lifecycleLock)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _running = false;

            lock (_callLock)
            {
                handle = Volatile.Read(ref _mpvHandle);
                Volatile.Write(ref _mpvHandle, IntPtr.Zero);
            }

            if (handle == IntPtr.Zero)
            {
                return;
            }

            eventThread = _eventThread;
            _eventThread = null;
        }

        StopCore(handle);
        MpvNative.mpv_wakeup(handle);

        // Publish _pendingDestroyHandle only after StopCore/mpv_wakeup finish so EventLoop's
        // finally block cannot destroy the handle while Dispose() is still calling into libmpv.
        lock (_teardownLock)
        {
            _pendingDestroyHandle = handle;
        }

        bool isSelfThread = eventThread is not null && Thread.CurrentThread == eventThread;
        bool joined = eventThread is null || (!isSelfThread && eventThread.Join(EventThreadJoinTimeoutMs));
        if (!joined)
        {
            // EventLoop is still running (self-dispose on event thread or join timeout).
            // EventLoop's finally block retains _pendingDestroyHandle and will drain active calls
            // and destroy the handle safely once mpv_wait_event has exited.
            return;
        }

        DestroyPendingHandleIfOwned();
    }

    private void DestroyPendingHandleIfOwned()
    {
        IntPtr handleToDestroy;
        lock (_teardownLock)
        {
            handleToDestroy = _pendingDestroyHandle;
            _pendingDestroyHandle = IntPtr.Zero;
        }

        if (handleToDestroy != IntPtr.Zero)
        {
            WaitForActiveCallsToDrain();
            MpvNative.mpv_terminate_destroy(handleToDestroy);
        }
    }

    private bool TryAcquireHandle(out IntPtr handle)
    {
        lock (_callLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                handle = IntPtr.Zero;
                return false;
            }

            handle = Volatile.Read(ref _mpvHandle);
            if (handle == IntPtr.Zero)
            {
                return false;
            }

            _activeCalls++;
            return true;
        }
    }

    private IntPtr AcquireHandleOrThrow()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (TryAcquireHandle(out IntPtr handle))
        {
            return handle;
        }

        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        throw new InvalidOperationException("MpvPlayer not initialized. Call Initialize() first.");
    }

    private void ReleaseHandle()
    {
        lock (_callLock)
        {
            _activeCalls--;
            if (_activeCalls == 0)
            {
                Monitor.PulseAll(_callLock);
            }
        }
    }

    private void WaitForActiveCallsToDrain()
    {
        lock (_callLock)
        {
            while (_activeCalls > 0)
            {
                Monitor.Wait(_callLock);
            }
        }
    }

    private void SetPropertyWithLease(string name, string value)
    {
        IntPtr handle = AcquireHandleOrThrow();
        try
        {
            SetPropertyCore(handle, name, value);
        }
        finally
        {
            ReleaseHandle();
        }
    }

    private void AdjustNumericDelay(string propertyName, double delta)
    {
        ValidateFinite(delta, nameof(delta));
        IntPtr handle = AcquireHandleOrThrow();
        try
        {
            int err = MpvNative.mpv_get_property(handle, propertyName, MpvNative.MPV_FORMAT_DOUBLE, out double current);
            double baseDelay = err >= 0 && double.IsFinite(current) ? current : 0.0;
            SetPropertyCore(handle, propertyName, FormatDouble(baseDelay + delta));
        }
        finally
        {
            ReleaseHandle();
        }
    }

    private static string[] BuildOverlayInvocationArgs(int overlayId, string? assEventsData, int resX, int resY)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(resX, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(resY, 0);

        return string.IsNullOrWhiteSpace(assEventsData)
            ? BuildClearOsdOverlayArgs(overlayId)
            : BuildOsdOverlayAssArgs(overlayId, assEventsData, resX, resY);
    }

    private static void ValidateCommandArgs(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Length == 0)
        {
            throw new ArgumentException("At least one command argument is required.", nameof(args));
        }

        for (int i = 0; i < args.Length; i++)
        {
            ArgumentNullException.ThrowIfNull(args[i], nameof(args));
        }
    }

    private static int CommandArrayCore(IntPtr handle, string[] args)
    {
        var ptrs = new IntPtr[args.Length + 1];
        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                ptrs[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
            }

            ptrs[args.Length] = IntPtr.Zero;
            return MpvNative.mpv_command(handle, ptrs);
        }
        finally
        {
            foreach (IntPtr ptr in ptrs)
            {
                if (ptr != IntPtr.Zero)
                {
                    Marshal.FreeCoTaskMem(ptr);
                }
            }
        }
    }

    private static void ApplyPerformanceProfileCore(IntPtr handle, PerformanceProfile profile)
    {
        switch (profile)
        {
            case PerformanceProfile.Maximum:
                SetPropertyCore(handle, "scale", "ewa_lanczossharp");
                SetPropertyCore(handle, "dscale", "mitchell");
                SetPropertyCore(handle, "cscale", "ewa_lanczossharp");
                SetPropertyCore(handle, "deband", "yes");
                SetPropertyCore(handle, "deband-iterations", "4");
                SetPropertyCore(handle, "deband-threshold", "48");
                SetPropertyCore(handle, "deband-range", "16");
                SetPropertyCore(handle, "deband-grain", "48");
                SetPropertyCore(handle, "video-sync", "display-resample");
                SetPropertyCore(handle, "interpolation", "yes");
                SetPropertyCore(handle, "tscale", "oversample");
                SetPropertyCore(handle, "demuxer-max-bytes", "150M");
                SetPropertyCore(handle, "demuxer-max-back-bytes", "50M");
                SetPropertyCore(handle, "cache", "yes");
                break;

            case PerformanceProfile.HighQuality:
                SetPropertyCore(handle, "scale", "ewa_lanczossharp");
                SetPropertyCore(handle, "dscale", "mitchell");
                SetPropertyCore(handle, "cscale", "ewa_lanczossharp");
                SetPropertyCore(handle, "deband", "yes");
                SetPropertyCore(handle, "deband-iterations", "2");
                SetPropertyCore(handle, "deband-threshold", "35");
                SetPropertyCore(handle, "deband-range", "16");
                SetPropertyCore(handle, "deband-grain", "5");
                SetPropertyCore(handle, "video-sync", "audio");
                SetPropertyCore(handle, "interpolation", "no");
                SetPropertyCore(handle, "demuxer-max-bytes", "100M");
                SetPropertyCore(handle, "demuxer-max-back-bytes", "30M");
                SetPropertyCore(handle, "cache", "yes");
                break;

            default:
                SetPropertyCore(handle, "scale", "bilinear");
                SetPropertyCore(handle, "dscale", "bilinear");
                SetPropertyCore(handle, "cscale", "bilinear");
                SetPropertyCore(handle, "deband", "no");
                SetPropertyCore(handle, "video-sync", "audio");
                SetPropertyCore(handle, "interpolation", "no");
                SetPropertyCore(handle, "demuxer-max-bytes", "50M");
                SetPropertyCore(handle, "demuxer-max-back-bytes", "10M");
                SetPropertyCore(handle, "cache", "yes");
                break;
        }
    }

    private static void ConfigurePreInitOptions(
        IntPtr handle,
        long windowHandle,
        PerformanceProfile profile,
        string gpuAdapter,
        bool headless)
    {
        SetOptionCore(handle, "keep-open", "yes");
        SetOptionCore(handle, "idle", "yes");
        SetOptionCore(handle, "input-default-bindings", "no");
        SetOptionCore(handle, "input-vo-keyboard", "no");
        SetOptionCore(handle, "osc", "no");
        SetOptionCore(handle, "prefetch-playlist", "yes");
        SetOptionCore(handle, "ytdl", "no");

        if (headless)
        {
            SetOptionCore(handle, "vo", "null");
            SetOptionCore(handle, "ao", "null");
            SetOptionCore(handle, "hwdec", "no");
            return;
        }

        string screenshotDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            "Lumen2");
        Directory.CreateDirectory(screenshotDir);
        SetOptionCore(handle, "screenshot-directory", screenshotDir);
        SetOptionCore(handle, "screenshot-template", "%F_%wH-%wM-%wS");

        if (!string.IsNullOrEmpty(gpuAdapter) && gpuAdapter != "Auto")
        {
            SetOptionCore(handle, "d3d11-adapter", gpuAdapter);
        }

        switch (profile)
        {
            case PerformanceProfile.Maximum:
                SetOptionCore(handle, "hwdec", "d3d11va");
                SetOptionCore(handle, "hwdec-codecs", "all");
                SetOptionCore(handle, "gpu-api", "d3d11");
                SetOptionCore(handle, "vo", "gpu-next");
                SetOptionCore(handle, "gpu-context", "d3d11");
                break;

            case PerformanceProfile.HighQuality:
                SetOptionCore(handle, "hwdec", "d3d11va");
                SetOptionCore(handle, "hwdec-codecs", "all");
                SetOptionCore(handle, "gpu-api", "d3d11");
                SetOptionCore(handle, "vo", "gpu-next");
                break;

            default:
                SetOptionCore(handle, "hwdec", "auto-safe");
                SetOptionCore(handle, "gpu-api", "d3d11");
                break;
        }

        if (windowHandle != 0)
        {
            MpvNative.mpv_set_option(handle, "wid", MpvNative.MPV_FORMAT_INT64, ref windowHandle);
        }
    }

    private static void ObserveCoreProperties(IntPtr handle)
    {
        MpvNative.mpv_observe_property(handle, ObserveIdPause, "pause", MpvNative.MPV_FORMAT_FLAG);
        MpvNative.mpv_observe_property(handle, ObserveIdTimePos, "time-pos", MpvNative.MPV_FORMAT_DOUBLE);
        MpvNative.mpv_observe_property(handle, ObserveIdDuration, "duration", MpvNative.MPV_FORMAT_DOUBLE);
        MpvNative.mpv_observe_property(handle, ObserveIdVolume, "volume", MpvNative.MPV_FORMAT_DOUBLE);
        MpvNative.mpv_observe_property(handle, ObserveIdSpeed, "speed", MpvNative.MPV_FORMAT_DOUBLE);
        MpvNative.mpv_observe_property(handle, ObserveIdVideoWidth, "video-params/w", MpvNative.MPV_FORMAT_INT64);
        MpvNative.mpv_observe_property(handle, ObserveIdVideoHeight, "video-params/h", MpvNative.MPV_FORMAT_INT64);
        MpvNative.mpv_observe_property(handle, ObserveIdAid, "aid", MpvNative.MPV_FORMAT_INT64);
        MpvNative.mpv_observe_property(handle, ObserveIdEofReached, "eof-reached", MpvNative.MPV_FORMAT_FLAG);
    }

    private static void SetOptionCore(IntPtr handle, string name, string value) =>
        MpvNative.mpv_set_option_string(handle, name, value);

    private static void SetPropertyCore(IntPtr handle, string name, string value) =>
        MpvNative.mpv_set_property_string(handle, name, value);

    private double EffectiveVolumeUnsafe() => Math.Clamp(_baseVolume * _duckFactor, 0.0, 150.0);

    private static void StopCore(IntPtr handle)
    {
        MpvNative.mpv_command_string(handle, "stop");
        MpvNative.mpv_command_string(handle, "playlist-clear");
    }

    private static string FormatLoopPoint(double? point) =>
        !point.HasValue || double.IsNaN(point.Value) ? "no" : FormatDouble(point.Value);

    private static void ValidateFinite(double value, string paramName)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(paramName, value, "Value must be a finite number.");
        }
    }

    private void EventLoop(IntPtr handle)
    {
        try
        {
            while (_running)
            {
                IntPtr eventPtr = MpvNative.mpv_wait_event(handle, WaitEventTimeoutSeconds);
                if (!_running)
                {
                    return;
                }

                if (eventPtr == IntPtr.Zero)
                {
                    continue;
                }

                var evt = Marshal.PtrToStructure<MpvNative.MpvEvent>(eventPtr);
                switch ((MpvEventId)evt.EventId)
                {
                    case MpvEventId.FileLoaded:
                        Volatile.Write(ref _lastEofReached, 0);
                        Volatile.Write(ref _eofEmittedForCurrentFile, 0);
                        InvokeSafely(FileLoaded);
                        break;

                    case MpvEventId.EndFile:
                        int reason = 0;
                        int err = 0;
                        if (evt.Data != IntPtr.Zero)
                        {
                            var endFile = Marshal.PtrToStructure<MpvNative.MpvEventEndFile>(evt.Data);
                            reason = endFile.Reason;
                            err = endFile.Error;
                        }

                        if (reason == (int)MpvEndFileReason.Eof &&
                            Interlocked.CompareExchange(ref _eofEmittedForCurrentFile, 1, 0) != 0)
                        {
                            break;
                        }

                        InvokeSafely(FileEnded, reason, err);
                        break;

                    case MpvEventId.Seek:
                        InvokeSafely(SeekOccurred);
                        break;

                    case MpvEventId.PlaybackRestart:
                        InvokeSafely(PlaybackRestarted);
                        break;

                    case MpvEventId.Shutdown:
                        _running = false;
                        InvokeSafely(Shutdown);
                        return;

                    case MpvEventId.PropertyChange:
                        if (evt.Data != IntPtr.Zero)
                        {
                            var prop = Marshal.PtrToStructure<MpvNative.MpvEventProperty>(evt.Data);
                            DispatchPropertyChange(evt.ReplyUserdata, prop);
                        }

                        break;
                }
            }
        }
        finally
        {
            DestroyPendingHandleIfOwned();
        }
    }

    internal void DispatchPropertyChange(ulong replyUserdata, MpvNative.MpvEventProperty prop)
    {
        if (prop.Data == IntPtr.Zero || prop.Format == MpvNative.MPV_FORMAT_NONE)
        {
            return;
        }

        switch (replyUserdata)
        {
            case ObserveIdPause:
                if (prop.Format == MpvNative.MPV_FORMAT_FLAG && TryReadFlag(prop.Data, out bool paused))
                {
                    InvokeSafely(PauseChanged, paused);
                }

                break;

            case ObserveIdTimePos:
                if (prop.Format == MpvNative.MPV_FORMAT_DOUBLE && TryReadDouble(prop.Data, out double timePos))
                {
                    InvokeSafely(TimePositionChanged, timePos);
                }

                break;

            case ObserveIdDuration:
                if (prop.Format == MpvNative.MPV_FORMAT_DOUBLE && TryReadDouble(prop.Data, out double duration))
                {
                    InvokeSafely(DurationChanged, duration);
                }

                break;

            case ObserveIdVolume:
                if (prop.Format == MpvNative.MPV_FORMAT_DOUBLE && TryReadDouble(prop.Data, out double volume))
                {
                    lock (_volumeLock)
                    {
                        if (_duckFactor < 0.999)
                        {
                            break;
                        }

                        if (_pendingVolumeEcho is { } expected)
                        {
                            if (Math.Abs(volume - expected) > 0.01)
                            {
                                break;
                            }

                            _pendingVolumeEcho = null;
                        }

                        _baseVolume = Math.Clamp(volume, 0.0, 150.0);
                    }

                    InvokeSafely(VolumeChanged, volume);
                }

                break;

            case ObserveIdSpeed:
                if (prop.Format == MpvNative.MPV_FORMAT_DOUBLE && TryReadDouble(prop.Data, out double speed))
                {
                    InvokeSafely(SpeedChanged, speed);
                }

                break;

            case ObserveIdVideoWidth:
                if (prop.Format == MpvNative.MPV_FORMAT_INT64 && TryReadInt64(prop.Data, out long width))
                {
                    InvokeSafely(VideoWidthChanged, width);
                }

                break;

            case ObserveIdVideoHeight:
                if (prop.Format == MpvNative.MPV_FORMAT_INT64 && TryReadInt64(prop.Data, out long height))
                {
                    InvokeSafely(VideoHeightChanged, height);
                }

                break;

            case ObserveIdAid:
                if (prop.Format == MpvNative.MPV_FORMAT_INT64 && TryReadInt64(prop.Data, out long aid))
                {
                    InvokeSafely(AudioTrackChanged, aid);
                }

                break;

            case ObserveIdEofReached:
                if (prop.Format == MpvNative.MPV_FORMAT_FLAG && TryReadFlag(prop.Data, out bool eofReached))
                {
                    int nextFlag = eofReached ? 1 : 0;
                    int prevFlag = Interlocked.Exchange(ref _lastEofReached, nextFlag);
                    // keep-open=yes holds EOF on the final frame without emitting MPV_EVENT_END_FILE;
                    // promote the false->true edge to an Eof signal so playlists advance cleanly.
                    if (prevFlag == 0 &&
                        nextFlag == 1 &&
                        !_loopFileEnabled &&
                        Interlocked.CompareExchange(ref _eofEmittedForCurrentFile, 1, 0) == 0)
                    {
                        InvokeSafely(FileEnded, (int)MpvEndFileReason.Eof, 0);
                    }
                }

                break;
        }
    }

    private static void InvokeSafely(Action? handler)
    {
        if (handler is null)
        {
            return;
        }

        try
        {
            handler();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            Debug.WriteLine($"MpvPlayer event handler error: {ex}");
        }
    }

    private static void InvokeSafely<T>(Action<T>? handler, T arg)
    {
        if (handler is null)
        {
            return;
        }

        try
        {
            handler(arg);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            Debug.WriteLine($"MpvPlayer event handler error: {ex}");
        }
    }

    private static void InvokeSafely<T1, T2>(Action<T1, T2>? handler, T1 arg1, T2 arg2)
    {
        if (handler is null)
        {
            return;
        }

        try
        {
            handler(arg1, arg2);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            Debug.WriteLine($"MpvPlayer event handler error: {ex}");
        }
    }
}
