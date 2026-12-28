using FluentAssertions;
using Lumen2.Core.Models;
using Lumen2.Translation;

namespace Lumen2.Tests.Translation;

public sealed class VoiceCatalogCastingTests
{
    private static IReadOnlyList<TranslatedCue> Cues(int count) => Enumerable.Range(0, count).Select(i => new TranslatedCue(TimeSpan.FromSeconds(i), TimeSpan.FromSeconds(i + 1), "text", "source", $"spk{i}")).ToArray();

    [Theory]
    [InlineData("EdgeWs", "vi")]
    [InlineData("GeminiTts", "en")]
    [InlineData("VoxCpm2Local", "en")]
    [InlineData("VieNeuLocal", "vi")]
    public void BuildSpeakerVoiceMap_IsDeterministicAndCastsDistinctVoices(string backend, string language)
    {
        var cues = Cues(backend == "EdgeWs" ? 2 : 3);
        var first = VoiceCatalog.BuildSpeakerVoiceMap(cues, backend, language);
        first.Should().BeEquivalentTo(VoiceCatalog.BuildSpeakerVoiceMap(cues, backend, language));
        first.Values.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void BuildSpeakerVoiceMap_RespectsGenderHints()
    {
        var map = VoiceCatalog.BuildSpeakerVoiceMap(Cues(2), "GeminiTts", "en", speakerGenderHints: new Dictionary<string, string> { ["spk0"] = "M", ["spk1"] = "F" });
        map["spk0"].Should().BeOneOf("Charon", "Fenrir", "Orus"); map["spk1"].Should().BeOneOf("Kore", "Aoede");
    }

    [Fact]
    public void BuildSpeakerVoiceMap_IsEmptyWithoutSpeakers() => VoiceCatalog.BuildSpeakerVoiceMap([new(TimeSpan.Zero, TimeSpan.FromSeconds(1), "text")], "EdgeWs", "vi").Should().BeEmpty();
}
