using FluentAssertions;
using Lumen2.Core.Models;

namespace Lumen2.Tests.Core;

public sealed class PlaylistSortingTests
{
    [Fact]
    public void ReplacePreSortedItems_InvalidatesPathIndex()
    {
        var model = new PlaylistModel { GroupByFolder = false };
        var old = Item("old.mp4", 1);
        var first = Item("first.mp4", 1);
        var second = Item("second.mp4", 1);

        model.SetItems([old]);
        model.FindIndexByPath(old.FilePath).Should().Be(0);
        model.ReplacePreSortedItems([second, first]);

        model.FindIndexByPath(second.FilePath).Should().Be(0);
        model.FindIndexByPath(first.FilePath).Should().Be(1);
        model.FindIndexByPath(old.FilePath).Should().Be(-1);
    }

    [Fact]
    public void ManualSort_PreservesLoadedOrder()
    {
        var model = new PlaylistModel { GroupByFolder = false };
        var items = new[] { Item("z.mp4", 1), Item("a.mp4", 2), Item("m.mp4", 3) };
        model.SetSortMode(SortMode.Manual);
        model.SetItems(items);
        model.Items.Should().Equal(items);
    }
    private static PlaylistItem Item(
        string name,
        long size,
        double? duration = null,
        int? width = null,
        int? height = null) =>
        new($@"C:\test\{name}", size, duration, width, height);

    [Fact]
    public void SortByNameAsc_SortsNaturally()
    {
        var model = new PlaylistModel();
        model.SetItems(new[]
        {
            Item("file10.mp4", 100),
            Item("file2.mp4", 200),
            Item("file1.mp4", 300),
        });
        model.SetSortMode(SortMode.NameAsc);

        model.Items.Select(i => i.FileName).Should().Equal("file1.mp4", "file2.mp4", "file10.mp4");
    }

    [Fact]
    public void SortByNameDesc_ReverseNaturalOrder()
    {
        var model = new PlaylistModel();
        model.SetItems(new[]
        {
            Item("file1.mp4", 100),
            Item("file10.mp4", 200),
            Item("file2.mp4", 300),
        });
        model.SetSortMode(SortMode.NameDesc);

        model.Items.Select(i => i.FileName).Should().Equal("file10.mp4", "file2.mp4", "file1.mp4");
    }

    [Fact]
    public void SortBySizeAsc_SmallestFirst()
    {
        var model = new PlaylistModel();
        model.SetItems(new[]
        {
            Item("c.mp4", 300),
            Item("a.mp4", 100),
            Item("b.mp4", 200),
        });
        model.SetSortMode(SortMode.SizeAsc);

        model.Items.Select(i => i.FileSize).Should().Equal(100, 200, 300);
    }

    [Fact]
    public void SortBySizeDesc_LargestFirst()
    {
        var model = new PlaylistModel();
        model.SetItems(new[]
        {
            Item("a.mp4", 100),
            Item("c.mp4", 300),
            Item("b.mp4", 200),
        });
        model.SetSortMode(SortMode.SizeDesc);

        model.Items.Select(i => i.FileSize).Should().Equal(300, 200, 100);
    }

    [Fact]
    public void SortByDurationAsc_ShortestFirst_AndNullsLast()
    {
        var model = new PlaylistModel();
        model.SetItems(new[]
        {
            Item("unknown.mp4", 100, null),
            Item("c.mp4", 100, 180.0),
            Item("a.mp4", 100, 60.0),
            Item("b.mp4", 100, 120.0),
        });
        model.SetSortMode(SortMode.DurationAsc);

        model.Items.Select(i => i.FileName).Should().Equal("a.mp4", "b.mp4", "c.mp4", "unknown.mp4");
    }

    [Fact]
    public void SortByDurationDesc_LongestFirst_AndNullsLast()
    {
        var model = new PlaylistModel();
        model.SetItems(new[]
        {
            Item("unknown.mp4", 100, null),
            Item("a.mp4", 100, 60.0),
            Item("c.mp4", 100, 180.0),
            Item("b.mp4", 100, 120.0),
        });
        model.SetSortMode(SortMode.DurationDesc);

        model.Items.Select(i => i.FileName).Should().Equal("c.mp4", "b.mp4", "a.mp4", "unknown.mp4");
    }

