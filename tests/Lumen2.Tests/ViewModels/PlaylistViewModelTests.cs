using System.Reflection;
using FluentAssertions;
using Lumen2.App.ViewModels;
using Lumen2.Core.Models;
using Lumen2.Services;

namespace Lumen2.Tests.ViewModels;

public sealed class PlaylistViewModelTests
{
    [Fact]
    public async Task AsyncSetAndAddItems_PreservesSortAndActiveSelection()
    {
        using var scope = new TempTestScope();
        var vm = new PlaylistViewModel(new ConfigService(Path.Combine(scope.RootDir, "config.json")), new FileOperationService(), new PlaylistIoService());
        vm.GroupByFolder = false;
        vm.SortMode = SortMode.NameAsc;
        var active = new PlaylistItem(Path.Combine(scope.RootDir, "middle.mp4"), 1);
        await vm.SetItemsAsync([new PlaylistItem(Path.Combine(scope.RootDir, "z.mp4"), 1), active]);
        vm.PlayAt(0);
        var added = new PlaylistItem(Path.Combine(scope.RootDir, "a.mp4"), 1);

        await vm.AddItemsAsync([added]);

        vm.Model.Items.Select(item => item.FileName).Should().Equal("a.mp4", "middle.mp4", "z.mp4");
        vm.Model.CurrentItem.Should().BeSameAs(vm.Model.Items[1]);
        vm.Model.CurrentItem!.FileName.Should().Be("middle.mp4");
    }

    [Fact]
    public void SearchText_UsesAllSpaceSeparatedTokens()
    {
        using var scope = new TempTestScope();
        var vm = new PlaylistViewModel(new ConfigService(Path.Combine(scope.RootDir, "config.json")), new FileOperationService(), new PlaylistIoService());
        vm.SetItems([new PlaylistItem(Path.Combine(scope.RootDir, "travel beach.mp4"), 1), new PlaylistItem(Path.Combine(scope.RootDir, "travel city.mp4"), 1)]);
        vm.SearchText = "travel beach";
        vm.Items.Should().ContainSingle(row => row.FileName == "travel beach.mp4");
    }

    [Fact]
    public void LocatePlaying_ExpandsGroupAndRaisesScrollRequest()
    {
        using var scope = new TempTestScope();
        var vm = new PlaylistViewModel(new ConfigService(Path.Combine(scope.RootDir, "config.json")), new FileOperationService(), new PlaylistIoService());
        var item = new PlaylistItem(Path.Combine(scope.RootDir, "Folder", "clip.mp4"), 1);
        vm.SetItems([item]);
        vm.GroupByFolder = true;
        vm.CollapseAllGroups();
        vm.PlayAt(0);
        PlaylistItem? scrolled = null;
        vm.ScrollToRowRequested += value => scrolled = value;
        vm.LocatePlayingCommand.Execute(null);
        vm.Items.Should().Contain(row => !row.IsGroupHeader && row.FilePath == item.FilePath);
        scrolled.Should().BeSameAs(item);
    }

    [Fact]
    public void RemoveDuplicates_RemovesRepeatedPathsAndKeepsFirst()
    {
        using var scope = new TempTestScope();
        var vm = new PlaylistViewModel(new ConfigService(Path.Combine(scope.RootDir, "config.json")), new FileOperationService(), new PlaylistIoService());
        var path = Path.Combine(scope.RootDir, "dupe.mp4");
        vm.SetItems([new PlaylistItem(path, 1), new PlaylistItem(path, 1), new PlaylistItem(Path.Combine(scope.RootDir, "other.mp4"), 1)]);
        vm.RemoveDuplicates().Should().Be(1);
        vm.Model.Items.Should().HaveCount(2);
        vm.Model.Items[0].FilePath.Should().Be(path);
    }
    [Fact]
    public void RepeatOne_RequestsSeekInsteadOfReloadingCurrentItem()
    {
        using var scope = new TempTestScope();
        var config = new ConfigService(Path.Combine(scope.RootDir, "config.json"));
        var vm = new PlaylistViewModel(config, new FileOperationService(), new PlaylistIoService());
        var item = new PlaylistItem(scope.CreateDummyFile("repeat.mp4", 64), 64, duration: 10);
        vm.SetItems([item]);
        vm.RepeatMode = RepeatMode.One;
        vm.PlayAt(0);

        var playRequests = 0;
        var repeatRequests = 0;
        vm.PlayRequested += _ => playRequests++;
        vm.RepeatCurrentRequested += _ => repeatRequests++;

        vm.Next(fromEndOfFile: true).Should().BeSameAs(item);
        playRequests.Should().Be(0);
        repeatRequests.Should().Be(1);
    }

