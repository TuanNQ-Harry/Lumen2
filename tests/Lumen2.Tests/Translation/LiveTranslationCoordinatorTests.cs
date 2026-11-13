using System.Collections.Concurrent;
using System.Reflection;
using FluentAssertions;
using Lumen2.Core.Models;
using Lumen2.Translation;

namespace Lumen2.Tests.Translation;

public sealed class LiveTranslationCoordinatorTests
{
    [Fact]
    public async Task LookaheadScheduler_BuffersAheadAndMapsAbsoluteTimestamps()
    {
        var extractor = new FakeAudioExtractor();
        var translator = new FakeChineseTranslator((pcm, chunkStart) =>
        {
            if (chunkStart == TimeSpan.Zero)
            {
                return [new TranslatedCue(TimeSpan.FromSeconds(1.0), TimeSpan.FromSeconds(3.0), "Opening line")];
            }

            if (chunkStart == TimeSpan.FromSeconds(17))
            {
                return [new TranslatedCue(TimeSpan.FromSeconds(21.0), TimeSpan.FromSeconds(23.5), "Second window line")];
            }

            return [];
        });
        var overlay = new RecordingOverlayTarget();

        var options = new LiveTranslationOptions
        {
            ChunkDuration = TimeSpan.FromSeconds(20),
            ChunkOverlap = TimeSpan.FromSeconds(3),
            LookaheadBuffer = TimeSpan.FromSeconds(20)
        };

        await using var coordinator = new LiveTranslationCoordinator(extractor, translator, overlay, options);
        await coordinator.StartAsync("fake.mp4", TimeSpan.Zero, mediaDuration: TimeSpan.FromSeconds(60));

        await extractor.WaitForCallCountAsync(1, TimeSpan.FromSeconds(3));
        await translator.WaitForCallCountAsync(1, TimeSpan.FromSeconds(3));
        await WaitUntilAsync(() => coordinator.BufferedWindow.End >= TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(3));

        // At position 0 with 20s buffered and 20s lookahead, scheduler must not fetch chunk 2 yet.
        await Task.Delay(50);
        extractor.RecordedCalls.Should().HaveCount(1);
        extractor.RecordedCalls[0].Should().Be((TimeSpan.Zero, TimeSpan.FromSeconds(20)));

        // Play inside cue 1 -> overlay pushes Opening line
        coordinator.OnPositionChanged(TimeSpan.FromSeconds(1.5));
        overlay.SetCalls.Should().ContainSingle(c => c.AssData.Contains("Opening line"));

        // Advancing to 5s means bufferedEnd (20s) < pos + 20s (25s), triggering overlap chunk [17..37s].
        coordinator.OnPositionChanged(TimeSpan.FromSeconds(5.0));
        await extractor.WaitForCallCountAsync(2, TimeSpan.FromSeconds(3));
        await translator.WaitForCallCountAsync(2, TimeSpan.FromSeconds(3));
        await WaitUntilAsync(() => coordinator.BufferedWindow.End >= TimeSpan.FromSeconds(37), TimeSpan.FromSeconds(3));

        extractor.RecordedCalls[1].Should().Be((TimeSpan.FromSeconds(17), TimeSpan.FromSeconds(20)));

        coordinator.OnPositionChanged(TimeSpan.FromSeconds(22.0));
        overlay.SetCalls.Should().Contain(c => c.AssData.Contains("Second window line"));

        await coordinator.StopAsync();
    }

    [Fact]
    public void MergeAndDeduplicateCues_DeduplicatesOverlapByAlignmentAndMidpointFallback()
    {
        var existing = new List<TranslatedCue>
        {
            new(TimeSpan.FromSeconds(1.0), TimeSpan.FromSeconds(3.0), "First line"),
            new(TimeSpan.FromSeconds(17.5), TimeSpan.FromSeconds(19.5), "Welcome back to the show")
        };

        var incomingAligned = new List<TranslatedCue>
        {
            new(TimeSpan.FromSeconds(17.6), TimeSpan.FromSeconds(19.6), "Welcome back to the show!"),
            new(TimeSpan.FromSeconds(21.0), TimeSpan.FromSeconds(23.0), "Let us begin.")
        };

        IReadOnlyList<TranslatedCue> mergedAligned = LiveTranslationCoordinator.MergeAndDeduplicateCues(
            existing,
            incomingAligned,
            TimeSpan.FromSeconds(17),
            TimeSpan.FromSeconds(20));

        mergedAligned.Select(c => c.EnglishText).Should().Equal(
            "First line",
            "Welcome back to the show!",
            "Let us begin.");

        var incomingDifferent = new List<TranslatedCue>
        {
            new(TimeSpan.FromSeconds(17.2), TimeSpan.FromSeconds(18.0), "Wait a second"),
            new(TimeSpan.FromSeconds(18.8), TimeSpan.FromSeconds(20.5), "Please listen closely")
        };

        IReadOnlyList<TranslatedCue> mergedFallback = LiveTranslationCoordinator.MergeAndDeduplicateCues(
            existing,
            incomingDifferent,
            TimeSpan.FromSeconds(17),
            TimeSpan.FromSeconds(20));

        mergedFallback.Select(c => c.EnglishText).Should().Equal(
            "First line",
            "Welcome back to the show",
            "Please listen closely");
    }

