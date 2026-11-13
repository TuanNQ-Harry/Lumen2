using System.Text;

namespace Lumen2.Services;

/// <summary>
/// Contract for reading and writing M3U/M3U8 playlists.
/// </summary>
public interface IPlaylistIoService
{
    void SaveM3u(string filePath, IEnumerable<string> filePaths);
    IReadOnlyList<string> LoadM3u(string filePath, bool verifyExists = true);
}

/// <summary>
/// Reads and writes UTF-8 M3U/M3U8 playlist files, resolving relative paths safely.
/// </summary>
public sealed class PlaylistIoService : IPlaylistIoService
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Writes <paramref name="filePaths"/> to an M3U/M3U8 file using UTF-8 encoding.
    /// </summary>
    public void SaveM3u(string filePath, IEnumerable<string> filePaths)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(filePaths);

        string fullPlaylistPath = Path.GetFullPath(filePath);
        var dir = Path.GetDirectoryName(fullPlaylistPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        using var writer = new StreamWriter(fullPlaylistPath, append: false, Utf8NoBom);
        writer.WriteLine("#EXTM3U");
        foreach (var path in filePaths)
        {
            if (!string.IsNullOrWhiteSpace(path))
            {
                writer.WriteLine(path);
            }
        }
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
        var paths = new List<string>();

        using var reader = new StreamReader(fullPlaylistPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        while (reader.ReadLine() is { } rawLine)
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
            {
                continue;
            }

            if (line.StartsWith("file://", StringComparison.OrdinalIgnoreCase) &&
                Uri.TryCreate(line, UriKind.Absolute, out var fileUri) &&
                fileUri.IsFile)
            {
                line = fileUri.LocalPath;
            }
            else if (!Path.IsPathRooted(line) && !string.IsNullOrEmpty(baseDir))
            {
                line = Path.GetFullPath(Path.Combine(baseDir, line));
            }

            if (!verifyExists || File.Exists(line))
            {
                paths.Add(line);
            }
        }

        return paths;
    }
}
