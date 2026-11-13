using Lumen2.Core.Models;

namespace Lumen2.Translation;

/// <summary>
/// Configuration parameters for sliding-window lookahead ZH-to-EN live translation.
/// </summary>
public sealed record LiveTranslationOptions
{
    public static LiveTranslationOptions Default { get; } = new();

    public int OverlayId { get; init; } = 1;
    public TimeSpan ChunkDuration { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan ChunkOverlap { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan LookaheadBuffer { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan SeekCancelThreshold { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan SeekPreRoll { get; init; } = TimeSpan.FromMilliseconds(500);
    public int FontSize { get; init; } = 42;
    public string? SubColor { get; init; }
    public int OverlayResX { get; init; } = 1280;
    public int OverlayResY { get; init; } = 720;
    public int MaxCharsPerLine { get; init; } = 42;
}

/// <summary>
/// Coordinates sliding-window FFmpeg audio extraction, Whisper ZH-to-EN translation,
/// overlap deduplication, instant seek cancellation, and idempotent libmpv ASS overlay updates.
/// </summary>
public sealed class LiveTranslationCoordinator : IAsyncDisposable
{
    private const int MaxConsecutiveChunkErrors = 3;

    private readonly IAudioExtractor _audioExtractor;
    private readonly IChineseSpeechTranslator _translator;
    private readonly ISubtitleOverlayTarget _overlayTarget;
    private readonly bool _ownsTranslator;
    private readonly object _stateLock = new();
    private readonly object _overlayLock = new();

    private LiveTranslationOptions _options;
    private List<TranslatedCue> _cues = [];
    private string _mediaPath = string.Empty;
    private TimeSpan? _mediaDuration;
    private TimeSpan _bufferedStart;
    private TimeSpan _bufferedEnd;
    private TimeSpan _nextChunkStart;
    private TimeSpan _lastPosition;
    private long _generation;
    private long _overlaySequence;
    private long _lastAppliedOverlaySequence;
    private int _consecutiveChunkErrors;
    private bool _pausedOnError;
    private string? _lastRenderedAss;

    private CancellationTokenSource? _sessionCts;
    private CancellationTokenSource? _activeChunkCts;
    private SemaphoreSlim? _wakeSignal;
    private Task? _workerTask;
    private int _disposed;

    /// <summary>
    /// Initializes a <see cref="LiveTranslationCoordinator"/> with decoupled extraction, translation, and overlay services.
    /// </summary>
    public LiveTranslationCoordinator(
        IAudioExtractor audioExtractor,
        IChineseSpeechTranslator translator,
        ISubtitleOverlayTarget overlayTarget,
        LiveTranslationOptions? options = null,
        bool ownsTranslator = false)
    {
        _audioExtractor = audioExtractor ?? throw new ArgumentNullException(nameof(audioExtractor));
        _translator = translator ?? throw new ArgumentNullException(nameof(translator));
        _overlayTarget = overlayTarget ?? throw new ArgumentNullException(nameof(overlayTarget));
        _options = ValidateOptions(options ?? LiveTranslationOptions.Default);
        _ownsTranslator = ownsTranslator;
    }

    /// <summary>Raised when a non-cancellation background translation error occurs.</summary>
    public event Action<Exception>? TranslationError;

    /// <summary>Active native runtime reported by the underlying translator.</summary>
    public WhisperActiveRuntime ActiveRuntime => _translator.ActiveRuntime;

    /// <summary>True while a live translation session is running.</summary>
    public bool IsRunning
    {
        get
        {
            lock (_stateLock)
            {
                return _workerTask is { IsCompleted: false } && _sessionCts is { IsCancellationRequested: false };
            }
        }
    }

    /// <summary>Gets the currently buffered media timeline window.</summary>
    public (TimeSpan Start, TimeSpan End) BufferedWindow
    {
        get
        {
            lock (_stateLock)
            {
                return (_bufferedStart, _bufferedEnd);
            }
        }
    }

    /// <summary>Updates subtitle styling or lookahead options at runtime.</summary>
    public void UpdateOptions(LiveTranslationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        LiveTranslationOptions validated = ValidateOptions(options);
        string? desiredAss;
        long overlaySequence;
        bool isRunning;

        lock (_stateLock)
        {
            _options = validated;
            desiredAss = FindActiveAssOverlayLocked(_lastPosition);
            overlaySequence = ++_overlaySequence;
            isRunning = _workerTask is { IsCompleted: false } && _sessionCts is { IsCancellationRequested: false };
        }

        if (isRunning)
        {
            PushOverlayIfChanged(desiredAss, overlaySequence);
        }
    }

    /// <summary>Returns an immutable snapshot of currently buffered translated cues.</summary>
    public IReadOnlyList<TranslatedCue> GetBufferedCuesSnapshot()
    {
        lock (_stateLock)
        {
            return _cues.ToArray();
        }
    }

    /// <summary>
    /// Starts live lookahead translation for <paramref name="mediaPath"/> around <paramref name="initialPosition"/>.
    /// </summary>
    public async Task StartAsync(
        string mediaPath,
        TimeSpan initialPosition,
        TimeSpan? mediaDuration = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaPath);
        ct.ThrowIfCancellationRequested();

        await StopAsync().ConfigureAwait(false);

        TimeSpan clampedStart = initialPosition > _options.SeekPreRoll
            ? initialPosition - _options.SeekPreRoll
            : TimeSpan.Zero;

        var sessionCts = new CancellationTokenSource();
        var wakeSignal = new SemaphoreSlim(1, int.MaxValue);
        long clearOverlaySeq;

        lock (_stateLock)
        {
            _mediaPath = mediaPath;
            _mediaDuration = mediaDuration is { } d && d > TimeSpan.Zero ? d : null;
            _bufferedStart = clampedStart;
            _bufferedEnd = clampedStart;
            _nextChunkStart = clampedStart;
            _lastPosition = initialPosition < TimeSpan.Zero ? TimeSpan.Zero : initialPosition;
            _cues = [];
            _generation++;
            _consecutiveChunkErrors = 0;
            _pausedOnError = false;
            clearOverlaySeq = ++_overlaySequence;
            _sessionCts = sessionCts;
            _wakeSignal = wakeSignal;
            _workerTask = Task.Run(() => RunTranslationLoopAsync(sessionCts.Token, wakeSignal), CancellationToken.None);
        }

        ForceClearOverlay(clearOverlaySeq);
        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <summary>
    /// Stops the active live translation session, cancels pending extraction/inference, and clears the overlay.
    /// </summary>
    public async Task StopAsync()
    {
        Task? workerToAwait;
        CancellationTokenSource? sessionCts;
        CancellationTokenSource? activeChunkCts;
        SemaphoreSlim? wakeSignal;
        long clearOverlaySeq;

        lock (_stateLock)
        {
            sessionCts = _sessionCts;
            activeChunkCts = _activeChunkCts;
            workerToAwait = _workerTask;
            wakeSignal = _wakeSignal;

            _sessionCts = null;
            _activeChunkCts = null;
            _workerTask = null;
            _wakeSignal = null;
            _generation++;
            _consecutiveChunkErrors = 0;
            _pausedOnError = false;
            clearOverlaySeq = ++_overlaySequence;
            _cues = [];
            _bufferedStart = TimeSpan.Zero;
            _bufferedEnd = TimeSpan.Zero;
            _nextChunkStart = TimeSpan.Zero;
        }

        CancelSafely(activeChunkCts);
        CancelSafely(sessionCts);
        ReleaseSafely(wakeSignal);

        if (workerToAwait is not null)
        {
            try
            {
                await workerToAwait.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected on stop.
            }
        }

        activeChunkCts?.Dispose();
        sessionCts?.Dispose();
        wakeSignal?.Dispose();

        ForceClearOverlay(clearOverlaySeq);
    }

    /// <summary>
    /// Drives subtitle rendering at playback ticks (~10 Hz) and triggers instant seek cancellation
    /// when playback jumps more than <see cref="LiveTranslationOptions.SeekCancelThreshold"/> outside the buffered window.
    /// </summary>
    public void OnPositionChanged(TimeSpan position) =>
        HandlePositionUpdate(position, isExplicitSeek: false);

    /// <summary>
    /// Notifies the coordinator of an explicit player seek event so stale inference cancels immediately.
    /// </summary>
    public void OnSeeked(TimeSpan position) =>
        HandlePositionUpdate(position, isExplicitSeek: true);

    /// <summary>
    /// Merges newly translated overlap chunk cues into existing cues using sliding-window text alignment
    /// (adapted from VideoCaptioner ChunkMerger) with midpoint timestamp split fallback.
    /// </summary>
    public static IReadOnlyList<TranslatedCue> MergeAndDeduplicateCues(
        IReadOnlyList<TranslatedCue> existing,
        IReadOnlyList<TranslatedCue> incoming,
        TimeSpan overlapStart,
        TimeSpan overlapEnd)
    {
        if (existing.Count == 0)
        {
            return SubtitleTextCleaner.FilterAndNormalizeCues(incoming);
        }

        if (incoming.Count == 0)
        {
            return existing;
        }

        if (overlapEnd <= overlapStart)
        {
            var combinedSimple = new List<TranslatedCue>(existing.Count + incoming.Count);
            combinedSimple.AddRange(existing);
            combinedSimple.AddRange(incoming);
            return SubtitleTextCleaner.FilterAndNormalizeCues(combinedSimple);
        }

        TimeSpan tolerance = TimeSpan.FromMilliseconds(500);
        int leftOverlapStart = existing.Count;
        for (int i = 0; i < existing.Count; i++)
        {
            if (existing[i].End > overlapStart - tolerance)
            {
                leftOverlapStart = i;
                break;
            }
        }

        int rightOverlapEnd = 0;
        for (int j = 0; j < incoming.Count; j++)
        {
            if (incoming[j].Start < overlapEnd + tolerance)
            {
                rightOverlapEnd = j + 1;
            }
            else
            {
                break;
            }
        }

        var merged = new List<TranslatedCue>(existing.Count + incoming.Count);

        if (leftOverlapStart < existing.Count && rightOverlapEnd > 0)
        {
            var leftOverlap = existing.Skip(leftOverlapStart).ToArray();
            var rightOverlap = incoming.Take(rightOverlapEnd).ToArray();
            (int LeftStart, int LeftEnd, int RightStart, int RightEnd, int Matches)? alignment =
                FindBestAlignment(leftOverlap, rightOverlap);

            if (alignment is { } match)
            {
                int leftMid = (match.LeftStart + match.LeftEnd) / 2;
                int rightMid = (match.RightStart + match.RightEnd) / 2;
                int leftCut = leftOverlapStart + leftMid;

                for (int i = 0; i < leftCut; i++)
                {
                    merged.Add(existing[i]);
                }

                for (int j = rightMid; j < incoming.Count; j++)
                {
                    TranslatedCue cue = incoming[j];
                    if (j == rightMid && leftCut < existing.Count && match.Matches > 0)
                    {
                        TranslatedCue matchedLeft = leftOverlap[match.LeftStart];
                        if (matchedLeft.Start < cue.Start &&
                            AreOverlapCuesAligned(matchedLeft, cue))
                        {
                            TimeSpan floorStart = merged.Count > 0 ? merged[^1].End : TimeSpan.Zero;
                            TimeSpan earliest = matchedLeft.Start > floorStart ? matchedLeft.Start : floorStart;
                            if (earliest < cue.Start)
                            {
                                cue = cue with { Start = earliest };
                            }
                        }
                    }

                    merged.Add(cue);
                }

                return SubtitleTextCleaner.FilterAndNormalizeCues(merged);
            }
        }

        // Timestamp midpoint split fallback when wording differs across overlap boundary.
        TimeSpan midpoint = overlapStart + TimeSpan.FromTicks((overlapEnd - overlapStart).Ticks / 2);

        foreach (TranslatedCue cue in existing)
        {
            TimeSpan cueMid = cue.Start + TimeSpan.FromTicks(cue.Duration.Ticks / 2);
            if (cueMid <= midpoint)
            {
                merged.Add(cue);
            }
        }

        foreach (TranslatedCue cue in incoming)
        {
            TimeSpan cueMid = cue.Start + TimeSpan.FromTicks(cue.Duration.Ticks / 2);
            if (cueMid > midpoint)
            {
                merged.Add(cue);
            }
        }

        return SubtitleTextCleaner.FilterAndNormalizeCues(merged);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await StopAsync().ConfigureAwait(false);

        if (_ownsTranslator)
        {
            await _translator.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void HandlePositionUpdate(TimeSpan position, bool isExplicitSeek)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        TimeSpan normalizedPos = position < TimeSpan.Zero ? TimeSpan.Zero : position;
        bool needImmediateClear = false;
        bool needWake = false;
        string? desiredAss = null;
        long overlaySequence;
        CancellationTokenSource? chunkToCancel = null;
        SemaphoreSlim? wakeSignal = null;

        lock (_stateLock)
        {
            if (_sessionCts is null || _sessionCts.IsCancellationRequested)
            {
                return;
            }

            TimeSpan threshold = _options.SeekCancelThreshold;
            bool outsideBuffered = normalizedPos < _bufferedStart - threshold ||
                                   normalizedPos > _bufferedEnd + threshold;
            bool jumped = isExplicitSeek ||
                          Math.Abs((normalizedPos - _lastPosition).TotalSeconds) > threshold.TotalSeconds;

            if (outsideBuffered && jumped)
            {
                TimeSpan resetCursor = normalizedPos > _options.SeekPreRoll
                    ? normalizedPos - _options.SeekPreRoll
                    : TimeSpan.Zero;

                _generation++;
                _consecutiveChunkErrors = 0;
                _pausedOnError = false;
                _cues.Clear();
                _bufferedStart = resetCursor;
                _bufferedEnd = resetCursor;
                _nextChunkStart = resetCursor;
                chunkToCancel = _activeChunkCts;
                _activeChunkCts = null;

                overlaySequence = ++_overlaySequence;
                needImmediateClear = true;
                needWake = true;
            }
            else
            {
                bool needsMoreBuffer = !_pausedOnError &&
                                       _bufferedEnd < normalizedPos + _options.LookaheadBuffer &&
                                       (_mediaDuration is null || _nextChunkStart < _mediaDuration.Value);
                if (needsMoreBuffer)
                {
                    needWake = true;
                }

                desiredAss = FindActiveAssOverlayLocked(normalizedPos);
                overlaySequence = ++_overlaySequence;
            }

            _lastPosition = normalizedPos;
            wakeSignal = _wakeSignal;
        }

        if (chunkToCancel is not null)
        {
            CancelSafely(chunkToCancel);
        }

        if (needImmediateClear)
        {
            ForceClearOverlay(overlaySequence);
        }
        else
        {
            PushOverlayIfChanged(desiredAss, overlaySequence);
        }

        if (needWake)
        {
            ReleaseSafely(wakeSignal);
        }
    }

    private async Task RunTranslationLoopAsync(CancellationToken sessionCt, SemaphoreSlim wakeSignal)
    {
        while (!sessionCt.IsCancellationRequested)
        {
            string mediaPath;
            TimeSpan chunkStart;
            TimeSpan chunkDuration;
            long generation;
            CancellationTokenSource? chunkCts = null;
            bool shouldWait = false;

            lock (_stateLock)
            {
                if (sessionCt.IsCancellationRequested)
                {
                    break;
                }

                bool reachedEof = _mediaDuration is { } dur && _nextChunkStart >= dur;
                bool bufferSatisfied = _bufferedEnd >= _lastPosition + _options.LookaheadBuffer;

                if (_pausedOnError || reachedEof || bufferSatisfied)
                {
                    shouldWait = true;
                    mediaPath = string.Empty;
                    chunkStart = TimeSpan.Zero;
                    chunkDuration = TimeSpan.Zero;
                    generation = _generation;
                }
                else
                {
                    mediaPath = _mediaPath;
                    chunkStart = _nextChunkStart;
                    chunkDuration = _options.ChunkDuration;
                    if (_mediaDuration is { } totalDur)
                    {
                        TimeSpan remaining = totalDur - chunkStart;
                        if (remaining < chunkDuration)
                        {
                            chunkDuration = remaining;
                        }
                    }

                    generation = _generation;
                    chunkCts = CancellationTokenSource.CreateLinkedTokenSource(sessionCt);
                    _activeChunkCts = chunkCts;
                }
            }

            if (shouldWait || chunkDuration <= TimeSpan.Zero)
            {
                try
                {
                    await wakeSignal.WaitAsync(sessionCt).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                continue;
            }

            try
            {
                CancellationToken chunkToken = chunkCts!.Token;
                float[] pcm = await _audioExtractor
                    .ExtractPcm16kMonoAsync(mediaPath, chunkStart, chunkDuration, chunkToken)
                    .ConfigureAwait(false);

                IReadOnlyList<TranslatedCue> chunkCues = await _translator
                    .TranslateChunkAsync(pcm, chunkStart, chunkToken)
                    .ConfigureAwait(false);

                string? desiredAss = null;
                long overlaySequence = 0;
                bool applyOverlay = false;

                lock (_stateLock)
                {
                    if (ReferenceEquals(_activeChunkCts, chunkCts))
                    {
                        _activeChunkCts = null;
                    }

                    if (!sessionCt.IsCancellationRequested &&
                        !chunkToken.IsCancellationRequested &&
                        generation == _generation)
                    {
                        _consecutiveChunkErrors = 0;
                        _pausedOnError = false;

                        TimeSpan chunkEnd = chunkStart + chunkDuration;
                        TimeSpan overlapStart = chunkStart;
                        TimeSpan overlapEnd = _bufferedEnd > chunkStart ? _bufferedEnd : chunkStart;

                        _cues = MergeAndDeduplicateCues(_cues, chunkCues, overlapStart, overlapEnd).ToList();
                        if (chunkEnd > _bufferedEnd)
                        {
                            _bufferedEnd = chunkEnd;
                        }

                        if (_mediaDuration is { } dur && chunkEnd >= dur)
                        {
                            _nextChunkStart = dur;
                        }
                        else
                        {
                            TimeSpan stride = chunkDuration > _options.ChunkOverlap
                                ? chunkDuration - _options.ChunkOverlap
                                : chunkDuration;
                            _nextChunkStart = chunkStart + stride;
                        }

                        desiredAss = FindActiveAssOverlayLocked(_lastPosition);
                        overlaySequence = ++_overlaySequence;
                        applyOverlay = true;
                    }
                }

                if (applyOverlay)
                {
                    PushOverlayIfChanged(desiredAss, overlaySequence);
                }
            }
            catch (OperationCanceledException) when (!sessionCt.IsCancellationRequested)
            {
                // Active chunk cancelled by a seek; loop immediately picks up new seek cursor.
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                bool pauseRetries = false;
                lock (_stateLock)
                {
                    if (generation == _generation)
                    {
                        _consecutiveChunkErrors++;
                        if (_consecutiveChunkErrors >= MaxConsecutiveChunkErrors)
                        {
                            _pausedOnError = true;
                            pauseRetries = true;
                        }
                    }
                }

                TranslationError?.Invoke(ex);
                if (!pauseRetries)
                {
                    try
                    {
                        await Task.Delay(250, sessionCt).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
            finally
            {
                lock (_stateLock)
                {
                    if (ReferenceEquals(_activeChunkCts, chunkCts))
                    {
                        _activeChunkCts = null;
                    }
                }

                chunkCts?.Dispose();
            }
        }
    }

    private string? FindActiveAssOverlayLocked(TimeSpan position)
    {
        foreach (TranslatedCue cue in _cues)
        {
            if (cue.Contains(position))
            {
                string formatted = SubtitleTextCleaner.FormatAssDialogueEvent(
                    cue,
                    _options.FontSize,
                    _options.SubColor,
                    _options.MaxCharsPerLine);
                return formatted.Length > 0 ? formatted : null;
            }
        }

        return null;
    }

    private void PushOverlayIfChanged(string? desiredAss, long overlaySequence)
    {
        lock (_overlayLock)
        {
            if (overlaySequence <= _lastAppliedOverlaySequence)
            {
                return;
            }

            _lastAppliedOverlaySequence = overlaySequence;
            if (string.Equals(desiredAss, _lastRenderedAss, StringComparison.Ordinal))
            {
                return;
            }

            _lastRenderedAss = desiredAss;
            if (desiredAss is null)
            {
                _overlayTarget.ClearAssOverlay(_options.OverlayId);
            }
            else
            {
                _overlayTarget.SetAssOverlay(_options.OverlayId, desiredAss, _options.OverlayResX, _options.OverlayResY);
            }
        }
    }

    private void ForceClearOverlay(long overlaySequence)
    {
        lock (_overlayLock)
        {
            if (overlaySequence <= _lastAppliedOverlaySequence)
            {
                return;
            }

            _lastAppliedOverlaySequence = overlaySequence;
            _lastRenderedAss = null;
            _overlayTarget.ClearAssOverlay(_options.OverlayId);
        }
    }

    private static (int LeftStart, int LeftEnd, int RightStart, int RightEnd, int Matches)? FindBestAlignment(
        IReadOnlyList<TranslatedCue> left,
        IReadOnlyList<TranslatedCue> right)
    {
        int leftLen = left.Count;
        int rightLen = right.Count;
        double bestScore = 0.0;
        (int, int, int, int, int)? bestResult = null;

        for (int i = 1; i <= leftLen + rightLen; i++)
        {
            double epsilon = i / 10000.0;
            int leftStart = Math.Max(0, leftLen - i);
            int leftEnd = Math.Min(leftLen, leftLen + rightLen - i);
            int rightStart = Math.Max(0, i - leftLen);
            int rightEnd = Math.Min(rightLen, i);

            int sliceLen = leftEnd - leftStart;
            int matches = 0;
            for (int k = 0; k < sliceLen; k++)
            {
                if (AreOverlapCuesAligned(left[leftStart + k], right[rightStart + k]))
                {
                    matches++;
                }
            }

            double score = (double)matches / i + epsilon;
            if (matches >= 1 && score > bestScore)
            {
                bestScore = score;
                bestResult = (leftStart, leftEnd, rightStart, rightEnd, matches);
            }
        }

        return bestResult;
    }

    private static bool AreOverlapCuesAligned(TranslatedCue left, TranslatedCue right)
    {
        if (Math.Abs((left.Start - right.Start).TotalSeconds) > 2.5 &&
            Math.Abs((left.End - right.End).TotalSeconds) > 2.5)
        {
            return false;
        }

        return ComputeTextSimilarity(left.EnglishText, right.EnglishText) >= 0.65;
    }

    internal static double ComputeTextSimilarity(string first, string second)
    {
        string a = SubtitleTextCleaner.NormalizeComparisonKey(first);
        string b = SubtitleTextCleaner.NormalizeComparisonKey(second);

        if (a.Length == 0 || b.Length == 0)
        {
            return 0.0;
        }

        if (string.Equals(a, b, StringComparison.Ordinal))
        {
            return 1.0;
        }

        int distance = ComputeLevenshteinDistance(a, b);
        int maxLen = Math.Max(a.Length, b.Length);
        return 1.0 - (double)distance / maxLen;
    }

    private static int ComputeLevenshteinDistance(string a, string b)
    {
        int[] prev = new int[b.Length + 1];
        int[] curr = new int[b.Length + 1];

        for (int j = 0; j <= b.Length; j++)
        {
            prev[j] = j;
        }

        for (int i = 1; i <= a.Length; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                curr[j] = Math.Min(
                    Math.Min(curr[j - 1] + 1, prev[j] + 1),
                    prev[j - 1] + cost);
            }

            (prev, curr) = (curr, prev);
        }

        return prev[b.Length];
    }

    private static LiveTranslationOptions ValidateOptions(LiveTranslationOptions options)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(options.OverlayId);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.ChunkDuration, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.ChunkOverlap, TimeSpan.Zero);
        if (options.ChunkOverlap >= options.ChunkDuration)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "ChunkOverlap must be smaller than ChunkDuration.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.LookaheadBuffer, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.SeekCancelThreshold, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.SeekPreRoll, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.OverlayResX, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.OverlayResY, 0);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxCharsPerLine, 8);
        return options;
    }

    private static void CancelSafely(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }
    }

    private static void ReleaseSafely(SemaphoreSlim? semaphore)
    {
        if (semaphore is null)
        {
            return;
        }

        try
        {
            if (semaphore.CurrentCount < 4)
            {
                semaphore.Release();
            }
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }
        catch (SemaphoreFullException)
        {
            // Already signaled.
        }
    }
}
