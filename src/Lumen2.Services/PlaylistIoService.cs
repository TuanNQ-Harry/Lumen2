using System.Text;
using Lumen2.Core.Models;

namespace Lumen2.Services;

/// <summary>
/// Contract for reading and writing M3U/M3U8 playlists.
/// </summary>
public interface IPlaylistIoService
{
    void SaveM3u(string filePath, IEnumerable<string> filePaths);
    void SaveM3u(string filePath, IEnumerable<PlaylistItem> items);
    IReadOnlyList<string> LoadM3u(string filePath, bool verifyExists = true);
}

/// <summary>
/// Reads and writes UTF-8 M3U/M3U8 playlist files, resolving relative paths safely.
/// </summary>
public sealed class PlaylistIoService : IPlaylistIoService
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly UTF8Encoding Utf8Strict = new(false, true);

    /// <summary>
    /// Writes <paramref name="filePaths"/> to an M3U/M3U8 file using UTF-8 encoding.
    /// </summary>
    public void SaveM3u(string filePath, IEnumerable<string> filePaths)
        => SaveM3uCore(filePath, filePaths.Select(path => (path, (int?)null, (string?)null)));

    public void SaveM3u(string filePath, IEnumerable<PlaylistItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        SaveM3uCore(filePath, items.Select(item =>
            (item.FilePath, item.Duration is > 0 ? (int?)Math.Max(0, (int)Math.Round(item.Duration.Value)) : null, (string?)item.FileName)));
    }

    private static void SaveM3uCore(string filePath, IEnumerable<(string Path, int? Duration, string? Title)> entries)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(entries);

        string fullPlaylistPath = Path.GetFullPath(filePath);
        var dir = Path.GetDirectoryName(fullPlaylistPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tempPath = Path.Combine(dir ?? Path.GetTempPath(), $".{Path.GetFileName(fullPlaylistPath)}.{Guid.NewGuid():N}.tmp");
        using (var writer = new StreamWriter(tempPath, append: false, Utf8NoBom))
        {
        writer.WriteLine("#EXTM3U");
        foreach (var entry in entries)
        {
            if (!string.IsNullOrWhiteSpace(entry.Path))
            {
                if (entry.Duration is { } seconds)
                {
                    writer.WriteLine($"#EXTINF:{seconds},{entry.Title ?? Path.GetFileName(entry.Path)}");
                }
                writer.WriteLine(entry.Path);
            }
        }
        }
        File.Move(tempPath, fullPlaylistPath, overwrite: true);
    }

    /// <summary>
    /// Reads an M3U/M3U8 playlist, skipping comment/metadata lines and resolving relative entries.
    /// </summary>
    public IReadOnlyList<string> LoadM3u(string filePath, bool verifyExists = true)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return Array.Empty<string>();
        }

        string fullPlaylistPath = Path.GetFullPath(filePath);
        if (!File.Exists(fullPlaylistPath))
        {
            return Array.Empty<string>();
        }

        var baseDir = Path.GetDirectoryName(fullPlaylistPath);
        int capacity = 0;
        try
        {
            var length = new FileInfo(fullPlaylistPath).Length;
            capacity = (int)Math.Min(int.MaxValue, Math.Max(16, length / 96));
        }
        catch (IOException) { }
        var paths = new List<string>(capacity);

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        try
        {
            using var reader = new StreamReader(fullPlaylistPath, Utf8Strict, detectEncodingFromByteOrderMarks: true, bufferSize: 64 * 1024);
            LoadLines(reader, paths, baseDir, verifyExists);
        }
        catch (DecoderFallbackException)
        {
            using var reader = new StreamReader(fullPlaylistPath, Encoding.GetEncoding(1252), detectEncodingFromByteOrderMarks: true, bufferSize: 64 * 1024);
            paths.Clear();
            LoadLines(reader, paths, baseDir, verifyExists);
        }
        return paths;
    }

    private static void LoadLines(StreamReader reader, List<string> paths, string? baseDir, bool verifyExists)
    {
        while (reader.ReadLine() is { } rawLine)
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
            {
                continue;
            }

            if ((line.Length < 2 || line[1] != ':') &&
                Uri.TryCreate(line, UriKind.Absolute, out var uri) && !uri.IsFile && !string.IsNullOrEmpty(uri.Scheme))
            {
                if (!verifyExists || uri.IsWellFormedOriginalString())
                {
                    paths.Add(line);
                }

                continue;
            }

            try
            {
                if (line.StartsWith("file://", StringComparison.OrdinalIgnoreCase) &&
                Uri.TryCreate(line, UriKind.Absolute, out var fileUri) &&
                fileUri.IsFile)
                {
                    line = fileUri.LocalPath;
                }
                else if (!Path.IsPathFullyQualified(line) && !string.IsNullOrEmpty(baseDir))
                {
                    line = Path.Combine(baseDir, line);
                }

                line = Path.GetFullPath(line);
                if (!SupportedExtensions.IsSupported(line))
                {
                    continue;
                }

                if (!verifyExists || File.Exists(line))
                {
                    paths.Add(line);
                }
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
            {
                // A malformed entry must not prevent the rest of the playlist from loading.
            }
        }

    }

}
