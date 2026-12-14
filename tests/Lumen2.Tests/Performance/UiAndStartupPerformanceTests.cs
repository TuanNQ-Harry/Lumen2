using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using FluentAssertions;
using Lumen2.App.Helpers;
using Lumen2.App.ViewModels;
using Lumen2.Core.Models;
using Lumen2.Services;
using Lumen2.Tests.ViewModels;
using SkiaSharp;

namespace Lumen2.Tests.Performance;

public sealed class UiAndStartupPerformanceTests
{
    [Fact]
    public async Task PlaylistViewModel_TenThousandItems_RefreshAndBatchRemoveCompletesQuickly()
    {
        using var scope = new TempTestScope();
        var config = new ConfigService(Path.Combine(scope.RootDir, "config.json"));
        var vm = new PlaylistViewModel(config, new FileOperationService(), new PlaylistIoService());

        var items = Enumerable.Range(0, 10_000)
            .Select(i => new PlaylistItem(Path.Combine(scope.RootDir, $"Folder{i % 20}", $"media_{i:D5}.mp4"), 4096))
            .ToList();

        var sw = Stopwatch.StartNew();
        vm.SetItems(items);
        await vm.RefreshPlaylistItemsAsync();
        sw.Stop();

        vm.Model.Count.Should().Be(10_000);
        vm.Items.Should().HaveCount(10_000);
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));

        var removePaths = items.Where((_, idx) => idx % 2 == 0).Select(i => i.FilePath).ToList();
        var removeSw = Stopwatch.StartNew();
        var removed = vm.RemovePaths(removePaths);
        removeSw.Stop();

        removed.Should().Be(5_000);
        vm.Model.Count.Should().Be(5_000);
        removeSw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void BulkObservableCollection_ReplaceAll_FiresSingleResetNotification()
    {
        var collection = new BulkObservableCollection<int>();
        var events = new List<NotifyCollectionChangedAction>();
        collection.CollectionChanged += (_, e) => events.Add(e.Action);

        collection.ReplaceAll(Enumerable.Range(0, 5_000).ToList());

        events.Should().Equal(NotifyCollectionChangedAction.Reset);
        collection.Should().HaveCount(5_000);
        collection.MutationVersion.Should().Be(1);
    }

    [Fact]
    public void PlaylistViewModel_IndexedRowUpdates_ScaleWithoutFullListScan()
    {
        using var scope = new TempTestScope();
        var config = new ConfigService(Path.Combine(scope.RootDir, "config.json"));
        var vm = new PlaylistViewModel(config, new FileOperationService(), new PlaylistIoService());

        const int itemCount = 25_000;
        var items = Enumerable.Range(0, itemCount)
            .Select(i => new PlaylistItem(Path.Combine(scope.RootDir, $"Folder{i % 50}", $"clip_{i:D5}.mp4"), 1024 + i))
            .ToList();

        vm.SetItems(items);

        var targetItem = items[18_750];
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 400; i++)
        {
            var probeBatch = new[]
            {
                items[i].FilePath,
                targetItem.FilePath,
                items[itemCount - 1 - i].FilePath
            };
            targetItem.Duration = 120 + i;
            vm.RefreshRowMetadata(probeBatch);
            vm.UpdateWatchProgress(targetItem.FilePath, 30, 120 + i);
        }

        vm.PlayAt(18_750);
        vm.SyncPlayingStates();
        sw.Stop();

        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2));
        var activeRow = vm.Items.First(r => !r.IsGroupHeader && r.FilePath == targetItem.FilePath);
        activeRow.IsPlaying.Should().BeTrue();
        activeRow.WatchProgress.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task PlaylistViewModel_LoadPlaylistAsync_FiltersMissingAndPreservesSortedItems()
    {
        using var scope = new TempTestScope();
        var config = new ConfigService(Path.Combine(scope.RootDir, "config.json"));
        var vm = new PlaylistViewModel(config, new FileOperationService(), new PlaylistIoService());

        var f1 = Path.Combine(scope.RootDir, "b.mp4");
        var f2 = Path.Combine(scope.RootDir, "a.mp4");
        var missing = Path.Combine(scope.RootDir, "missing.mp4");
        await File.WriteAllBytesAsync(f1, new byte[100]);
        await File.WriteAllBytesAsync(f2, new byte[500]);

        var m3uPath = Path.Combine(scope.RootDir, "test.m3u8");
        await File.WriteAllLinesAsync(m3uPath, [f1, missing, f2]);

        vm.SortMode = SortMode.SizeDesc;
        await vm.LoadPlaylistAsync(m3uPath);

        vm.Model.Items.Select(i => i.FilePath).Should().Equal(f2, f1);
        vm.Items.Where(r => !r.IsGroupHeader).Select(r => r.FilePath).Should().Equal(f2, f1);
    }

    [Fact]
    public async Task MediaLibraryStore_LargeCapAutoPrune_BatchesPrunesWithoutThrashing()
    {
        using var scope = new TempTestScope();
        var dbPath = Path.Combine(scope.RootDir, "prune_cap.db");
        await using var store = new MediaLibraryStore(dbPath, maxRows: 500);

        var initial = Enumerable.Range(0, 500)
            .Select(i => new MediaEntryUpsert(
                Path.Combine(scope.RootDir, $"seed_{i:D4}.mp4"),
                4096,
                100 + i,
                MediaType.Video,
                60,
                1920,
                1080))
            .ToList();
        await store.UpsertBatchAsync(initial);

        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 60; i++)
        {
            await store.UpsertMetadataAsync(new MediaEntryUpsert(
                Path.Combine(scope.RootDir, $"extra_{i:D4}.mp4"),
                4096,
                1_000 + i,
                MediaType.Video,
                60,
                1920,
                1080));
        }

        sw.Stop();
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));

        var remaining = await store.GetByFolderAsync(scope.RootDir);
        remaining.Count.Should().BeLessThanOrEqualTo(525);
        remaining.Count.Should().BeGreaterThanOrEqualTo(475);
    }

    [Fact]
    public void ThumbnailWindowHelper_ComputesBoundedRangesAndNearestFirstOrder()
    {
        var range = ThumbnailWindowHelper.ComputeRange(centerIndex: 500, totalCount: 10_000, halfWindow: 60);
        range.Should().Be((440, 560));

        var order = ThumbnailWindowHelper.BuildOutwardIndices(500, range.Start, range.End);
        order.Should().HaveCount(121);
        order.Take(5).Should().Equal(500, 501, 499, 502, 498);
        order.Distinct().Should().HaveCount(121);
    }

    [Fact]
    public void ImageHelper_LoadBitmapFromBytes_DownscalesWebpAndPngToRequestedWidth()
    {
        using var bmp = new SKBitmap(320, 240);
        bmp.Erase(SKColors.SteelBlue);

        byte[] webpBytes;
        using (var img = SKImage.FromBitmap(bmp))
        using (var encoded = img.Encode(SKEncodedImageFormat.Webp, 80))
        {
            webpBytes = encoded.ToArray();
        }

        byte[] pngBytes;
        using (var img = SKImage.FromBitmap(bmp))
        using (var encoded = img.Encode(SKEncodedImageFormat.Png, 100))
        {
            pngBytes = encoded.ToArray();
        }

        var decodedWebp = ImageHelper.LoadBitmapFromBytes(webpBytes, decodePixelWidth: 96);
        decodedWebp.Should().NotBeNull();
        decodedWebp!.PixelWidth.Should().Be(96);
        decodedWebp.PixelHeight.Should().Be(72);
        decodedWebp.IsFrozen.Should().BeTrue();

        var decodedPng = ImageHelper.LoadBitmapFromBytes(pngBytes, decodePixelWidth: 96);
        decodedPng.Should().NotBeNull();
        decodedPng!.PixelWidth.Should().Be(96);
        decodedPng.PixelHeight.Should().Be(72);
        decodedPng.IsFrozen.Should().BeTrue();
    }
}
