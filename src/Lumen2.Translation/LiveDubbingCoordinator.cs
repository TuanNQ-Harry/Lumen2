using System.Diagnostics;
using Lumen2.Core.Models;

namespace Lumen2.Translation;

/// <summary>Runtime settings for live translated dubbing.</summary>
public sealed record LiveDubbingSettings(
    string TargetLanguage = "vi",
    string? VoiceId = null,
    double DuckLevel = 0.15,
    double DubVolumePercent = 100.0,
    double MaxDubSpeed = 1.35,
    double LookaheadSeconds = 18.0,
    double BaseRate = 1.0,
    double PlaybackSpeed = 1.0,
    int MaxConcurrentSyntheses = 2,
    int DuckRampMs = 200,
    string? ReferenceAudioPath = null,
    int DuckHoldMs = 350,
    double DuckPreRollSeconds = 0.15,
    string? MediaCacheNamespace = null,
    double SourceAttenuationDb = 0.0);

/// <summary>Point-in-time diagnostics for a live dubbing coordinator.</summary>
public readonly record struct DubbingDiagnosticsSnapshot(string State, string BackendName, int PendingSynthesisCount, int ReadyCueCount, int PlayedCueCount, int ErrorCount, long CacheHits, long CacheMisses, bool IsCircuitOpen, string? LastError);

/// <summary>Coordinates cached TTS synthesis, timed clip playback, and smooth source-audio ducking.</summary>
public sealed class LiveDubbingCoordinator : IAsyncDisposable
{
    private sealed class CueState
    {
        public required TranslatedCue Cue { get; set; }
        public required string Key { get; init; }
        public required string CacheKey { get; init; }
        public DubbedClip? Clip { get; set; }
        public Task? SynthesisTask { get; set; }
        public bool Failed { get; set; }
    }

    private readonly IDubbingTtsProvider _provider;
    private readonly DubbingClipCache _cache;
    private readonly IDubAudioPlayer _audioPlayer;
    private readonly IDuckingVolumeTarget _duckTarget;
    private readonly Func<double> _clockSeconds;
    private readonly object _gate = new();
    private readonly List<CueState> _cues = [];
    private readonly HashSet<string> _playedCueKeys = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly SemaphoreSlim _synthesisSlots;
    private readonly Timer _rampTimer;
    private LiveDubbingSettings _settings = new();
    private CancellationTokenSource _synthesisCts = new();
    private double _positionSeconds;
    private string? _activeKey;
    private bool _paused;
    private bool _stopped = true;
    private double _rampStart;
    private double _rampTarget;
    private double _rampStartedSeconds;
    private double _rampDurationMs;
    private bool _rampActive;
    private int _rampUpdatesInFlight;
    private int _disposed;
    private int _pendingSynthesis;
    private int _errorCount;
    private string? _lastError;
    private string _diagnosticState = "Idle";

    /// <summary>Creates a live dubbing coordinator.</summary>
    public LiveDubbingCoordinator(
        IDubbingTtsProvider provider,
        DubbingClipCache cache,
        IDubAudioPlayer audioPlayer,
        IDuckingVolumeTarget duckTarget,
        Func<double>? clockSeconds = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _audioPlayer = audioPlayer ?? throw new ArgumentNullException(nameof(audioPlayer));
        _duckTarget = duckTarget ?? throw new ArgumentNullException(nameof(duckTarget));
        _clockSeconds = clockSeconds ?? (() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
        bool isLocalHeavy = new[] { "VoxCpm2Local", "VieNeuLocal", "ChatterboxLocal" }
            .Contains(provider.BackendName, StringComparer.OrdinalIgnoreCase);
        int slots = isLocalHeavy ? 1 : 2;
        _synthesisSlots = new SemaphoreSlim(slots, slots);
        _rampTimer = new Timer(_ => UpdateRamp(), null, Timeout.Infinite, Timeout.Infinite);
        _audioPlayer.ClipFinished += OnClipFinished;
    }

    /// <summary>Gets the number of synthesis operations currently in flight.</summary>
    public int PendingSynthesisCount => Volatile.Read(ref _pendingSynthesis);

    /// <summary>Gets whether a dubbing clip is currently active.</summary>
    public bool IsActive { get { lock (_gate) return _activeKey is not null; } }

    /// <summary>Raised for non-fatal synthesis or scheduling diagnostics.</summary>
    public event Action<string>? DiagnosticMessage;

    /// <summary>Raised when meaningful coordinator diagnostics change.</summary>
    public event Action<DubbingDiagnosticsSnapshot>? DiagnosticsChanged;

    /// <summary>Gets the current coordinator diagnostics.</summary>
    public DubbingDiagnosticsSnapshot GetDiagnosticsSnapshot()
    {
        lock (_gate) return BuildDiagnosticsSnapshot(_diagnosticState);
    }

    /// <summary>Updates settings used for subsequent synthesis and playback.</summary>
    public void UpdateSettings(LiveDubbingSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_gate) _settings = settings;
        PublishDiagnostics("Idle");
        if (_activeKey is not null)
        {
            _audioPlayer.SetVolume(Math.Clamp(settings.DubVolumePercent, 0.0, 150.0));
        }
    }