    [Fact]
    public async Task SeekOutsideBufferedWindow_CancelsInFlightWorkClearsOverlayAndResetsCursor()
    {
        var firstChunkStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstChunkCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondChunkCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int callIndex = 0;

        var extractor = new FakeAudioExtractor(async (start, _, ct) =>
        {
            int idx = Interlocked.Increment(ref callIndex);
            if (idx == 1)
            {
                firstChunkStarted.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    firstChunkCancelled.TrySetResult();
                    throw;
                }
            }

            return new float[1600];
        });

        var translator = new FakeChineseTranslator((_, chunkStart) =>
        {
            if (chunkStart == TimeSpan.FromSeconds(44.5))
            {
                secondChunkCompleted.TrySetResult();
                return [new TranslatedCue(TimeSpan.FromSeconds(45.0), TimeSpan.FromSeconds(47.0), "After seek cue")];
            }

            return [];
        });

        var overlay = new RecordingOverlayTarget();
        await using var coordinator = new LiveTranslationCoordinator(extractor, translator, overlay);

        await coordinator.StartAsync("fake.mp4", TimeSpan.Zero, TimeSpan.FromSeconds(120));
        await firstChunkStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        int clearsBeforeSeek = overlay.ClearCalls.Count;

        // Jump > 2.0s outside buffered window [0..0]
        coordinator.OnPositionChanged(TimeSpan.FromSeconds(45.0));

        await firstChunkCancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await secondChunkCompleted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await WaitUntilAsync(() => coordinator.BufferedWindow.End >= TimeSpan.FromSeconds(64.5), TimeSpan.FromSeconds(3));