    [Fact]
    public void SortByResolutionAsc_UsesPixelCountAndPlacesUnknownLast()
    {
        var model = new PlaylistModel { GroupByFolder = false };
        model.SetItems(new[]
        {
            Item("unknown.mp4", 100),
            Item("large.mp4", 100, width: 3840, height: 2160),
            Item("small.mp4", 100, width: 640, height: 480),
            Item("medium.mp4", 100, width: 1920, height: 1080),
        });

        model.SetSortMode(SortMode.ResolutionAsc);

        model.Items.Select(item => item.FileName).Should().Equal(
            "small.mp4",
            "medium.mp4",
            "large.mp4",
            "unknown.mp4");
    }

    [Fact]
    public void SortByResolutionDesc_UsesPixelCountAndPlacesUnknownLast()
    {
        var model = new PlaylistModel { GroupByFolder = false };
        model.SetItems(new[]
        {
            Item("small.mp4", 100, width: 640, height: 480),
            Item("unknown.mp4", 100),
            Item("large.mp4", 100, width: 3840, height: 2160),
        });

        model.SetSortMode(SortMode.ResolutionDesc);

        model.Items.Select(item => item.FileName).Should().Equal(
            "large.mp4",
            "small.mp4",
            "unknown.mp4");
    }

    [Fact]
    public void SortByResolution_EqualPixelCountsUseNaturalNameOrder()
    {
        var model = new PlaylistModel { GroupByFolder = false };
        model.SetItems(new[]
        {
            Item("image10.jpg", 100, width: 2000, height: 1000),
            Item("image2.jpg", 100, width: 1000, height: 2000),
        });

        model.SetSortMode(SortMode.ResolutionDesc);

        model.Items.Select(item => item.FileName).Should().Equal("image2.jpg", "image10.jpg");
    }

    [Fact]
    public void SortBySizeAndDuration_IsStableAcrossManyEqualKeysAndRepeatedResorts()
    {
        // Use > 16 items with identical keys so unstable IntroSort would reorder them.
        var items = Enumerable.Range(1, 40)
            .Reverse()
            .Select(i => Item($"clip_{i:D2}.mp4", size: 1024, duration: 15.0))
            .ToArray();

        var model = new PlaylistModel { GroupByFolder = false };
        model.SetSortMode(SortMode.SizeAsc);
        model.SetItems(items);

        var expectedOrder = Enumerable.Range(1, 40).Select(i => $"clip_{i:D2}.mp4").ToArray();
        model.Items.Select(i => i.FileName).Should().Equal(expectedOrder);

        // Reapplying sort repeatedly must stay identical.
        model.ReapplySort();
        model.Items.Select(i => i.FileName).Should().Equal(expectedOrder);

        model.SetSortMode(SortMode.SizeDesc);
        model.Items.Select(i => i.FileName).Should().Equal(expectedOrder);

        model.SetSortMode(SortMode.DurationAsc);
        model.Items.Select(i => i.FileName).Should().Equal(expectedOrder);

        model.SetSortMode(SortMode.DurationDesc);
        model.Items.Select(i => i.FileName).Should().Equal(expectedOrder);
    }

    [Fact]
    public void ReapplyResolutionSort_PreservesCurrentItemAfterMetadataArrives()
    {
        var model = new PlaylistModel { GroupByFolder = false };
        var first = Item("first.jpg", 100);
        var current = Item("current.jpg", 100);
        model.SetItems(new[] { first, current });
        model.SetSortMode(SortMode.ResolutionAsc);
        model.CurrentIndex = ReferenceEquals(model.Items[0], current) ? 0 : 1;
        model.CurrentItem.Should().BeSameAs(current);

        first.PixelWidth = 4000;
        first.PixelHeight = 3000;
        current.PixelWidth = 640;
        current.PixelHeight = 480;
        model.ReapplySort();

        model.Items[0].Should().BeSameAs(current);
        model.CurrentItem.Should().BeSameAs(current);
    }