    /// <summary>Stores an ordered cue snapshot and schedules its lookahead window.</summary>
    public void UpdateCues(IReadOnlyList<TranslatedCue> cues)
    {
        ArgumentNullException.ThrowIfNull(cues);
        lock (_gate)
        {
            var old = _cues.GroupBy(s => s.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var next = new List<CueState>(cues.Count);
            foreach (TranslatedCue cue in cues.OrderBy(c => c.Start))
            {
                if (ShouldSkipUntranslatedCue(cue, _settings.TargetLanguage)) continue;
                CueState state = CreateState(cue);
                if (old.TryGetValue(state.Key, out CueState? existing))
                {
                    existing.Cue = cue;
                    next.Add(existing);
                }
                else
                {
                    next.Add(state);
                }
            }
            _cues.Clear();
            _cues.AddRange(next);
            _stopped = false;
        }

        PublishDiagnostics("Buffering");

        QueueLookahead(_positionSeconds);
    }

    /// <summary>Pre-synthesizes buffered cues in a bounded media window, reusing cached clips when available.</summary>
    public async Task<(int Synthesized, int Reused, int Skipped)> PreDubWindowAsync(
        double startSeconds,
        double? durationSeconds = null,
        IProgress<(int Done, int Total, string Status)>? progress = null,
        CancellationToken ct = default)
    {
        if (!double.IsFinite(startSeconds)) throw new ArgumentOutOfRangeException(nameof(startSeconds));
        if (durationSeconds is < 0) throw new ArgumentOutOfRangeException(nameof(durationSeconds));

        CueState[] states;
        LiveDubbingSettings settings;
        lock (_gate)
        {
            settings = _settings;
            double end = durationSeconds is null ? double.PositiveInfinity : startSeconds + durationSeconds.Value;
            states = _cues.Where(s => !s.Failed && !ShouldSkipUntranslatedCue(s.Cue, settings.TargetLanguage) &&
                s.Cue.Start.TotalSeconds >= startSeconds - 0.1 && s.Cue.Start.TotalSeconds <= end).ToArray();
        }

        int synthesized = 0, reused = 0, skipped = 0, done = 0;
        PublishDiagnostics("Buffering");
        progress?.Report((0, states.Length, "Buffering"));
        foreach (CueState state in states)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (_cache.TryGet(state.CacheKey, out string cachedPath))
                {
                    lock (_gate)
                    {
                        state.Clip ??= new DubbedClip(cachedPath, state.Cue.Duration, settings.VoiceId ?? string.Empty, _provider.BackendName, [], true);
                    }
                    reused++;
                    done++;
                    progress?.Report((done, states.Length, "Cache"));
                    PublishDiagnostics("CacheHit");
                    continue;
                }

                Task? existingTask;
                lock (_gate) existingTask = state.SynthesisTask;
                if (existingTask is not null)
                {
                    await existingTask.WaitAsync(ct).ConfigureAwait(false);
                    lock (_gate)
                    {
                        if (state.Clip is not null)
                        {
                            reused++;
                            done++;
                            progress?.Report((done, states.Length, "Cache"));
                            continue;
                        }
                    }
                }

                PublishDiagnostics("Synthesizing");
                await _synthesisSlots.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    Interlocked.Increment(ref _pendingSynthesis);
                    string path = _cache.GetCachePath(state.CacheKey);
                    string speechText = settings.TargetLanguage.StartsWith("vi", StringComparison.OrdinalIgnoreCase)
                        ? VietnameseSpeechNormalizer.NormalizeForSpeech(state.Cue.EnglishText)
                        : state.Cue.EnglishText;
                    DubbedClip clip = await _provider.SynthesizeAsync(new DubbingOptions(speechText, settings.TargetLanguage, settings.VoiceId, settings.BaseRate, settings.ReferenceAudioPath), path, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    _cache.Register(state.CacheKey, path);
                    lock (_gate) state.Clip = clip with { AudioPath = path, FromCache = false };
                    synthesized++;
                }
                finally
                {
                    DecrementPendingSynthesis();
                    _synthesisSlots.Release();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lock (_gate) { state.Failed = true; _lastError = ex.Message; _errorCount++; }
                skipped++;
                DiagnosticMessage?.Invoke($"Dubbing synthesis failed: {ex.Message}");
                PublishDiagnostics("Error");
            }

            done++;
            progress?.Report((done, states.Length, "Synthesizing"));
        }

        PublishDiagnostics("Idle");
        progress?.Report((done, states.Length, "Idle"));
        return (synthesized, reused, skipped);
    }

