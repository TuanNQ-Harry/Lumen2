using System.Diagnostics;

namespace Lumen2.Translation;

public abstract class ExternalSeparatorBase : IVocalSeparator
{
    protected ExternalSeparatorBase(string backendName) => BackendName = backendName;
    public string BackendName { get; }
    public abstract bool IsAvailable { get; }
    protected abstract string ExecutablePath { get; }
    protected abstract IReadOnlyList<string> BuildProcessArguments(string sourceAudioPath, string outputDirectory, bool cpu);

    public virtual async Task<VocalSeparationResult> SeparateAsync(string sourceAudioPath, string outputDirectory, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (!IsAvailable) throw new InvalidOperationException($"{BackendName} is not available.");
        Directory.CreateDirectory(outputDirectory);
        var started = Stopwatch.StartNew();
        progress?.Report($"Running {BackendName}");
        using var process = new Process { StartInfo = new ProcessStartInfo { FileName = ExecutablePath, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true } };
        foreach (string arg in BuildProcessArguments(sourceAudioPath, outputDirectory, false)) process.StartInfo.ArgumentList.Add(arg);
        process.StartInfo.Environment["GGML_VK_DISABLE_ASYNC"] = "1";
        process.StartInfo.Environment["GGML_VK_DISABLE_COOPMAT"] = "1";
        if (!process.Start()) throw new InvalidOperationException($"Failed to start {BackendName}.");
        Task<string> stdout = process.StandardOutput.ReadToEndAsync(ct);
        Task<string> stderr = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        string output = await stdout.ConfigureAwait(false);
        string error = await stderr.ConfigureAwait(false);
        if (process.ExitCode != 0) throw new InvalidOperationException(string.IsNullOrWhiteSpace(error) ? output : error);
        var stems = ExternalVocalSeparator.FindStemFiles(outputDirectory, sourceAudioPath) ?? throw new InvalidOperationException($"{BackendName} did not produce both stems.");
        return new VocalSeparationResult(stems.Vocals, stems.Instrumental, BackendName, started.Elapsed);
    }

    protected static string? FindExecutable(string fileName, string? configuredPath, string? adjacentDir = null)
    {
        IEnumerable<string> candidates = new[] { configuredPath, adjacentDir is null ? null : Path.Combine(adjacentDir, fileName), fileName }.Where(s => !string.IsNullOrWhiteSpace(s))!;
        foreach (string candidate in candidates)
        {
            try
            {
                if (Path.GetFileName(candidate).Equals(candidate, StringComparison.OrdinalIgnoreCase))
                {
                    string? path = Environment.GetEnvironmentVariable("PATH");
                    if (path is not null)
                    {
                        string? found = path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                            .Select(dir => Path.Combine(dir, candidate)).FirstOrDefault(File.Exists);
                        if (found is not null) return Path.GetFullPath(found);
                    }
                }
                if (File.Exists(candidate)) return Path.GetFullPath(candidate);
            }
            catch { }
        }
        return null;
    }
}

