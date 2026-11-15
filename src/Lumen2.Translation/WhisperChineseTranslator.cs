using Lumen2.Core.Models;
using Whisper.net;

namespace Lumen2.Translation;

/// <summary>
/// Offline Chinese-to-English speech translator built on Whisper.net 1.9.1 (Vulkan with CPU fallback)
/// and <see cref="AudioVadSegmenter"/> speech gating.
/// </summary>
public sealed class WhisperChineseTranslator : IChineseSpeechTranslator
{
    /// <summary>
    /// Simplified Chinese initial prompt recommended for Mandarin ASR/translation stability.
    /// </summary>
    public const string SimplifiedChinesePrompt = "你好，我们需要使用简体中文，以下是普通话的句子。";

    private const int MinWhisperSamples = 1_600; // 100 ms at 16 kHz

    private readonly WhisperFactory _factory;
    private readonly WhisperProcessor _processor;
    private readonly AudioVadSegmenter _vadSegmenter;
    private readonly SemaphoreSlim _inferenceGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private int _disposed;

    /// <summary>
    /// Initializes a <see cref="WhisperChineseTranslator"/> for the given GGML model file.
    /// </summary>
    /// <param name="modelPath">Path to the Whisper GGML translation model file (e.g. <c>ggml-medium-q5_0.bin</c> or <c>ggml-base.bin</c>).</param>
    /// <param name="vadModelPath">Optional path to Silero VAD model; when missing, pure-C# RMS VAD is used.</param>
    /// <param name="useVulkan">True to prefer Vulkan GPU execution with automatic CPU fallback.</param>
    /// <param name="threads">Optional CPU thread count; defaults to <c>Math.Max(2, Environment.ProcessorCount / 2)</c>.</param>
    /// <param name="vadOptions">Optional VAD threshold/duration settings.</param>
    /// <param name="log">Optional diagnostic logger for runtime selection and fallback events.</param>
    public WhisperChineseTranslator(
        string modelPath,
        string? vadModelPath = null,
        bool useVulkan = true,
        int? threads = null,
        VadSegmenterOptions? vadOptions = null,
        Action<string>? log = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelPath);
        if (!File.Exists(modelPath))
        {
            throw new FileNotFoundException("Whisper GGML model file not found.", modelPath);
        }

        int effectiveThreads = threads is > 0
            ? threads.Value
            : Math.Max(2, Environment.ProcessorCount / 2);

        ((WhisperFactory factory, WhisperProcessor processor), WhisperActiveRuntime activeRuntime, bool fellBack, _) =
            WhisperRuntimeConfigurator.InitializeWithFallback(
                modelPath,
                useVulkan,
                useGpu => BuildFactoryAndProcessor(modelPath, useGpu, effectiveThreads),
                log);

        _factory = factory;
        _processor = processor;
        ActiveRuntime = activeRuntime;
        FellBackToCpu = fellBack;

        // Preserve Vulkan runtime ordering when Whisper uses Vulkan, while AudioVadSegmenter
        // executes Silero VAD tensors on CPU (UseGpu = false) to avoid ggml-vulkan abort on Silero ops.
        bool vadUseVulkan = activeRuntime == WhisperActiveRuntime.Vulkan;
        _vadSegmenter = new AudioVadSegmenter(vadModelPath, vadUseVulkan, vadOptions, log);
    }

    /// <inheritdoc />
    public WhisperActiveRuntime ActiveRuntime { get; }

    /// <summary>True when Vulkan GPU execution was requested but fell back to CPU.</summary>
    public bool FellBackToCpu { get; }

    /// <summary>True when Whisper.net Silero VAD is active; false when using RMS-energy VAD.</summary>
    public bool IsUsingSileroVad => _vadSegmenter.IsUsingSileroVad;

    /// <inheritdoc />
    public async Task<IReadOnlyList<TranslatedCue>> TranslateChunkAsync(
        ReadOnlyMemory<float> pcm16kMono,
        TimeSpan chunkStart,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        if (pcm16kMono.IsEmpty)
        {
            return [];
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        CancellationToken effectiveCt = linkedCts.Token;

        await _inferenceGate.WaitAsync(effectiveCt).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            IReadOnlyList<SpeechSegment> speechSegments =
                await _vadSegmenter.DetectSpeechAsync(pcm16kMono, effectiveCt).ConfigureAwait(false);

            if (speechSegments.Count == 0)
            {
                return [];
            }

            var rawCues = new List<TranslatedCue>();
            string? previousKept = null;

            foreach (SpeechSegment speech in speechSegments)
            {
                effectiveCt.ThrowIfCancellationRequested();
                if (speech.SampleCount < MinWhisperSamples)
                {
                    continue;
                }

                ReadOnlyMemory<float> slice = pcm16kMono.Slice(speech.StartSample, speech.SampleCount);

                // Verified against Whisper.net 1.9.1: WhisperProcessor.ProcessAsync(ReadOnlyMemory<float>, CancellationToken)
                await foreach (SegmentData seg in _processor.ProcessAsync(slice, effectiveCt).ConfigureAwait(false))
                {
                    string? cleaned = SubtitleTextCleaner.CleanSegmentText(seg.Text, previousKept);
                    if (cleaned is null)
                    {
                        continue;
                    }

                    TimeSpan absStart = chunkStart + speech.Start + seg.Start;
                    TimeSpan absEnd = chunkStart + speech.Start + seg.End;
                    if (absEnd <= absStart)
                    {
                        absEnd = absStart + TimeSpan.FromMilliseconds(200);
                    }

                    rawCues.Add(new TranslatedCue(absStart, absEnd, cleaned));
                    previousKept = cleaned;
                }
            }

            return SubtitleTextCleaner.OptimizeTiming(rawCues);
        }
        finally
        {
            _inferenceGate.Release();
        }
    }

    /// <summary>
    /// Cancels active processing, drains any in-flight native inference call,
    /// and disposes Whisper resources asynchronously (never calls synchronous <c>WhisperProcessor.Dispose()</c>).
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _disposeCts.Cancel();

        await _inferenceGate.WaitAsync().ConfigureAwait(false);
        try
        {
            // Never call sync Dispose() on WhisperProcessor while processing; await DisposeAsync().
            await _processor.DisposeAsync().ConfigureAwait(false);
            _factory.Dispose();
            await _vadSegmenter.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _inferenceGate.Release();
            _inferenceGate.Dispose();
            _disposeCts.Dispose();
        }
    }

    private static (WhisperFactory Factory, WhisperProcessor Processor) BuildFactoryAndProcessor(
        string modelPath,
        bool useGpu,
        int threads)
    {
        WhisperFactory? factory = null;
        try
        {
            // Verified against Whisper.net 1.9.1: WhisperFactory.FromPath + WhisperProcessorBuilder methods
            factory = WhisperFactory.FromPath(modelPath, new WhisperFactoryOptions { UseGpu = useGpu });
            WhisperProcessor processor = factory.CreateBuilder()
                .WithLanguage("zh")
                .WithTranslate()
                .WithNoContext()
                .WithPrompt(SimplifiedChinesePrompt)
                .WithGreedySamplingStrategy()
                .WithNoSpeechThreshold(0.6f)
                .WithEntropyThreshold(2.4f)
                .WithThreads(threads)
                .Build();

            return (factory, processor);
        }
        catch
        {
            factory?.Dispose();
            throw;
        }
    }
}
