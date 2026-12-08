using System.Collections.Concurrent;
using System.IO;
using System.Windows.Media.Imaging;
using Lumen2.App.Helpers;
using Lumen2.Core.Models;
using Lumen2.Services;

namespace Lumen2.App.Services;

/// <summary>Bounded in-memory LRU cache for frozen WPF thumbnail bitmaps.</summary>
public sealed class ImageCacheService : IDisposable
{
    private readonly ThumbnailService _thumbnailService;
    private readonly int _capacity;
    private readonly SemaphoreSlim _loadGate = new(4, 4);
    private readonly object _cacheLock = new();
    private readonly Dictionary<string, LinkedListNode<CacheEntry>> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<CacheEntry> _lruList = new();
    private readonly ConcurrentDictionary<string, Task<BitmapSource?>> _inflight = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    private sealed record CacheEntry(string Key, BitmapSource Bitmap);

    /// <summary>Creates a new image cache backed by <see cref="ThumbnailService"/>.</summary>
    public ImageCacheService(ThumbnailService thumbnailService, int capacity = 256)
    {
        ArgumentNullException.ThrowIfNull(thumbnailService);
        _thumbnailService = thumbnailService;
        _capacity = Math.Max(16, capacity);
    }

    /// <summary>Tries to read an already cached thumbnail without I/O.</summary>
    public bool TryGetCached(string filePath, int decodeWidth, out BitmapSource? bitmap)
    {
        bitmap = null;
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        var key = BuildKey(filePath, decodeWidth);
        lock (_cacheLock)
        {
            if (!_entries.TryGetValue(key, out var node))
            {
                return false;
            }

            _lruList.Remove(node);
            _lruList.AddFirst(node);
            bitmap = node.Value.Bitmap;
            return true;
        }
    }

    /// <summary>Loads or retrieves a cached thumbnail bitmap asynchronously.</summary>
    public Task<BitmapSource?> GetThumbnailBitmapAsync(
        string filePath,
        MediaType mediaType,
        double? durationSeconds = null,
        int decodeWidth = 240,
        CancellationToken ct = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(filePath))
        {
            return Task.FromResult<BitmapSource?>(null);
        }

        var key = BuildKey(filePath, decodeWidth);
        if (TryGetCached(filePath, decodeWidth, out var cached) && cached is not null)
        {
            return Task.FromResult<BitmapSource?>(cached);
        }

        var task = _inflight.GetOrAdd(
            key,
            _ => LoadAndCacheAsync(key, filePath, mediaType, durationSeconds, decodeWidth));

        return ct.CanBeCanceled ? WaitWithCancellationAsync(task, ct) : task;
    }

    /// <summary>Removes cached entries for the specified media file.</summary>
    public void Invalidate(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        lock (_cacheLock)
        {
            var keysToRemove = _entries.Keys
                .Where(k => k.StartsWith(filePath + "|", StringComparison.OrdinalIgnoreCase))
                .ToList();

            foreach (var key in keysToRemove)
            {
                if (_entries.Remove(key, out var node))
                {
                    _lruList.Remove(node);
                }
            }
        }
    }

    /// <summary>Clears all cached bitmaps.</summary>
    public void Clear()
    {
        lock (_cacheLock)
        {
            _entries.Clear();
            _lruList.Clear();
        }
    }

    private async Task<BitmapSource?> LoadAndCacheAsync(
        string key,
        string filePath,
        MediaType mediaType,
        double? durationSeconds,
        int decodeWidth)
    {
        try
        {
            await _loadGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_disposed || !File.Exists(filePath))
                {
                    return null;
                }

                BitmapSource? bitmap = null;
                if (mediaType == MediaType.Document)
                {
                    var pngBytes = await PdfDocumentHelper
                        .RenderFilePageToPngBytesAsync(
                            filePath,
                            pageIndex: 0,
                            targetWidth: (uint)Math.Clamp(decodeWidth > 0 ? decodeWidth : 240, 64, 1024))
                        .ConfigureAwait(false);
                    bitmap = ImageHelper.LoadBitmapFromBytes(pngBytes, decodeWidth);
                }
                else
                {
                    string? sourceImagePath = mediaType switch
                    {
                        MediaType.Image => filePath,
                        MediaType.Video => await _thumbnailService
                            .GetThumbnailAsync(filePath, durationSeconds, CancellationToken.None)
                            .ConfigureAwait(false),
                        _ => null
                    };

                    if (string.IsNullOrWhiteSpace(sourceImagePath))
                    {
                        return null;
                    }

                    bitmap = ImageHelper.LoadBitmap(sourceImagePath, decodeWidth);
                }

                if (bitmap is not null)
                {
                    Put(key, bitmap);
                }

                return bitmap;
            }
            finally
            {
                _loadGate.Release();
            }
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            _inflight.TryRemove(key, out _);
        }
    }

    private static async Task<BitmapSource?> WaitWithCancellationAsync(
        Task<BitmapSource?> sharedTask,
        CancellationToken ct)
    {
        return await sharedTask.WaitAsync(ct).ConfigureAwait(false);
    }

    private void Put(string key, BitmapSource bitmap)
    {
        lock (_cacheLock)
        {
            if (_entries.TryGetValue(key, out var existing))
            {
                _lruList.Remove(existing);
                _entries.Remove(key);
            }

            var node = new LinkedListNode<CacheEntry>(new CacheEntry(key, bitmap));
            _lruList.AddFirst(node);
            _entries[key] = node;

            while (_entries.Count > _capacity && _lruList.Last is { } tail)
            {
                _lruList.RemoveLast();
                _entries.Remove(tail.Value.Key);
            }
        }
    }

    private static string BuildKey(string path, int decodeWidth) => $"{path}|{decodeWidth}";

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Clear();
        _loadGate.Dispose();
    }
}
