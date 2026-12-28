using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Lumen2.Core.Models;

namespace Lumen2.Translation;

/// <summary>Options used when rendering translated cues to a single audio file.</summary>
public sealed record DubbedAudioExportOptions(
    string TargetLanguage = "vi",
    string? VoiceId = null,
    double MaxDubSpeed = 1.35,
    double BaseRate = 1.0,
    string? ReferenceAudioPath = null,
    int SampleRateHz = 24_000,
    TimeSpan? TotalDuration = null);

/// <summary>Summary of a dubbed audio export.</summary>
public sealed record DubbedAudioExportResult(string OutputPath, int SynthesizedCount, int ReusedCacheCount, int SkippedCount, TimeSpan Duration);

/// <summary>Synthesizes, decodes, mixes, and encodes translated cue audio.</summary>
public sealed class DubbedAudioExporter
{
    private sealed record DecodedClip(int StartSample, float[] Samples);
    private readonly string? _ffmpegPath;

    /// <summary>Creates an exporter using an optional FFmpeg executable path.</summary>
    public DubbedAudioExporter(string? ffmpegPath = null)
    {
        _ffmpegPath = string.IsNullOrWhiteSpace(ffmpegPath) ? FfmpegAudioExtractor.FindFfmpegExecutable() : ffmpegPath;
    }

    /// <summary>Builds an FFmpeg atempo chain for a speed between 0.5 and 4.0.</summary>
    public static string BuildAtempoFilterChain(double speed)
    {
        if (!double.IsFinite(speed) || speed < 0.5 || speed > 4.0)
            throw new ArgumentOutOfRangeException(nameof(speed), "Atempo speed must be between 0.5 and 4.0.");

        var factors = new List<double>();
        double remaining = speed;
        while (remaining > 2.0)
        {
            factors.Add(2.0);
            remaining /= 2.0;
        }
        while (remaining < 0.5)
        {
            factors.Add(0.5);
            remaining /= 0.5;
        }
        factors.Add(remaining);
        return string.Join(',', factors.Select(f => $"atempo={f.ToString("0.000", CultureInfo.InvariantCulture)}"));
    }

