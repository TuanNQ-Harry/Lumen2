using Lumen2.Core.Models;

namespace Lumen2.Translation;

public sealed record DubPackCueEntry(
    double StartSeconds,
    double EndSeconds,
    string TranslatedText,
    string? SourceText,
    string? ClipRelativePath,
    double ClipDurationSeconds);

public sealed record DubPackManifest(
    int SchemaVersion,
    string VideoFingerprint,
    string MediaFileName,
    long MediaLengthBytes,
    double DurationSeconds,
    string SourceLanguage,
    string TargetLanguage,
    string BackendName,
    string VoiceId,
    string ReferenceAudioPath,
    bool Completed,
    DateTimeOffset UpdatedUtc,
    IReadOnlyList<DubPackCueEntry> Cues,
    string? AutoGlossarySummary = null,
    string? VocalsRelativePath = null,
    string? InstrumentalRelativePath = null);
