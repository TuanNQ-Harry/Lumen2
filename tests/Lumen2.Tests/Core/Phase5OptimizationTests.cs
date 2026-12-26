using FluentAssertions;
using Lumen2.Core.Models;

namespace Lumen2.Tests.Core;

public sealed class Phase5OptimizationTests
{
    [Theory]
    [InlineData("file2", "file10")]
    [InlineData("file1", "file01")]
    [InlineData("A2", "a10")]
    public void NaturalSort_OrdersNumericRunsWithoutNativeDependencies(string first, string second)
    {
        NaturalSortComparer.Instance.Compare(first, second).Should().BeLessThan(0);
    }

    [Fact]
    public void NaturalSort_HandlesNullsAndCaseInsensitivity()
    {
        NaturalSortComparer.Instance.Compare(null, null).Should().Be(0);
        NaturalSortComparer.Instance.Compare(null, "x").Should().BeLessThan(0);
        NaturalSortComparer.Instance.Compare("X", "x").Should().Be(0);
    }

    [Theory]
    [InlineData("C:/Media/Season 1", "C:/Media", true)]
    [InlineData("C:\\Media\\Season 1", "C:/Media", true)]
    [InlineData("C:/Media", "C:/Media", true)]
    [InlineData("C:/Media2", "C:/Media", false)]
    [InlineData("D:/Media", "C:/Media", false)]
    public void IsSameOrDescendantFolder_UsesSegmentBoundaries(string candidate, string root, bool expected)
    {
        PlaylistModel.IsSameOrDescendantFolder(candidate, root).Should().Be(expected);
    }

    [Fact]
    public void FindIndexByPath_RemainsAccurateAfterMutations()
    {
        var model = new PlaylistModel();
        var one = new PlaylistItem("C:/one.mp4", 1);
        var two = new PlaylistItem("C:/two.mp4", 2);
        var three = new PlaylistItem("C:/three.mp4", 3);

        model.SetItems([one, two]);
        model.FindIndexByPath("c:/two.mp4").Should().Be(1);
        model.AddItems([three]);
        model.FindIndexByPath("C:/three.mp4").Should().Be(model.Items.ToList().FindIndex(i => i.FilePath == three.FilePath));
        model.RemoveItems(new HashSet<string>([one.FilePath], StringComparer.OrdinalIgnoreCase));
        model.FindIndexByPath(one.FilePath).Should().Be(-1);
        model.FindIndexByPath(two.FilePath).Should().Be(model.Items.ToList().FindIndex(i => i.FilePath == two.FilePath));
    }
}
