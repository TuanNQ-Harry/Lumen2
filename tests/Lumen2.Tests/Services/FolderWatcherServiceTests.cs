using FluentAssertions;
using Lumen2.Services;

namespace Lumen2.Tests.Services;

public sealed class FolderWatcherServiceTests : IDisposable
{
    private readonly string _watchDir;

    public FolderWatcherServiceTests()
    {
        _watchDir = Path.Combine(Path.GetTempPath(), $"lumen2_watch_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_watchDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_watchDir))
        {
            Directory.Delete(_watchDir, recursive: true);
        }
    }

    [Fact]
    public async Task WatchFolder_DebouncesSupportedFileAndIgnoresUnsupported()
    {
        using var watcher = new FolderWatcherService(TimeSpan.FromMilliseconds(60));
        var addedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new List<string>();

        watcher.FileAdded += path =>
        {
            lock (events)
            {
                events.Add(path);
            }
            if (path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
            {
                addedTcs.TrySetResult(path);
            }
        };

        watcher.WatchFolder(_watchDir);
        watcher.WatchedFolders.Should().ContainSingle().Which.Should().Be(_watchDir);

        string txtFile = Path.Combine(_watchDir, "ignore.txt");
        string videoFile = Path.Combine(_watchDir, "added.mp4");
        await File.WriteAllTextAsync(txtFile, "ignored");
        await File.WriteAllTextAsync(videoFile, "media");

        var detected = await addedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        detected.Should().Be(videoFile);

        await Task.Delay(120);
        lock (events)
        {
            events.Should().NotContain(txtFile);
        }

        watcher.UnwatchFolder(_watchDir);
        watcher.WatchedFolders.Should().BeEmpty();
    }

    [Fact]
    public async Task UnwatchFolder_CancelsImmediateRaceAndPostTimerPendingDebounceAndHandlesDriveRoot()
    {
        using var watcher = new FolderWatcherService(TimeSpan.FromMilliseconds(1000));
        int firedCount = 0;
        watcher.FileAdded += _ => Interlocked.Increment(ref firedCount);

        // (a) Immediate synchronous unwatch right after file creation (pre-timer / in-flight callback race).
        watcher.WatchFolder(_watchDir);
        string immediateFile = Path.Combine(_watchDir, "cancelled_immediate.mp4");
        File.WriteAllText(immediateFile, "media");
        watcher.UnwatchFolder(_watchDir);
        watcher.PendingTimerCount.Should().Be(0);
        await Task.Delay(1100);
        firedCount.Should().Be(0);

        // (b) Post-timer-scheduled cancellation: wait deterministically until debounce timer is scheduled, then unwatch.
        watcher.WatchFolder(_watchDir);
        string delayedFile = Path.Combine(_watchDir, "cancelled_pending_timer.mp4");
        File.WriteAllText(delayedFile, "media");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (watcher.PendingTimerCount == 0 && sw.ElapsedMilliseconds < 750)
        {
            await Task.Delay(10);
        }

        watcher.PendingTimerCount.Should().BeGreaterThan(0);
        watcher.UnwatchFolder(_watchDir);
        watcher.PendingTimerCount.Should().Be(0);
        await Task.Delay(1100);
        firedCount.Should().Be(0);

        // Drive root path ("C:\\") must normalize cleanly without double-backslash prefix issues.
        string driveRoot = Path.GetPathRoot(_watchDir)!;
        watcher.WatchFolder(driveRoot, includeSubdirectories: false);
        watcher.WatchedFolders.Should().ContainSingle().Which.Should().Be(driveRoot);
        watcher.UnwatchFolder(driveRoot);
        watcher.WatchedFolders.Should().BeEmpty();

        watcher.Dispose();
        watcher.Dispose(); // Double-dispose safe.
        Assert.Throws<ObjectDisposedException>(() => watcher.WatchFolder(_watchDir));
    }

    [Fact]
    public void WatchSingleFolder_ReplacesPreviousWatchedFoldersWithoutAccumulating()
    {
        var dirA = Path.Combine(_watchDir, "FolderA");
        var dirB = Path.Combine(_watchDir, "FolderB");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);

        using var watcher = new FolderWatcherService(TimeSpan.FromMilliseconds(50));
        watcher.WatchSingleFolder(dirA, includeSubdirectories: false);
        watcher.WatchedFolders.Should().ContainSingle().Which.Should().Be(dirA);

        watcher.WatchSingleFolder(dirB, includeSubdirectories: false);
        watcher.WatchedFolders.Should().ContainSingle().Which.Should().Be(dirB);

        watcher.WatchSingleFolder(Path.Combine(_watchDir, "DoesNotExist"), includeSubdirectories: false);
        watcher.WatchedFolders.Should().BeEmpty();
    }

    [Fact]
    public async Task WatchFolder_RewatchUpdatesRecursion_AndReportsDeleteAndRename()
    {
        var nested = Path.Combine(_watchDir, "Nested");
        Directory.CreateDirectory(nested);
        using var watcher = new FolderWatcherService(TimeSpan.FromMilliseconds(50));
        var removed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var renamed = new TaskCompletionSource<(string OldPath, string NewPath)>(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.FileRemoved += path => removed.TrySetResult(path);
        watcher.FileRenamed += (oldPath, newPath) => renamed.TrySetResult((oldPath, newPath));

        watcher.WatchFolder(_watchDir, includeSubdirectories: false);
        watcher.WatchFolder(_watchDir, includeSubdirectories: true);
        File.WriteAllText(Path.Combine(nested, "nested.mp4"), "media");
        await Task.Delay(150);
        var renamedPath = Path.Combine(nested, "renamed.mp4");
        File.Move(Path.Combine(nested, "nested.mp4"), renamedPath);
        var renameEvent = await renamed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        renameEvent.OldPath.Should().EndWith("nested.mp4");
        renameEvent.NewPath.Should().Be(renamedPath);

        File.Delete(renamedPath);
        (await removed.Task.WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(renamedPath);
    }
}
