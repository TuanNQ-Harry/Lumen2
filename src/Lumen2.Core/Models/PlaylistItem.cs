namespace Lumen2.Core.Models;

/// <summary>
/// Represents a single media file in the playlist.
/// </summary>
public sealed class PlaylistItem
{
    public string FilePath { get; }
    public string FileName { get; }
    public string FolderPath { get; }
    public long FileSize { get; }
    public MediaType Type { get; }

    public bool IsVideo => Type == MediaType.Video;
    public bool IsImage => Type == MediaType.Image;
    public bool IsAudio => Type == MediaType.Audio;

    /// <summary>
    /// Duration in seconds, or null if not yet probed.
    /// </summary>
    public double? Duration { get; set; }

    public int? PixelWidth { get; set; }
    public int? PixelHeight { get; set; }

    public long? ResolutionPixelCount =>
        PixelWidth is > 0 && PixelHeight is > 0
            ? (long)PixelWidth.Value * PixelHeight.Value
            : null;

    public PlaylistItem(
        string filePath,
        long fileSize,
        double? duration = null,
        int? pixelWidth = null,
        int? pixelHeight = null)
    {
        ArgumentNullException.ThrowIfNull(filePath);

        FilePath = filePath;
        FileName = Path.GetFileName(filePath);
        FolderPath = Path.GetDirectoryName(filePath) ?? string.Empty;
        FileSize = fileSize;
        Duration = duration;
        PixelWidth = pixelWidth;
        PixelHeight = pixelHeight;
        Type = DetermineMediaType(FilePath);
    }

    private static MediaType DetermineMediaType(string path)
    {
        var ext = Path.GetExtension(path);
        if (SupportedExtensions.Video.Contains(ext)) return MediaType.Video;
        if (SupportedExtensions.Image.Contains(ext)) return MediaType.Image;
        if (SupportedExtensions.Audio.Contains(ext)) return MediaType.Audio;
        return MediaType.Unknown;
    }

    public override string ToString() => FileName;

    public override bool Equals(object? obj) =>
        obj is PlaylistItem other && string.Equals(FilePath, other.FilePath, StringComparison.OrdinalIgnoreCase);

    public override int GetHashCode() =>
        StringComparer.OrdinalIgnoreCase.GetHashCode(FilePath);
}