    [Fact]
    public void RemovePaths_RemovesBatchItemsInLinearPassAndUpdatesRows()
    {
        using var scope = new TempTestScope();
        var config = new ConfigService(Path.Combine(scope.RootDir, "config.json"));
        var vm = new PlaylistViewModel(config, new FileOperationService(), new PlaylistIoService());

        var items = Enumerable.Range(1, 10)
            .Select(i => new PlaylistItem(Path.Combine(scope.RootDir, $"video_{i:D2}.mp4"), 1024))
            .ToList();
        vm.SetItems(items);
        vm.PlayAt(2);

        var toRemove = items.Where((_, idx) => idx % 2 == 0).Select(x => x.FilePath).ToList();
        var removedCount = vm.RemovePaths(toRemove);

        removedCount.Should().Be(5);
        vm.Model.Count.Should().Be(5);
        vm.Items.Should().HaveCount(5);
        vm.Items.Select(r => r.FileName).Should().Equal(
            "video_02.mp4", "video_04.mp4", "video_06.mp4", "video_08.mp4", "video_10.mp4");
    }

    [Fact]
    public async Task MoveToFavoriteSlot_ThenExecuteUndo_MovesFileBackAndUpdatesPlaylistAndStore()
    {
        using var scope = new TempTestScope();
        var sourceDir = scope.CreateSubDir("Inbox");
        var favDir = scope.CreateSubDir("Favorites");
        var clipPath = scope.CreateDummyFile(Path.Combine("Inbox", "sample_clip.mp4"), 256);
        var otherPath = scope.CreateDummyFile(Path.Combine("Inbox", "keep_clip.mp4"), 256);

        var config = new ConfigService(Path.Combine(scope.RootDir, "config.json"));
        config.Update(cfg => cfg.FavoriteFolders[0] = favDir);

        await using var store = new MediaLibraryStore(Path.Combine(scope.RootDir, "library.db"));
        await store.SavePlaybackPositionAsync(clipPath, 42.5);

        var vm = new PlaylistViewModel(config, new FileOperationService(), new PlaylistIoService(), store);
        vm.SetItems([
            new PlaylistItem(otherPath, 256),
            new PlaylistItem(clipPath, 256)
        ]);
        vm.PlayAt(1);

        var moved = await vm.MoveToFavoriteSlotAsync(1);
        moved.Should().BeTrue();
        vm.CanUndo.Should().BeTrue();

        File.Exists(clipPath).Should().BeFalse();
        var expectedDest = Path.Combine(favDir, "sample_clip.mp4");
        File.Exists(expectedDest).Should().BeTrue();
        vm.Model.Count.Should().Be(1);
        vm.Items.Should().ContainSingle(r => r.FilePath == otherPath);

        var undone = vm.ExecuteUndo();
        undone.Should().BeTrue();
        vm.CanUndo.Should().BeFalse();

        File.Exists(clipPath).Should().BeTrue();
        File.Exists(expectedDest).Should().BeFalse();
        vm.Model.Count.Should().Be(2);
        vm.Items.Should().Contain(r => string.Equals(r.FilePath, clipPath, StringComparison.OrdinalIgnoreCase));

        await Task.Delay(120);
        var restoredEntry = await store.GetEntryAsync(clipPath);
        restoredEntry.Should().NotBeNull();
        restoredEntry!.LastPosition.Should().BeApproximately(42.5, 0.01);
    }

