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
