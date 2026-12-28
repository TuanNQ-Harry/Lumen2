using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using Lumen2.Core.Models;

namespace Lumen2.Translation;

public enum DiagnosticProbeStatus { Ok = 0, Warning = 1, Missing = 2, Error = 3 }

public sealed record DiagnosticProbeItem(string Category, string Name, DiagnosticProbeStatus Status, string Value, string Detail);

public sealed record StudioDiagnosticsReport(DateTimeOffset GeneratedUtc, IReadOnlyList<DiagnosticProbeItem> Items, double FreeRamGb, double TotalRamGb)
{
    public string FormatAsText()
    {
        var builder = new StringBuilder();
        builder.AppendLine($"Generated UTC: {GeneratedUtc:O}");
        builder.AppendLine($"RAM: {FreeRamGb.ToString("0.00", CultureInfo.InvariantCulture)} / {TotalRamGb.ToString("0.00", CultureInfo.InvariantCulture)} GB free/total");
        foreach (var item in Items)
            builder.AppendLine($"[{item.Status}] {item.Category} / {item.Name}: {item.Value} — {item.Detail}");
        return builder.ToString();
    }
}

/// <summary>Non-blocking, best-effort probes for the Studio diagnostics panel.</summary>
public sealed class StudioDiagnosticsProbeService
{
    private readonly Func<WhisperModelManager> _whisperFactory;
    private readonly Func<OcrModelManager> _ocrFactory;
    private readonly Func<(double FreeGb, double TotalGb)> _ramProbe;
    private readonly Func<string, TimeSpan, bool> _tcpProbe;

    public StudioDiagnosticsProbeService(
        Func<WhisperModelManager>? whisperFactory = null,
        Func<OcrModelManager>? ocrFactory = null,
        Func<(double FreeGb, double TotalGb)>? ramProbe = null,
        Func<string, TimeSpan, bool>? tcpProbe = null)
    {
        _whisperFactory = whisperFactory ?? (() => new WhisperModelManager());
        _ocrFactory = ocrFactory ?? (() => new OcrModelManager());
        _ramProbe = ramProbe ?? ProbeRam;
        _tcpProbe = tcpProbe ?? ProbeTcp;
    }

    public static DiagnosticProbeStatus EvaluateMemoryStatus(double freeGb, double totalGb) => freeGb < 4.0 ? DiagnosticProbeStatus.Warning : DiagnosticProbeStatus.Ok;

