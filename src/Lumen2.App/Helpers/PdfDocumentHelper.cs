using System.IO;
using Lumen2.Services;
using Windows.Data.Pdf;
using Windows.Storage.Streams;
using Windows.UI;

namespace Lumen2.App.Helpers;

/// <summary>
/// Non-locking Windows built-in PDF document loader, metadata reader, and page rasterizer
/// backed by <see cref="PdfDocument"/> without holding open OS file handles.
/// </summary>
public static class PdfDocumentHelper
{
    /// <summary>Default maximum pixel edge when rendering thumbnails or zoom pages.</summary>
    public const uint MaxRenderEdgePixels = 4096;

    /// <summary>
    /// Summary metadata extracted from a PDF file.
    /// </summary>
    /// <param name="PageCount">Total page count in the PDF document.</param>
    /// <param name="FirstPageWidth">Logical DIP width of the first page (at 96 DPI), or <see langword="null"/> if unavailable.</param>
    /// <param name="FirstPageHeight">Logical DIP height of the first page (at 96 DPI), or <see langword="null"/> if unavailable.</param>
    public sealed record PdfMetadataResult(int PageCount, int? FirstPageWidth, int? FirstPageHeight);

    /// <summary>
    /// Holds an open in-memory <see cref="PdfDocument"/> session whose backing file on disk is never locked.
    /// </summary>
    public sealed class LoadedPdfSession : IDisposable
    {
        private readonly MemoryStream _backingMemory;
        private readonly IRandomAccessStream _randomAccessStream;
        private readonly SemaphoreSlim _renderGate = new(1, 1);
        private int _disposed;

        internal LoadedPdfSession(PdfDocument document, MemoryStream backingMemory, IRandomAccessStream randomAccessStream)
        {
            Document = document;
            _backingMemory = backingMemory;
            _randomAccessStream = randomAccessStream;
        }

        /// <summary>Loaded WinRT PDF document.</summary>
        public PdfDocument Document { get; }

        /// <summary>Total number of pages in the loaded PDF.</summary>
        public int PageCount => (int)Document.PageCount;

        /// <summary>Gets the logical DIP dimensions (96 DPI) of a page safely under the render lock.</summary>
        public (double Width, double Height)? TryGetPageSizeDip(uint pageIndex)
        {
            if (Volatile.Read(ref _disposed) != 0 || pageIndex >= Document.PageCount)
            {
                return null;
            }

            _renderGate.Wait();
            try
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return null;
                }

