using FluentAssertions;
using Lumen2.Core.Models;
using Lumen2.Translation;

namespace Lumen2.Tests.Translation;

public sealed class SpeakerReferenceExtractorTests
{
    [Fact]
    public void SelectBestReferenceCues_RequiresCleanEnoughSpeech()
    {
        var cues = new[] { new TranslatedCue(TimeSpan.Zero, TimeSpan.FromSeconds(6), "target", "source", "spk0"), new TranslatedCue(TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(8), "short", "source", "spk0") };
        var good = SpeakerReferenceExtractor.SelectBestReferenceCues(cues, [new("spk0", 1, true), new("spk0", .9, false)], "spk0");
        good.Should().ContainSingle(); good[0].Duration.TotalSeconds.Should().Be(6);
        SpeakerReferenceExtractor.SelectBestReferenceCues(cues, [new("spk0", .5, false), new("spk0", .4, false)], "spk0").Should().BeEmpty();
    }

    [Fact]
    public void MergeShortAdjacentCues_DoesNotCrossSpeakerBoundary()
    {
        var cues = new[] { new TranslatedCue(TimeSpan.Zero, TimeSpan.FromSeconds(.5), "one", "one", "spk0"), new TranslatedCue(TimeSpan.FromSeconds(.55), TimeSpan.FromSeconds(1), "two", "two", "spk1") };
        VideoDubPreprocessor.MergeShortAdjacentCues(cues).Should().HaveCount(2);
    }
}
