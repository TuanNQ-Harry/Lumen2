using System.Collections.Frozen;

namespace Lumen2.Core.Models;

/// <summary>
/// Single source of truth for all supported media file extensions.
/// Animated .gif and .gifv files are categorized under Video so libmpv plays them in an infinite loop.
/// </summary>
public static class SupportedExtensions
{
    /// <summary>Supported video container/stream extensions (includes .gif and .gifv).</summary>
    public static readonly IReadOnlySet<string> Video = new[]
    {
        ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".flv", ".webm", ".m4v",
        ".mpg", ".mpeg", ".m2ts", ".ts", ".gif", ".gifv"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Looping animation container extensions handled cleanly via single-file loop playback.</summary>
    public static readonly IReadOnlySet<string> LoopingAnimations = new[]
    {
        ".gif", ".gifv"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Supported still and animated image extensions (including .webp).</summary>
    public static readonly IReadOnlySet<string> Image = new[]
    {
        ".jpg", ".jpeg", ".png", ".bmp", ".webp", ".tif", ".tiff", ".heic"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Supported audio extensions.</summary>
    public static readonly IReadOnlySet<string> Audio = new[]
    {
        ".mp3", ".flac", ".wav", ".m4a", ".ogg", ".aac"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Supported document extensions rendered natively inside Lumen2.</summary>
    public static readonly IReadOnlySet<string> Document = new[]
    {
        ".pdf"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Supported saved playlist file extensions.</summary>
    public static readonly IReadOnlySet<string> Playlist = new[]
    {
        ".m3u", ".m3u8"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>All supported media extensions across video, image, audio, and documents.</summary>
    public static readonly IReadOnlySet<string> All = Video
        .Concat(Image)
        .Concat(Audio)
        .Concat(Document)
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Builds a WPF/Win32 file dialog filter string covering all supported formats.
    /// </summary>
    public static string FileDialogFilter { get; } =
        "Media and Images|" +
        string.Join(";", All.OrderBy(e => e, StringComparer.OrdinalIgnoreCase).Select(e => $"*{e}")) +
        "|All files|*.*";

    /// <summary>
    /// Builds an Open File dialog filter string including saved M3U/M3U8 playlists alongside all media formats.
    /// </summary>
    public static string OpenFileDialogFilter { get; } =
        "All Media & Playlists|" +
        string.Join(";", All.Concat(Playlist).OrderBy(e => e, StringComparer.OrdinalIgnoreCase).Select(e => $"*{e}")) +
        "|" +
        "Media and Images|" +
        string.Join(";", All.OrderBy(e => e, StringComparer.OrdinalIgnoreCase).Select(e => $"*{e}")) +
        "|Playlists (*.m3u8;*.m3u)|*.m3u8;*.m3u|All files|*.*";

    /// <summary>
    /// Returns true if the given file path has a supported media extension.
    /// </summary>
    public static bool IsSupported(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        return All.Contains(Path.GetExtension(filePath));
    }

    /// <summary>
    /// Categorizes <paramref name="filePath"/> into a <see cref="MediaType"/> based on its extension.
    /// </summary>
    public static MediaType GetMediaType(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return MediaType.Unknown;
        }

        var ext = Path.GetExtension(filePath);
        if (Video.Contains(ext)) return MediaType.Video;
        if (Image.Contains(ext)) return MediaType.Image;
        if (Audio.Contains(ext)) return MediaType.Audio;
        if (Document.Contains(ext)) return MediaType.Document;
        return MediaType.Unknown;
    }

    /// <summary>
    /// Returns true if the given file path or HTTP(S) URL targets a looping animation extension (.gif / .gifv).
    /// </summary>
    public static bool IsLoopingAnimation(string? pathOrUri)
    {
        if (string.IsNullOrWhiteSpace(pathOrUri))
        {
            return false;
        }

        string trimmed = pathOrUri.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri) && !uri.IsFile)
        {
            string ext = Path.GetExtension(uri.AbsolutePath);
            return LoopingAnimations.Contains(ext);
        }

        int queryIdx = trimmed.IndexOfAny(['?', '#']);
        string clean = queryIdx >= 0 ? trimmed[..queryIdx] : trimmed;
        return LoopingAnimations.Contains(Path.GetExtension(clean));
    }
}
