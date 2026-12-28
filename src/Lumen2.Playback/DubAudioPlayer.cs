using System.Globalization;
using System.Runtime.InteropServices;
using Lumen2.Core.Models;
using Lumen2.Playback.Interop;

namespace Lumen2.Playback;

/// <summary>Headless, audio-only libmpv player used for short translated dubbing clips.</summary>
public sealed class DubAudioPlayer : IDubAudioPlayer
{
    public const double MaxVolumePercent = 200.0;

    private readonly object _gate = new();
    private IntPtr _handle;
    private Thread? _eventThread;
    private volatile bool _running;
    private int _disposed;
    private volatile bool _isPlaying;
    private volatile string _audioProfile = "CinemaBroadcast";
    private volatile bool _muted;

    public static string NormalizeAudioProfile(string? profile) => profile switch
    {
        "Raw" => "Raw",
        "CleanLoud" => "CleanLoud",
        "CinemaBroadcast" => "CinemaBroadcast",
        _ => "CinemaBroadcast",
    };

    public static string BuildAudioFilterChain(string? profile) => NormalizeAudioProfile(profile) switch
    {
        "Raw" => "scaletempo2",
        "CleanLoud" => "scaletempo2,lavfi=[highpass=f=80:poles=2,acompressor=threshold=0.08:ratio=2.4:attack=10:release=120:makeup=2.6,alimiter=level=false:limit=0.84:attack=2:release=40]",
        _ => "scaletempo2,lavfi=[highpass=f=85:poles=2,equalizer=f=180:width_type=o:width=1.1:g=-1.5,equalizer=f=2400:width_type=o:width=1.1:g=2.2,equalizer=f=4200:width_type=o:width=1.2:g=2.5,acompressor=threshold=0.08:ratio=2.4:attack=10:release=120:makeup=2.6,alimiter=level=false:limit=0.84:attack=2:release=40]",
    };

    /// <inheritdoc />
    public bool IsPlaying => _isPlaying;

    /// <inheritdoc />
    public event Action? ClipFinished;

