using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Input;
using Lumen2.App.ViewModels;

namespace Lumen2.App.Input;

/// <summary>Handles file, folder, Locate32/indexer, and URI drag-and-drop payloads onto the player window.</summary>
public sealed class DragDropHandler
{
    private static readonly string[] FileNameFormats = ["FileNameW", "FileName"];
    private static readonly string[] UriFormats = ["UniformResourceLocatorW", "UniformResourceLocator", "text/uri-list"];
    private static readonly char[] InvalidPathCharsExceptDriveColon =
        Path.GetInvalidPathChars().Concat(['<', '>', '"', '|', '?', '*']).Distinct().ToArray();

    private readonly MainViewModel _vm;
    private readonly Func<bool>? _isRecentNativeDrop;
    private WeakReference<IDataObject>? _cachedDragData;
    private DragDropEffects _cachedAllowedEffects;
    private DragDropEffects _cachedDragEffect;

    /// <summary>Creates a drag-and-drop handler wired to <paramref name="viewModel"/>.</summary>
    public DragDropHandler(MainViewModel viewModel, Func<bool>? isRecentNativeDrop = null)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        _vm = viewModel;
        _isRecentNativeDrop = isRecentNativeDrop;
    }

    /// <summary>Attaches tunneling drop handlers to a WPF element so child controls do not shadow drops.</summary>
    public void Attach(UIElement target)
    {
        ArgumentNullException.ThrowIfNull(target);
        target.AllowDrop = true;
        target.PreviewDragEnter += OnPreviewDragEnter;
        target.PreviewDragOver += OnPreviewDragOver;
        target.PreviewDragLeave += OnPreviewDragLeave;
        target.PreviewDrop += OnPreviewDrop;
    }

    private void OnPreviewDragEnter(object sender, DragEventArgs e)
    {
        var effect = ResolveDragEffect(e.Data, e.AllowedEffects);
        _cachedDragData = new WeakReference<IDataObject>(e.Data);
        _cachedAllowedEffects = e.AllowedEffects;
        _cachedDragEffect = effect;

        if (effect != DragDropEffects.None)
        {
            e.Effects = effect;
            e.Handled = true;
        }
    }

    private void OnPreviewDragOver(object sender, DragEventArgs e)
    {
        DragDropEffects effect;
        if (_cachedDragData is not null &&
            _cachedDragData.TryGetTarget(out var cached) &&
            ReferenceEquals(cached, e.Data) &&
            _cachedAllowedEffects == e.AllowedEffects)
        {
            effect = _cachedDragEffect;
        }
        else
        {
            effect = ResolveDragEffect(e.Data, e.AllowedEffects);
            _cachedDragData = new WeakReference<IDataObject>(e.Data);
            _cachedAllowedEffects = e.AllowedEffects;
            _cachedDragEffect = effect;
        }

        if (effect != DragDropEffects.None)
        {
            e.Effects = effect;
            e.Handled = true;
        }
    }

    private void OnPreviewDragLeave(object sender, DragEventArgs e) => _cachedDragData = null;

    private void OnPreviewDrop(object sender, DragEventArgs e)
    {
        _cachedDragData = null;
        if (_isRecentNativeDrop?.Invoke() == true)
        {
            e.Handled = true;
            return;
        }

        var paths = ExtractPaths(e.Data);
        if (paths.Count == 0)
        {
            return;
        }

        e.Handled = true;
        _ = HandleDroppedPathsSafeAsync(paths, Keyboard.Modifiers.HasFlag(ModifierKeys.Control));
    }

    /// <summary>Determines drag feedback effect cleanly for an incoming <see cref="IDataObject"/>.</summary>
    internal static DragDropEffects ResolveDragEffect(
        IDataObject? data,
        DragDropEffects allowedEffects = DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link)
    {
        if (data is null)
        {
            return DragDropEffects.None;
        }

        if (HasFormat(data, DataFormats.FileDrop))
        {
            return TryGetData(data, DataFormats.FileDrop) is string[] paths && paths.Length > 0
                ? Win32DropInterop.NativeOleDropTarget.PickSupportedEffect(allowedEffects)
                : DragDropEffects.None;
        }

        return ExtractPaths(data).Count > 0
            ? Win32DropInterop.NativeOleDropTarget.PickSupportedEffect(allowedEffects)
            : DragDropEffects.None;
    }

    /// <summary>Processes a dropped <see cref="IDataObject"/> cleanly through <see cref="MainViewModel"/>.</summary>
    internal async Task<bool> HandleFileDropAsync(IDataObject? data)
    {
        var droppedPaths = ExtractPaths(data);
        if (droppedPaths.Count == 0)
        {
            return false;
        }

        await _vm.OpenPathsAsync(droppedPaths, autoplayFirst: true).ConfigureAwait(true);
        return true;
    }

    /// <summary>Processes raw dropped paths (e.g. from Win32 WM_DROPFILES or child HwndHost) safely.</summary>
    internal async Task HandleDroppedPathsSafeAsync(IReadOnlyList<string> droppedPaths, bool append = false)
    {
        if (droppedPaths.Count == 0)
        {
            return;
        }

        try
        {
            await _vm.OpenPathsAsync(droppedPaths, autoplayFirst: true, append: append).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _vm.StatusText = $"Drop failed: {ex.Message}";
        }
    }

    /// <summary>Extracts normalized filesystem paths from Explorer, Locate32, indexers, and URI drag payloads.</summary>
    internal static IReadOnlyList<string> ExtractPaths(IDataObject? data)
    {
        if (data is null)
        {
            return [];
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<string>();

        static void AddCandidate(string? raw, HashSet<string> dedup, List<string> target)
        {
            var normalized = NormalizeDroppedCandidate(raw);
            if (normalized is not null && dedup.Add(normalized))
            {
                target.Add(normalized);
            }
        }

        // 1. Standard CF_HDROP
        if (HasFormat(data, DataFormats.FileDrop) && TryGetData(data, DataFormats.FileDrop) is string[] hdropPaths)
        {
            foreach (var p in hdropPaths)
            {
                AddCandidate(p, seen, results);
            }

            if (results.Count > 0)
            {
                return results;
            }
        }

        // 2. Shell IDList Array (CFSTR_SHELLIDLIST) used by shell extensions and certain file managers
        if (HasFormat(data, "Shell IDList Array") && TryGetData(data, "Shell IDList Array") is MemoryStream cidaStream)
        {
            foreach (var p in Win32DropInterop.ExtractShellIdListPaths(cidaStream.ToArray()))
            {
                AddCandidate(p, seen, results);
            }

            if (results.Count > 0)
            {
                return results;
            }
        }

        // 3. FileNameW / FileName (Locate32 and legacy Win32 drag sources)
        foreach (var fmt in FileNameFormats)
        {
            var rawObj = TryGetData(data, fmt);
            var isUnicode = fmt.EndsWith("W", StringComparison.Ordinal);
            foreach (var s in ExtractStringsFromPayload(rawObj, isUnicode))
            {
                AddCandidate(s, seen, results);
            }

            if (results.Count > 0)
            {
                return results;
            }
        }

        // 4. URI drags (file:///... from indexers, browsers, Qt apps)
        foreach (var fmt in UriFormats)
        {
            var rawObj = TryGetData(data, fmt);
            var isUnicode = fmt.EndsWith("W", StringComparison.Ordinal);
            foreach (var s in ExtractStringsFromPayload(rawObj, isUnicode))
            {
                foreach (var line in s.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                {
                    var trimmed = line.Trim();
                    if (!trimmed.StartsWith('#'))
                    {
                        AddCandidate(trimmed, seen, results);
                    }
                }
            }

            if (results.Count > 0)
            {
                return results;
            }
        }

        // 5. Text formats (Locate32 / search tools often expose file paths as UnicodeText / Text)
        foreach (var fmt in new[] { DataFormats.UnicodeText, DataFormats.Text, DataFormats.StringFormat })
        {
            if (TryGetData(data, fmt) is string text && !string.IsNullOrWhiteSpace(text))
            {
                foreach (var token in SplitTextDropTokens(text))
                {
                    AddCandidate(token, seen, results);
                }

                if (results.Count > 0)
                {
                    return results;
                }
            }
        }

        return results;
    }

    private static IEnumerable<string> SplitTextDropTokens(string text)
    {
        foreach (var line in text.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith('"') && trimmed.Contains("\" \"", StringComparison.Ordinal))
            {
                foreach (var segment in trimmed.Split("\" \"", StringSplitOptions.RemoveEmptyEntries))
                {
                    yield return segment;
                }
            }
            else
            {
                yield return trimmed;
            }
        }
    }

    private static bool HasFormat(IDataObject data, string format)
    {
        try
        {
            return data.GetDataPresent(format, autoConvert: false);
        }
        catch
        {
            return false;
        }
    }

    private static object? TryGetData(IDataObject data, string format)
    {
        try
        {
            return data.GetData(format, autoConvert: true) ?? data.GetData(format, autoConvert: false);
        }
        catch
        {
            try
            {
                return data.GetData(format, autoConvert: false);
            }
            catch
            {
                return null;
            }
        }
    }

    private static IEnumerable<string> ExtractStringsFromPayload(object? payload, bool isUnicode)
    {
        switch (payload)
        {
            case string[] arr:
                return arr.Where(static s => !string.IsNullOrWhiteSpace(s));
            case string single when !string.IsNullOrWhiteSpace(single):
                return [single.TrimEnd('\0')];
            case MemoryStream stream:
            {
                var bytes = stream.ToArray();
                var enc = isUnicode ? Encoding.Unicode : Encoding.Default;
                var decoded = enc.GetString(bytes);
                var nul = decoded.IndexOf('\0');
                if (nul >= 0)
                {
                    decoded = decoded[..nul];
                }

                return string.IsNullOrWhiteSpace(decoded) ? [] : [decoded];
            }
            default:
                return [];
        }
    }

    private static string? NormalizeDroppedCandidate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim().Trim('"').TrimEnd('\0');
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return null;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && uri.IsFile)
        {
            trimmed = uri.LocalPath;
        }

        return LooksLikeFileSystemPath(trimmed) ? trimmed : null;
    }

    internal static bool LooksLikeFileSystemPath(string path)
    {
        if (path.Length < 3 || path.AsSpan(1).ContainsAny(InvalidPathCharsExceptDriveColon))
        {
            return false;
        }

        // Standard drive-letter path: C:\... or C:/... (disallow colon anywhere past index 1)
        if (char.IsLetter(path[0]) && path[1] == ':' && (path[2] == '\\' || path[2] == '/'))
        {
            return path.IndexOf(':', 2) < 0;
        }

        // UNC path: \\server\share...
        if (path.StartsWith(@"\\", StringComparison.Ordinal) && path.Length >= 5 && path.IndexOf(':', 2) < 0)
        {
            var slashAfterHost = path.IndexOf('\\', 2);
            return slashAfterHost > 2 && slashAfterHost < path.Length - 1;
        }

        return false;
    }
}
