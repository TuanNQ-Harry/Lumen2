using System.Buffers.Binary;
using System.Diagnostics;
using System.Buffers;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Text.Json;
using Lumen2.Core.Models;

namespace Lumen2.Services;

/// <summary>
/// Result of probing duration and visual dimensions for a media file.
/// </summary>
public sealed record MediaProbeResult(double? Duration, int? PixelWidth, int? PixelHeight);

/// <summary>
/// On-demand media metadata prober.
/// Reads common still-image dimensions (PNG, JPEG, GIF, BMP, WebP) directly via pure-C# binary headers
/// without WPF or spawning <c>ffprobe</c>, falling back to <c>ffprobe</c> only when explicitly requested for videos/audio/unsupported formats.
/// </summary>
public sealed partial class MediaProbeService : IDisposable
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(10);
    [GeneratedRegex(@"/MediaBox\s*\[\s*(-?\d+(?:\.\d+)?)\s+(-?\d+(?:\.\d+)?)\s+(-?\d+(?:\.\d+)?)\s+(-?\d+(?:\.\d+)?)\s*\]", RegexOptions.CultureInvariant)]
    private static partial Regex MediaBoxRegex();

    private readonly SemaphoreSlim _semaphore = new(4, 4);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly MediaLibraryStore? _store;
    private readonly Lazy<string?> _ffprobePath;
    private readonly Func<string, CancellationToken, Task<MediaProbeResult?>>? _documentProber;
    private volatile bool _disposed;
    private int _disposeStarted;

    /// <summary>
    /// Initializes a new <see cref="MediaProbeService"/> with optional persistent store, <c>ffprobe</c> override,
    /// and document prober delegate (e.g., backed by <c>Windows.Data.Pdf</c>).
    /// </summary>
    public MediaProbeService(
        MediaLibraryStore? store = null,
        string? ffprobePath = null,
        Func<string, CancellationToken, Task<MediaProbeResult?>>? documentProber = null)
    {
        _store = store;
        _ffprobePath = string.IsNullOrWhiteSpace(ffprobePath)
            ? new Lazy<string?>(() => ExecutableLocator.FindExecutable("ffprobe.exe") ?? "ffprobe")
            : new Lazy<string?>(() => ffprobePath);
        _documentProber = documentProber;
    }

    /// <summary>
    /// Builds <c>ffprobe</c> CLI arguments safely for <see cref="ProcessStartInfo.ArgumentList"/>.
    /// </summary>
    public static IReadOnlyList<string> BuildFfprobeArguments(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        return
        [
            "-v",
            "error",
            "-select_streams",
            "v:0",
            "-show_entries",
            "stream=width,height:format=duration",
            "-of",
            "json",
            filePath
        ];
    }

    /// <summary>
    /// Explicitly probes a single file on demand, checking the store cache (if configured),
    /// reading binary headers for common image formats, or invoking <c>ffprobe</c>.
    /// </summary>
    public Task<MediaProbeResult> ProbeFileAsync(string filePath, CancellationToken ct = default) =>
        ProbeFileCoreAsync(filePath, ct, persistToStore: true);

    private async Task<MediaProbeResult> ProbeFileCoreAsync(string filePath, CancellationToken ct, bool persistToStore)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return new MediaProbeResult(null, null, null);
        }

        long fileSize;
        long lastModifiedTicks;
        try
        {
            var info = new FileInfo(filePath);
            fileSize = info.Length;
            lastModifiedTicks = info.LastWriteTimeUtc.Ticks;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new MediaProbeResult(null, null, null);
        }

        string extension = Path.GetExtension(filePath);
        MediaType mediaType = SupportedExtensions.GetMediaType(filePath);

        using var linkedCts = CreateLinkedTokenSource(ct);
        CancellationToken effectiveCt = linkedCts.Token;

        try
        {
            if (SupportedExtensions.Document.Contains(extension) || mediaType == MediaType.Document)
            {
                var pdfResult = await Task.Run(() => TryReadPdfHeaderDimensions(filePath), effectiveCt)
                    .ConfigureAwait(false);

                if ((pdfResult.PixelWidth is not > 0 || pdfResult.PixelHeight is not > 0) && _documentProber is not null)
                {
                    pdfResult = await _documentProber(filePath, effectiveCt).ConfigureAwait(false)
                        ?? new MediaProbeResult(null, null, null);
                }

                if (pdfResult.PixelWidth.HasValue && pdfResult.PixelHeight.HasValue)
                {
                    if (persistToStore)
                    {
                        await SaveToStoreAsync(filePath, fileSize, lastModifiedTicks, mediaType, pdfResult, effectiveCt).ConfigureAwait(false);
                    }
                }

                return pdfResult;
            }

            if (SupportedExtensions.Image.Contains(extension))
            {
                var headerResult = await Task.Run(() => TryReadImageHeaderDimensions(filePath), effectiveCt)
                    .ConfigureAwait(false);
                if (headerResult.PixelWidth is > 0 && headerResult.PixelHeight is > 0)
                {
                    if (persistToStore)
                    {
                        await SaveToStoreAsync(filePath, fileSize, lastModifiedTicks, mediaType, headerResult, effectiveCt).ConfigureAwait(false);
                    }
                    return headerResult;
                }
            }

            bool acquired = false;
            try
            {
                await _semaphore.WaitAsync(effectiveCt).ConfigureAwait(false);
                acquired = true;
                ObjectDisposedException.ThrowIf(_disposed, this);

                MediaEntryRecord? cached = null;
                if (_store is not null)
                {
                    cached = await _store.GetEntryAsync(filePath, effectiveCt).ConfigureAwait(false);
                    if (IsCacheComplete(extension, cached, fileSize, lastModifiedTicks))
                    {
                        return new MediaProbeResult(cached!.Duration, cached.PixelWidth, cached.PixelHeight);
                    }
                }

                MediaProbeResult probed;
                if (string.Equals(extension, ".gifv", StringComparison.OrdinalIgnoreCase))
                {
                    var resolution = GifvSourceResolver.ResolveLocalFile(filePath);
                    probed = resolution.IsHtmlWrapper
                        ? (File.Exists(resolution.PlayableSource)
                            ? await RunFfprobeAsync(resolution.PlayableSource, effectiveCt).ConfigureAwait(false)
                            : new MediaProbeResult(null, null, null))
                        : await RunFfprobeAsync(filePath, effectiveCt).ConfigureAwait(false);
                }
                else
                {
                    probed = await RunFfprobeAsync(filePath, effectiveCt).ConfigureAwait(false);
                }

                if (string.Equals(extension, ".gif", StringComparison.OrdinalIgnoreCase) &&
                    (!probed.PixelWidth.HasValue || !probed.PixelHeight.HasValue))
                {
                    var gifHeader = TryReadImageHeaderDimensions(filePath);
                    probed = new MediaProbeResult(
                        probed.Duration,
                        probed.PixelWidth ?? gifHeader.PixelWidth,
                        probed.PixelHeight ?? gifHeader.PixelHeight);
                }

                var merged = cached is not null &&
                             cached.FileSize == fileSize &&
                             cached.LastModifiedUtcTicks == lastModifiedTicks
                    ? new MediaProbeResult(
                        probed.Duration ?? cached.Duration,
                        probed.PixelWidth ?? cached.PixelWidth,
                        probed.PixelHeight ?? cached.PixelHeight)
                    : probed;

                if (merged.Duration.HasValue || merged.PixelWidth.HasValue || merged.PixelHeight.HasValue)
                {
                    if (persistToStore)
                    {
                        await SaveToStoreAsync(filePath, fileSize, lastModifiedTicks, mediaType, merged, effectiveCt).ConfigureAwait(false);
                    }
                }

                return merged;
            }
            finally
            {
                if (acquired)
                {
                    SafeReleaseSemaphore();
                }
            }
        }
        catch (OperationCanceledException) when (_disposed && !ct.IsCancellationRequested)
        {
            throw new ObjectDisposedException(nameof(MediaProbeService));
        }
        catch (ObjectDisposedException)
        {
            throw new ObjectDisposedException(nameof(MediaProbeService));
        }
    }

    /// <summary>
    /// Explicitly probes unprobed <see cref="PlaylistItem"/> entries on demand with bounded parallelism.
    /// </summary>
    public async Task ProbeBatchAsync(IEnumerable<PlaylistItem> items, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        ObjectDisposedException.ThrowIf(_disposed, this);

        using var linkedCts = CreateLinkedTokenSource(ct);
        var pendingWrites = new System.Collections.Concurrent.ConcurrentBag<MediaEntryUpsert>();
        try
        {
            await Parallel.ForEachAsync(
                items.Where(NeedsMetadata),
                new ParallelOptions
                {
                    CancellationToken = linkedCts.Token,
                    MaxDegreeOfParallelism = 4
                },
                async (item, token) =>
                {
                    MediaProbeResult metadata;
                    try
                    {
                        metadata = await ProbeFileCoreAsync(item.FilePath, token, persistToStore: false).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (ObjectDisposedException) when (_disposed)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[MediaProbeService] Probe failed for {item.FilePath}: {ex.Message}");
                        return;
                    }

                    if (!item.IsImage && metadata.Duration.HasValue)
                    {
                        item.Duration = metadata.Duration.Value;
                    }

                    if (metadata.PixelWidth is > 0 && metadata.PixelHeight is > 0)
                    {
                        item.PixelWidth = metadata.PixelWidth;
                        item.PixelHeight = metadata.PixelHeight;
                    }

                    if (_store is not null && (metadata.Duration.HasValue || metadata.PixelWidth.HasValue || metadata.PixelHeight.HasValue))
                    {
                        try
                        {
                            var info = new FileInfo(item.FilePath);
                            if (info.Exists)
                            {
                                pendingWrites.Add(new MediaEntryUpsert(
                                    item.FilePath, info.Length, info.LastWriteTimeUtc.Ticks,
                                    SupportedExtensions.GetMediaType(item.FilePath), metadata.Duration,
                                    metadata.PixelWidth, metadata.PixelHeight));
                            }
                        }
                        catch (IOException) { }
                    }
                }).ConfigureAwait(false);

            if (_store is not null && !pendingWrites.IsEmpty)
            {
                await _store.UpsertBatchAsync(pendingWrites, linkedCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_disposed && !ct.IsCancellationRequested)
        {
            throw new ObjectDisposedException(nameof(MediaProbeService));
        }
    }

    /// <summary>
    /// Reads image dimensions for PNG, JPEG, GIF, BMP, or WebP from disk without spawning <c>ffprobe</c> or using WPF.
    /// </summary>
    public static MediaProbeResult TryReadImageHeaderDimensions(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return new MediaProbeResult(null, null, null);
        }

        try
        {
            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                FileOptions.SequentialScan);

            return TryReadImageHeaderDimensions(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new MediaProbeResult(null, null, null);
        }
    }

    /// <summary>
    /// Checks whether a file is an animated WebP container (RIFF WEBP with VP8X animation flag or ANIM chunk).
    /// </summary>
    public static bool IsAnimatedWebP(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return false;
        }

        try
        {
            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                FileOptions.SequentialScan);

            return IsAnimatedWebP(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Checks whether a stream starts with an animated WebP header (<c>VP8X</c> animation bit or <c>ANIM</c> chunk).
    /// </summary>
    public static bool IsAnimatedWebP(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);

        Span<byte> buf = stackalloc byte[64];
        int read = ReadUpTo(stream, buf);
        if (read < 16)
        {
            return false;
        }

        ReadOnlySpan<byte> span = buf[..read];
        if (!IsRiffWebPHeader(span))
        {
            return false;
        }

        if (span.Length >= 21 &&
            span[12] == (byte)'V' && span[13] == (byte)'P' && span[14] == (byte)'8' && span[15] == (byte)'X' &&
            (span[20] & 0x02) != 0)
        {
            return true;
        }

        // Fallback scan for an ANIM chunk within the first header window.
        for (int i = 12; i <= span.Length - 4; i++)
        {
            if (span[i] == (byte)'A' && span[i + 1] == (byte)'N' && span[i + 2] == (byte)'I' && span[i + 3] == (byte)'M')
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns true when the file signature matches RIFF/WEBP regardless of filename extension.
    /// </summary>
    public static bool LooksLikeWebP(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return false;
        }

        try
        {
            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 128,
                FileOptions.SequentialScan);

            Span<byte> header = stackalloc byte[16];
            int read = ReadUpTo(stream, header);
            return read >= 12 && IsRiffWebPHeader(header[..read]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsRiffWebPHeader(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 12 &&
        bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F' &&
        bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P';

    /// <summary>
    /// Reads approximate logical DIP dimensions from an uncompressed PDF's first <c>/MediaBox</c>
    /// without external dependencies or spawning processes.
    /// </summary>
    public static MediaProbeResult TryReadPdfHeaderDimensions(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return new MediaProbeResult(null, null, null);
        }

        try
        {
            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                FileOptions.SequentialScan);

            byte[] buf = ArrayPool<byte>.Shared.Rent((int)Math.Min(128 * 1024, Math.Max(1, stream.Length)));
            try
            {
                int read = ReadUpTo(stream, buf);
                if (read < 8 || !System.Text.Encoding.ASCII.GetString(buf, 0, Math.Min(read, 16)).Contains("%PDF-", StringComparison.Ordinal))
                {
                    return new MediaProbeResult(null, null, null);
                }

                string text = System.Text.Encoding.Latin1.GetString(buf, 0, read);
                var match = MediaBoxRegex().Match(text);

            // Rebuilt/appended PDFs often place the /Pages /MediaBox near EOF instead of the start.
            if (!match.Success && stream.CanSeek && stream.Length > buf.Length)
            {
                int tailSize = (int)Math.Min(128 * 1024, stream.Length);
                stream.Seek(-tailSize, SeekOrigin.End);
                int tailRead = ReadUpTo(stream, buf.AsSpan(0, tailSize));
                if (tailRead > 0)
                {
                    string tailText = System.Text.Encoding.Latin1.GetString(buf, 0, tailRead);
                    match = MediaBoxRegex().Match(tailText);
                }
            }

            if (!match.Success)
            {
                return new MediaProbeResult(null, null, null);
            }

            if (double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double x0) &&
                double.TryParse(match.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double y0) &&
                double.TryParse(match.Groups[3].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double x1) &&
                double.TryParse(match.Groups[4].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double y1))
            {
                // Convert PDF points (1/72 in) to 96 DPI logical pixels (x 96/72 = 4/3) to match Windows.Data.Pdf sizing.
                int w = Math.Max(1, (int)Math.Round(Math.Abs(x1 - x0) * (96.0 / 72.0)));
                int h = Math.Max(1, (int)Math.Round(Math.Abs(y1 - y0) * (96.0 / 72.0)));
                if (w > 0 && h > 0)
                {
                    return new MediaProbeResult(null, w, h);
                }
            }

                return new MediaProbeResult(null, null, null);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new MediaProbeResult(null, null, null);
        }
    }

    /// <summary>
    /// Reads image dimensions from an open stream containing PNG, JPEG, GIF, BMP, or WebP bytes.
    /// Fails closed (returns null dimensions) on unsupported, invalid, or truncated inputs.
    /// </summary>
    public static MediaProbeResult TryReadImageHeaderDimensions(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);

        Span<byte> header = stackalloc byte[30];
        int read = ReadUpTo(stream, header);
        if (read < 2)
        {
            return new MediaProbeResult(null, null, null);
        }

        ReadOnlySpan<byte> prefix = header[..read];

        if (TryParsePng(prefix, out int width, out int height) ||
            TryParseGif(prefix, out width, out height) ||
            TryParseBmp(prefix, out width, out height) ||
            TryParseWebP(prefix, out width, out height))
        {
            return new MediaProbeResult(null, width, height);
        }

        if (prefix.Length >= 2 && prefix[0] == 0xFF && prefix[1] == 0xD8)
        {
            return TryParseJpegFromRemainder(prefix[2..], stream);
        }

        return new MediaProbeResult(null, null, null);
    }

    /// <summary>
    /// Parses <c>ffprobe -of json</c> stdout into a <see cref="MediaProbeResult"/>.
    /// </summary>
    public static MediaProbeResult ParseProbeOutput(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new MediaProbeResult(null, null, null);
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            int? width = null;
            int? height = null;
            if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
            {
                foreach (var stream in streams.EnumerateArray())
                {
                    if (stream.TryGetProperty("codec_type", out var codecType) &&
                        string.Equals(codecType.GetString(), "audio", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (stream.TryGetProperty("disposition", out var disposition) &&
                        disposition.TryGetProperty("attached_pic", out var attachedPic) &&
                        attachedPic.ValueKind == JsonValueKind.Number && attachedPic.GetInt32() != 0)
                    {
                        continue;
                    }

                    width = ReadPositiveInt(stream, "width");
                    height = ReadPositiveInt(stream, "height");
                    if (width.HasValue && height.HasValue)
                    {
                        break;
                    }
                }
            }

            double? duration = null;
            if (root.TryGetProperty("format", out var format) &&
                format.TryGetProperty("duration", out var durationElement))
            {
                duration = ReadNonNegativeDouble(durationElement);
            }

            return new MediaProbeResult(duration, width, height);
        }
        catch (JsonException)
        {
            return new MediaProbeResult(null, null, null);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
        {
            return;
        }

        _disposed = true;
        try { _disposeCts.Cancel(); } catch (ObjectDisposedException) { }
        _disposeCts.Dispose();
        _semaphore.Dispose();
    }

    private CancellationTokenSource CreateLinkedTokenSource(CancellationToken ct)
    {
        try
        {
            return CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        }
        catch (ObjectDisposedException)
        {
            throw new ObjectDisposedException(nameof(MediaProbeService));
        }
    }

    private void SafeReleaseSemaphore()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            _semaphore.Release();
        }
        catch (ObjectDisposedException)
        {
            // Disposal won a concurrent race while an active task was unwinding.
        }
    }

    private async Task SaveToStoreAsync(
        string filePath,
        long fileSize,
        long lastModifiedTicks,
        MediaType mediaType,
        MediaProbeResult result,
        CancellationToken ct)
    {
        if (_store is null)
        {
            return;
        }

        await _store.UpsertMetadataAsync(
            filePath,
            fileSize,
            lastModifiedTicks,
            mediaType,
            result.Duration,
            result.PixelWidth,
            result.PixelHeight,
            ct).ConfigureAwait(false);
    }

    private async Task<MediaProbeResult> RunFfprobeAsync(string filePath, CancellationToken ct)
    {
        string? ffprobe = _ffprobePath.Value;
        if (string.IsNullOrWhiteSpace(ffprobe))
        {
            return new MediaProbeResult(null, null, null);
        }

        var psi = new ProcessStartInfo
        {
            FileName = ffprobe,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var arg in BuildFfprobeArguments(filePath))
        {
            psi.ArgumentList.Add(arg);
        }

        try
        {
            using var process = Process.Start(psi);
            if (process is null)
            {
                return new MediaProbeResult(null, null, null);
            }

            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            Task<string> stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(ProbeTimeout);

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
                try { await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
                try { _ = await stdoutTask.ConfigureAwait(false); } catch { }
                try { _ = await stderrTask.ConfigureAwait(false); } catch { }

                if (ct.IsCancellationRequested)
                {
                    throw;
                }

                return new MediaProbeResult(null, null, null);
            }

            string output = await stdoutTask.ConfigureAwait(false);
            _ = await stderrTask.ConfigureAwait(false);

            return process.ExitCode == 0
                ? ParseProbeOutput(output)
                : new MediaProbeResult(null, null, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return new MediaProbeResult(null, null, null);
        }
    }

    private static bool NeedsMetadata(PlaylistItem item)
    {
        bool needsDimensions = (item.IsImage || item.IsVideo || item.IsDocument) && !item.ResolutionPixelCount.HasValue;
        bool needsDuration = !item.IsImage && !item.IsDocument && item.Duration is null;
        return needsDimensions || needsDuration;
    }

    private static bool IsCacheComplete(
        string extension,
        MediaEntryRecord? cached,
        long fileSize,
        long lastModifiedTicks)
    {
        if (cached is null ||
            cached.FileSize != fileSize ||
            cached.LastModifiedUtcTicks != lastModifiedTicks)
        {
            return false;
        }

        bool isImageOrDoc = SupportedExtensions.Image.Contains(extension) || SupportedExtensions.Document.Contains(extension);
        bool isVisual = isImageOrDoc || SupportedExtensions.Video.Contains(extension);
        bool hasDimensions = cached.PixelWidth is > 0 && cached.PixelHeight is > 0;
        if (string.Equals(extension, ".gif", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return !isVisual || (hasDimensions && (isImageOrDoc || cached.Duration.HasValue));
    }

    private static bool TryParsePng(ReadOnlySpan<byte> bytes, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (bytes.Length < 24)
        {
            return false;
        }

        // PNG signature: 89 50 4E 47 0D 0A 1A 0A, followed by IHDR chunk at offset 12.
        if (bytes[0] != 0x89 || bytes[1] != 0x50 || bytes[2] != 0x4E || bytes[3] != 0x47 ||
            bytes[4] != 0x0D || bytes[5] != 0x0A || bytes[6] != 0x1A || bytes[7] != 0x0A ||
            bytes[12] != (byte)'I' || bytes[13] != (byte)'H' || bytes[14] != (byte)'D' || bytes[15] != (byte)'R')
        {
            return false;
        }

        width = BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(16, 4));
        height = BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(20, 4));
        return width > 0 && height > 0;
    }

    private static bool TryParseGif(ReadOnlySpan<byte> bytes, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (bytes.Length < 10)
        {
            return false;
        }

        if (bytes[0] != (byte)'G' || bytes[1] != (byte)'I' || bytes[2] != (byte)'F' ||
            bytes[3] != (byte)'8' || (bytes[4] != (byte)'7' && bytes[4] != (byte)'9') || bytes[5] != (byte)'a')
        {
            return false;
        }

        width = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(6, 2));
        height = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(8, 2));
        return width > 0 && height > 0;
    }

    private static bool TryParseBmp(ReadOnlySpan<byte> bytes, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (bytes.Length < 22 || bytes[0] != (byte)'B' || bytes[1] != (byte)'M')
        {
            return false;
        }

        uint dibSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(14, 4));
        if (dibSize == 12)
        {
            width = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(18, 2));
            height = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(20, 2));
            return width > 0 && height > 0;
        }

        if (dibSize >= 40 && bytes.Length >= 26)
        {
            width = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(18, 4));
            int rawHeight = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(22, 4));
            if (rawHeight == int.MinValue)
            {
                return false;
            }

            height = Math.Abs(rawHeight);
            return width > 0 && height > 0;
        }

        return false;
    }

    private static bool TryParseWebP(ReadOnlySpan<byte> bytes, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (bytes.Length < 25)
        {
            return false;
        }

        if (bytes[0] != (byte)'R' || bytes[1] != (byte)'I' || bytes[2] != (byte)'F' || bytes[3] != (byte)'F' ||
            bytes[8] != (byte)'W' || bytes[9] != (byte)'E' || bytes[10] != (byte)'B' || bytes[11] != (byte)'P')
        {
            return false;
        }

        // Lossy VP8
        if (bytes[12] == (byte)'V' && bytes[13] == (byte)'P' && bytes[14] == (byte)'8' && bytes[15] == (byte)' ')
        {
            if (bytes.Length < 30 || bytes[23] != 0x9D || bytes[24] != 0x01 || bytes[25] != 0x2A)
            {
                return false;
            }

            width = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(26, 2)) & 0x3FFF;
            height = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(28, 2)) & 0x3FFF;
            return width > 0 && height > 0;
        }

        // Lossless VP8L
        if (bytes[12] == (byte)'V' && bytes[13] == (byte)'P' && bytes[14] == (byte)'8' && bytes[15] == (byte)'L')
        {
            if (bytes[20] != 0x2F)
            {
                return false;
            }

            uint bits = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(21, 4));
            width = (int)(bits & 0x3FFF) + 1;
            height = (int)((bits >> 14) & 0x3FFF) + 1;
            return width > 0 && height > 0;
        }

        // Extended VP8X
        if (bytes[12] == (byte)'V' && bytes[13] == (byte)'P' && bytes[14] == (byte)'8' && bytes[15] == (byte)'X')
        {
            if (bytes.Length < 30)
            {
                return false;
            }

            width = (bytes[24] | (bytes[25] << 8) | (bytes[26] << 16)) + 1;
            height = (bytes[27] | (bytes[28] << 8) | (bytes[29] << 16)) + 1;
            return width > 0 && height > 0;
        }

        return false;
    }

    private static MediaProbeResult TryParseJpegFromRemainder(ReadOnlySpan<byte> preRead, Stream stream)
    {
        var reader = new JpegBufferedReader(preRead, stream);
        Span<byte> lengthBytes = stackalloc byte[2];
        Span<byte> sofPayload = stackalloc byte[5];

        while (true)
        {
            int first = reader.ReadByte();
            if (first != 0xFF)
            {
                return new MediaProbeResult(null, null, null);
            }

            int marker;
            do
            {
                marker = reader.ReadByte();
                if (marker < 0)
                {
                    return new MediaProbeResult(null, null, null);
                }
            }
            while (marker == 0xFF);

            // Standalone / restart / EOI / SOS markers
            if (marker == 0x00 || marker == 0x01 || marker == 0xD8 || (marker >= 0xD0 && marker <= 0xD7))
            {
                continue;
            }

            if (marker == 0xD9 || marker == 0xDA)
            {
                return new MediaProbeResult(null, null, null);
            }

            if (!reader.ReadExact(lengthBytes))
            {
                return new MediaProbeResult(null, null, null);
            }

            int segmentLength = BinaryPrimitives.ReadUInt16BigEndian(lengthBytes);
            if (segmentLength < 2)
            {
                return new MediaProbeResult(null, null, null);
            }

            bool isSof = marker >= 0xC0 && marker <= 0xCF &&
                         marker != 0xC4 && marker != 0xC8 && marker != 0xCC;

            if (isSof)
            {
                if (segmentLength < 7 || !reader.ReadExact(sofPayload))
                {
                    return new MediaProbeResult(null, null, null);
                }

                int height = BinaryPrimitives.ReadUInt16BigEndian(sofPayload.Slice(1, 2));
                int width = BinaryPrimitives.ReadUInt16BigEndian(sofPayload.Slice(3, 2));
                return width > 0 && height > 0
                    ? new MediaProbeResult(null, width, height)
                    : new MediaProbeResult(null, null, null);
            }

            if (!reader.Skip(segmentLength - 2))
            {
                return new MediaProbeResult(null, null, null);
            }
        }
    }

    private static int ReadUpTo(Stream stream, Span<byte> buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int read = stream.Read(buffer[total..]);
            if (read <= 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    private static int? ReadPositiveInt(JsonElement parent, string propertyName)
    {
        if (!parent.TryGetProperty(propertyName, out var element))
        {
            return null;
        }

        int value;
        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out value))
        {
            return value > 0 ? value : null;
        }

        return element.ValueKind == JsonValueKind.String &&
               int.TryParse(element.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value) &&
               value > 0
            ? value
            : null;
    }

    private static double? ReadNonNegativeDouble(JsonElement element)
    {
        double value;
        if (element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out value))
        {
            return double.IsFinite(value) && value >= 0 ? value : null;
        }

        return element.ValueKind == JsonValueKind.String &&
               double.TryParse(element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
               double.IsFinite(value) &&
               value >= 0
            ? value
            : null;
    }

    private ref struct JpegBufferedReader
    {
        private readonly ReadOnlySpan<byte> _prefix;
        private readonly Stream _stream;
        private int _prefixPos;

        public JpegBufferedReader(ReadOnlySpan<byte> prefix, Stream stream)
        {
            _prefix = prefix;
            _stream = stream;
            _prefixPos = 0;
        }

        public int ReadByte()
        {
            if (_prefixPos < _prefix.Length)
            {
                return _prefix[_prefixPos++];
            }

            return _stream.ReadByte();
        }

        public bool ReadExact(scoped Span<byte> destination)
        {
            int copied = 0;
            while (copied < destination.Length && _prefixPos < _prefix.Length)
            {
                destination[copied++] = _prefix[_prefixPos++];
            }

            while (copied < destination.Length)
            {
                int read = _stream.Read(destination[copied..]);
                if (read <= 0)
                {
                    return false;
                }

                copied += read;
            }

            return true;
        }

        public bool Skip(int count)
        {
            if (count <= 0)
            {
                return true;
            }

            int remainingPrefix = _prefix.Length - _prefixPos;
            if (remainingPrefix > 0)
            {
                int consumed = Math.Min(remainingPrefix, count);
                _prefixPos += consumed;
                count -= consumed;
                if (count == 0)
                {
                    return true;
                }
            }

            if (_stream.CanSeek)
            {
                long remainingStream = _stream.Length - _stream.Position;
                if (count > remainingStream)
                {
                    return false;
                }

                _stream.Seek(count, SeekOrigin.Current);
                return true;
            }

            Span<byte> scratch = stackalloc byte[256];
            while (count > 0)
            {
                int toRead = Math.Min(count, scratch.Length);
                int read = _stream.Read(scratch[..toRead]);
                if (read <= 0)
                {
                    return false;
                }

                count -= read;
            }

            return true;
        }
    }
}
