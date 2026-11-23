using Lumen2.Core.Models;

namespace Lumen2.Translation;

/// <summary>
/// Active Stage-1 live subtitle extraction runtime selected at runtime.
/// </summary>
public enum WhisperActiveRuntime
{
    Unknown = 0,
    Vulkan = 1,
    Cpu = 2,
    OcrOnnx = 3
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

    /// <summary>
    /// Decodes a specific FFmpeg stream index with optional speech-band conditioning filter
    /// (<c>highpass</c> / <c>lowpass</c> without gain modification).
    /// Defaults to <see cref="ExtractPcm16kMonoAsync(string, TimeSpan, TimeSpan, CancellationToken)"/> for simple doubles.
    /// </summary>
    Task<float[]> ExtractPcm16kMonoAsync(
        string mediaPath,
        TimeSpan start,
        TimeSpan duration,
        int? ffmpegStreamIndex,
        bool speechFilter = false,
        CancellationToken ct = default) =>
        ExtractPcm16kMonoAsync(mediaPath, start, duration, ct);

    /// <summary>
    /// Decodes a specific FFmpeg stream index with optional speech-band conditioning filter
    /// and noise-safe tighter vocal isolation for noisy clips without amplifying ambient silence.
    /// Defaults cleanly to <see cref="ExtractPcm16kMonoAsync(string, TimeSpan, TimeSpan, int?, bool, CancellationToken)"/>.
    /// </summary>
    Task<float[]> ExtractPcm16kMonoAsync(
        string mediaPath,
        TimeSpan start,
        TimeSpan duration,
        int? ffmpegStreamIndex,
        bool speechFilter,
        bool enhancedVoice,
        CancellationToken ct = default) =>
        ExtractPcm16kMonoAsync(mediaPath, start, duration, ffmpegStreamIndex, speechFilter, ct);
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
/// Optional progressive streaming extension of <see cref="IChineseSpeechTranslator"/> that emits
/// translated cues incrementally as individual speech segments finish decoding.
/// </summary>
public interface IStreamingChineseSpeechTranslator : IChineseSpeechTranslator
{
    /// <summary>
    /// Translates speech segments sequentially inside <paramref name="pcm16kMono"/>, invoking
    /// <paramref name="onSegmentTranslated"/> immediately after each speech segment finishes.
    /// </summary>
    Task<IReadOnlyList<TranslatedCue>> TranslateChunkStreamingAsync(
        ReadOnlyMemory<float> pcm16kMono,
        TimeSpan chunkStart,
        Func<IReadOnlyList<TranslatedCue>, Task>? onSegmentTranslated,
        CancellationToken ct = default);

    /// <summary>
    /// Translates speech segments sequentially inside <paramref name="pcm16kMono"/> with optional knowledge
    /// of whether this chunk reaches the end of the media (<paramref name="isFinalChunk"/>) so final lines are not deferred.
    /// </summary>
    Task<IReadOnlyList<TranslatedCue>> TranslateChunkStreamingAsync(
        ReadOnlyMemory<float> pcm16kMono,
        TimeSpan chunkStart,
        Func<IReadOnlyList<TranslatedCue>, Task>? onSegmentTranslated,
        bool isFinalChunk,
        CancellationToken ct = default) =>
        TranslateChunkStreamingAsync(pcm16kMono, chunkStart, onSegmentTranslated, ct);
}

/// <summary>
/// Stage-2 neural/LLM text translator translating cleaned Stage-1 subtitle lines into the configured target language.
/// </summary>
public interface ITextTranslator : IAsyncDisposable
{
    /// <summary>Human-readable backend identifier (e.g., <c>WebNeural</c>, <c>LLM</c>).</summary>
    string BackendName { get; }

    /// <summary>
    /// Translates <paramref name="lines"/> preserving exact 1-to-1 ordering and count.
    /// Optional <paramref name="contextLines"/> give read-only dialogue context for pronoun/tone consistency.
    /// </summary>
    Task<IReadOnlyList<string>> TranslateBatchAsync(
        IReadOnlyList<string> lines,
        string sourceLanguage,
        string targetLanguage,
        IReadOnlyList<string>? contextLines = null,
        string? glossaryPrompt = null,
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

/// <summary>
/// A lower-frame cropped BGRA video frame sampled from FFmpeg for burned-in subtitle OCR.
/// </summary>
public sealed record VideoSubtitleFrame(TimeSpan Timestamp, int Width, int Height, byte[] BgraPixels);

/// <summary>
/// Extracts cropped video subtitle frames across a media time window for OCR recognition.
/// </summary>
public interface IVideoSubtitleFrameExtractor
{
    /// <summary>Extracts cropped frames sampled at <paramref name="fps"/> over <paramref name="duration"/> starting at <paramref name="start"/>.</summary>
    Task<IReadOnlyList<VideoSubtitleFrame>> ExtractFramesAsync(
        string mediaPath,
        TimeSpan start,
        TimeSpan duration,
        double fps = 2.0,
        CancellationToken ct = default);
}

/// <summary>Result of extracting burned-in subtitle cues across a chunk window.</summary>
public sealed record OcrChunkExtractionResult(IReadOnlyList<TranslatedCue> Cues, bool HitEndOfMedia);

/// <summary>
/// Extracts Stage-1 source-language subtitle cues directly from burned-in video frames.
/// </summary>
public interface IOcrChunkExtractor : IAsyncDisposable
{
    /// <summary>Gets the active OCR extraction runtime badge.</summary>
    WhisperActiveRuntime ActiveRuntime { get; }

    /// <summary>Scans burned-in subtitles inside the specified media window and coalesces matching consecutive frames.</summary>
    Task<OcrChunkExtractionResult> ExtractCuesFromChunkAsync(
        string mediaPath,
        TimeSpan chunkStart,
        TimeSpan chunkDuration,
        bool isFinalChunk,
        CancellationToken ct = default);
}
