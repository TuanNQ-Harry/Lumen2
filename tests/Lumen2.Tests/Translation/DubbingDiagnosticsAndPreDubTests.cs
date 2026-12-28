using FluentAssertions;
using Lumen2.App.ViewModels;
using Lumen2.Core.Models;
using Lumen2.Translation;

namespace Lumen2.Tests.Translation;

public sealed class DubbingDiagnosticsAndPreDubTests
{
    [Fact]
    public void SelectVietnameseVoice_RespectsExplicitViVoice_AndMapsSpeakerHints()
    {
        VoiceCatalog.SelectVietnameseVoice("  vi-VN-HoaiMyNeural  ").Should().Be("vi-VN-HoaiMyNeural");
        VoiceCatalog.SelectVietnameseVoice(null, "father").Should().Be("vi-VN-NamMinhNeural");
        VoiceCatalog.SelectVietnameseVoice(null, "male_first").Should().Be("vi-VN-NamMinhNeural");
        VoiceCatalog.SelectVietnameseVoice(null, "manual").Should().Be("vi-VN-NamMinhNeural");
        VoiceCatalog.SelectVietnameseVoice(null, "f").Should().Be("vi-VN-HoaiMyNeural");
        VoiceCatalog.SelectVietnameseVoice(null, "nu").Should().Be("vi-VN-HoaiMyNeural");
        VoiceCatalog.SelectVietnameseVoice(null, "nữ").Should().Be("vi-VN-HoaiMyNeural");
        VoiceCatalog.SelectVietnameseVoice(null, "female").Should().Be("vi-VN-HoaiMyNeural");
        VoiceCatalog.SelectVietnameseVoice("en-US-GuyNeural", "speaker_b").Should().Be("vi-VN-HoaiMyNeural");
        VoiceCatalog.SelectVietnameseVoice(null, "spk2").Should().Be("vi-VN-HoaiMyNeural");
        VoiceCatalog.SelectVietnameseVoice(null, "speaker_a").Should().Be("vi-VN-NamMinhNeural");
    }

    [Fact]
    public async Task PreDubWindowAsync_SynthesizesMissingAndReusesCachedCuesInWindow()
    {
        var provider = new TestProvider();
        string root = Path.Combine(Path.GetTempPath(), "Lumen2-V3-" + Guid.NewGuid().ToString("N"));
        try
        {
            var cache = new DubbingClipCache(root);
            await using var coordinator = new LiveDubbingCoordinator(provider, cache, new TestPlayer(), new TestDuck());
            var settings = new LiveDubbingSettings(VoiceId: "vi-VN-NamMinhNeural", MediaCacheNamespace: "test");
            coordinator.UpdateSettings(settings);
            coordinator.UpdateCues([Cue(30, "cached"), Cue(31, "new")]);
            string key = DubbingClipCache.ComputeKey(provider.BackendName, settings.VoiceId!, settings.TargetLanguage, "cached", settings.BaseRate, null, settings.MediaCacheNamespace);
            string cachedPath = cache.GetCachePath(key);
            Directory.CreateDirectory(root);
            await File.WriteAllBytesAsync(cachedPath, [1, 2, 3]);
            cache.Register(key, cachedPath);

            var result = await coordinator.PreDubWindowAsync(30, 5);

            result.Synthesized.Should().Be(1);
            result.Reused.Should().Be(1);
            result.Skipped.Should().Be(0);
            provider.CallCount.Should().Be(1);
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task PreDubWindowAsync_SkipsFailedCueWithoutAbortingBatch()
    {
        var provider = new TestProvider { FailingText = "bad" };
        await using var coordinator = NewCoordinator(provider);
        coordinator.UpdateCues([Cue(40, "bad"), Cue(41, "good")]);

        var result = await coordinator.PreDubWindowAsync(40, 5);

        result.Synthesized.Should().Be(1);
        result.Skipped.Should().Be(1);
        provider.CallCount.Should().Be(2);
    }

    [Fact]
    public void FormatDubbingBadgeTextAndTooltip_IncludeStateCountsCacheAndPreflight()
    {
        var snapshot = new DubbingDiagnosticsSnapshot("Synthesizing", "EdgeWs", 2, 3, 4, 1, 5, 6, false, "last error");
        var profile = new AudioPreflightProfile(-12.4, 0.0, false, true, 0.1, -3.0);
        string root = Path.Combine(Path.GetTempPath(), "Lumen2-V3-format-" + Guid.NewGuid().ToString("N"));
        try
        {
            var cache = new DubbingClipCache(root);
            MainViewModel.FormatDubbingBadgeText(snapshot).Should().Be("Dub: Synth 2");
            string tooltip = MainViewModel.FormatDubbingBadgeTooltip(snapshot, cache, profile);
            tooltip.Should().Contain("Backend: EdgeWs").And.Contain("Pending: 2").And.Contain("5 hits / 6 misses")
                .And.Contain("Mean -12.4 dB / Peak 0.0 dBFS (headroom -3 dB)").And.Contain("last error");
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    private static LiveDubbingCoordinator NewCoordinator(TestProvider provider) =>
        new(provider, new DubbingClipCache(Path.Combine(Path.GetTempPath(), "Lumen2-V3-" + Guid.NewGuid().ToString("N"))), new TestPlayer(), new TestDuck());

    private static TranslatedCue Cue(double start, string text) =>
        new(TimeSpan.FromSeconds(start), TimeSpan.FromSeconds(start + 1), text);

    private sealed class TestProvider : IDubbingTtsProvider
    {
        public string BackendName => "EdgeWs";
        public bool IsAvailable => true;
        public int CallCount { get; private set; }
        public string? FailingText { get; init; }

        public async Task<DubbedClip> SynthesizeAsync(DubbingOptions options, string outputPath, CancellationToken ct = default)
        {
            CallCount++;
            if (string.Equals(options.Text, FailingText, StringComparison.Ordinal)) throw new InvalidOperationException("synthetic failure");
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            await File.WriteAllBytesAsync(outputPath, [1, 2, 3], ct);
            return new DubbedClip(outputPath, TimeSpan.FromSeconds(1), options.VoiceId ?? "voice", BackendName, [], false);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TestPlayer : IDubAudioPlayer
    {
        public bool IsPlaying => false;
        public event Action? ClipFinished { add { } remove { } }
        public void PlayClip(string audioPath, double volumePercent, double speed) { }
        public void SetPaused(bool paused) { }
        public void Stop() { }
        public void SetVolume(double volumePercent) { }
        public void SetSpeed(double speed) { }
        public void Dispose() { }
    }

    private sealed class TestDuck : IDuckingVolumeTarget
    {
        public double DuckFactor { get; private set; } = 1.0;
        public void SetDuckFactor(double factor) => DuckFactor = factor;
        public void ResetDuck() => DuckFactor = 1.0;
    }
}
