using System.Text.RegularExpressions;
using Lumen2.Core.Models;

namespace Lumen2.Translation;

public interface ISpeakerDiarizer
{
    bool IsAvailable { get; }
    Task<IReadOnlyList<SpeakerTurn>> DiarizeAsync(string audioPath, CancellationToken ct = default);
}

public sealed class SherpaOnnxDiarizer : ISpeakerDiarizer
{
    public SherpaOnnxDiarizer(string? rootDirectory = null)
    {
        RootDirectory = rootDirectory ?? AppContext.BaseDirectory;
        IsAvailable = File.Exists(Path.Combine(RootDirectory, "python.exe")) &&
            File.Exists(Path.Combine(RootDirectory, "scripts", "diarize_speakers_sherpa.py")) &&
            (File.Exists(Path.Combine(RootDirectory, "seg_model.onnx")) || File.Exists(Path.Combine(RootDirectory, "models", "seg_model.onnx"))) &&
            (File.Exists(Path.Combine(RootDirectory, "3dspeaker_speech_eres2net_large_sv_zh-cn_3dspeaker_16k.onnx")) || File.Exists(Path.Combine(RootDirectory, "nemo_en_titanet_small.onnx")));
    }
    public string RootDirectory { get; }
    public bool IsAvailable { get; }
    public Task<IReadOnlyList<SpeakerTurn>> DiarizeAsync(string audioPath, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<SpeakerTurn>>(Array.Empty<SpeakerTurn>());
}

public sealed class SpeakerDiarizationService
{
    private static readonly Regex Tag = new(@"^\s*\[(?<speaker>spk\d+|s\d+)(?:\|(?<gender>[MF]))?\]\s*", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private readonly ISpeakerDiarizer? _acoustic;
    public SpeakerDiarizationService(ISpeakerDiarizer? acoustic = null) => _acoustic = acoustic ?? new SherpaOnnxDiarizer();
    public bool IsAcousticAvailable => _acoustic?.IsAvailable == true;
    public Task<IReadOnlyList<SpeakerTurn>> DiarizeAsync(string audioPath, CancellationToken ct = default) =>
        _acoustic is { IsAvailable: true } ? _acoustic.DiarizeAsync(audioPath, ct) : Task.FromResult<IReadOnlyList<SpeakerTurn>>(Array.Empty<SpeakerTurn>());

    public static (string CleanText, string? SpeakerId, string? GenderHint) ParseInlineSpeakerTag(string text)
    {
        text ??= string.Empty;
        Match match = Tag.Match(text);
        if (!match.Success) return (text.Trim(), null, null);
        string speaker = match.Groups["speaker"].Value.ToLowerInvariant();
        if (speaker.StartsWith('s') && !speaker.StartsWith("spk", StringComparison.Ordinal)) speaker = "spk" + speaker[1..];
        string? gender = match.Groups["gender"].Success ? match.Groups["gender"].Value.ToUpperInvariant() : null;
        return (text[match.Length..].Trim(), speaker, gender);
    }

    public static IReadOnlyList<TranslatedCue> ApplyInlineSpeakerTags(IReadOnlyList<TranslatedCue> cues)
    {
        ArgumentNullException.ThrowIfNull(cues);
        return cues.Select(c => { var parsed = ParseInlineSpeakerTag(c.EnglishText); return c with { EnglishText = parsed.CleanText, SpeakerId = parsed.SpeakerId ?? c.SpeakerId }; }).ToArray();
    }

    public static IReadOnlyDictionary<string, string> InferSpeakerHintsFromTags(IReadOnlyList<TranslatedCue> cues)
    {
        ArgumentNullException.ThrowIfNull(cues); var hints = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var cue in cues) { var parsed = ParseInlineSpeakerTag(cue.EnglishText); if (parsed.SpeakerId is not null && parsed.GenderHint is not null) hints[parsed.SpeakerId] = parsed.GenderHint; }
        return hints;
    }
}
