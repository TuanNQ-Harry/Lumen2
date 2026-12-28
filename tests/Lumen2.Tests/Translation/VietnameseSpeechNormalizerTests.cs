using FluentAssertions;
using Lumen2.Translation;

namespace Lumen2.Tests.Translation;

public sealed class VietnameseSpeechNormalizerTests
{
    [Theory]
    [InlineData("[1 | 7.14] Xin chào", "Xin chào")]
    [InlineData("[0 | 2] Cảm ơn bạn", "Cảm ơn bạn")]
    [InlineData("[0 | 2] [spk0|F] Xin chào", "[spk0|F] Xin chào")]
    public void RemovesOnlyNumericBatchPrefix(string input, string expected) =>
        VietnameseSpeechNormalizer.NormalizeForSpeech(input).Should().Be(expected);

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

    [Fact]
    public void RemovesBracketedDirectionsAndExpandsCurrenciesAndUnits()
    {
        string actual = VietnameseSpeechNormalizer.NormalizeForSpeech("Xin chào (cười)（thở dài）[music], $50, 100 USD, 50000 VND, 50000đ, 10km, 25°C, 14:30.");

        actual.Should().Be("Xin chào, 50 đô la, 100 đô la Mỹ, 50000 đồng, 50000 đồng, 10 ki lô mét, 25 độ C, 14 giờ 30.");
    }

    [Fact]
    public void KeepsNormalVietnameseTextUntouched()
    {
        VietnameseSpeechNormalizer.NormalizeForSpeech("Tôi yêu tiếng Việt và những dấu sắc, huyền, hỏi, ngã, nặng.")
            .Should().Contain("Tôi yêu tiếng Việt");
    }
}
