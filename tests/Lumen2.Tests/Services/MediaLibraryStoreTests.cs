using FluentAssertions;
using Lumen2.Core.Models;
using Lumen2.Services;
using Microsoft.Data.Sqlite;

namespace Lumen2.Tests.Services;

public sealed class MediaLibraryStoreTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public MediaLibraryStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"lumen2_db_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "lumen2.db");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void Initialization_EnablesWalModeAndCreatesCoveringIndexesWithoutGetAllMethod()
    {
        typeof(MediaLibraryStore).GetMethod("GetAll").Should().BeNull("startup GetAll table dump must not exist");

        using (var store = new MediaLibraryStore(_dbPath))
        {
            using var inspectConn = new SqliteConnection($"Data Source={_dbPath};Pooling=False");
            inspectConn.Open();

            using var modeCmd = inspectConn.CreateCommand();
            modeCmd.CommandText = "PRAGMA journal_mode;";
            var journalMode = Convert.ToString(modeCmd.ExecuteScalar());
            journalMode.Should().BeEquivalentTo("wal");

            using var planCmd = inspectConn.CreateCommand();
            planCmd.CommandText = """
                EXPLAIN QUERY PLAN
                SELECT FilePath, FolderPath, FileName, FileSize, LastModifiedUtcTicks, MediaType,
                       Duration, PixelWidth, PixelHeight, LastPosition, LastPlayedUtcTicks
                FROM MediaEntry
                WHERE FolderPath = 'C:\Videos'
                ORDER BY FileName COLLATE NOCASE ASC
                LIMIT 50;
                """;
            var planLines = new List<string>();
            using var reader = planCmd.ExecuteReader();
            while (reader.Read())
            {
                planLines.Add(reader.GetString(3));
            }

            string.Join(" ", planLines).Should().Contain("IX_MediaEntry_Folder_Name");
        }
    }

    [Fact]
    public async Task SavePlaybackPositionAsync_SucceedsOnBrandNewUnindexedFilePath()
    {
        string newFile = Path.Combine(_tempDir, "unindexed_clip.mp4");

        using var store = new MediaLibraryStore(_dbPath);
        await store.SavePlaybackPositionAsync(newFile, 123.75);

        double restored = await store.GetPlaybackPositionAsync(newFile);
        restored.Should().BeApproximately(123.75, 0.0001);

        var entry = await store.GetEntryAsync(newFile);
        entry.Should().NotBeNull();
        entry!.MediaType.Should().Be(MediaType.Video);
        entry.LastPosition.Should().BeApproximately(123.75, 0.0001);
        entry.LastPlayedUtcTicks.Should().BeGreaterThan(0);

        double missing = await store.GetPlaybackPositionAsync(Path.Combine(_tempDir, "missing.mp4"));
        missing.Should().Be(0);
    }

    [Fact]
    public async Task UpsertMetadataAndSavePosition_PreservesResumePositionAndClearsStaleMetadataOnFingerprintChange()
    {
        string mediaPath = Path.Combine(_tempDir, "movie.mkv");

        using var store = new MediaLibraryStore(_dbPath);

        await store.UpsertMetadataAsync(mediaPath, fileSize: 1000, lastModifiedUtcTicks: 500, MediaType.Video, duration: 90.5, pixelWidth: 1920, pixelHeight: 1080);
        await store.SavePlaybackPositionAsync(mediaPath, 45.25);

        // Same fingerprint with partial null metadata must preserve previously probed dimensions and playback position.
        await store.UpsertMetadataAsync(mediaPath, fileSize: 1000, lastModifiedUtcTicks: 500, MediaType.Video, duration: null, pixelWidth: null, pixelHeight: null);
        var preserved = await store.GetEntryAsync(mediaPath);
        preserved.Should().NotBeNull();
        preserved!.Duration.Should().Be(90.5);
        preserved.PixelWidth.Should().Be(1920);
        preserved.PixelHeight.Should().Be(1080);
        preserved.LastPosition.Should().BeApproximately(45.25, 0.0001);

        // Changed fingerprint must NOT carry stale duration/dimensions forward, while preserving resume position.
        await store.UpsertMetadataAsync(mediaPath, fileSize: 2048, lastModifiedUtcTicks: 600, MediaType.Video, duration: null, pixelWidth: null, pixelHeight: null);
        var updated = await store.GetEntryAsync(mediaPath);
        updated!.FileSize.Should().Be(2048);
        updated.Duration.Should().BeNull();
        updated.PixelWidth.Should().BeNull();
        updated.PixelHeight.Should().BeNull();
        updated.LastPosition.Should().BeApproximately(45.25, 0.0001);
    }

    [Fact]
    public async Task UpsertBatchAndGetByFolderAsync_RespectsFolderSortingLimitAndRecentlyPlayed()
    {
        string folderA = Path.Combine(_tempDir, "Alpha");
        string folderB = Path.Combine(_tempDir, "Beta");

        using var store = new MediaLibraryStore(_dbPath);
        await store.UpsertBatchAsync(
        [
            new MediaEntryUpsert(Path.Combine(folderA, "c.mp4"), 10, 1, MediaType.Video, Duration: 12),
            new MediaEntryUpsert(Path.Combine(folderA, "a.gif"), 20, 2, MediaType.Video, Duration: 3),
            new MediaEntryUpsert(Path.Combine(folderA, "B.jpg"), 30, 3, MediaType.Image, PixelWidth: 800, PixelHeight: 600),
            new MediaEntryUpsert(Path.Combine(folderB, "other.mp4"), 40, 4, MediaType.Video)
        ]);

        // Trailing separator normalization on GetByFolderAsync
        var allAlpha = await store.GetByFolderAsync(folderA + Path.DirectorySeparatorChar);
        allAlpha.Select(e => e.FileName).Should().Equal("a.gif", "B.jpg", "c.mp4");

        var limitedAlpha = await store.GetByFolderAsync(folderA, limit: 2);
        limitedAlpha.Select(e => e.FileName).Should().Equal("a.gif", "B.jpg");

        await store.SavePlaybackPositionAsync(Path.Combine(folderA, "a.gif"), 1.2);
        await Task.Delay(15);
        await store.SavePlaybackPositionAsync(Path.Combine(folderB, "other.mp4"), 8.5);

        var recent = await store.GetRecentlyPlayedAsync(limit: 10);
        recent.Should().HaveCount(2);
        recent[0].FileName.Should().Be("other.mp4");
        recent[1].FileName.Should().Be("a.gif");
    }

    [Fact]
    public async Task RenameRemoveAndPruneToMaxRowsAsync_WorkCleanlyAndUnlockDbOnDispose()
    {
        string folder1 = Path.Combine(_tempDir, "Src");
        string folder2 = Path.Combine(_tempDir, "Dst");
        string oldPath = Path.Combine(folder1, "clip.mp4");
        string newPath = Path.Combine(folder2, "clip_renamed.mp4");

        await using (var store = new MediaLibraryStore(_dbPath))
        {
            await store.SavePlaybackPositionAsync(oldPath, 33.3);
            await store.RenamePathAsync(oldPath, newPath);

            (await store.GetEntryAsync(oldPath)).Should().BeNull();
            var moved = await store.GetEntryAsync(newPath);
            moved.Should().NotBeNull();
            moved!.FolderPath.Should().Be(folder2);
            moved.FileName.Should().Be("clip_renamed.mp4");
            moved.LastPosition.Should().BeApproximately(33.3, 0.0001);

            await store.UpsertBatchAsync(
            [
                new MediaEntryUpsert(Path.Combine(folder1, "unplayed_old.mp4"), 10, 10, MediaType.Video),
                new MediaEntryUpsert(Path.Combine(folder1, "unplayed_mid.mp4"), 10, 20, MediaType.Video),
                new MediaEntryUpsert(Path.Combine(folder1, "unplayed_new.mp4"), 10, 30, MediaType.Video)
            ]);

            int deleted = await store.PruneToMaxRowsAsync(maxRows: 2);
            deleted.Should().Be(2);

            (await store.GetEntryAsync(newPath)).Should().NotBeNull("played entry must survive pruning");
            (await store.GetEntryAsync(Path.Combine(folder1, "unplayed_new.mp4"))).Should().NotBeNull();
            (await store.GetEntryAsync(Path.Combine(folder1, "unplayed_old.mp4"))).Should().BeNull();

            await store.RemovePathAsync(newPath);
            (await store.GetEntryAsync(newPath)).Should().BeNull();
        }

        // Immediate deletion without retry proves SqliteConnection.ClearPool unlocked WAL/SHM handles.
        Directory.Delete(_tempDir, recursive: true);
        Directory.Exists(_tempDir).Should().BeFalse();
    }

    [Fact]
    public async Task AutoPruning_SmallMaxRowsCap_AutomaticallyPrunesOldestUnplayedEntries()
    {
        string folder = Path.Combine(_tempDir, "AutoPrune");
        string playedPath = Path.Combine(folder, "played.mp4");

        using var store = new MediaLibraryStore(_dbPath, maxRows: 5);
        await store.SavePlaybackPositionAsync(playedPath, 15.0);

        // Batch exceeding MaxRows (1 existing + 7 new = 8 > 5) must auto-prune down to 5 inside batch write.
        var batch = Enumerable.Range(1, 7)
            .Select(i => new MediaEntryUpsert(
                Path.Combine(folder, $"item_{i:D2}.mp4"),
                FileSize: 100 + i,
                LastModifiedUtcTicks: i * 100,
                MediaType.Video))
            .ToArray();

        await store.UpsertBatchAsync(batch);

        var remaining = await store.GetByFolderAsync(folder);
        remaining.Should().HaveCount(5);
        remaining.Select(r => r.FilePath).Should().Contain(playedPath);
        remaining.Select(r => r.FileName).Should().Contain(new[] { "item_04.mp4", "item_05.mp4", "item_06.mp4", "item_07.mp4" });

        // Single additional write past cap also triggers auto-prune immediately.
        string newestPath = Path.Combine(folder, "item_08.mp4");
        await store.UpsertMetadataAsync(newestPath, fileSize: 200, lastModifiedUtcTicks: 9999, MediaType.Video);

        var afterSingle = await store.GetByFolderAsync(folder);
        afterSingle.Should().HaveCount(5);
        afterSingle.Select(r => r.FilePath).Should().Contain(new[] { playedPath, newestPath });
    }

    [Fact]
    public async Task SemicolonInDbPathAndWindowsCasingDifferences_WorkWithoutRowDuplication()
    {
        string semicolonDbPath = Path.Combine(_tempDir, "lumen;store.db");
        string upperPath = Path.Combine(_tempDir, "Videos", "Clip.MP4");
        string lowerPath = upperPath.ToLowerInvariant();
        string upperFolder = Path.GetDirectoryName(upperPath)!;
        string lowerFolder = upperFolder.ToLowerInvariant();

        await using (var store = new MediaLibraryStore(semicolonDbPath))
        {
            await store.SavePlaybackPositionAsync(upperPath, 42.25);
            await store.UpsertMetadataAsync(lowerPath, 500, 1234, MediaType.Video, duration: 99.0);

            (await store.GetPlaybackPositionAsync(lowerPath)).Should().BeApproximately(42.25, 0.0001);

            var entry = await store.GetEntryAsync(lowerPath);
            entry.Should().NotBeNull();
            entry!.Duration.Should().Be(99.0);
            entry.LastPosition.Should().BeApproximately(42.25, 0.0001);

            var folderRows = await store.GetByFolderAsync(lowerFolder);
            folderRows.Should().ContainSingle();
        }
    }

    [Fact]
    public async Task ConcurrentDisposeDuringPendingOperations_CompletesOrThrowsObjectDisposedWithoutDeadlock()
    {
        var store = new MediaLibraryStore(_dbPath);
        var tasks = new List<Task>();

        for (int i = 0; i < 16; i++)
        {
            string path = Path.Combine(_tempDir, $"concurrent_{i}.mp4");
            tasks.Add(Task.Run(async () =>
            {
                try
                {
                    await store.SavePlaybackPositionAsync(path, i + 1.0);
                }
                catch (ObjectDisposedException)
                {
                    // Expected once Dispose begins.
                }
            }));
        }

        await Task.Delay(5);
        store.Dispose();

        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            store.SavePlaybackPositionAsync(Path.Combine(_tempDir, "after.mp4"), 1.0));
    }
}
