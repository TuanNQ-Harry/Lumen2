using System.Collections.Concurrent;
using FluentAssertions;
using Lumen2.Core.Models;
using Lumen2.Playback;
using Lumen2.Translation;

namespace Lumen2.Tests.Translation;

public sealed class LiveDubbingCoordinatorTests
{
    [Fact]
    public async Task ReadinessSnapshot_ReportsPendingAndRaisesChanged()
    {
        var provider = new FakeProvider();
        var player = new FakePlayer();
        var duck = new FakeDuck();
        await using var coordinator = NewCoordinator(provider, player, duck);
        coordinator.UpdateSettings(new LiveDubbingSettings(LookaheadSeconds: 0));
        IReadOnlyList<CueReadinessSpan>? changed = null;
        coordinator.ReadinessChanged += spans => changed = spans;

        coordinator.UpdateCues([Cue(2, 3)]);

        coordinator.GetCueReadinessSnapshot().Should().ContainSingle()
            .Which.Status.Should().Be(CueDubStatus.Pending);
        changed.Should().NotBeNull();
        changed!.Should().ContainSingle();
    }

    [Theory]
    [InlineData("CinemaBroadcast", "scaletempo2,lavfi=[highpass=f=85:poles=2,equalizer=f=180:width_type=o:width=1.1:g=-1.5,equalizer=f=2400:width_type=o:width=1.1:g=2.2,equalizer=f=4200:width_type=o:width=1.2:g=2.5,acompressor=threshold=0.08:ratio=2.4:attack=10:release=120:makeup=2.6,alimiter=level=false:limit=0.84:attack=2:release=40]")]
    [InlineData("CleanLoud", "scaletempo2,lavfi=[highpass=f=80:poles=2,acompressor=threshold=0.08:ratio=2.4:attack=10:release=120:makeup=2.6,alimiter=level=false:limit=0.84:attack=2:release=40]")]
    [InlineData("Raw", "scaletempo2")]
    [InlineData("Unknown", "scaletempo2,lavfi=[highpass=f=85:poles=2,equalizer=f=180:width_type=o:width=1.1:g=-1.5,equalizer=f=2400:width_type=o:width=1.1:g=2.2,equalizer=f=4200:width_type=o:width=1.2:g=2.5,acompressor=threshold=0.08:ratio=2.4:attack=10:release=120:makeup=2.6,alimiter=level=false:limit=0.84:attack=2:release=40]")]
    public void DubAudioPlayer_BuildsExpectedAudioFilterChain(string profile, string expected) =>
        DubAudioPlayer.BuildAudioFilterChain(profile).Should().Be(expected);

    [Fact]
    public void DubAudioPlayer_HeadlessProfileVolumeAndMuteOperations_DoNotThrow()
    {
        using var player = new DubAudioPlayer();
        player.Initialize(headless: true);
        player.SetAudioProfile("CleanLoud");
        player.SetVolume(180);
        player.SetMuted(true);
        player.SetMuted(false);
    }

    [Fact]
    public void IsDuplicateOrNearDuplicate_DetectsRepetitiveScreenshotCues()
    {
        LiveDubbingCoordinator.IsDuplicateOrNearDuplicate(
            "Ngôi làng này đều bị nguyền rủa.",
            "ngôi làng này đều bị nguyền rủa.").Should().BeTrue();
        LiveDubbingCoordinator.IsDuplicateOrNearDuplicate(
            "Ngôi làng này đều bị nguyền rủa.",
            "Ngôi làng này bị nguyền rủa. đã").Should().BeTrue();
        LiveDubbingCoordinator.ComputeTokenJaccard(
            "Ngôi làng này đều bị nguyền rủa.",
            "Ngôi làng này bị nguyền rủa. đã").Should().BeGreaterThanOrEqualTo(0.55);
    }

    [Fact]
    public void ComputeSlotFitSpeed_ScalesWithinCapAndRespectsPlaybackSpeed() =>
        LiveDubbingCoordinator.ComputeSlotFitSpeed(TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(2), 1.1, 1.35).Should().BeApproximately(1.485, 0.001);

    [Fact]
    public void IsCueStale_SkipsBeyondMaxDrift()
    {
        var cue = Cue(10, 12);
        LiveDubbingCoordinator.IsCueStale(cue, 11.4).Should().BeFalse();
        LiveDubbingCoordinator.IsCueStale(cue, 11.51).Should().BeTrue();
    }

    [Fact]
    public void ComputeDuckRampFactor_InterpolatesAndHandlesZeroRamp()
    {
        LiveDubbingCoordinator.ComputeDuckRampFactor(1, 0.2, 100, 200).Should().BeApproximately(0.6, 0.001);
        LiveDubbingCoordinator.ComputeDuckRampFactor(1, 0.2, 20, 0).Should().Be(0.2);
    }

