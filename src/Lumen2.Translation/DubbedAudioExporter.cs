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
    int SampleRateHz = 48_000,
    TimeSpan? TotalDuration = null,
    IReadOnlyDictionary<string, string>? SpeakerVoiceMap = null);

/// <summary>Summary of a dubbed audio export.</summary>
public sealed record DubbedAudioExportResult(string OutputPath, int SynthesizedCount, int ReusedCacheCount, int SkippedCount, TimeSpan Duration);

/// <summary>Synthesizes, decodes, mixes, and encodes translated cue audio.</summary>
public sealed class DubbedAudioExporter
{
    private sealed record PreparedClip(TranslatedCue Cue, string ClipPath, TimeSpan MeasuredDuration);
    private sealed record DecodedClip(long StartSample, float[] Samples);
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
        IReadOnlyDictionary<string, string> speakerVoiceMap = options.SpeakerVoiceMap is { Count: > 0 }
            ? options.SpeakerVoiceMap
            : VoiceCatalog.BuildSpeakerVoiceMap(selected, provider.BackendName, options.TargetLanguage, options.VoiceId);
        var prepared = new List<PreparedClip>(selected.Length);
        int synthesized = 0, reused = 0, skipped = 0;

        for (int index = 0; index < selected.Length; index++)
        {
            ct.ThrowIfCancellationRequested();
            TranslatedCue cue = selected[index];
            string voiceId = cue.SpeakerId is not null && speakerVoiceMap.TryGetValue(cue.SpeakerId, out string? mappedVoice)
                ? mappedVoice : VoiceCatalog.ResolveVoiceId(options.TargetLanguage, options.VoiceId);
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
                    clip = new DubbedClip(clipPath, cache.GetOrMeasureDuration(clipPath, cue.Duration), voiceId, provider.BackendName, [], true);
                    reused++;
                }
                else
                {
                    string cacheExtension = provider.BackendName is "VoxCpm2Local" or "VieNeuLocal" or "ChatterboxLocal" or "GeminiTts" or "OpenAiCompat" ? ".wav" : ".mp3";
                    clipPath = cache.GetCachePath(key, cacheExtension);
                    clip = await provider.SynthesizeAsync(new DubbingOptions(speechText, options.TargetLanguage, voiceId, options.BaseRate, options.ReferenceAudioPath), clipPath, ct).ConfigureAwait(false);
                    cache.Register(key, clip.AudioPath);
                    clipPath = clip.AudioPath;
                    synthesized++;
                }

