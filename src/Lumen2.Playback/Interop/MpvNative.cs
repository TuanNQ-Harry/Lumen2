using System.Runtime.InteropServices;

namespace Lumen2.Playback.Interop;

/// <summary>
/// libmpv error codes (<c>enum mpv_error</c> in <c>mpv/client.h</c>).
/// Verified against <c>LibMpv.Client/generated/Enums.generated.cs:19-63</c>.
/// </summary>
public enum MpvError
{
    Success = 0,
    EventQueueFull = -1,
    NoMemory = -2,
    Uninitialized = -3,
    InvalidParameter = -4,
    OptionNotFound = -5,
    OptionFormat = -6,
    OptionError = -7,
    PropertyNotFound = -8,
    PropertyFormat = -9,
    PropertyUnavailable = -10,
    PropertyError = -11,
    Command = -12,
    LoadingFailed = -13,
    AoInitFailed = -14,
    VoInitFailed = -15,
    NothingToPlay = -16,
    UnknownFormat = -17,
    Unsupported = -18,
    NotImplemented = -19,
    Generic = -20,
}

/// <summary>
/// libmpv data format identifiers (<c>enum mpv_format</c> in <c>mpv/client.h</c>).
/// Verified against <c>LibMpv.Client/generated/Enums.generated.cs:108-130</c>.
/// </summary>
public enum MpvFormat
{
    None = 0,
    String = 1,
    OsdString = 2,
    Flag = 3,
    Int64 = 4,
    Double = 5,
    Node = 6,
    NodeArray = 7,
    NodeMap = 8,
    ByteArray = 9,
}

/// <summary>
/// libmpv event identifiers (<c>enum mpv_event_id</c> in <c>mpv/client.h</c>).
/// Verified against <c>LibMpv.Client/generated/Enums.generated.cs:65-105</c> and
/// <c>LibMpvDynamicPlayer.cs:323-327</c> (notably <see cref="LogMessage"/> is 2, not 6).
/// </summary>
public enum MpvEventId
{
    None = 0,
    Shutdown = 1,
    LogMessage = 2,
    GetPropertyReply = 3,
    SetPropertyReply = 4,
    CommandReply = 5,
    StartFile = 6,
    EndFile = 7,
    FileLoaded = 8,
    Idle = 11,
    Tick = 14,
    ClientMessage = 16,
    VideoReconfig = 17,
    AudioReconfig = 18,
    Seek = 20,
    PlaybackRestart = 21,
    PropertyChange = 22,
    QueueOverflow = 24,
    Hook = 25,
}

/// <summary>
/// libmpv end-of-file reasons (<c>enum mpv_end_file_reason</c> in <c>mpv/client.h</c>).
/// Verified against <c>LibMpv.Client/generated/Enums.generated.cs:4-16</c>.
/// </summary>
public enum MpvEndFileReason
{
    Eof = 0,
    Stop = 2,
    Quit = 3,
    Error = 4,
    Redirect = 5,
}

/// <summary>
/// P/Invoke declarations for <c>libmpv-2.dll</c>.
/// Verified against <c>Lumen.Playback/Interop/MpvNative.cs</c>,
/// <c>LibMpv.Client/generated/LibMpv.functions.facade.generated.cs</c>,
/// <c>LibMpv.Client/generated/Structs.generated.cs</c>, and
/// <c>LibMpvDynamicPlayer.cs:226-234</c>.
/// </summary>
internal static class MpvNative
{
    private const string LibMpv = "libmpv-2.dll";
    // Include System32 so LoadLibraryEx can resolve libmpv-2.dll's own Win32 OS dependencies
    // (d3d11.dll, bcrypt.dll, winmm.dll, etc.) alongside the bundled DLL directory.
    private const DllImportSearchPath SearchPaths =
        DllImportSearchPath.ApplicationDirectory
        | DllImportSearchPath.AssemblyDirectory
        | DllImportSearchPath.System32;

    public const int MPV_ERROR_SUCCESS = (int)MpvError.Success;

    public const int MPV_FORMAT_NONE = (int)MpvFormat.None;
    public const int MPV_FORMAT_STRING = (int)MpvFormat.String;
    public const int MPV_FORMAT_OSD_STRING = (int)MpvFormat.OsdString;
    public const int MPV_FORMAT_FLAG = (int)MpvFormat.Flag;
    public const int MPV_FORMAT_INT64 = (int)MpvFormat.Int64;
    public const int MPV_FORMAT_DOUBLE = (int)MpvFormat.Double;
    public const int MPV_FORMAT_NODE = (int)MpvFormat.Node;

