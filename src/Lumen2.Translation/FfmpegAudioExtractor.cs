using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Lumen2.Translation;

/// <summary>
/// Extracts 16 kHz mono IEEE 32-bit float PCM directly from FFmpeg stdout (<c>-f f32le</c>)
/// using <see cref="ProcessStartInfo.ArgumentList"/>, concurrent stderr draining, and tree-kill cancellation.
/// </summary>
public sealed class FfmpegAudioExtractor : IAudioExtractor
{
    public const int TargetSampleRateHz = 16_000;
    private const int StdoutReadBufferSize = 32_768;

    private readonly Lazy<string?> _ffmpegPath;

    /// <summary>
    /// Initializes a new <see cref="FfmpegAudioExtractor"/> with an optional explicit FFmpeg executable path.
    /// </summary>
    public FfmpegAudioExtractor(string? ffmpegPath = null)
    {
        _ffmpegPath = string.IsNullOrWhiteSpace(ffmpegPath)
            ? new Lazy<string?>(FindFfmpegExecutable)
            : new Lazy<string?>(() => ffmpegPath);
    }

    /// <summary>Gets the resolved path to <c>ffmpeg.exe</c>, or <see langword="null"/> if not found.</summary>
    public string? ResolvedFfmpegPath => _ffmpegPath.Value;

    /// <summary>
    /// Builds safe FFmpeg CLI argument tokens for <see cref="ProcessStartInfo.ArgumentList"/>
    /// outputting raw 16 kHz mono float32 PCM to <c>pipe:1</c> without gain modification.
    /// </summary>
    public static IReadOnlyList<string> BuildArguments(string mediaPath, TimeSpan start, TimeSpan duration) =>
        BuildArguments(mediaPath, start, duration, ffmpegStreamIndex: null, speechFilter: false);

    /// <summary>
    /// Builds safe FFmpeg CLI argument tokens targeting an explicit stream index and optional speech bandpass cleanup
    /// (<c>highpass=f=80,lowpass=f=7600</c>) without gain modification.
    /// </summary>
    public static IReadOnlyList<string> BuildArguments(
        string mediaPath,
        TimeSpan start,
        TimeSpan duration,
        int? ffmpegStreamIndex,
        bool speechFilter = false) =>
        BuildArguments(mediaPath, start, duration, ffmpegStreamIndex, speechFilter, enhancedVoice: false);

