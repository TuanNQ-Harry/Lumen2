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
    private static readonly UTF8Encoding Utf8Replacement = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);
    private static readonly HashSet<string> AllowedStreamSchemes = new(StringComparer.OrdinalIgnoreCase)
    {
        "http", "https", "rtsp", "rtsps", "rtmp", "rtmps", "mms", "mmsh"
    };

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
            if (!string.IsNullOrWhiteSpace(entry.Path) && !ContainsDisallowedControlChars(entry.Path))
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

        if (IsLikelyBinaryFile(fullPlaylistPath))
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
        bool isM3u8 = string.Equals(Path.GetExtension(fullPlaylistPath), ".m3u8", StringComparison.OrdinalIgnoreCase);
        try
        {
            using var reader = new StreamReader(fullPlaylistPath, isM3u8 ? Utf8Replacement : Utf8Strict, detectEncodingFromByteOrderMarks: true, bufferSize: 64 * 1024);
            LoadLines(reader, paths, baseDir, verifyExists);
        }
        catch (DecoderFallbackException)
        {
            if (isM3u8)
            {
                return Array.Empty<string>();
            }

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
            if (string.IsNullOrEmpty(line) || ContainsDisallowedControlChars(line) || line.Contains('\uFFFD') || line.StartsWith('#'))
            {
                continue;
            }

            if ((line.Length < 2 || line[1] != ':') &&
                Uri.TryCreate(line, UriKind.Absolute, out var uri) &&
                !uri.IsFile &&
                !AllowedStreamSchemes.Contains(uri.Scheme))
            {
                continue;
            }

            if ((line.Length < 2 || line[1] != ':') &&
                Uri.TryCreate(line, UriKind.Absolute, out uri) &&
                !uri.IsFile &&
                AllowedStreamSchemes.Contains(uri.Scheme) &&
                uri.IsWellFormedOriginalString())
            {
                paths.Add(line);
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

    private static bool ContainsDisallowedControlChars(string value)
        => value.Any(c => c < 0x20 || c == '\u007F' || c == '\u0085' || c == '\u2028' || c == '\u2029');

    private static bool IsLikelyBinaryFile(string fullPath)
    {
        using var stream = File.OpenRead(fullPath);
        Span<byte> buffer = stackalloc byte[4096];
        int bytesRead = stream.Read(buffer);
        if (bytesRead == 0)
        {
            return false;
        }

        bool hasUtf32Bom = bytesRead >= 4 &&
            ((buffer[0] == 0xFF && buffer[1] == 0xFE && buffer[2] == 0x00 && buffer[3] == 0x00) ||
             (buffer[0] == 0x00 && buffer[1] == 0x00 && buffer[2] == 0xFE && buffer[3] == 0xFF));
        bool hasUtf16Bom = bytesRead >= 2 &&
            ((buffer[0] == 0xFF && buffer[1] == 0xFE) || (buffer[0] == 0xFE && buffer[1] == 0xFF));
        if (hasUtf32Bom || hasUtf16Bom)
        {
            return false;
        }

        int controlCount = 0;
        for (int i = 0; i < bytesRead; i++)
        {
            byte b = buffer[i];
            if (b == 0x00)
            {
                return true;
            }

            if (b < 0x20 && b != (byte)'\r' && b != (byte)'\n' && b != (byte)'\t')
            {
                controlCount++;
            }
        }

        return controlCount * 20 > bytesRead;
    }

}
