using Whisper.net;

namespace Lumen2.Translation;

/// <summary>
/// Configuration parameters shared by Silero neural VAD and pure-C# RMS-energy speech segmentation.
/// </summary>
public sealed record VadSegmenterOptions
{
    public static VadSegmenterOptions Default { get; } = new();

    public int SampleRateHz { get; init; } = FfmpegAudioExtractor.TargetSampleRateHz;
    public float SileroThreshold { get; init; } = 0.48f;
    public float RmsThreshold { get; init; } = 0.015f;
    public TimeSpan FrameDuration { get; init; } = TimeSpan.FromMilliseconds(20);
    public TimeSpan MinSpeechDuration { get; init; } = TimeSpan.FromMilliseconds(250);
    public TimeSpan MinSilenceDuration { get; init; } = TimeSpan.FromMilliseconds(400);
    public TimeSpan MaxSpeechDuration { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan SpeechPadding { get; init; } = TimeSpan.FromMilliseconds(150);
    public TimeSpan MergeGapThreshold { get; init; } = TimeSpan.Zero;
}

/// <summary>
/// Detects speech intervals in 16 kHz mono float32 PCM using Whisper.net's Silero VAD model
/// when present on disk, with a deterministic pure-C# RMS-energy fallback requiring zero model binaries.
/// </summary>
public sealed class AudioVadSegmenter : IAsyncDisposable
{
    private readonly VadSegmenterOptions _options;
    private readonly WhisperVadFactory? _vadFactory;
    private readonly WhisperVadProcessor? _vadProcessor;
    private readonly SemaphoreSlim _vadGate = new(1, 1);
    private readonly Action<string>? _log;
    private int _disposed;
    private int _vadFailureCount;
    private int _vadCircuitOpen;