public sealed class AudioCppVulkanSeparator : ExternalSeparatorBase
{
    private readonly string? _executable;
    private readonly string? _model;
    private string Family => _model is not null && _model.Contains("bs-roformer", StringComparison.OrdinalIgnoreCase) ? "bs_roformer" : "mel_band_roformer";
    public AudioCppVulkanSeparator(string? configuredPath = null, string? modelDirectory = null)
        : base("AudioCpp Vulkan")
    {
        _executable = FindExecutable("audiocpp_cli.exe", configuredPath);
        string? exeDir = _executable is null ? null : Path.GetDirectoryName(_executable);
        string[] names = ["mel-band-roformer-q8_0.gguf", "bs-roformer-ep368-q8_0.gguf"];
        _model = (new[] { modelDirectory, @"H:\Models", exeDir }.Where(s => !string.IsNullOrWhiteSpace(s))
            .SelectMany(d => names.Select(n => Path.Combine(d!, n))).FirstOrDefault(File.Exists));
    }
    public override bool IsAvailable => _executable is not null && _model is not null;
    protected override string ExecutablePath => _executable!;
    protected override IReadOnlyList<string> BuildProcessArguments(string sourceAudioPath, string outputDirectory, bool cpu) => BuildArguments(Family, _model!, cpu ? "cpu" : "vulkan", sourceAudioPath, outputDirectory);
    public static IReadOnlyList<string> BuildArguments(string family, string modelPath, string backend, string sourceAudioPath, string outputDirectory) => ["--task", "sep", "--family", family, "--model", modelPath, "--backend", backend, "--audio", sourceAudioPath, "--out-dir", outputDirectory];
    public static IReadOnlyDictionary<string, string> BuildEnvironmentVariables(string backend) => string.Equals(backend, "vulkan", StringComparison.OrdinalIgnoreCase)
        ? new Dictionary<string, string>(StringComparer.Ordinal) { ["GGML_VK_DISABLE_ASYNC"] = "1", ["GGML_VK_DISABLE_COOPMAT"] = "1" } : new Dictionary<string, string>(StringComparer.Ordinal);
    public override async Task<VocalSeparationResult> SeparateAsync(string sourceAudioPath, string outputDirectory, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        try { return await RunAsync("vulkan", sourceAudioPath, outputDirectory, progress, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (AudioCppProcessExitException ex) when (ex.ExitCode != 0 && !ct.IsCancellationRequested)
        { return await RunAsync("cpu", sourceAudioPath, outputDirectory, progress, ct).ConfigureAwait(false); }
    }
    private async Task<VocalSeparationResult> RunAsync(string backend, string sourceAudioPath, string outputDirectory, IProgress<string>? progress, CancellationToken ct)
    {
        var started = Stopwatch.StartNew();
        try
        {
            Directory.CreateDirectory(outputDirectory); progress?.Report($"Running AudioCpp ({backend})");
            using var process = new Process { StartInfo = new ProcessStartInfo { FileName = _executable!, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true } };
            foreach (string arg in BuildArguments(Family, _model!, backend, sourceAudioPath, outputDirectory)) process.StartInfo.ArgumentList.Add(arg);
            foreach (var pair in BuildEnvironmentVariables(backend)) process.StartInfo.Environment[pair.Key] = pair.Value;
            if (!process.Start()) throw new InvalidOperationException("Failed to start audiocpp_cli.exe.");
            Task<string> stdout = process.StandardOutput.ReadToEndAsync(ct); Task<string> stderr = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct).ConfigureAwait(false); string o = await stdout; string e = await stderr;
            if (process.ExitCode != 0) throw new AudioCppProcessExitException(process.ExitCode, string.IsNullOrWhiteSpace(e) ? o : e);
            var stems = FindStems(outputDirectory, sourceAudioPath);
            if (stems is null) throw new InvalidOperationException("Vocal separator did not produce both stems.");
            return new VocalSeparationResult(stems.Value.Vocals, stems.Value.Instrumental, BackendName, started.Elapsed);
        }
        finally { started.Stop(); }
    }
    internal static (string Vocals, string Instrumental)? FindStems(string dir, string source) => ExternalVocalSeparator.FindStemFiles(dir, source);

    private sealed class AudioCppProcessExitException(int exitCode, string message) : InvalidOperationException(message)
    {
        public int ExitCode { get; } = exitCode;
    }
}

public sealed class Uvr6CliVocalSeparator : ExternalSeparatorBase
{
    private readonly string? _executable;
    public Uvr6CliVocalSeparator(string? configuredPath = null) : base("UVR6 CLI") => _executable = FindExecutable("UVR_CLI.exe", configuredPath);
    public override bool IsAvailable => _executable is not null;
    protected override string ExecutablePath => _executable!;
    protected override IReadOnlyList<string> BuildProcessArguments(string sourceAudioPath, string outputDirectory, bool cpu) => BuildArguments(sourceAudioPath, outputDirectory, useCpu: cpu);
    public static IReadOnlyList<string> BuildArguments(string sourceAudioPath, string outputDirectory, string modelName = "UVR-MDX-NET Inst HQ 5", bool useCpu = false) => ["separate", "--method", "mdx", "--model", modelName, "--format", "wav", "--output", outputDirectory, ..(useCpu ? ["--cpu"] : Array.Empty<string>()), sourceAudioPath];
    public override async Task<VocalSeparationResult> SeparateAsync(string sourceAudioPath, string outputDirectory, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var started = Stopwatch.StartNew(); Directory.CreateDirectory(outputDirectory); progress?.Report("Running UVR6 CLI");
        using var process = new Process { StartInfo = new ProcessStartInfo { FileName = _executable!, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true } };
        foreach (string arg in BuildArguments(sourceAudioPath, outputDirectory)) process.StartInfo.ArgumentList.Add(arg);
        if (!process.Start()) throw new InvalidOperationException("Failed to start UVR_CLI.exe.");
        Task<string> stdout = process.StandardOutput.ReadToEndAsync(ct); Task<string> stderr = process.StandardError.ReadToEndAsync(ct); await process.WaitForExitAsync(ct); string o = await stdout; string e = await stderr;
        if (process.ExitCode != 0) throw new InvalidOperationException(string.IsNullOrWhiteSpace(e) ? o : e);
        var stems = ExternalVocalSeparator.FindStemFiles(outputDirectory, sourceAudioPath) ?? throw new InvalidOperationException("UVR did not produce both stems.");
        return new VocalSeparationResult(stems.Vocals, stems.Instrumental, BackendName, started.Elapsed);
    }
}

public sealed class SherpaOnnxVocalSeparator : ExternalSeparatorBase
{
    private readonly string? _python, _script, _model;
    public SherpaOnnxVocalSeparator(string? pythonPath = null, string? scriptPath = null, string? modelPath = null) : base("Sherpa ONNX")
    {
        _python = FindExecutable("python.exe", pythonPath);
        _script = scriptPath is not null && File.Exists(scriptPath) ? Path.GetFullPath(scriptPath) : Path.Combine(AppContext.BaseDirectory, "scripts", "separate_vocals_sherpa.py");
        _model = modelPath is not null && File.Exists(modelPath) ? Path.GetFullPath(modelPath) : Path.Combine(AppContext.BaseDirectory, "UVR-MDX-NET-Inst_HQ_4.onnx");
    }
    public override bool IsAvailable => _python is not null && File.Exists(_script) && File.Exists(_model);
    protected override string ExecutablePath => _python!;
    protected override IReadOnlyList<string> BuildProcessArguments(string sourceAudioPath, string outputDirectory, bool cpu) => [ _script!, "--model", _model!, "--input", sourceAudioPath, "--output", outputDirectory ];
}

public static class ExternalVocalSeparator
{
    public static bool ValidateStems(string sourceAudioPath, string vocalsPath, string instrumentalPath, out string? error, double toleranceSeconds = 0.5)
    {
        error = null;
        if (!ValidFile(vocalsPath) || !ValidFile(instrumentalPath)) { error = "Both vocal stems must exist and be non-empty."; return false; }
        TimeSpan source = AudioDurationProbe.MeasureDuration(sourceAudioPath, TimeSpan.Zero);
        if (source <= TimeSpan.Zero) return true;
        TimeSpan vocals = AudioDurationProbe.MeasureDuration(vocalsPath, TimeSpan.Zero), instrumental = AudioDurationProbe.MeasureDuration(instrumentalPath, TimeSpan.Zero);
        if (vocals <= TimeSpan.Zero || instrumental <= TimeSpan.Zero || Math.Abs((vocals - source).TotalSeconds) > toleranceSeconds || Math.Abs((instrumental - source).TotalSeconds) > toleranceSeconds) { error = "Stem durations do not match the source."; return false; }
        return true;
    }
    public static IVocalSeparator? CreateDefault(string? configuredPath = null)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            string name = Path.GetFileName(configuredPath);
            if (name.Equals("audiocpp_cli.exe", StringComparison.OrdinalIgnoreCase)) { var s = new AudioCppVulkanSeparator(configuredPath); if (s.IsAvailable) return s; }
            if (name.Equals("UVR_CLI.exe", StringComparison.OrdinalIgnoreCase)) { var s = new Uvr6CliVocalSeparator(configuredPath); if (s.IsAvailable) return s; }
            return null;
        }
        var audio = new AudioCppVulkanSeparator(); if (audio.IsAvailable) return audio;
        var uvr = new Uvr6CliVocalSeparator(); if (uvr.IsAvailable) return uvr;
        var sherpa = new SherpaOnnxVocalSeparator(); return sherpa.IsAvailable ? sherpa : null;
    }
    internal static (string Vocals, string Instrumental)? FindStemFiles(string directory, string source)
    {
        string stem = Path.GetFileNameWithoutExtension(source);
        string? vocals = Directory.EnumerateFiles(directory, "*.wav").FirstOrDefault(p => Path.GetFileNameWithoutExtension(p).Equals("vocals", StringComparison.OrdinalIgnoreCase) || Path.GetFileNameWithoutExtension(p).Contains("_(Vocals)", StringComparison.OrdinalIgnoreCase) || Path.GetFileNameWithoutExtension(p).Contains("vocals", StringComparison.OrdinalIgnoreCase));
        string? instrumental = Directory.EnumerateFiles(directory, "*.wav").FirstOrDefault(p => Path.GetFileNameWithoutExtension(p).Equals("instrumental", StringComparison.OrdinalIgnoreCase) || Path.GetFileNameWithoutExtension(p).Contains("_(Instrumental)", StringComparison.OrdinalIgnoreCase) || Path.GetFileNameWithoutExtension(p).Contains("instrumental", StringComparison.OrdinalIgnoreCase));
        return vocals is not null && instrumental is not null ? (vocals, instrumental) : null;
    }
    private static bool ValidFile(string path) { try { return !string.IsNullOrWhiteSpace(path) && File.Exists(path) && new FileInfo(path).Length > 0; } catch { return false; } }
}
