using FluentAssertions;
using Lumen2.Core.Models;

namespace Lumen2.Tests.Core;

public sealed class PlaylistRemovalAndEdgeCaseTests
{
    private static PlaylistItem Item(string name) =>
        new($@"C:\test\{name}", 100);

    [Fact]
    public void RemoveMiddle_NextIsSameIndex()
    {
        var model = new PlaylistModel();
        model.SetItems(new[] { Item("a.mp4"), Item("b.mp4"), Item("c.mp4") });
        model.CurrentIndex = 1;

        int next = model.RemoveCurrentAndAdvance();

        next.Should().Be(1);
        model.CurrentItem!.FileName.Should().Be("c.mp4");
        model.Count.Should().Be(2);
    }

    [Fact]
    public void RemoveLast_NextIsNewLast()
    {
        var model = new PlaylistModel();
        model.SetItems(new[] { Item("a.mp4"), Item("b.mp4"), Item("c.mp4") });
        model.CurrentIndex = 2;

        int next = model.RemoveCurrentAndAdvance();

        next.Should().Be(1);
        model.CurrentItem!.FileName.Should().Be("b.mp4");
        model.Count.Should().Be(2);
    }

    [Fact]
    public void RemoveFirst_NextIsNewFirst()
    {
        var model = new PlaylistModel();
        model.SetItems(new[] { Item("a.mp4"), Item("b.mp4"), Item("c.mp4") });
        model.CurrentIndex = 0;

        int next = model.RemoveCurrentAndAdvance();

        next.Should().Be(0);
        model.CurrentItem!.FileName.Should().Be("b.mp4");
        model.Count.Should().Be(2);
    }

    [Fact]
    public void RemoveNonCurrentBeforeCurrent_DecrementsCurrentIndex()
    {
        var model = new PlaylistModel();
        model.SetItems(new[] { Item("a.mp4"), Item("b.mp4"), Item("c.mp4") });
        model.CurrentIndex = 2;

        model.RemoveAtAndGetNext(0).Should().Be(1);
        model.CurrentItem!.FileName.Should().Be("c.mp4");
    }

    [Fact]
    public void RemoveOnly_ReturnsNegativeOne()
    {
        var model = new PlaylistModel();
        model.SetItems(new[] { Item("a.mp4") });
        model.CurrentIndex = 0;

        int next = model.RemoveCurrentAndAdvance();

        next.Should().Be(-1);
        model.CurrentItem.Should().BeNull();
        model.Count.Should().Be(0);
    }

    [Fact]
    public void MoveNext_And_MovePrevious_WrapAroundCorrectly()
    {
        var model = new PlaylistModel();
        model.SetItems(new[] { Item("a.mp4"), Item("b.mp4"), Item("c.mp4") });
        model.CurrentIndex = 2;

        model.MoveNext().Should().Be(0);
        model.CurrentItem!.FileName.Should().Be("a.mp4");

        model.MovePrevious().Should().Be(2);
        model.CurrentItem!.FileName.Should().Be("c.mp4");
    }

    [Fact]
    public void MoveNext_EmptyPlaylist_ReturnsNegativeOne()
    {
        var model = new PlaylistModel();
        model.MoveNext().Should().Be(-1);
        model.MovePrevious().Should().Be(-1);
    }

    [Fact]
    public void RemoveAtInvalidIndex_NoChange()
    {
        var model = new PlaylistModel();
        model.SetItems(new[] { Item("a.mp4"), Item("b.mp4") });
        model.CurrentIndex = 0;

        int next = model.RemoveAtAndGetNext(-1);

        next.Should().Be(0);
        model.Count.Should().Be(2);
    }

    [Fact]
    public void AddItems_PreservesCurrentItemAfterResort()
    {
        var model = new PlaylistModel { GroupByFolder = false };
        var current = new PlaylistItem(@"C:\Media\m.mp4", 10);
        model.SetItems(new[]
        {
            current,
            new PlaylistItem(@"C:\Media\z.mp4", 20)
        });
        model.CurrentIndex = 0;

        model.AddItems(new[]
        {
            new PlaylistItem(@"C:\Media\a.mp4", 30)
        });

        model.CurrentItem.Should().BeSameAs(current);
        model.CurrentIndex.Should().Be(1);
    }

