using FluentAssertions;
using Lumen2.Core.Models;
using Lumen2.Translation;

namespace Lumen2.Tests.Translation;

public sealed class SpeakerAssignmentEngineTests
{
    private static TranslatedCue Cue(double start, double end, string text = "text") => new(TimeSpan.FromSeconds(start), TimeSpan.FromSeconds(end), text, "source");

    [Fact]
    public void NormalizeTurns_MergesAtBoundaryAndDropsNoise()
    {
        var turns = SpeakerAssignmentEngine.NormalizeTurns([new(0, .2, "spk0"), new(.5, 1, "spk0"), new(1.31, 1.4, "spk0"), new(2, 2.1, "spk1")]);
        turns.Should().ContainSingle(t => t.SpeakerId == "spk0");
        turns[0].StartSeconds.Should().Be(0); turns[0].EndSeconds.Should().Be(1);
        turns.Should().NotContain(t => t.SpeakerId == "spk1");
    }

    [Fact]
    public void AssignSpeakers_UsesDominantOverlapAndBinarySearchPath()
    {
        var result = SpeakerAssignmentEngine.AssignSpeakers([Cue(10, 12)], [new(0, 1, "old"), new(10, 11.6, "spk1"), new(11.6, 12, "spk2")]);
        result[0].SpeakerId.Should().Be("spk1"); result[0].CoverageRatio.Should().BeApproximately(.8, .001); result[0].IsCleanReference.Should().BeFalse();
    }

    [Fact]
    public void AssignSpeakers_CleanReferenceRequiresOneSpeaker()
    {
        var clean = SpeakerAssignmentEngine.AssignSpeakers([Cue(0, 2)], [new(0, 2, "spk0")])[0];
        var mixed = SpeakerAssignmentEngine.AssignSpeakers([Cue(0, 2)], [new(0, 1.7, "spk0"), new(1.7, 2, "spk1")])[0];
        clean.IsCleanReference.Should().BeTrue(); mixed.IsCleanReference.Should().BeFalse();
    }

    [Fact]
    public void AssignSpeakers_SmoothsMatchingNeighborsAndUsesNearestWhenUncovered()
    {
        var result = SpeakerAssignmentEngine.AssignSpeakers([Cue(0, 1), Cue(1, 2), Cue(2, 3)], [new(0, 1, "spk0"), new(2, 3, "spk0")]);
        result.Select(x => x.SpeakerId).Should().Equal("spk0", "spk0", "spk0");
    }

    [Theory]
    [InlineData("[spk0|F] Hello", "Hello", "spk0", "F")]
    [InlineData("[spk1|M] Hi", "Hi", "spk1", "M")]
    [InlineData("No tag", "No tag", null, null)]
    public void ParseInlineSpeakerTag_HandlesTaggedAndPlainText(string input, string clean, string? speaker, string? gender)
    {
        var parsed = SpeakerDiarizationService.ParseInlineSpeakerTag(input);
        parsed.CleanText.Should().Be(clean); parsed.SpeakerId.Should().Be(speaker); parsed.GenderHint.Should().Be(gender);
    }
}