                using PdfPage page = Document.GetPage(pageIndex);
                return (Math.Max(1.0, page.Size.Width), Math.Max(1.0, page.Size.Height));
            }
            finally
            {
                _renderGate.Release();
            }
        }

        /// <summary>Renders a page sequentially under the session gate so UI renders and thumbnail tasks never race.</summary>
        public async Task<byte[]?> RenderPageToPngBytesAsync(
            uint pageIndex,
            uint targetWidth = 0,
            uint targetHeight = 0,
            CancellationToken ct = default)
        {
            if (Volatile.Read(ref _disposed) != 0 || pageIndex >= Document.PageCount)
            {
                return null;
            }

            await _renderGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested)
                {
                    return null;
                }

                return await PdfDocumentHelper
                    .RenderPageToPngBytesAsync(Document, pageIndex, targetWidth, targetHeight, ct)
                    .ConfigureAwait(false);
            }
            finally
            {
                _renderGate.Release();
            }
        }

        /// <inheritdoc />
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _renderGate.Wait();
            try
            {
                _randomAccessStream.Dispose();
                _backingMemory.Dispose();
            }
            finally
            {
                _renderGate.Release();
                _renderGate.Dispose();
            }
        }
    }

    /// <summary>
    /// Loads a PDF document completely into memory so Windows Explorer / Lumen2 file moves never hit file locks.
    /// </summary>
    public static async Task<LoadedPdfSession?> LoadSessionAsync(
        string filePath,
        string? password = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return null;
        }

        MemoryStream? memory = null;
        IRandomAccessStream? ras = null;
        try
        {
            byte[] bytes = await ReadAllBytesSharedAsync(filePath, ct).ConfigureAwait(false);
            if (bytes.Length < 5)
            {
                return null;
            }

            memory = new MemoryStream(bytes, writable: false);
            ras = memory.AsRandomAccessStream();

            PdfDocument doc = string.IsNullOrEmpty(password)
                ? await PdfDocument.LoadFromStreamAsync(ras).AsTask(ct).ConfigureAwait(false)
                : await PdfDocument.LoadFromStreamAsync(ras, password).AsTask(ct).ConfigureAwait(false);

            var session = new LoadedPdfSession(doc, memory, ras);
            memory = null;
            ras = null;
            return session;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            ras?.Dispose();
            memory?.Dispose();
        }
    }

    /// <summary>
    /// Extracts page count and page 1 dimensions from a PDF without loading the entire file into a byte array.
    /// Opens with <see cref="FileShare.ReadWrite"/> | <see cref="FileShare.Delete"/> and disposes immediately.
    /// </summary>
    public static Task<PdfMetadataResult?> TryReadMetadataAsync(string filePath, CancellationToken ct = default) =>
        WithSharedDocumentAsync(filePath, (doc, _) =>
        {
            if (doc.PageCount == 0)
            {
                return Task.FromResult<PdfMetadataResult?>(null);
            }

            using PdfPage firstPage = doc.GetPage(0);
            int width = Math.Max(1, (int)Math.Round(firstPage.Size.Width));
            int height = Math.Max(1, (int)Math.Round(firstPage.Size.Height));
            return Task.FromResult<PdfMetadataResult?>(new PdfMetadataResult((int)doc.PageCount, width, height));
        }, ct);

    private static async Task<T?> WithSharedDocumentAsync<T>(
        string filePath,
        Func<PdfDocument, CancellationToken, Task<T?>> action,
        CancellationToken ct) where T : class
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return null;
        }

        try
        {
            await using var fs = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 16 * 1024,
                FileOptions.Asynchronous | FileOptions.RandomAccess);

            using IRandomAccessStream ras = fs.AsRandomAccessStream();
            PdfDocument doc = await PdfDocument.LoadFromStreamAsync(ras).AsTask(ct).ConfigureAwait(false);
            return await action(doc, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Probes a PDF file into a <see cref="MediaProbeResult"/> suitable for <see cref="MediaProbeService"/>.
    /// </summary>
    public static async Task<MediaProbeResult?> TryProbePdfAsync(string filePath, CancellationToken ct = default)
    {
        PdfMetadataResult? meta = await TryReadMetadataAsync(filePath, ct).ConfigureAwait(false);
        return meta is not null
            ? new MediaProbeResult(null, meta.FirstPageWidth, meta.FirstPageHeight)
            : null;
    }

    /// <summary>
    /// Renders a single PDF page to encoded PNG bytes sized around <paramref name="targetWidth"/> pixels (aspect-preserved).
    /// </summary>
    public static async Task<byte[]?> RenderPageToPngBytesAsync(
        PdfDocument document,
        uint pageIndex,
        uint targetWidth = 0,
        uint targetHeight = 0,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (pageIndex >= document.PageCount)
        {
            return null;
        }

        using PdfPage page = document.GetPage(pageIndex);
        double pageW = Math.Max(1.0, page.Size.Width);
        double pageH = Math.Max(1.0, page.Size.Height);

        uint destW;
        uint destH;
        if (targetWidth > 0 && targetHeight == 0)
        {
            destW = Math.Clamp(targetWidth, 16, MaxRenderEdgePixels);
            destH = (uint)Math.Clamp(Math.Round(destW * (pageH / pageW)), 16, MaxRenderEdgePixels);
        }
        else if (targetHeight > 0 && targetWidth == 0)
        {
            destH = Math.Clamp(targetHeight, 16, MaxRenderEdgePixels);
            destW = (uint)Math.Clamp(Math.Round(destH * (pageW / pageH)), 16, MaxRenderEdgePixels);
        }
        else if (targetWidth > 0 && targetHeight > 0)
        {
            destW = Math.Clamp(targetWidth, 16, MaxRenderEdgePixels);
            destH = Math.Clamp(targetHeight, 16, MaxRenderEdgePixels);
        }
        else
        {
            destW = (uint)Math.Clamp(Math.Round(pageW * 1.5), 16, MaxRenderEdgePixels);
            destH = (uint)Math.Clamp(Math.Round(pageH * 1.5), 16, MaxRenderEdgePixels);
        }

        var options = new PdfPageRenderOptions
        {
            DestinationWidth = destW,
            DestinationHeight = destH,
            BackgroundColor = Color.FromArgb(255, 255, 255, 255),
            IsIgnoringHighContrast = true
        };

        using var outputStream = new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(outputStream, options).AsTask(ct).ConfigureAwait(false);
        await outputStream.FlushAsync().AsTask(ct).ConfigureAwait(false);

        if (outputStream.Size == 0)
        {
            return null;
        }

        outputStream.Seek(0);
        using Stream managedStream = outputStream.AsStreamForRead();
        using var copy = new MemoryStream((int)outputStream.Size);
        await managedStream.CopyToAsync(copy, ct).ConfigureAwait(false);
        return copy.ToArray();
    }

    /// <summary>
    /// Convenience method rendering a single page directly from a PDF file path without reading the whole file into memory or retaining file locks.
    /// </summary>
    public static Task<byte[]?> RenderFilePageToPngBytesAsync(
        string filePath,
        uint pageIndex = 0,
        uint targetWidth = 240,
        CancellationToken ct = default) =>
        WithSharedDocumentAsync(
            filePath,
            (doc, token) => RenderPageToPngBytesAsync(doc, pageIndex, targetWidth, 0, token),
            ct);

    private static async Task<byte[]> ReadAllBytesSharedAsync(string filePath, CancellationToken ct)
    {
        await using var fs = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        long length = fs.Length;
        using var ms = length > 0 && length <= int.MaxValue ? new MemoryStream((int)length) : new MemoryStream();
        await fs.CopyToAsync(ms, ct).ConfigureAwait(false);
        return ms.ToArray();
    }
}
