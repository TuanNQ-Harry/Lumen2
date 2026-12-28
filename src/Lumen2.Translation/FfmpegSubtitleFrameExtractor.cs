using System.Diagnostics;
using System.Globalization;

namespace Lumen2.Translation;

/// <summary>
/// Extracts lower-frame cropped raw BGRA frames via FFmpeg (preferring D3D11VA hardware decode with SW fallback)
/// for lightweight burned-in subtitle OCR without touching disk.
/// </summary>
public sealed class FfmpegSubtitleFrameExtractor : IVideoSubtitleFrameExtractor
{
    public const int TargetFrameWidth = 640;
    public const int TargetFrameHeight = 288;
    public const double DefaultSampleFps = 1.0;

    private readonly Lazy<string?> _ffmpegPath;
    private int _d3d11vaDisabled;

    public FfmpegSubtitleFrameExtractor(string? ffmpegPath = null)
    {
        _ffmpegPath = string.IsNullOrWhiteSpace(ffmpegPath)
            ? new Lazy<string?>(FfmpegAudioExtractor.FindFfmpegExecutable)
            : new Lazy<string?>(() => ffmpegPath);
    }

    /// <summary>Gets the resolved path to <c>ffmpeg.exe</c>, or <see langword="null"/> if not found.</summary>
    public string? ResolvedFfmpegPath => _ffmpegPath.Value;

