using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Lumen2.Services;

/// <summary>
/// Generates and caches JPEG video thumbnails and seekbar preview frames via FFmpeg
/// using <see cref="ProcessStartInfo.ArgumentList"/>, safe stderr draining, and SHA-256 canonical path keys.
/// </summary>
public sealed class ThumbnailService : IDisposable
{
    private static readonly TimeSpan ThumbnailTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PreviewTimeout = TimeSpan.FromSeconds(5);

    private readonly string _cacheDir;
    private readonly int _maxCacheMB;
    private readonly Lazy<string?> _ffmpegPath;
    private readonly SemaphoreSlim _semaphore = new(4, 4);
    private readonly CancellationTokenSource _disposeCts = new();
    private volatile bool _disposed;
    private int _disposeStarted;

    /// <summary>
    /// Initializes a new <see cref="ThumbnailService"/> with configurable cache budget, cache directory, and optional FFmpeg path.
    /// </summary>
    public ThumbnailService(int maxCacheMB = 500, string? cacheDirectory = null, string? ffmpegPath = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxCacheMB);

        _maxCacheMB = maxCacheMB;
        _cacheDir = string.IsNullOrWhiteSpace(cacheDirectory) ? GetDefaultCacheDirectory() : cacheDirectory;
        Directory.CreateDirectory(_cacheDir);

