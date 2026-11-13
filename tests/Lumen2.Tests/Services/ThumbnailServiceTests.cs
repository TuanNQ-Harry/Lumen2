using System.Globalization;
using FluentAssertions;
using Lumen2.Services;

namespace Lumen2.Tests.Services;

public sealed class ThumbnailServiceTests : IDisposable
{
    private readonly string _cacheDir;
    private readonly string _mediaDir;

    public ThumbnailServiceTests()
    {
        string root = Path.Combine(Path.GetTempPath(), $"lumen2_thumb_{Guid.NewGuid():N}");
        _cacheDir = Path.Combine(root, "cache");
        _mediaDir = Path.Combine(root, "media");
        Directory.CreateDirectory(_mediaDir);
    }

    public void Dispose()
    {
        string root = Path.GetDirectoryName(_cacheDir)!;
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void GetThumbnailCachePath_DifferentFoldersWithSameBasename_ProduceDistinctSha256Paths()
    {
        using var service = new ThumbnailService(maxCacheMB: 100, cacheDirectory: _cacheDir);

        string pathA = Path.Combine(_mediaDir, "FolderA", "clip.mp4");
        string pathB = Path.Combine(_mediaDir, "FolderB", "clip.mp4");

        string cacheA = service.GetThumbnailCachePath(pathA);
        string cacheB = service.GetThumbnailCachePath(pathB);

        cacheA.Should().NotBe(cacheB);
        Path.GetFileNameWithoutExtension(cacheA).Should().HaveLength(64).And.NotContain("clip");
        Path.GetFileNameWithoutExtension(cacheB).Should().HaveLength(64).And.NotContain("clip");
        Path.GetDirectoryName(cacheA).Should().Be(_cacheDir);

        // Case-insensitive canonical Windows paths match identically.
        string cacheAUpper = service.GetThumbnailCachePath(pathA.ToUpperInvariant());
        cacheAUpper.Should().Be(cacheA);
    }

    [Fact]
    public void BuildThumbnailArguments_DynamicSeekUsesInvariantCultureAndSafeTokens()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("fr-FR");

            const string inputPath = @"D:\My Videos\sample ""clip"".mp4";
            const string outputPath = @"C:\Cache\abc123.jpg";

            // Long video: min(3.0, 120 * 0.1) = 3.0
            var longArgs = ThumbnailService.BuildThumbnailArguments(inputPath, outputPath, durationSeconds: 120.0);
            longArgs.Should().Equal("-nostdin", "-ss", "3", "-i", inputPath, "-vframes", "1", "-vf", "scale=320:-1", "-y", outputPath);

            // Medium video: min(3.0, 12.5 * 0.1) = 1.25 (dot decimal under fr-FR!)
            var mediumArgs = ThumbnailService.BuildThumbnailArguments(inputPath, outputPath, durationSeconds: 12.5);
            mediumArgs.Should().Equal("-nostdin", "-ss", "1.25", "-i", inputPath, "-vframes", "1", "-vf", "scale=320:-1", "-y", outputPath);

            // Short <= 3.0s or unknown duration: omits -ss
            var shortArgs = ThumbnailService.BuildThumbnailArguments(inputPath, outputPath, durationSeconds: 2.5);
            shortArgs.Should().Equal("-nostdin", "-i", inputPath, "-vframes", "1", "-vf", "scale=320:-1", "-y", outputPath);

            var unknownArgs = ThumbnailService.BuildThumbnailArguments(inputPath, outputPath, durationSeconds: null);
            unknownArgs.Should().Equal("-nostdin", "-i", inputPath, "-vframes", "1", "-vf", "scale=320:-1", "-y", outputPath);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [Fact]
    public async Task GetThumbnailAsync_MissingFileCancelledAndDisposed_HandleSafely()
    {
        var service = new ThumbnailService(maxCacheMB: 100, cacheDirectory: _cacheDir, ffmpegPath: @"C:\missing\ffmpeg.exe");

        (await service.GetThumbnailAsync(Path.Combine(_mediaDir, "missing.mp4"))).Should().BeNull();

        string existingFile = Path.Combine(_mediaDir, "existing.mp4");
        await File.WriteAllTextAsync(existingFile, "stub");

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.GetThumbnailAsync(existingFile, ct: cts.Token));

        service.Dispose();
        service.Dispose(); // Double-dispose safe.

        await Assert.ThrowsAsync<ObjectDisposedException>(() => service.GetThumbnailAsync(existingFile));
    }

    [Fact]
    public void BuildPreviewArguments_UsesInvariantCultureAndOmitsNonPositiveSeek()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("fr-FR");

            const string inputPath = @"D:\My Videos\sample ""clip"".mp4";
            const string outputPath = @"C:\Cache\preview\abc_12.jpg";

            var seekArgs = ThumbnailService.BuildPreviewArguments(inputPath, outputPath, timeSeconds: 12.75);
            seekArgs.Should().Equal("-nostdin", "-ss", "12.75", "-i", inputPath, "-vframes", "1", "-vf", "scale=240:-1", "-y", outputPath);

            var zeroArgs = ThumbnailService.BuildPreviewArguments(inputPath, outputPath, timeSeconds: 0);
            zeroArgs.Should().Equal("-nostdin", "-i", inputPath, "-vframes", "1", "-vf", "scale=240:-1", "-y", outputPath);

            var negativeArgs = ThumbnailService.BuildPreviewArguments(inputPath, outputPath, timeSeconds: -3.0);
            negativeArgs.Should().Equal("-nostdin", "-i", inputPath, "-vframes", "1", "-vf", "scale=240:-1", "-y", outputPath);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [Fact]
    public async Task GetPreviewFrameAsync_ReturnsFreshCachedFrameAndHandlesMissingCancelledDisposed()
    {
        var service = new ThumbnailService(maxCacheMB: 100, cacheDirectory: _cacheDir, ffmpegPath: @"C:\missing\ffmpeg.exe");

        (await service.GetPreviewFrameAsync(Path.Combine(_mediaDir, "missing.mp4"), 5.0)).Should().BeNull();

        string videoPath = Path.Combine(_mediaDir, "clip.mp4");
        await File.WriteAllTextAsync(videoPath, "video-stub");
        await Task.Delay(20);

        string previewDir = Path.Combine(_cacheDir, "preview");
        Directory.CreateDirectory(previewDir);
        string hash = ThumbnailService.ComputeCanonicalPathHash(videoPath);
        string cachedFrame = Path.Combine(previewDir, $"{hash}_5.jpg");
        await File.WriteAllBytesAsync(cachedFrame, new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });

        var resolved = await service.GetPreviewFrameAsync(videoPath, 5.4);
        resolved.Should().Be(cachedFrame);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.GetPreviewFrameAsync(videoPath, 9.0, cts.Token));

        service.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => service.GetPreviewFrameAsync(videoPath, 5.0));
    }

    [Fact]
    public void CleanupCache_ZeroMaxBudget_EvictsCachedThumbnails()
    {
        using var service = new ThumbnailService(maxCacheMB: 0, cacheDirectory: _cacheDir);
        string dummyThumb = Path.Combine(_cacheDir, "deadbeef.jpg");
        File.WriteAllBytes(dummyThumb, new byte[2048]);

        service.CleanupCache();

        File.Exists(dummyThumb).Should().BeFalse();
    }
}
