using Lumen2.Core.Models;
using Lumen2.Translation;

namespace Lumen2.App.Services;

/// <summary>Abstraction over a live ZH-to-EN translation coordinator session for clean testing and lifecycle safety.</summary>
public interface ILiveTranslationSession : IAsyncDisposable
{
    /// <summary>True while background extraction/translation is active.</summary>
    bool IsRunning { get; }

    /// <summary>Reported active Whisper inference backend (Vulkan vs CPU).</summary>
    WhisperActiveRuntime ActiveRuntime { get; }

    /// <summary>Raised when an unrecoverable error occurs in the translation pipeline.</summary>
    event Action<Exception>? TranslationError;

    /// <summary>Raised when buffered lookahead bounds or chunk inference metrics update.</summary>
    event Action<LiveTranslationMetrics>? MetricsUpdated { add { } remove { } }

    /// <summary>Raised when translated cues change across buffered segments.</summary>
    event Action<IReadOnlyList<Core.Models.TranslatedCue>>? CuesUpdated { add { } remove { } }

    /// <summary>Raised when Stage-2 target translation enters offline fallback or recovers.</summary>
    event Action<string?>? SecondaryStatusChanged { add { } remove { } }

    /// <summary>Returns a snapshot of currently retained translated cues.</summary>
    IReadOnlyList<Core.Models.TranslatedCue> GetBufferedCuesSnapshot() => [];

    /// <summary>Starts translating <paramref name="mediaPath"/> from <paramref name="initialPosition"/>.</summary>
    Task StartAsync(
        string mediaPath,
        TimeSpan initialPosition,
        TimeSpan? mediaDuration = null,
        CancellationToken ct = default);

    /// <summary>Stops translation and clears overlay cues cleanly.</summary>
    Task StopAsync();

    /// <summary>Advances live playback horizon tracking.</summary>
    void OnPositionChanged(TimeSpan position);

    /// <summary>Re-anchors background translation windows after a seek.</summary>
    void OnSeeked(TimeSpan position);

    /// <summary>Updates lookahead/font options without restarting inference.</summary>
    void UpdateOptions(LiveTranslationOptions options);
}

/// <summary>Creates <see cref="ILiveTranslationSession"/> instances for a given configuration and overlay target.</summary>
public interface ILiveTranslationSessionFactory
{
    /// <summary>Tries to create a translation session using configured Whisper model and backend, or returns an error reason.</summary>
    (ILiveTranslationSession? Session, string? UnavailableReason) Create(
        Core.Models.AppConfig config,
        ISubtitleOverlayTarget overlayTarget);

    /// <summary>Asynchronously creates or reuses a translation session off the UI thread.</summary>
    Task<(ILiveTranslationSession? Session, string? UnavailableReason)> CreateAsync(
        Core.Models.AppConfig config,
        ISubtitleOverlayTarget overlayTarget,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Create(config, overlayTarget));
    }

    /// <summary>Asynchronously creates or reuses a translation session pinned to an active audio stream and playback rate.</summary>
    Task<(ILiveTranslationSession? Session, string? UnavailableReason)> CreateAsync(
        Core.Models.AppConfig config,
        ISubtitleOverlayTarget overlayTarget,
        int? audioStreamIndex,
        double playbackSpeed,
        CancellationToken ct = default) =>
        CreateAsync(config, overlayTarget, ct);
}

/// <summary>Production wrapper delegating directly to <see cref="LiveTranslationCoordinator"/>.</summary>
public sealed class CoordinatorLiveTranslationSession : ILiveTranslationSession
{
    private readonly LiveTranslationCoordinator _coordinator;
    private readonly Func<ValueTask>? _onDisposed;
    private int _disposed;

