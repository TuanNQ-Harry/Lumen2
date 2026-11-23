using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using IComDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;
using IWpfDataObject = System.Windows.IDataObject;

namespace Lumen2.App.Input;

/// <summary>Shared Win32 UIPI, WM_DROPFILES, Shell IDList, and child-HWND OLE drop-target helpers.</summary>
internal static class Win32DropInterop
{
    internal const uint WmDropFiles = 0x0233;
    private const uint WmCopyGlobalData = 0x0049;
    private const uint WmCopyData = 0x004A;
    private const uint MsgFltAllow = 1;
    private const int MaxPathBuffer = 4096;

    /// <summary>Enables cross-privilege WM_DROPFILES delivery and registers an HWND for shell file drops.</summary>
    internal static void EnableCrossProcessDrops(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        _ = ChangeWindowMessageFilterEx(hwnd, WmDropFiles, MsgFltAllow, IntPtr.Zero);
        _ = ChangeWindowMessageFilterEx(hwnd, WmCopyGlobalData, MsgFltAllow, IntPtr.Zero);
        _ = ChangeWindowMessageFilterEx(hwnd, WmCopyData, MsgFltAllow, IntPtr.Zero);
        DragAcceptFiles(hwnd, true);
    }

    /// <summary>Extracts dropped paths from a Win32 HDROP handle and always finalizes it via DragFinish.</summary>
    internal static string[] ExtractHDropFiles(IntPtr hDrop)
    {
        if (hDrop == IntPtr.Zero)
        {
            return [];
        }

        try
        {
            var fileCount = DragQueryFile(hDrop, 0xFFFFFFFF, null, 0);
            if (fileCount == 0 || fileCount == 0xFFFFFFFF)
            {
                return [];
            }

            var files = new List<string>((int)Math.Min(fileCount, 4096));
            for (uint i = 0; i < fileCount; i++)
            {
                var length = DragQueryFile(hDrop, i, null, 0);
                if (length == 0)
                {
                    continue;
                }

                var buffer = new char[length + 1];
                var copied = DragQueryFile(hDrop, i, buffer, (uint)buffer.Length);
                if (copied > 0)
                {
                    files.Add(new string(buffer, 0, (int)copied));
                }
            }

            return files.ToArray();
        }
        finally
        {
            DragFinish(hDrop);
        }
    }

    /// <summary>Decodes Windows "Shell IDList Array" (CFSTR_SHELLIDLIST) CIDA bytes into filesystem paths.</summary>
    internal static IReadOnlyList<string> ExtractShellIdListPaths(byte[] cidaBytes)
    {
        if (cidaBytes.Length < 8)
        {
            return [];
        }

        using var ms = new MemoryStream(cidaBytes, writable: false);
        using var reader = new BinaryReader(ms);
        var count = reader.ReadUInt32();
        if (count == 0 || count > 4096 || cidaBytes.Length < checked(4L + (count + 1L) * 4L))
        {
            return [];
        }

        var offsets = new uint[count + 1];
        for (var i = 0; i < offsets.Length; i++)
        {
            offsets[i] = reader.ReadUInt32();
            if (!HasValidNullTerminatedPidl(cidaBytes, offsets[i]))
            {
                return [];
            }
        }

        var results = new List<string>((int)count);
        var handle = GCHandle.Alloc(cidaBytes, GCHandleType.Pinned);
        try
        {
            var basePtr = handle.AddrOfPinnedObject();
            var parentPidl = IntPtr.Add(basePtr, (int)offsets[0]);
            var pathBuf = new StringBuilder(MaxPathBuffer);

            for (var i = 1; i < offsets.Length; i++)
            {
                var childPidl = IntPtr.Add(basePtr, (int)offsets[i]);
                var fullPidl = IntPtr.Zero;
                try
                {
                    fullPidl = ILCombine(parentPidl, childPidl);
                    if (fullPidl == IntPtr.Zero)
                    {
                        continue;
                    }

                    pathBuf.Clear();
                    if (SHGetPathFromIDListEx(fullPidl, pathBuf, pathBuf.Capacity, 0) && pathBuf.Length > 0)
                    {
                        results.Add(pathBuf.ToString());
                    }
                }
                finally
                {
                    if (fullPidl != IntPtr.Zero)
                    {
                        ILFree(fullPidl);
                    }
                }
            }
        }
        finally
        {
            handle.Free();
        }

        return results;
    }

    /// <summary>Validates that an ITEMIDLIST starting at <paramref name="offset"/> is properly terminated inside <paramref name="buffer"/>.</summary>
    internal static bool HasValidNullTerminatedPidl(byte[] buffer, uint offset)
    {
        if (offset > int.MaxValue || (int)offset > buffer.Length - 2)
        {
            return false;
        }

        var pos = (int)offset;
        while (pos <= buffer.Length - 2)
        {
            ushort cb = BitConverter.ToUInt16(buffer, pos);
            if (cb == 0)
            {
                return true;
            }

            if (cb < 2 || pos > buffer.Length - cb - 2)
            {
                return false;
            }

            pos += cb;
        }

        return false;
    }