        _ffmpegPath = string.IsNullOrWhiteSpace(ffmpegPath)
            ? new Lazy<string?>(() => ExecutableLocator.FindExecutable("ffmpeg.exe"))
            : new Lazy<string?>(() => ffmpegPath);
    }

    /// <summary>Directory where thumbnail JPEGs are cached.</summary>
    public string CacheDirectory => _cacheDir;

    /// <summary>
    /// Returns the default thumbnail cache directory under <c>%LOCALAPPDATA%\Lumen2\thumbnails</c>.
    /// </summary>
    public static string GetDefaultCacheDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lumen2", "thumbnails");

    /// <summary>
    /// Computes the deterministic SHA-256 cache file path for <paramref name="videoPath"/> using its canonical full path.
    /// Never falls back to filename basename.
    /// </summary>
    public string GetThumbnailCachePath(string videoPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(videoPath);
        string hash = ComputeCanonicalPathHash(videoPath);
        return Path.Combine(_cacheDir, $"{hash}.jpg");
    }

    /// <summary>
    /// Computes the SHA-256 hex digest of the canonicalized full path.
    /// </summary>
    public static string ComputeCanonicalPathHash(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        string canonical = Path.GetFullPath(filePath).ToUpperInvariant();
        byte[] hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(hashBytes).ToLowerInvariant();
    }

    /// <summary>
    /// Builds FFmpeg CLI arguments using safe individual tokens for <see cref="ProcessStartInfo.ArgumentList"/>.
    /// Seeks to <c>min(3.0, duration * 0.1)</c> when <paramref name="durationSeconds"/> exceeds 3.0s; omits <c>-ss</c> otherwise.
    /// </summary>
    public static IReadOnlyList<string> BuildThumbnailArguments(
        string videoPath,
        string outputPath,
        double? durationSeconds = null,
        int width = 320)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(videoPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);

        var args = new List<string>(10)
        {
            "-nostdin"
        };

        if (durationSeconds is > 3.0 && double.IsFinite(durationSeconds.Value))
        {
            double seekSeconds = Math.Min(3.0, durationSeconds.Value * 0.1);
            args.Add("-ss");
            args.Add(seekSeconds.ToString("0.###", CultureInfo.InvariantCulture));
        }

        args.Add("-i");
        args.Add(videoPath);
        args.Add("-vframes");
        args.Add("1");
        args.Add("-vf");
        args.Add(string.Create(CultureInfo.InvariantCulture, $"scale={width}:-1"));
        args.Add("-y");
        args.Add(outputPath);

        return args;
    }

    /// <summary>
    /// Builds FFmpeg CLI arguments for a specific seekbar preview timestamp.
    /// Omits <c>-ss</c> when <paramref name="timeSeconds"/> is less than or equal to 0.
    /// </summary>
    public static IReadOnlyList<string> BuildPreviewArguments(
        string videoPath,
        string outputPath,
        double timeSeconds,
        int width = 240)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(videoPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);

        var args = new List<string>(10)
        {
            "-nostdin"
        };

        if (double.IsFinite(timeSeconds) && timeSeconds > 0)
        {
            args.Add("-ss");
            args.Add(timeSeconds.ToString("0.###", CultureInfo.InvariantCulture));
        }

        args.Add("-i");
        args.Add(videoPath);
        args.Add("-vframes");
        args.Add("1");
        args.Add("-vf");
        args.Add(string.Create(CultureInfo.InvariantCulture, $"scale={width}:-1"));
        args.Add("-y");
        args.Add(outputPath);

        return args;
    }

    /// <summary>
    /// Gets a fresh cached thumbnail or generates one via FFmpeg.
    /// </summary>
    public async Task<string?> GetThumbnailAsync(
        string videoPath,
        double? durationSeconds = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
        {
            return null;
        }

        string thumbPath = GetThumbnailCachePath(videoPath);
        if (IsFreshCachedThumbnail(videoPath, thumbPath))
        {
            return thumbPath;
        }

        using var linkedCts = CreateLinkedTokenSource(ct);
        bool acquired = false;
        try
        {
            await _semaphore.WaitAsync(linkedCts.Token).ConfigureAwait(false);
            acquired = true;
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (IsFreshCachedThumbnail(videoPath, thumbPath))
            {
                return thumbPath;
            }

            string? ffmpeg = _ffmpegPath.Value;
            if (string.IsNullOrEmpty(ffmpeg))
            {
                return null;
            }

            if (!TryResolveFfmpegSourcePath(videoPath, out string? sourcePath))
            {
                return null;
            }

            var args = BuildThumbnailArguments(sourcePath, thumbPath, durationSeconds, width: 320);
            bool succeeded = await RunFfmpegToTargetAsync(ffmpeg, args, thumbPath, ThumbnailTimeout, linkedCts.Token)
                .ConfigureAwait(false);

            // If dynamic seek failed on a short/unindexed container, retry once from start without -ss.
            if (!succeeded && durationSeconds is > 3.0)
            {
                var fallbackArgs = BuildThumbnailArguments(sourcePath, thumbPath, durationSeconds: null, width: 320);
                succeeded = await RunFfmpegToTargetAsync(ffmpeg, fallbackArgs, thumbPath, ThumbnailTimeout, linkedCts.Token)
                    .ConfigureAwait(false);
            }

            return succeeded && File.Exists(thumbPath) ? thumbPath : null;
        }
        catch (OperationCanceledException) when (_disposed && !ct.IsCancellationRequested)
        {
            throw new ObjectDisposedException(nameof(ThumbnailService));
        }
        catch (ObjectDisposedException)
        {
            throw new ObjectDisposedException(nameof(ThumbnailService));
        }
        finally
        {
            if (acquired)
            {
                SafeReleaseSemaphore();
            }
        }
    }

    /// <summary>
    /// Generates or returns a cached seekbar hover preview frame at <paramref name="timeSeconds"/>.
    /// </summary>
    public async Task<string?> GetPreviewFrameAsync(
        string videoPath,
        double timeSeconds,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
        {
            return null;
        }

        string hash = ComputeCanonicalPathHash(videoPath);
        long wholeSecond = double.IsFinite(timeSeconds) && timeSeconds > 0 ? (long)timeSeconds : 0L;
        string previewDir = Path.Combine(_cacheDir, "preview");
        Directory.CreateDirectory(previewDir);

        string framePath = Path.Combine(previewDir, $"{hash}_{wholeSecond.ToString(CultureInfo.InvariantCulture)}.jpg");
        if (IsFreshCachedThumbnail(videoPath, framePath))
        {
            return framePath;
        }

        using var linkedCts = CreateLinkedTokenSource(ct);
        bool acquired = false;
        try
        {
            await _semaphore.WaitAsync(linkedCts.Token).ConfigureAwait(false);
            acquired = true;
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (IsFreshCachedThumbnail(videoPath, framePath))
            {
                return framePath;
            }

            string? ffmpeg = _ffmpegPath.Value;
            if (string.IsNullOrEmpty(ffmpeg))
            {
                return null;
            }

            if (!TryResolveFfmpegSourcePath(videoPath, out string? sourcePath))
            {
                return null;
            }

            var args = BuildPreviewArguments(sourcePath, framePath, timeSeconds, width: 240);
            bool succeeded = await RunFfmpegToTargetAsync(ffmpeg, args, framePath, PreviewTimeout, linkedCts.Token)
                .ConfigureAwait(false);

            return succeeded && File.Exists(framePath) ? framePath : null;
        }
        catch (OperationCanceledException) when (_disposed && !ct.IsCancellationRequested)
        {
            throw new ObjectDisposedException(nameof(ThumbnailService));
        }
        catch (ObjectDisposedException)
        {
            throw new ObjectDisposedException(nameof(ThumbnailService));
        }
        finally
        {
            if (acquired)
            {
                SafeReleaseSemaphore();
            }
        }
    }

    /// <summary>
    /// Evicts oldest cached thumbnails when total cache size exceeds <c>ThumbnailCacheMaxMB</c>.
    /// </summary>
    public void CleanupCache()
    {
        try
        {
            if (!Directory.Exists(_cacheDir))
            {
                return;
            }

            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = true
            };

            var files = new DirectoryInfo(_cacheDir).GetFiles("*.jpg", options);
            long maxBytes = _maxCacheMB * 1024L * 1024L;
            long totalSize = files.Sum(f => f.Length);
            if (totalSize <= maxBytes)
            {
                return;
            }

            long targetBytes = (long)(maxBytes * 0.8);
            foreach (var file in files.OrderBy(f => f.LastAccessTimeUtc))
            {
                try
                {
                    long len = file.Length;
                    file.Delete();
                    totalSize -= len;
                    if (totalSize <= targetBytes)
                    {
                        break;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Skip files momentarily locked by UI readers.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore top-level directory access failures during cleanup.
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
            throw new ObjectDisposedException(nameof(ThumbnailService));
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

    private static bool TryResolveFfmpegSourcePath(string videoPath, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? sourcePath)
    {
        var resolution = GifvSourceResolver.ResolveLocalFile(videoPath);
        if (resolution.IsHtmlWrapper && !File.Exists(resolution.PlayableSource))
        {
            sourcePath = null;
            return false;
        }

        sourcePath = File.Exists(resolution.PlayableSource) ? resolution.PlayableSource : videoPath;
        return true;
    }

    private static bool IsFreshCachedThumbnail(string sourcePath, string cachedThumbPath)
    {
        try
        {
            var thumbInfo = new FileInfo(cachedThumbPath);
            if (!thumbInfo.Exists || thumbInfo.Length <= 0)
            {
                return false;
            }

            var sourceInfo = new FileInfo(sourcePath);
            return sourceInfo.Exists && sourceInfo.LastWriteTimeUtc <= thumbInfo.LastWriteTimeUtc;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static async Task<bool> RunFfmpegToTargetAsync(
        string ffmpegPath,
        IReadOnlyList<string> args,
        string finalOutputPath,
        TimeSpan timeout,
        CancellationToken ct)
    {
        string? dir = Path.GetDirectoryName(finalOutputPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tempOutputPath = Path.Combine(
            dir ?? Path.GetTempPath(),
            $"{Path.GetFileNameWithoutExtension(finalOutputPath)}.{Guid.NewGuid():N}.tmp.jpg");

        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = false,
            RedirectStandardError = true
        };

        // Replace final output path token with atomic temp path while preserving all other arguments verbatim.
        for (int i = 0; i < args.Count; i++)
        {
            psi.ArgumentList.Add(i == args.Count - 1 ? tempOutputPath : args[i]);
        }

        try
        {
            using var process = Process.Start(psi);
            if (process is null)
            {
                return false;
            }

            Task<string> stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                TryKillProcess(process);
                try { await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
                try { _ = await stderrTask.ConfigureAwait(false); } catch { }

                if (ct.IsCancellationRequested)
                {
                    throw;
                }

                return false;
            }

            _ = await stderrTask.ConfigureAwait(false);

            if (process.ExitCode == 0 && File.Exists(tempOutputPath))
            {
                var info = new FileInfo(tempOutputPath);
                if (info.Length > 0)
                {
                    File.Move(tempOutputPath, finalOutputPath, overwrite: true);
                    return true;
                }
            }

            return false;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
        finally
        {
            TryDeleteFile(tempOutputPath);
        }
    }

    private static void TryKillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Process may have already exited.
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore temporary file cleanup failures.
        }
    }
}