    /// <summary>Advances lookahead scheduling and starts any ready cue at the supplied position.</summary>
    public void OnPositionChanged(double positionSeconds)
    {
        if (!double.IsFinite(positionSeconds)) return;
        lock (_gate) _positionSeconds = Math.Max(0.0, positionSeconds);
        QueueLookahead(positionSeconds);
        TryStartReadyCue(positionSeconds);
        LiveDubbingSettings settings;
        bool active;
        lock (_gate) { settings = _settings; active = _activeKey is not null; }
        if (!active && _duckTarget.DuckFactor < 0.999 && !HasUpcomingCue(positionSeconds, Math.Max(0, settings.DuckHoldMs) / 1000.0 + 0.15, settings.DuckPreRollSeconds))
            BeginRamp(_duckTarget.DuckFactor, 1.0, settings.DuckRampMs);
    }

    /// <summary>Forwards the source pause state to the active dub player.</summary>
    public void OnPauseChanged(bool paused)
    {
        lock (_gate) _paused = paused;
        _audioPlayer.SetPaused(paused);
    }

    /// <summary>Cancels active work and requeues cues at a new position, reusing cached clips.</summary>
    public void OnSeeked(double newPositionSeconds)
    {
        CancelSynthesis();
        _audioPlayer.Stop();
        StopRampTimer();
        _duckTarget.ResetDuck();
        lock (_gate)
        {
            _positionSeconds = Math.Max(0.0, newPositionSeconds);
            _activeKey = null;
            foreach (CueState state in _cues.Where(s => s.Cue.Start.TotalSeconds >= newPositionSeconds - 0.25))
            {
                _playedCueKeys.Remove(state.Key);
                state.Failed = false;
            }
        }

        QueueLookahead(newPositionSeconds, cacheOnly: true);
    }

    /// <summary>Stops playback and all synthesis work, resetting ducking immediately.</summary>
    public void Stop()
    {
        CancelSynthesis();
        _audioPlayer.Stop();
        StopRampTimer();
        _duckTarget.ResetDuck();
        lock (_gate)
        {
            _activeKey = null;
            _stopped = true;
            _cues.Clear();
        }
    }

    /// <summary>Stops the coordinator and clears its played-cue history.</summary>
    public void ResetForNewMedia()
    {
        Stop();
        lock (_gate) _playedCueKeys.Clear();
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;
        StopRampTimer();
        Stop();
        _audioPlayer.ClipFinished -= OnClipFinished;
        _rampTimer.Dispose();
        _synthesisCts.Dispose();
        _lifetimeCts.Dispose();
        _synthesisSlots.Dispose();
        return ValueTask.CompletedTask;
    }