        overlay.ClearCalls.Count.Should().BeGreaterThan(clearsBeforeSeek);
        extractor.RecordedCalls.Should().Contain(c => c.Start == TimeSpan.FromSeconds(44.5));
        overlay.SetCalls.Should().Contain(c => c.AssData.Contains("After seek cue"));
    }

    [Fact]
    public async Task OnPositionChanged_SuppressesDuplicateOverlayCallsWhenCueUnchanged()
    {
        var extractor = new FakeAudioExtractor();
        var translator = new FakeChineseTranslator((_, chunkStart) =>
            chunkStart == TimeSpan.Zero
                ? [new TranslatedCue(TimeSpan.FromSeconds(2.0), TimeSpan.FromSeconds(5.0), "Steady subtitle")]
                : []);
        var overlay = new RecordingOverlayTarget();

        await using var coordinator = new LiveTranslationCoordinator(extractor, translator, overlay);
        await coordinator.StartAsync("fake.mp4", TimeSpan.Zero, TimeSpan.FromSeconds(20));

        await WaitUntilAsync(() => coordinator.BufferedWindow.End >= TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(3));
        int baselineClears = overlay.ClearCalls.Count;

        coordinator.OnPositionChanged(TimeSpan.FromSeconds(2.1));
        coordinator.OnPositionChanged(TimeSpan.FromSeconds(2.5));
        coordinator.OnPositionChanged(TimeSpan.FromSeconds(3.2));
        coordinator.OnPositionChanged(TimeSpan.FromSeconds(4.9));

        overlay.SetCalls.Should().HaveCount(1);

        coordinator.OnPositionChanged(TimeSpan.FromSeconds(5.1));
        coordinator.OnPositionChanged(TimeSpan.FromSeconds(6.0));
        coordinator.OnPositionChanged(TimeSpan.FromSeconds(7.0));

        (overlay.ClearCalls.Count - baselineClears).Should().Be(1);
    }

    [Fact]
    public async Task DisposeAsync_CancelsActiveWorkAndDisposesOwnedTranslator()
    {
        var translationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var translationCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var extractor = new FakeAudioExtractor();
        var translator = new FakeChineseTranslator(async (_, _, ct) =>
        {
            translationEntered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
                return [];
            }
            catch (OperationCanceledException)
            {
                translationCancelled.TrySetResult();
                throw;
            }
        });
        var overlay = new RecordingOverlayTarget();

        var coordinator = new LiveTranslationCoordinator(
            extractor,
            translator,
            overlay,
            ownsTranslator: true);

        await coordinator.StartAsync("fake.mp4", TimeSpan.Zero, TimeSpan.FromSeconds(40));
        await translationEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        await coordinator.DisposeAsync();

        await translationCancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
        translator.DisposedAsyncCount.Should().Be(1);
        coordinator.IsRunning.Should().BeFalse();
    }

    [Fact]
    public async Task PreSeekTaskIgnoringCancellation_DiscardsStaleCueAndNeverReDisplaysOverlay()
    {
        var preSeekEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePreSeek = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var postSeekEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePostSeek = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var extractor = new FakeAudioExtractor();
        var translator = new FakeChineseTranslator(async (_, chunkStart, _) =>
        {
            if (chunkStart == TimeSpan.Zero)
            {
                preSeekEntered.TrySetResult();
                await releasePreSeek.Task; // Intentionally ignores CancellationToken
                return [new TranslatedCue(TimeSpan.FromSeconds(45.0), TimeSpan.FromSeconds(48.0), "STALE PRE-SEEK CUE")];
            }

            if (chunkStart == TimeSpan.FromSeconds(44.5))
            {
                postSeekEntered.TrySetResult();
                await releasePostSeek.Task;
                return [new TranslatedCue(TimeSpan.FromSeconds(45.0), TimeSpan.FromSeconds(48.0), "FRESH POST-SEEK CUE")];
            }

            return [];
        });

        var overlay = new RecordingOverlayTarget();
        await using var coordinator = new LiveTranslationCoordinator(extractor, translator, overlay);

        await coordinator.StartAsync("fake.mp4", TimeSpan.Zero, TimeSpan.FromSeconds(120));
        await preSeekEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        int clearsBeforeSeek = overlay.ClearCalls.Count;

        // Seek > 2.0s outside buffered window while chunk 0 is still running and ignores ct
        coordinator.OnPositionChanged(TimeSpan.FromSeconds(45.0));
        overlay.ClearCalls.Count.Should().BeGreaterThan(clearsBeforeSeek);

        // Allow pre-seek task to complete; stale cue at 45s must be rejected completely
        releasePreSeek.TrySetResult();
        await postSeekEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        coordinator.GetBufferedCuesSnapshot().Should().BeEmpty();
        overlay.SetCalls.Should().BeEmpty();

        // Allow post-seek chunk to complete; fresh cue renders cleanly
        releasePostSeek.TrySetResult();
        await translator.WaitForCallCountAsync(2, TimeSpan.FromSeconds(3));
        await WaitUntilAsync(() => coordinator.BufferedWindow.End >= TimeSpan.FromSeconds(64.5), TimeSpan.FromSeconds(3));

        coordinator.GetBufferedCuesSnapshot().Select(c => c.EnglishText)
            .Should().Contain("FRESH POST-SEEK CUE")
            .And.NotContain("STALE PRE-SEEK CUE");
        overlay.SetCalls.Should().Contain(c => c.AssData.Contains("FRESH POST-SEEK CUE"));
        overlay.SetCalls.Should().NotContain(c => c.AssData.Contains("STALE PRE-SEEK CUE"));
    }

    [Fact]
    public async Task ConsecutiveChunkErrors_PauseRetriesAfterLimitUntilNextSeek()
    {
        int extractAttempts = 0;
        var pausedAfterThree = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recoveredAfterSeek = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var extractor = new FakeAudioExtractor((start, _, _) =>
        {
            if (start == TimeSpan.Zero)
            {
                if (Interlocked.Increment(ref extractAttempts) >= 3)
                {
                    pausedAfterThree.TrySetResult();
                }

                throw new InvalidOperationException("No audio stream");
            }

            recoveredAfterSeek.TrySetResult();
            return Task.FromResult(new float[1600]);
        });

        var translator = new FakeChineseTranslator((_, _) => []);
        var overlay = new RecordingOverlayTarget();
        var errors = new List<Exception>();

        await using var coordinator = new LiveTranslationCoordinator(extractor, translator, overlay);
        coordinator.TranslationError += errors.Add;

        await coordinator.StartAsync("silent.gif", TimeSpan.Zero, TimeSpan.FromSeconds(60));
        await pausedAfterThree.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Give loop time to verify it does not spin beyond 3 attempts.
        await Task.Delay(350);
        Volatile.Read(ref extractAttempts).Should().Be(3);
        errors.Should().HaveCount(3);

        // Seeking clears error pause and resumes extraction cleanly.
        coordinator.OnPositionChanged(TimeSpan.FromSeconds(25));
        await recoveredAfterSeek.Task.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public void TranslationAssembly_DoesNotExposeSubtitleFileExportMethods()
    {
        Assembly asm = typeof(LiveTranslationCoordinator).Assembly;
        IEnumerable<MethodInfo> methods = asm
            .GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly));

        methods.Should().NotContain(m =>
            m.Name.Contains("Srt", StringComparison.OrdinalIgnoreCase) ||
            m.Name.StartsWith("Export", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException("Timed out waiting for asynchronous translation coordinator state.");
            }

            await Task.Delay(10);
        }
    }

    private sealed class FakeAudioExtractor(
        Func<TimeSpan, TimeSpan, CancellationToken, Task<float[]>>? customHandler = null) : IAudioExtractor
    {
        private readonly ConcurrentQueue<(TimeSpan Start, TimeSpan Duration)> _calls = new();
        private readonly SemaphoreSlim _callSignal = new(0, int.MaxValue);

        public IReadOnlyList<(TimeSpan Start, TimeSpan Duration)> RecordedCalls => _calls.ToArray();

        public async Task<float[]> ExtractPcm16kMonoAsync(
            string mediaPath,
            TimeSpan start,
            TimeSpan duration,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            _calls.Enqueue((start, duration));
            _callSignal.Release();

            if (customHandler is not null)
            {
                return await customHandler(start, duration, ct);
            }

            return new float[1600];
        }

        public async Task WaitForCallCountAsync(int expectedCount, TimeSpan timeout)
        {
            DateTime deadline = DateTime.UtcNow + timeout;
            while (_calls.Count < expectedCount)
            {
                TimeSpan remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero || !await _callSignal.WaitAsync(remaining))
                {
                    throw new TimeoutException($"Expected {expectedCount} audio extraction call(s), observed {_calls.Count}.");
                }
            }
        }
    }

    private sealed class FakeChineseTranslator : IChineseSpeechTranslator
    {
        private readonly Func<ReadOnlyMemory<float>, TimeSpan, CancellationToken, Task<IReadOnlyList<TranslatedCue>>> _handler;
        private readonly SemaphoreSlim _callSignal = new(0, int.MaxValue);
        private int _callCount;
        private int _disposeCount;

        public FakeChineseTranslator(Func<ReadOnlyMemory<float>, TimeSpan, IReadOnlyList<TranslatedCue>> syncHandler)
            : this((pcm, start, _) => Task.FromResult(syncHandler(pcm, start)))
        {
        }

        public FakeChineseTranslator(Func<ReadOnlyMemory<float>, TimeSpan, CancellationToken, Task<IReadOnlyList<TranslatedCue>>> asyncHandler)
        {
            _handler = asyncHandler;
        }

        public WhisperActiveRuntime ActiveRuntime => WhisperActiveRuntime.Vulkan;
        public int DisposedAsyncCount => _disposeCount;

        public async Task<IReadOnlyList<TranslatedCue>> TranslateChunkAsync(
            ReadOnlyMemory<float> pcm16kMono,
            TimeSpan chunkStart,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            IReadOnlyList<TranslatedCue> cues = await _handler(pcm16kMono, chunkStart, ct);
            Interlocked.Increment(ref _callCount);
            _callSignal.Release();
            return cues;
        }

        public async Task WaitForCallCountAsync(int expectedCount, TimeSpan timeout)
        {
            DateTime deadline = DateTime.UtcNow + timeout;
            while (Volatile.Read(ref _callCount) < expectedCount)
            {
                TimeSpan remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero || !await _callSignal.WaitAsync(remaining))
                {
                    throw new TimeoutException($"Expected {expectedCount} translation call(s), observed {_callCount}.");
                }
            }
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCount);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingOverlayTarget : ISubtitleOverlayTarget
    {
        public ConcurrentQueue<(int OverlayId, string AssData, int ResX, int ResY)> SetCalls { get; } = new();
        public ConcurrentQueue<int> ClearCalls { get; } = new();

        public void SetAssOverlay(int overlayId, string assEventsData, int resX = 1280, int resY = 720) =>
            SetCalls.Enqueue((overlayId, assEventsData, resX, resY));

        public void ClearAssOverlay(int overlayId) =>
            ClearCalls.Enqueue(overlayId);
    }
}