    /// <summary>Wraps a <see cref="LiveTranslationCoordinator"/> instance.</summary>
    public CoordinatorLiveTranslationSession(LiveTranslationCoordinator coordinator, Func<ValueTask>? onDisposed = null)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        _coordinator = coordinator;
        _onDisposed = onDisposed;
        _coordinator.TranslationError += ex => TranslationError?.Invoke(ex);
        _coordinator.MetricsUpdated += metrics => MetricsUpdated?.Invoke(metrics);
        _coordinator.CuesUpdated += cues => CuesUpdated?.Invoke(cues);
        _coordinator.SecondaryStatusChanged += msg => SecondaryStatusChanged?.Invoke(msg);
    }

    /// <inheritdoc />
    public bool IsRunning => _coordinator.IsRunning;

    /// <inheritdoc />
    public WhisperActiveRuntime ActiveRuntime => _coordinator.ActiveRuntime;

    /// <inheritdoc />
    public event Action<Exception>? TranslationError;

    /// <inheritdoc />
    public event Action<LiveTranslationMetrics>? MetricsUpdated;

    /// <inheritdoc />
    public event Action<IReadOnlyList<Core.Models.TranslatedCue>>? CuesUpdated;

    /// <inheritdoc />
    public event Action<string?>? SecondaryStatusChanged;

    /// <inheritdoc />
    public IReadOnlyList<Core.Models.TranslatedCue> GetBufferedCuesSnapshot() =>
        _coordinator.GetBufferedCuesSnapshot();

    /// <inheritdoc />
    public Task StartAsync(string mediaPath, TimeSpan initialPosition, TimeSpan? mediaDuration = null, CancellationToken ct = default) =>
        _coordinator.StartAsync(mediaPath, initialPosition, mediaDuration, ct);

    /// <inheritdoc />
    public Task StopAsync() => _coordinator.StopAsync();

    /// <inheritdoc />
    public void OnPositionChanged(TimeSpan position) => _coordinator.OnPositionChanged(position);

    /// <inheritdoc />
    public void OnSeeked(TimeSpan position) => _coordinator.OnSeeked(position);

    /// <inheritdoc />
    public void UpdateOptions(LiveTranslationOptions options) => _coordinator.UpdateOptions(options);

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _coordinator.DisposeAsync().ConfigureAwait(false);
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            if (_onDisposed is not null)
            {
                await _onDisposed().ConfigureAwait(false);
            }
        }
    }
}