    /// <summary>Registers a managed OLE IDropTarget for a native Win32 child HWND on an STA thread.</summary>
    internal static bool TryRegisterOleDropTarget(IntPtr hwnd, IOleDropTarget target)
    {
        if (hwnd == IntPtr.Zero || Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
        {
            return false;
        }

        var hr = RegisterDragDrop(hwnd, target);
        if (hr == unchecked((int)0x800401F0)) // CO_E_NOTINITIALIZED
        {
            _ = OleInitialize(IntPtr.Zero);
            hr = RegisterDragDrop(hwnd, target);
        }

        return hr == 0;
    }

    /// <summary>Revokes OLE drag-and-drop registration on a child HWND.</summary>
    internal static void SafeRevokeOleDropTarget(IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero)
        {
            _ = RevokeDragDrop(hwnd);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PointL
    {
        public int X;
        public int Y;
    }

    [ComImport]
    [Guid("00000122-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IOleDropTarget
    {
        [PreserveSig]
        int DragEnter(
            [In, MarshalAs(UnmanagedType.Interface)] IComDataObject? pDataObj,
            [In] uint grfKeyState,
            [In] PointL pt,
            [In, Out] ref uint pdwEffect);

        [PreserveSig]
        int DragOver(
            [In] uint grfKeyState,
            [In] PointL pt,
            [In, Out] ref uint pdwEffect);

        [PreserveSig]
        int DragLeave();

        [PreserveSig]
        int Drop(
            [In, MarshalAs(UnmanagedType.Interface)] IComDataObject? pDataObj,
            [In] uint grfKeyState,
            [In] PointL pt,
            [In, Out] ref uint pdwEffect);
    }

    /// <summary>Bridges native Win32 child HWND OLE drops cleanly into managed path extraction before Drop returns.</summary>
    internal sealed class NativeOleDropTarget : IOleDropTarget
    {
        private readonly Func<IWpfDataObject?, DragDropEffects, DragDropEffects> _resolveEffect;
        private readonly Func<IWpfDataObject?, IReadOnlyList<string>> _extractPaths;
        private readonly Action<string[]> _onPathsDropped;
        private DragDropEffects _lastEffect = DragDropEffects.None;

        public NativeOleDropTarget(
            Func<IWpfDataObject?, DragDropEffects, DragDropEffects> resolveEffect,
            Func<IWpfDataObject?, IReadOnlyList<string>> extractPaths,
            Action<string[]> onPathsDropped)
        {
            _resolveEffect = resolveEffect;
            _extractPaths = extractPaths;
            _onPathsDropped = onPathsDropped;
        }

        public int DragEnter(IComDataObject? pDataObj, uint grfKeyState, PointL pt, ref uint pdwEffect)
        {
            _lastEffect = pDataObj is null
                ? DragDropEffects.None
                : _resolveEffect(new DataObject(pDataObj), (DragDropEffects)pdwEffect);
            pdwEffect = (uint)_lastEffect;
            return 0;
        }

        public int DragOver(uint grfKeyState, PointL pt, ref uint pdwEffect)
        {
            var allowed = (DragDropEffects)pdwEffect;
            pdwEffect = _lastEffect == DragDropEffects.None
                ? 0u
                : (uint)(allowed.HasFlag(_lastEffect) ? _lastEffect : PickSupportedEffect(allowed));
            return 0;
        }

        public int DragLeave()
        {
            _lastEffect = DragDropEffects.None;
            return 0;
        }

        public int Drop(IComDataObject? pDataObj, uint grfKeyState, PointL pt, ref uint pdwEffect)
        {
            if (pDataObj is null)
            {
                pdwEffect = 0;
                return 0;
            }

            // Extract paths synchronously before returning from IDropTarget.Drop while pDataObj is alive.
            var wpfData = new DataObject(pDataObj);
            var effect = _resolveEffect(wpfData, (DragDropEffects)pdwEffect);
            var paths = effect == DragDropEffects.None ? [] : _extractPaths(wpfData).ToArray();
            pdwEffect = paths.Length > 0 ? (uint)effect : 0u;
            if (paths.Length > 0)
            {
                _onPathsDropped(paths);
            }

            _lastEffect = DragDropEffects.None;
            return 0;
        }

        internal static DragDropEffects PickSupportedEffect(DragDropEffects allowed)
        {
            if (allowed.HasFlag(DragDropEffects.Copy))
            {
                return DragDropEffects.Copy;
            }

            if (allowed.HasFlag(DragDropEffects.Link))
            {
                return DragDropEffects.Link;
            }

            if (allowed.HasFlag(DragDropEffects.Move))
            {
                return DragDropEffects.Move;
            }

            return DragDropEffects.None;
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeWindowMessageFilterEx(
        IntPtr hwnd,
        uint message,
        uint action,
        IntPtr changeFilterStruct);

    [DllImport("shell32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void DragAcceptFiles(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool accept);

    [DllImport("shell32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void DragFinish(IntPtr hDrop);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint DragQueryFile(IntPtr hDrop, uint iFile, [Out] char[]? lpszFile, uint cch);

    [DllImport("shell32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr ILCombine(IntPtr pidl1, IntPtr pidl2);

    [DllImport("shell32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void ILFree(IntPtr pidl);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SHGetPathFromIDListEx(IntPtr pidl, StringBuilder pszPath, int cchPath, int uOpts);

    [DllImport("ole32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int OleInitialize(IntPtr pvReserved);

    [DllImport("ole32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int RegisterDragDrop(IntPtr hwnd, [MarshalAs(UnmanagedType.Interface)] IOleDropTarget pDropTarget);

    [DllImport("ole32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int RevokeDragDrop(IntPtr hwnd);
}
