using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;

namespace Lumen2.Translation;

/// <summary>Local VoxCPM2 command-line text-to-speech provider.</summary>
public sealed class VoxCpm2CliTtsProvider : IDubbingTtsProvider
{
    /// <summary>Default VoxCPM2 CLI executable path.</summary>
    public const string DefaultExecutablePath = @"C:\Users\quoct\.gemini\PROJECTS\Github\SoundFX\llama.cpp-omni\build-vulkan\bin\Release\voxcpm2-cli.exe";
    /// <summary>Default VoxCPM2 model directory.</summary>
    public const string DefaultModelsDirectory = @"H:\Models\VoxCPM2-GGUF";
    /// <summary>Default VoxCPM2 base language model file name.</summary>
    public const string DefaultBaseLmFileName = "VoxCPM2-BaseLM-Q8_0.gguf";
    /// <summary>Default VoxCPM2 acoustic model file name.</summary>
    public const string DefaultAcousticFileName = "VoxCPM2-Acoustic-F16.gguf";

    private const int MaxCapturedStderrBytes = 4 * 1024;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _disposed;

    /// <summary>Creates a local VoxCPM2 provider.</summary>
    public VoxCpm2CliTtsProvider(string? executablePath = null, string? modelsDirectory = null, TimeSpan? requestTimeout = null)
    {
        ExecutablePath = string.IsNullOrWhiteSpace(executablePath) ? DefaultExecutablePath : executablePath;
        var directory = string.IsNullOrWhiteSpace(modelsDirectory) ? DefaultModelsDirectory : modelsDirectory;
        BaseLmPath = Path.Combine(directory, DefaultBaseLmFileName);
        AcousticPath = Path.Combine(directory, DefaultAcousticFileName);
        RequestTimeout = requestTimeout ?? TimeSpan.FromSeconds(120);
    }

    /// <inheritdoc />
    public string BackendName => "VoxCpm2Local";
    /// <summary>Gets the configured CLI executable path.</summary>
    public string ExecutablePath { get; }
    /// <summary>Gets the configured base language model path.</summary>
    public string BaseLmPath { get; }
    /// <summary>Gets the configured acoustic model path.</summary>
    public string AcousticPath { get; }
    /// <summary>Gets or sets the maximum duration of one synthesis request.</summary>
    public TimeSpan RequestTimeout { get; set; }
    /// <inheritdoc />
    public bool IsAvailable => File.Exists(ExecutablePath) && File.Exists(BaseLmPath) && File.Exists(AcousticPath);

    internal static IReadOnlyList<string> BuildArguments(string text, string outputPath, string baseLmPath, string acousticPath, string? referenceAudioPath = null, string? promptText = null, string? voiceDesignPrompt = null)
    {
        var arguments = new List<string> { "-t", text, "-o", outputPath };
        if (!string.IsNullOrWhiteSpace(referenceAudioPath) && File.Exists(referenceAudioPath))
        {
            var resolvedPromptText = promptText?.Trim();
            if (string.IsNullOrWhiteSpace(resolvedPromptText))
            {
                var sibling = Path.ChangeExtension(referenceAudioPath, ".txt");
                if (File.Exists(sibling)) resolvedPromptText = File.ReadAllText(sibling).Trim();
            }
            if (!string.IsNullOrWhiteSpace(resolvedPromptText))
            {
                arguments.Add("--prompt-wav"); arguments.Add(referenceAudioPath);
                arguments.Add("--prompt-text"); arguments.Add(resolvedPromptText);
            }
            else { arguments.Add("-r"); arguments.Add(referenceAudioPath); }
        }
        else if (!string.IsNullOrWhiteSpace(voiceDesignPrompt) && !text.TrimStart().StartsWith('('))
        {
            arguments[1] = $"({voiceDesignPrompt.Trim()}) {text}";
        }

        arguments.Add(baseLmPath);
        arguments.Add(acousticPath);
        return arguments;
    }

