using Moq;
using Lumen2.Translation;

namespace Lumen2.Tests.Translation;

public sealed class SpeakerGenderEstimatorTests
{
    private static float[] Tone(int hz, int length = 16000) => Enumerable.Range(0, length)
        .Select(i => 0.4f * (float)(Math.Sin(Math.Tau * hz * i / 16000) + 0.3 * Math.Sin(2 * Math.Tau * hz * i / 16000))).ToArray();

    [Theory]
    [InlineData(120, "M")]
    [InlineData(220, "F")]
    [InlineData(170, null)]
    public void UsesMedianPitch(int hz, string? expected) =>
        Assert.Equal(expected, SpeakerGenderEstimator.EstimateGenderFromSamples(Tone(hz)));

    [Fact]
    public void RejectsSilenceQuietNoiseAndShortBursts()
    {
        var random = new Random(7);
        Assert.Null(SpeakerGenderEstimator.EstimateGenderFromSamples(new float[16000]));
        Assert.Null(SpeakerGenderEstimator.EstimateGenderFromSamples(Enumerable.Repeat(0.25f, 16000).ToArray()));
        Assert.Null(SpeakerGenderEstimator.EstimateGenderFromSamples(Enumerable.Range(0, 16000).Select(_ => random.NextSingle() * 0.02f - 0.01f).ToArray()));
        Assert.Null(SpeakerGenderEstimator.EstimateGenderFromSamples(Tone(120, 2400)));
    }

    [Fact]
    public async Task PrefersCleanClipsTrimsOverlapAndLimitsEachSpeaker()
    {
        var extractor = new Moq.Mock<IAudioExtractor>(Moq.MockBehavior.Strict);
        foreach (var (start, length, hz) in new[] { (1, 7, 120), (8, 5, 120), (21, 1, 220) })
            extractor.Setup(x => x.ExtractPcm16kMonoAsync("test", TimeSpan.FromSeconds(start), TimeSpan.FromSeconds(length), default))
                .ReturnsAsync(Tone(hz, length * 16000));
        var result = await new SpeakerGenderEstimator(extractor.Object).EstimateGendersAsync("test",
            [new(TimeSpan.Zero, TimeSpan.FromSeconds(1), "a"), new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(8), "b"),
             new(TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(20), "c"), new(TimeSpan.FromSeconds(21), TimeSpan.FromSeconds(22), "d")],
            [new("a", 0.4, false), new("a", 1, true), new("a", 1, true), new("b", 0.5, false)]);
        Assert.Equal("M", result["a"]);
        Assert.Equal("F", result["b"]);
        extractor.VerifyAll();
    }
}
