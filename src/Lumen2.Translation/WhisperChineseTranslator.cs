using Lumen2.Core.Models;
using Whisper.net;

namespace Lumen2.Translation;

/// <summary>
/// Offline Chinese-to-English speech translator built on Whisper.net 1.9.1 (Vulkan with CPU fallback)
/// and <see cref="AudioVadSegmenter"/> speech gating.
/// </summary>
public sealed class WhisperChineseTranslator : IStreamingChineseSpeechTranslator
{
    /// <summary>
    /// Natural Simplified Chinese seed prompt biasing character forms in native ASR mode without meta-instruction echo artifacts.
    /// </summary>
    public const string SimplifiedChinesePrompt = "嗯，这没什么。";

    private const int MinWhisperSamples = 1_600; // 100 ms at 16 kHz

    private static readonly VadSegmenterOptions DefaultTranslationVadOptions = new()
    {
        SileroThreshold = 0.18f,
        MinSpeechDuration = TimeSpan.FromMilliseconds(120),
        MinSilenceDuration = TimeSpan.FromMilliseconds(500),
        MaxSpeechDuration = TimeSpan.FromSeconds(10.5),
        SpeechPadding = TimeSpan.FromMilliseconds(160),
        MergeGapThreshold = TimeSpan.FromMilliseconds(450)
    };

