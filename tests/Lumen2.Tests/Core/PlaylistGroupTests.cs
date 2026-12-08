using FluentAssertions;
using Lumen2.Core.Models;

namespace Lumen2.Tests.Core;

public sealed class PlaylistGroupTests
{
    private static List<PlaylistItem> CreateItems() =>
    [
        new(@"C:\Videos\Season 2\Episode 1.mp4", 100),
        new(@"C:\Videos\Season 1\Episode 2.mp4", 200),
        new(@"D:\Movies\Movie A.mkv", 300),
        new(@"C:\Videos\Season 1\Episode 1.mp4", 400),
        new(@"C:\Videos\Season 2\Episode 2.mp4", 500)
    ];

    [Fact]
    public void GroupByFolder_True_SortsByFolderThenName()
    {
        var model = new PlaylistModel { GroupByFolder = true };
        model.SetItems(CreateItems());
        model.SetSortMode(SortMode.NameAsc);

        var items = model.Items;
        items.Should().HaveCount(5);

        items[0].FileName.Should().Be("Movie A.mkv");
        items[0].FolderPath.Should().Be(@"D:\Movies");

        items[1].FileName.Should().Be("Episode 1.mp4");
        items[1].FolderPath.Should().Be(@"C:\Videos\Season 1");

        items[2].FileName.Should().Be("Episode 2.mp4");
        items[2].FolderPath.Should().Be(@"C:\Videos\Season 1");

        items[3].FileName.Should().Be("Episode 1.mp4");
        items[3].FolderPath.Should().Be(@"C:\Videos\Season 2");

        items[4].FileName.Should().Be("Episode 2.mp4");
        items[4].FolderPath.Should().Be(@"C:\Videos\Season 2");
    }

    [Fact]
    public void GroupByFolder_False_SortsGlobally()
    {
        var model = new PlaylistModel { GroupByFolder = false };
        model.SetItems(CreateItems());
        model.SetSortMode(SortMode.SizeAsc);

        model.Items.Select(i => i.FileSize).Should().Equal(100, 200, 300, 400, 500);
    }

    [Fact]
    public void GroupByFolder_CollapsesDifferentFolderCasingsIntoSingleGroup()
    {
        var model = new PlaylistModel { GroupByFolder = true };
        model.SetItems(new[]
        {
            new PlaylistItem(@"C:\Videos\Season 1\Episode 2.mp4", 100),
            new PlaylistItem(@"c:\videos\season 1\Episode 1.mp4", 100),
            new PlaylistItem(@"C:\Zebra\Clip.mp4", 100),
        });

        model.Items.Select(i => i.FileName).Should().Equal(
            "Episode 1.mp4",
            "Episode 2.mp4",
            "Clip.mp4");
    }

    [Fact]
    public void GroupByParentFolder_GroupsByGrandparentAndSubgroupsByFolder()
    {
        var model = new PlaylistModel { GroupByParentFolder = true };
        model.SetItems(new[]
        {
            new PlaylistItem(@"D:\SeriesB\Season 1\b1.mp4", 100, pixelWidth: 1920, pixelHeight: 1080),
            new PlaylistItem(@"C:\SeriesA\Season 2\a2.mp4", 100, pixelWidth: 640, pixelHeight: 480),
            new PlaylistItem(@"C:\SeriesA\Season 1\a1.mp4", 100, pixelWidth: 3840, pixelHeight: 2160),
        });

        model.SetSortMode(SortMode.ResolutionDesc);

        // SeriesA has max resolution 3840x2160 (via Season 1), SeriesB has 1920x1080.
        // Inside SeriesA under ResolutionDesc, Season 1 (3840x2160) precedes Season 2 (640x480).
        model.Items.Select(i => i.FileName).Should().Equal("a1.mp4", "a2.mp4", "b1.mp4");
    }

    [Fact]
    public void RemoveAtAndGetNext_AtGroupBoundary_JumpsToNextGroup()
    {
        var model = new PlaylistModel { GroupByFolder = true };
        model.SetItems(CreateItems());
        model.SetSortMode(SortMode.NameAsc);

        model.CurrentIndex = 2; // S1 E2
        int nextId = model.RemoveCurrentAndAdvance();

        nextId.Should().Be(2);
        model.Items[2].FileName.Should().Be("Episode 1.mp4");
        model.Items[2].FolderPath.Should().Be(@"C:\Videos\Season 2");
    }

    [Fact]
    public void SetFolderItems_WithGroupByParentFolder_GroupsRootAndSubfoldersUnderParentRespectingSort()
    {
        var model = new PlaylistModel { GroupByParentFolder = true };
        model.SetFolderItems(@"C:\Library",
        [
            new(@"C:\Library\root_intro.mp4", 100),
            new(@"C:\Library\Alpha\Nested\a1.mp4", 200),
            new(@"C:\Library\Beta\b1.mp4", 500)
        ]);

        model.SetSortMode(SortMode.SizeDesc);

        model.Items.Select(i => model.ResolveParentGroupKey(i)).Distinct().Should().Equal(@"C:\Library");
        // Within Library root: Beta (500B) > Alpha\Nested (200B) > root (100B)
        model.Items.Select(i => i.FileName).Should().Equal("b1.mp4", "a1.mp4", "root_intro.mp4");

        // Standard SetItems resets ParentRootFolder cleanly back to grandparent grouping
        model.SetItems([new(@"C:\Library\Beta\b1.mp4", 500)]);
        model.ParentRootFolder.Should().BeNull();
    }

    [Fact]
    public void SetGroupSortMode_OrdersGroupsBySizeWhileKeepingFilesSortedByName()
    {
        var model = new PlaylistModel { GroupByParentFolder = true };
        model.SetFolderItems(@"C:\Shows",
        [
            new(@"C:\Shows\SmallSeason\ep10.mp4", 100),
            new(@"C:\Shows\SmallSeason\ep02.mp4", 200),
            new(@"C:\Shows\BigSeason\b_clip.mp4", 900),
            new(@"C:\Shows\BigSeason\a_clip.mp4", 600)
        ]);

        model.SetGroupSortMode(SortMode.SizeDesc);
        model.SetSortMode(SortMode.NameAsc);

        // Groups ordered by total size descending (BigSeason=1500B before SmallSeason=300B),
        // while files inside each subfolder stay naturally sorted ascending by filename!
        model.Items.Select(i => i.FileName).Should().Equal(
            "a_clip.mp4",
            "b_clip.mp4",
            "ep02.mp4",
            "ep10.mp4");
    }
}