    [Fact]
    public void SortByResolutionDesc_WithFolderGroupingOrdersGroupsByLargestItemAndUnknownLast()
    {
        var model = new PlaylistModel { GroupByFolder = true };
        model.SetItems(new[]
        {
            new PlaylistItem(@"C:\unknown\unknown.jpg", 100),
            new PlaylistItem(@"C:\small\small.jpg", 100, pixelWidth: 640, pixelHeight: 480),
            new PlaylistItem(@"C:\mixed\hd.jpg", 100, pixelWidth: 1920, pixelHeight: 1080),
            new PlaylistItem(@"C:\mixed\sd.jpg", 100, pixelWidth: 320, pixelHeight: 240),
            new PlaylistItem(@"C:\large\large.jpg", 100, pixelWidth: 3840, pixelHeight: 2160),
        });

        model.SetSortMode(SortMode.ResolutionDesc);

        model.Items.Select(item => item.FileName).Should().Equal(
            "large.jpg",
            "hd.jpg",
            "sd.jpg",
            "small.jpg",
            "unknown.jpg");
    }

    [Fact]
    public void SortByResolutionAsc_WithFolderGroupingOrdersGroupsBySmallestKnownItemAndUnknownLast()
    {
        var model = new PlaylistModel { GroupByFolder = true };
        model.SetItems(new[]
        {
            new PlaylistItem(@"C:\unknown\unknown.jpg", 100),
            new PlaylistItem(@"C:\medium\hd.jpg", 100, pixelWidth: 1920, pixelHeight: 1080),
            new PlaylistItem(@"C:\mixed\uhd.jpg", 100, pixelWidth: 3840, pixelHeight: 2160),
            new PlaylistItem(@"C:\mixed\tiny.jpg", 100, pixelWidth: 320, pixelHeight: 240),
        });

        model.SetSortMode(SortMode.ResolutionAsc);

        model.Items.Select(item => item.FileName).Should().Equal(
            "tiny.jpg",
            "uhd.jpg",
            "hd.jpg",
            "unknown.jpg");
    }

    [Fact]
    public void SortByResolution_EqualGroupAreaBreaksTiesByWidthHeightThenNaturalGroupName()
    {
        var model = new PlaylistModel { GroupByFolder = true };
        model.SetItems(new[]
        {
            new PlaylistItem(@"C:\Folder 10\a.jpg", 100, pixelWidth: 1920, pixelHeight: 1080),
            new PlaylistItem(@"C:\Folder 2\b.jpg", 100, pixelWidth: 1920, pixelHeight: 1080),
            new PlaylistItem(@"C:\Portrait\c.jpg", 100, pixelWidth: 1080, pixelHeight: 1920),
        });

        model.SetSortMode(SortMode.ResolutionDesc);

        model.Items.Select(item => item.FileName).Should().Equal("b.jpg", "a.jpg", "c.jpg");
    }

    [Fact]
    public void ReapplySort_WithDuplicatePathsPreservesTheExactCurrentOccurrence()
    {
        var model = new PlaylistModel { GroupByFolder = false };
        var firstOccurrence = new PlaylistItem(@"C:\test\duplicate.jpg", 100);
        var currentOccurrence = new PlaylistItem(@"C:\test\duplicate.jpg", 100);
        model.SetItems(new[] { firstOccurrence, currentOccurrence });
        model.CurrentIndex = 1;

        model.ReapplySort();

        model.CurrentItem.Should().BeSameAs(currentOccurrence);
    }

    [Fact]
    public void EmptyPlaylist_DoesNotThrow()
    {
        var model = new PlaylistModel();
        model.SetItems(Array.Empty<PlaylistItem>());
        model.SetSortMode(SortMode.NameAsc);
        model.Count.Should().Be(0);
        model.CurrentIndex.Should().Be(-1);
    }

    [Fact]
    public void SortPreservesCurrentItem()
    {
        var model = new PlaylistModel();
        var items = new[]
        {
            Item("c.mp4", 300),
            Item("a.mp4", 100),
            Item("b.mp4", 200),
        };
        model.SetItems(items);
        model.SetSortMode(SortMode.NameAsc);
        model.CurrentIndex = 1; // b.mp4

        model.SetSortMode(SortMode.SizeAsc);
        model.CurrentItem!.FileName.Should().Be("b.mp4");
    }
}