    /// <summary>Initializes the dedicated libmpv audio handle.</summary>
    /// <param name="headless">Uses the null audio output when true, which is useful for tests.</param>
    public void Initialize(bool headless = false)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_handle != IntPtr.Zero)
            {
                return;
            }

            IntPtr handle = MpvNative.mpv_create();
            if (handle == IntPtr.Zero)
            {
                throw new InvalidOperationException("Failed to create the dubbing libmpv instance.");
            }

            try
            {
                SetOption(handle, "vid", "no");
                SetOption(handle, "vo", "null");
                SetOption(handle, "hwdec", "no");
                SetOption(handle, "ao", headless ? "null" : "wasapi");
                SetOption(handle, "keep-open", "no");
                SetOption(handle, "terminal", "no");
                SetOption(handle, "audio-pitch-correction", "yes");
                SetOption(handle, "volume-max", MaxVolumePercent.ToString(CultureInfo.InvariantCulture));
                SetOption(handle, "af", BuildAudioFilterChain(_audioProfile));
                SetOption(handle, "mute", _muted ? "yes" : "no");
                SetOption(handle, "cache", "no");

                int error = MpvNative.mpv_initialize(handle);
                if (error < 0)
                {
                    throw new InvalidOperationException($"mpv_initialize failed: {MpvNative.GetError(error)}");
                }

                _handle = handle;
                _running = true;
                _eventThread = new Thread(() => EventLoop(handle))
                {
                    IsBackground = true,
                    Name = "DubMpvEventLoop",
                };
                _eventThread.Start();
            }
            catch
            {
                MpvNative.mpv_terminate_destroy(handle);
                throw;
            }
        }
    }

    /// <inheritdoc />
    public void PlayClip(string audioPath, double volumePercent, double speed)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(audioPath);
        EnsureInitialized();
        SetVolume(volumePercent);
        SetSpeed(speed);
        Execute("set", "pause", "no");
        Execute("loadfile", audioPath, "replace");
        _isPlaying = true;
    }

    /// <inheritdoc />
    public void SetPaused(bool paused) => Execute("set", "pause", paused ? "yes" : "no");

    /// <inheritdoc />
    public void Stop()
    {
        _isPlaying = false;
        if (TryGetHandle(out IntPtr handle))
        {
            Execute(handle, ["stop"]);
        }
    }

    /// <inheritdoc />
    public void SetVolume(double volumePercent)
    {
        ValidateFinite(volumePercent, nameof(volumePercent));
        Execute("set", "volume", Math.Clamp(volumePercent, 0.0, MaxVolumePercent).ToString(CultureInfo.InvariantCulture));
    }

    /// <inheritdoc />
    public void SetAudioProfile(string profile)
    {
        string normalized = NormalizeAudioProfile(profile);
        _audioProfile = normalized;
        if (TryGetHandle(out IntPtr handle))
            Execute(handle, ["set", "af", BuildAudioFilterChain(normalized)]);
    }

    /// <inheritdoc />
    public void SetMuted(bool muted)
    {
        _muted = muted;
        if (TryGetHandle(out IntPtr handle))
            Execute(handle, ["set", "mute", muted ? "yes" : "no"]);
    }

    /// <inheritdoc />
    public void SetSpeed(double speed)
    {
        ValidateFinite(speed, nameof(speed));
        Execute("set", "speed", Math.Clamp(speed, 0.5, 2.5).ToString(CultureInfo.InvariantCulture));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Thread? thread;
        IntPtr handle;
        lock (_gate)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _running = false;
            _isPlaying = false;
            handle = _handle;
            _handle = IntPtr.Zero;
            thread = _eventThread;
            _eventThread = null;
        }

        if (handle == IntPtr.Zero)
        {
            return;
        }

        MpvNative.mpv_wakeup(handle);
        if (thread is not null && thread != Thread.CurrentThread)
        {
            thread.Join(3000);
        }

        MpvNative.mpv_terminate_destroy(handle);
    }

    private void EnsureInitialized()
    {
        if (Volatile.Read(ref _handle) == IntPtr.Zero)
        {
            Initialize();
        }
    }

    private bool TryGetHandle(out IntPtr handle)
    {
        lock (_gate)
        {
            handle = _handle;
            return handle != IntPtr.Zero && Volatile.Read(ref _disposed) == 0;
        }
    }

    private void Execute(params string[] args)
    {
        EnsureInitialized();
        if (!TryGetHandle(out IntPtr handle))
        {
            return;
        }

        Execute(handle, args);
    }

    private static void Execute(IntPtr handle, string[] args)
    {
        var pointers = new IntPtr[args.Length + 1];
        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                pointers[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
            }

            _ = MpvNative.mpv_command(handle, pointers);
        }
        finally
        {
            foreach (IntPtr pointer in pointers)
            {
                if (pointer != IntPtr.Zero)
                {
                    Marshal.FreeCoTaskMem(pointer);
                }
            }
        }
    }

    private static void SetOption(IntPtr handle, string name, string value) =>
        _ = MpvNative.mpv_set_option_string(handle, name, value);

    private void EventLoop(IntPtr handle)
    {
        while (_running)
        {
            IntPtr eventPointer = MpvNative.mpv_wait_event(handle, 0.5);
            if (!_running || eventPointer == IntPtr.Zero)
            {
                continue;
            }

            var evt = Marshal.PtrToStructure<MpvNative.MpvEvent>(eventPointer);
            if (evt.EventId != MpvNative.MPV_EVENT_END_FILE || evt.Data == IntPtr.Zero)
            {
                continue;
            }

            var endFile = Marshal.PtrToStructure<MpvNative.MpvEventEndFile>(evt.Data);
            if (endFile.Reason == MpvNative.MPV_END_FILE_REASON_EOF)
            {
                _isPlaying = false;
                try { ClipFinished?.Invoke(); } catch { /* callbacks must not kill the event loop */ }
            }
        }
    }

    private static void ValidateFinite(double value, string name)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(name, value, "Value must be finite.");
        }
    }
}