/// <summary>
/// Default factory resolving Whisper GGML + Silero VAD models via <see cref="WhisperModelManager"/>,
/// loading weights off the UI thread and caching the loaded translator across video switches.
/// </summary>
public sealed class WhisperLiveTranslationSessionFactory : ILiveTranslationSessionFactory, IAsyncDisposable, IDisposable
{
    private sealed class CachedTranslatorLease(
        string key,
        WhisperChineseTranslator translator)
    {
        public string Key { get; } = key;
        public WhisperChineseTranslator Translator { get; } = translator;
        private int _refCount = 1; // 1 held by the cache itself until evicted
        private int _disposed;

        public bool TryAcquire()
        {
            while (true)
            {
                int current = Volatile.Read(ref _refCount);
                if (current <= 0)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
                {
                    return true;
                }
            }
        }

        public async ValueTask ReleaseAsync()
        {
            if (Interlocked.Decrement(ref _refCount) == 0 &&
                Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                await Translator.DisposeAsync().ConfigureAwait(false);
            }
        }

        public void ReleaseSync()
        {
            if (Interlocked.Decrement(ref _refCount) == 0 &&
                Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Translator.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }
    }

    private sealed class CachedOcrLease(
        string key,
        HardsubOcrTranslator translator)
    {
        public string Key { get; } = key;
        public HardsubOcrTranslator Translator { get; } = translator;
        private int _refCount = 1;
        private int _disposed;

        public bool TryAcquire()
        {
            while (true)
            {
                int current = Volatile.Read(ref _refCount);
                if (current <= 0)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
                {
                    return true;
                }
            }
        }

        public async ValueTask ReleaseAsync()
        {
            if (Interlocked.Decrement(ref _refCount) == 0 &&
                Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                await Translator.DisposeAsync().ConfigureAwait(false);
            }
        }

        public void ReleaseSync()
        {
            if (Interlocked.Decrement(ref _refCount) == 0 &&
                Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Translator.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }
    }

    private readonly WhisperModelManager _modelManager;
    private readonly IAudioExtractor _audioExtractor;
    private readonly OcrModelManager _ocrModelManager;
    private readonly IVideoSubtitleFrameExtractor _frameExtractor;
    private readonly System.Net.Http.HttpClient _sharedHttpClient = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly SemaphoreSlim _cacheGate = new(1, 1);
    private CachedTranslatorLease? _cachedLease;
    private CachedOcrLease? _cachedOcrLease;
    private int _disposed;

    /// <summary>Creates a translation session factory supporting both Whisper audio and PP-OCR hardsub extraction.</summary>
    public WhisperLiveTranslationSessionFactory(
        WhisperModelManager modelManager,
        IAudioExtractor audioExtractor,
        OcrModelManager? ocrModelManager = null,
        IVideoSubtitleFrameExtractor? frameExtractor = null)
    {
        ArgumentNullException.ThrowIfNull(modelManager);
        ArgumentNullException.ThrowIfNull(audioExtractor);
        _modelManager = modelManager;
        _audioExtractor = audioExtractor;
        _ocrModelManager = ocrModelManager ?? new OcrModelManager();
        _frameExtractor = frameExtractor ?? new FfmpegSubtitleFrameExtractor();
    }

    /// <inheritdoc />
    public (ILiveTranslationSession? Session, string? UnavailableReason) Create(
        Core.Models.AppConfig config,
        ISubtitleOverlayTarget overlayTarget)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(overlayTarget);

        if (config.TranslationInputMode == TranslationInputMode.BurnedSubtitleOcr)
        {
            var (ocrLease, ocrUnavailable) = GetOrCreateOcrLeaseSync(config);
            if (ocrLease is null)
            {
                return (null, ocrUnavailable);
            }

            return (BuildOcrSession(config, overlayTarget, ocrLease), null);
        }

        var (lease, unavailableReason) = GetOrCreateLeaseSync(config);
        if (lease is null)
        {
            return (null, unavailableReason);
        }

        return (BuildSession(config, overlayTarget, lease), null);
    }

    /// <inheritdoc />
    public Task<(ILiveTranslationSession? Session, string? UnavailableReason)> CreateAsync(
        Core.Models.AppConfig config,
        ISubtitleOverlayTarget overlayTarget,
        CancellationToken ct = default) =>
        CreateAsync(config, overlayTarget, audioStreamIndex: null, playbackSpeed: 1.0, ct);

    /// <inheritdoc />
    public async Task<(ILiveTranslationSession? Session, string? UnavailableReason)> CreateAsync(
        Core.Models.AppConfig config,
        ISubtitleOverlayTarget overlayTarget,
        int? audioStreamIndex,
        double playbackSpeed,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(overlayTarget);
        ct.ThrowIfCancellationRequested();

        if (config.TranslationInputMode == TranslationInputMode.BurnedSubtitleOcr)
        {
            return await CreateOcrSessionAsync(config, overlayTarget, playbackSpeed, ct).ConfigureAwait(false);
        }

        var resolved = ResolveModelPaths(config);
        if (resolved.UnavailableReason is not null)
        {
            return (null, resolved.UnavailableReason);
        }

        await _cacheGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (_cachedLease is not null &&
                string.Equals(_cachedLease.Key, resolved.CacheKey, StringComparison.OrdinalIgnoreCase) &&
                _cachedLease.TryAcquire())
            {
                return (BuildSession(config, overlayTarget, _cachedLease, audioStreamIndex, playbackSpeed), null);
            }

            var previousLease = _cachedLease;
            _cachedLease = null;
            try
            {
                var newTranslator = await Task.Run(
                    () => new WhisperChineseTranslator(
                        resolved.ModelPath!,
                        resolved.VadPath,
                        useVulkan: config.TranslationUseVulkan,
                        glossaryPrompt: config.TranslationGlossaryPrompt,
                        sourceLanguage: resolved.SourceLanguage,
                        translateToEnglish: resolved.TranslateToEnglish,
                        normalizeQuietSpeech: config.TranslationEnhancedAudio),
                    ct).ConfigureAwait(false);

                var freshLease = new CachedTranslatorLease(resolved.CacheKey, newTranslator);
                _cachedLease = freshLease;
                if (!freshLease.TryAcquire())
                {
                    await freshLease.ReleaseAsync().ConfigureAwait(false);
                    return (null, "Translation model initialization was cancelled.");
                }

                return (BuildSession(config, overlayTarget, freshLease, audioStreamIndex, playbackSpeed), null);
            }
            finally
            {
                if (previousLease is not null)
                {
                    await previousLease.ReleaseAsync().ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _cacheGate.Release();
        }
    }

    private (CachedTranslatorLease? Lease, string? UnavailableReason) GetOrCreateLeaseSync(Core.Models.AppConfig config)
    {
        var resolved = ResolveModelPaths(config);
        if (resolved.UnavailableReason is not null)
        {
            return (null, resolved.UnavailableReason);
        }

        _cacheGate.Wait();
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (_cachedLease is not null &&
                string.Equals(_cachedLease.Key, resolved.CacheKey, StringComparison.OrdinalIgnoreCase) &&
                _cachedLease.TryAcquire())
            {
                return (_cachedLease, null);
            }

            var previousLease = _cachedLease;
            _cachedLease = null;
            try
            {
                var translator = new WhisperChineseTranslator(
                    resolved.ModelPath!,
                    resolved.VadPath,
                    useVulkan: config.TranslationUseVulkan,
                    glossaryPrompt: config.TranslationGlossaryPrompt,
                    sourceLanguage: resolved.SourceLanguage,
                    translateToEnglish: resolved.TranslateToEnglish,
                    normalizeQuietSpeech: config.TranslationEnhancedAudio);
                var freshLease = new CachedTranslatorLease(resolved.CacheKey, translator);
                _cachedLease = freshLease;
                _ = freshLease.TryAcquire();
                return (freshLease, null);
            }
            finally
            {
                previousLease?.ReleaseSync();
            }
        }
        finally
        {
            _cacheGate.Release();
        }
    }

    internal static (string SourceLanguage, string TargetLanguage, bool NeedStage2, bool TranslateToEnglish) ResolveTranslationRouting(
        Core.Models.AppConfig config)
    {
        var sourceLang = TranslationLanguages.NormalizeSourceLanguage(config.TranslationSourceLanguage);
        var targetLang = TranslationLanguages.NormalizeTargetLanguage(config.TranslationTargetLanguage);

        if (config.TranslationInputMode == TranslationInputMode.BurnedSubtitleOcr)
        {
            var sameLanguage = string.Equals(
                TranslationLanguages.ToWebTranslateLanguageCode(sourceLang),
                TranslationLanguages.ToWebTranslateLanguageCode(targetLang),
                StringComparison.OrdinalIgnoreCase);
            return (sourceLang, targetLang, !sameLanguage, TranslateToEnglish: false);
        }

        var hasLlmEndpoint = !string.IsNullOrWhiteSpace(config.TranslationLlmEndpoint);
        var llmForEnglishEnabled = hasLlmEndpoint &&
                                   config.TranslationPivotMode == TranslationPivotMode.SmartNativeFirst &&
                                   config.TranslationSecondaryBackend != SecondaryTranslationBackend.WebNeural &&
                                   !string.Equals(sourceLang, "en", StringComparison.OrdinalIgnoreCase);
        var needStage2 = !TranslationLanguages.IsEnglishTarget(targetLang) || llmForEnglishEnabled;
        var translateToEnglish = !needStage2 || config.TranslationPivotMode == TranslationPivotMode.AlwaysEnglishPivot;
        return (sourceLang, targetLang, needStage2, translateToEnglish);
    }

    private async Task<(ILiveTranslationSession? Session, string? UnavailableReason)> CreateOcrSessionAsync(
        Core.Models.AppConfig config,
        ISubtitleOverlayTarget overlayTarget,
        double playbackSpeed,
        CancellationToken ct)
    {
        var sourceLang = TranslationLanguages.NormalizeSourceLanguage(config.TranslationSourceLanguage);
        var pack = OcrModelManager.SelectPackForLanguage(sourceLang);
        if (!_ocrModelManager.TryResolveModelSet(sourceLang, out var modelSet, out var usesV6))
        {
            try
            {
                modelSet = await _ocrModelManager.DownloadModelPackAsync(sourceLang, progress: null, ct).ConfigureAwait(false);
                usesV6 = pack.UsesPPOCRv6;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return (null, $"OCR models for '{pack.DisplayName}' unavailable ({ex.Message}). Open Settings to download.");
            }
        }

        var cacheKey = $"{pack.PackId}|dir={_ocrModelManager.ModelsDirectory}";
        await _cacheGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (_cachedOcrLease is not null &&
                string.Equals(_cachedOcrLease.Key, cacheKey, StringComparison.OrdinalIgnoreCase) &&
                _cachedOcrLease.TryAcquire())
            {
                return (BuildOcrSession(config, overlayTarget, _cachedOcrLease, playbackSpeed), null);
            }

            var previousOcrLease = _cachedOcrLease;
            _cachedOcrLease = null;
            try
            {
                var translator = await Task.Run(
                    () => new HardsubOcrTranslator(new OcrModelSetDescriptor(modelSet, usesV6), _frameExtractor),
                    ct).ConfigureAwait(false);

                var freshLease = new CachedOcrLease(cacheKey, translator);
                _cachedOcrLease = freshLease;
                if (!freshLease.TryAcquire())
                {
                    await freshLease.ReleaseAsync().ConfigureAwait(false);
                    return (null, "OCR initialization was cancelled.");
                }

                return (BuildOcrSession(config, overlayTarget, freshLease, playbackSpeed), null);
            }
            finally
            {
                if (previousOcrLease is not null)
                {
                    await previousOcrLease.ReleaseAsync().ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _cacheGate.Release();
        }
    }

    private (CachedOcrLease? Lease, string? UnavailableReason) GetOrCreateOcrLeaseSync(Core.Models.AppConfig config)
    {
        var sourceLang = TranslationLanguages.NormalizeSourceLanguage(config.TranslationSourceLanguage);
        var pack = OcrModelManager.SelectPackForLanguage(sourceLang);
        if (!_ocrModelManager.TryResolveModelSet(sourceLang, out var modelSet, out var usesV6))
        {
            return (null, $"OCR models not installed for '{pack.DisplayName}'. Open Settings to download OCR Models.");
        }

        var cacheKey = $"{pack.PackId}|dir={_ocrModelManager.ModelsDirectory}";
        _cacheGate.Wait();
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (_cachedOcrLease is not null &&
                string.Equals(_cachedOcrLease.Key, cacheKey, StringComparison.OrdinalIgnoreCase) &&
                _cachedOcrLease.TryAcquire())
            {
                return (_cachedOcrLease, null);
            }

            var previousOcrLease = _cachedOcrLease;
            _cachedOcrLease = null;
            try
            {
                var translator = new HardsubOcrTranslator(new OcrModelSetDescriptor(modelSet, usesV6), _frameExtractor);
                var freshLease = new CachedOcrLease(cacheKey, translator);
                _cachedOcrLease = freshLease;
                _ = freshLease.TryAcquire();
                return (freshLease, null);
            }
            finally
            {
                previousOcrLease?.ReleaseSync();
            }
        }
        finally
        {
            _cacheGate.Release();
        }
    }

    private (string? ModelPath, string? VadPath, string CacheKey, string SourceLanguage, bool TranslateToEnglish, string? UnavailableReason) ResolveModelPaths(
        Core.Models.AppConfig config)
    {
        var modelPath = _modelManager.ResolveAvailableModelPath(config.TranslationModel);
        if (string.IsNullOrWhiteSpace(modelPath))
        {
            return (null, null, string.Empty, TranslationLanguages.DefaultSourceCode, true,
                "No Whisper model installed. Open Settings to download a model.");
        }

        var (sourceLang, _, _, translateToEnglish) = ResolveTranslationRouting(config);
        var vadPath = _modelManager.IsVadModelInstalled() ? _modelManager.GetVadModelPath() : null;
        var glossary = translateToEnglish
            ? WhisperChineseTranslator.SanitizeAsciiGlossaryPrompt(config.TranslationGlossaryPrompt)
            : WhisperChineseTranslator.SanitizeUtf8GlossaryPrompt(config.TranslationGlossaryPrompt);
        var cacheKey =
            $"{modelPath}|{vadPath ?? string.Empty}|vulkan={config.TranslationUseVulkan}|src={sourceLang}|en={translateToEnglish}|enh={config.TranslationEnhancedAudio}|glossary={glossary}";
        return (modelPath, vadPath, cacheKey, sourceLang, translateToEnglish, null);
    }

    private CoordinatorLiveTranslationSession BuildSession(
        Core.Models.AppConfig config,
        ISubtitleOverlayTarget overlayTarget,
        CachedTranslatorLease lease,
        int? audioStreamIndex = null,
        double playbackSpeed = 1.0)
    {
        var (sourceLang, targetLang, needStage2, translateToEnglish) = ResolveTranslationRouting(config);
        ITextTranslator? textTranslator = needStage2 ? CreateSecondaryTranslator(config) : null;
        var options = BuildCoordinatorOptions(config, sourceLang, targetLang, !translateToEnglish, audioStreamIndex, playbackSpeed);

        var coordinator = new LiveTranslationCoordinator(
            _audioExtractor,
            lease.Translator,
            overlayTarget,
            options,
            ownsTranslator: false,
            textTranslator: textTranslator,
            ownsTextTranslator: textTranslator is not null);

        return new CoordinatorLiveTranslationSession(coordinator, () => lease.ReleaseAsync());
    }

    private CoordinatorLiveTranslationSession BuildOcrSession(
        Core.Models.AppConfig config,
        ISubtitleOverlayTarget overlayTarget,
        CachedOcrLease lease,
        double playbackSpeed = 1.0)
    {
        var (sourceLang, targetLang, needStage2, translateToEnglish) = ResolveTranslationRouting(config);
        ITextTranslator? textTranslator = needStage2 ? CreateSecondaryTranslator(config) : null;
        var options = BuildCoordinatorOptions(config, sourceLang, targetLang, !translateToEnglish, audioStreamIndex: null, playbackSpeed);

        var coordinator = new LiveTranslationCoordinator(
            lease.Translator,
            overlayTarget,
            options,
            ownsOcrExtractor: false,
            textTranslator: textTranslator,
            ownsTextTranslator: textTranslator is not null);

        return new CoordinatorLiveTranslationSession(coordinator, () => lease.ReleaseAsync());
    }

    private static LiveTranslationOptions BuildCoordinatorOptions(
        Core.Models.AppConfig config,
        string sourceLang,
        string targetLang,
        bool stage1IsNativeTranscript,
        int? audioStreamIndex,
        double playbackSpeed) => new()
        {
            OverlayId = 1,
            InitialChunkDuration = TimeSpan.FromSeconds(8),
            ChunkDuration = TimeSpan.FromSeconds(20),
            ChunkOverlap = TimeSpan.FromSeconds(3),
            LookaheadBuffer = TimeSpan.FromSeconds(Math.Clamp(config.TranslationLookaheadSeconds, 5, 60)),
            FontSize = config.SubFontSize > 0 ? config.SubFontSize : 42,
            SubColor = config.SubColor,
            SubFontName = config.SubFontName,
            SubPositionTop = config.SubPositionTop,
            SubBackgroundBox = config.SubBackgroundBox,
            SubMarginVertical = Math.Clamp(config.SubMarginVertical, 0, 300),
            SubVerticalPositionPercent = config.SubVerticalPositionPercent > 0 ? Math.Clamp(config.SubVerticalPositionPercent, 1, 100) : 0,
            TimingOffset = TimeSpan.FromMilliseconds(Math.Clamp(config.TranslationTimingOffsetMs, -5000, 5000)),
            AudioStreamIndex = audioStreamIndex,
            SpeechFilter = config.TranslationSpeechFilter,
            EnhancedVoiceFilter = config.TranslationEnhancedAudio,
            PlaybackSpeed = playbackSpeed > 0 && double.IsFinite(playbackSpeed) ? playbackSpeed : 1.0,
            SourceLanguage = sourceLang,
            TargetLanguage = targetLang,
            Stage1IsNativeTranscript = stage1IsNativeTranscript,
            GlossaryPrompt = config.TranslationGlossaryPrompt
        };

    internal static ITextTranslator CreateSecondaryTranslator(Core.Models.AppConfig config)
    {
        var httpClient = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        LlmDialogueTextTranslator? llm = !string.IsNullOrWhiteSpace(config.TranslationLlmEndpoint)
            ? new LlmDialogueTextTranslator(
                config.TranslationLlmEndpoint,
                config.TranslationLlmModel,
                config.TranslationLlmKey,
                httpClient)
            : null;
        var web = new WebNeuralTextTranslator(httpClient);
        return new SmartResilientTextTranslator(config.TranslationSecondaryBackend, llm, web);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var lease = Interlocked.Exchange(ref _cachedLease, null);
        if (lease is not null)
        {
            await lease.ReleaseAsync().ConfigureAwait(false);
        }

        var ocrLease = Interlocked.Exchange(ref _cachedOcrLease, null);
        if (ocrLease is not null)
        {
            await ocrLease.ReleaseAsync().ConfigureAwait(false);
        }

        _sharedHttpClient.Dispose();
        _cacheGate.Dispose();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var lease = Interlocked.Exchange(ref _cachedLease, null);
        lease?.ReleaseSync();

        var ocrLease = Interlocked.Exchange(ref _cachedOcrLease, null);
        ocrLease?.ReleaseSync();

        _sharedHttpClient.Dispose();
        _cacheGate.Dispose();
    }
}