    [Fact]
    public async Task RefreshPlaylistItemsAsync_WithGroupingOnWorkerThread_CreatesHeadersWithoutCrash()
    {
        using var scope = new TempTestScope();
        var config = new ConfigService(Path.Combine(scope.RootDir, "config.json"));
        var vm = new PlaylistViewModel(config, new FileOperationService(), new PlaylistIoService());

        var items = Enumerable.Range(0, 100)
            .Select(i => new PlaylistItem(Path.Combine(scope.RootDir, $"Folder{i % 4}", $"clip_{i:D3}.mp4"), 100))
            .ToList();
        vm.SetItems(items);
        vm.GroupByFolder = true;

        await vm.RefreshPlaylistItemsAsync();

        var headers = vm.Items.Where(r => r.IsGroupHeader).ToList();
        headers.Should().HaveCount(4);
        headers.Should().OnlyContain(h => h.ToggleExpandCommand != null);
        vm.Items.Count(r => !r.IsGroupHeader).Should().Be(100);

        headers[0].ToggleExpandCommand!.Execute(null);
        vm.Items.Count(r => !r.IsGroupHeader).Should().Be(75);
    }

    [Fact]
    public void PlaylistViewModel_ExposesZeroDiscontinuedFeatureMembers()
    {
        var members = typeof(PlaylistViewModel)
            .GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
            .Select(m => m.Name)
            .ToList();

        var disallowed = new[]
        {
            string.Concat("Auto", "Volume"),
            string.Concat("Duplicate", "Detector"),
            string.Concat("Export", "Srt")
        };

        foreach (var fragment in disallowed)
        {
            members.Should().NotContain(m => m.Contains(fragment, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public async Task RecyclePathsAsync_AwaitsStopPlaybackBeforeFileAction_AndRemovesSoleItemCleanly()
    {
        using var scope = new TempTestScope();
        var config = new ConfigService(Path.Combine(scope.RootDir, "config.json"));
        var vm = new PlaylistViewModel(config, new FileOperationService(), new PlaylistIoService());

        var events = new List<string>();
        vm.StopPlaybackBeforeFileActionAsync += async () =>
        {
            events.Add("stop:begin");
            await Task.Delay(40);
            events.Add("stop:end");
        };
        vm.StatusMessage += msg => events.Add($"status:{msg}");

        var ghostPath = Path.Combine(scope.RootDir, "sole_clip.mp4");
        vm.SetItems([new PlaylistItem(ghostPath, 512)]);
        vm.PlayAt(0);

        var count = await vm.RecyclePathsAsync([ghostPath]);

        count.Should().Be(1);
        vm.Model.Count.Should().Be(0);
        vm.Model.CurrentItem.Should().BeNull();
        events.Should().ContainInOrder("stop:begin", "stop:end", "status:Recycled sole_clip.mp4");
    }

    [Fact]
    public void PlaylistItemViewModel_FormatsSizeAndDuration_AndNotifiesOnRefreshMetadata()
    {
        var videoPath = @"C:\Media\episode_01.mp4";
        var unprobedVideo = new PlaylistItem(videoPath, 2048);
        var videoRow = new PlaylistItemViewModel(unprobedVideo, 0);

        videoRow.DurationText.Should().BeEmpty();
        videoRow.SizeText.Should().Be("2.0 KB");

        var changedProps = new List<string?>();
        videoRow.PropertyChanged += (_, e) => changedProps.Add(e.PropertyName);

        unprobedVideo.Duration = 75.0;
        videoRow.RefreshMetadata();

        videoRow.DurationText.Should().Be("01:15");
        videoRow.SizeText.Should().Be("2.0 KB");
        changedProps.Should().Contain(nameof(PlaylistItemViewModel.DurationText));
        changedProps.Should().Contain(nameof(PlaylistItemViewModel.SizeText));

        var imageRow = new PlaylistItemViewModel(new PlaylistItem(@"C:\Media\still.png", 1_572_864), 1);
        imageRow.DurationText.Should().BeEmpty();
        imageRow.SizeText.Should().Be("1.5 MB");
    }

    [Fact]
    public async Task LoadFolderWatchProgressAsync_HydratesCachedDurationAndResolutionAndWatchProgress()
    {
        using var scope = new TempTestScope();
        var folder = scope.CreateSubDir("Season1");
        var clipPath = scope.CreateDummyFile(Path.Combine("Season1", "ep01.mkv"), 256);

        var config = new ConfigService(Path.Combine(scope.RootDir, "config.json"));
        await using var store = new MediaLibraryStore(Path.Combine(scope.RootDir, "library.db"));
        var lastWriteTicks = File.GetLastWriteTimeUtc(clipPath).Ticks;
        await store.UpsertMetadataAsync(clipPath, 256, lastWriteTicks, MediaType.Video, 185.0, 1920, 1080);
        await store.SavePlaybackPositionAsync(clipPath, 46.25);

        var vm = new PlaylistViewModel(config, new FileOperationService(), new PlaylistIoService(), store);
        vm.SetItems([new PlaylistItem(clipPath, 256)]);

        vm.Items.Should().ContainSingle();
        vm.Items[0].DurationText.Should().BeEmpty();
        vm.Items[0].SizeText.Should().Be("256 B");

        await vm.LoadFolderWatchProgressAsync(folder);

        vm.Items[0].DurationText.Should().Be("03:05");
        vm.Items[0].ResolutionText.Should().Be("1920 x 1080");
        vm.Items[0].SizeText.Should().Be("256 B");
        vm.Items[0].WatchProgress.Should().BeApproximately(0.25, 0.01);
    }

    [Fact]
    public void Shuffle_None_UsesDeckWithoutRepeats_AndPreviousUsesHistory()
    {
        using var scope = new TempTestScope();
        var vm = new PlaylistViewModel(new ConfigService(Path.Combine(scope.RootDir, "config.json")), new FileOperationService(), new PlaylistIoService());
        var items = Enumerable.Range(1, 3).Select(i => new PlaylistItem(scope.CreateDummyFile($"shuffle_{i}.mp4", 1), 1)).ToList();
        vm.SetItems(items);
        vm.PlayAt(0);
        vm.IsShuffled = true;
        vm.RepeatMode = RepeatMode.None;

        var first = vm.Next();
        var second = vm.Next();
        vm.Next().Should().BeNull();
        first.Should().NotBeNull();
        second.Should().NotBeNull();
        first.Should().NotBe(second);
        vm.Previous().Should().BeSameAs(first);
    }

    [Fact]
    public void FilteredNavigation_UsesVisibleItemsAndReportsFilteredCount()
    {
        using var scope = new TempTestScope();
        var vm = new PlaylistViewModel(new ConfigService(Path.Combine(scope.RootDir, "config.json")), new FileOperationService(), new PlaylistIoService());
        var first = new PlaylistItem(scope.CreateDummyFile("a.mp4", 1), 1);
        var second = new PlaylistItem(scope.CreateDummyFile("target_clip.mp4", 1), 1);
        var image = new PlaylistItem(scope.CreateDummyFile("c.jpg", 1), 1);
        vm.SetItems([first, second, image]);
        vm.SearchText = "target_clip";

        vm.ItemCountText.Should().Be("1 / 3 items");
        vm.Next().Should().BeSameAs(second);
    }

    [Fact]
    public async Task FavoriteMove_SameFolderIsNoOp_AndBatchUndoRestoresAllFiles()
    {
        using var scope = new TempTestScope();
        var folder = scope.CreateSubDir("Favorites");
        var config = new ConfigService(Path.Combine(scope.RootDir, "config.json"));
        config.Update(cfg => cfg.FavoriteFolders[0] = folder);
        var samePath = scope.CreateDummyFile(Path.Combine("Favorites", "already.mp4"), 1);
        var vm = new PlaylistViewModel(config, new FileOperationService(), new PlaylistIoService());
        vm.SetItems([new PlaylistItem(samePath, 1)]);
        (await vm.MoveToFavoriteSlotAsync(1)).Should().BeFalse();
        vm.Model.Count.Should().Be(1);
        vm.CanUndo.Should().BeFalse();

        var one = scope.CreateDummyFile("one.mp4", 1);
        var two = scope.CreateDummyFile("two.mp4", 1);
        vm.SetItems([new PlaylistItem(one, 1), new PlaylistItem(two, 1)]);
        (await vm.MoveToFavoriteSlotAsync(1, [one, two])).Should().BeTrue();
        vm.ExecuteUndo().Should().BeTrue();
        File.Exists(one).Should().BeTrue();
        File.Exists(two).Should().BeTrue();
    }

    [Fact]
    public async Task MediaFilterAndPlaylistModePersistence_WorkAndSurviveReload()
    {
        using var scope = new TempTestScope();
        var configPath = Path.Combine(scope.RootDir, "config.json");
        var folder = scope.CreateSubDir("Mix");
        var vidDone = scope.CreateDummyFile(Path.Combine("Mix", "done.mp4"), 200);
        var vidNew = scope.CreateDummyFile(Path.Combine("Mix", "new.mp4"), 200);
        var img = scope.CreateDummyFile(Path.Combine("Mix", "pic.jpg"), 100);

        var config1 = new ConfigService(configPath);
        await using var store = new MediaLibraryStore(Path.Combine(scope.RootDir, "library.db"));
        await store.UpsertMetadataAsync(vidDone, 200, File.GetLastWriteTimeUtc(vidDone).Ticks, MediaType.Video, 100.0, 1280, 720);
        await store.SavePlaybackPositionAsync(vidDone, 95.0); // >= 90% watched

        var vm1 = new PlaylistViewModel(config1, new FileOperationService(), new PlaylistIoService(), store);
        vm1.SetItems([new PlaylistItem(vidDone, 200, 100.0), new PlaylistItem(vidNew, 200, 100.0), new PlaylistItem(img, 100)]);
        await vm1.LoadFolderWatchProgressAsync(folder);

        vm1.MediaFilter = PlaylistMediaFilter.Videos;
        vm1.Items.Select(i => i.FilePath).Should().BeEquivalentTo([vidDone, vidNew]);

        vm1.MediaFilter = PlaylistMediaFilter.Images;
        vm1.Items.Select(i => i.FilePath).Should().BeEquivalentTo([img]);

        vm1.MediaFilter = PlaylistMediaFilter.Unwatched;
        vm1.Items.Select(i => i.FilePath).Should().BeEquivalentTo([vidNew, img]);

        vm1.IsShuffled = true;
        vm1.RepeatMode = RepeatMode.One;
        vm1.GroupByFolder = true;

        // Rehydrate from saved config on a new instance
        var config2 = new ConfigService(configPath);
        var vm2 = new PlaylistViewModel(config2, new FileOperationService(), new PlaylistIoService(), store);
        vm2.IsShuffled.Should().BeTrue();
        vm2.RepeatMode.Should().Be(RepeatMode.One);
        vm2.GroupByFolder.Should().BeTrue();
    }

    [Fact]
    public void GroupByFolder_AndGroupByParentFolder_RespectSortModeAndRenderNestedHierarchy()
    {
        using var scope = new TempTestScope();
        var configPath = Path.Combine(scope.RootDir, "group_sort_config.json");
        var config = new ConfigService(configPath);
        var vm = new PlaylistViewModel(config, new FileOperationService(), new PlaylistIoService());

        var smallDir = scope.CreateSubDir("SmallDir");
        var hugeDir = scope.CreateSubDir("HugeDir");
        var smallClip = new PlaylistItem(Path.Combine(smallDir, "tiny.mp4"), 100);
        var hugeSmall = new PlaylistItem(Path.Combine(hugeDir, "part_a.mp4"), 500);
        var hugeBig = new PlaylistItem(Path.Combine(hugeDir, "part_z.mp4"), 900);

        vm.SetItems([smallClip, hugeSmall, hugeBig]);
        vm.GroupByFolder = true;
        vm.SortMode = SortMode.SizeDesc;

        // Folder header ordering AND file ordering within folder must honor SizeDesc (not path alphabetical).
        var headers = vm.Items.Where(r => r.IsGroupHeader).ToList();
        headers.Select(h => h.GroupTitle).Should().Equal("HugeDir", "SmallDir");
        vm.Items.Where(r => !r.IsGroupHeader).Select(r => r.FileName)
            .Should().Equal("part_z.mp4", "part_a.mp4", "tiny.mp4");

        // Parent folder mode with root + nested subfolders under one parent folder
        var parentRoot = scope.CreateSubDir("ShowRoot");
        var subAlphaDeep = Path.Combine(parentRoot, "Alpha", "Arc1");
        var subBeta = Path.Combine(parentRoot, "Beta");
        Directory.CreateDirectory(subAlphaDeep);
        Directory.CreateDirectory(subBeta);

        vm.SetFolderItems(parentRoot,
        [
            new(Path.Combine(parentRoot, "intro.mp4"), 100),
            new(Path.Combine(subBeta, "beta.mp4"), 400),
            new(Path.Combine(subAlphaDeep, "alpha.mp4"), 800)
        ]);
        vm.GroupByParentFolder = true;
        vm.SortMode = SortMode.SizeDesc;

        var parentHeaders = vm.Items.Where(r => r.IsGroupHeader).ToList();
        parentHeaders.Select(h => h.GroupTitle).Should().Equal("ShowRoot", "Alpha", "Arc1", "Beta");
        parentHeaders[0].GroupDepth.Should().Be(0);
        parentHeaders[1].GroupDepth.Should().Be(1);

        // Collapsing top parent header hides nested subfolder headers and all nested files.
        parentHeaders[0].ToggleExpandCommand!.Execute(null);
        vm.Items.Should().ContainSingle().Which.IsGroupHeader.Should().BeTrue();

        // GroupByParentFolder preference persists cleanly.
        var reloadedVm = new PlaylistViewModel(new ConfigService(configPath), new FileOperationService(), new PlaylistIoService());
        reloadedVm.GroupByParentFolder.Should().BeTrue();
    }

    [Fact]
    public void GroupHeaders_DisplayCombinedTotalSize_AndSortGroupsIndependentlyFromFiles()
    {
        using var scope = new TempTestScope();
        var configPath = Path.Combine(scope.RootDir, "dual_sort_config.json");
        var config = new ConfigService(configPath);
        var vm = new PlaylistViewModel(config, new FileOperationService(), new PlaylistIoService());

        var rootDir = scope.CreateSubDir("BigParent");
        var lightSub = Path.Combine(rootDir, "AlphaLight");
        var heavySub = Path.Combine(rootDir, "ZetaHeavy");
        Directory.CreateDirectory(lightSub);
        Directory.CreateDirectory(heavySub);

        vm.SetFolderItems(rootDir,
        [
            new(Path.Combine(lightSub, "c2.mp4"), 1024),
            new(Path.Combine(lightSub, "c1.mp4"), 2048),       // lightSub = 3.0 KB total
            new(Path.Combine(heavySub, "part10.mp4"), 10240),
            new(Path.Combine(heavySub, "part2.mp4"), 20480)    // heavySub = 30.0 KB total
        ]);
        vm.GroupByParentFolder = true;
        vm.IsGrouped.Should().BeTrue();

        // Sort folders by largest total size while keeping files inside each folder sorted naturally by name!
        vm.GroupSortMode = SortMode.SizeDesc;
        vm.SortMode = SortMode.NameAsc;

        var headers = vm.Items.Where(r => r.IsGroupHeader).ToList();
        headers.Select(h => h.GroupTitle).Should().Equal("BigParent", "ZetaHeavy", "AlphaLight");

        headers[0].GroupTotalSizeBytes.Should().Be(33792);
        headers[0].GroupCountText.Should().Be("(4) \u2022 33.0 KB");

        headers[1].GroupTotalSizeBytes.Should().Be(30720);
        headers[1].GroupCountText.Should().Be("(2) \u2022 30.0 KB");

        headers[2].GroupTotalSizeBytes.Should().Be(3072);
        headers[2].GroupCountText.Should().Be("(2) \u2022 3.0 KB");

        vm.Items.Where(r => !r.IsGroupHeader).Select(r => r.FileName)
            .Should().Equal("part2.mp4", "part10.mp4", "c1.mp4", "c2.mp4");

        // Verify persistence across ViewModel reload
        var reloaded = new PlaylistViewModel(new ConfigService(configPath), new FileOperationService(), new PlaylistIoService());
        reloaded.GroupSortMode.Should().Be(SortMode.SizeDesc);
        reloaded.SortMode.Should().Be(SortMode.NameAsc);
        reloaded.SelectedGroupSortOption.Mode.Should().Be(SortMode.SizeDesc);
    }

    [Fact]
    public void FolderTree_TrimsRoot_RollsUpRecursively_AndHonorsFiltersAndCollapseCommands()
    {
        using var scope = new TempTestScope();
        var config = new ConfigService(Path.Combine(scope.RootDir, "tree_config.json"));
        var vm = new PlaylistViewModel(config, new FileOperationService(), new PlaylistIoService());
        var root = scope.CreateSubDir("Media");
        var season1 = Path.Combine(root, "Series", "Season 1");
        var season2 = Path.Combine(root, "Series", "Season 2");
        var nested = Path.Combine(season1, "Arc");
        Directory.CreateDirectory(nested);
        Directory.CreateDirectory(season2);

        vm.SetFolderItems(root,
        [
            new(Path.Combine(nested, "Ep01.mp4"), 100, duration: 10),
            new(Path.Combine(nested, "Ep02.mp4"), 200, duration: 20),
            new(Path.Combine(season2, "Ep03.mp4"), 700, duration: 30)
        ]);
        vm.GroupByParentFolder = true;
        vm.GroupSortMode = SortMode.SizeDesc;

        var headers = vm.Items.Where(r => r.IsGroupHeader).ToList();
        headers.Select(h => h.GroupTitle).Should().Equal("Series", "Season 2", "Season 1", "Arc");
        headers[0].GroupCountText.Should().Contain("(3)");
        headers[0].GroupTotalSizeBytes.Should().Be(1000);
        headers[0].GroupSummaryTooltip.Should().Contain(root);
        headers[0].GroupSummaryTooltip.Should().Contain("2 subfolders");

        vm.SearchText = "Ep01";
        vm.Items.Where(r => r.IsGroupHeader).Should().ContainSingle();
        vm.Items.Should().ContainSingle(r => !r.IsGroupHeader && r.FileName == "Ep01.mp4");

        vm.SearchText = string.Empty;
        vm.CollapseAllGroups();
        vm.Items.Should().OnlyContain(r => r.IsGroupHeader);
        vm.ExpandAllGroups();
        vm.Items.Should().Contain(r => !r.IsGroupHeader && r.FileName == "Ep03.mp4");
        vm.GroupByFolder.Should().BeFalse();
        vm.GroupByFolder = true;
        vm.GroupByParentFolder.Should().BeFalse();
    }
}
