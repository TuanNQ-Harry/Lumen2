using FluentAssertions;
using Lumen2.App.ViewModels;
using Lumen2.Core.Models;
using Lumen2.Services;

namespace Lumen2.Tests.ViewModels;

public sealed class PlaylistFileSizeHydrationTests
{
    [Fact]
    public async Task HydrateMissingFileSizesAsync_FillsZeroFileSizes_AndUpdatesFolderGroupTotals()
    {
        using var scope = new TempTestScope();
        var firstFolder = scope.CreateSubDir("small");
        var secondFolder = scope.CreateSubDir("large");
        var firstPath = scope.CreateDummyFile(Path.Combine("small", "one.mp4"), 10);
        var secondPath = scope.CreateDummyFile(Path.Combine("large", "two.mp4"), 100);
        var thirdPath = scope.CreateDummyFile(Path.Combine("large", "three.mp4"), 200);
        var items = new[]
        {
            new PlaylistItem(firstPath, 0),
            new PlaylistItem(secondPath, 0),
            new PlaylistItem(thirdPath, 0)
        };

        var vm = CreateViewModel(scope);
        vm.SetItems(items);
        vm.GroupByParentFolder = true;
        vm.GroupSortMode = SortMode.SizeDesc;

        vm.Items.Where(row => row.IsGroupHeader).Should().NotBeEmpty()
            .And.OnlyContain(row => row.GroupSizeText == string.Empty);

        await vm.HydrateMissingFileSizesAsync();

        items.Select(item => item.FileSize).Should().Equal(10, 100, 200);
        var headers = vm.Items.Where(row => row.IsGroupHeader).ToList();
        headers.Should().OnlyContain(row => !string.IsNullOrEmpty(row.GroupSizeText));
        headers.Should().OnlyContain(row => row.GroupCountText.Contains(" • ", StringComparison.Ordinal));

        headers.Where(row => row.GroupSubfolderCount == 0)
            .Select(row => row.GroupFolderPath)
            .Should().StartWith(secondFolder);
    }

    [Fact]
    public async Task HydrateMissingFileSizesAsync_SkipsStreamUrls_AndPreservesPositiveSizes()
    {
        using var scope = new TempTestScope();
        var filePath = scope.CreateDummyFile("known.mp4", 64);
        var stream = new PlaylistItem("https://example.test/live", 0);
        var known = new PlaylistItem(filePath, 12345);
        var vm = CreateViewModel(scope);
        vm.SetItems([stream, known]);

        await vm.HydrateMissingFileSizesAsync();

        stream.FileSize.Should().Be(0);
        known.FileSize.Should().Be(12345);
    }

    [Fact]
    public async Task LoadFoldersWatchProgressAsync_HydratesMissingFileSizeFromLibraryStore()
    {
        using var scope = new TempTestScope();
        var filePath = scope.CreateDummyFile("cached.mp4", 12);
        await using var store = new MediaLibraryStore(Path.Combine(scope.RootDir, "library.db"));
        await store.UpsertMetadataAsync(filePath, 98765, 123, MediaType.Video, duration: 42.0);

        var item = new PlaylistItem(filePath, 0);
        var vm = new PlaylistViewModel(
            new ConfigService(Path.Combine(scope.RootDir, "config.json")),
            new FileOperationService(),
            new PlaylistIoService(),
            store);
        vm.SetItems([item]);

        await vm.LoadFoldersWatchProgressAsync([item.FolderPath]);

        item.FileSize.Should().Be(98765);
    }

    private static PlaylistViewModel CreateViewModel(TempTestScope scope) =>
        new(
            new ConfigService(Path.Combine(scope.RootDir, "config.json")),
            new FileOperationService(),
            new PlaylistIoService());
}
