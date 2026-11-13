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
        using var watcher = new FolderWatcherService(TimeSpan.FromMilliseconds(250));
        int firedCount = 0;
        watcher.FileAdded += _ => Interlocked.Increment(ref firedCount);

        // (a) Immediate unwatch right after file creation (pre-timer / in-flight callback race).
        watcher.WatchFolder(_watchDir);
        string immediateFile = Path.Combine(_watchDir, "cancelled_immediate.mp4");
        await File.WriteAllTextAsync(immediateFile, "media");
        watcher.UnwatchFolder(_watchDir);
        await Task.Delay(350);
        firedCount.Should().Be(0);

        // (b) Post-timer-scheduled cancellation: wait briefly so OS watcher schedules debounce timer, then unwatch.
        watcher.WatchFolder(_watchDir);
        string delayedFile = Path.Combine(_watchDir, "cancelled_pending_timer.mp4");
        await File.WriteAllTextAsync(delayedFile, "media");
        await Task.Delay(60);
        watcher.UnwatchFolder(_watchDir);
        await Task.Delay(350);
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
}
