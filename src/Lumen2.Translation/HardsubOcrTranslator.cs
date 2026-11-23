using System.Runtime.InteropServices;
using System.Text;
using Lumen2.Core.Models;
using RapidOcrNet;
using SkiaSharp;

namespace Lumen2.Translation;

/// <summary>One timestamped OCR reading emitted from a sampled video frame (internal pipeline unit).</summary>
internal sealed record OcrFrameObservation(TimeSpan Timestamp, string Text, float Confidence);

/// <summary>
/// Recognizes burned-in on-screen subtitles using <see cref="RapidOcr"/> ONNX models
/// with high-luminance pixel-diff deduplication and temporal line coalescing.
/// </summary>
public sealed class HardsubOcrTranslator : IOcrChunkExtractor
{
    private const double FrameSampleFps = FfmpegSubtitleFrameExtractor.DefaultSampleFps;
    private const double PixelDiffSkipThreshold = 2.5;
    private const float MinCharScore = 0.70f;

    private readonly IVideoSubtitleFrameExtractor _frameExtractor;
    private readonly Func<VideoSubtitleFrame, CancellationToken, (string Text, float Confidence)> _recognizeFrame;
    private readonly RapidOcr? _ownedOcr;
    private readonly SemaphoreSlim _ocrGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private int _disposed;

    public HardsubOcrTranslator(
        OcrModelSetDescriptor config,
        IVideoSubtitleFrameExtractor? frameExtractor = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        _frameExtractor = frameExtractor ?? new FfmpegSubtitleFrameExtractor();

        var ocr = new RapidOcr();
        int threads = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);
        using var sessionOptions = RapidOcr.GetDefaultSessionOptions(threads);
        ocr.InitModels(config.ModelSet, sessionOptions);
        _ownedOcr = ocr;

        RapidOcrOptions ocrOpts = config.UsesPPOCRv6
            ? RapidOcrOptions.PPOCRv6 with { LimitSideLen = 384, DoAngle = false, TextScore = MinCharScore }
            : RapidOcrOptions.Default with { ImgResize = 480, Padding = 20, DoAngle = false, TextScore = MinCharScore };

