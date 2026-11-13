using FluentAssertions;
using Lumen2.Core.Models;

namespace Lumen2.Tests.Core;

public sealed class TranslatedCueTests
{
    [Fact]
    public void TranslatedCue_ValueEqualityAndDurationBehaveCorrectly()
    {
        var cue1 = new TranslatedCue(
            TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(13.5),
            "Hello world",
            "你好世界");
        var cue2 = new TranslatedCue(
            TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(13.5),
            "Hello world",
            "你好世界");

        cue1.Should().Be(cue2);
        cue1.Duration.Should().Be(TimeSpan.FromSeconds(3.5));
        cue1.Contains(TimeSpan.FromSeconds(10)).Should().BeTrue();
        cue1.Contains(TimeSpan.FromSeconds(12)).Should().BeTrue();
        cue1.Contains(TimeSpan.FromSeconds(13.5)).Should().BeFalse();
        cue1.Contains(TimeSpan.FromSeconds(9.9)).Should().BeFalse();
    }

    [Fact]
    public void TranslatedCue_NegativeOrZeroDurationClampsToZero()
    {
        var cue = new TranslatedCue(
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(3),
            "Inverted");

        cue.Duration.Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public void TranslationModelOption_CatalogContainsValidTranslationModels()
    {
        TranslationModelOption.DefaultModelFileName.Should().Be("ggml-medium-q5_0.bin");
        TranslationModelOption.FallbackModelFileName.Should().Be("ggml-base.bin");
        TranslationModelOption.VadModelFileName.Should().Be("ggml-silero-v6.2.0.bin");

        TranslationModelOption.Catalog.Should().HaveCount(3);
        TranslationModelOption.Catalog.Should().ContainSingle(m => m.IsRecommended && m.FileName == "ggml-medium-q5_0.bin");
        TranslationModelOption.Catalog.Select(m => m.FileName).Should().Contain(new[]
        {
            "ggml-base.bin",
            "ggml-medium-q5_0.bin",
            "ggml-large-v3-q5_0.bin"
        });
    }
}
