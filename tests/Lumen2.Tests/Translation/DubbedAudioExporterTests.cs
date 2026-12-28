using System.Buffers.Binary;
using FluentAssertions;
using Lumen2.Core.Models;
using Lumen2.Translation;

namespace Lumen2.Tests.Translation;

public sealed class DubbedAudioExporterTests
{
    [Fact]
    public async Task ExportUsesManifestVoicesAndSeparateCacheKeysForIdenticalText()
    {
        var root = Directory.CreateTempSubdirectory("Lumen2-voices-");
        var cache = new DubbingClipCache(Path.Combine(root.FullName, "cache"));
        var provider = new FakeProvider();
        var voices = new Dictionary<string, string> { ["spk0"] = "voice-A", ["spk1"] = "voice-B" };
        TranslatedCue[] cues = [new(TimeSpan.Zero, TimeSpan.FromSeconds(1), "hello", null, "spk0"),
            new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "hello", null, "spk1")];
        var exporter = new DubbedAudioExporter(FfmpegAudioExtractor.FindFfmpegExecutable()!);
        await exporter.ExportAsync(cues, provider, cache, new(SpeakerVoiceMap: voices), Path.Combine(root.FullName, "result.wav"));
        provider.Voices.Should().Equal("voice-A", "voice-B");
        foreach (string voice in voices.Values)
            cache.TryGet(DubbingClipCache.ComputeKey(provider.BackendName, voice, "vi", "hello", 1, null), out _).Should().BeTrue();
    }

    [Fact]
    public void BuildAtempoFilterChain_SplitsFactorsOutsideRange()
    {
        DubbedAudioExporter.BuildAtempoFilterChain(1.0).Should().Be("atempo=1.000");
        DubbedAudioExporter.BuildAtempoFilterChain(1.35).Should().Be("atempo=1.350");
        DubbedAudioExporter.BuildAtempoFilterChain(2.5).Should().Be("atempo=2.000,atempo=1.250");
        FluentActions.Invoking(() => DubbedAudioExporter.BuildAtempoFilterChain(0.4))
            .Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void WritePcm16MonoWav_WritesValidRiffHeaderAndClampedSamples()
    {
        string path = TempPath(".wav");
        try
        {
            DubbedAudioExporter.WritePcm16MonoWav(path, [-2f, -0.5f, 0.5f, 2f], 24_000);
            byte[] bytes = File.ReadAllBytes(path);
            bytes[..4].Should().Equal("RIFF"u8.ToArray());
            bytes[8..12].Should().Equal("WAVE"u8.ToArray());
            BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(44, 2)).Should().Be(short.MinValue);
            BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(50, 2)).Should().Be(short.MaxValue);
        }
        finally { TryDelete(path); }
    }

    [Fact]
    public void MixClipIntoTimeline_AddsSamplesAndClipsToBounds()
    {
        var timeline = new float[4];
        DubbedAudioExporter.MixClipIntoTimeline(timeline, [1f, 2f, 3f], 2);
        DubbedAudioExporter.MixClipIntoTimeline(timeline, [4f, 5f], -1);
        timeline.Should().Equal(5f, 0f, 1f, 2f);
    }

    [Fact]
    public async Task ExportAsync_RejectsEmptyCuesAndBlankPath()
    {
        var exporter = new DubbedAudioExporter("ffmpeg.exe");
        var provider = new FakeProvider();
        var cache = new DubbingClipCache(Path.Combine(Path.GetTempPath(), "Lumen2-D6-" + Guid.NewGuid().ToString("N")));
        await FluentActions.Awaiting(() => exporter.ExportAsync([], provider, cache, new(), "out.wav"))
            .Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => exporter.ExportAsync([new(TimeSpan.Zero, TimeSpan.FromSeconds(1), "hello")], provider, cache, new(), " "))
            .Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task ExportAsync_SynthesizesAndReusesCache_WritesWav()
    {
        string? ffmpeg = FfmpegAudioExtractor.FindFfmpegExecutable();
        if (ffmpeg is null) return;
        string root = Path.Combine(Path.GetTempPath(), "Lumen2-D6-" + Guid.NewGuid().ToString("N"));
        string output1 = Path.Combine(root, "first.wav");
        string output2 = Path.Combine(root, "second.wav");
        try
        {
            var provider = new FakeProvider();
            var cache = new DubbingClipCache(Path.Combine(root, "cache"));
            var cues = new[] { new TranslatedCue(TimeSpan.FromSeconds(.1), TimeSpan.FromSeconds(.4), "hello") };
            var exporter = new DubbedAudioExporter(ffmpeg);
            var first = await exporter.ExportAsync(cues, provider, cache, new(TotalDuration: TimeSpan.FromSeconds(.5)), output1);
            var second = await exporter.ExportAsync(cues, provider, cache, new(TotalDuration: TimeSpan.FromSeconds(.5)), output2);
            File.Exists(output1).Should().BeTrue();
            File.Exists(output2).Should().BeTrue();
            first.SynthesizedCount.Should().Be(1);
            second.ReusedCacheCount.Should().Be(1);
            provider.SynthesisCount.Should().Be(1);
            File.ReadAllBytes(output1)[..4].Should().Equal("RIFF"u8.ToArray());
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task ExportAsync_CachedClipLongerThanCueDuration_SchedulesWithoutOverlapAt48kHz()
    {
        string? ffmpeg = FfmpegAudioExtractor.FindFfmpegExecutable();
        if (ffmpeg is null) return;
        string root = Path.Combine(Path.GetTempPath(), "Lumen2-M1-" + Guid.NewGuid().ToString("N"));
        try
        {
            string output = Path.Combine(root, "scheduled.wav");
            var cue = new TranslatedCue(TimeSpan.FromSeconds(.1), TimeSpan.FromSeconds(.4), "hello");
            var provider = new NeverCalledProvider();
            var cache = new DubbingClipCache(Path.Combine(root, "cache"));
            string key = DubbingClipCache.ComputeKey(provider.BackendName, VoiceCatalog.ResolveVoiceId("vi", null), "vi", "hello", 1.0, null);
            string cached = cache.GetCachePath(key, ".wav");
            Directory.CreateDirectory(Path.GetDirectoryName(cached)!);
            DubbedAudioExporter.WritePcm16MonoWav(cached, new float[38_400], 48_000);
            cache.Register(key, cached);
            var result = await new DubbedAudioExporter(ffmpeg).ExportAsync([cue], provider, cache, new(), output);
            AudioDurationProbe.MeasureDuration(cached).TotalSeconds.Should().BeApproximately(.8, .001);
            result.Duration.TotalSeconds.Should().BeGreaterThan(2.8);
            File.Exists(output).Should().BeTrue();
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    private static string TempPath(string extension) => Path.Combine(Path.GetTempPath(), "Lumen2-D6-" + Guid.NewGuid().ToString("N") + extension);
    private static void TryDelete(string path) { try { File.Delete(path); } catch (IOException) { } }

    private sealed class FakeProvider : IDubbingTtsProvider
    {
        public List<string?> Voices { get; } = [];
        public int SynthesisCount { get; private set; }
        public string BackendName => "Fake";
        public bool IsAvailable => true;
        public Task<DubbedClip> SynthesizeAsync(DubbingOptions options, string outputPath, CancellationToken ct = default)
        {
            Voices.Add(options.VoiceId);
            SynthesisCount++;
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            DubbedAudioExporter.WritePcm16MonoWav(outputPath, [0.1f, 0.2f, 0.1f, 0f], 24_000);
            return Task.FromResult(new DubbedClip(outputPath, TimeSpan.FromSeconds(4.0 / 24_000), "fake", BackendName, [], false));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class NeverCalledProvider : IDubbingTtsProvider
    {
        public string BackendName => "Fake";
        public bool IsAvailable => true;
        public Task<DubbedClip> SynthesizeAsync(DubbingOptions options, string outputPath, CancellationToken ct = default) => throw new InvalidOperationException("Cache miss");
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
