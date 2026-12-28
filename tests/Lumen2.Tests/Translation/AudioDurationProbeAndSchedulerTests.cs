using System.Buffers.Binary;
using FluentAssertions;
using Lumen2.Translation;

namespace Lumen2.Tests.Translation;

public sealed class AudioDurationProbeAndSchedulerTests
{
    [Fact]
    public void AudioDurationProbe_ReadsPcm16AndIeeeFloatWavDurationsAccurately()
    {
        string pcm = Temp(".wav"), ieee = Temp(".wav");
        try
        {
            DubbedAudioExporter.WritePcm16MonoWav(pcm, new float[48_000], 48_000);
            WriteFloatWav(ieee, 24_000, 24_000 * 2 * 2);
            AudioDurationProbe.MeasureDuration(pcm).TotalSeconds.Should().BeApproximately(1, .001);
            AudioDurationProbe.MeasureDuration(ieee).TotalSeconds.Should().BeApproximately(1, .001);
        }
        finally { Delete(pcm); Delete(ieee); }
    }

    [Fact]
    public void AudioDurationProbe_ReturnsFallbackOnMissingOrCorruptFile()
    {
        string path = Temp(".wav");
        try { File.WriteAllBytes(path, [1, 2, 3]); AudioDurationProbe.MeasureDuration(path, TimeSpan.FromSeconds(2)).Should().Be(TimeSpan.FromSeconds(2)); }
        finally { Delete(path); }
    }

    [Fact]
    public void DubbingClipCache_GetOrMeasureDuration_MemoizesRealDurationAndClearsOnClear()
    {
        string root = TempDir(), path = Path.Combine(root, "clip.wav");
        try
        {
            DubbedAudioExporter.WritePcm16MonoWav(path, new float[48_000], 48_000);
            var cache = new DubbingClipCache(Path.Combine(root, "cache"));
            cache.GetOrMeasureDuration(path, TimeSpan.FromSeconds(9)).TotalSeconds.Should().BeApproximately(1, .001);
            File.WriteAllBytes(path, [1]);
            cache.GetOrMeasureDuration(path, TimeSpan.FromSeconds(3)).Should().Be(TimeSpan.FromSeconds(1));
            cache.Clear();
            cache.GetOrMeasureDuration(path, TimeSpan.FromSeconds(3)).Should().Be(TimeSpan.FromSeconds(3));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void DubTimelineScheduler_BorrowsGapsAcrossDenseBurstWithZeroOverlapAndBoundedSpeed()
    {
        var inputs = new[] { new CueScheduleInput(0, 1, .9), new CueScheduleInput(2, 2.4, 1.2), new CueScheduleInput(2.45, 2.8, .9) };
        var slots = DubTimelineScheduler.Schedule(inputs, 4, 1, 1.15, 1.35);
        slots.Should().HaveCount(3);
        DubTimelineScheduler.CountOverlaps(slots).Should().Be(0);
        slots.Should().AllSatisfy(x => x.SpeedFactor.Should().BeInRange(1, 1.35));
        slots[1].OnsetSeconds.Should().BeLessThanOrEqualTo(inputs[1].StartSeconds);
    }

    [Fact]
    public void DubTimelineScheduler_HandlesOverloadedHorizonWithoutThrowingOrOverlapping()
    {
        var inputs = Enumerable.Range(0, 5).Select(i => new CueScheduleInput(i * .1, i * .1 + .1, 2.0)).ToArray();
        var slots = DubTimelineScheduler.Schedule(inputs, .2, 1, 1.15, 1.35);
        DubTimelineScheduler.CountOverlaps(slots).Should().Be(0);
        slots.Should().AllSatisfy(x => x.SpeedFactor.Should().BeInRange(1, 1.35));
        slots[^1].ExpectedEndSeconds.Should().BeGreaterThan(.2);
    }

    private static void WriteFloatWav(string path, int rate, int bytes)
    {
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8.ToArray()); writer.Write(36 + bytes); writer.Write("WAVE"u8.ToArray()); writer.Write("fmt "u8.ToArray()); writer.Write(16); writer.Write((short)3); writer.Write((short)1); writer.Write(rate); writer.Write(rate * 4); writer.Write((short)4); writer.Write((short)32); writer.Write("data"u8.ToArray()); writer.Write(bytes); for (int i = 0; i < bytes / 4; i++) writer.Write(0f);
    }
    private static string Temp(string ext) => Path.Combine(Path.GetTempPath(), "Lumen2-M1-" + Guid.NewGuid().ToString("N") + ext);
    private static string TempDir() { string p = Temp("-dir"); Directory.CreateDirectory(p); return p; }
    private static void Delete(string path) { try { File.Delete(path); } catch { } }
}
