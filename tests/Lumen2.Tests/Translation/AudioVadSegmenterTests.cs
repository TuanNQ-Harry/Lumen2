using FluentAssertions;
using Lumen2.Translation;

namespace Lumen2.Tests.Translation;

public sealed class AudioVadSegmenterTests
{
    private const int SampleRate = 16_000;

    [Fact]
    public async Task DetectSpeechAsync_SkipsEmptySilenceAndSubThresholdHum()
    {
        await using var vad = new AudioVadSegmenter();
        vad.IsUsingSileroVad.Should().BeFalse();

        (await vad.DetectSpeechAsync(ReadOnlyMemory<float>.Empty)).Should().BeEmpty();
        (await vad.DetectSpeechAsync(new float[SampleRate * 2])).Should().BeEmpty();

        float[] quietHum = SynthesizeTone(durationSeconds: 2.0, amplitude: 0.002f);
        (await vad.DetectSpeechAsync(quietHum)).Should().BeEmpty();
    }

    [Fact]
    public void DetectSpeechByRmsEnergy_DetectsSeparatedSpeechBurstsAndBridgesShortGaps()
    {
        // Build 6s buffer:
        // [0.5s..1.5s] speech 1
        // [1.7s..2.5s] speech 2 (200ms gap < 400ms minSilence -> merged into single burst!)
        // [3.5s..4.5s] speech 3 (1000ms gap >= 400ms -> separate segment!)
        float[] buffer = new float[SampleRate * 6];
        FillTone(buffer, startSec: 0.5, durationSec: 1.0, amplitude: 0.2f);
        FillTone(buffer, startSec: 1.7, durationSec: 0.8, amplitude: 0.2f);
        FillTone(buffer, startSec: 3.5, durationSec: 1.0, amplitude: 0.2f);

        IReadOnlyList<SpeechSegment> segments = AudioVadSegmenter.DetectSpeechByRmsEnergy(buffer);

        segments.Should().HaveCount(2);
        segments[0].Start.Should().BeCloseTo(TimeSpan.FromSeconds(0.35), TimeSpan.FromMilliseconds(50));
        segments[0].End.Should().BeCloseTo(TimeSpan.FromSeconds(2.65), TimeSpan.FromMilliseconds(50));
        segments[1].Start.Should().BeCloseTo(TimeSpan.FromSeconds(3.35), TimeSpan.FromMilliseconds(50));
        segments[1].End.Should().BeCloseTo(TimeSpan.FromSeconds(4.65), TimeSpan.FromMilliseconds(50));
    }

    [Fact]
    public void DetectSpeechByRmsEnergy_DropsTransientsAndSplitsOversizedSegments()
    {
        // 100ms click (< 250ms minSpeech) + 16s continuous speech (> 10s maxSpeech)
        float[] buffer = new float[SampleRate * 18];
        FillTone(buffer, startSec: 0.2, durationSec: 0.1, amplitude: 0.3f);
        FillTone(buffer, startSec: 1.5, durationSec: 16.0, amplitude: 0.2f);

        IReadOnlyList<SpeechSegment> segments = AudioVadSegmenter.DetectSpeechByRmsEnergy(buffer);

        segments.Should().HaveCountGreaterThanOrEqualTo(2);
        segments[0].Start.Should().BeGreaterThan(TimeSpan.FromSeconds(1.0));
        segments.Should().OnlyContain(s => s.Duration <= TimeSpan.FromSeconds(10.05) && s.SampleCount > 0);
    }

    [Fact]
    public void CoalesceSpeechSegments_MergesNearbySlicesWithinMaxDuration()
    {
        var raw = new List<SpeechSegment>
        {
            new(0, 16_000, TimeSpan.Zero, TimeSpan.FromSeconds(1.0)),
            new(19_200, 35_200, TimeSpan.FromSeconds(1.2), TimeSpan.FromSeconds(2.2)),
            new(40_000, 72_000, TimeSpan.FromSeconds(2.5), TimeSpan.FromSeconds(4.5)),
            new(128_000, 160_000, TimeSpan.FromSeconds(8.0), TimeSpan.FromSeconds(10.0))
        };

        IReadOnlyList<SpeechSegment> coalesced = AudioVadSegmenter.CoalesceSpeechSegments(
            raw,
            maxGap: TimeSpan.FromSeconds(1.0),
            maxMergedDuration: TimeSpan.FromSeconds(6.0));

        coalesced.Should().HaveCount(2);
        coalesced[0].Start.Should().Be(TimeSpan.Zero);
        coalesced[0].End.Should().Be(TimeSpan.FromSeconds(4.5));
        coalesced[1].Start.Should().Be(TimeSpan.FromSeconds(8.0));
        coalesced[1].End.Should().Be(TimeSpan.FromSeconds(10.0));
    }

    [Fact]
    public void SplitOverlongSegments_SplitsSileroSpanAtLowRmsValleyWithinMaxDuration()
    {
        float[] buffer = new float[SampleRate * 18];
        FillTone(buffer, startSec: 0.0, durationSec: 18.0, amplitude: 0.2f);
        // Carve a quiet 200ms valley around 9.0s..9.2s inside an unbroken 18s segment.
        Array.Clear(buffer, (int)(9.0 * SampleRate), (int)(0.2 * SampleRate));

        var raw = new List<SpeechSegment>
        {
            new(0, buffer.Length, TimeSpan.Zero, TimeSpan.FromSeconds(18.0))
        };

        IReadOnlyList<SpeechSegment> split = AudioVadSegmenter.SplitOverlongSegments(
            buffer,
            raw,
            TimeSpan.FromSeconds(10.5),
            SampleRate);

        split.Should().HaveCount(2);
        split[0].Duration.Should().BeCloseTo(TimeSpan.FromSeconds(9.0), TimeSpan.FromMilliseconds(250));
        split[1].Start.Should().Be(split[0].End);
        split[1].End.Should().Be(TimeSpan.FromSeconds(18.0));
        split.Should().OnlyContain(s => s.Duration <= TimeSpan.FromSeconds(10.5));
    }

    private static float[] SynthesizeTone(double durationSeconds, float amplitude)
    {
        int count = (int)(SampleRate * durationSeconds);
        float[] buffer = new float[count];
        FillTone(buffer, 0.0, durationSeconds, amplitude);
        return buffer;
    }

    private static void FillTone(float[] buffer, double startSec, double durationSec, float amplitude)
    {
        int startSample = (int)(startSec * SampleRate);
        int endSample = Math.Min(buffer.Length, startSample + (int)(durationSec * SampleRate));
        for (int i = startSample; i < endSample; i++)
        {
            buffer[i] = amplitude * MathF.Sin(2.0f * MathF.PI * 300.0f * i / SampleRate);
        }
    }
}
