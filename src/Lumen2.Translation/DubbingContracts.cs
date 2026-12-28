namespace Lumen2.Translation;

/// <summary>Per-cue synthesis and playback readiness state for UI indicators.</summary>
public enum CueDubStatus { Pending = 0, Synthesizing = 1, Ready = 2, Playing = 3, Played = 4, Skipped = 5, Failed = 6 }

/// <summary>Timeline span describing dubbing readiness for one cue.</summary>
public readonly record struct CueReadinessSpan(TimeSpan Start, TimeSpan End, CueDubStatus Status, string CueKey);

/// <summary>Controls whether translated speech and subtitles are output.</summary>
public enum DubbingOutputMode { SubtitlesOnly = 0, DubbingOnly = 1, DubbingAndSubtitles = 2 }

/// <summary>Available dubbing backends.</summary>
public enum DubbingBackend { EdgeWs = 0, VoxCpm2Local = 1, VieNeuLocal = 2, ChatterboxLocal = 3, GeminiTts = 4, OpenAiCompat = 5 }

/// <summary>Controls how the original audio is ducked during dubbing.</summary>
public enum DubbingDuckProfile { Subtle = 0, Strong = 1, Mute = 2, Custom = 3 }

/// <summary>Describes a selectable TTS voice.</summary>
public sealed record VoiceInfo(string VoiceId, string DisplayName, string LanguageCode, string Gender);

/// <summary>Word-level timing returned by a TTS backend.</summary>
public sealed record WordTiming(string Text, TimeSpan Offset, TimeSpan Duration);

/// <summary>Audio generated for a translated clip.</summary>
public sealed record DubbedClip(string AudioPath, TimeSpan EstimatedDuration, string VoiceId, string BackendName, IReadOnlyList<WordTiming> Words, bool FromCache);

/// <summary>Input options for dubbing synthesis.</summary>
public sealed record DubbingOptions(string Text, string TargetLanguage, string? VoiceId = null, double BaseRate = 1.0, string? ReferenceAudioPath = null, string? StylePrompt = null);

/// <summary>Common contract for a dubbing text-to-speech provider.</summary>
public interface IDubbingTtsProvider : IAsyncDisposable
{
    /// <summary>Gets the backend identifier.</summary>
    string BackendName { get; }

    /// <summary>Gets whether the backend can currently be used.</summary>
    bool IsAvailable { get; }

    /// <summary>Synthesizes speech to <paramref name="outputPath"/>.</summary>
    Task<DubbedClip> SynthesizeAsync(DubbingOptions options, string outputPath, CancellationToken ct = default);
}
