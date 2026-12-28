using Lumen2.Translation;

namespace Lumen2.Tests.Translation;

public sealed class AudioCppVulkanDiarizerTests
{
    [Fact]
    public void DeviceIsVulkanOnly()
    {
        Assert.Equal(new[] { "--task", "diar", "--family", "nemotron_3_diar", "--model", "model.gguf",
            "--backend", "vulkan", "--device", "0", "--audio", "in file.wav", "--json" },
            AudioCppVulkanDiarizer.BuildArguments("model.gguf", "vulkan", "in file.wav"));
        Assert.DoesNotContain("--device", AudioCppVulkanDiarizer.BuildArguments("model.gguf", "cpu", "in.wav"));
    }

    [Fact]
    public void ConvertsVerifiedSamplesAndNormalizesId()
    {
        const string output = """
            loading model
              speaker_turns=[{"start_sample":13440,"end_sample":47200,"speaker_id":"speaker_0","confidence":0.955064}]
            done
            """;
        Assert.Equal(new SpeakerTurn(0.84, 2.95, "spk0"), Assert.Single(AudioCppVulkanDiarizer.ParseSpeakerTurnsOutput(output)));
    }

    [Fact]
    public void SortsByBothTimesAndPreservesCustomIds()
    {
        const string output = """speaker_turns=[{"start_sample":5,"end_sample":8,"speaker_id":"spk0"},{"start_sample":1,"end_sample":4,"speaker_id":" guest "},{"start_sample":1,"end_sample":3,"speaker_id":"speaker_1"}]""";
        Assert.Equal(new[] { "spk1", "guest", "spk0" }, AudioCppVulkanDiarizer.ParseSpeakerTurnsOutput(output, 10).Select(t => t.SpeakerId));
    }

    [Theory]
    [InlineData("nothing here")]
    [InlineData("speaker_turns=[broken")]
    [InlineData("speaker_turns={} ")]
    [InlineData("speaker_turns=[{}]")]
    [InlineData("speaker_turns=[null]")]
    public void BadOutputIsEmpty(string output) => Assert.Empty(AudioCppVulkanDiarizer.ParseSpeakerTurnsOutput(output));
}