        _recognizeFrame = (frame, ct) => RunRapidOcrOnFrame(ocr, ocrOpts, frame, ct);
    }

    internal HardsubOcrTranslator(
        IVideoSubtitleFrameExtractor frameExtractor,
        Func<VideoSubtitleFrame, CancellationToken, (string Text, float Confidence)> recognizeFrame)
    {
        ArgumentNullException.ThrowIfNull(frameExtractor);
        ArgumentNullException.ThrowIfNull(recognizeFrame);
        _frameExtractor = frameExtractor;
        _recognizeFrame = recognizeFrame;
    }

    /// <summary>Convenience factory loading PP-OCR ONNX weights cleanly for <paramref name="sourceLanguage"/>.</summary>
    public static HardsubOcrTranslator FromModelManager(
        OcrModelManager modelManager,
        string? sourceLanguage,
        IVideoSubtitleFrameExtractor? frameExtractor = null)
    {
        ArgumentNullException.ThrowIfNull(modelManager);
        if (!modelManager.TryResolveModelSet(sourceLanguage, out RapidOcrModelSet modelSet, out bool usesV6))
        {
            throw new FileNotFoundException(
                $"Required OCR models for '{sourceLanguage ?? "zh"}' are not installed under '{modelManager.ModelsDirectory}'.");
        }

        return new HardsubOcrTranslator(new OcrModelSetDescriptor(modelSet, usesV6), frameExtractor);
    }

    /// <inheritdoc />
    public WhisperActiveRuntime ActiveRuntime => WhisperActiveRuntime.OcrOnnx;

    /// <inheritdoc />
    public async Task<OcrChunkExtractionResult> ExtractCuesFromChunkAsync(
        string mediaPath,
        TimeSpan chunkStart,
        TimeSpan chunkDuration,
        bool isFinalChunk,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        IReadOnlyList<VideoSubtitleFrame> frames = await _frameExtractor
            .ExtractFramesAsync(mediaPath, chunkStart, chunkDuration, FrameSampleFps, ct)
            .ConfigureAwait(false);

        if (frames.Count == 0)
        {
            return new OcrChunkExtractionResult([], HitEndOfMedia: true);
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        CancellationToken effectiveCt = linkedCts.Token;

        await _ocrGate.WaitAsync(effectiveCt).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            var observations = new List<OcrFrameObservation>(frames.Count);
            VideoSubtitleFrame? lastEvaluatedFrame = null;
            string lastText = string.Empty;
            float lastConfidence = 0f;

            foreach (VideoSubtitleFrame frame in frames)
            {
                effectiveCt.ThrowIfCancellationRequested();

                if (lastEvaluatedFrame is not null &&
                    lastEvaluatedFrame.Width == frame.Width &&
                    lastEvaluatedFrame.Height == frame.Height &&
                    ComputeHighLumaDiff(lastEvaluatedFrame.BgraPixels, frame.BgraPixels) < PixelDiffSkipThreshold)
                {
                    if (!string.IsNullOrEmpty(lastText))
                    {
                        observations.Add(new OcrFrameObservation(frame.Timestamp, lastText, lastConfidence));
                    }

                    continue;
                }

                (string recognized, float confidence) = _recognizeFrame(frame, effectiveCt);
                lastEvaluatedFrame = frame;
                lastText = recognized;
                lastConfidence = confidence;

                if (!string.IsNullOrEmpty(recognized))
                {
                    observations.Add(new OcrFrameObservation(frame.Timestamp, recognized, confidence));
                }
            }

            TimeSpan frameInterval = TimeSpan.FromSeconds(1.0 / FrameSampleFps);
            IReadOnlyList<TranslatedCue> cues = CoalesceFrameObservations(observations, frameInterval);
            return new OcrChunkExtractionResult(cues, HitEndOfMedia: false);
        }
        finally
        {
            _ocrGate.Release();
        }
    }

    /// <summary>
    /// Computes sampled difference focused on bright pixels (luma &gt;= 165) where burned subtitles sit,
    /// skipping redundant OCR when shifting background pixels are dark.
    /// </summary>
    internal static double ComputeHighLumaDiff(byte[] prevBgra, byte[] currBgra)
    {
        int len = Math.Min(prevBgra.Length, currBgra.Length);
        if (len < 4)
        {
            return 0;
        }

        long diff = 0;
        int samples = 0;
        for (int i = 0; i + 2 < len; i += 16)
        {
            int prevLuma = (prevBgra[i + 2] + prevBgra[i + 1] + prevBgra[i + 1] + prevBgra[i]) >> 2;
            int currLuma = (currBgra[i + 2] + currBgra[i + 1] + currBgra[i + 1] + currBgra[i]) >> 2;
            int prevBright = prevLuma >= 165 ? prevLuma : 0;
            int currBright = currLuma >= 165 ? currLuma : 0;
            diff += Math.Abs(prevBright - currBright);
            samples++;
        }

        return samples > 0 ? (double)diff / samples : 0;
    }

    internal static IReadOnlyList<TranslatedCue> CoalesceFrameObservations(
        IReadOnlyList<OcrFrameObservation> observations,
        TimeSpan frameInterval)
    {
        if (observations.Count == 0)
        {
            return [];
        }

        var cues = new List<TranslatedCue>();
        TimeSpan maxContinuationGap = frameInterval + TimeSpan.FromMilliseconds(250);

        TimeSpan activeStart = observations[0].Timestamp;
        TimeSpan activeLast = observations[0].Timestamp;
        string activeText = observations[0].Text;
        float activeScore = observations[0].Confidence;

        for (int i = 1; i < observations.Count; i++)
        {
            OcrFrameObservation obs = observations[i];
            TimeSpan gap = obs.Timestamp - activeLast;
            if (gap <= maxContinuationGap && AreMatchingOcrLines(activeText, obs.Text))
            {
                activeLast = obs.Timestamp;
                // Prefer cleaner/longer reading if OCR dropped a leading/trailing punctuation mark on one frame.
                if (obs.Text.Length > activeText.Length ||
                    (obs.Text.Length == activeText.Length && obs.Confidence > activeScore))
                {
                    activeText = obs.Text;
                    activeScore = obs.Confidence;
                }
            }
            else
            {
                TimeSpan end = activeLast + frameInterval;
                cues.Add(new TranslatedCue(activeStart, end, activeText, activeText));

                activeStart = obs.Timestamp;
                activeLast = obs.Timestamp;
                activeText = obs.Text;
                activeScore = obs.Confidence;
            }
        }

        cues.Add(new TranslatedCue(activeStart, activeLast + frameInterval, activeText, activeText));
        return cues;
    }

    internal static string AssembleSubtitleTextFromBlocks(IEnumerable<(float TopY, string Text, float Score)> blocks)
    {
        var kept = new List<(float TopY, string Text)>();
        foreach ((float topY, string rawText, float score) in blocks)
        {
            if (string.IsNullOrWhiteSpace(rawText))
            {
                continue;
            }

            string clean = rawText.Trim();
            if (IsTransientOcrArtifact(clean, score))
            {
                continue;
            }

            kept.Add((topY, clean));
        }

        if (kept.Count == 0)
        {
            return string.Empty;
        }

        kept.Sort(static (a, b) => a.TopY.CompareTo(b.TopY));
        var sb = new StringBuilder();
        foreach ((_, string text) in kept)
        {
            if (sb.Length > 0)
            {
                char prevLast = sb[^1];
                char nextFirst = text[0];
                bool bothEastAsian = IsCjkOrKanaOrHangul(prevLast) && IsCjkOrKanaOrHangul(nextFirst);
                if (!bothEastAsian)
                {
                    sb.Append(' ');
                }
            }

            sb.Append(text);
        }

        return sb.ToString().Trim();
    }

    private static (string Text, float Confidence) RunRapidOcrOnFrame(
        RapidOcr ocr,
        RapidOcrOptions options,
        VideoSubtitleFrame frame,
        CancellationToken ct)
    {
        using var bmp = new SKBitmap(frame.Width, frame.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        int expectedBytes = frame.Width * frame.Height * 4;
        if (frame.BgraPixels.Length < expectedBytes)
        {
            return (string.Empty, 0f);
        }

        Marshal.Copy(frame.BgraPixels, 0, bmp.GetPixels(), expectedBytes);
        OcrResult result = ocr.Detect(bmp, options);
        ct.ThrowIfCancellationRequested();

        if (result.TextBlocks is not { Length: > 0 })
        {
            return (string.Empty, 0f);
        }

        var blocks = new List<(float TopY, string Text, float Score)>(result.TextBlocks.Length);
        float scoreSum = 0f;
        int scoreCount = 0;
        foreach (TextBlock block in result.TextBlocks)
        {
            float blockScore = block.CharScores is { Length: > 0 }
                ? block.CharScores.Average()
                : 0f;
            if (blockScore < MinCharScore)
            {
                continue;
            }

            float topY = block.BoxPoints is { Length: > 0 } ? block.BoxPoints.Min(static p => p.Y) : 0f;
            blocks.Add((topY, block.Text ?? string.Empty, blockScore));
            scoreSum += blockScore;
            scoreCount++;
        }

        string assembled = AssembleSubtitleTextFromBlocks(blocks);
        float avgConfidence = scoreCount > 0 ? scoreSum / scoreCount : 0f;
        return (assembled, avgConfidence);
    }

    private static bool AreMatchingOcrLines(string first, string second)
    {
        if (string.Equals(first, second, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string a = StripPunctuationAndSpaces(first);
        string b = StripPunctuationAndSpaces(second);
        if (a.Length == 0 || b.Length == 0)
        {
            return false;
        }

        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        int maxLen = Math.Max(a.Length, b.Length);
        if (maxLen <= 2)
        {
            return false;
        }

        int dist = LevenshteinDistance(a, b);
        return 1.0 - ((double)dist / maxLen) >= 0.84;
    }

    private static bool IsTransientOcrArtifact(string text, float score)
    {
        int cjkCount = 0;
        int alphaNumCount = 0;
        foreach (char ch in text)
        {
            if (IsCjkOrKanaOrHangul(ch))
            {
                cjkCount++;
            }
            else if (char.IsLetterOrDigit(ch))
            {
                alphaNumCount++;
            }
        }

        if (cjkCount == 0 && alphaNumCount <= 2 && score < 0.94f)
        {
            return true;
        }

        return cjkCount == 0 && alphaNumCount == 0;
    }

    private static bool IsCjkOrKanaOrHangul(char ch) =>
        ch is (>= '\u4E00' and <= '\u9FFF')
            or (>= '\u3400' and <= '\u4DBF')
            or (>= '\u3040' and <= '\u30FF')
            or (>= '\uAC00' and <= '\uD7AF');

    private static string StripPunctuationAndSpaces(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char ch in text)
        {
            if (!char.IsWhiteSpace(ch) && !char.IsPunctuation(ch) && !char.IsSymbol(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
            }
        }

        return sb.ToString();
    }

    private static int LevenshteinDistance(string a, string b)
    {
        int[] prev = new int[b.Length + 1];
        int[] curr = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++)
        {
            prev[j] = j;
        }

        for (int i = 1; i <= a.Length; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }

            (prev, curr) = (curr, prev);
        }

        return prev[b.Length];
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _disposeCts.Cancel();
        await _ocrGate.WaitAsync().ConfigureAwait(false);
        try
        {
            _ownedOcr?.Dispose();
        }
        finally
        {
            _ocrGate.Release();
            _ocrGate.Dispose();
            _disposeCts.Dispose();
        }
    }
}

/// <summary>Resolved ONNX model bundle passed to <see cref="HardsubOcrTranslator"/>.</summary>
public sealed record OcrModelSetDescriptor(RapidOcrModelSet ModelSet, bool UsesPPOCRv6);