    internal static double ComputeSlotFitSpeed(TimeSpan clipDuration, TimeSpan availableSlot, double playbackSpeed, double maxDubSpeed)
    {
        double slotSec = Math.Max(0.4, availableSlot.TotalSeconds);
        double needed = clipDuration.TotalSeconds > 0 ? clipDuration.TotalSeconds / slotSec : 1.0;
        double effective = Math.Max(1.0, needed) * Math.Clamp(playbackSpeed, 0.25, 3.0);
        double cap = Math.Max(1.0, maxDubSpeed) * Math.Clamp(playbackSpeed, 0.25, 3.0);
        return Math.Clamp(effective, 0.5, Math.Min(2.5, cap));
    }

    internal static bool IsCueStale(TranslatedCue cue, double positionSeconds, double maxDriftSeconds = 1.5) =>
        positionSeconds - cue.Start.TotalSeconds > maxDriftSeconds;

    internal static bool ShouldSkipUntranslatedCue(TranslatedCue cue, string targetLanguage)
    {
        if (string.IsNullOrWhiteSpace(cue.EnglishText)) return true;
        if (!targetLanguage.StartsWith("vi", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(targetLanguage, "en", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.IsNullOrWhiteSpace(cue.RawChineseText)) return false;
        return string.Equals(cue.EnglishText.Trim(), cue.RawChineseText.Trim(), StringComparison.Ordinal) &&
            cue.EnglishText.Any(IsCjk);
    }

    private static bool IsCjk(char ch) => ch is (>= '\u3400' and <= '\u9FFF') or (>= '\u3040' and <= '\u30FF') or (>= '\uAC00' and <= '\uD7AF');

    internal static double ComputeDuckRampFactor(double startFactor, double targetFactor, double elapsedMs, double rampMs)
    {
        if (rampMs <= 0) return Math.Clamp(targetFactor, 0.0, 1.0);
        double progress = Math.Clamp(elapsedMs / rampMs, 0.0, 1.0);
        return Math.Clamp(startFactor + ((targetFactor - startFactor) * progress), 0.0, 1.0);
    }

    private CueState CreateState(TranslatedCue cue) => new()
    {
        Cue = cue,
        Key = $"{Math.Round(cue.Start.TotalMilliseconds / 50.0):0}:{NormalizeCueIdentityText(cue.EnglishText, _settings.TargetLanguage)}",
        CacheKey = DubbingClipCache.ComputeKey(_provider.BackendName, _settings.VoiceId ?? string.Empty, _settings.TargetLanguage,
            _settings.TargetLanguage.StartsWith("vi", StringComparison.OrdinalIgnoreCase)
                ? VietnameseSpeechNormalizer.NormalizeForSpeech(cue.EnglishText) : cue.EnglishText,
            _settings.BaseRate, _settings.ReferenceAudioPath, _settings.MediaCacheNamespace),
    };

    private static string NormalizeCueIdentityText(string text, string targetLanguage)
    {
        string normalized = targetLanguage.StartsWith("vi", StringComparison.OrdinalIgnoreCase)
            ? VietnameseSpeechNormalizer.NormalizeForSpeech(text)
            : text;
        return string.Join(' ', (normalized ?? string.Empty).Normalize().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();
    }

    private void QueueLookahead(double positionSeconds, bool cacheOnly = false)
    {
        LiveDubbingSettings settings;
        CueState[] candidates;
        lock (_gate)
        {
            if (_stopped) return;
            settings = _settings;
            candidates = _cues.Where(s => !s.Failed && s.Clip is null && s.SynthesisTask is null && !_playedCueKeys.Contains(s.Key) &&
                s.Cue.Start.TotalSeconds <= positionSeconds + Math.Max(0.0, settings.LookaheadSeconds)).ToArray();
        }

        foreach (CueState state in candidates)
        {
            if (_cache.TryGet(state.CacheKey, out string cachedPath))
            {
                lock (_gate) state.Clip = new DubbedClip(cachedPath, state.Cue.Duration, _settings.VoiceId ?? string.Empty, _provider.BackendName, [], true);
                PublishDiagnostics("CacheHit");
            }
            else if (!cacheOnly)
            {
                StartSynthesis(state, settings);
            }
        }
    }

    private void StartSynthesis(CueState state, LiveDubbingSettings settings)
    {
        CancellationToken token;
        bool started = false;
        lock (_gate)
        {
            if (state.SynthesisTask is not null || state.Clip is not null || _stopped) return;
            token = _synthesisCts.Token;
            Interlocked.Increment(ref _pendingSynthesis);
            state.SynthesisTask = Task.Run(() => SynthesizeAsync(state, settings, token), token);
            started = true;
        }
        if (started) PublishDiagnostics("Synthesizing");
    }

    private async Task SynthesizeAsync(CueState state, LiveDubbingSettings settings, CancellationToken token)
    {
        try
        {
            await _synthesisSlots.WaitAsync(token).ConfigureAwait(false);
            try
            {
                string path = _cache.GetCachePath(state.CacheKey);
                string speechText = settings.TargetLanguage.StartsWith("vi", StringComparison.OrdinalIgnoreCase)
                    ? VietnameseSpeechNormalizer.NormalizeForSpeech(state.Cue.EnglishText)
                    : state.Cue.EnglishText;
                DubbedClip clip = await _provider.SynthesizeAsync(new DubbingOptions(speechText, settings.TargetLanguage, settings.VoiceId, settings.BaseRate, settings.ReferenceAudioPath), path, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                _cache.Register(state.CacheKey, path);
                lock (_gate) state.Clip = clip with { AudioPath = path, FromCache = false };
            }
            finally { _synthesisSlots.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            lock (_gate) { state.Failed = true; _lastError = ex.Message; _errorCount++; }
            DiagnosticMessage?.Invoke($"Dubbing synthesis failed: {ex.Message}");
            PublishDiagnostics("Error");
        }
        finally
        {
            lock (_gate) state.SynthesisTask = null;
            DecrementPendingSynthesis();
        }
    }

    private void TryStartReadyCue(double positionSeconds)
    {
        CueState? next;
        LiveDubbingSettings settings;
        lock (_gate)
        {
            if (_stopped || _paused || _activeKey is not null) return;
            next = _cues.FirstOrDefault(s => !_playedCueKeys.Contains(s.Key) && !s.Failed && s.Clip is not null);
            settings = _settings;
        }

        if (next is null) return;
        if (IsCueStale(next.Cue, positionSeconds))
        {
            lock (_gate) _playedCueKeys.Add(next.Key);
            DiagnosticMessage?.Invoke($"Skipped stale dubbing cue at {next.Cue.Start.TotalSeconds:F2}s.");
            TryStartReadyCue(positionSeconds);
            return;
        }

        if (positionSeconds < next.Cue.Start.TotalSeconds - Math.Max(0.10, settings.DuckPreRollSeconds)) return;
        TimeSpan slot = GetSlot(next);
        double speed = ComputeSlotFitSpeed(next.Clip!.EstimatedDuration, slot, settings.PlaybackSpeed, settings.MaxDubSpeed);
        lock (_gate)
        {
            _activeKey = next.Key;
            _playedCueKeys.Add(next.Key);
        }
        _audioPlayer.PlayClip(next.Clip.AudioPath, Math.Clamp(settings.DubVolumePercent, 0.0, 150.0), speed);
        double attenuation = AudioPreflightAnalyzer.DbToLinearGain(Math.Min(0.0, settings.SourceAttenuationDb));
        BeginRamp(_duckTarget.DuckFactor, Math.Clamp(settings.DuckLevel * attenuation, 0.0, 1.0), settings.DuckRampMs);
        PublishDiagnostics("Playing");
    }

    private TimeSpan GetSlot(CueState state)
    {
        lock (_gate)
        {
            TranslatedCue? following = _cues.Select(s => s.Cue).FirstOrDefault(c => c.Start > state.Cue.Start);
            return following is not null ? following.Start - state.Cue.Start : state.Cue.Duration > TimeSpan.Zero ? state.Cue.Duration : state.Clip!.EstimatedDuration;
        }
    }

    private void OnClipFinished()
    {
        double position;
        lock (_gate)
        {
            _activeKey = null;
            position = _positionSeconds;
        }
        TryStartReadyCue(position);
        lock (_gate)
        {
            if (_activeKey is not null) return;
        }
        LiveDubbingSettings settings;
        lock (_gate) settings = _settings;
        double holdWindow = Math.Max(0, settings.DuckHoldMs) / 1000.0 + 0.15;
        bool hold = HasUpcomingCue(position, holdWindow, settings.DuckPreRollSeconds);
        if (!hold) BeginRamp(_duckTarget.DuckFactor, 1.0, settings.DuckRampMs);
    }

    private void BeginRamp(double start, double target, int rampMs)
    {
        double targetFactor;
        bool rampActive;
        lock (_gate)
        {
            _rampStart = Math.Clamp(start, 0.0, 1.0);
            _rampTarget = Math.Clamp(target, 0.0, 1.0);
            _rampStartedSeconds = _clockSeconds();
            _rampDurationMs = Math.Max(0, rampMs);
            _rampActive = _rampDurationMs > 0;
            targetFactor = _rampTarget;
            rampActive = _rampActive;
        }

        if (!rampActive)
        {
            _duckTarget.SetDuckFactor(targetFactor);
            return;
        }

        _rampTimer.Change(0, 20);
    }

    private void UpdateRamp()
    {
        double factor;
        bool completed;
        lock (_gate)
        {
            if (!_rampActive) return;
            _rampUpdatesInFlight++;
            double elapsed = (_clockSeconds() - _rampStartedSeconds) * 1000.0;
            factor = ComputeDuckRampFactor(_rampStart, _rampTarget, elapsed, _rampDurationMs);
            completed = elapsed >= _rampDurationMs;
            if (completed) _rampActive = false;
        }

        try
        {
            _duckTarget.SetDuckFactor(factor);
            if (completed) _rampTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
        finally
        {
            lock (_gate)
            {
                _rampUpdatesInFlight--;
                Monitor.PulseAll(_gate);
            }
        }
    }

    private void StopRampTimer()
    {
        lock (_gate)
        {
            _rampActive = false;
            while (_rampUpdatesInFlight > 0) Monitor.Wait(_gate);
        }

        _rampTimer.Change(Timeout.Infinite, Timeout.Infinite);
    }

    private void CancelSynthesis()
    {
        _synthesisCts.Cancel();
        _synthesisCts.Dispose();
        _synthesisCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        lock (_gate)
        {
            foreach (CueState state in _cues) state.SynthesisTask = null;
        }
        Interlocked.Exchange(ref _pendingSynthesis, 0);
    }

    private void DecrementPendingSynthesis()
    {
        int current;
        do
        {
            current = Volatile.Read(ref _pendingSynthesis);
            if (current <= 0) return;
        }
        while (Interlocked.CompareExchange(ref _pendingSynthesis, current - 1, current) != current);
    }

    private bool HasUpcomingCue(double positionSeconds, double holdWindow, double preRoll)
    {
        lock (_gate)
        {
            return _cues.Any(s => !_playedCueKeys.Contains(s.Key) && !s.Failed &&
                s.Cue.Start.TotalSeconds >= positionSeconds - Math.Max(0, preRoll) &&
                s.Cue.Start.TotalSeconds <= positionSeconds + holdWindow);
        }
    }

    private DubbingDiagnosticsSnapshot BuildDiagnosticsSnapshot(string state)
    {
        int ready = _cues.Count(s => s.Clip is not null && !_playedCueKeys.Contains(s.Key));
        int played = _playedCueKeys.Count;
        bool circuitOpen = _provider is EdgeWsTtsProvider edge && edge.IsCircuitOpen;
        return new DubbingDiagnosticsSnapshot(state, _provider.BackendName, Volatile.Read(ref _pendingSynthesis), ready, played, _errorCount, _cache.HitCount, _cache.MissCount, circuitOpen, _lastError);
    }

    private void PublishDiagnostics(string state)
    {
        DubbingDiagnosticsSnapshot snapshot;
        lock (_gate)
        {
            if (string.Equals(_diagnosticState, state, StringComparison.Ordinal) && state is not ("CacheHit" or "Error")) return;
            _diagnosticState = state;
            snapshot = BuildDiagnosticsSnapshot(state);
        }
        try { DiagnosticsChanged?.Invoke(snapshot); } catch { }
    }
}
