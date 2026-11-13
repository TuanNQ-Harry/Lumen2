using FluentAssertions;
using Lumen2.Core.Models;
using Lumen2.Services;

namespace Lumen2.Tests.Services;

public sealed class MediaScannerServiceTests : IDisposable
{
    private readonly string _rootDir;

    public MediaScannerServiceTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), $"lumen2_scan_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_rootDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_rootDir))
        {
            Directory.Delete(_rootDir, recursive: true);
        }
    }

    [Fact]
    public async Task ScanPathsAsync_FindsSupportedMediaIncludingGifAndSkipsUnsupportedAndHiddenFolders()
    {
        string nestedDir = Path.Combine(_rootDir, "nested");
        string hiddenDir = Path.Combine(_rootDir, ".hidden_dir");
        Directory.CreateDirectory(nestedDir);
        Directory.CreateDirectory(hiddenDir);
        File.SetAttributes(hiddenDir, FileAttributes.Directory | FileAttributes.Hidden);

        string mp4 = Path.Combine(_rootDir, "movie.mp4");
        string gif = Path.Combine(nestedDir, "loop.gif");
        string jpg = Path.Combine(nestedDir, "photo.jpg");
        string ignoredTxt = Path.Combine(_rootDir, "notes.txt");
        string hiddenClip = Path.Combine(hiddenDir, "secret.mp4");

        await File.WriteAllTextAsync(mp4, "");
        await File.WriteAllTextAsync(gif, "");
        await File.WriteAllTextAsync(jpg, "");
        await File.WriteAllTextAsync(ignoredTxt, "");
        await File.WriteAllTextAsync(hiddenClip, "");

        var gifItem = new PlaylistItem(gif, 0);
        gifItem.Type.Should().Be(MediaType.Video);

        var scanner = new MediaScannerService();
        var batches = new List<IReadOnlyList<string>>();

        await scanner.ScanPathsAsync(
            new[] { _rootDir, Path.Combine(_rootDir, "does_not_exist") },
            batchSize: 2,
            (batch, _) =>
            {
                batches.Add(batch.ToList());
                return Task.CompletedTask;
            });

        var found = batches.SelectMany(b => b).ToList();
        found.Should().BeEquivalentTo(new[] { mp4, gif, jpg });
        found.Should().NotContain(ignoredTxt);
        found.Should().NotContain(hiddenClip);
        batches.Count.Should().Be(2);
    }

    [Fact]
    public void ScanFolder_RespectsRecursiveFlagAndMissingFolders()
    {
        string nestedDir = Path.Combine(_rootDir, "sub");
        Directory.CreateDirectory(nestedDir);

        string topFile = Path.Combine(_rootDir, "top.mp4");
        string subFile = Path.Combine(nestedDir, "sub.webp");
        string txtFile = Path.Combine(_rootDir, "readme.md");

        File.WriteAllText(topFile, "");
        File.WriteAllText(subFile, "");
        File.WriteAllText(txtFile, "");

        var scanner = new MediaScannerService();

        scanner.ScanFolder(_rootDir, recursive: false).Should().BeEquivalentTo(new[] { topFile });
        scanner.ScanFolder(_rootDir, recursive: true).Should().BeEquivalentTo(new[] { topFile, subFile });
        scanner.ScanFolder(Path.Combine(_rootDir, "nonexistent")).Should().BeEmpty();
    }
}