    /// <summary>
    /// Builds safe FFmpeg CLI argument tokens targeting an explicit stream index, optional speech bandpass cleanup,
    /// and tighter noise-safe vocal band filtering (<c>highpass=f=100,lowpass=f=7200</c>) without inflating silence before VAD.
    /// </summary>
    public static IReadOnlyList<string> BuildArguments(
        string mediaPath,
        TimeSpan start,
        TimeSpan duration,
        int? ffmpegStreamIndex,
        bool speechFilter,
        bool enhancedVoice)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaPath);
        ArgumentOutOfRangeException.ThrowIfLessThan(start, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(duration, TimeSpan.Zero);

        var args = new List<string>(22)
        {
            "-nostdin",
            "-v",
            "error",
            "-ss",
            start.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture),
            "-t",
            duration.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture),
            "-i",
            mediaPath,
            "-vn"
        };

        if (ffmpegStreamIndex is >= 0)
        {
            args.Add("-map");
            args.Add(string.Create(CultureInfo.InvariantCulture, $"0:{ffmpegStreamIndex.Value}"));
        }

        if (speechFilter || enhancedVoice)
        {
            args.Add("-af");
            // Never run dynaudnorm/afftdn before Silero VAD: amplifying ambient silence triggers phantom speech hallucinations.
            // Voice boosting runs cleanly post-VAD on detected speech segments only.
            args.Add(enhancedVoice
                ? "highpass=f=100,lowpass=f=7200"
                : "highpass=f=80,lowpass=f=7600");
        }

        args.Add("-ac");
        args.Add("1");
        args.Add("-ar");
        args.Add(TargetSampleRateHz.ToString(CultureInfo.InvariantCulture));
        args.Add("-f");
        args.Add("f32le");
        args.Add("-acodec");
        args.Add("pcm_f32le");
        args.Add("pipe:1");

        return args;
    }

    /// <summary>
    /// Converts raw little-endian 32-bit float PCM bytes into a managed <see cref="float"/> array.
    /// </summary>
    public static float[] BytesToFloatPcm(ReadOnlySpan<byte> rawBytes)
    {
        int alignedByteLength = rawBytes.Length & ~3;
        if (alignedByteLength == 0)
        {
            return [];
        }

        return MemoryMarshal.Cast<byte, float>(rawBytes[..alignedByteLength]).ToArray();
    }

    /// <inheritdoc />
    public Task<float[]> ExtractPcm16kMonoAsync(
        string mediaPath,
        TimeSpan start,
        TimeSpan duration,
        CancellationToken ct = default) =>
        ExtractPcm16kMonoAsync(mediaPath, start, duration, ffmpegStreamIndex: null, speechFilter: false, ct);

    /// <inheritdoc />
    public Task<float[]> ExtractPcm16kMonoAsync(
        string mediaPath,
        TimeSpan start,
        TimeSpan duration,
        int? ffmpegStreamIndex,
        bool speechFilter = false,
        CancellationToken ct = default) =>
        ExtractPcm16kMonoCoreAsync(mediaPath, start, duration, ffmpegStreamIndex, speechFilter, enhancedVoice: false, ct);

    /// <inheritdoc />
    public Task<float[]> ExtractPcm16kMonoAsync(
        string mediaPath,
        TimeSpan start,
        TimeSpan duration,
        int? ffmpegStreamIndex,
        bool speechFilter,
        bool enhancedVoice,
        CancellationToken ct = default) =>
        ExtractPcm16kMonoCoreAsync(mediaPath, start, duration, ffmpegStreamIndex, speechFilter, enhancedVoice, ct);

    private async Task<float[]> ExtractPcm16kMonoCoreAsync(
        string mediaPath,
        TimeSpan start,
        TimeSpan duration,
        int? ffmpegStreamIndex,
        bool speechFilter,
        bool enhancedVoice,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaPath);
        ct.ThrowIfCancellationRequested();

        bool isRemoteUri = Uri.TryCreate(mediaPath, UriKind.Absolute, out Uri? parsedUri) && !parsedUri.IsFile;
        if (!isRemoteUri && !File.Exists(mediaPath))
        {
            throw new FileNotFoundException("Media file not found for audio extraction.", mediaPath);
        }

        string ffmpeg = _ffmpegPath.Value
            ?? throw new FileNotFoundException("ffmpeg.exe could not be located on PATH or standard install paths.", "ffmpeg.exe");

        IReadOnlyList<string> args = BuildArguments(mediaPath, start, duration, ffmpegStreamIndex, speechFilter, enhancedVoice);

        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false
        };

        foreach (string arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException("Failed to start ffmpeg.exe process.");
        }

        using CancellationTokenRegistration cancelRegistration = ct.Register(
            static state => TryKillProcessTree((Process)state!),
            process);

        // Drain stderr concurrently without cancellation token so the pipe closes naturally on exit/kill.
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        byte[] rawBytes;
        string stderr;
        try
        {
            rawBytes = await ReadStdoutBytesAsync(process.StandardOutput.BaseStream, ct).ConfigureAwait(false);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            stderr = (await stderrTask.ConfigureAwait(false)).Trim();
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            TryKillProcessTree(process);
            throw new OperationCanceledException(ct);
        }
        catch
        {
            TryKillProcessTree(process);
            throw;
        }
        finally
        {
            await ObserveQuietlyAsync(stderrTask, TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                string.IsNullOrEmpty(stderr)
                    ? $"ffmpeg exited with code {process.ExitCode}."
                    : $"ffmpeg exited with code {process.ExitCode}: {stderr}");
        }

        return BytesToFloatPcm(rawBytes);
    }

    /// <summary>
    /// Locates <c>ffmpeg.exe</c> across the application directory, <c>C:\ffmpeg\bin</c>, local app data, and <c>PATH</c>.
    /// </summary>
    internal static string? FindFfmpegExecutable()
    {
        const string executableName = "ffmpeg.exe";
        string[] directCandidates =
        [
            Path.Combine(AppContext.BaseDirectory, executableName),
            Path.Combine(@"C:\ffmpeg\bin", executableName),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ffmpeg", executableName)
        ];

        foreach (string candidate in directCandidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return null;
        }

        foreach (string segment in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                string candidate = Path.Combine(segment.Trim('"'), executableName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
            {
                // Skip malformed PATH entries safely.
            }
        }

        return null;
    }

    private static async Task<byte[]> ReadStdoutBytesAsync(Stream stdoutStream, CancellationToken ct)
    {
        using var output = new MemoryStream();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(StdoutReadBufferSize);
        try
        {
            while (true)
            {
                int read = await stdoutStream.ReadAsync(buffer.AsMemory(0, StdoutReadBufferSize), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                output.Write(buffer, 0, read);
            }

            return output.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task ObserveQuietlyAsync(Task<string> task, TimeSpan timeout)
    {
        try
        {
            await task.WaitAsync(timeout).ConfigureAwait(false);
        }
        catch
        {
            // Ignore pipe error during cancellation cleanup.
        }
    }

    internal static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // Process already exited.
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Process terminating concurrently.
        }
    }
}
