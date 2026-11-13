using FluentAssertions;
using Lumen2.Core.Models;

namespace Lumen2.Tests.Core;

public sealed class NaturalSortComparerTests
{
    [Fact]
    public void Compare_OrdersEmbeddedNumbersNaturally()
    {
        var input = new[] { "file10.mp4", "file2.mp4", "file20.mp4", "file1.mp4" };

        var sorted = input.OrderBy(x => x, NaturalSortComparer.Instance).ToArray();

        sorted.Should().Equal("file1.mp4", "file2.mp4", "file10.mp4", "file20.mp4");
    }

    [Fact]
    public void Compare_HandlesNullsSafely()
    {
        NaturalSortComparer.Instance.Compare(null, null).Should().Be(0);
        NaturalSortComparer.Instance.Compare(null, "a.mp4").Should().BeLessThan(0);
        NaturalSortComparer.Instance.Compare("a.mp4", null).Should().BeGreaterThan(0);
    }

    [Fact]
    public void Compare_IsCaseInsensitive()
    {
        NaturalSortComparer.Instance.Compare("Episode 2.mkv", "episode 10.mkv").Should().BeLessThan(0);
    }
}