    public const int MPV_EVENT_NONE = (int)MpvEventId.None;
    public const int MPV_EVENT_SHUTDOWN = (int)MpvEventId.Shutdown;
    public const int MPV_EVENT_LOG_MESSAGE = (int)MpvEventId.LogMessage;
    public const int MPV_EVENT_END_FILE = (int)MpvEventId.EndFile;
    public const int MPV_EVENT_FILE_LOADED = (int)MpvEventId.FileLoaded;
    public const int MPV_EVENT_IDLE = (int)MpvEventId.Idle;
    public const int MPV_EVENT_SEEK = (int)MpvEventId.Seek;
    public const int MPV_EVENT_PLAYBACK_RESTART = (int)MpvEventId.PlaybackRestart;
    public const int MPV_EVENT_PROPERTY_CHANGE = (int)MpvEventId.PropertyChange;

    public const int MPV_END_FILE_REASON_EOF = (int)MpvEndFileReason.Eof;
    public const int MPV_END_FILE_REASON_STOP = (int)MpvEndFileReason.Stop;
    public const int MPV_END_FILE_REASON_QUIT = (int)MpvEndFileReason.Quit;
    public const int MPV_END_FILE_REASON_ERROR = (int)MpvEndFileReason.Error;
    public const int MPV_END_FILE_REASON_REDIRECT = (int)MpvEndFileReason.Redirect;

    // Matches mpv_event in client.h (LibMpv.Client/generated/Structs.generated.cs:15-25).
    [StructLayout(LayoutKind.Sequential)]
    internal struct MpvEvent
    {
        public int EventId;
        public int Error;
        public ulong ReplyUserdata;
        public IntPtr Data;
    }

    // Matches mpv_event_property in client.h (LibMpv.Client/generated/Structs.generated.cs:74-82).
    [StructLayout(LayoutKind.Sequential)]
    internal struct MpvEventProperty
    {
        public IntPtr Name;
        public int Format;
        public IntPtr Data;
    }

    // Matches mpv_event_end_file in client.h (LibMpv.Client/generated/Structs.generated.cs:40-52).
    [StructLayout(LayoutKind.Sequential)]
    internal struct MpvEventEndFile
    {
        public int Reason;
        public int Error;
        public long PlaylistEntryId;
        public long PlaylistInsertId;
        public int PlaylistInsertNumEntries;
    }

    [DllImport(LibMpv, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(SearchPaths)]
    internal static extern IntPtr mpv_create();

    [DllImport(LibMpv, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(SearchPaths)]
    internal static extern int mpv_initialize(IntPtr ctx);

    [DllImport(LibMpv, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(SearchPaths)]
    internal static extern void mpv_terminate_destroy(IntPtr ctx);

    [DllImport(LibMpv, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(SearchPaths)]
    internal static extern int mpv_set_option(
        IntPtr ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        int format,
        ref long data);

    [DllImport(LibMpv, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(SearchPaths)]
    internal static extern int mpv_set_option_string(
        IntPtr ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string data);

    [DllImport(LibMpv, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(SearchPaths)]
    internal static extern int mpv_set_property_string(
        IntPtr ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string data);

    [DllImport(LibMpv, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(SearchPaths)]
    internal static extern IntPtr mpv_get_property_string(
        IntPtr ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(LibMpv, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(SearchPaths)]
    internal static extern int mpv_get_property(
        IntPtr ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        int format,
        out double data);

    [DllImport(LibMpv, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(SearchPaths)]
    internal static extern int mpv_get_property(
        IntPtr ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        int format,
        out long data);

    // MPV_FORMAT_FLAG writes a 4-byte C int (0 or 1); never read via out double (subtitleedit:226-234).
    [DllImport(LibMpv, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(SearchPaths)]
    internal static extern int mpv_get_property(
        IntPtr ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        int format,
        out int data);

    [DllImport(LibMpv, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(SearchPaths)]
    internal static extern int mpv_observe_property(
        IntPtr ctx,
        ulong replyUserdata,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        int format);

    [DllImport(LibMpv, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(SearchPaths)]
    internal static extern int mpv_command_string(
        IntPtr ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string args);

    [DllImport(LibMpv, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(SearchPaths)]
    internal static extern int mpv_command(IntPtr ctx, IntPtr[] args);

    [DllImport(LibMpv, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(SearchPaths)]
    internal static extern IntPtr mpv_wait_event(IntPtr ctx, double timeout);

    [DllImport(LibMpv, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(SearchPaths)]
    internal static extern void mpv_wakeup(IntPtr ctx);

    [DllImport(LibMpv, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(SearchPaths)]
    internal static extern void mpv_free(IntPtr data);

    // Returns a static const char* managed by libmpv; must NOT be passed to mpv_free.
    [DllImport(LibMpv, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(SearchPaths)]
    internal static extern IntPtr mpv_error_string(int error);

    internal static string? GetPropertyString(IntPtr ctx, string name)
    {
        IntPtr ptr = mpv_get_property_string(ctx, name);
        if (ptr == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringUTF8(ptr);
        }
        finally
        {
            mpv_free(ptr);
        }
    }

    internal static string GetError(int errorCode)
    {
        IntPtr ptr = mpv_error_string(errorCode);
        return Marshal.PtrToStringUTF8(ptr) ?? $"Unknown error {errorCode.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
    }
}
