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
    public TimeSpan? InitialChunkDuration { get; init; }
    public TimeSpan ChunkOverlap { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan LookaheadBuffer { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan SeekCancelThreshold { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan SeekPreRoll { get; init; } = TimeSpan.FromMilliseconds(500);
    public int FontSize { get; init; } = 42;
    public string? SubColor { get; init; }
    public string? SubFontName { get; init; }
    public int OverlayResX { get; init; } = 1280;
    public int OverlayResY { get; init; } = 720;
    public int MaxCharsPerLine { get; init; } = 42;
    public int? AudioStreamIndex { get; init; }
    public bool SpeechFilter { get; init; }
    public bool EnhancedVoiceFilter { get; init; }
    public bool SubPositionTop { get; init; }
    public bool SubBackgroundBox { get; init; }
    public int SubMarginVertical { get; init; }
    public int SubVerticalPositionPercent { get; init; }
    public TimeSpan TimingOffset { get; init; } = TimeSpan.Zero;
    public double PlaybackSpeed { get; init; } = 1.0;
    public string SourceLanguage { get; init; } = TranslationLanguages.DefaultSourceCode;
    public string TargetLanguage { get; init; } = TranslationLanguages.DefaultTargetCode;
    public bool Stage1IsNativeTranscript { get; init; }
    public string? GlossaryPrompt { get; init; }
    public bool ShowBilingualOverlay { get; init; }
}

/// <summary>Live runtime telemetry emitted by <see cref="LiveTranslationCoordinator"/>.</summary>
public sealed record LiveTranslationMetrics(
    TimeSpan BufferedStart,
    TimeSpan BufferedEnd,
    double? LastChunkElapsedMs,
    int CachedSegmentCount,
    bool CacheHitOnLastSeek);

/// <summary>
/// Coordinates sliding-window FFmpeg audio extraction, Whisper multi-language speech decoding,
/// optional Stage-2 neural/LLM target translation, overlap deduplication, non-contiguous seek cue caching,
/// instant seek cancellation, and idempotent libmpv ASS overlay updates.
/// </summary>
public sealed class LiveTranslationCoordinator : IAsyncDisposable
{
    private const int MaxConsecutiveChunkErrors = 3;
    private const int MaxRetainedSegments = 48;
    private const int MaxRetainedCues = 4_000;

    private sealed class CoveredSegment(TimeSpan start, TimeSpan end, List<TranslatedCue> cues)
    {
        public TimeSpan Start { get; set; } = start;
        public TimeSpan End { get; set; } = end;
        public List<TranslatedCue> Cues { get; set; } = cues;
    }

    private readonly IAudioExtractor? _audioExtractor;
    private readonly IChineseSpeechTranslator? _translator;
    private readonly IOcrChunkExtractor? _ocrExtractor;
    private readonly ITextTranslator? _textTranslator;
    private readonly ISubtitleOverlayTarget _overlayTarget;
    private readonly bool _ownsTranslator;
    private readonly bool _ownsOcrExtractor;
    private readonly bool _ownsTextTranslator;
    private readonly object _stateLock = new();
    private readonly object _overlayLock = new();

    private LiveTranslationOptions _options;
    private readonly List<CoveredSegment> _segments = [];
    private CoveredSegment? _activeSegment;
    private string _mediaPath = string.Empty;
    private TimeSpan? _mediaDuration;
    private TimeSpan _bufferedStart;
    private TimeSpan _bufferedEnd;
    private TimeSpan _nextChunkStart;
    private TimeSpan _lastPosition;
    private double? _lastChunkElapsedMs;
    private bool _lastSeekWasCacheHit;
    private long _generation;
    private long _overlaySequence;
    private long _lastAppliedOverlaySequence;
    private int _consecutiveChunkErrors;
    private bool _pausedOnError;
    private string? _lastRenderedAss;
    private (int OverlayId, int ResX, int ResY)? _lastRenderedSurface;
    private string? _secondaryWarning;

    private CancellationTokenSource? _sessionCts;
    private CancellationTokenSource? _activeChunkCts;
    private SemaphoreSlim? _wakeSignal;
    private Task? _workerTask;
    private int _disposed;

    /// <summary>
    /// Initializes a <see cref="LiveTranslationCoordinator"/> with decoupled extraction, Stage-1 Whisper,
    /// optional Stage-2 target translator, and overlay services.
    /// </summary>
    public LiveTranslationCoordinator(
        IAudioExtractor audioExtractor,
        IChineseSpeechTranslator translator,
        ISubtitleOverlayTarget overlayTarget,
        LiveTranslationOptions? options = null,
        bool ownsTranslator = false,
        ITextTranslator? textTranslator = null,
        bool ownsTextTranslator = false)
    {
        _audioExtractor = audioExtractor ?? throw new ArgumentNullException(nameof(audioExtractor));
        _translator = translator ?? throw new ArgumentNullException(nameof(translator));
        _overlayTarget = overlayTarget ?? throw new ArgumentNullException(nameof(overlayTarget));
        _options = ValidateOptions(options ?? LiveTranslationOptions.Default);
        _ownsTranslator = ownsTranslator;
        _textTranslator = textTranslator;
        _ownsTextTranslator = ownsTextTranslator;
    }

    /// <summary>
    /// Initializes a <see cref="LiveTranslationCoordinator"/> backed by burned-in subtitle OCR extraction
    /// reusing the same lookahead, Stage-2 translation, seek cache, and libmpv ASS overlay pipeline.
    /// </summary>
    public LiveTranslationCoordinator(
        IOcrChunkExtractor ocrExtractor,
        ISubtitleOverlayTarget overlayTarget,
        LiveTranslationOptions? options = null,
        bool ownsOcrExtractor = false,
        ITextTranslator? textTranslator = null,
        bool ownsTextTranslator = false)
    {
        _ocrExtractor = ocrExtractor ?? throw new ArgumentNullException(nameof(ocrExtractor));
        _overlayTarget = overlayTarget ?? throw new ArgumentNullException(nameof(overlayTarget));
        _options = ValidateOptions(options ?? LiveTranslationOptions.Default);
        _ownsOcrExtractor = ownsOcrExtractor;
        _textTranslator = textTranslator;
        _ownsTextTranslator = ownsTextTranslator;
    }

    /// <summary>Raised when a non-cancellation background translation error occurs.</summary>
    public event Action<Exception>? TranslationError;

    /// <summary>Raised when lookahead buffer bounds, chunk timings, or seek cache hits update.</summary>
    public event Action<LiveTranslationMetrics>? MetricsUpdated;

    /// <summary>Raised when buffered/cached translated cues change (partial segment, completed chunk, or stop).</summary>
    public event Action<IReadOnlyList<TranslatedCue>>? CuesUpdated;

    /// <summary>Raised when Stage-2 target translation switches into offline fallback or recovers.</summary>
    public event Action<string?>? SecondaryStatusChanged;

    /// <summary>Active native runtime reported by the underlying translator or OCR engine.</summary>
    public WhisperActiveRuntime ActiveRuntime =>
        _ocrExtractor?.ActiveRuntime ?? _translator?.ActiveRuntime ?? WhisperActiveRuntime.Unknown;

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

    /// <summary>Updates subtitle styling, playback speed scaling, or lookahead options at runtime.</summary>
    public void UpdateOptions(LiveTranslationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        LiveTranslationOptions validated = ValidateOptions(options);
        string? desiredAss;
        long overlaySequence;
        bool isRunning;
        bool needWake;
        SemaphoreSlim? wakeSignal;

        lock (_stateLock)
        {
            _options = validated;
            desiredAss = FindActiveAssOverlayLocked(_lastPosition);
            overlaySequence = ++_overlaySequence;
            isRunning = _workerTask is { IsCompleted: false } && _sessionCts is { IsCancellationRequested: false };
            TimeSpan effectiveLookahead = ComputeEffectiveLookaheadLocked();
            needWake = isRunning &&
                       !_pausedOnError &&
                       _bufferedEnd < _lastPosition + effectiveLookahead &&
                       (_mediaDuration is null || _nextChunkStart < _mediaDuration.Value);
            wakeSignal = _wakeSignal;
        }

        if (isRunning)
        {
            PushOverlayIfChanged(desiredAss, overlaySequence);
            if (needWake)
            {
                ReleaseSafely(wakeSignal);
            }
        }
    }

    /// <summary>Returns an immutable snapshot of currently retained translated cues across cached segments.</summary>
    public IReadOnlyList<TranslatedCue> GetBufferedCuesSnapshot()
    {
        lock (_stateLock)
        {
            return SnapshotCuesLocked();
        }
    }

    private IReadOnlyList<TranslatedCue> SnapshotCuesLocked()
    {
        if (_segments.Count == 0)
        {
            return [];
        }

        if (_segments.Count == 1)
        {
            return _segments[0].Cues.ToArray();
        }

        return _segments.SelectMany(static s => s.Cues).OrderBy(static c => c.Start).ToArray();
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
            _segments.Clear();
            _activeSegment = null;
            _bufferedStart = clampedStart;
            _bufferedEnd = clampedStart;
            _nextChunkStart = clampedStart;
            _lastPosition = initialPosition < TimeSpan.Zero ? TimeSpan.Zero : initialPosition;
            _lastChunkElapsedMs = null;
            _lastSeekWasCacheHit = false;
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
            _segments.Clear();
            _activeSegment = null;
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
        CuesUpdated?.Invoke([]);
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
        TimeSpan overlapEnd) =>
        MergeAndDeduplicateCues(
            existing,
            incoming,
            overlapStart,
            overlapEnd,
            sourceLanguage: TranslationLanguages.DefaultSourceCode,
            targetLanguage: TranslationLanguages.DefaultTargetCode,
            allowNativeSourceScript: false);

    /// <summary>
    /// Merges newly translated overlap chunk cues into existing cues with explicit source/target language cleaning rules.
    /// </summary>
    public static IReadOnlyList<TranslatedCue> MergeAndDeduplicateCues(
        IReadOnlyList<TranslatedCue> existing,
        IReadOnlyList<TranslatedCue> incoming,
        TimeSpan overlapStart,
        TimeSpan overlapEnd,
        string? sourceLanguage,
        string? targetLanguage,
        bool allowNativeSourceScript = false)
    {
        IReadOnlyList<TranslatedCue> Finish(IEnumerable<TranslatedCue> cues) =>
            CollapseNearDuplicateCues(
                SubtitleTextCleaner.FilterAndNormalizeCues(cues.ToArray(), sourceLanguage, targetLanguage, allowNativeSourceScript));

        if (existing.Count == 0)
        {
            return Finish(incoming);
        }

        if (incoming.Count == 0)
        {
            return Finish(existing);
        }

        if (overlapEnd <= overlapStart)
        {
            var combinedSimple = new List<TranslatedCue>(existing.Count + incoming.Count);
            combinedSimple.AddRange(existing);
            combinedSimple.AddRange(incoming);
            return Finish(combinedSimple);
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
                        TranslatedCue matchedLeft = leftOverlap[leftMid];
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

                return Finish(merged);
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

        bool isFirstKeptIncoming = true;
        foreach (TranslatedCue cue in incoming)
        {
            TimeSpan cueMid = cue.Start + TimeSpan.FromTicks(cue.Duration.Ticks / 2);
            if (cueMid > midpoint)
            {
                TranslatedCue toAdd = cue;
                if (isFirstKeptIncoming && merged.Count > 0)
                {
                    TranslatedCue tail = merged[^1];
                    if (tail.Start >= overlapStart - tolerance &&
                        toAdd.Start - tail.Start < TimeSpan.FromMilliseconds(600) &&
                        toAdd.End >= tail.End)
                    {
                        merged.RemoveAt(merged.Count - 1);
                        if (tail.Start < toAdd.Start)
                        {
                            toAdd = toAdd with { Start = tail.Start };
                        }
                    }

                    isFirstKeptIncoming = false;
                }

                merged.Add(toAdd);
            }
        }

        return Finish(merged);
    }

    private static IReadOnlyList<TranslatedCue> CollapseNearDuplicateCues(IReadOnlyList<TranslatedCue> cues)
    {
        var result = new List<TranslatedCue>();
        foreach (TranslatedCue cue in cues.OrderBy(static c => c.Start))
        {
            int match = -1;
            for (int i = result.Count - 1; i >= 0; i--)
            {
                TranslatedCue prior = result[i];
                if (cue.Start - prior.End > TimeSpan.FromSeconds(2.0)) break;
                if (TokenJaccard(prior.RawChineseText, cue.RawChineseText) >= 0.60 ||
                    TokenJaccard(prior.EnglishText, cue.EnglishText) >= 0.60)
                {
                    match = i;
                    break;
                }
            }

            if (match < 0)
            {
                result.Add(cue);
                continue;
            }

            TranslatedCue priorCue = result[match];
            bool useIncoming = CleanerCueScore(cue) > CleanerCueScore(priorCue);
            TranslatedCue winner = useIncoming ? cue : priorCue;
            result[match] = winner with
            {
                Start = priorCue.Start < cue.Start ? priorCue.Start : cue.Start,
                End = priorCue.End > cue.End ? priorCue.End : cue.End
            };
        }

        return result;
    }

    private static double TokenJaccard(string? first, string? second)
    {
        HashSet<string> a = Tokens(first);
        HashSet<string> b = Tokens(second);
        if (a.Count == 0 || b.Count == 0) return 0;
        return (double)a.Intersect(b, StringComparer.OrdinalIgnoreCase).Count() /
            a.Union(b, StringComparer.OrdinalIgnoreCase).Count();
    }

    private static HashSet<string> Tokens(string? text) =>
        (text ?? string.Empty).Normalize().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(static token => new string(token.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant())
            .Where(static token => token.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static double CleanerCueScore(TranslatedCue cue)
    {
        string text = string.IsNullOrWhiteSpace(cue.EnglishText) ? cue.RawChineseText ?? string.Empty : cue.EnglishText;
        int garbage = System.Text.RegularExpressions.Regex.Matches(text, "[bcdfghjklmnpqrstvwxyz]{4,}", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Count;
        return Tokens(text).Count + text.Count(char.IsLetter) * 0.01 - garbage * 0.5;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await StopAsync().ConfigureAwait(false);

        if (_ownsTranslator && _translator is not null)
        {
            await _translator.DisposeAsync().ConfigureAwait(false);
        }

        if (_ownsOcrExtractor && _ocrExtractor is not null)
        {
            await _ocrExtractor.DisposeAsync().ConfigureAwait(false);
        }

        if (_ownsTextTranslator && _textTranslator is not null)
        {
            await _textTranslator.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void HandlePositionUpdate(TimeSpan position, bool isExplicitSeek)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        TimeSpan normalizedPos = position < TimeSpan.Zero ? TimeSpan.Zero : position;
        TimeSpan effectivePosition = normalizedPos - _options.TimingOffset;
        if (effectivePosition < TimeSpan.Zero) effectivePosition = TimeSpan.Zero;
        bool needImmediateClear = false;
        bool needWake = false;
        string? desiredAss = null;
        long overlaySequence;
        CancellationTokenSource? chunkToCancel = null;
        SemaphoreSlim? wakeSignal = null;
        LiveTranslationMetrics? metricsToPublish = null;

        lock (_stateLock)
        {
            if (_sessionCts is null || _sessionCts.IsCancellationRequested)
            {
                return;
            }

            TimeSpan threshold = _options.SeekCancelThreshold;
            TimeSpan effectiveLookahead = ComputeEffectiveLookaheadLocked();
            bool outsideBuffered = effectivePosition < _bufferedStart - threshold ||
                                   effectivePosition > _bufferedEnd + threshold;
            bool jumped = isExplicitSeek ||
                          Math.Abs((effectivePosition - _lastPosition).TotalSeconds) > threshold.TotalSeconds;

            if (outsideBuffered && jumped)
            {
                CoveredSegment? cachedSegment = FindCoveringSegmentLocked(effectivePosition);
                if (cachedSegment is not null)
                {
                    _activeSegment = cachedSegment;
                    _bufferedStart = cachedSegment.Start;
                    _bufferedEnd = cachedSegment.End;
                    _nextChunkStart = ComputeResumeChunkStartLocked(cachedSegment.Start, cachedSegment.End);
                    _generation++;
                    _consecutiveChunkErrors = 0;
                    _pausedOnError = false;
                    _lastSeekWasCacheHit = true;
                    chunkToCancel = _activeChunkCts;
                    _activeChunkCts = null;

                    desiredAss = FindActiveAssOverlayLocked(effectivePosition);
                    overlaySequence = ++_overlaySequence;
                    needWake = _bufferedEnd < effectivePosition + effectiveLookahead &&
                               (_mediaDuration is null || _nextChunkStart < _mediaDuration.Value);
                    metricsToPublish = SnapshotMetricsLocked();
                }
                else
                {
                    TimeSpan resetCursor = effectivePosition > _options.SeekPreRoll
                        ? effectivePosition - _options.SeekPreRoll
                        : TimeSpan.Zero;

                    _activeSegment = null;
                    _generation++;
                    _consecutiveChunkErrors = 0;
                    _pausedOnError = false;
                    _lastSeekWasCacheHit = false;
                    _bufferedStart = resetCursor;
                    _bufferedEnd = resetCursor;
                    _nextChunkStart = resetCursor;
                    chunkToCancel = _activeChunkCts;
                    _activeChunkCts = null;

                    overlaySequence = ++_overlaySequence;
                    needImmediateClear = true;
                    needWake = true;
                    metricsToPublish = SnapshotMetricsLocked();
                }
            }
            else
            {
                bool needsMoreBuffer = !_pausedOnError &&
                                       _bufferedEnd < effectivePosition + effectiveLookahead &&
                                       (_mediaDuration is null || _nextChunkStart < _mediaDuration.Value);
                if (needsMoreBuffer)
                {
                    needWake = true;
                }

                desiredAss = FindActiveAssOverlayLocked(effectivePosition);
                overlaySequence = ++_overlaySequence;
            }

            _lastPosition = effectivePosition;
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

        if (metricsToPublish is not null)
        {
            MetricsUpdated?.Invoke(metricsToPublish);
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
            bool isFinalChunk;
            int? audioStreamIndex;
            bool speechFilter;
            bool enhancedVoiceFilter;
            string sourceLanguage;
            string targetLanguage;
            bool stage1IsNative;
            string? glossaryPrompt;
            long generation;
            CancellationTokenSource? chunkCts = null;
            bool shouldWait = false;

            lock (_stateLock)
            {
                if (sessionCt.IsCancellationRequested)
                {
                    break;
                }

                TimeSpan effectiveLookahead = ComputeEffectiveLookaheadLocked();
                bool reachedEof = _mediaDuration is { } dur && _nextChunkStart >= dur;
                bool bufferSatisfied = _bufferedEnd >= _lastPosition + effectiveLookahead;

                if (_pausedOnError || reachedEof || bufferSatisfied)
                {
                    shouldWait = true;
                    mediaPath = string.Empty;
                    chunkStart = TimeSpan.Zero;
                    chunkDuration = TimeSpan.Zero;
                    isFinalChunk = false;
                    audioStreamIndex = null;
                    speechFilter = false;
                    enhancedVoiceFilter = false;
                    sourceLanguage = TranslationLanguages.DefaultSourceCode;
                    targetLanguage = TranslationLanguages.DefaultTargetCode;
                    stage1IsNative = false;
                    glossaryPrompt = null;
                    generation = _generation;
                }
                else
                {
                    mediaPath = _mediaPath;
                    chunkStart = _nextChunkStart;
                    bool isInitialChunk = _bufferedEnd <= _bufferedStart;
                    chunkDuration = isInitialChunk &&
                                    _options.InitialChunkDuration is { } initDur &&
                                    initDur < _options.ChunkDuration
                        ? initDur
                        : _options.ChunkDuration;
                    isFinalChunk = false;
                    if (_mediaDuration is { } totalDur)
                    {
                        TimeSpan remaining = totalDur - chunkStart;
                        if (remaining < chunkDuration)
                        {
                            chunkDuration = remaining;
                        }

                        isFinalChunk = chunkStart + chunkDuration >= totalDur;
                    }

                    audioStreamIndex = _options.AudioStreamIndex;
                    speechFilter = _options.SpeechFilter;
                    enhancedVoiceFilter = _options.EnhancedVoiceFilter;
                    sourceLanguage = TranslationLanguages.NormalizeSourceLanguage(_options.SourceLanguage);
                    targetLanguage = TranslationLanguages.NormalizeTargetLanguage(_options.TargetLanguage);
                    stage1IsNative = _options.Stage1IsNativeTranscript;
                    glossaryPrompt = _options.GlossaryPrompt;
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
                var sw = System.Diagnostics.Stopwatch.StartNew();
                CancellationToken chunkToken = chunkCts!.Token;

                TimeSpan preChunkBufferedEnd;
                List<TranslatedCue> baseCuesSnapshot;
                lock (_stateLock)
                {
                    preChunkBufferedEnd = _bufferedEnd > chunkStart ? _bufferedEnd : chunkStart;
                    baseCuesSnapshot = _activeSegment is not null ? [.. _activeSegment.Cues] : [];
                }

                var chunkPartialAccumulated = new List<TranslatedCue>();
                bool lastStage2Fallback = false;

                async Task OnPartialSegmentAsync(IReadOnlyList<TranslatedCue> partialCues)
                {
                    if (partialCues.Count == 0 || sessionCt.IsCancellationRequested || chunkToken.IsCancellationRequested)
                    {
                        return;
                    }

                    List<string> contextLines = CollectRecentContextLines(baseCuesSnapshot, chunkPartialAccumulated, maxLines: 8);
                    (IReadOnlyList<TranslatedCue> translatedPartial, bool fallbackUsed) =
                        await TranslateCuesIfNeededAsync(
                            partialCues,
                            contextLines,
                            sourceLanguage,
                            targetLanguage,
                            stage1IsNative,
                            glossaryPrompt,
                            chunkToken).ConfigureAwait(false);

                    if (translatedPartial.Count == 0 || sessionCt.IsCancellationRequested || chunkToken.IsCancellationRequested)
                    {
                        return;
                    }

                    lastStage2Fallback = fallbackUsed;
                    chunkPartialAccumulated.AddRange(translatedPartial);

                    string? partialAss = null;
                    long partialSeq = 0;
                    bool applyPartial = false;
                    IReadOnlyList<TranslatedCue>? partialCuesSnapshot = null;

                    lock (_stateLock)
                    {
                        if (!sessionCt.IsCancellationRequested &&
                            !chunkToken.IsCancellationRequested &&
                            generation == _generation)
                        {
                            TimeSpan maxCueEnd = translatedPartial.Max(static c => c.End);
                            CoveredSegment segment = EnsureActiveSegmentLocked(chunkStart, maxCueEnd > chunkStart ? maxCueEnd : chunkStart);
                            segment.Cues = MergeAndDeduplicateCues(
                                baseCuesSnapshot,
                                chunkPartialAccumulated,
                                chunkStart,
                                preChunkBufferedEnd,
                                sourceLanguage,
                                targetLanguage,
                                allowNativeSourceScript: stage1IsNative && fallbackUsed).ToList();

                            if (maxCueEnd > segment.End)
                            {
                                segment.End = maxCueEnd;
                            }

                            _bufferedStart = segment.Start;
                            if (segment.End > _bufferedEnd)
                            {
                                _bufferedEnd = segment.End;
                            }

                            PruneSegmentsIfNeededLocked();
                            partialAss = FindActiveAssOverlayLocked(_lastPosition);
                            partialSeq = ++_overlaySequence;
                            applyPartial = true;
                            if (CuesUpdated is not null)
                            {
                                partialCuesSnapshot = SnapshotCuesLocked();
                            }
                        }
                    }

                    if (applyPartial)
                    {
                        PushOverlayIfChanged(partialAss, partialSeq);
                    }

                    if (partialCuesSnapshot is not null)
                    {
                        CuesUpdated?.Invoke(partialCuesSnapshot);
                    }
                }

                IReadOnlyList<TranslatedCue> rawChunkCues;
                if (_ocrExtractor is not null)
                {
                    OcrChunkExtractionResult ocrResult = await _ocrExtractor
                        .ExtractCuesFromChunkAsync(mediaPath, chunkStart, chunkDuration, isFinalChunk, chunkToken)
                        .ConfigureAwait(false);

                    if (ocrResult.HitEndOfMedia)
                    {
                        if (MarkUnknownDurationEof(chunkCts, sessionCt, chunkToken, generation, chunkStart))
                        {
                            await Task.Delay(250, sessionCt).ConfigureAwait(false);
                        }
                        continue;
                    }

                    rawChunkCues = ocrResult.Cues;
                }
                else
                {
                    float[] pcm = enhancedVoiceFilter
                        ? await _audioExtractor!
                            .ExtractPcm16kMonoAsync(mediaPath, chunkStart, chunkDuration, audioStreamIndex, speechFilter, enhancedVoiceFilter, chunkToken)
                            .ConfigureAwait(false)
                        : audioStreamIndex.HasValue || speechFilter
                            ? await _audioExtractor!
                                .ExtractPcm16kMonoAsync(mediaPath, chunkStart, chunkDuration, audioStreamIndex, speechFilter, chunkToken)
                                .ConfigureAwait(false)
                            : await _audioExtractor!
                                .ExtractPcm16kMonoAsync(mediaPath, chunkStart, chunkDuration, chunkToken)
                                .ConfigureAwait(false);

                    if (pcm.Length == 0)
                    {
                        if (MarkUnknownDurationEof(chunkCts, sessionCt, chunkToken, generation, chunkStart))
                        {
                            await Task.Delay(250, sessionCt).ConfigureAwait(false);
                        }
                        continue;
                    }

                    rawChunkCues = _translator is IStreamingChineseSpeechTranslator streaming
                        ? await streaming.TranslateChunkStreamingAsync(pcm, chunkStart, OnPartialSegmentAsync, isFinalChunk, chunkToken).ConfigureAwait(false)
                        : await _translator!.TranslateChunkAsync(pcm, chunkStart, chunkToken).ConfigureAwait(false);
                }

                List<string> chunkContextLines = CollectRecentContextLines(baseCuesSnapshot, [], maxLines: 8);
                IReadOnlyList<TranslatedCue> finalStage1Cues = ReuseStreamingStage2Cues(rawChunkCues, chunkPartialAccumulated);
                bool reusedStreamingStage2 = finalStage1Cues.Count == rawChunkCues.Count && rawChunkCues.Count > 0;
                (IReadOnlyList<TranslatedCue> chunkCues, bool finalFallbackUsed) = reusedStreamingStage2
                    ? (finalStage1Cues, lastStage2Fallback)
                    : await TranslateCuesIfNeededAsync(
                        rawChunkCues,
                        chunkContextLines,
                        sourceLanguage,
                        targetLanguage,
                        stage1IsNative,
                        glossaryPrompt,
                        chunkToken).ConfigureAwait(false);
                bool allowNativeChunkFallback = stage1IsNative && (finalFallbackUsed || lastStage2Fallback);
                sw.Stop();

                string? desiredAss = null;
                long overlaySequence = 0;
                bool applyOverlay = false;
                LiveTranslationMetrics? metricsToPublish = null;
                IReadOnlyList<TranslatedCue>? finalCuesSnapshot = null;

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
                        _lastChunkElapsedMs = sw.Elapsed.TotalMilliseconds;

                        TimeSpan chunkEnd = chunkStart + chunkDuration;
                        TimeSpan overlapStart = chunkStart;
                        TimeSpan overlapEnd = preChunkBufferedEnd;

                        CoveredSegment segment = EnsureActiveSegmentLocked(chunkStart, chunkEnd);
                        segment.Cues = MergeAndDeduplicateCues(
                            baseCuesSnapshot,
                            chunkCues,
                            overlapStart,
                            overlapEnd,
                            sourceLanguage,
                            targetLanguage,
                            allowNativeSourceScript: allowNativeChunkFallback).ToList();
                        if (chunkEnd > segment.End)
                        {
                            segment.End = chunkEnd;
                        }

                        CoalesceOverlappingSegmentsLocked(segment);

                        _bufferedStart = segment.Start;
                        _bufferedEnd = segment.End;

                        if (_mediaDuration is { } dur && segment.End >= dur)
                        {
                            _nextChunkStart = dur;
                        }
                        else if (segment.End > chunkEnd + TimeSpan.FromMilliseconds(500))
                        {
                            // Coalesced with a future cached segment: continue from end of cached span minus overlap.
                            _nextChunkStart = ComputeResumeChunkStartLocked(segment.Start, segment.End);
                        }
                        else
                        {
                            TimeSpan stride = chunkDuration > _options.ChunkOverlap
                                ? chunkDuration - _options.ChunkOverlap
                                : chunkDuration;
                            _nextChunkStart = chunkStart + stride;
                        }

                        PruneSegmentsIfNeededLocked();
                        desiredAss = FindActiveAssOverlayLocked(_lastPosition);
                        overlaySequence = ++_overlaySequence;
                        applyOverlay = true;
                        metricsToPublish = SnapshotMetricsLocked();
                        if (CuesUpdated is not null)
                        {
                            finalCuesSnapshot = SnapshotCuesLocked();
                        }
                    }
                }

                if (applyOverlay)
                {
                    PushOverlayIfChanged(desiredAss, overlaySequence);
                }

                if (metricsToPublish is not null)
                {
                    MetricsUpdated?.Invoke(metricsToPublish);
                }

                if (finalCuesSnapshot is not null)
                {
                    CuesUpdated?.Invoke(finalCuesSnapshot);
                }
            }
            catch (OperationCanceledException) when (!sessionCt.IsCancellationRequested && chunkCts?.IsCancellationRequested == true)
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

    private bool MarkUnknownDurationEof(
        CancellationTokenSource? chunkCts,
        CancellationToken sessionCt,
        CancellationToken chunkToken,
        long generation,
        TimeSpan chunkStart)
    {
        bool needsBackoff = false;
        lock (_stateLock)
        {
            if (ReferenceEquals(_activeChunkCts, chunkCts))
            {
                _activeChunkCts = null;
            }

            if (!sessionCt.IsCancellationRequested &&
                !chunkToken.IsCancellationRequested &&
                generation == _generation &&
                chunkStart == TimeSpan.Zero)
            {
                _consecutiveChunkErrors++;
                _pausedOnError = _consecutiveChunkErrors >= MaxConsecutiveChunkErrors;
                needsBackoff = true;
            }
            else if (!sessionCt.IsCancellationRequested &&
                     !chunkToken.IsCancellationRequested &&
                     generation == _generation &&
                     chunkStart > TimeSpan.Zero)
            {
                TimeSpan eof = _mediaDuration ?? chunkStart;
                _mediaDuration ??= chunkStart;
                _nextChunkStart = eof;
                _bufferedEnd = eof > _bufferedEnd ? eof : _bufferedEnd;
                if (_activeSegment is not null && chunkStart > _activeSegment.End)
                {
                    _activeSegment.End = chunkStart;
                }
            }
        }

        if (needsBackoff)
        {
            TranslationError?.Invoke(new InvalidOperationException("Audio extraction reached EOF before producing audio."));
        }

        return needsBackoff;
    }

    private TimeSpan ComputeEffectiveLookaheadLocked()
    {
        double speedScale = double.IsFinite(_options.PlaybackSpeed)
            ? Math.Clamp(_options.PlaybackSpeed, 1.0, 2.5)
            : 1.0;
        double scaledSeconds = Math.Clamp(_options.LookaheadBuffer.TotalSeconds * speedScale, 5.0, 90.0);
        return TimeSpan.FromSeconds(scaledSeconds);
    }

    private CoveredSegment? FindCoveringSegmentLocked(TimeSpan position)
    {
        foreach (CoveredSegment seg in _segments)
        {
            if (position >= seg.Start && position < seg.End && seg.End > seg.Start)
            {
                return seg;
            }
        }

        return null;
    }

    private TimeSpan ComputeResumeChunkStartLocked(TimeSpan segmentStart, TimeSpan segmentEnd)
    {
        if (_mediaDuration is { } dur && segmentEnd >= dur)
        {
            return dur;
        }

        TimeSpan overlap = _options.ChunkOverlap;
        return segmentEnd - segmentStart > overlap ? segmentEnd - overlap : segmentStart;
    }

    private CoveredSegment EnsureActiveSegmentLocked(TimeSpan defaultStart, TimeSpan defaultEnd)
    {
        if (_activeSegment is not null)
        {
            return _activeSegment;
        }

        TimeSpan start = _bufferedStart < defaultStart ? _bufferedStart : defaultStart;
        TimeSpan end = defaultEnd > start ? defaultEnd : start;
        var created = new CoveredSegment(start, end, []);

        int insertIndex = 0;
        while (insertIndex < _segments.Count && _segments[insertIndex].Start < start)
        {
            insertIndex++;
        }

        _segments.Insert(insertIndex, created);
        _activeSegment = created;
        return created;
    }

    private void CoalesceOverlappingSegmentsLocked(CoveredSegment active)
    {
        int activeIndex = _segments.IndexOf(active);
        if (activeIndex < 0)
        {
            return;
        }

        TimeSpan seamTolerance = TimeSpan.FromMilliseconds(500);
        while (activeIndex > 0)
        {
            CoveredSegment previous = _segments[activeIndex - 1];
            if (previous.End + seamTolerance < active.Start)
            {
                break;
            }

            TimeSpan overlapStart = active.Start > seamTolerance ? active.Start - seamTolerance : TimeSpan.Zero;
            TimeSpan overlapEnd = previous.End + seamTolerance;
            bool allowNativeFallback = _options.Stage1IsNativeTranscript && !string.IsNullOrEmpty(_secondaryWarning);
            previous.Cues = MergeAndDeduplicateCues(previous.Cues, active.Cues, overlapStart, overlapEnd,
                _options.SourceLanguage, _options.TargetLanguage, allowNativeFallback).ToList();
            previous.End = previous.End > active.End ? previous.End : active.End;
            _segments.RemoveAt(activeIndex);
            active = previous;
            activeIndex--;
        }

        while (activeIndex + 1 < _segments.Count)
        {
            CoveredSegment next = _segments[activeIndex + 1];
            if (active.End + seamTolerance < next.Start)
            {
                break;
            }

            TimeSpan overlapStart = next.Start > seamTolerance ? next.Start - seamTolerance : TimeSpan.Zero;
            TimeSpan overlapEnd = active.End + seamTolerance;
            bool allowNativeFallback = _options.Stage1IsNativeTranscript && !string.IsNullOrEmpty(_secondaryWarning);
            active.Cues = MergeAndDeduplicateCues(
                active.Cues,
                next.Cues,
                overlapStart,
                overlapEnd,
                _options.SourceLanguage,
                _options.TargetLanguage,
                allowNativeFallback).ToList();
            if (next.End > active.End)
            {
                active.End = next.End;
            }

            _segments.RemoveAt(activeIndex + 1);
        }
    }

    private void PruneSegmentsIfNeededLocked()
    {
        if (_segments.Count <= MaxRetainedSegments && CountTotalCuesLocked() <= MaxRetainedCues)
        {
            return;
        }

        while ((_segments.Count > MaxRetainedSegments || CountTotalCuesLocked() > MaxRetainedCues) && _segments.Count > 1)
        {
            int farthestIdx = -1;
            double farthestDistance = -1.0;

            for (int i = 0; i < _segments.Count; i++)
            {
                CoveredSegment seg = _segments[i];
                if (ReferenceEquals(seg, _activeSegment))
                {
                    continue;
                }

                TimeSpan mid = seg.Start + TimeSpan.FromTicks((seg.End - seg.Start).Ticks / 2);
                double dist = Math.Abs((mid - _lastPosition).TotalSeconds);
                if (dist > farthestDistance)
                {
                    farthestDistance = dist;
                    farthestIdx = i;
                }
            }

            if (farthestIdx < 0)
            {
                break;
            }

            _segments.RemoveAt(farthestIdx);
        }

        if (CountTotalCuesLocked() > MaxRetainedCues && _activeSegment is not null)
        {
            int remove = CountTotalCuesLocked() - MaxRetainedCues;
            if (remove > 0)
            {
                _activeSegment.Cues.RemoveRange(0, Math.Min(remove, _activeSegment.Cues.Count));
            }
        }
    }

    private int CountTotalCuesLocked()
    {
        int total = 0;
        foreach (CoveredSegment seg in _segments)
        {
            total += seg.Cues.Count;
        }

        return total;
    }

    private LiveTranslationMetrics SnapshotMetricsLocked() =>
        new(_bufferedStart, _bufferedEnd, _lastChunkElapsedMs, _segments.Count, _lastSeekWasCacheHit);

    private string? FindActiveAssOverlayLocked(TimeSpan position)
    {
        TimeSpan effectivePosition = position < TimeSpan.Zero ? TimeSpan.Zero : position;

        if (_activeSegment is not null &&
            TryFormatSegmentCueLocked(_activeSegment, effectivePosition, out string? activeAss))
        {
            return activeAss;
        }

        foreach (CoveredSegment seg in _segments)
        {
            if (ReferenceEquals(seg, _activeSegment) || effectivePosition < seg.Start || effectivePosition >= seg.End)
            {
                continue;
            }

            if (TryFormatSegmentCueLocked(seg, effectivePosition, out string? cachedAss))
            {
                return cachedAss;
            }
        }

        return null;
    }

    private bool TryFormatSegmentCueLocked(CoveredSegment segment, TimeSpan position, out string? assOverlay)
    {
        var active = segment.Cues.Where(c => position >= c.Start && position < c.End).Take(2).ToArray();
        if (active.Length == 0)
        {
            assOverlay = null;
            return false;
        }

        var lines = new List<string>(active.Length);
        foreach (TranslatedCue cue in active)
        {
            string formatted = SubtitleTextCleaner.FormatAssDialogueEvent(
                    cue, _options.FontSize, _options.SubColor, _options.MaxCharsPerLine,
                    _options.SubFontName, _options.SubPositionTop, _options.SubBackgroundBox,
                    _options.SubMarginVertical, _options.OverlayResX, _options.OverlayResY,
                    _options.SubVerticalPositionPercent);
            if (_options.ShowBilingualOverlay && !string.IsNullOrWhiteSpace(cue.RawChineseText))
            {
                formatted += @"\N{\fs" + Math.Max(12, _options.FontSize - 10).ToString(System.Globalization.CultureInfo.InvariantCulture) + @"\1c&H00A0A0A0&}" + SubtitleTextCleaner.EscapeAssText(cue.RawChineseText);
            }
            if (formatted.Length > 0) lines.Add(formatted);
        }

        assOverlay = lines.Count > 0 ? string.Join(@"\N", lines) : null;
        return assOverlay is not null;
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
            var surface = (_options.OverlayId, _options.OverlayResX, _options.OverlayResY);
            if (string.Equals(desiredAss, _lastRenderedAss, StringComparison.Ordinal) && surface == _lastRenderedSurface)
            {
                return;
            }

            _lastRenderedAss = desiredAss;
            _lastRenderedSurface = surface;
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
            _lastRenderedSurface = null;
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

            double score = sliceLen > 0 ? (double)matches / sliceLen + epsilon : 0.0;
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

        if (ComputeTextSimilarity(left.EnglishText, right.EnglishText) >= 0.65)
        {
            return true;
        }

        string a = SubtitleTextCleaner.NormalizeComparisonKey(left.EnglishText);
        string b = SubtitleTextCleaner.NormalizeComparisonKey(right.EnglishText);
        return IsMultiWordPrefixMatch(a, b);
    }

    private static bool IsMultiWordPrefixMatch(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0)
        {
            return false;
        }

        (string shorter, string longer) = a.Length <= b.Length ? (a, b) : (b, a);
        int spaceCount = 0;
        foreach (char ch in shorter)
        {
            if (ch == ' ')
            {
                spaceCount++;
            }
        }

        if (spaceCount == 0 && shorter.Length >= 3 && longer.StartsWith(shorter, StringComparison.Ordinal))
        {
            return true;
        }

        if (spaceCount < 1 || !longer.StartsWith(shorter, StringComparison.Ordinal))
        {
            return false;
        }

        return longer.Length == shorter.Length || longer[shorter.Length] == ' ';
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

    private static List<string> CollectRecentContextLines(
        IReadOnlyList<TranslatedCue> baseCues,
        IReadOnlyList<TranslatedCue> partialCues,
        int maxLines)
    {
        var context = new List<string>(maxLines);
        int total = baseCues.Count + partialCues.Count;
        int start = Math.Max(0, total - maxLines);
        for (int i = start; i < total; i++)
        {
            TranslatedCue cue = i < baseCues.Count
                ? baseCues[i]
                : partialCues[i - baseCues.Count];
            if (!string.IsNullOrWhiteSpace(cue.EnglishText))
            {
                string translated = cue.EnglishText.Trim();
                if (!string.IsNullOrWhiteSpace(cue.RawChineseText) &&
                    !string.Equals(cue.RawChineseText.Trim(), translated, StringComparison.Ordinal))
                {
                    context.Add($"{cue.RawChineseText.Trim()} -> {translated}");
                }
                else
                {
                    context.Add(translated);
                }
            }
        }

        return context;
    }

    private async Task<(IReadOnlyList<TranslatedCue> Cues, bool FallbackUsed)> TranslateCuesIfNeededAsync(
        IReadOnlyList<TranslatedCue> cues,
        IReadOnlyList<string> contextLines,
        string sourceLanguage,
        string targetLanguage,
        bool stage1IsNative,
        string? glossaryPrompt,
        CancellationToken ct)
    {
        if (cues.Count == 0 ||
            _textTranslator is null ||
            (!stage1IsNative && TranslationLanguages.IsEnglishTarget(targetLanguage)))
        {
            return (cues, false);
        }

        // Preserve Stage-1 native or English pivot line in RawChineseText while overwriting display text with Stage-2 output.
        string effectiveSource = stage1IsNative
            ? (string.Equals(sourceLanguage, "auto", StringComparison.OrdinalIgnoreCase) &&
               _translator is WhisperChineseTranslator { LastDetectedLanguage: { Length: > 0 } detected }
                ? detected
                : sourceLanguage)
            : TranslationLanguages.DefaultTargetCode;

        if (string.Equals(effectiveSource, targetLanguage, StringComparison.OrdinalIgnoreCase))
        {
            return (cues, false);
        }

        var rawLines = new string[cues.Count];
        for (int i = 0; i < cues.Count; i++)
        {
            rawLines[i] = cues[i].EnglishText;
        }

        try
        {
            IReadOnlyList<string> translated = await _textTranslator.TranslateBatchAsync(
                rawLines,
                effectiveSource,
                targetLanguage,
                contextLines,
                glossaryPrompt,
                ct).ConfigureAwait(false);

            var updated = new List<TranslatedCue>(cues.Count);
            for (int i = 0; i < cues.Count; i++)
            {
                string originalStage1 = cues[i].RawChineseText ?? cues[i].EnglishText;
                string translatedLine = i < translated.Count && !string.IsNullOrWhiteSpace(translated[i])
                    ? translated[i].Trim()
                    : cues[i].EnglishText;
                updated.Add(cues[i] with { EnglishText = translatedLine, RawChineseText = originalStage1 });
            }

            IReadOnlyList<TranslatedCue> normalized = SubtitleTextCleaner.FilterAndNormalizeCues(
                updated,
                effectiveSource,
                targetLanguage,
                allowNativeSourceScript: false);

            string? fallbackWarning = (_textTranslator as SmartResilientTextTranslator)?.FallbackWarning;
            UpdateSecondaryWarning(fallbackWarning);
            return (normalized, false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            UpdateSecondaryWarning($"Stage-2 offline ({ex.Message})");
            return (cues, true);
        }
    }

    private static IReadOnlyList<TranslatedCue> ReuseStreamingStage2Cues(
        IReadOnlyList<TranslatedCue> rawCues,
        IReadOnlyList<TranslatedCue> translatedCues)
    {
        if (rawCues.Count == 0 || translatedCues.Count == 0)
        {
            return [];
        }

        var result = new List<TranslatedCue>(rawCues.Count);
        foreach (TranslatedCue raw in rawCues)
        {
            TranslatedCue? match = translatedCues.FirstOrDefault(c =>
                Math.Abs((c.Start - raw.Start).TotalMilliseconds) < 350 &&
                string.Equals(c.RawChineseText ?? string.Empty, raw.EnglishText, StringComparison.Ordinal));
            if (match is null)
            {
                match = translatedCues.FirstOrDefault(c =>
                    Math.Abs((c.Start - raw.Start).TotalMilliseconds) < 350 &&
                    string.Equals(c.RawChineseText ?? string.Empty, raw.RawChineseText ?? string.Empty, StringComparison.Ordinal));
            }

            if (match is null)
            {
                return [];
            }

            result.Add(match with { Start = raw.Start, End = raw.End });
        }

        return result;
    }

    private void UpdateSecondaryWarning(string? warning)
    {
        string? prev = Interlocked.Exchange(ref _secondaryWarning, warning);
        if (!string.Equals(prev, warning, StringComparison.Ordinal))
        {
            SecondaryStatusChanged?.Invoke(warning);
        }
    }

    private static LiveTranslationOptions ValidateOptions(LiveTranslationOptions options)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(options.OverlayId);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.ChunkDuration, TimeSpan.Zero);
        if (options.InitialChunkDuration is { } initDur)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(initDur, TimeSpan.Zero);
        }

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
        ArgumentOutOfRangeException.ThrowIfNegative(options.SubMarginVertical);
        if (options.SubVerticalPositionPercent is < 0 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(options.SubVerticalPositionPercent), "Subtitle vertical position must be 0..100.");
        }
        if (!double.IsFinite(options.PlaybackSpeed) || options.PlaybackSpeed <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "PlaybackSpeed must be positive and finite.");
        }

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