    internal static ProcessStartInfo CreateStartInfo(string executablePath, string text, string outputPath, string baseLmPath, string acousticPath, string? referenceAudioPath = null, string? promptText = null, string? voiceDesignPrompt = null)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in BuildArguments(text, outputPath, baseLmPath, acousticPath, referenceAudioPath, promptText, voiceDesignPrompt))
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.Environment["GGML_VK_DISABLE_ASYNC"] = "1";
        startInfo.Environment["GGML_VK_DISABLE_COOPMAT"] = "1";
        return startInfo;
    }

    internal static TimeSpan EstimateWavDuration(string wavPath, string fallbackText)
    {
        try
        {
            using var stream = File.OpenRead(wavPath);
            Span<byte> header = stackalloc byte[12];
            if (stream.Read(header) != header.Length ||
                !header[..4].SequenceEqual("RIFF"u8) ||
                !header[8..12].SequenceEqual("WAVE"u8))
            {
                return EstimateFallback(fallbackText);
            }

            long? byteRate = null;
            long? dataSize = null;
            Span<byte> chunkHeader = stackalloc byte[8];
            Span<byte> format = stackalloc byte[4];
            while (stream.Position + chunkHeader.Length <= stream.Length)
            {
                if (stream.Read(chunkHeader) != chunkHeader.Length) break;
                var chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader[4..]);
                if (chunkSize > stream.Length - stream.Position) break;
                var chunkStart = stream.Position;
                if (chunkHeader[..4].SequenceEqual("fmt "u8) && chunkSize >= 12)
                {
                    stream.Position = chunkStart + 8;
                    if (stream.Read(format) == format.Length) byteRate = BinaryPrimitives.ReadUInt32LittleEndian(format);
                }
                else if (chunkHeader[..4].SequenceEqual("data"u8))
                {
                    dataSize = chunkSize;
                }

                stream.Position = chunkStart + chunkSize + (chunkSize & 1);
            }

            if (byteRate is > 0 && dataSize is >= 0)
            {
                return TimeSpan.FromSeconds(dataSize.Value / (double)byteRate.Value);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (ArgumentException) { }

        return EstimateFallback(fallbackText);
    }

    private static TimeSpan EstimateFallback(string text)
    {
        var wordCount = string.IsNullOrWhiteSpace(text) ? 0 : text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        return TimeSpan.FromSeconds(Math.Max(0.8, wordCount / 2.5));
    }

    /// <inheritdoc />
    public async Task<DubbedClip> SynthesizeAsync(DubbingOptions options, string outputPath, CancellationToken ct = default)
    {
        if (options is null || string.IsNullOrWhiteSpace(options.Text)) throw new ArgumentException("Text is required.", nameof(options));
        if (string.IsNullOrWhiteSpace(outputPath)) throw new ArgumentException("Output path is required.", nameof(outputPath));
        if (!IsAvailable)
        {
            throw new InvalidOperationException($"VoxCPM2 is unavailable. Missing executable or model weights: '{ExecutablePath}', '{BaseLmPath}', '{AcousticPath}'.");
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var fullOutputPath = Path.GetFullPath(outputPath);
            var directory = Path.GetDirectoryName(fullOutputPath) ?? Directory.GetCurrentDirectory();
            Directory.CreateDirectory(directory);
            var tempPath = Path.Combine(directory, $".{Path.GetFileName(fullOutputPath)}.{Guid.NewGuid():N}.tmp.wav");
            try
            {
                await RunProcessAsync(options, tempPath, ct).ConfigureAwait(false);
                if (!File.Exists(tempPath)) throw new InvalidOperationException("VoxCPM2 completed without creating an output WAV file.");
                File.Move(tempPath, fullOutputPath, true);
                return new DubbedClip(fullOutputPath, EstimateWavDuration(fullOutputPath, options.Text), "voxcpm2", BackendName, [], false);
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch (IOException) { }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task RunProcessAsync(DubbingOptions options, string outputPath, CancellationToken callerToken)
    {
        using var timeoutCts = new CancellationTokenSource(RequestTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken, timeoutCts.Token);
        var voiceDesignPrompt = !string.IsNullOrWhiteSpace(options.StylePrompt) ? options.StylePrompt : VoiceCatalog.ResolveVoxCpm2VoiceDesignPrompt(options.VoiceId);
        using var process = new Process { StartInfo = CreateStartInfo(ExecutablePath, options.Text, outputPath, BaseLmPath, AcousticPath, options.ReferenceAudioPath, voiceDesignPrompt: voiceDesignPrompt) };
        if (!process.Start()) throw new InvalidOperationException("Failed to start VoxCPM2 CLI.");

        var stdoutTask = DrainAsync(process.StandardOutput, null);
        var stderrTail = new StringBuilder();
        var stderrTask = DrainAsync(process.StandardError, stderrTail);
        try
        {
            await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                var details = stderrTail.ToString();
                throw new InvalidOperationException($"VoxCPM2 CLI failed with exit code {process.ExitCode}." + (string.IsNullOrWhiteSpace(details) ? string.Empty : $" stderr: {details}"));
            }
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            TryKill(process);
            await DrainAfterKillAsync(stdoutTask, stderrTask).ConfigureAwait(false);
            throw new TimeoutException($"VoxCPM2 synthesis exceeded the {RequestTimeout.TotalSeconds:0.#}-second timeout.");
        }
        catch
        {
            if (callerToken.IsCancellationRequested) TryKill(process);
            await DrainAfterKillAsync(stdoutTask, stderrTask).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task DrainAsync(StreamReader reader, StringBuilder? tail)
    {
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            if (tail is null) continue;
            var text = line + Environment.NewLine;
            if (Encoding.UTF8.GetByteCount(text) >= MaxCapturedStderrBytes)
            {
                tail.Clear();
                tail.Append(text[^Math.Min(text.Length, MaxCapturedStderrBytes)..]);
                continue;
            }

            tail.Append(text);
            while (Encoding.UTF8.GetByteCount(tail.ToString()) > MaxCapturedStderrBytes)
            {
                var remove = Math.Max(1, tail.Length - MaxCapturedStderrBytes);
                tail.Remove(0, remove);
            }
        }
    }

    private static async Task DrainAfterKillAsync(Task stdoutTask, Task stderrTask)
    {
        try { await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
    }

    private static void TryKill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        return DisposeCoreAsync();
    }

    private async ValueTask DisposeCoreAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _gate.WaitAsync().ConfigureAwait(false);
        _gate.Release();
        _gate.Dispose();
    }
}
