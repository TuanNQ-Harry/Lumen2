using System.Diagnostics;
using FluentAssertions;
using Lumen2.App.ViewModels;
using Lumen2.Core.Models;
using Lumen2.Services;
using Lumen2.Tests.ViewModels;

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
}