    [Fact]
    public void ShouldSkipUntranslatedCue_RejectsRawCjkForVietnamese()
    {
        LiveDubbingCoordinator.ShouldSkipUntranslatedCue(
            new TranslatedCue(TimeSpan.Zero, TimeSpan.FromSeconds(1), "你好", "你好"), "vi").Should().BeTrue();
        LiveDubbingCoordinator.ShouldSkipUntranslatedCue(
            new TranslatedCue(TimeSpan.Zero, TimeSpan.FromSeconds(1), "Xin chào", "你好"), "vi").Should().BeFalse();
    }

    [Fact]
    public async Task Coordinator_SynthesizesLookahead_PlaysAtCueStart_AndDucksThenRestores()
    {
        var provider = new FakeProvider();
        var player = new FakePlayer();
        var duck = new FakeDuck();
        await using var coordinator = NewCoordinator(provider, player, duck);
        coordinator.UpdateSettings(new LiveDubbingSettings(LookaheadSeconds: 18, DuckRampMs: 0, DuckLevel: 0.2));
        coordinator.UpdateCues([Cue(2, 4)]);
        coordinator.OnPositionChanged(0);
        await WaitUntil(() => provider.CallCount == 1 && coordinator.PendingSynthesisCount == 0);
        coordinator.OnPositionChanged(2);

        player.PlayCalls.Should().ContainSingle();
        duck.Values.Should().Contain(0.2);
        player.Finish();
        duck.Values.Last().Should().Be(1.0);
    }

    [Fact]
    public async Task Coordinator_ReusesCacheWithoutResynthesis_OnSeekBack()
    {
        var provider = new FakeProvider();
        var player = new FakePlayer();
        var duck = new FakeDuck();
        await using var coordinator = NewCoordinator(provider, player, duck);
        coordinator.UpdateSettings(new LiveDubbingSettings(DuckRampMs: 0));
        coordinator.UpdateCues([Cue(1, 2)]);
        coordinator.OnPositionChanged(0);
        await WaitUntil(() => provider.CallCount == 1 && coordinator.PendingSynthesisCount == 0);
        coordinator.OnPositionChanged(1);
        coordinator.OnSeeked(0);
        coordinator.OnPositionChanged(1);
        await Task.Delay(50);
        provider.CallCount.Should().Be(1);
        player.PlayCalls.Count.Should().Be(2);
    }

    [Fact]
    public async Task Coordinator_OnSeeked_CancelsInFlight_StopsAudio_AndResetsDuckImmediately()
    {
        var provider = new FakeProvider { Delay = TimeSpan.FromSeconds(5) };
        var player = new FakePlayer();
        var duck = new FakeDuck { Current = 0.2 };
        await using var coordinator = NewCoordinator(provider, player, duck);
        coordinator.UpdateCues([Cue(1, 2)]);
        coordinator.OnPositionChanged(0);
        await WaitUntil(() => coordinator.PendingSynthesisCount == 1);
        coordinator.OnSeeked(0);
        player.StopCount.Should().Be(1);
        duck.Values.Last().Should().Be(1.0);
        coordinator.PendingSynthesisCount.Should().Be(0);
    }

    [Fact]
    public async Task Coordinator_StopDuringDuckRamp_StaysAtFullVolume()
    {
        var provider = new FakeProvider();
        var player = new FakePlayer();
        var duck = new FakeDuck();
        await using var coordinator = NewCoordinator(provider, player, duck);
        coordinator.UpdateSettings(new LiveDubbingSettings(DuckRampMs: 200, DuckLevel: 0.2));
        coordinator.UpdateCues([Cue(0, 1)]);
        coordinator.OnPositionChanged(0);
        await WaitUntil(() => provider.CallCount == 1 && coordinator.PendingSynthesisCount == 0);
        coordinator.OnPositionChanged(0);

        coordinator.Stop();
        int writesAtStop = duck.Values.Count;
        await Task.Delay(80);

        duck.DuckFactor.Should().Be(1.0);
        duck.Values.Skip(writesAtStop).Should().OnlyContain(value => value == 1.0);
    }

