namespace Lumen2.Core.Models;

/// <summary>
/// Immutable live-translated subtitle cue rendered via native libmpv ASS overlay.
/// </summary>
public sealed record TranslatedCue(
    TimeSpan Start,
    TimeSpan End,
    string EnglishText,
    string? RawChineseText = null,
    string? SpeakerId = null)
{
    /// <summary>Optional source-language text retained for untranslated-cue detection.</summary>
    public string? SourceText => RawChineseText;
    /// <summary>
    /// Display duration of the cue.
    /// </summary>
    public TimeSpan Duration => End > Start ? End - Start : TimeSpan.Zero;

    /// <summary>
    /// Returns true if <paramref name="position"/> falls inside [Start, End).
    /// </summary>
    public bool Contains(TimeSpan position) => position >= Start && position < End;
}

/// <summary>
/// Metadata describing an offline Whisper translation model option.
/// </summary>
public sealed record TranslationModelOption(
    string FileName,
    string DisplayName,
    string Description,
    long ApproximateSizeBytes,
    bool IsRecommended = false)
{
    public const string DefaultModelFileName = "ggml-medium-q5_0.bin";
    public const string FallbackModelFileName = "ggml-base.bin";
    public const string LargeModelFileName = "ggml-large-v3-q5_0.bin";
    public const string VadModelFileName = "ggml-silero-v6.2.0.bin";

    /// <summary>
    /// Supported Whisper GGML models suitable for ZH-to-EN translation within 4 GB VRAM.
    /// </summary>
    public static IReadOnlyList<TranslationModelOption> Catalog { get; } =
    [
        new TranslationModelOption(
            FallbackModelFileName,
            "Whisper Base (Fast / Light)",
            "Fastest inference and smallest footprint (~148 MB). Good fallback on CPU or low VRAM.",
            147_951_465L,
            IsRecommended: false),
        new TranslationModelOption(
            DefaultModelFileName,
            "Whisper Medium Q5_0 (Recommended)",
            "Balanced Chinese-to-English accuracy and latency for 4 GB Vulkan GPUs.",
            539_000_000L,
            IsRecommended: true),
        new TranslationModelOption(
            LargeModelFileName,
            "Whisper Large-v3 Q5_0 (Highest Accuracy)",
            "Highest ZH-to-EN translation quality within 4 GB VRAM; slower per chunk.",
            1_080_000_000L,
            IsRecommended: false)
    ];
}
