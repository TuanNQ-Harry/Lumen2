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
}

/// <summary>Production wrapper delegating directly to <see cref="LiveTranslationCoordinator"/>.</summary>
public sealed class CoordinatorLiveTranslationSession : ILiveTranslationSession
{
    private readonly LiveTranslationCoordinator _coordinator;

    /// <summary>Wraps a <see cref="LiveTranslationCoordinator"/> instance.</summary>
    public CoordinatorLiveTranslationSession(LiveTranslationCoordinator coordinator)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        _coordinator = coordinator;
        _coordinator.TranslationError += ex => TranslationError?.Invoke(ex);
    }

    /// <inheritdoc />
    public bool IsRunning => _coordinator.IsRunning;

    /// <inheritdoc />
    public WhisperActiveRuntime ActiveRuntime => _coordinator.ActiveRuntime;

    /// <inheritdoc />
    public event Action<Exception>? TranslationError;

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
    public ValueTask DisposeAsync() => _coordinator.DisposeAsync();
}

/// <summary>Default factory resolving Whisper GGML + Silero VAD models via <see cref="WhisperModelManager"/>.</summary>
public sealed class WhisperLiveTranslationSessionFactory : ILiveTranslationSessionFactory
{
    private readonly WhisperModelManager _modelManager;
    private readonly IAudioExtractor _audioExtractor;

    /// <summary>Creates a translation session factory.</summary>
    public WhisperLiveTranslationSessionFactory(WhisperModelManager modelManager, IAudioExtractor audioExtractor)
    {
        ArgumentNullException.ThrowIfNull(modelManager);
        ArgumentNullException.ThrowIfNull(audioExtractor);
        _modelManager = modelManager;
        _audioExtractor = audioExtractor;
    }

    /// <inheritdoc />
    public (ILiveTranslationSession? Session, string? UnavailableReason) Create(
        Core.Models.AppConfig config,
        ISubtitleOverlayTarget overlayTarget)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(overlayTarget);

        var modelPath = _modelManager.ResolveAvailableModelPath(config.TranslationModel);
        if (string.IsNullOrWhiteSpace(modelPath))
        {
            return (null, "No Whisper model installed. Open Settings to download a model.");
        }

        var vadPath = _modelManager.IsVadModelInstalled() ? _modelManager.GetVadModelPath() : null;
        var translator = new WhisperChineseTranslator(
            modelPath,
            vadPath,
            useVulkan: config.TranslationUseVulkan);

        var options = new LiveTranslationOptions
        {
            OverlayId = 1,
            LookaheadBuffer = TimeSpan.FromSeconds(Math.Clamp(config.TranslationLookaheadSeconds, 5, 60)),
            FontSize = config.SubFontSize > 0 ? config.SubFontSize : 42
        };

        var coordinator = new LiveTranslationCoordinator(
            _audioExtractor,
            translator,
            overlayTarget,
            options,
            ownsTranslator: true);

        return (new CoordinatorLiveTranslationSession(coordinator), null);
    }
}