    /// <summary>
    /// Initializes an <see cref="AudioVadSegmenter"/> using Silero VAD if <paramref name="vadModelPath"/>
    /// exists and loads cleanly, otherwise operating in pure-C# RMS-energy VAD mode.
    /// </summary>
    public AudioVadSegmenter(
        string? vadModelPath = null,
        bool useVulkan = true,
        VadSegmenterOptions? options = null,
        Action<string>? log = null)
    {
        _options = options ?? VadSegmenterOptions.Default;
        _log = log;

        if (!string.IsNullOrWhiteSpace(vadModelPath) && File.Exists(vadModelPath))
        {
            try
            {
                int threads = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 2));
                // Silero VAD must execute on CPU (useGpu: false); ggml-vulkan aborts on Silero ops.
                WhisperRuntimeConfigurator.ConfigureRuntimeOrder(useVulkan);
                (_vadFactory, _vadProcessor) = BuildSileroVad(vadModelPath, useGpu: false, threads, _options);
            }
            catch (Exception ex)
            {
                _log?.Invoke($"Silero VAD unavailable ({ex.GetType().Name}: {ex.Message}); falling back to RMS energy VAD.");
                _vadFactory = null;
                _vadProcessor = null;
            }
        }
    }

    /// <summary>True when Whisper.net's Silero neural VAD processor is active.</summary>
    public bool IsUsingSileroVad => _vadProcessor is not null;

    /// <summary>
    /// Detects speech segments in 16 kHz mono float32 PCM samples.
    /// </summary>
    public async Task<IReadOnlyList<SpeechSegment>> DetectSpeechAsync(
        ReadOnlyMemory<float> pcm16kMono,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        if (pcm16kMono.IsEmpty)
        {
            return [];
        }

        if (_vadProcessor is null || Volatile.Read(ref _vadCircuitOpen) != 0)
        {
            return DetectSpeechByRmsEnergy(pcm16kMono.Span, _options);
        }

        await _vadGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            // Verified against Whisper.net 1.9.1: WhisperVadProcessor.DetectSpeechAsync(ReadOnlyMemory<float>, CancellationToken)
            IReadOnlyList<VadSegmentData> rawSegments =
                await _vadProcessor.DetectSpeechAsync(pcm16kMono, ct).ConfigureAwait(false);

            IReadOnlyList<SpeechSegment> converted = ConvertVadSegments(rawSegments, pcm16kMono.Length, _options.SampleRateHz);
            if (_options.MergeGapThreshold > TimeSpan.Zero)
            {
                converted = ExtendSoftLeadIn(pcm16kMono.Span, converted, _options);
                converted = CoalesceSpeechSegments(converted, _options.MergeGapThreshold, _options.MaxSpeechDuration, _options.SampleRateHz);
            }

            return SplitOverlongSegments(pcm16kMono.Span, converted, _options.MaxSpeechDuration, _options.SampleRateHz);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (Interlocked.Increment(ref _vadFailureCount) >= 3)
            {
                Volatile.Write(ref _vadCircuitOpen, 1);
                _log?.Invoke("Silero VAD circuit opened after repeated failures; using RMS energy VAD.");
            }

            _log?.Invoke($"Silero VAD inference failed ({ex.GetType().Name}: {ex.Message}); falling back to RMS energy VAD.");
            return DetectSpeechByRmsEnergy(pcm16kMono.Span, _options);
        }
        finally
        {
            _vadGate.Release();
        }
    }

    /// <summary>
    /// Deterministic pure-C# RMS-energy speech activity detector with silence bridging,
    /// minimum speech gating, boundary padding, and max-segment splitting.
    /// </summary>
    public static IReadOnlyList<SpeechSegment> DetectSpeechByRmsEnergy(
        ReadOnlySpan<float> samples,
        VadSegmenterOptions? options = null)
    {
        if (samples.IsEmpty)
        {
            return [];
        }

        VadSegmenterOptions cfg = options ?? VadSegmenterOptions.Default;
        int sampleRate = Math.Max(1, cfg.SampleRateHz);
        int frameSamples = Math.Max(1, (int)Math.Round(cfg.FrameDuration.TotalSeconds * sampleRate));
        int frameCount = (samples.Length + frameSamples - 1) / frameSamples;

        float[] frameRms = new float[frameCount];
        bool[] activeFrames = new bool[frameCount];
        bool anySpeech = false;

        for (int f = 0; f < frameCount; f++)
        {
            int start = f * frameSamples;
            int len = Math.Min(frameSamples, samples.Length - start);
            float rms = ComputeRms(samples.Slice(start, len));
            frameRms[f] = rms;
            if (rms >= cfg.RmsThreshold)
            {
                activeFrames[f] = true;
                anySpeech = true;
            }
        }

        if (!anySpeech)
        {
            return [];
        }

        int maxSilenceFrames = Math.Max(0, (int)Math.Floor(cfg.MinSilenceDuration.TotalSeconds * sampleRate / frameSamples));
        List<(int StartFrame, int EndFrame)> runs = ExtractAndBridgeActiveRuns(activeFrames, maxSilenceFrames);

        int minSpeechSamples = Math.Max(1, (int)Math.Round(cfg.MinSpeechDuration.TotalSeconds * sampleRate));
        int padSamples = Math.Max(0, (int)Math.Round(cfg.SpeechPadding.TotalSeconds * sampleRate));
        int maxSpeechSamples = Math.Max(frameSamples, (int)Math.Round(cfg.MaxSpeechDuration.TotalSeconds * sampleRate));

        var paddedIntervals = new List<(int StartSample, int EndSample)>(runs.Count);
        foreach ((int startFrame, int endFrame) in runs)
        {
            int rawStart = startFrame * frameSamples;
            int rawEnd = Math.Min(samples.Length, endFrame * frameSamples);
            if (rawEnd - rawStart < minSpeechSamples)
            {
                continue;
            }

            int paddedStart = Math.Max(0, rawStart - padSamples);
            int paddedEnd = Math.Min(samples.Length, rawEnd + padSamples);

            if (paddedIntervals.Count > 0 && paddedStart <= paddedIntervals[^1].EndSample)
            {
                (int prevStart, int prevEnd) = paddedIntervals[^1];
                paddedIntervals[^1] = (prevStart, Math.Max(prevEnd, paddedEnd));
            }
            else
            {
                paddedIntervals.Add((paddedStart, paddedEnd));
            }
        }

        if (paddedIntervals.Count == 0)
        {
            return [];
        }

        var result = new List<SpeechSegment>(paddedIntervals.Count);
        foreach ((int intervalStart, int intervalEnd) in paddedIntervals)
        {
            int cursor = intervalStart;
            while (intervalEnd - cursor > maxSpeechSamples)
            {
                int splitSample = FindBestSplitSample(cursor, intervalEnd, maxSpeechSamples, frameSamples, frameRms, samples.Length);
                result.Add(CreateSegment(cursor, splitSample, sampleRate));
                cursor = splitSample;
            }

            if (intervalEnd > cursor)
            {
                result.Add(CreateSegment(cursor, intervalEnd, sampleRate));
            }
        }

        return result;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _vadGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_vadProcessor is not null)
            {
                // Always DisposeAsync on WhisperVadProcessor so in-flight native state unwinds safely.
                await _vadProcessor.DisposeAsync().ConfigureAwait(false);
            }

            _vadFactory?.Dispose();
        }
        finally
        {
            _vadGate.Release();
            _vadGate.Dispose();
        }
    }

    private static (WhisperVadFactory Factory, WhisperVadProcessor Processor) BuildSileroVad(
        string vadModelPath,
        bool useGpu,
        int threads,
        VadSegmenterOptions options)
    {
        // Verified against Whisper.net 1.9.1: WhisperVadFactory.FromPath + WhisperVadProcessorBuilder
        WhisperVadFactory? factory = null;
        try
        {
            factory = WhisperVadFactory.FromPath(vadModelPath, new WhisperFactoryOptions { UseGpu = useGpu });
            WhisperVadProcessor processor = factory.CreateBuilder()
                .WithThreshold(options.SileroThreshold)
                .WithMinSpeechDuration(options.MinSpeechDuration)
                .WithMinSilenceDuration(options.MinSilenceDuration)
                .WithMaxSpeechDuration(options.MaxSpeechDuration)
                .WithSpeechPadding(options.SpeechPadding)
                .WithThreads(threads)
                .WithUseGpu(useGpu)
                .Build();

            return (factory, processor);
        }
        catch
        {
            factory?.Dispose();
            throw;
        }
    }

    private static IReadOnlyList<SpeechSegment> ConvertVadSegments(
        IReadOnlyList<VadSegmentData> rawSegments,
        int totalSamples,
        int sampleRate)
    {
        if (rawSegments.Count == 0 || totalSamples == 0)
        {
            return [];
        }

        var result = new List<SpeechSegment>(rawSegments.Count);
        foreach (VadSegmentData seg in rawSegments)
        {
            int startSample = Math.Clamp((int)Math.Round(seg.Start.TotalSeconds * sampleRate), 0, totalSamples);
            int endSample = Math.Clamp((int)Math.Round(seg.End.TotalSeconds * sampleRate), startSample, totalSamples);
            if (endSample <= startSample)
            {
                continue;
            }

            result.Add(CreateSegment(startSample, endSample, sampleRate));
        }

        return result;
    }

    private static IReadOnlyList<SpeechSegment> ExtendSoftLeadIn(
        ReadOnlySpan<float> samples,
        IReadOnlyList<SpeechSegment> segments,
        VadSegmenterOptions options)
    {
        if (segments.Count == 0 || samples.IsEmpty)
        {
            return segments;
        }

        int sampleRate = Math.Max(1, options.SampleRateHz);
        int maxLookbackSamples = (int)Math.Round(0.36 * sampleRate);
        int windowSamples = Math.Max(1, (int)Math.Round(0.04 * sampleRate)); // 40 ms contiguous energy window
        int padSamples = Math.Max(0, (int)Math.Round(0.08 * sampleRate));
        float rmsFloor = Math.Max(0.010f, options.RmsThreshold * 0.8f);

        var extended = new List<SpeechSegment>(segments.Count);
        int previousEndSample = 0;

        for (int i = 0; i < segments.Count; i++)
        {
            SpeechSegment seg = segments[i];
            int floorSample = Math.Max(previousEndSample, seg.StartSample - maxLookbackSamples);
            int newStart = seg.StartSample;

            if (seg.StartSample - floorSample >= windowSamples)
            {
                int earliestActive = seg.StartSample;
                int quietStreak = 0;
                for (int cursor = seg.StartSample - windowSamples; cursor >= floorSample; cursor -= windowSamples)
                {
                    float rms = ComputeRms(samples.Slice(cursor, windowSamples));
                    if (rms >= rmsFloor)
                    {
                        earliestActive = cursor;
                        quietStreak = 0;
                    }
                    else if (++quietStreak > 1)
                    {
                        // Stop immediately once pre-speech audio turns quiet so silence/BGM gaps are never bridged.
                        break;
                    }
                }

                if (earliestActive < seg.StartSample)
                {
                    newStart = Math.Max(previousEndSample, earliestActive - padSamples);
                }
            }

            SpeechSegment updated = newStart < seg.StartSample
                ? CreateSegment(newStart, seg.EndSample, sampleRate)
                : seg;
            extended.Add(updated);
            previousEndSample = updated.EndSample;
        }

        return extended;
    }

    /// <summary>
    /// Enforces <paramref name="maxDuration"/> across VAD segments (including Silero runs that omit an internal
    /// pause) by splitting overlong segments at the lowest-RMS 20 ms frame inside the trailing 2.5 s search band.
    /// </summary>
    public static IReadOnlyList<SpeechSegment> SplitOverlongSegments(
        ReadOnlySpan<float> samples,
        IReadOnlyList<SpeechSegment> segments,
        TimeSpan maxDuration,
        int sampleRate = FfmpegAudioExtractor.TargetSampleRateHz)
    {
        if (segments.Count == 0 || maxDuration <= TimeSpan.Zero || samples.IsEmpty)
        {
            return segments;
        }

        int effectiveRate = Math.Max(1, sampleRate);
        int frameSamples = Math.Max(1, effectiveRate / 50); // 20 ms frame
        int maxSpeechSamples = Math.Max(frameSamples, (int)Math.Round(maxDuration.TotalSeconds * effectiveRate));
        int trailingWindowSamples = (int)Math.Round(2.5 * effectiveRate);

        bool anyOverlong = false;
        foreach (SpeechSegment seg in segments)
        {
            if (seg.SampleCount > maxSpeechSamples)
            {
                anyOverlong = true;
                break;
            }
        }

        if (!anyOverlong)
        {
            return segments;
        }

        var result = new List<SpeechSegment>(segments.Count + 4);
        foreach (SpeechSegment seg in segments)
        {
            int segStart = Math.Clamp(seg.StartSample, 0, samples.Length);
            int segEnd = Math.Clamp(seg.EndSample, segStart, samples.Length);
            if (segEnd - segStart <= maxSpeechSamples)
            {
                result.Add(seg);
                continue;
            }

            int cursor = segStart;
            while (segEnd - cursor > maxSpeechSamples)
            {
                int hardLimit = Math.Min(segEnd, cursor + maxSpeechSamples);
                int searchStart = Math.Max(cursor + frameSamples, hardLimit - Math.Min(maxSpeechSamples / 3, trailingWindowSamples));
                int bestSplit = FindLowestRmsSampleDirect(samples, searchStart, hardLimit, frameSamples);
                bestSplit = Math.Clamp(bestSplit, cursor + frameSamples, hardLimit);
                result.Add(CreateSegment(cursor, bestSplit, effectiveRate));
                cursor = bestSplit;
            }

            if (segEnd > cursor)
            {
                result.Add(CreateSegment(cursor, segEnd, effectiveRate));
            }
        }

        return result;
    }

    private static int FindLowestRmsSampleDirect(
        ReadOnlySpan<float> samples,
        int searchStartSample,
        int limitSample,
        int frameSamples)
    {
        int bestSample = limitSample;
        float lowestRms = float.MaxValue;
        for (int pos = searchStartSample; pos + frameSamples <= limitSample; pos += frameSamples)
        {
            float rms = ComputeRms(samples.Slice(pos, frameSamples));
            if (rms < lowestRms)
            {
                lowestRms = rms;
                bestSample = pos;
            }
        }

        return bestSample;
    }

    /// <summary>
    /// Coalesces adjacent or overlapping speech segments separated by at most <paramref name="maxGap"/>
    /// whenever the combined span does not exceed <paramref name="maxMergedDuration"/>.
    /// Prevents sentence fragmentation across short breath pauses and reduces redundant Whisper encoder passes.
    /// </summary>
    public static IReadOnlyList<SpeechSegment> CoalesceSpeechSegments(
        IReadOnlyList<SpeechSegment> segments,
        TimeSpan maxGap,
        TimeSpan maxMergedDuration,
        int sampleRate = FfmpegAudioExtractor.TargetSampleRateHz)
    {
        if (segments.Count <= 1 || maxGap < TimeSpan.Zero)
        {
            return segments;
        }

        int effectiveRate = Math.Max(1, sampleRate);
        var merged = new List<SpeechSegment>(segments.Count);
        SpeechSegment current = segments[0];

        for (int i = 1; i < segments.Count; i++)
        {
            SpeechSegment next = segments[i];
            TimeSpan gap = next.Start - current.End;
            TimeSpan combinedDuration = (next.End > current.End ? next.End : current.End) - current.Start;

            if (gap <= maxGap && combinedDuration <= maxMergedDuration)
            {
                int mergedEndSample = Math.Max(current.EndSample, next.EndSample);
                current = CreateSegment(current.StartSample, mergedEndSample, effectiveRate);
            }
            else
            {
                merged.Add(current);
                current = next;
            }
        }

        merged.Add(current);
        return merged;
    }

    private static List<(int StartFrame, int EndFrame)> ExtractAndBridgeActiveRuns(bool[] activeFrames, int maxSilenceFrames)
    {
        var runs = new List<(int StartFrame, int EndFrame)>();
        int idx = 0;

        while (idx < activeFrames.Length)
        {
            if (!activeFrames[idx])
            {
                idx++;
                continue;
            }

            int runStart = idx;
            while (idx < activeFrames.Length && activeFrames[idx])
            {
                idx++;
            }

            int runEnd = idx;
            if (runs.Count > 0 && runStart - runs[^1].EndFrame <= maxSilenceFrames)
            {
                (int prevStart, _) = runs[^1];
                runs[^1] = (prevStart, runEnd);
            }
            else
            {
                runs.Add((runStart, runEnd));
            }
        }

        return runs;
    }

    private static int FindBestSplitSample(
        int cursor,
        int intervalEnd,
        int maxSpeechSamples,
        int frameSamples,
        float[] frameRms,
        int totalSamples)
    {
        int hardLimit = Math.Min(intervalEnd, cursor + maxSpeechSamples);
        int searchStart = Math.Max(cursor + frameSamples, hardLimit - Math.Min(maxSpeechSamples / 4, 24_000));
        int startFrame = Math.Clamp(searchStart / frameSamples, 0, frameRms.Length - 1);
        int endFrame = Math.Clamp(hardLimit / frameSamples, startFrame, frameRms.Length - 1);

        int bestFrame = endFrame;
        float lowestRms = float.MaxValue;
        for (int f = startFrame; f <= endFrame; f++)
        {
            if (frameRms[f] < lowestRms)
            {
                lowestRms = frameRms[f];
                bestFrame = f;
            }
        }

        int candidate = Math.Clamp(bestFrame * frameSamples, cursor + frameSamples, hardLimit);
        return Math.Min(candidate, totalSamples);
    }

    private static float ComputeRms(ReadOnlySpan<float> slice)
    {
        if (slice.IsEmpty)
        {
            return 0f;
        }

        double sumSquares = 0;
        for (int i = 0; i < slice.Length; i++)
        {
            float sample = slice[i];
            if (float.IsFinite(sample))
            {
                sumSquares += (double)sample * sample;
            }
        }

        return (float)Math.Sqrt(sumSquares / slice.Length);
    }

    private static SpeechSegment CreateSegment(int startSample, int endSample, int sampleRate) =>
        new(
            startSample,
            endSample,
            TimeSpan.FromSeconds((double)startSample / sampleRate),
            TimeSpan.FromSeconds((double)endSample / sampleRate));
}