    [Fact]
    public async Task Coordinator_SkipsStaleCueBeyondDriftLimit()
    {
        var provider = new FakeProvider();
        var player = new FakePlayer();
        var duck = new FakeDuck();
        await using var coordinator = NewCoordinator(provider, player, duck);
        coordinator.UpdateCues([Cue(1, 2)]);
        coordinator.OnPositionChanged(0);
        await WaitUntil(() => provider.CallCount == 1 && coordinator.PendingSynthesisCount == 0);
        coordinator.OnPositionChanged(3);
        player.PlayCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task Coordinator_CatchUpStartsNewestReadyCueAndSkipsEarlierCue()
    {
        var provider = new FakeProvider();
        var player = new FakePlayer();
        await using var coordinator = NewCoordinator(provider, player, new FakeDuck());
        coordinator.UpdateSettings(new LiveDubbingSettings(DuckPreRollSeconds: 0.3, DuckRampMs: 0));
        coordinator.UpdateCues([Cue(0.5, 1.5, "earlier"), Cue(1.8, 2.8, "newer")]);
        coordinator.OnPositionChanged(0);
        await WaitUntil(() => provider.CallCount == 2 && coordinator.PendingSynthesisCount == 0);

        coordinator.OnPositionChanged(1.6);
        player.PlayCalls.Should().ContainSingle();
        provider.TextByPath[player.PlayCalls[0].Path].Should().Be("newer");

        player.Finish();
        player.PlayCalls.Should().ContainSingle();
    }

    [Fact]
    public async Task Coordinator_OnPauseChanged_ForwardsToAudioPlayer()
    {
        var player = new FakePlayer();
        await using var coordinator = NewCoordinator(new FakeProvider(), player, new FakeDuck());
        coordinator.OnPauseChanged(true);
        coordinator.OnPauseChanged(false);
        player.Pauses.Should().Equal(true, false);
    }

    [Fact]
    public async Task Coordinator_ForwardsAudioProfileVolumeAndMuteState()
    {
        var player = new FakePlayer();
        var coordinator = NewCoordinator(new FakeProvider(), player, new FakeDuck());
        try
        {
            coordinator.UpdateSettings(new LiveDubbingSettings(DubVolumePercent: 200, AudioProfile: "CleanLoud"));
            coordinator.UpdateCues([Cue(0, 1)]);
            coordinator.OnPositionChanged(0);
            await WaitUntil(() => coordinator.PendingSynthesisCount == 0 && player.PlayCalls.Count == 0 && player.Profiles.Count > 0);
            coordinator.OnPositionChanged(0);
            coordinator.OnMuteChanged(true);
            coordinator.OnMuteChanged(false);
            player.Profiles.Should().Contain("CleanLoud");
            player.PlayCalls.Should().ContainSingle().Which.Volume.Should().Be(200);
            player.Mutes.Should().Equal(true, false);
        }
        finally
        {
            await coordinator.DisposeAsync();
        }
    }

    [Fact]
    public void MpvPlayer_DuckFactor_DoesNotClobberBaseVolume_AndResetRestores()
    {
        using var player = new MpvPlayer();
        player.Initialize(headless: true);
        player.SetVolume(80);
        player.SetDuckFactor(0.25);
        player.DuckFactor.Should().Be(0.25);
        player.GetPropertyDouble("volume").Should().BeApproximately(20, 0.5);
        player.ResetDuck();
        player.GetPropertyDouble("volume").Should().BeApproximately(80, 0.5);
    }

    private static LiveDubbingCoordinator NewCoordinator(FakeProvider provider, FakePlayer player, FakeDuck duck) =>
        new(provider, new DubbingClipCache(Path.Combine(Path.GetTempPath(), "Lumen2Tests", Guid.NewGuid().ToString("N"))), player, duck);

    private static TranslatedCue Cue(double start, double end, string text = "hello") =>
        new(TimeSpan.FromSeconds(start), TimeSpan.FromSeconds(end), text);

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (int i = 0; i < 100 && !condition(); i++) await Task.Delay(20);
        condition().Should().BeTrue();
    }

    private sealed class FakeProvider : IDubbingTtsProvider
    {
        public string BackendName => "EdgeWs";
        public bool IsAvailable => true;
        public int CallCount { get; private set; }
        public TimeSpan Delay { get; init; }
        public ConcurrentDictionary<string, string> TextByPath { get; } = new();

        public async Task<DubbedClip> SynthesizeAsync(DubbingOptions options, string outputPath, CancellationToken ct = default)
        {
            CallCount++;
            await Task.Delay(Delay, ct);
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            await File.WriteAllBytesAsync(outputPath, [1, 2, 3], ct);
            TextByPath[outputPath] = options.Text;
            return new DubbedClip(outputPath, TimeSpan.FromSeconds(1), "voice", BackendName, [], false);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakePlayer : IDubAudioPlayer
    {
        public bool IsPlaying { get; private set; }
        public List<(string Path, double Volume, double Speed)> PlayCalls { get; } = [];
        public List<bool> Pauses { get; } = [];
        public List<double> VolumeCalls { get; } = [];
        public List<string> Profiles { get; } = [];
        public List<bool> Mutes { get; } = [];
        public int StopCount { get; private set; }
        public event Action? ClipFinished;
        public void PlayClip(string audioPath, double volumePercent, double speed) { IsPlaying = true; PlayCalls.Add((audioPath, volumePercent, speed)); }
        public void SetPaused(bool paused) => Pauses.Add(paused);
        public void Stop() { IsPlaying = false; StopCount++; }
        public void SetVolume(double volumePercent) => VolumeCalls.Add(volumePercent);
        public void SetSpeed(double speed) { }
        public void SetAudioProfile(string profile) => Profiles.Add(profile);
        public void SetMuted(bool muted) => Mutes.Add(muted);
        public void Finish() { IsPlaying = false; ClipFinished?.Invoke(); }
        public void Dispose() { }
    }

    private sealed class FakeDuck : IDuckingVolumeTarget
    {
        public double Current { get; set; } = 1.0;
        public ConcurrentQueue<double> Values { get; } = new();
        public double DuckFactor => Current;
        public void SetDuckFactor(double factor) { Current = factor; Values.Enqueue(factor); }
        public void ResetDuck() { Current = 1.0; Values.Enqueue(1.0); }
    }
}
