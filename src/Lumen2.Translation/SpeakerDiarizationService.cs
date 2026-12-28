using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lumen2.Core.Models;

namespace Lumen2.Translation;

public interface ISpeakerDiarizer
{
    bool IsAvailable { get; }
    Task<IReadOnlyList<SpeakerTurn>> DiarizeAsync(string audioPath, CancellationToken ct = default);
}

public sealed class AudioCppVulkanDiarizer : ISpeakerDiarizer
{
    public const string BackendName = "AudioCpp Vulkan (nemotron_3_diar)";
    private readonly string? _executable;
    private readonly string? _model;
    private readonly string? _ffmpeg = FfmpegAudioExtractor.FindFfmpegExecutable();

    public AudioCppVulkanDiarizer(string? configuredPath = null, string? modelDirectory = null)
    {
        _executable = AudioCppLocator.FindExecutable(configuredPath);
        _model = AudioCppLocator.FindDiarizationModel(configuredPath, modelDirectory is null ? null : [modelDirectory]);
    }

    public bool IsAvailable => _executable is not null && _model is not null && _ffmpeg is not null;

    public static IReadOnlyList<string> BuildArguments(string modelPath, string backend, string wav16kPath, string device = "0") =>
        ["--task", "diar", "--family", "nemotron_3_diar", "--model", modelPath, "--backend", backend,
         ..(backend.Equals("vulkan", StringComparison.OrdinalIgnoreCase) ? new[] { "--device", device } : []),
         "--audio", wav16kPath, "--json"];

    public static IReadOnlyList<SpeakerTurn> ParseSpeakerTurnsOutput(string stdout, double sampleRateHz = 16000.0)
    {
        const string prefix = "speaker_turns=";
        if (string.IsNullOrWhiteSpace(stdout) || !double.IsFinite(sampleRateHz) || sampleRateHz <= 0) return [];
        using var reader = new StringReader(stdout);
        while (reader.ReadLine()?.Trim() is { } line)
        {
            if (!line.StartsWith(prefix, StringComparison.Ordinal)) continue;
            try
            {
                using var json = JsonDocument.Parse(line[prefix.Length..]);
                if (json.RootElement.ValueKind != JsonValueKind.Array) return [];
                var turns = new List<SpeakerTurn>();
                foreach (var item in json.RootElement.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object ||
                        !item.TryGetProperty("start_sample", out var from) || from.ValueKind != JsonValueKind.Number || !from.TryGetInt64(out long start) ||
                        !item.TryGetProperty("end_sample", out var to) || to.ValueKind != JsonValueKind.Number || !to.TryGetInt64(out long end) ||
                        !item.TryGetProperty("speaker_id", out var speaker) || speaker.ValueKind != JsonValueKind.String ||
                        start < 0 || end <= start) return [];
                    string id = speaker.GetString()!.Trim();
                    if (id.Length == 0) return [];
                    if (id.StartsWith("speaker_", StringComparison.OrdinalIgnoreCase) && id.Length > 8 && id[8..].All(char.IsAsciiDigit))
                        id = "spk" + id[8..];
                    turns.Add(new(start / sampleRateHz, end / sampleRateHz, id));
                }
                return turns.OrderBy(t => t.StartSeconds).ThenBy(t => t.EndSeconds).ToArray();
            }
            catch (JsonException) { return []; }
        }
        return [];
    }

    public async Task<IReadOnlyList<SpeakerTurn>> DiarizeAsync(string audioPath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsAvailable) return [];
        string wav = Path.Combine(Path.GetTempPath(), $"lumen-diar-{Guid.NewGuid():N}.wav");
        try
        {
            var conversion = await AudioCppProcess.RunAsync(_ffmpeg!,
                ["-y", "-v", "error", "-i", audioPath, "-vn", "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le", wav], "cpu", ct).ConfigureAwait(false);
            if (conversion.ExitCode != 0) return [];
            var result = await Run("vulkan").ConfigureAwait(false);
            if (result.ExitCode != 0 && !ct.IsCancellationRequested)
                result = await Run("cpu").ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return result.ExitCode == 0 ? ParseSpeakerTurnsOutput(result.Output) : [];
        }
        finally
        {
            try { File.Delete(wav); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        Task<(int ExitCode, string Output, string Error)> Run(string backend) =>
            AudioCppProcess.RunAsync(_executable!, BuildArguments(_model!, backend, wav), backend, ct);
    }
}

internal static class AudioCppProcess
{
    internal static async Task<(int ExitCode, string Output, string Error)> RunAsync(
        string executable, IReadOnlyList<string> arguments, string backend, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string arg in arguments) info.ArgumentList.Add(arg);
        foreach (var pair in AudioCppVulkanSeparator.BuildEnvironmentVariables(backend)) info.Environment[pair.Key] = pair.Value;
        using var process = Process.Start(info) ?? throw new InvalidOperationException($"Failed to start {executable}.");
        using var registration = ct.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        });
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await Task.WhenAll(output, error, process.WaitForExitAsync()).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return (process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
    }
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
    public SpeakerDiarizationService(ISpeakerDiarizer? acoustic = null)
    {
        _acoustic = acoustic ?? new AudioCppVulkanDiarizer();
        if (acoustic is null && !_acoustic.IsAvailable && new SherpaOnnxDiarizer() is { IsAvailable: true } fallback)
            _acoustic = fallback;
    }
    internal string BackendName => _acoustic is AudioCppVulkanDiarizer ? AudioCppVulkanDiarizer.BackendName : "Sherpa ONNX";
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
