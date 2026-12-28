namespace Lumen2.Translation;

/// <summary>Routes dubbing to a fallback backend during primary backend failures and cooldowns.</summary>
public sealed class ResilientDubbingTtsProvider : IDubbingTtsProvider
{
    private readonly IDubbingTtsProvider _primary;
    private readonly IDubbingTtsProvider _fallback;
    private readonly Action<string>? _onFallback;
    private readonly Func<DateTimeOffset> _utcNow;
    private long _cooldownUntilUtcTicks;
    private string? _lastFallbackReason;

    public ResilientDubbingTtsProvider(IDubbingTtsProvider primary, IDubbingTtsProvider fallback, Action<string>? onFallback = null, Func<DateTimeOffset>? utcNow = null)
    {
        _primary = primary ?? throw new ArgumentNullException(nameof(primary));
        _fallback = fallback ?? throw new ArgumentNullException(nameof(fallback));
        _onFallback = onFallback;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    public string BackendName => _primary.BackendName;
    public bool IsAvailable => _primary.IsAvailable || _fallback.IsAvailable;
    public bool IsInCooldown => _utcNow().UtcTicks < Volatile.Read(ref _cooldownUntilUtcTicks);
    public string? LastFallbackReason => Volatile.Read(ref _lastFallbackReason);

    public Task<DubbedClip> SynthesizeAsync(DubbingOptions options, string outputPath, CancellationToken ct = default)
        => IsInCooldown || !_primary.IsAvailable ? SynthesizeFallbackAsync(options, outputPath, ct) : SynthesizePrimaryAsync(options, outputPath, ct);

    private async Task<DubbedClip> SynthesizePrimaryAsync(DubbingOptions options, string outputPath, CancellationToken ct)
    {
        try
        {
            return await _primary.SynthesizeAsync(options, outputPath, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            TimeSpan cooldown = IsRateLimit(ex) ? TimeSpan.FromSeconds(120) : TimeSpan.FromSeconds(30);
            Volatile.Write(ref _cooldownUntilUtcTicks, _utcNow().Add(cooldown).UtcTicks);
            string reason = $"{_primary.BackendName} failed: {ex.Message}; falling back to {_fallback.BackendName} for {cooldown.TotalSeconds:0} seconds.";
            Volatile.Write(ref _lastFallbackReason, reason);
            _onFallback?.Invoke(reason);
            try
            {
                return await SynthesizeFallbackAsync(options, outputPath, ct).ConfigureAwait(false);
            }
            catch (Exception fallbackEx) when (fallbackEx is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                throw new AggregateException("Dubbing primary and fallback synthesis failed.", ex, fallbackEx);
            }
        }
    }

    private Task<DubbedClip> SynthesizeFallbackAsync(DubbingOptions options, string outputPath, CancellationToken ct)
    {
        if (!_fallback.IsAvailable) throw new InvalidOperationException($"Fallback dubbing backend '{_fallback.BackendName}' is unavailable.");
        DubbingOptions fallbackOptions = options;
        string fallbackPath = outputPath;
        if (_fallback.BackendName == "EdgeWs")
        {
            string voice = options.TargetLanguage.StartsWith("vi", StringComparison.OrdinalIgnoreCase)
                ? (options.VoiceId?.StartsWith("vi-VN-", StringComparison.OrdinalIgnoreCase) == true
                    ? options.VoiceId : VoiceCatalog.SelectVietnameseVoice(speakerHint: options.VoiceId))
                : VoiceCatalog.ResolveVoiceId(options.TargetLanguage);
            fallbackOptions = options with { VoiceId = voice, ReferenceAudioPath = null };
            if (outputPath.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) fallbackPath = Path.ChangeExtension(outputPath, ".mp3");
        }
        return SynthesizeFallbackCoreAsync(fallbackOptions, fallbackPath, outputPath.EndsWith(".wav", StringComparison.OrdinalIgnoreCase), ct);
    }

    private async Task<DubbedClip> SynthesizeFallbackCoreAsync(DubbingOptions options, string fallbackPath, bool remapPath, CancellationToken ct)
    {
        DubbedClip clip = await _fallback.SynthesizeAsync(options, fallbackPath, ct).ConfigureAwait(false);
        return remapPath ? clip with { AudioPath = fallbackPath } : clip;
    }

    private static bool IsRateLimit(Exception ex)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (current.Message.Contains("429", StringComparison.OrdinalIgnoreCase) ||
                current.Message.Contains("quota", StringComparison.OrdinalIgnoreCase) ||
                current.Message.Contains("rate", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        try { await _primary.DisposeAsync().ConfigureAwait(false); }
        finally { await _fallback.DisposeAsync().ConfigureAwait(false); }
    }
}
