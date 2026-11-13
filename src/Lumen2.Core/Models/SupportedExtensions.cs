using System.Collections.Frozen;

namespace Lumen2.Core.Models;

/// <summary>
/// Single source of truth for all supported media file extensions.
/// Animated .gif files are categorized under Video so libmpv plays them in an infinite loop.
/// </summary>
public static class SupportedExtensions
{
    /// <summary>Supported video container/stream extensions (includes .gif).</summary>
    public static readonly IReadOnlySet<string> Video = new[]
    {
        ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".flv", ".webm", ".m4v",
        ".mpg", ".mpeg", ".m2ts", ".ts", ".gif"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Supported still image extensions.</summary>
    public static readonly IReadOnlySet<string> Image = new[]
    {
        ".jpg", ".jpeg", ".png", ".bmp", ".webp", ".tif", ".tiff", ".heic"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Supported audio extensions.</summary>
    public static readonly IReadOnlySet<string> Audio = new[]
    {
        ".mp3", ".flac", ".wav", ".m4a", ".ogg", ".aac"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>All supported media extensions across video, image, and audio.</summary>
    public static readonly IReadOnlySet<string> All = Video
        .Concat(Image)
        .Concat(Audio)
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Builds a WPF/Win32 file dialog filter string covering all supported formats.
    /// </summary>
    public static string FileDialogFilter { get; } =
        "Media and Images|" +
        string.Join(";", All.OrderBy(e => e, StringComparer.OrdinalIgnoreCase).Select(e => $"*{e}")) +
        "|All files|*.*";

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
        return MediaType.Unknown;
    }
}
