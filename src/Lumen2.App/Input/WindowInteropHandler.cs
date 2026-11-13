using System.Windows;
using System.Windows.Interop;
using Lumen2.App.ViewModels;

namespace Lumen2.App.Input;

/// <summary>Hooks Win32 WM_APPCOMMAND media keys and routes them cleanly through <see cref="MainViewModel"/>.</summary>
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
    private HwndSource? _hwndSource;
    private Window? _attachedWindow;
    private bool _disposed;

    /// <summary>Creates a Win32 message handler bound to <paramref name="viewModel"/>.</summary>
    public WindowInteropHandler(MainViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        _vm = viewModel;
    }

    /// <summary>Attaches the Win32 WndProc hook to <paramref name="window"/> once its HWND exists.</summary>
    public void Attach(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (_disposed || _hwndSource is not null)
        {
            return;
        }

        if (PresentationSource.FromVisual(window) is HwndSource source)
        {
            _hwndSource = source;
            _hwndSource.AddHook(WndProc);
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
            _hwndSource = source;
            _hwndSource.AddHook(WndProc);
        }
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
