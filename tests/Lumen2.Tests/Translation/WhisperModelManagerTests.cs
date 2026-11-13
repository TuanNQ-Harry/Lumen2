using System.Text;
using FluentAssertions;
using Lumen2.Core.Models;
using Lumen2.Translation;
using Whisper.net.Ggml;

namespace Lumen2.Tests.Translation;

public sealed class WhisperModelManagerTests : IDisposable
{
    private readonly string _tempDir;

    public WhisperModelManagerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"lumen2_models_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void CatalogAndPaths_MatchSupportedModelsAndRejectTraversal()
    {
        WhisperModelManager.GetDefaultModelsDirectory()
            .Should().EndWith(Path.Combine("Lumen", "Models", "Whisper"));

        IReadOnlyList<TranslationModelOption> catalog = WhisperModelManager.GetCatalog();
        catalog.Select(m => m.FileName).Should().BeEquivalentTo(
        [
            TranslationModelOption.FallbackModelFileName,
            TranslationModelOption.DefaultModelFileName,
            TranslationModelOption.LargeModelFileName
        ]);

        WhisperModelManager.ResolveCatalogSpec(TranslationModelOption.FallbackModelFileName)
            .Should().Be((GgmlType.Base, QuantizationType.NoQuantization, catalog[0].ApproximateSizeBytes));
        WhisperModelManager.ResolveCatalogSpec(TranslationModelOption.DefaultModelFileName)
            .Should().Be((GgmlType.Medium, QuantizationType.Q5_0, catalog[1].ApproximateSizeBytes));
        WhisperModelManager.ResolveCatalogSpec(TranslationModelOption.LargeModelFileName)
            .Should().Be((GgmlType.LargeV3, QuantizationType.Q5_0, catalog[2].ApproximateSizeBytes));

        var manager = new WhisperModelManager(_tempDir);
        Action traversal = () => manager.GetModelPath(@"..\escape.bin");
        traversal.Should().Throw<ArgumentException>();
        Action currentDir = () => manager.GetModelPath(".");
        currentDir.Should().Throw<ArgumentException>();
        Action parentDir = () => manager.GetModelPath("..");
        parentDir.Should().Throw<ArgumentException>();
        manager.ResolveAvailableModelPath("..").Should().BeNull();
    }

    [Fact]
    public async Task DownloadModelAsync_WritesAtomicallyAndReportsProgress()
    {
        byte[] payload = Encoding.UTF8.GetBytes(new string('W', 128_000));
        var reportedProgress = new List<double>();
        var progress = new SyncProgress<double>(reportedProgress.Add);

        var manager = new WhisperModelManager(
            _tempDir,
            modelStreamFactory: (_, _, _) => Task.FromResult<Stream>(new MemoryStream(payload)));

        string downloadedPath = await manager.DownloadModelAsync(
            TranslationModelOption.FallbackModelFileName,
            progress);

        downloadedPath.Should().Be(manager.GetModelPath(TranslationModelOption.FallbackModelFileName));
        File.Exists(downloadedPath).Should().BeTrue();
        File.ReadAllBytes(downloadedPath).Should().Equal(payload);
        Directory.GetFiles(_tempDir, "*.tmp").Should().BeEmpty();

        reportedProgress.Should().NotBeEmpty();
        reportedProgress[^1].Should().Be(1.0);
        manager.IsModelInstalled(TranslationModelOption.FallbackModelFileName).Should().BeTrue();
        manager.ResolveAvailableModelPath().Should().Be(downloadedPath);
    }

    [Fact]
    public async Task DownloadModelAsync_CleansTempFileWhenCancelled()
    {
        using var cts = new CancellationTokenSource();
        var blockingStream = new CancellingStream(cts);

        var manager = new WhisperModelManager(
            _tempDir,
            modelStreamFactory: (_, _, _) => Task.FromResult<Stream>(blockingStream));

        Func<Task> act = () => manager.DownloadModelAsync(
            TranslationModelOption.DefaultModelFileName,
            ct: cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        Directory.GetFiles(_tempDir, "*.tmp").Should().BeEmpty();
        manager.IsModelInstalled(TranslationModelOption.DefaultModelFileName).Should().BeFalse();
    }

    [Fact]
    public async Task DownloadVadModelAsync_WritesVadModelAtomically()
    {
        byte[] vadBytes = [1, 2, 3, 4, 5, 6];
        var manager = new WhisperModelManager(
            _tempDir,
            vadStreamFactory: _ => Task.FromResult<Stream>(new MemoryStream(vadBytes)));

        string vadPath = await manager.DownloadVadModelAsync();

        vadPath.Should().Be(manager.GetVadModelPath());
        manager.IsVadModelInstalled().Should().BeTrue();
        File.ReadAllBytes(vadPath).Should().Equal(vadBytes);
    }

    [Fact]
    public void DefaultDirectory_DetectsPreInstalledBaseModelIfPresent()
    {
        var manager = new WhisperModelManager();
        string basePath = manager.GetModelPath(TranslationModelOption.FallbackModelFileName);
        if (!File.Exists(basePath))
        {
            return;
        }

        manager.IsModelInstalled(TranslationModelOption.FallbackModelFileName).Should().BeTrue();
        manager.ResolveAvailableModelPath(TranslationModelOption.FallbackModelFileName).Should().Be(basePath);
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private sealed class CancellingStream(CancellationTokenSource cts) : Stream
    {
        private int _reads;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_reads++ == 0)
            {
                buffer.Span.Fill(0xAB);
                return ValueTask.FromResult(Math.Min(buffer.Length, 4096));
            }

            cts.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(0);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