    /// <summary>
    /// Builds FFmpeg CLI arguments extracting <paramref name="fps"/> raw BGRA frames cropped to the bottom 40% subtitle region.
    /// </summary>
    public static IReadOnlyList<string> BuildArguments(
        string mediaPath,
        TimeSpan start,
        TimeSpan duration,
        double fps = DefaultSampleFps,
        bool useHardwareDecode = true,
        double subtitleCropTopFraction = 0.62,
        double subtitleCropHeightFraction = 0.34)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaPath);
        ArgumentOutOfRangeException.ThrowIfLessThan(start, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(duration, TimeSpan.Zero);
        if (!double.IsFinite(fps) || fps <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(fps), "FPS must be positive and finite.");
        }

        subtitleCropTopFraction = Math.Clamp(subtitleCropTopFraction, 0.0, 0.98);
        subtitleCropHeightFraction = Math.Clamp(subtitleCropHeightFraction, 0.02, 1.0 - subtitleCropTopFraction);
        string vf = string.Create(
            CultureInfo.InvariantCulture,
            $"fps={fps:0.###},crop=iw:ih*{subtitleCropHeightFraction:0.###}:0:ih*{subtitleCropTopFraction:0.###},scale=w={TargetFrameWidth}:h={TargetFrameHeight}:force_original_aspect_ratio=decrease,pad={TargetFrameWidth}:{TargetFrameHeight}:(ow-iw)/2:(oh-ih)/2");

        var args = new List<string>(22)
        {
            "-nostdin",
            "-v",
            "error"
        };

        if (useHardwareDecode)
        {
            args.Add("-hwaccel");
            args.Add("d3d11va");
        }

        args.Add("-ss");
        args.Add(start.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture));
        args.Add("-t");
        args.Add(duration.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture));
        args.Add("-i");
        args.Add(mediaPath);
        args.Add("-an");
        args.Add("-vf");
        args.Add(vf);
        args.Add("-pix_fmt");
        args.Add("bgra");
        args.Add("-f");
        args.Add("rawvideo");
        args.Add("pipe:1");

        return args;
    }

    /// <summary>Selects a subtitle crop band from sampled vertical text-energy scores.</summary>
    internal static (double TopFraction, double HeightFraction) SelectSubtitleCropBand(
        IReadOnlyList<(double YFraction, double Score)> bandScores,
        double defaultTop = 0.62,
        double defaultHeight = 0.34)
    {
        if (bandScores is null || bandScores.Count == 0) return (defaultTop, defaultHeight);
        (double y, double score) best = bandScores
            .Where(s => double.IsFinite(s.YFraction) && double.IsFinite(s.Score) && s.YFraction is >= 0.40 and <= 0.98)
            .OrderByDescending(s => s.Score)
            .FirstOrDefault();
        if (best.score < 0.12) return (defaultTop, defaultHeight);
        double height = Math.Clamp(defaultHeight, 0.18, 0.45);
        double top = Math.Clamp(best.y - height * 0.28, 0.40, 1.0 - height);
        return (top, height);
    }

    /// <summary>Probes a few frames and returns an adaptive subtitle band, falling back safely on probe errors.</summary>
    internal async Task<(double TopFraction, double HeightFraction)> DetectSubtitleBandAsync(
        string mediaPath, TimeSpan duration, CancellationToken ct = default)
    {
        const double defaultTop = 0.62;
        const double defaultHeight = 0.34;
        try
        {
            if (duration <= TimeSpan.Zero) return (defaultTop, defaultHeight);
            int sampleCount = Math.Clamp((int)Math.Ceiling(duration.TotalSeconds / 20.0), 3, 5);
            var scores = new List<(double YFraction, double Score)>();
            for (int i = 0; i < sampleCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                TimeSpan at = TimeSpan.FromTicks(duration.Ticks * (i + 1) / (sampleCount + 1));
                IReadOnlyList<VideoSubtitleFrame> frames = await ExtractFramesAsync(mediaPath, at, TimeSpan.FromMilliseconds(250), 1.0, ct).ConfigureAwait(false);
                foreach (VideoSubtitleFrame frame in frames)
                {
                    for (int y = 0; y < frame.Height; y += Math.Max(1, frame.Height / 12))
                    {
                        double energy = 0;
                        int count = 0;
                        for (int x = 1; x < frame.Width; x += Math.Max(1, frame.Width / 64))
                        {
                            int p = (y * frame.Width + x) * 4;
                            int prior = p - 4;
                            energy += Math.Abs(frame.BgraPixels[p] - frame.BgraPixels[prior]) + Math.Abs(frame.BgraPixels[p + 1] - frame.BgraPixels[prior + 1]);
                            count++;
                        }
                        scores.Add((defaultTop + (y / (double)Math.Max(1, frame.Height)) * defaultHeight, count == 0 ? 0 : energy / (count * 510.0)));
                    }
                }
            }
            return SelectSubtitleCropBand(scores, defaultTop, defaultHeight);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return (defaultTop, defaultHeight); }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<VideoSubtitleFrame>> ExtractFramesAsync(
        string mediaPath,
        TimeSpan start,
        TimeSpan duration,
        double fps = DefaultSampleFps,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaPath);
        ct.ThrowIfCancellationRequested();

        bool isRemoteUri = Uri.TryCreate(mediaPath, UriKind.Absolute, out Uri? parsedUri) && !parsedUri.IsFile;
        if (!isRemoteUri && !File.Exists(mediaPath))
        {
            throw new FileNotFoundException("Media file not found for subtitle frame extraction.", mediaPath);
        }

        string ffmpeg = _ffmpegPath.Value
            ?? throw new FileNotFoundException("ffmpeg.exe could not be located on PATH or standard install paths.", "ffmpeg.exe");

        byte[] rawBytes;
        try
        {
            rawBytes = await RunFfmpegExtractAsync(
                ffmpeg,
                BuildArguments(mediaPath, start, duration, fps, useHardwareDecode: !isRemoteUri && Volatile.Read(ref _d3d11vaDisabled) == 0),
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch when (!isRemoteUri)
        {
            Volatile.Write(ref _d3d11vaDisabled, 1);
            // Retry transparently without d3d11va if driver/codec declines hardware video decode.
            rawBytes = await RunFfmpegExtractAsync(
                ffmpeg,
                BuildArguments(mediaPath, start, duration, fps, useHardwareDecode: false),
                ct).ConfigureAwait(false);
        }

        return SliceRawBgraFrames(rawBytes, start, fps, TargetFrameWidth, TargetFrameHeight);
    }

    internal static IReadOnlyList<VideoSubtitleFrame> SliceRawBgraFrames(
        byte[] rawBytes,
        TimeSpan chunkStart,
        double fps,
        int width,
        int height)
    {
        int frameBytes = width * height * 4;
        if (frameBytes <= 0 || rawBytes.Length < frameBytes)
        {
            return [];
        }

        int frameCount = rawBytes.Length / frameBytes;
        var frames = new List<VideoSubtitleFrame>(frameCount);
        for (int i = 0; i < frameCount; i++)
        {
            byte[] slice = new byte[frameBytes];
            Buffer.BlockCopy(rawBytes, i * frameBytes, slice, 0, frameBytes);
            TimeSpan ts = chunkStart + TimeSpan.FromSeconds(i / fps);
            frames.Add(new VideoSubtitleFrame(ts, width, height, slice));
        }

        return frames;
    }

    private static async Task<byte[]> RunFfmpegExtractAsync(
        string ffmpegPath,
        IReadOnlyList<string> args,
        CancellationToken ct)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpegPath,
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
            throw new InvalidOperationException("Failed to start ffmpeg.exe for OCR frame extraction.");
        }

        using CancellationTokenRegistration cancelReg = ct.Register(
            static state => TryKillProcessTree((Process)state!),
            process);

        Task<string> stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        byte[] rawBytes;
        string stderr;
        try
        {
            using var ms = new MemoryStream();
            await process.StandardOutput.BaseStream.CopyToAsync(ms, 65_536, ct).ConfigureAwait(false);
            rawBytes = ms.ToArray();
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
            try { await stderrTask.ConfigureAwait(false); } catch { }
        }

        ct.ThrowIfCancellationRequested();

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                string.IsNullOrEmpty(stderr)
                    ? $"ffmpeg frame extraction exited with code {process.ExitCode}."
                    : $"ffmpeg frame extraction exited with code {process.ExitCode}: {stderr}");
        }

        return rawBytes;
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Ignore exit/permission race during cancellation cleanup.
        }
    }
}
