using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Lumen2.Translation;

/// <summary>Local Python model used by a persistent TTS worker.</summary>
public enum LocalPythonTtsEngine
{
    /// <summary>Uses the VieNeu Vietnamese voice-cloning model.</summary>
    VieNeu = 0,
    /// <summary>Uses the Chatterbox multilingual voice-cloning model.</summary>
    Chatterbox = 1
}

/// <summary>Provides local Python-backed TTS while keeping its model loaded for the provider lifetime.</summary>
public sealed class LocalPythonTtsProvider : IDubbingTtsProvider
{
    public static readonly IReadOnlySet<string> ChatterboxSupportedLanguages = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "ar", "da", "de", "el", "en", "es", "fi", "fr", "he", "hi", "it", "ja", "ko", "ms", "nl", "no", "pl", "pt", "ru", "sv", "sw", "tr", "zh" };
    private const string ProtocolMarker = "LUMEN2_TTS_JSON:";
    private const int MaxCapturedStderrBytes = 4 * 1024;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Process? _worker;
    private StreamWriter? _workerInput;
    private Task? _stderrTask;
    private StringBuilder? _stderrTail;
    private int _disposed;

    /// <summary>Default VieNeu Python executable.</summary>
    public const string DefaultVieNeuPythonPath = @"C:\Users\quoct\.gemini\PROJECTS\ocado-video-engine\.venv-vieneu\Scripts\python.exe";
    /// <summary>Default Chatterbox Python executable.</summary>
    public const string DefaultChatterboxPythonPath = @"C:\Users\quoct\.gemini\PROJECTS\ocado-video-engine\.venv-chatterbox\Scripts\python.exe";
    /// <summary>Default voice-reference WAV.</summary>
    public const string DefaultReferenceAudioPath = @"C:\Users\quoct\.gemini\PROJECTS\ocado-video-engine\refs\v2_studio\locked\vi_calm_48k.wav";
    /// <summary>Fallback voice-reference WAV.</summary>
    public const string FallbackReferenceAudioPath = @"C:\Users\quoct\.gemini\PROJECTS\ocado-video-engine\refs\my_voice_ref_6s.wav";
    /// <summary>Default eSpeak NG installation directory.</summary>
    public const string DefaultEspeakDirectory = @"C:\Program Files\eSpeak NG";

    /// <summary>Creates a local Python TTS provider.</summary>
    public LocalPythonTtsProvider(
        LocalPythonTtsEngine engine,
        string? pythonExecutablePath = null,
        string? defaultReferenceAudioPath = null,
        TimeSpan? requestTimeout = null)
    {
        Engine = engine;
        PythonExecutablePath = string.IsNullOrWhiteSpace(pythonExecutablePath)
            ? engine == LocalPythonTtsEngine.VieNeu ? DefaultVieNeuPythonPath : DefaultChatterboxPythonPath
            : pythonExecutablePath;
        DefaultReferenceAudioPathResolved = ResolveReferenceAudioPath(defaultReferenceAudioPath);
        RequestTimeout = requestTimeout ?? TimeSpan.FromSeconds(180);
    }

    /// <summary>Gets the selected local Python engine.</summary>
    public LocalPythonTtsEngine Engine { get; }
    /// <inheritdoc />
    public string BackendName => Engine == LocalPythonTtsEngine.VieNeu ? "VieNeuLocal" : "ChatterboxLocal";
    /// <summary>Gets the configured Python executable path.</summary>
    public string PythonExecutablePath { get; }
    /// <summary>Gets the first existing configured voice-reference path.</summary>
    public string DefaultReferenceAudioPathResolved { get; }
    /// <summary>Gets or sets the maximum duration of one synthesis request.</summary>
    public TimeSpan RequestTimeout { get; set; }
    /// <inheritdoc />
    public bool IsAvailable => File.Exists(PythonExecutablePath) &&
        !string.IsNullOrEmpty(DefaultReferenceAudioPathResolved) && File.Exists(DefaultReferenceAudioPathResolved);

    public static bool SupportsLanguage(LocalPythonTtsEngine engine, string? targetLanguage)
    {
        if (engine == LocalPythonTtsEngine.VieNeu) return true;
        string baseTag = targetLanguage?.Trim().Split('-', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "en";
        return ChatterboxSupportedLanguages.Contains(baseTag);
    }

    /// <summary>Builds the self-contained persistent Python worker script.</summary>
    internal static string BuildWorkerScript(LocalPythonTtsEngine engine)
    {
        string setup = engine == LocalPythonTtsEngine.VieNeu
            ? "espeak=r'C:\\Program Files\\eSpeak NG'; p=os.environ.get('PATH',''); os.environ['PATH']=espeak+os.pathsep+p if os.path.isdir(espeak) else p; os.environ['PHONEMIZER_ESPEAK_LIBRARY']=os.path.join(espeak,'libespeak-ng.dll'); from vieneu import Vieneu; model=Vieneu()"
            : "import torch,torchaudio as ta; torch.backends.mkldnn.enabled=False; from chatterbox.mtl_tts import ChatterboxMultilingualTTS; model=ChatterboxMultilingualTTS.from_pretrained(device='cpu')";
        string inference = engine == LocalPythonTtsEngine.VieNeu
            ? "audio=model.infer(text=req['text'],ref_audio=req['ref_audio'],denoise=False); model.save(audio,req['output'])"
            : "wav=model.generate(text=req['text'],language_id=(req.get('language') or 'pl').split('-')[0].lower(),audio_prompt_path=req['ref_audio'],exaggeration=0.45,cfg_weight=0.5); ta.save(req['output'],wav,model.sr)";
        return string.Join(Environment.NewLine, new[]
        {
            "import sys,json,os",
            $"M='{ProtocolMarker}'",
            "def emit(x):",
            " sys.stdout.write(M+json.dumps(x,ensure_ascii=False,separators=(',',':'))+'\\n'); sys.stdout.flush()",
            "try:",
            $" {setup}",
            " emit({'ready':True})",
            " for line in sys.stdin:",
            "  try:",
            "   req=json.loads(line)",
            "   if req.get('cmd')=='quit': break",
            $"   {inference}",
            "   emit({'ok':True,'path':req['output']})",
            "  except Exception as e: emit({'ok':False,'error':str(e)})",
            "except Exception as e:",
            " emit({'ready':False,'error':str(e)})"
        });
    }

    /// <summary>Serializes one worker request as a JSON line.</summary>
    internal static string SerializeRequestJson(string text, string outputPath, string refAudioPath, string languageCode) =>
        JsonSerializer.Serialize(new { text, output = outputPath, ref_audio = refAudioPath, language = languageCode });

    /// <summary>Parses a marked worker response and ignores ordinary library chatter.</summary>
    internal static bool TryParseResponseLine(string line, out bool ok, out string? error, out bool ready)
    {
        ok = false;
        error = null;
        ready = false;
        if (!line.StartsWith(ProtocolMarker, StringComparison.Ordinal)) return false;
        try
        {
            using var document = JsonDocument.Parse(line[ProtocolMarker.Length..]);
            var root = document.RootElement;
            if (root.TryGetProperty("ready", out var readyProperty)) ready = readyProperty.GetBoolean();
            if (root.TryGetProperty("ok", out var okProperty)) ok = okProperty.GetBoolean();
            if (root.TryGetProperty("error", out var errorProperty)) error = errorProperty.GetString();
            return true;
        }
        catch (JsonException)
        {
            error = "Worker returned malformed JSON.";
            return true;
        }
    }

    /// <summary>Creates process settings for the persistent worker.</summary>
    internal static ProcessStartInfo CreateStartInfo(LocalPythonTtsEngine engine, string pythonPath, string scriptPath, string? espeakDir = null)
    {
        var info = new ProcessStartInfo
        {
            FileName = pythonPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        info.ArgumentList.Add(scriptPath);
        info.Environment["PYTHONUTF8"] = "1";
        info.Environment["PYTHONIOENCODING"] = "utf-8";
        if (engine == LocalPythonTtsEngine.VieNeu && !string.IsNullOrWhiteSpace(espeakDir) && Directory.Exists(espeakDir))
        {
            var path = info.Environment.TryGetValue("PATH", out var currentPath) ? currentPath : Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            info.Environment["PATH"] = espeakDir + Path.PathSeparator + path;
            info.Environment["PHONEMIZER_ESPEAK_LIBRARY"] = Path.Combine(espeakDir, "libespeak-ng.dll");
        }
        return info;
    }

    /// <inheritdoc />
    public async Task<DubbedClip> SynthesizeAsync(DubbingOptions options, string outputPath, CancellationToken ct = default)
    {
        if (options is null || string.IsNullOrWhiteSpace(options.Text)) throw new ArgumentException("Text is required.", nameof(options));
        if (string.IsNullOrWhiteSpace(outputPath)) throw new ArgumentException("Output path is required.", nameof(outputPath));
        if (!SupportsLanguage(Engine, options.TargetLanguage))
            throw new NotSupportedException($"{BackendName} does not support target language '{options.TargetLanguage}'. Use EdgeWs, GeminiTts, or VieNeuLocal for Vietnamese.");
        if (!File.Exists(PythonExecutablePath)) throw new InvalidOperationException($"{BackendName} is unavailable. Missing Python executable: '{PythonExecutablePath}'.");
        if (string.IsNullOrEmpty(DefaultReferenceAudioPathResolved) || !File.Exists(DefaultReferenceAudioPathResolved)) throw new InvalidOperationException($"{BackendName} is unavailable. Missing reference WAV.");

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            using var timeoutCts = new CancellationTokenSource(RequestTimeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
            var token = linkedCts.Token;
            string fullOutputPath = Path.GetFullPath(outputPath);
            string directory = Path.GetDirectoryName(fullOutputPath) ?? Directory.GetCurrentDirectory();
            Directory.CreateDirectory(directory);
            string tempPath = Path.Combine(directory, $".{Path.GetFileName(fullOutputPath)}.{Guid.NewGuid():N}.tmp.wav");
            string? presetPath = string.IsNullOrWhiteSpace(options.VoiceId) ? null : VoiceCatalog.ResolveStudioPresetPath(options.VoiceId);
            string refAudio = !string.IsNullOrWhiteSpace(options.ReferenceAudioPath) && File.Exists(options.ReferenceAudioPath)
                ? options.ReferenceAudioPath
                : presetPath is not null && File.Exists(presetPath) ? presetPath : DefaultReferenceAudioPathResolved;
            try
            {
                await EnsureWorkerAsync(token).ConfigureAwait(false);
                await _workerInput!.WriteLineAsync(SerializeRequestJson(options.Text, tempPath, refAudio, options.TargetLanguage)).WaitAsync(token).ConfigureAwait(false);
                while (await _worker!.StandardOutput.ReadLineAsync(token).ConfigureAwait(false) is { } line)
                {
                    if (!TryParseResponseLine(line, out var ok, out var error, out _)) continue;
                    if (!ok) throw new InvalidOperationException($"{BackendName} worker failed: {AppendLowRamHint(error ?? "unknown error")}");
                    if (!File.Exists(tempPath)) throw new InvalidOperationException($"{BackendName} completed without creating an output WAV file.");
                    File.Move(tempPath, fullOutputPath, true);
                    return new DubbedClip(fullOutputPath, VoxCpm2CliTtsProvider.EstimateWavDuration(fullOutputPath, options.Text), BackendName, BackendName, [], false);
                }

                throw new InvalidOperationException($"{BackendName} worker exited before returning a response." + FormatStderr());
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeoutCts.IsCancellationRequested)
            {
                await StopWorkerAsync().ConfigureAwait(false);
                throw new TimeoutException($"{BackendName} synthesis exceeded the {RequestTimeout.TotalSeconds:0.#}-second timeout.");
            }
            catch
            {
                await StopWorkerAsync().ConfigureAwait(false);
                throw;
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch (IOException) { }
            }
        }
        finally { _gate.Release(); }
    }

    private async Task EnsureWorkerAsync(CancellationToken ct)
    {
        if (_worker is { HasExited: false } && _workerInput is not null) return;
        await StopWorkerAsync().ConfigureAwait(false);
        string directory = Path.Combine(Path.GetTempPath(), "Lumen2");
        Directory.CreateDirectory(directory);
        string scriptPath = Path.Combine(directory, $"{BackendName.ToLowerInvariant()}_worker.py");
        string tempScriptPath = $"{scriptPath}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tempScriptPath, BuildWorkerScript(Engine), new UTF8Encoding(false));
        File.Move(tempScriptPath, scriptPath, true);
        var process = new Process { StartInfo = CreateStartInfo(Engine, PythonExecutablePath, scriptPath, DefaultEspeakDirectory) };
        if (!process.Start()) throw new InvalidOperationException($"Failed to start {BackendName} Python worker.");
        _worker = process;
        _workerInput = process.StandardInput;
        _workerInput.AutoFlush = true;
        _stderrTail = new StringBuilder();
        _stderrTask = DrainStderrAsync(process.StandardError, _stderrTail);
        while (await process.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (!TryParseResponseLine(line, out _, out var error, out var ready)) continue;
            if (ready) return;
            if (!string.IsNullOrWhiteSpace(error)) throw new InvalidOperationException($"{BackendName} worker failed to initialize: {AppendLowRamHint(error)}{FormatStderr()}");
        }
        throw new InvalidOperationException($"{BackendName} worker exited before becoming ready.{FormatStderr()}");
    }

    private static async Task DrainStderrAsync(StreamReader reader, StringBuilder tail)
    {
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            tail.Append(line).AppendLine();
            while (Encoding.UTF8.GetByteCount(tail.ToString()) > MaxCapturedStderrBytes)
                tail.Remove(0, Math.Max(1, tail.Length - MaxCapturedStderrBytes));
        }
    }

    private string FormatStderr() => _stderrTail is { Length: > 0 } ? $" stderr: {AppendLowRamHint(_stderrTail.ToString())}" : string.Empty;

    private static string AppendLowRamHint(string message) =>
        message.Contains("BFCArena", StringComparison.OrdinalIgnoreCase) || message.Contains("Failed to allocate", StringComparison.OrdinalIgnoreCase)
            ? $"{message} (low free RAM — close heavy apps and retry, or use EdgeWs/GeminiTts)" : message;

    private async Task StopWorkerAsync()
    {
        var worker = _worker;
        _worker = null;
        _workerInput = null;
        if (worker is null) return;
        try { if (!worker.HasExited) worker.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
        try { await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        try { if (_stderrTask is not null) await _stderrTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        worker.Dispose();
        _stderrTask = null;
    }

    private static string ResolveReferenceAudioPath(string? supplied)
    {
        foreach (var candidate in new[] { supplied, DefaultReferenceAudioPath, FallbackReferenceAudioPath })
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate)) return candidate;
        return string.Empty;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            try { if (_workerInput is not null && _worker is { HasExited: false }) await _workerInput.WriteLineAsync("{\"cmd\":\"quit\"}").ConfigureAwait(false); } catch { }
            await StopWorkerAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }
}