    private readonly WhisperFactory _factory;
    private readonly WhisperProcessor _processor;
    private readonly AudioVadSegmenter _vadSegmenter;
    private readonly SemaphoreSlim _inferenceGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly bool _normalizeQuietSpeech;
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
        Action<string>? log = null,
        string? glossaryPrompt = null,
        string sourceLanguage = TranslationLanguages.DefaultSourceCode,
        bool translateToEnglish = true,
        bool normalizeQuietSpeech = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelPath);
        if (!File.Exists(modelPath))
        {
            throw new FileNotFoundException("Whisper GGML model file not found.", modelPath);
        }

        int effectiveThreads = threads is > 0
            ? threads.Value
            : Math.Max(2, Environment.ProcessorCount / 2);

        SourceLanguage = TranslationLanguages.NormalizeSourceLanguage(sourceLanguage);
        TranslatesToEnglish = translateToEnglish;
        _normalizeQuietSpeech = normalizeQuietSpeech;
        string sanitizedGlossary = translateToEnglish
            ? SanitizeAsciiGlossaryPrompt(glossaryPrompt)
            : SanitizeUtf8GlossaryPrompt(glossaryPrompt);
        GlossaryPrompt = sanitizedGlossary;

        ((WhisperFactory factory, WhisperProcessor processor), WhisperActiveRuntime activeRuntime, bool fellBack, _) =
            WhisperRuntimeConfigurator.InitializeWithFallback(
                modelPath,
                useVulkan,
                useGpu => BuildFactoryAndProcessor(
                    modelPath,
                    useGpu,
                    effectiveThreads,
                    sanitizedGlossary,
                    SourceLanguage,
                    TranslatesToEnglish),
                log);

        _factory = factory;
        _processor = processor;
        ActiveRuntime = activeRuntime;
        FellBackToCpu = fellBack;

        // Preserve Vulkan runtime ordering when Whisper uses Vulkan, while AudioVadSegmenter
        // executes Silero VAD tensors on CPU (UseGpu = false) to avoid ggml-vulkan abort on Silero ops.
        bool vadUseVulkan = activeRuntime == WhisperActiveRuntime.Vulkan;
        _vadSegmenter = new AudioVadSegmenter(
            vadModelPath,
            vadUseVulkan,
            vadOptions ?? DefaultTranslationVadOptions,
            log);
    }

    /// <summary>Sanitized vocabulary/name hint applied to this translator instance.</summary>
    public string GlossaryPrompt { get; }

    /// <summary>Configured source audio ISO language code (or <c>auto</c> for language detection).</summary>
    public string SourceLanguage { get; }

    /// <summary>True when Whisper translates speech directly to English; false when emitting native source ASR.</summary>
    public bool TranslatesToEnglish { get; }

    /// <summary>Most recent language detected by Whisper (especially useful when <see cref="SourceLanguage"/> is <c>auto</c>).</summary>
    public string? LastDetectedLanguage { get; private set; }

    /// <summary>
    /// Strips control characters and compacts whitespace for native non-English Stage-1 transcription prompts
    /// where UTF-8 character/domain names improve JA/KO/ZH proper-noun spelling.
    /// </summary>
    public static string SanitizeUtf8GlossaryPrompt(string? rawPrompt)
    {
        if (string.IsNullOrWhiteSpace(rawPrompt))
        {
            return string.Empty;
        }

        var sb = new System.Text.StringBuilder(Math.Min(rawPrompt.Length, 200));
        bool lastWasSpace = true;
        foreach (char ch in rawPrompt)
        {
            if (char.IsControl(ch))
            {
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (!lastWasSpace && sb.Length < 200)
                {
                    sb.Append(' ');
                    lastWasSpace = true;
                }

                continue;
            }

            if (sb.Length >= 200)
            {
                break;
            }

            sb.Append(ch);
            lastWasSpace = false;
        }

        return sb.ToString().Trim();
    }

    /// <summary>
    /// Strips non-ASCII characters (preventing CJK script leakage into Whisper translate mode) and
    /// compacts whitespace/length into a safe English vocabulary/name hint.
    /// </summary>
    public static string SanitizeAsciiGlossaryPrompt(string? rawPrompt)
    {
        if (string.IsNullOrWhiteSpace(rawPrompt))
        {
            return string.Empty;
        }

        var sb = new System.Text.StringBuilder(Math.Min(rawPrompt.Length, 200));
        bool lastWasSpace = true;
        foreach (char ch in rawPrompt)
        {
            if (ch > 127 || char.IsControl(ch))
            {
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (!lastWasSpace && sb.Length < 200)
                {
                    sb.Append(' ');
                    lastWasSpace = true;
                }

                continue;
            }

            if (sb.Length >= 200)
            {
                break;
            }

            sb.Append(ch);
            lastWasSpace = false;
        }

        return sb.ToString().Trim();
    }

    /// <inheritdoc />
    public WhisperActiveRuntime ActiveRuntime { get; }

    /// <summary>True when Whisper Vulkan execution was requested but fell back to CPU.</summary>
    public bool FellBackToCpu { get; }

    /// <summary>True when Whisper.net Silero VAD is active; false when using RMS-energy VAD.</summary>
    public bool IsUsingSileroVad => _vadSegmenter.IsUsingSileroVad;

    /// <inheritdoc />
    public Task<IReadOnlyList<TranslatedCue>> TranslateChunkAsync(
        ReadOnlyMemory<float> pcm16kMono,
        TimeSpan chunkStart,
        CancellationToken ct = default) =>
        TranslateChunkStreamingAsync(pcm16kMono, chunkStart, onSegmentTranslated: null, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<TranslatedCue>> TranslateChunkStreamingAsync(
        ReadOnlyMemory<float> pcm16kMono,
        TimeSpan chunkStart,
        Func<IReadOnlyList<TranslatedCue>, Task>? onSegmentTranslated,
        CancellationToken ct = default) =>
        TranslateChunkStreamingAsync(pcm16kMono, chunkStart, onSegmentTranslated, isFinalChunk: false, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<TranslatedCue>> TranslateChunkStreamingAsync(
        ReadOnlyMemory<float> pcm16kMono,
        TimeSpan chunkStart,
        Func<IReadOnlyList<TranslatedCue>, Task>? onSegmentTranslated,
        bool isFinalChunk,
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
            bool deferTrailingStubs = !isFinalChunk &&
                                      pcm16kMono.Length >= 7 * FfmpegAudioExtractor.TargetSampleRateHz;
            TimeSpan pcmDuration = TimeSpan.FromSeconds((double)pcm16kMono.Length / FfmpegAudioExtractor.TargetSampleRateHz);
            int boundaryToleranceSamples = FfmpegAudioExtractor.TargetSampleRateHz / 10; // 100 ms

            foreach (SpeechSegment speech in speechSegments)
            {
                effectiveCt.ThrowIfCancellationRequested();
                if (speech.SampleCount < MinWhisperSamples)
                {
                    continue;
                }

                bool touchesChunkEnd = deferTrailingStubs &&
                                       (pcm16kMono.Length - speech.EndSample) <= boundaryToleranceSamples;

                // Defer short trailing speech stubs cut off at the right chunk boundary;
                // the next overlapping chunk (chunkEnd - 3s) will translate the full unclipped sentence.
                if (touchesChunkEnd &&
                    speech.Duration <= TimeSpan.FromSeconds(2.2) &&
                    speech.Start >= pcmDuration - TimeSpan.FromSeconds(2.3))
                {
                    continue;
                }

                ReadOnlyMemory<float> slice = pcm16kMono.Slice(speech.StartSample, speech.SampleCount);
                if (_normalizeQuietSpeech)
                {
                    slice = NormalizeSpeechSegmentIfQuiet(slice);
                }

                var segmentCues = new List<TranslatedCue>();

                // Verified against Whisper.net 1.9.1: WhisperProcessor.ProcessAsync(ReadOnlyMemory<float>, CancellationToken)
                await foreach (SegmentData seg in _processor.ProcessAsync(slice, effectiveCt).ConfigureAwait(false))
                {
                    TimeSpan relStart = speech.Start + (seg.Start > TimeSpan.Zero ? seg.Start : TimeSpan.Zero);
                    TimeSpan relEnd = speech.Start + (seg.End > seg.Start ? seg.End : seg.Start + TimeSpan.FromMilliseconds(200));
                    if (relEnd > speech.End)
                    {
                        relEnd = speech.End;
                    }

                    // If a coalesced speech window touched the hard chunk boundary, drop a short trailing clipped sub-segment
                    // at the very end of the chunk so the overlapping next chunk translates the complete sentence.
                    if (touchesChunkEnd &&
                        relStart >= pcmDuration - TimeSpan.FromSeconds(1.8) &&
                        (pcmDuration - relEnd) <= TimeSpan.FromMilliseconds(250) &&
                        (relEnd - relStart) <= TimeSpan.FromSeconds(1.6))
                    {
                        continue;
                    }

                    if (seg.NoSpeechProbability > 0.75f && seg.Probability < 0.50f)
                    {
                        continue;
                    }

                    string segmentLang = !string.IsNullOrWhiteSpace(seg.Language)
                        ? seg.Language.Trim()
                        : SourceLanguage;
                    if (!string.IsNullOrWhiteSpace(seg.Language))
                    {
                        LastDetectedLanguage = segmentLang;
                    }

                    string targetLang = TranslatesToEnglish ? TranslationLanguages.DefaultTargetCode : segmentLang;
                    string? cleaned = SubtitleTextCleaner.CleanSegmentText(
                        seg.Text,
                        previousKept,
                        allowNativeSourceScript: !TranslatesToEnglish,
                        sourceLanguage: segmentLang,
                        targetLanguage: targetLang);
                    if (cleaned is null)
                    {
                        continue;
                    }

                    // Drop very low-confidence noise guesses and low-confidence music-note hallucinations
                    // without rejecting valid short dialogue due to a single low-probability proper noun or particle.
                    if (seg.Probability > 0f &&
                        ((cleaned.Length <= 18 && seg.Probability < 0.24f) ||
                         (SubtitleTextCleaner.ContainsMusicSymbol(cleaned) && seg.Probability < 0.55f)))
                    {
                        continue;
                    }

                    TimeSpan absStart = chunkStart + relStart;
                    TimeSpan absEnd = chunkStart + relEnd;
                    if (absEnd <= absStart)
                    {
                        absEnd = absStart + TimeSpan.FromMilliseconds(200);
                    }

                    var cue = TranslatesToEnglish
                        ? new TranslatedCue(absStart, absEnd, cleaned)
                        : new TranslatedCue(absStart, absEnd, cleaned, cleaned);
                    rawCues.Add(cue);
                    segmentCues.Add(cue);
                    previousKept = cleaned;
                }

                if (segmentCues.Count > 0 && onSegmentTranslated is not null)
                {
                    IReadOnlyList<TranslatedCue> partial = SubtitleTextCleaner.OptimizeTiming(segmentCues);
                    await onSegmentTranslated(partial).ConfigureAwait(false);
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
        int threads,
        string sanitizedGlossary,
        string sourceLanguage,
        bool translateToEnglish)
    {
        WhisperFactory? factory = null;
        try
        {
            // Verified against Whisper.net 1.9.1: WhisperFactory.FromPath + WhisperProcessorBuilder methods
            factory = WhisperFactory.FromPath(modelPath, new WhisperFactoryOptions { UseGpu = useGpu });
            WhisperProcessorBuilder builder = factory.CreateBuilder();

            string effectiveLang = ResolveEffectiveWhisperLanguage(modelPath, sourceLanguage);
            if (string.Equals(effectiveLang, "auto", StringComparison.OrdinalIgnoreCase))
            {
                builder.WithLanguageDetection();
            }
            else
            {
                builder.WithLanguage(effectiveLang);
            }

            if (translateToEnglish)
            {
                // Single-pass speech-to-English mode: omit Chinese/script prompts so Whisper never leaks untranslated glyphs.
                builder.WithTranslate();
                if (!string.IsNullOrEmpty(sanitizedGlossary))
                {
                    builder.WithPrompt($"Characters/terms: {sanitizedGlossary}");
                }
            }
            else
            {
                // Native ASR transcription mode feeding Stage-2 translator: apply Simplified Chinese normalization or UTF-8 terms.
                if (string.Equals(effectiveLang, "zh", StringComparison.OrdinalIgnoreCase))
                {
                    string prompt = string.IsNullOrEmpty(sanitizedGlossary)
                        ? SimplifiedChinesePrompt
                        : $"{SimplifiedChinesePrompt} {sanitizedGlossary}";
                    builder.WithPrompt(prompt);
                }
                else if (!string.IsNullOrEmpty(sanitizedGlossary))
                {
                    builder.WithPrompt(sanitizedGlossary);
                }
            }

            builder
                .WithNoContext()
                .WithProbabilities()
                .WithBeamSearchSamplingStrategy(b => b
                    .WithBeamSize(useGpu ? 4 : 2)
                    .WithPatience(1.0f))
                .WithMaxTokensPerSegment(128)
                .WithTemperature(0.0f)
                .WithTemperatureInc(0.2f)
                .WithNoSpeechThreshold(0.55f)
                .WithLogProbThreshold(-1.0f)
                .WithEntropyThreshold(2.4f)
                .WithThreads(threads);

            WhisperProcessor processor = builder.Build();
            return (factory, processor);
        }
        catch
        {
            factory?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Boosts genuinely quiet, already-VAD-detected speech segments without amplifying background silence before VAD.
    /// </summary>
    internal static ReadOnlyMemory<float> NormalizeSpeechSegmentIfQuiet(ReadOnlyMemory<float> segmentPcm)
    {
        ReadOnlySpan<float> span = segmentPcm.Span;
        if (span.IsEmpty)
        {
            return segmentPcm;
        }

        double sumSq = 0;
        float peak = 0f;
        for (int i = 0; i < span.Length; i++)
        {
            float sample = span[i];
            float abs = MathF.Abs(sample);
            if (abs > peak)
            {
                peak = abs;
            }

            sumSq += (double)sample * sample;
        }

        float rms = (float)Math.Sqrt(sumSq / span.Length);
        if (rms <= 0.002f || rms >= 0.04f || peak <= 0.003f)
        {
            return segmentPcm;
        }

        float gain = MathF.Min(0.08f / rms, MathF.Min(3.5f, 0.85f / peak));
        if (gain <= 1.05f)
        {
            return segmentPcm;
        }

        float[] scaled = new float[span.Length];
        for (int i = 0; i < span.Length; i++)
        {
            scaled[i] = Math.Clamp(span[i] * gain, -1.0f, 1.0f);
        }

        return scaled;
    }

    internal static string ResolveEffectiveWhisperLanguage(string modelPath, string sourceLanguage)
    {
        string normalized = TranslationLanguages.NormalizeSourceLanguage(sourceLanguage);
        if (string.Equals(normalized, "yue", StringComparison.OrdinalIgnoreCase))
        {
            string fileName = Path.GetFileName(modelPath);
            if (!fileName.Contains("large-v3", StringComparison.OrdinalIgnoreCase))
            {
                // Whisper v1/v2 base/medium only have "zh" token; only large-v3 has native "yue" token.
                return "zh";
            }
        }

        return normalized;
    }
}