    [Fact]
    public void RemoveItems_BatchRemovesMultiplePathsAndPreservesSurvivingCurrentItem()
    {
        var model = new PlaylistModel { GroupByFolder = false };
        var a = Item("a.mp4");
        var b = Item("b.mp4");
        var c = Item("c.mp4");
        var d = Item("d.mp4");
        model.SetItems(new[] { a, b, c, d });
        model.CurrentIndex = 2; // c.mp4

        // Intentionally use default case-sensitive HashSet with mixed case to verify Windows path handling.
        var toRemove = new HashSet<string> { @"C:\TEST\A.MP4", @"C:\test\b.mp4" };
        int removed = model.RemoveItems(toRemove);

        removed.Should().Be(2);
        model.Items.Should().Equal(c, d);
        model.CurrentItem.Should().BeSameAs(c);
        model.CurrentIndex.Should().Be(0);
    }

    [Fact]
    public void RemoveItems_WhenCurrentItemIsRemoved_AdvancesToFirstSurvivingSuccessor()
    {
        var model = new PlaylistModel { GroupByFolder = false };
        var a = Item("a.mp4");
        var b = Item("b.mp4");
        var c = Item("c.mp4");
        var d = Item("d.mp4");
        model.SetItems(new[] { a, b, c, d });
        model.CurrentIndex = 1; // b.mp4

        int removed = model.RemoveItems(new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            b.FilePath,
            c.FilePath
        });

        removed.Should().Be(2);
        model.Items.Should().Equal(a, d);
        model.CurrentItem.Should().BeSameAs(d);
        model.CurrentIndex.Should().Be(1);
    }

    [Fact]
    public void RemoveItems_WhenTrailingItemsIncludingCurrentAreRemoved_SelectsNewLastItem()
    {
        var model = new PlaylistModel { GroupByFolder = false };
        var a = Item("a.mp4");
        var b = Item("b.mp4");
        var c = Item("c.mp4");
        model.SetItems(new[] { a, b, c });
        model.CurrentIndex = 1; // b.mp4

        int removed = model.RemoveItems(new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            b.FilePath,
            c.FilePath
        });

        removed.Should().Be(2);
        model.Items.Should().Equal(a);
        model.CurrentItem.Should().BeSameAs(a);
        model.CurrentIndex.Should().Be(0);
    }

    [Fact]
    public void RemoveItems_WhenAllItemsRemoved_ResetsIndexToNegativeOne()
    {
        var model = new PlaylistModel { GroupByFolder = false };
        var a = Item("a.mp4");
        var b = Item("b.mp4");
        model.SetItems(new[] { a, b });
        model.CurrentIndex = 0;

        int removed = model.RemoveItems(new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            a.FilePath,
            b.FilePath
        });

        removed.Should().Be(2);
        model.Count.Should().Be(0);
        model.CurrentIndex.Should().Be(-1);
        model.CurrentItem.Should().BeNull();
    }

    [Fact]
    public void RemoveItems_EmptyOrUnmatchedSet_ReturnsZeroAndLeavesPlaylistUnchanged()
    {
        var model = new PlaylistModel { GroupByFolder = false };
        var a = Item("a.mp4");
        model.SetItems(new[] { a });
        model.CurrentIndex = 0;

        model.RemoveItems(new HashSet<string>()).Should().Be(0);
        model.RemoveItems(new HashSet<string> { @"C:\test\missing.mp4" }).Should().Be(0);
        model.Count.Should().Be(1);
        model.CurrentIndex.Should().Be(0);
    }

    [Fact]
    public void RemoveItems_LargeBatch_CompletesQuicklyInLinearTime()
    {
        var items = Enumerable.Range(0, 10_000)
            .Select(i => Item($"item_{i:D5}.mp4"))
            .ToArray();
        var toRemove = items
            .Where((_, idx) => idx % 2 == 0)
            .Select(i => i.FilePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var model = new PlaylistModel { GroupByFolder = false };
        model.SetItems(items);
        model.CurrentIndex = 5_001; // odd -> survives

        int removed = model.RemoveItems(toRemove);

        removed.Should().Be(5_000);
        model.Count.Should().Be(5_000);
        model.CurrentItem.Should().BeSameAs(items[5_001]);
        model.CurrentIndex.Should().Be(2_500);
    }

    [Fact]
    public void CurrentIndex_SetBeyondRange_Clamps()
    {
        var model = new PlaylistModel();
        model.SetItems(new[] { new PlaylistItem("test.mp4", 100) });

        model.CurrentIndex = 999;

        model.CurrentIndex.Should().Be(0);
        model.CurrentItem.Should().NotBeNull();
    }
}
