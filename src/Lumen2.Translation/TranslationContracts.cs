using Lumen2.Core.Models;

namespace Lumen2.Translation;

/// <summary>
/// Active Whisper.net native execution backend selected at runtime.
/// </summary>
public enum WhisperActiveRuntime
{
    Unknown = 0,
    Vulkan = 1,
    Cpu = 2
}

/// <summary>
/// Extracts mono 16 kHz 32-bit floating-point PCM audio slices from a media file.
/// </summary>
public interface IAudioExtractor
{
    /// <summary>
    /// Decodes a media slice starting at <paramref name="start"/> for <paramref name="duration"/>
    /// into normalized 16 kHz mono float32 samples.
    /// </summary>
    Task<float[]> ExtractPcm16kMonoAsync(
        string mediaPath,
        TimeSpan start,
        TimeSpan duration,
        CancellationToken ct = default);
}

/// <summary>
/// Translates Chinese speech PCM chunks into English <see cref="TranslatedCue"/> entries.
/// </summary>
public interface IChineseSpeechTranslator : IAsyncDisposable
{
    /// <summary>Gets the active native inference runtime.</summary>
    WhisperActiveRuntime ActiveRuntime { get; }

    /// <summary>
    /// Runs speech detection and Chinese-to-English translation over <paramref name="pcm16kMono"/>,
    /// returning cues mapped onto the absolute media timeline starting at <paramref name="chunkStart"/>.
    /// </summary>
    Task<IReadOnlyList<TranslatedCue>> TranslateChunkAsync(
        ReadOnlyMemory<float> pcm16kMono,
        TimeSpan chunkStart,
        CancellationToken ct = default);
}

/// <summary>
/// Represents a detected speech interval within a 16 kHz mono PCM buffer.
/// </summary>
public sealed record SpeechSegment(int StartSample, int EndSample, TimeSpan Start, TimeSpan End)
{
    /// <summary>Number of samples in the speech interval.</summary>
    public int SampleCount => Math.Max(0, EndSample - StartSample);

    /// <summary>Duration of the speech interval.</summary>
    public TimeSpan Duration => End > Start ? End - Start : TimeSpan.Zero;
}
