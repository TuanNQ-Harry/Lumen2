using System.Globalization;
using FluentAssertions;
using Lumen2.Core;

namespace Lumen2.Tests.Core;

public sealed class FormatHelpersTests
{
    [Fact]
    public void FormatSize_ZeroOrNegative_ReturnsEmpty()
    {
        FormatHelpers.FormatSize(0).Should().BeEmpty();
        FormatHelpers.FormatSize(-100).Should().BeEmpty();
    }

    [Fact]
    public void FormatSize_Bytes_ReturnsBytes()
    {
        FormatHelpers.FormatSize(512).Should().Be("512 B");
    }

    [Fact]
    public void FormatSize_Kilobytes_ReturnsKB()
    {
        FormatHelpers.FormatSize(1024).Should().Be("1.0 KB");
        FormatHelpers.FormatSize(2560).Should().Be("2.5 KB");
    }

    [Fact]
    public void FormatSize_Megabytes_ReturnsMB()
    {
        FormatHelpers.FormatSize(1048576).Should().Be("1.0 MB");
        FormatHelpers.FormatSize(10 * 1024 * 1024).Should().Be("10.0 MB");
    }

    [Fact]
    public void FormatSize_Gigabytes_ReturnsGB()
    {
        FormatHelpers.FormatSize(1073741824).Should().Be("1.00 GB");
        FormatHelpers.FormatSize(2L * 1024 * 1024 * 1024).Should().Be("2.00 GB");
    }

    [Fact]
    public void FormatSize_BoundaryValues()
    {
        FormatHelpers.FormatSize(1023).Should().Be("1023 B");
        FormatHelpers.FormatSize(1024).Should().Be("1.0 KB");
        FormatHelpers.FormatSize(1024 * 1024 - 1).Should().Contain("KB");
        FormatHelpers.FormatSize(1024 * 1024).Should().Be("1.0 MB");
    }

    [Fact]
    public void FormatSize_UsesInvariantDecimalSeparatorRegardlessOfThreadCulture()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            FormatHelpers.FormatSize(2560).Should().Be("2.5 KB");
            FormatHelpers.FormatSize(2_147_483_648L).Should().Be("2.00 GB");
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }
}
