using System.Runtime.InteropServices;
using System.Windows.Interop;
using Lumen2.App.Input;

namespace Lumen2.App.Views;

/// <summary>Hosts a native Win32 child HWND used as the render surface for libmpv, accepting file drops cleanly.</summary>
public sealed class VideoHwndHost : HwndHost
{
    private const int WmSetCursor = 0x0020;
    private const int WmMouseMove = 0x0200;
    private const int WmLButtonDblClk = 0x0203;
    private const int WmMouseWheel = 0x020A;
    private const int WmXButtonDown = 0x020B;
    private const int WmRButtonUp = 0x0205;
    private const int WmContextMenu = 0x007B;
    private const int HtClient = 1;
    private const int MkControl = 0x0008;
    private const int WsChild = 0x40000000;
    private const int WsVisible = 0x10000000;
    private const int WsClipChildren = 0x02000000;
    private const int WsClipSiblings = 0x04000000;

    private IntPtr _hwndHost;
    private Win32DropInterop.NativeOleDropTarget? _oleDropTarget;
    private bool _oleRegistered;
    private DateTime _lastDropDispatchUtc = DateTime.MinValue;
    private string _lastDropSignature = string.Empty;
    private IntPtr _lastMouseMoveLParam;
    private DateTime _lastMouseMoveDispatchUtc = DateTime.MinValue;

    /// <summary>Native child window handle once built.</summary>
    public IntPtr VideoHwnd => _hwndHost;

    /// <summary>True when cursor drawing over the child video HWND should be suppressed while fullscreen controls are hidden.</summary>
    public bool HideCursorWhenIdle { get; set; }

    /// <summary>True when an OLE IDropTarget was registered on the native child HWND.</summary>
    internal bool HasRegisteredOleDropTarget => _oleRegistered;

    /// <summary>Raised when Win32 WM_DROPFILES or OLE drops deliver paths directly onto the active video surface.</summary>
    public event Action<string[]>? FilesDropped;

    /// <summary>Raised when the pointer genuinely moves across the native video surface.</summary>
    public event Action? PointerMoved;

    /// <summary>Raised when the user double-clicks the native video surface.</summary>
    public event Action? DoubleClicked;

    /// <summary>Raised when the mouse wheel scrolls over the native video surface: (wheelDelta, isControlHeld).</summary>
    public event Action<int, bool>? MouseWheelScrolled;

    /// <summary>Raised when mouse side back/forward X-buttons are clicked over the native video surface (1=Back, 2=Forward).</summary>
    public event Action<int>? XButtonPressed;
    public event Action? RightClicked;

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr CreateWindowEx(
        int dwExStyle,
        string lpszClassName,
        string lpszWindowName,
        int style,
        int x,
        int y,
        int width,
        int height,
        IntPtr hwndParent,
        IntPtr hMenu,
        IntPtr hInst,
        IntPtr pvParam);

    [DllImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr SetCursor(IntPtr hCursor);

    /// <inheritdoc />
    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        _hwndHost = CreateWindowEx(
            0,
            "Static",
            string.Empty,
            WsChild | WsVisible | WsClipChildren | WsClipSiblings,
            0,
            0,
            Math.Max(1, (int)ActualWidth),
            Math.Max(1, (int)ActualHeight),
            hwndParent.Handle,
            IntPtr.Zero,
            IntPtr.Zero,
            IntPtr.Zero);

        Win32DropInterop.EnableCrossProcessDrops(_hwndHost);
        _oleDropTarget = new Win32DropInterop.NativeOleDropTarget(
            static (data, allowed) => DragDropHandler.ResolveDragEffect(data, allowed),
            static data => DragDropHandler.ExtractPaths(data),
            DispatchDroppedPaths);
        _oleRegistered = Win32DropInterop.TryRegisterOleDropTarget(_hwndHost, _oleDropTarget);
        if (!_oleRegistered)
        {
            System.Diagnostics.Debug.WriteLine("[VideoHwndHost] OLE IDropTarget registration failed; relying on WM_DROPFILES fallback.");
        }

        return new HandleRef(this, _hwndHost);
    }

    /// <inheritdoc />
    protected override IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32DropInterop.WmDropFiles)
        {
            var files = Win32DropInterop.ExtractHDropFiles(wParam);
            if (files.Length > 0)
            {
                DispatchDroppedPaths(files);
                handled = true;
                return IntPtr.Zero;
            }
        }
        else if (msg == WmMouseMove)
        {
            if (lParam != _lastMouseMoveLParam)
            {
                _lastMouseMoveLParam = lParam;
                var now = DateTime.UtcNow;
                if ((now - _lastMouseMoveDispatchUtc).TotalMilliseconds >= 150)
                {
                    _lastMouseMoveDispatchUtc = now;
                    _ = Dispatcher.BeginInvoke(() => PointerMoved?.Invoke());
                }
            }
        }
        else if (msg == WmSetCursor &&
                 HideCursorWhenIdle &&
                 unchecked((short)(lParam.ToInt64() & 0xFFFF)) == HtClient)
        {
            SetCursor(IntPtr.Zero);
            handled = true;
            return (IntPtr)1;
        }
        else if (msg == WmLButtonDblClk)
        {
            _ = Dispatcher.BeginInvoke(() => DoubleClicked?.Invoke());
            handled = true;
            return IntPtr.Zero;
        }
        else if (msg == WmMouseWheel)
        {
            long raw = wParam.ToInt64();
            short delta = unchecked((short)((raw >> 16) & 0xFFFF));
            bool ctrlHeld = (raw & MkControl) != 0;
            if (delta != 0)
            {
                _ = Dispatcher.BeginInvoke(() => MouseWheelScrolled?.Invoke(delta, ctrlHeld));
                handled = true;
                return IntPtr.Zero;
            }
        }
        else if (msg == WmXButtonDown)
        {
            int xButton = (int)((wParam.ToInt64() >> 16) & 0xFFFF);
            if (xButton is 1 or 2)
            {
                _ = Dispatcher.BeginInvoke(() => XButtonPressed?.Invoke(xButton));
                handled = true;
                return (IntPtr)1;
            }
        }
        else if (msg is WmRButtonUp or WmContextMenu)
        {
            _ = Dispatcher.BeginInvoke(() => RightClicked?.Invoke());
            handled = true;
            return IntPtr.Zero;
        }

        return base.WndProc(hwnd, msg, wParam, lParam, ref handled);
    }

    private void DispatchDroppedPaths(string[] paths)
    {
        if (paths.Length == 0)
        {
            return;
        }

        var signature = string.Join("\n", paths);
        var now = DateTime.UtcNow;
        if (string.Equals(signature, _lastDropSignature, StringComparison.OrdinalIgnoreCase) &&
            (now - _lastDropDispatchUtc).TotalMilliseconds < 250)
        {
            return;
        }

        _lastDropSignature = signature;
        _lastDropDispatchUtc = now;
        _ = Dispatcher.BeginInvoke(() => FilesDropped?.Invoke(paths));
    }

    /// <inheritdoc />
    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        if (_oleRegistered && hwnd.Handle != IntPtr.Zero)
        {
            Win32DropInterop.SafeRevokeOleDropTarget(hwnd.Handle);
            _oleRegistered = false;
        }

        _oleDropTarget = null;
        if (hwnd.Handle != IntPtr.Zero)
        {
            DestroyWindow(hwnd.Handle);
        }

        _hwndHost = IntPtr.Zero;
    }
}