    /// <summary>Writes clamped mono PCM-16 samples to an atomically replaced WAV file.</summary>
    public static void WritePcm16MonoWav(string outputPath, ReadOnlySpan<float> samples, int sampleRateHz)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(sampleRateHz, 0);
        string fullPath = Path.GetFullPath(outputPath);
        string directory = Path.GetDirectoryName(fullPath) ?? Directory.GetCurrentDirectory();
        Directory.CreateDirectory(directory);
        string tempPath = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new BinaryWriter(stream))
            {
                int dataBytes = checked(samples.Length * sizeof(short));
                writer.Write("RIFF"u8.ToArray());
                writer.Write(checked(36 + dataBytes));
                writer.Write("WAVE"u8.ToArray());
                writer.Write("fmt "u8.ToArray());
                writer.Write(16);
                writer.Write((short)1);
                writer.Write((short)1);
                writer.Write(sampleRateHz);
                writer.Write(checked(sampleRateHz * sizeof(short)));
                writer.Write((short)2);
                writer.Write((short)16);
                writer.Write("data"u8.ToArray());
                writer.Write(dataBytes);
                foreach (float sample in samples)
                {
                    float clipped = Math.Clamp(float.IsFinite(sample) ? sample : 0f, -1f, 1f);
                    writer.Write((short)Math.Round(clipped * (clipped < 0 ? 32768.0 : 32767.0), MidpointRounding.AwayFromZero));
                }
            }
            File.Move(tempPath, fullPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch (IOException) { }
        }
    }

    /// <summary>Adds a clip into a timeline while safely clipping the overlapping range.</summary>
    public static void MixClipIntoTimeline(float[] timeline, ReadOnlySpan<float> clipSamples, int startSample)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        int sourceStart = Math.Max(0, -startSample);
        int destinationStart = Math.Max(0, startSample);
        int count = Math.Min(clipSamples.Length - sourceStart, timeline.Length - destinationStart);
        if (count <= 0) return;
        for (int i = 0; i < count; i++) timeline[destinationStart + i] += clipSamples[sourceStart + i];
    }

    /// <summary>Exports translated cues as WAV or M4A audio.</summary>
    public async Task<DubbedAudioExportResult> ExportAsync(
        IReadOnlyList<TranslatedCue> cues,
        IDubbingTtsProvider provider,
        DubbingClipCache cache,
        DubbedAudioExportOptions options,
        string outputPath,
        IProgress<(int Done, int Total, string Status)>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(cues);
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(options);
        if (cues.Count == 0) throw new ArgumentException("At least one cue is required.", nameof(cues));
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        if (string.IsNullOrWhiteSpace(_ffmpegPath) || !File.Exists(_ffmpegPath))
            throw new InvalidOperationException("ffmpeg.exe is required for dubbed audio export.");
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.SampleRateHz, 0);

        var selected = cues.Where(c => !string.IsNullOrWhiteSpace(c.EnglishText)).OrderBy(c => c.Start).ToArray();
        if (selected.Length == 0) throw new ArgumentException("At least one cue must contain English text.", nameof(cues));
        string voiceId = VoiceCatalog.ResolveVoiceId(options.TargetLanguage, options.VoiceId);
        var decoded = new List<DecodedClip>(selected.Length);
        int synthesized = 0, reused = 0, skipped = 0;

        for (int index = 0; index < selected.Length; index++)
        {
            ct.ThrowIfCancellationRequested();
            TranslatedCue cue = selected[index];
            string speechText = options.TargetLanguage.StartsWith("vi", StringComparison.OrdinalIgnoreCase)
                ? VietnameseSpeechNormalizer.NormalizeForSpeech(cue.EnglishText)
                : cue.EnglishText;
            string key = DubbingClipCache.ComputeKey(provider.BackendName, voiceId, options.TargetLanguage, speechText, options.BaseRate, options.ReferenceAudioPath);
            string clipPath;
            DubbedClip clip;
            try
            {
                if (cache.TryGet(key, out string cachedPath))
                {
                    clipPath = cachedPath;
                    clip = new DubbedClip(clipPath, cue.Duration, voiceId, provider.BackendName, [], true);
                    reused++;
                }
                else
                {
                    string cacheExtension = string.Equals(provider.BackendName, "EdgeWs", StringComparison.OrdinalIgnoreCase)
                        ? ".mp3"
                        : ".wav";
                    clipPath = cache.GetCachePath(key, cacheExtension);
                    clip = await provider.SynthesizeAsync(new DubbingOptions(speechText, options.TargetLanguage, voiceId, options.BaseRate, options.ReferenceAudioPath), clipPath, ct).ConfigureAwait(false);
                    cache.Register(key, clip.AudioPath);
                    clipPath = clip.AudioPath;
                    synthesized++;
                }

                TimeSpan slot = cue.Duration > TimeSpan.Zero ? cue.Duration : TimeSpan.FromSeconds(0.4);
                double speed = LiveDubbingCoordinator.ComputeSlotFitSpeed(clip.EstimatedDuration, slot, 1.0, options.MaxDubSpeed);
                float[] samples = await DecodeAsync(clipPath, options.SampleRateHz, speed, ct).ConfigureAwait(false);
                decoded.Add(new DecodedClip(ToSampleIndex(cue.Start, options.SampleRateHz), samples));
                progress?.Report((index + 1, selected.Length, $"Prepared cue {index + 1}/{selected.Length}"));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                skipped++;
                progress?.Report((index + 1, selected.Length, $"Skipped cue {index + 1}: {ex.Message}"));
            }
        }

        long furthest = decoded.Count == 0 ? 0 : decoded.Max(c => (long)c.StartSample + c.Samples.Length);
        long requested = options.TotalDuration is { } duration && duration > TimeSpan.Zero
            ? ToSampleIndex(duration, options.SampleRateHz) : 0;
        int timelineLength = checked((int)Math.Max(furthest, requested));
        var timeline = new float[timelineLength];
        foreach (DecodedClip clip in decoded) MixClipIntoTimeline(timeline, clip.Samples, clip.StartSample);
        string fullOutput = Path.GetFullPath(outputPath);
        string extension = Path.GetExtension(fullOutput);
        if (extension.Equals(".wav", StringComparison.OrdinalIgnoreCase))
        {
            WritePcm16MonoWav(fullOutput, timeline, options.SampleRateHz);
        }
        else
        {
            string directory = Path.GetDirectoryName(fullOutput) ?? Directory.GetCurrentDirectory();
            Directory.CreateDirectory(directory);
            string tempWav = Path.Combine(directory, $".{Path.GetFileName(fullOutput)}.{Guid.NewGuid():N}.wav");
            string tempM4a = Path.Combine(directory, $".{Path.GetFileName(fullOutput)}.{Guid.NewGuid():N}.m4a");
            try
            {
                WritePcm16MonoWav(tempWav, timeline, options.SampleRateHz);
                await RunFfmpegAsync(["-y", "-i", tempWav, "-c:a", "aac", "-b:a", "128k", tempM4a], ct).ConfigureAwait(false);
                File.Move(tempM4a, fullOutput, overwrite: true);
            }
            finally
            {
                TryDelete(tempWav);
                TryDelete(tempM4a);
            }
        }

        TimeSpan resultDuration = TimeSpan.FromSeconds(timeline.Length / (double)options.SampleRateHz);
        progress?.Report((selected.Length, selected.Length, $"Exported dubbed audio ({selected.Length - skipped} cues)"));
        return new DubbedAudioExportResult(fullOutput, synthesized, reused, skipped, resultDuration);
    }

    private async Task<float[]> DecodeAsync(string inputPath, int sampleRateHz, double speed, CancellationToken ct)
    {
        var args = new List<string> { "-nostdin", "-v", "error", "-i", inputPath, "-vn" };
        if (speed > 1.02) { args.Add("-af"); args.Add(BuildAtempoFilterChain(speed)); }
        args.AddRange(["-ac", "1", "-ar", sampleRateHz.ToString(CultureInfo.InvariantCulture), "-f", "f32le", "-acodec", "pcm_f32le", "pipe:1"]);
        return FfmpegAudioExtractor.BytesToFloatPcm(await RunFfmpegBytesAsync(args, ct).ConfigureAwait(false));
    }

    private async Task<byte[]> RunFfmpegBytesAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var info = CreateStartInfo(args, redirectOutput: true);
        using var process = new Process { StartInfo = info };
        if (!process.Start()) throw new InvalidOperationException("Failed to start ffmpeg.exe process.");
        using CancellationTokenRegistration registration = ct.Register(static state => TryKill((Process)state!), process);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            using var output = new MemoryStream();
            await process.StandardOutput.BaseStream.CopyToAsync(output, ct).ConfigureAwait(false);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            string stderr = (await stderrTask.ConfigureAwait(false)).Trim();
            if (process.ExitCode != 0) throw new InvalidOperationException(string.IsNullOrWhiteSpace(stderr) ? $"ffmpeg exited with code {process.ExitCode}." : stderr);
            return output.ToArray();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { TryKill(process); throw; }
        finally { TryKill(process, onlyIfRunning: true); }
    }

    private async Task RunFfmpegAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var info = CreateStartInfo(args, redirectOutput: false);
        using var process = new Process { StartInfo = info };
        if (!process.Start()) throw new InvalidOperationException("Failed to start ffmpeg.exe process.");
        using CancellationTokenRegistration registration = ct.Register(static state => TryKill((Process)state!), process);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try { await process.WaitForExitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { TryKill(process); throw; }
        string stderr = (await stderrTask.ConfigureAwait(false)).Trim();
        if (process.ExitCode != 0) throw new InvalidOperationException(string.IsNullOrWhiteSpace(stderr) ? $"ffmpeg exited with code {process.ExitCode}." : stderr);
    }

    private ProcessStartInfo CreateStartInfo(IReadOnlyList<string> args, bool redirectOutput)
    {
        var info = new ProcessStartInfo { FileName = _ffmpegPath!, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = redirectOutput, RedirectStandardError = true };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        return info;
    }

    private static int ToSampleIndex(TimeSpan time, int sampleRateHz) => checked((int)Math.Max(0, Math.Round(time.TotalSeconds * sampleRateHz)));
    private static void TryDelete(string path) { try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { } }
    private static void TryKill(Process process, bool onlyIfRunning = false) { try { if (!onlyIfRunning || !process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { } }
}