                TimeSpan measured = clip.EstimatedDuration > TimeSpan.Zero ? clip.EstimatedDuration : cache.GetOrMeasureDuration(clipPath, cue.Duration);
                prepared.Add(new PreparedClip(cue, clipPath, measured));
                progress?.Report((index + 1, selected.Length, $"Prepared cue {index + 1}/{selected.Length}"));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                skipped++;
                progress?.Report((index + 1, selected.Length, $"Skipped cue {index + 1}: {ex.Message}"));
            }
        }

        if (prepared.Count == 0) throw new InvalidOperationException("No cue audio could be prepared for export.");
        CueScheduleInput[] scheduleInputs = prepared.Select(p => new CueScheduleInput(p.Cue.Start.TotalSeconds, p.Cue.End.TotalSeconds, p.MeasuredDuration.TotalSeconds)).ToArray();
        double requestedSeconds = options.TotalDuration is { } duration && duration > TimeSpan.Zero ? duration.TotalSeconds : 0;
        double lastRawEnd = prepared.Max(p => p.Cue.End.TotalSeconds + p.MeasuredDuration.TotalSeconds);
        double horizonSeconds = Math.Max(requestedSeconds, lastRawEnd + 2.0);
        IReadOnlyList<ScheduledClipSlot> slots = DubTimelineScheduler.Schedule(scheduleInputs, horizonSeconds, 1.0, 1.15, options.MaxDubSpeed);
        long timelineLength = checked((long)Math.Ceiling(Math.Max(horizonSeconds, slots.Count == 0 ? 0 : slots.Max(s => s.ExpectedEndSeconds)) * options.SampleRateHz));
        string fullOutput = Path.GetFullPath(outputPath);
        string directory = Path.GetDirectoryName(fullOutput) ?? Directory.GetCurrentDirectory();
        Directory.CreateDirectory(directory);
        string tempWav = Path.Combine(directory, $".{Path.GetFileName(fullOutput)}.{Guid.NewGuid():N}.wav");
        string extension = Path.GetExtension(fullOutput);
        string? tempM4a = null;
        try
        {
            await StreamMixToWavAsync(prepared, slots, timelineLength, options.SampleRateHz, tempWav, ct).ConfigureAwait(false);
            if (extension.Equals(".wav", StringComparison.OrdinalIgnoreCase))
            {
                File.Move(tempWav, fullOutput, overwrite: true);
            }
            else
            {
                tempM4a = Path.Combine(directory, $".{Path.GetFileName(fullOutput)}.{Guid.NewGuid():N}.m4a");
                await RunFfmpegAsync(["-y", "-i", tempWav, "-c:a", "aac", "-b:a", "192k", tempM4a], ct).ConfigureAwait(false);
                File.Move(tempM4a, fullOutput, overwrite: true);
            }
        }
        finally { TryDelete(tempWav); if (tempM4a is not null) TryDelete(tempM4a); }

        TimeSpan resultDuration = TimeSpan.FromSeconds(timelineLength / (double)options.SampleRateHz);
        progress?.Report((selected.Length, selected.Length, $"Exported dubbed audio ({selected.Length - skipped} cues)"));
        return new DubbedAudioExportResult(fullOutput, synthesized, reused, skipped, resultDuration);
    }

    private async Task StreamMixToWavAsync(IReadOnlyList<PreparedClip> prepared, IReadOnlyList<ScheduledClipSlot> slots, long totalSamples, int sampleRateHz, string outputPath, CancellationToken ct)
    {
        using var stream = new FileStream(outputPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 64 * 1024, FileOptions.SequentialScan);
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8.ToArray()); writer.Write(0); writer.Write("WAVE"u8.ToArray()); writer.Write("fmt "u8.ToArray()); writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(sampleRateHz); writer.Write(sampleRateHz * 2); writer.Write((short)2); writer.Write((short)16); writer.Write("data"u8.ToArray()); writer.Write(0);
        var active = new List<DecodedClip>();
        int next = 0;
        long writtenSamples = 0, dataBytes = 0;
        float[] block = new float[Math.Max(1, sampleRateHz)];
        while (writtenSamples < totalSamples)
        {
            ct.ThrowIfCancellationRequested();
            int count = (int)Math.Min(block.Length, totalSamples - writtenSamples);
            Array.Clear(block, 0, count);
            long blockEnd = writtenSamples + count;
            while (next < slots.Count && ToSampleIndex(slots[next].OnsetSeconds, sampleRateHz) < blockEnd)
            {
                ScheduledClipSlot slot = slots[next++];
                float[] samples = await DecodeAsync(prepared[slot.CueIndex].ClipPath, sampleRateHz, slot.SpeedFactor, ct).ConfigureAwait(false);
                active.Add(new DecodedClip(ToSampleIndex(slot.OnsetSeconds, sampleRateHz), samples));
            }
            for (int i = active.Count - 1; i >= 0; i--)
            {
                DecodedClip clip = active[i];
                long clipEnd = clip.StartSample + clip.Samples.LongLength;
                if (clipEnd <= writtenSamples) { active.RemoveAt(i); continue; }
                int from = (int)Math.Max(0, writtenSamples - clip.StartSample);
                int to = (int)Math.Min(clip.Samples.Length, blockEnd - clip.StartSample);
                for (int source = from; source < to; source++) block[(int)(clip.StartSample + source - writtenSamples)] += clip.Samples[source];
            }
            for (int i = 0; i < count; i++)
            {
                float value = Math.Clamp(float.IsFinite(block[i]) ? block[i] : 0, -1, 1);
                writer.Write((short)Math.Round(value * (value < 0 ? 32768.0 : 32767.0), MidpointRounding.AwayFromZero));
            }
            writtenSamples += count; dataBytes += count * 2L;
        }
        writer.Flush();
        stream.Position = 4; writer.Write(checked((int)(36 + dataBytes))); stream.Position = 40; writer.Write(checked((int)dataBytes)); writer.Flush();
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

    private static long ToSampleIndex(double seconds, int sampleRateHz) => checked((long)Math.Max(0, Math.Round(seconds * sampleRateHz)));
    private static long ToSampleIndex(TimeSpan time, int sampleRateHz) => ToSampleIndex(time.TotalSeconds, sampleRateHz);
    private static void TryDelete(string path) { try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { } }
    private static void TryKill(Process process, bool onlyIfRunning = false) { try { if (!onlyIfRunning || !process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { } }
}