    public static int CountConfiguredKeys(string? rawKeys) => string.IsNullOrWhiteSpace(rawKeys)
        ? 0
        : rawKeys.Split(new[] { ',', ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length;

    public Task<StudioDiagnosticsReport> RunAllProbesAsync(AppConfig config, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        return Task.Run(() => RunAllProbes(config, ct), ct);
    }

    private StudioDiagnosticsReport RunAllProbes(AppConfig config, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var items = new List<DiagnosticProbeItem>();
        (double freeGb, double totalGb) = _ramProbe();
        var ramStatus = IsLocalTts(config) ? EvaluateMemoryStatus(freeGb, totalGb) : DiagnosticProbeStatus.Ok;
        items.Add(new("System", "RAM", ramStatus, $"{freeGb:0.00}/{totalGb:0.00} GB", ramStatus == DiagnosticProbeStatus.Warning && IsLocalTts(config) ? "Below 4 GB free for local TTS" : "Available memory probe completed"));
        AddFileProbe(items, "Media Tools", "ffmpeg", FfmpegAudioExtractor.FindFfmpegExecutable());
        AddFileProbe(items, "Media Tools", "ffprobe", FindExecutable("ffprobe.exe"));
        var whisper = _whisperFactory();
        foreach (var model in WhisperModelManager.GetCatalog())
        {
            bool installed = Safe(() => whisper.IsModelInstalled(model.FileName));
            items.Add(new("Models", $"Whisper {model.FileName}", installed ? DiagnosticProbeStatus.Ok : DiagnosticProbeStatus.Missing, installed ? "Installed" : "Missing", installed ? "Catalog model available" : "Install from Translation settings"));
        }
        bool vad = Safe(whisper.IsVadModelInstalled);
        items.Add(new("Models", "VAD", vad ? DiagnosticProbeStatus.Ok : DiagnosticProbeStatus.Missing, vad ? "Installed" : "Missing", "Silero VAD model"));
        var ocr = _ocrFactory();
        bool ocrInstalled = Safe(() => ocr.IsModelPackInstalled(config.TranslationSourceLanguage));
        items.Add(new("Models", "OCR", ocrInstalled ? DiagnosticProbeStatus.Ok : DiagnosticProbeStatus.Missing, ocrInstalled ? "Installed" : "Missing", config.TranslationSourceLanguage));
        int llmKeys = CountConfiguredKeys(config.TranslationLlmKey);
        items.Add(new("Stage-2 LLM", "Endpoint", string.IsNullOrWhiteSpace(config.TranslationLlmEndpoint) ? DiagnosticProbeStatus.Missing : DiagnosticProbeStatus.Ok, string.IsNullOrWhiteSpace(config.TranslationLlmEndpoint) ? "Not configured" : "Configured", "Endpoint value is not displayed"));
        items.Add(new("Stage-2 LLM", "Model", string.IsNullOrWhiteSpace(config.TranslationLlmModel) ? DiagnosticProbeStatus.Missing : DiagnosticProbeStatus.Ok, string.IsNullOrWhiteSpace(config.TranslationLlmModel) ? "Not configured" : config.TranslationLlmModel, "Model name"));
        items.Add(new("Stage-2 LLM", "Keys", llmKeys > 0 ? DiagnosticProbeStatus.Ok : DiagnosticProbeStatus.Missing, $"{llmKeys} key(s)", "Key values are redacted"));
        items.Add(new("Dubbing Backends", "EdgeWs", DiagnosticProbeStatus.Ok, "Built-in WebSocket TTS", "Available"));
        int geminiKeys = Math.Max(llmKeys, CountConfiguredKeys(Environment.GetEnvironmentVariable("GEMINI_API_KEY")));
        items.Add(new("Dubbing Backends", "GeminiTts", geminiKeys > 0 ? DiagnosticProbeStatus.Ok : DiagnosticProbeStatus.Missing, $"{geminiKeys} key(s)", "Key values are redacted"));
        bool openAi = !string.IsNullOrWhiteSpace(config.DubbingOpenAiCompatEndpoint) && Safe(() => _tcpProbe(config.DubbingOpenAiCompatEndpoint, TimeSpan.FromMilliseconds(350)));
        items.Add(new("Dubbing Backends", "OpenAiCompat", openAi ? DiagnosticProbeStatus.Ok : DiagnosticProbeStatus.Warning, openAi ? "Listening" : "Unreachable", openAi ? "Endpoint reachable" : "Will auto-fall back to EdgeWs"));
        var vie = new LocalPythonTtsProvider(LocalPythonTtsEngine.VieNeu);
        items.Add(new("Dubbing Backends", "VieNeuLocal", vie.IsAvailable && Directory.Exists(LocalPythonTtsProvider.DefaultEspeakDirectory) ? DiagnosticProbeStatus.Ok : DiagnosticProbeStatus.Missing, vie.IsAvailable ? "Available" : "Missing", "Python, reference audio, and eSpeak NG are required"));
        var vox = new VoxCpm2CliTtsProvider();
        items.Add(new("Dubbing Backends", "VoxCpm2Local", vox.IsAvailable ? DiagnosticProbeStatus.Ok : DiagnosticProbeStatus.Missing, vox.IsAvailable ? "Available" : "Missing", "Pre-process recommended"));
        var chatter = new LocalPythonTtsProvider(LocalPythonTtsEngine.Chatterbox);
        bool chatterLanguage = LocalPythonTtsProvider.SupportsLanguage(LocalPythonTtsEngine.Chatterbox, config.TranslationTargetLanguage);
        items.Add(new("Dubbing Backends", "ChatterboxLocal", chatter.IsAvailable && chatterLanguage ? DiagnosticProbeStatus.Ok : chatterLanguage ? DiagnosticProbeStatus.Missing : DiagnosticProbeStatus.Warning, chatter.IsAvailable ? "Available" : "Missing", chatterLanguage ? "Python and reference audio are required" : "Vietnamese is not supported"));
        IVocalSeparator? separator = ExternalVocalSeparator.CreateDefault(config.DubbingVocalSeparatorPath);
        bool explicitSeparator = !string.IsNullOrWhiteSpace(config.DubbingVocalSeparatorPath);
        items.Add(new("Studio Add-ons", "Vocal Separator", separator is not null ? DiagnosticProbeStatus.Ok : explicitSeparator ? DiagnosticProbeStatus.Error : DiagnosticProbeStatus.Warning, separator?.BackendName ?? "None installed (ducking fallback)", separator is not null ? "Available" : explicitSeparator ? "Configured separator was not found" : "None installed (ducking fallback)"));
        var diarizer = new SpeakerDiarizationService();
        bool acoustic = diarizer.IsAcousticAvailable;
        items.Add(new("Studio Add-ons", "Acoustic Diarizer", acoustic ? DiagnosticProbeStatus.Ok : DiagnosticProbeStatus.Warning, acoustic ? diarizer.BackendName : "Missing", acoustic ? "Ready" : "Inline LLM tag fallback"));
        return new StudioDiagnosticsReport(DateTimeOffset.UtcNow, items, freeGb, totalGb);
    }

    private static bool IsLocalTts(AppConfig config) => config.DubbingBackend is "VieNeuLocal" or "VoxCpm2Local";
    private static void AddFileProbe(List<DiagnosticProbeItem> items, string category, string name, string? path) => items.Add(new(category, name, path is null ? DiagnosticProbeStatus.Missing : DiagnosticProbeStatus.Ok, path is null ? "Missing" : "Found", path is null ? "Executable not found" : "Executable available"));
    private static bool Safe(Func<bool> probe) { try { return probe(); } catch { return false; } }
    private static string? FindExecutable(string name)
    {
        string? path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(path)) return null;
        return path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x => Path.Combine(x.Trim('"'), name)).FirstOrDefault(File.Exists);
    }
    private static (double FreeGb, double TotalGb) ProbeRam()
    {
        var info = GC.GetGCMemoryInfo();
        double total = info.TotalAvailableMemoryBytes / 1073741824d;
        double free = Math.Max(0, (info.TotalAvailableMemoryBytes - info.TotalCommittedBytes) / 1073741824d);
        return (free, total);
    }
    private static bool ProbeTcp(string endpoint, TimeSpan timeout)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Host.Length == 0) return false;
        int port = uri.Port > 0 ? uri.Port : uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? 443 : 80;
        using var client = new TcpClient();
        try { client.ConnectAsync(uri.Host, port).Wait(timeout); return client.Connected; } catch { return false; }
    }
}
