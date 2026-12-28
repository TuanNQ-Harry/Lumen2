using FluentAssertions;
using Lumen2.Translation;

namespace Lumen2.Tests.Translation;

public sealed class VietnameseSpeechNormalizerTests
{
    [Fact]
    public void NormalizesSymbolsDatesTimesAndPromotions()
    {
        string actual = VietnameseSpeechNormalizer.NormalizeForSpeech("Xin chào TG:@duanjiugou, 50%, 25°C, 3.5 km/h, ngày 28/12/2026 lúc 12:30!!!");

        actual.Should().Contain("Xin chào");
        actual.Should().NotContain("duanjiugou");
        actual.Should().Contain("50 phần trăm");
        actual.Should().Contain("25 độ C");
        actual.Should().Contain("3 phẩy 5 ki lô mét mỗi giờ");
        actual.Should().Contain("ngày 28 tháng 12 năm 2026");
        actual.Should().Contain("12 giờ 30!");
    }

    [Fact]
    public void PreservesVietnameseAndCapsAtBoundary()
    {
        string actual = VietnameseSpeechNormalizer.NormalizeForSpeech("Tiếng Việt có dấu rất rõ ràng. Đây là phần dư không nên đọc.", 34);

        actual.Should().Be("Tiếng Việt có dấu rất rõ ràng.");
        actual.Normalize().Should().Be(actual);
    }

    [Fact]
    public void ReturnsEmptyForBlankInput()
    {
        VietnameseSpeechNormalizer.NormalizeForSpeech(" \t\r\n ").Should().BeEmpty();
    }
}
