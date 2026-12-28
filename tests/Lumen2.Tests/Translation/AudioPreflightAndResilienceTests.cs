using System.Collections.Concurrent;
using FluentAssertions;
using Lumen2.Core.Models;
using Lumen2.Translation;

namespace Lumen2.Tests.Translation;

public sealed class AudioPreflightAndResilienceTests
{
    [Fact]
    public void ParseVolumeDetect_DetectsQuiet40AndClipping41Profiles()
    {
        var profile = AudioPreflightAnalyzer.ParseVolumeDetect("[Parsed_volumedetect] mean_volume: -35.4 dB\n[Parsed_volumedetect] max_volume: -14.5 dB");
        profile.Should().NotBeNull();
        profile!.IsQuiet.Should().BeTrue();
        profile.IsNearClipping.Should().BeFalse();
        profile.RecommendedDuckFactor.Should().Be(0.22);

        var clipping = AudioPreflightAnalyzer.ParseVolumeDetect("mean_volume: -12.0 dB\nmax_volume: 0.0 dB");
        clipping!.IsNearClipping.Should().BeTrue();
        clipping.RecommendedDuckFactor.Should().Be(0.10);
        clipping.RecommendedSpeechBoostGainDb.Should().Be(-3.0);
    }

    [Fact]
    public void DbToLinearGain_MatchesExpectedDecibelRatios() =>
        AudioPreflightAnalyzer.DbToLinearGain(-18).Should().BeApproximately(0.1259, 0.0001);

    [Fact]
    public void ComputeRetryDelay_UsesExponentialBackoffWithJitterAndCap()
    {
        EdgeWsTtsProvider.ComputeRetryDelay(0, 0).Should().Be(TimeSpan.FromMilliseconds(240));
        EdgeWsTtsProvider.ComputeRetryDelay(1, 0.5).Should().Be(TimeSpan.FromMilliseconds(600));
        EdgeWsTtsProvider.ComputeRetryDelay(20, 1).Should().Be(TimeSpan.FromMilliseconds(4800));
    }

    [Fact]
    public void EdgeWsTtsProvider_CircuitBreakerOpensAfterThresholdAndRecoversAfterCooldown()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var provider = new EdgeWsTtsProvider(() => now);
        for (int i = 0; i < 5; i++) provider.RecordFailureForTest();
        provider.IsCircuitOpen.Should().BeTrue();
        now += TimeSpan.FromSeconds(21);
        provider.IsCircuitOpen.Should().BeFalse();
        provider.RecordFailureForTest();
        provider.RecordSuccessForTest();
        provider.IsCircuitOpen.Should().BeFalse();
    }

    [Fact]
    public void DubbingClipCache_TracksHitsMissesEvictions_AndSeparatesVideoNamespaces()
    {
        string root = Path.Combine(Path.GetTempPath(), "Lumen2-AudioPreflight-" + Guid.NewGuid().ToString("N"));
        try
        {
            string keyA = DubbingClipCache.ComputeKey("EdgeWs", "voice", "vi", "hello", 1, videoNamespace: "video-a");
            string keyB = DubbingClipCache.ComputeKey("EdgeWs", "voice", "vi", "hello", 1, videoNamespace: "video-b");
            keyA.Should().NotBe(keyB);
            var cache = new DubbingClipCache(root, 3);
            Directory.CreateDirectory(root);
            string path = cache.GetCachePath(keyA);
            File.WriteAllBytes(path, [1, 2, 3]);
            cache.Register(keyA, path);
            cache.TryGet(keyA, out _).Should().BeTrue();
            cache.TryGet("missing", out _).Should().BeFalse();
            cache.HitCount.Should().Be(1);
            cache.MissCount.Should().Be(1);
            cache.TotalBytes.Should().Be(3);
            cache.EntryCount.Should().Be(1);
            string second = cache.GetCachePath("second");
            File.WriteAllBytes(second, [4, 5, 6]);
            cache.Register("second", second);
            cache.EvictionCount.Should().Be(1);
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task LiveDubbingCoordinator_HoldsDuckBetweenBackToBackCues_AndReportsDiagnostics()
    {
        var player = new FakePlayer();
        var duck = new FakeDuck();
        var states = new List<string>();
        await using var coordinator = new LiveDubbingCoordinator(new FakeProvider(), new DubbingClipCache(Path.Combine(Path.GetTempPath(), "Lumen2-AudioPreflight-" + Guid.NewGuid().ToString("N"))), player, duck);
        coordinator.DiagnosticsChanged += snapshot => states.Add(snapshot.State);
        coordinator.UpdateSettings(new LiveDubbingSettings(DuckLevel: 0.2, DuckRampMs: 0, DuckHoldMs: 350));
        coordinator.UpdateCues([Cue(0, 1, "hello"), Cue(1.2, 2, "world")]);
        coordinator.OnPositionChanged(0);
        await WaitUntil(() => coordinator.PendingSynthesisCount == 0 && coordinator.GetDiagnosticsSnapshot().ReadyCueCount == 2);
        coordinator.OnPositionChanged(0);
        coordinator.OnPositionChanged(1.0);
        player.Finish();
        duck.DuckFactor.Should().Be(0.2);
        states.Should().Contain("Playing");
        coordinator.GetDiagnosticsSnapshot().BackendName.Should().Be("Test");
    }

    private static TranslatedCue Cue(double start, double end, string text) => new(TimeSpan.FromSeconds(start), TimeSpan.FromSeconds(end), text);
    private static async Task WaitUntil(Func<bool> condition) { for (int i = 0; i < 100 && !condition(); i++) await Task.Delay(20); condition().Should().BeTrue(); }

    private sealed class FakeProvider : IDubbingTtsProvider
    {
        public string BackendName => "Test";
        public bool IsAvailable => true;
        public async Task<DubbedClip> SynthesizeAsync(DubbingOptions options, string outputPath, CancellationToken ct = default)
        { Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!); await File.WriteAllBytesAsync(outputPath, [1, 2, 3], ct); return new DubbedClip(outputPath, TimeSpan.FromSeconds(1), "voice", BackendName, [], false); }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakePlayer : IDubAudioPlayer
    {
        public bool IsPlaying { get; private set; }
        public event Action? ClipFinished;
        public void PlayClip(string audioPath, double volumePercent, double speed) => IsPlaying = true;
        public void SetPaused(bool paused) { }
        public void Stop() => IsPlaying = false;
        public void SetVolume(double volumePercent) { }
        public void SetSpeed(double speed) { }
        public void Finish() { IsPlaying = false; ClipFinished?.Invoke(); }
        public void Dispose() { }
    }

    private sealed class FakeDuck : IDuckingVolumeTarget
    {
        public double DuckFactor { get; private set; } = 1.0;
        public void SetDuckFactor(double factor) => DuckFactor = factor;
        public void ResetDuck() => DuckFactor = 1.0;
    }
}
