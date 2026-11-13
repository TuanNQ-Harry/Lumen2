using FluentAssertions;
using Lumen2.Services;

namespace Lumen2.Tests.Services;

public sealed class FileOperationServiceTests : IDisposable
{
    private readonly FileOperationService _service = new();
    private readonly string _rootDir;
    private readonly string _sourceDir;
    private readonly string _targetDir;

    public FileOperationServiceTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), $"lumen2_fileops_{Guid.NewGuid():N}");
        _sourceDir = Path.Combine(_rootDir, "Source");
        _targetDir = Path.Combine(_rootDir, "Target");
        Directory.CreateDirectory(_sourceDir);
        Directory.CreateDirectory(_targetDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_rootDir))
        {
            Directory.Delete(_rootDir, recursive: true);
        }
    }

    [Fact]
    public void MoveFileWithRename_NoCollision_MovesAndReturnsUndoPaths()
    {
        string sourceFile = Path.Combine(_sourceDir, "clip.mp4");
        File.WriteAllText(sourceFile, "video-bytes");

        var moveResult = _service.MoveFileWithRename(sourceFile, _targetDir);

        moveResult.SourcePath.Should().Be(sourceFile);
        moveResult.DestinationPath.Should().Be(Path.Combine(_targetDir, "clip.mp4"));
        File.Exists(moveResult.DestinationPath).Should().BeTrue();
        File.Exists(sourceFile).Should().BeFalse();
    }

    [Fact]
    public void MoveFileWithRename_WithCollisions_AppendsSequentialNumbers()
    {
        File.WriteAllText(Path.Combine(_targetDir, "photo.jpg"), "existing-0");
        File.WriteAllText(Path.Combine(_targetDir, "photo (1).jpg"), "existing-1");

        string source1 = Path.Combine(_sourceDir, "photo.jpg");
        File.WriteAllText(source1, "new-A");

        var result1 = _service.MoveFileWithRename(source1, _targetDir);
        result1.DestinationPath.Should().Be(Path.Combine(_targetDir, "photo (2).jpg"));

        string source2 = Path.Combine(_sourceDir, "photo.jpg");
        File.WriteAllText(source2, "new-B");

        var result2 = _service.MoveFileWithRename(source2, _targetDir);
        result2.DestinationPath.Should().Be(Path.Combine(_targetDir, "photo (3).jpg"));

        File.ReadAllText(Path.Combine(_targetDir, "photo.jpg")).Should().Be("existing-0");
        File.ReadAllText(Path.Combine(_targetDir, "photo (1).jpg")).Should().Be("existing-1");
        File.ReadAllText(result1.DestinationPath).Should().Be("new-A");
        File.ReadAllText(result2.DestinationPath).Should().Be("new-B");
    }

    [Fact]
    public void UndoMove_RestoresMovedFileBackToOriginalLocation()
    {
        string sourceFile = Path.Combine(_sourceDir, "clip.mp4");
        File.WriteAllText(sourceFile, "content");
        File.WriteAllText(Path.Combine(_targetDir, "clip.mp4"), "occupied");

        var moved = _service.MoveFileWithRename(sourceFile, _targetDir);
        moved.DestinationPath.Should().Be(Path.Combine(_targetDir, "clip (1).mp4"));
        File.Exists(sourceFile).Should().BeFalse();

        var undone = _service.UndoMove(moved);

        undone.DestinationPath.Should().Be(sourceFile);
        File.Exists(sourceFile).Should().BeTrue();
        File.ReadAllText(sourceFile).Should().Be("content");
        File.Exists(moved.DestinationPath).Should().BeFalse();
    }

    [Fact]
    public void UndoMove_WhenOriginalPathNowOccupied_RenamesWithoutOverwriting()
    {
        string sourceFile = Path.Combine(_sourceDir, "clip.mp4");
        File.WriteAllText(sourceFile, "original-content");

        var moved = _service.MoveFileWithRename(sourceFile, _targetDir);
        File.WriteAllText(sourceFile, "replacement-content");

        var undone = _service.UndoMove(moved);

        undone.SourcePath.Should().Be(moved.DestinationPath);
        undone.DestinationPath.Should().Be(Path.Combine(_sourceDir, "clip (1).mp4"));
        File.ReadAllText(sourceFile).Should().Be("replacement-content");
        File.ReadAllText(undone.DestinationPath).Should().Be("original-content");
    }

    [Fact]
    public void MoveAndRecycle_InvalidInputs_ThrowExpectedExceptions()
    {
        Assert.ThrowsAny<ArgumentException>(() => _service.MoveFileWithRename(" ", _targetDir));
        Assert.ThrowsAny<ArgumentException>(() => _service.MoveFileWithRename(Path.Combine(_sourceDir, "a.mp4"), ""));
        Assert.Throws<FileNotFoundException>(() => _service.MoveFileWithRename(Path.Combine(_sourceDir, "missing.mp4"), _targetDir));
        Assert.ThrowsAny<ArgumentException>(() => _service.RecycleFile(""));
        Assert.Throws<FileNotFoundException>(() => _service.RecycleFile(Path.Combine(_sourceDir, "missing.mp4")));

        string tempFile = Path.Combine(_sourceDir, "self.mp4");
        File.WriteAllText(tempFile, "x");
        Assert.Throws<DirectoryNotFoundException>(() => _service.MoveFileWithRename(tempFile, Path.Combine(_rootDir, "NoSuchDir")));

        var sameDirResult = _service.MoveFileWithRename(tempFile, _sourceDir);
        sameDirResult.SourcePath.Should().Be(tempFile);
        sameDirResult.DestinationPath.Should().Be(tempFile);
    }
}
