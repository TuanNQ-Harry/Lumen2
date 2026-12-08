using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Lumen2.App.ViewModels;

namespace Lumen2.App.Input;

/// <summary>Hooks Win32 WM_APPCOMMAND media keys and UIPI-allowed WM_DROPFILES drops cleanly.</summary>
public sealed class WindowInteropHandler : IDisposable
{
    private const int WmAppCommand = 0x0319;
    internal const int AppCommandMediaNextTrack = 11;
    internal const int AppCommandMediaPreviousTrack = 12;
    internal const int AppCommandMediaStop = 13;
    internal const int AppCommandMediaPlayPause = 14;
    internal const int AppCommandMediaPlay = 46;
    internal const int AppCommandMediaPause = 47;

    private readonly MainViewModel _vm;
    private readonly Action<string[]>? _onFilesDropped;
    private HwndSource? _hwndSource;
    private Window? _attachedWindow;
    private DateTime _lastNativeDropUtc = DateTime.MinValue;
    private bool _disposed;

    /// <summary>Creates a Win32 message handler bound to <paramref name="viewModel"/>.</summary>
    public WindowInteropHandler(MainViewModel viewModel, Action<string[]>? onFilesDropped = null)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        _vm = viewModel;
        _onFilesDropped = onFilesDropped;
    }

    /// <summary>Attaches the Win32 WndProc hook and UIPI drop filters to <paramref name="window"/> once its HWND exists.</summary>
    public void Attach(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (_disposed || _hwndSource is not null)
        {
            return;
        }

        if (PresentationSource.FromVisual(window) is HwndSource source)
        {
            InstallHook(source);
            return;
        }

        if (!ReferenceEquals(_attachedWindow, window))
        {
            if (_attachedWindow is not null)
            {
                _attachedWindow.SourceInitialized -= OnSourceInitialized;
            }

            _attachedWindow = window;
            window.SourceInitialized += OnSourceInitialized;
        }
    }

    /// <summary>Records that a native child-HWND drop just ran so overlapping WPF Drop events deduplicate cleanly.</summary>
    public void NotifyNativeDropHandled() => _lastNativeDropUtc = DateTime.UtcNow;

    /// <summary>Returns true if a Win32 WM_DROPFILES or child-HWND drop was just handled within the deduplication window.</summary>
    public bool IsRecentNativeDrop(TimeSpan? window = null)
    {
        var limit = window ?? TimeSpan.FromMilliseconds(500);
        return (DateTime.UtcNow - _lastNativeDropUtc) < limit;
    }

    /// <summary>Returns the DPI-independent WPF work area of the monitor hosting <paramref name="window"/>.</summary>
    public static Rect GetMonitorWorkArea(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        var fallback = SystemParameters.WorkArea;
        if (!TryReadMonitorInfo(window, out var source, out var info))
        {
            return fallback;
        }

        return TransformMonitorRectToDips(source, info.RcWork, fallback);
    }

    /// <summary>Returns the DPI-independent full monitor bounds (ignoring the taskbar) for the monitor hosting <paramref name="window"/>.</summary>
    public static Rect GetMonitorBounds(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        var fallback = new Rect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
        if (!TryReadMonitorInfo(window, out var source, out var info))
        {
            return fallback;
        }

        return TransformMonitorRectToDips(source, info.RcMonitor, fallback);
    }

    /// <summary>Retrieves the raw physical pixel bounds of the monitor hosting <paramref name="window"/> (including taskbar area).</summary>
    public static bool TryGetMonitorBoundsPx(Window window, out int left, out int top, out int width, out int height)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (!TryReadMonitorInfo(window, out _, out var info))
        {
            left = top = width = height = 0;
            return false;
        }

        var mon = info.RcMonitor;
        left = mon.Left;
        top = mon.Top;
        width = Math.Max(0, mon.Right - mon.Left);
        height = Math.Max(0, mon.Bottom - mon.Top);
        return width > 0 && height > 0;
    }

    /// <summary>Positions and resizes <paramref name="window"/> at exact physical monitor pixel bounds via Win32 <c>SetWindowPos</c> to cover the taskbar cleanly.</summary>
    public static bool ApplyMonitorFullscreenBounds(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (!TryReadMonitorInfo(window, out var source, out var info) || source is null || source.Handle == IntPtr.Zero)
        {
            return false;
        }

        var mon = info.RcMonitor;
        var widthPx = Math.Max(0, mon.Right - mon.Left);
        var heightPx = Math.Max(0, mon.Bottom - mon.Top);
        if (widthPx == 0 || heightPx == 0)
        {
            return false;
        }

        return SetWindowPos(
            source.Handle,
            HwndTop,
            mon.Left,
            mon.Top,
            widthPx,
            heightPx,
            SwpFrameChanged | SwpNoOwnerZOrder | SwpShowWindow);
    }

    private static bool TryReadMonitorInfo(Window window, out HwndSource? source, out MonitorInfoEx info)
    {
        info = new MonitorInfoEx { CbSize = Marshal.SizeOf<MonitorInfoEx>() };
        if (PresentationSource.FromVisual(window) is not HwndSource hwndSource || hwndSource.Handle == IntPtr.Zero)
        {
            source = null;
            return false;
        }

        source = hwndSource;
        var hMonitor = MonitorFromWindow(hwndSource.Handle, MonitorDefaultToNearest);
        return hMonitor != IntPtr.Zero && GetMonitorInfoW(hMonitor, ref info);
    }

    private static Rect TransformMonitorRectToDips(HwndSource? source, Rect32 rect, Rect fallback)
    {
        var widthPx = Math.Max(0, rect.Right - rect.Left);
        var heightPx = Math.Max(0, rect.Bottom - rect.Top);
        if (widthPx == 0 || heightPx == 0)
        {
            return fallback;
        }

        if (source?.CompositionTarget is { } target)
        {
            var topLeft = target.TransformFromDevice.Transform(new Point(rect.Left, rect.Top));
            var bottomRight = target.TransformFromDevice.Transform(new Point(rect.Right, rect.Bottom));
            return new Rect(topLeft, bottomRight);
        }

        return new Rect(rect.Left, rect.Top, widthPx, heightPx);
    }

    private const uint MonitorDefaultToNearest = 2;
    private const uint SwpFrameChanged = 0x0020;
    private const uint SwpShowWindow = 0x0040;
    private const uint SwpNoOwnerZOrder = 0x0200;
    private static readonly IntPtr HwndTop = IntPtr.Zero;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect32
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfoEx
    {
        public int CbSize;
        public Rect32 RcMonitor;
        public Rect32 RcWork;
        public uint DwFlags;
    }

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MonitorInfoEx lpmi);

    [DllImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        if (sender is not Window window)
        {
            return;
        }

        window.SourceInitialized -= OnSourceInitialized;
        if (ReferenceEquals(_attachedWindow, window))
        {
            _attachedWindow = null;
        }

        if (!_disposed && PresentationSource.FromVisual(window) is HwndSource source && _hwndSource is null)
        {
            InstallHook(source);
        }
    }

    private void InstallHook(HwndSource source)
    {
        _hwndSource = source;
        _hwndSource.AddHook(WndProc);
        Win32DropInterop.EnableCrossProcessDrops(source.Handle);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmAppCommand)
        {
            var cmd = (int)((lParam.ToInt64() >> 16) & 0x0FFF);
            if (HandleAppCommand(cmd))
            {
                handled = true;
                return (IntPtr)1;
            }
        }
        else if (msg == Win32DropInterop.WmDropFiles && _onFilesDropped is not null)
        {
            var files = Win32DropInterop.ExtractHDropFiles(wParam);
            if (files.Length > 0)
            {
                _lastNativeDropUtc = DateTime.UtcNow;
                _onFilesDropped(files);
                handled = true;
                return IntPtr.Zero;
            }
        }

        return IntPtr.Zero;
    }

    /// <summary>Dispatches a decoded Win32 APPCOMMAND value cleanly through MainViewModel commands.</summary>
    internal bool HandleAppCommand(int appCommand)
    {
        switch (appCommand)
        {
            case AppCommandMediaStop:
                _vm.StopCommand.Execute(null);
                return true;
            case AppCommandMediaPlayPause:
                _vm.TogglePlayPauseCommand.Execute(null);
                return true;
            case AppCommandMediaNextTrack:
                _vm.NextCommand.Execute(null);
                return true;
            case AppCommandMediaPreviousTrack:
                _vm.PreviousCommand.Execute(null);
                return true;
            case AppCommandMediaPlay:
                _vm.Playback.Engine.Play();
                return true;
            case AppCommandMediaPause:
                _vm.Playback.Engine.Pause();
                return true;
            default:
                return false;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_attachedWindow is not null)
        {
            _attachedWindow.SourceInitialized -= OnSourceInitialized;
            _attachedWindow = null;
        }

        if (_hwndSource is not null)
        {
            _hwndSource.RemoveHook(WndProc);
            _hwndSource = null;
        }
    }
}
