using System.Globalization;
using System.Windows;
using FluentAssertions;
using Lumen2.App.Converters;

namespace Lumen2.Tests.App;

public sealed class ValueConverterTests
{
    [Theory]
    [InlineData(0.25, Visibility.Visible)]
    [InlineData(0.0, Visibility.Collapsed)]
    [InlineData(double.NaN, Visibility.Collapsed)]
    public void NonZeroToVisibleConverter_HandlesNumericWatchProgress(double value, Visibility expected)
    {
        var result = new NonZeroToVisibleConverter().Convert(value, typeof(Visibility), null, CultureInfo.InvariantCulture);
        result.Should().Be(expected);
    }
}
