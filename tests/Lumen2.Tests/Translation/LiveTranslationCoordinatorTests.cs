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

        // Same-window midpoint fallback where incoming starts < 600ms after existing overlap tail replaces the clipped tail.
        var existingClipped = new List<TranslatedCue>
        {
            new(TimeSpan.FromSeconds(17.18), TimeSpan.FromSeconds(19.7), "Half phrase here")
        };
        var incomingFull = new List<TranslatedCue>
        {
            new(TimeSpan.FromSeconds(17.50), TimeSpan.FromSeconds(21.2), "Completely rephrased full sentence.")
        };
        IReadOnlyList<TranslatedCue> dedupedFlash = LiveTranslationCoordinator.MergeAndDeduplicateCues(
            existingClipped,
            incomingFull,
            TimeSpan.FromSeconds(17.0),
            TimeSpan.FromSeconds(20.0));
        dedupedFlash.Should().ContainSingle();
        dedupedFlash[0].EnglishText.Should().Be("Completely rephrased full sentence.");
        dedupedFlash[0].Start.Should().Be(TimeSpan.FromSeconds(17.18));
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
            (m.DeclaringType != typeof(DubbedAudioExporter) &&
             m.Name.StartsWith("Export", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public async Task StreamingTranslationAndInitialChunk_EmitsSegmentImmediatelyWithoutDroppingPriorSegments()
    {
        var seg1Emitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSeg2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var extractor = new FakeAudioExtractor();
        var translator = new StreamingFakeChineseTranslator(async (chunkStart, onPartial, ct) =>
        {
            if (chunkStart == TimeSpan.Zero)
            {
                var seg1 = new[] { new TranslatedCue(TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(2.5), "First spoken line") };
                await onPartial!(seg1);
                seg1Emitted.TrySetResult();

                await releaseSeg2.Task.WaitAsync(ct);
                var seg2 = new[] { new TranslatedCue(TimeSpan.FromSeconds(4.0), TimeSpan.FromSeconds(7.0), "Second spoken line") };
                await onPartial(seg2);
                return [.. seg1, .. seg2];
            }

            return [new TranslatedCue(TimeSpan.FromSeconds(9.0), TimeSpan.FromSeconds(11.0), "Next chunk line")];
        });
        var overlay = new RecordingOverlayTarget();

        var options = new LiveTranslationOptions
        {
            InitialChunkDuration = TimeSpan.FromSeconds(8),
            ChunkDuration = TimeSpan.FromSeconds(20),
            ChunkOverlap = TimeSpan.FromSeconds(3),
            LookaheadBuffer = TimeSpan.FromSeconds(20),
            SubColor = "#FFFFFF00",
            SubFontName = "Arial"
        };

        await using var coordinator = new LiveTranslationCoordinator(extractor, translator, overlay, options);
        await coordinator.StartAsync("fake.mp4", TimeSpan.Zero, TimeSpan.FromSeconds(40));

        // Segment 1 renders immediately while Segment 2 is still translating inside Chunk 0!
        await seg1Emitted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        coordinator.OnPositionChanged(TimeSpan.FromSeconds(1.0));
        overlay.SetCalls.Should().Contain(c =>
            c.AssData.Contains(@"\fnArial") &&
            c.AssData.Contains(@"\1c&H0000FFFF&") &&
            c.AssData.Contains("First spoken line"));

        releaseSeg2.TrySetResult();
        await WaitUntilAsync(() => coordinator.BufferedWindow.End >= TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(3));

        // Initial chunk requested 8s, chunk 1 seamlessly stepped to [5..25s] with 20s ChunkDuration,
        // and both streamed segments survived overlap merge cleanly alongside "Next chunk line".
        extractor.RecordedCalls[0].Should().Be((TimeSpan.Zero, TimeSpan.FromSeconds(8)));
        extractor.RecordedCalls[1].Should().Be((TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20)));
        coordinator.GetBufferedCuesSnapshot().Select(c => c.EnglishText)
            .Should().Equal("First spoken line", "Second spoken line", "Next chunk line");
    }

    [Fact]
    public void MergeAndDeduplicateCues_AlignsMultiWordTruncatedPrefixAtOverlapSeam()
    {
        var existing = new List<TranslatedCue>
        {
            new(TimeSpan.FromSeconds(5.1), TimeSpan.FromSeconds(7.8), "I want to go")
        };
        var incoming = new List<TranslatedCue>
        {
            new(TimeSpan.FromSeconds(5.1), TimeSpan.FromSeconds(9.2), "I want to go home right now.")
        };

        IReadOnlyList<TranslatedCue> merged = LiveTranslationCoordinator.MergeAndDeduplicateCues(
            existing,
            incoming,
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(8));

        merged.Select(c => c.EnglishText).Should().Equal("I want to go home right now.");
    }

    [Fact]
    public async Task UnknownDuration_StopsAdvancingWhenAudioExtractorReturnsEmptyAtEof()
    {
        var extractor = new FakeAudioExtractor((start, _, _) =>
            start >= TimeSpan.FromSeconds(8) ? Task.FromResult(Array.Empty<float>()) : Task.FromResult(new float[1600]));
        var translator = new FakeChineseTranslator((_, _) => []);
        var overlay = new RecordingOverlayTarget();

        var options = new LiveTranslationOptions
        {
            InitialChunkDuration = TimeSpan.FromSeconds(8),
            ChunkDuration = TimeSpan.FromSeconds(8),
            ChunkOverlap = TimeSpan.FromSeconds(2),
            LookaheadBuffer = TimeSpan.FromSeconds(60)
        };

        await using var coordinator = new LiveTranslationCoordinator(extractor, translator, overlay, options);
        await coordinator.StartAsync("fake.mp4", TimeSpan.Zero, mediaDuration: null);

        await WaitUntilAsync(() => extractor.RecordedCalls.Count >= 3, TimeSpan.FromSeconds(3));
        await Task.Delay(120);

        // Chunks at 0, 6, 12(empty -> stops spinning past EOF)
        extractor.RecordedCalls.Count.Should().BeLessThanOrEqualTo(3);
    }

    [Fact]
    public async Task EmptyPcm_AtStartBacksOff_AndAtKnownDurationEofSettles()
    {
        var emptyAtStart = new FakeAudioExtractor((_, _, _) => Task.FromResult(Array.Empty<float>()));
        var startErrors = new List<Exception>();
        await using (var startCoordinator = new LiveTranslationCoordinator(
                         emptyAtStart,
                         new FakeChineseTranslator((_, _) => []),
                         new RecordingOverlayTarget()))
        {
            startCoordinator.TranslationError += startErrors.Add;
            await startCoordinator.StartAsync("empty.mp4", TimeSpan.Zero, TimeSpan.FromSeconds(30));
            await WaitUntilAsync(() => startErrors.Count >= 3, TimeSpan.FromSeconds(3));
            await Task.Delay(100);
            emptyAtStart.RecordedCalls.Count.Should().Be(3);
        }

        var knownDuration = new FakeAudioExtractor((start, _, _) =>
            Task.FromResult(start == TimeSpan.Zero ? new float[1600] : Array.Empty<float>()));
        await using var knownCoordinator = new LiveTranslationCoordinator(
            knownDuration,
            new FakeChineseTranslator((_, _) => []),
            new RecordingOverlayTarget(),
            new LiveTranslationOptions
            {
                InitialChunkDuration = TimeSpan.FromSeconds(8),
                ChunkDuration = TimeSpan.FromSeconds(8),
                ChunkOverlap = TimeSpan.FromSeconds(2),
                LookaheadBuffer = TimeSpan.FromSeconds(60)
            });
        await knownCoordinator.StartAsync("known.mp4", TimeSpan.Zero, TimeSpan.FromSeconds(20));
        await WaitUntilAsync(() => knownDuration.RecordedCalls.Count >= 2, TimeSpan.FromSeconds(3));
        await Task.Delay(100);
        knownDuration.RecordedCalls.Count.Should().Be(2);
        knownDuration.RecordedCalls[1].Start.Should().BeGreaterThan(TimeSpan.Zero);
    }

    [Fact]
    public async Task SeekBackToAlreadyTranslatedRange_ServesCachedCuesImmediatelyWithoutReExtracting()
    {
        var extractor = new FakeAudioExtractor();
        var translator = new FakeChineseTranslator((_, chunkStart) =>
        {
            if (chunkStart == TimeSpan.Zero)
            {
                return [new TranslatedCue(TimeSpan.FromSeconds(2.0), TimeSpan.FromSeconds(7.0), "Opening cached cue")];
            }

            if (chunkStart == TimeSpan.FromSeconds(44.5))
            {
                return [new TranslatedCue(TimeSpan.FromSeconds(45.5), TimeSpan.FromSeconds(49.0), "Future section cue")];
            }

            return [];
        });
        var overlay = new RecordingOverlayTarget();
        var metricsEvents = new List<LiveTranslationMetrics>();

        var options = new LiveTranslationOptions
        {
            ChunkDuration = TimeSpan.FromSeconds(20),
            ChunkOverlap = TimeSpan.FromSeconds(3),
            LookaheadBuffer = TimeSpan.FromSeconds(15),
            SeekPreRoll = TimeSpan.FromMilliseconds(500)
        };

        await using var coordinator = new LiveTranslationCoordinator(extractor, translator, overlay, options);
        coordinator.MetricsUpdated += metricsEvents.Add;

        await coordinator.StartAsync("fake.mp4", TimeSpan.Zero, TimeSpan.FromSeconds(120));
        await WaitUntilAsync(() => coordinator.BufferedWindow.End >= TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(3));
        extractor.RecordedCalls.Should().HaveCount(1);

        // Seek far forward to trigger a cache miss and translate [44.5..64.5s]
        coordinator.OnPositionChanged(TimeSpan.FromSeconds(45.0));
        await WaitUntilAsync(() => coordinator.BufferedWindow.Start >= TimeSpan.FromSeconds(44.5) && coordinator.BufferedWindow.End >= TimeSpan.FromSeconds(64.5), TimeSpan.FromSeconds(3));
        extractor.RecordedCalls.Should().HaveCount(2);

        // Scrub back into [0..20s] at 4s (with LookaheadBuffer=15s -> 4+15=19s <= 20s):
        // must hit cache instantly without spawning any new extraction or inference!
        int clearsBeforeBackSeek = overlay.ClearCalls.Count;
        coordinator.OnSeeked(TimeSpan.FromSeconds(4.0));
        await Task.Delay(120);

        coordinator.BufferedWindow.Should().Be((TimeSpan.Zero, TimeSpan.FromSeconds(20)));
        extractor.RecordedCalls.Should().HaveCount(2);
        overlay.ClearCalls.Count.Should().Be(clearsBeforeBackSeek);
        overlay.SetCalls.Should().Contain(c => c.AssData.Contains("Opening cached cue"));
        metricsEvents.Should().Contain(m => m.CacheHitOnLastSeek && m.CachedSegmentCount == 2);
    }

    [Fact]
    public async Task LookaheadScheduler_ScalesWithPlaybackSpeedAndForwardsStreamAndSpeechFilter()
    {
        var extractor = new FakeAudioExtractor();
        var translator = new FakeChineseTranslator((_, _) => []);
        var overlay = new RecordingOverlayTarget();

        var initialOptions = new LiveTranslationOptions
        {
            ChunkDuration = TimeSpan.FromSeconds(20),
            ChunkOverlap = TimeSpan.FromSeconds(3),
            LookaheadBuffer = TimeSpan.FromSeconds(15),
            AudioStreamIndex = 2,
            SpeechFilter = true,
            PlaybackSpeed = 1.0
        };

        await using var coordinator = new LiveTranslationCoordinator(extractor, translator, overlay, initialOptions);
        await coordinator.StartAsync("dual_audio.mkv", TimeSpan.Zero, TimeSpan.FromSeconds(90));

        await extractor.WaitForCallCountAsync(1, TimeSpan.FromSeconds(3));
        await WaitUntilAsync(() => coordinator.BufferedWindow.End >= TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(3));

        extractor.DetailedCalls.Should().Contain(c =>
            c.Start == TimeSpan.Zero && c.AudioStreamIndex == 2 && c.SpeechFilter);

        // At pos=0 with 20s buffered and 15s lookahead at 1x, no second chunk yet.
        await Task.Delay(50);
        extractor.RecordedCalls.Should().HaveCount(1);

        // Switching playback speed to 2.0x scales effective lookahead to 30s -> immediately fetches chunk [17..37s]!
        coordinator.UpdateOptions(initialOptions with { PlaybackSpeed = 2.0 });
        await extractor.WaitForCallCountAsync(2, TimeSpan.FromSeconds(3));
        await WaitUntilAsync(() => coordinator.BufferedWindow.End >= TimeSpan.FromSeconds(37), TimeSpan.FromSeconds(3));
        extractor.RecordedCalls[1].Should().Be((TimeSpan.FromSeconds(17), TimeSpan.FromSeconds(20)));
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
        private readonly ConcurrentQueue<(TimeSpan Start, TimeSpan Duration, int? AudioStreamIndex, bool SpeechFilter)> _detailedCalls = new();
        private readonly SemaphoreSlim _callSignal = new(0, int.MaxValue);

        public IReadOnlyList<(TimeSpan Start, TimeSpan Duration)> RecordedCalls => _calls.ToArray();
        public IReadOnlyList<(TimeSpan Start, TimeSpan Duration, int? AudioStreamIndex, bool SpeechFilter)> DetailedCalls => _detailedCalls.ToArray();

        public Task<float[]> ExtractPcm16kMonoAsync(
            string mediaPath,
            TimeSpan start,
            TimeSpan duration,
            CancellationToken ct = default) =>
            ExtractPcm16kMonoAsync(mediaPath, start, duration, ffmpegStreamIndex: null, speechFilter: false, ct);

        public async Task<float[]> ExtractPcm16kMonoAsync(
            string mediaPath,
            TimeSpan start,
            TimeSpan duration,
            int? ffmpegStreamIndex,
            bool speechFilter = false,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            _calls.Enqueue((start, duration));
            _detailedCalls.Enqueue((start, duration, ffmpegStreamIndex, speechFilter));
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

    private sealed class StreamingFakeChineseTranslator(
        Func<TimeSpan, Func<IReadOnlyList<TranslatedCue>, Task>?, CancellationToken, Task<IReadOnlyList<TranslatedCue>>> handler)
        : IStreamingChineseSpeechTranslator
    {
        public WhisperActiveRuntime ActiveRuntime => WhisperActiveRuntime.Vulkan;

        public Task<IReadOnlyList<TranslatedCue>> TranslateChunkAsync(
            ReadOnlyMemory<float> pcm16kMono,
            TimeSpan chunkStart,
            CancellationToken ct = default) =>
            TranslateChunkStreamingAsync(pcm16kMono, chunkStart, null, ct);

        public Task<IReadOnlyList<TranslatedCue>> TranslateChunkStreamingAsync(
            ReadOnlyMemory<float> pcm16kMono,
            TimeSpan chunkStart,
            Func<IReadOnlyList<TranslatedCue>, Task>? onSegmentTranslated,
            CancellationToken ct = default) =>
            handler(chunkStart, onSegmentTranslated, ct);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task StreamingTranslator_ReceivesIsFinalChunkFlagOnlyAtMediaEnd()
    {
        var recordedFlags = new List<(TimeSpan Start, bool IsFinal)>();
        var firstFinalDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var extractor = new FakeAudioExtractor((start, dur, _) => Task.FromResult(new float[(int)(dur.TotalSeconds * 16_000)]));
        var translator = new FinalChunkAwareTranslator((chunkStart, isFinal) =>
        {
            lock (recordedFlags)
            {
                recordedFlags.Add((chunkStart, isFinal));
                if (isFinal)
                {
                    firstFinalDone.TrySetResult();
                }
            }

            return Task.FromResult<IReadOnlyList<TranslatedCue>>([]);
        });

        var options = new LiveTranslationOptions
        {
            ChunkDuration = TimeSpan.FromSeconds(20),
            ChunkOverlap = TimeSpan.FromSeconds(3),
            LookaheadBuffer = TimeSpan.FromSeconds(40)
        };

        await using var coordinator = new LiveTranslationCoordinator(extractor, translator, new RecordingOverlayTarget(), options);
        await coordinator.StartAsync("short_drama.mp4", TimeSpan.Zero, mediaDuration: TimeSpan.FromSeconds(30));

        await firstFinalDone.Task.WaitAsync(TimeSpan.FromSeconds(3));
        lock (recordedFlags)
        {
            recordedFlags.Should().HaveCount(2);
            recordedFlags[0].Should().Be((TimeSpan.Zero, false));
            recordedFlags[1].Should().Be((TimeSpan.FromSeconds(17), true));
        }
    }

    private sealed class FinalChunkAwareTranslator(
        Func<TimeSpan, bool, Task<IReadOnlyList<TranslatedCue>>> handler)
        : IStreamingChineseSpeechTranslator
    {
        public WhisperActiveRuntime ActiveRuntime => WhisperActiveRuntime.Vulkan;

        public Task<IReadOnlyList<TranslatedCue>> TranslateChunkAsync(
            ReadOnlyMemory<float> pcm16kMono,
            TimeSpan chunkStart,
            CancellationToken ct = default) =>
            handler(chunkStart, false);

        public Task<IReadOnlyList<TranslatedCue>> TranslateChunkStreamingAsync(
            ReadOnlyMemory<float> pcm16kMono,
            TimeSpan chunkStart,
            Func<IReadOnlyList<TranslatedCue>, Task>? onSegmentTranslated,
            CancellationToken ct = default) =>
            handler(chunkStart, false);

        public Task<IReadOnlyList<TranslatedCue>> TranslateChunkStreamingAsync(
            ReadOnlyMemory<float> pcm16kMono,
            TimeSpan chunkStart,
            Func<IReadOnlyList<TranslatedCue>, Task>? onSegmentTranslated,
            bool isFinalChunk,
            CancellationToken ct = default) =>
            handler(chunkStart, isFinalChunk);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task TimingOffsetVerticalMarginAndCuesUpdated_WorkEndToEnd()
    {
        var chunkDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cueUpdates = new List<int>();
        bool observedEnhancedFlag = false;

        var extractor = new EnhancedFlagAudioExtractor((enhanced, _) =>
        {
            observedEnhancedFlag = enhanced;
            return Task.FromResult(new float[16_000 * 5]);
        });
        var translator = new FinalChunkAwareTranslator((start, _) =>
        {
            chunkDone.TrySetResult();
            return Task.FromResult<IReadOnlyList<TranslatedCue>>(
                [new TranslatedCue(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), "Synced dialogue")]);
        });
        var overlay = new RecordingOverlayTarget();
        var options = new LiveTranslationOptions
        {
            ChunkDuration = TimeSpan.FromSeconds(10),
            ChunkOverlap = TimeSpan.FromSeconds(2),
            LookaheadBuffer = TimeSpan.FromSeconds(10),
            SpeechFilter = true,
            EnhancedVoiceFilter = true,
            SubMarginVertical = 50,
            TimingOffset = TimeSpan.FromSeconds(1) // +1s delays cue (2..4s displays at 3..5s)
        };

        await using var coordinator = new LiveTranslationCoordinator(extractor, translator, overlay, options);
        coordinator.CuesUpdated += snapshot =>
        {
            lock (cueUpdates)
            {
                cueUpdates.Add(snapshot.Count);
            }
        };

        await coordinator.StartAsync("sync_test.mp4", TimeSpan.Zero, TimeSpan.FromSeconds(10));
        await chunkDone.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Task.Delay(60);

        observedEnhancedFlag.Should().BeTrue();
        cueUpdates.Should().Contain(1);

        // At playback t = 2.2s with TimingOffset = +1s => effective t = 1.2s => not active yet.
        coordinator.OnPositionChanged(TimeSpan.FromSeconds(2.2));
        overlay.SetCalls.Should().BeEmpty();

        // At playback t = 3.2s with TimingOffset = +1s => effective t = 2.2s => cue active with \pos margin.
        coordinator.OnPositionChanged(TimeSpan.FromSeconds(3.2));
        overlay.SetCalls.Should().ContainSingle(c => c.AssData.Contains(@"\pos(") && c.AssData.Contains("Synced dialogue"));

        await coordinator.StopAsync();
        cueUpdates.Should().EndWith(0);
    }

    [Fact]
    public void WhisperGlossarySanitizer_StripsNonAsciiCharactersPreservingNames()
    {
        WhisperChineseTranslator.SanitizeAsciiGlossaryPrompt("  Qiu Yu, 中文干扰 Jiang   Lin \t")
            .Should().Be("Qiu Yu, Jiang Lin");
        WhisperChineseTranslator.SanitizeAsciiGlossaryPrompt("纯中文").Should().BeEmpty();
    }

    private sealed class EnhancedFlagAudioExtractor(
        Func<bool, CancellationToken, Task<float[]>> onExtract) : IAudioExtractor
    {
        public Task<float[]> ExtractPcm16kMonoAsync(string mediaPath, TimeSpan start, TimeSpan duration, CancellationToken ct = default) =>
            onExtract(false, ct);

        public Task<float[]> ExtractPcm16kMonoAsync(string mediaPath, TimeSpan start, TimeSpan duration, int? ffmpegStreamIndex, bool speechFilter, bool enhancedVoice, CancellationToken ct = default) =>
            onExtract(enhancedVoice, ct);
    }
}
