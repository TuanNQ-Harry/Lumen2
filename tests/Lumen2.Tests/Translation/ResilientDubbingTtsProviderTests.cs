using FluentAssertions;
using Lumen2.Translation;

namespace Lumen2.Tests.Translation;

public sealed class ResilientDubbingTtsProviderTests
{
    [Fact]
    public async Task RateLimitFallsBackWithEdgeVoiceAndCooldownThenRetriesPrimary()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var primary = new FakeProvider("GeminiTts", true, new InvalidOperationException("HTTP 429 quota rate limit"));
        var fallback = new FakeProvider("EdgeWs", true);
        await using var provider = new ResilientDubbingTtsProvider(primary, fallback, utcNow: () => now);

        DubbedClip first = await provider.SynthesizeAsync(new DubbingOptions("hello", "vi", "speaker_a"), "preview.wav");
        first.AudioPath.Should().EndWith("preview.mp3");
        fallback.LastOptions!.VoiceId.Should().Be("vi-VN-NamMinhNeural");
        provider.IsInCooldown.Should().BeTrue();
        await provider.SynthesizeAsync(new DubbingOptions("second", "vi"), "second.wav");
        primary.Calls.Should().Be(1);
        now = now.AddSeconds(121);
        await provider.SynthesizeAsync(new DubbingOptions("third", "vi"), "third.wav");
        primary.Calls.Should().Be(2);
    }

    [Fact]
    public async Task TransientFailureUsesThirtySecondCooldown()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var primary = new FakeProvider("GeminiTts", true, new InvalidOperationException("temporary failure"));
        await using var provider = new ResilientDubbingTtsProvider(primary, new FakeProvider("EdgeWs", true), utcNow: () => now);
        await provider.SynthesizeAsync(new DubbingOptions("hello", "en"), "x.wav");
        provider.IsInCooldown.Should().BeTrue();
        now = now.AddSeconds(31);
        provider.IsInCooldown.Should().BeFalse();
    }

    [Fact]
    public async Task CallerCancellationIsNotConvertedToFallback()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var primary = new FakeProvider("GeminiTts", true, new OperationCanceledException());
        var fallback = new FakeProvider("EdgeWs", true);
        await using var provider = new ResilientDubbingTtsProvider(primary, fallback);
        Func<Task> act = () => provider.SynthesizeAsync(new DubbingOptions("hello", "en"), "x.wav", cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
        fallback.Calls.Should().Be(0);
    }

    private sealed class FakeProvider(string name, bool available, Exception? failure = null) : IDubbingTtsProvider
    {
        public string BackendName { get; } = name;
        public bool IsAvailable { get; } = available;
        public int Calls { get; private set; }
        public DubbingOptions? LastOptions { get; private set; }
        public Task<DubbedClip> SynthesizeAsync(DubbingOptions options, string outputPath, CancellationToken ct = default)
        {
            Calls++;
            LastOptions = options;
            ct.ThrowIfCancellationRequested();
            if (failure is not null) throw failure;
            return Task.FromResult(new DubbedClip(outputPath, TimeSpan.FromSeconds(1), options.VoiceId ?? "", BackendName, [], false));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
