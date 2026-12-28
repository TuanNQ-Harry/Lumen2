using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using Lumen2.Core.Models;

namespace Lumen2.Translation;

public sealed record VideoGlossaryResult(string Summary, IReadOnlyList<(string Source, string Target, string Note)> Terms)
{
    public string ToPromptBlock()
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(Summary)) sb.AppendLine("Scene summary: ").AppendLine(Summary.Trim());
        foreach (var term in Terms)
        {
            if (!string.IsNullOrWhiteSpace(term.Source))
                sb.Append("- ").Append(term.Source.Trim()).Append(" => ").Append(term.Target.Trim()).Append(" (").Append(term.Note.Trim()).AppendLine(")");
        }
        return sb.ToString().Trim();
    }
}

public sealed record CinemaCueInput(string Text, double SlotSeconds, string? SpeakerId = null, string? GenderHint = null);

public interface IAdvancedLlmTextTranslator : ITextTranslator
{
    Task<VideoGlossaryResult> ExtractGlossaryAsync(string sampleTranscript, string sourceLanguage, string targetLanguage, string? existingGlossary = null, CancellationToken ct = default);
    Task<IReadOnlyList<string>> TranslateCinemaBatchAsync(IReadOnlyList<CinemaCueInput> batch, IReadOnlyList<string> priorContext, IReadOnlyList<string> lookaheadContext, string sourceLanguage, string targetLanguage, string? glossaryAndSummary = null, bool enableReflectPass = true, CancellationToken ct = default);
    Task<string> TrimCueForDurationAsync(string translatedText, double targetSlotSeconds, string targetLanguage, CancellationToken ct = default);
}

/// <summary>
/// Free, zero-configuration fast multilingual translator using batched HTTPS requests cleanly cancellable on seek.
/// </summary>
public sealed partial class WebNeuralTextTranslator : ITextTranslator
{
    private const int MaxBatchSize = 12;
    private const int MaxFallbackParallelism = 4;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private int _disposed;

    public WebNeuralTextTranslator(HttpClient? httpClient = null)
    {
        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            _ownsHttpClient = true;
        }
    }

    /// <inheritdoc />
    public string BackendName => "Web Neural MT";

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> TranslateBatchAsync(
        IReadOnlyList<string> lines,
        string sourceLanguage,
        string targetLanguage,
        IReadOnlyList<string>? contextLines = null,
        string? glossaryPrompt = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (lines.Count == 0)
        {
            return [];
        }

        string sl = TranslationLanguages.ToWebTranslateLanguageCode(sourceLanguage);
        string tl = TranslationLanguages.ToWebTranslateLanguageCode(targetLanguage);
        if (string.Equals(sl, tl, StringComparison.OrdinalIgnoreCase))
        {
            return lines.ToArray();
        }

        var output = new string[lines.Count];
        for (int offset = 0; offset < lines.Count; offset += MaxBatchSize)
        {
            int count = Math.Min(MaxBatchSize, lines.Count - offset);
            string[] slice = new string[count];
            for (int i = 0; i < count; i++)
            {
                slice[i] = lines[offset + i].Replace('\r', ' ').Replace('\n', ' ').Trim();
            }

            string[] translated = await TranslateBatchSliceAsync(slice, sl, tl, ct).ConfigureAwait(false);
            Array.Copy(translated, 0, output, offset, count);
        }

        return output;
    }

    private const long GtxCooldownMs = 10 * 60 * 1000L;
    private long _gtxBlockedUntilTickCount64;

    private async Task<string[]> TranslateBatchSliceAsync(
        string[] slice,
        string sourceCode,
        string targetCode,
        CancellationToken ct)
    {
        if (slice.Length == 1)
        {
            return [await TranslateSingleLineAsync(slice[0], sourceCode, targetCode, ct).ConfigureAwait(false)];
        }

        string joined = string.Join('\n', slice);
        string raw = await TranslateSingleLineAsync(joined, sourceCode, targetCode, ct).ConfigureAwait(false);
        string[] parts = raw.Split('\n', StringSplitOptions.None)
            .Select(static p => p.Trim())
            .ToArray();

        if (parts.Length == slice.Length && Array.TrueForAll(parts, static p => p.Length > 0))
        {
            return parts;
        }

        // Fallback cleanly to individual per-line calls if the neural model merged/split newlines.
        var individual = new string[slice.Length];
        using var gate = new SemaphoreSlim(MaxFallbackParallelism, MaxFallbackParallelism);
        Task[] tasks = Enumerable.Range(0, slice.Length).Select(async i =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                individual[i] = await TranslateSingleLineAsync(slice[i], sourceCode, targetCode, ct).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }).ToArray();
        await Task.WhenAll(tasks).ConfigureAwait(false);

        return individual;
    }

    private bool IsGtxCircuitOpen()
    {
        long until = Volatile.Read(ref _gtxBlockedUntilTickCount64);
        return until > 0 && Environment.TickCount64 < until;
    }

    private static void AddBrowserHeaders(HttpRequestMessage request)
    {
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
    }

    private async Task<string> TranslateSingleLineAsync(
        string text,
        string sourceCode,
        string targetCode,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        if (!IsGtxCircuitOpen())
        {
            string gtxUrl =
                $"https://translate.googleapis.com/translate_a/single?client=gtx&sl={Uri.EscapeDataString(sourceCode)}&tl={Uri.EscapeDataString(targetCode)}&dt=t";

            using var content = new FormUrlEncodedContent([new KeyValuePair<string, string>("q", text)]);
            using var request = new HttpRequestMessage(HttpMethod.Post, gtxUrl) { Content = content };
            AddBrowserHeaders(request);

            try
            {
                using HttpResponseMessage response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    string json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    return ParseGoogleGtxResponse(json);
                }

                // Avoid repeated blocked requests to translate.googleapis.com after 429/403/503.
                if ((int)response.StatusCode is 429 or 403 or 503)
                {
                    Volatile.Write(
                        ref _gtxBlockedUntilTickCount64,
                        Math.Max(1L, Environment.TickCount64 + GtxCooldownMs));
                }
            }
            catch (HttpRequestException)
            {
                // Transient transport error on primary GTX endpoint; fail over cleanly below.
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                // HttpClient.Timeout is a transport failure, not a seek/session cancellation.
            }
        }

        return await TranslateViaClients5Async(text, sourceCode, targetCode, ct).ConfigureAwait(false);
    }

    private async Task<string> TranslateViaClients5Async(
        string text,
        string sourceCode,
        string targetCode,
        CancellationToken ct)
    {
        const string clients5Url = "https://clients5.google.com/translate_a/t?client=dict-chrome-ex";

        using var content = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("sl", sourceCode),
            new KeyValuePair<string, string>("tl", targetCode),
            new KeyValuePair<string, string>("q", text),
        ]);
        using var request = new HttpRequestMessage(HttpMethod.Post, clients5Url) { Content = content };
        AddBrowserHeaders(request);

        using HttpResponseMessage response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        string json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return ParseClients5Response(json);
    }

    internal static string ParseClients5Response(string json)
    {
        using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array)
        {
            return string.Empty;
        }

        var sb = new System.Text.StringBuilder();
        foreach (System.Text.Json.JsonElement item in doc.RootElement.EnumerateArray())
        {
            if (item.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                sb.Append(item.GetString());
            }
            else if (item.ValueKind == System.Text.Json.JsonValueKind.Array
                && item.GetArrayLength() > 0
                && item[0].ValueKind == System.Text.Json.JsonValueKind.String)
            {
                sb.Append(item[0].GetString());
            }
        }

        return sb.ToString().Trim();
    }

    internal static string ParseGoogleGtxResponse(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
        {
            return string.Empty;
        }

        JsonElement sentences = doc.RootElement[0];
        if (sentences.ValueKind != JsonValueKind.Array)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        foreach (JsonElement item in sentences.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Array && item.GetArrayLength() > 0 &&
                item[0].ValueKind == JsonValueKind.String)
            {
                sb.Append(item[0].GetString());
            }
        }

        return sb.ToString().Trim();
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && _ownsHttpClient)
        {
            _httpClient.Dispose();
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Context-aware subtitle dialogue translator supporting OpenAI-compatible HTTP endpoints
/// (OpenAI, DeepSeek, Groq, Ollama, LM Studio) as well as native Gemini REST endpoints.
/// </summary>
public sealed partial class LlmDialogueTextTranslator : IAdvancedLlmTextTranslator
{
    private const long DefaultRateLimitCooldownMs = 65_000L;
    private const long AuthErrorCooldownMs = 5 * 60_000L;
    private const long MaxHeaderCooldownMs = 10 * 60_000L;

    private readonly string _endpointUrl;
    private readonly string _modelName;
    private readonly string[] _apiKeys;
    private readonly long[] _keyCooldownUntilTickCount64;
    private readonly object _keyRotationLock = new();
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private int _activeKeyIndex;
    private int _disposed;

    [GeneratedRegex(@"^\s*\[\d+\s*(?:\|[^\]]*)?\]\s*")]
    private static partial Regex BatchBracketPrefixRegex();

    internal static string StripLeadingBatchBracketPrefix(string text) =>
        BatchBracketPrefixRegex().Replace(text, string.Empty);

    [GeneratedRegex(@"^\s*\[(?<idx>\d+)(?:\s*\|\s*[^\]]+)?\]\s*(?<text>.+)$", RegexOptions.Compiled)]
    private static partial Regex NumberedLineRegex();

    [GeneratedRegex(@"/models/(?<model>[^/:]+):generateContent", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex GeminiModelPathRegex();

    public LlmDialogueTextTranslator(
        string endpointUrl,
        string modelName,
        string? apiKey = null,
        HttpClient? httpClient = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(endpointUrl);
        _apiKeys = ParseApiKeys(ResolveRawApiKey(apiKey)).ToArray();
        _keyCooldownUntilTickCount64 = new long[_apiKeys.Length];
        _endpointUrl = NormalizeEndpointUrl(endpointUrl, modelName);
        _modelName = string.IsNullOrWhiteSpace(modelName)
            ? TryExtractModelFromGenerateContentUrl(_endpointUrl) ?? "qwen2.5:3b"
            : modelName.Trim();
        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            _ownsHttpClient = true;
        }
    }

    /// <inheritdoc />
    public string BackendName => $"LLM ({_modelName})";

    /// <summary>Gets the normalized request URL used for diagnostics/testing (without credentials).</summary>
    public string EndpointUrl => _endpointUrl;

    /// <summary>Gets the number of unique API keys configured for automatic rate-limit rotation.</summary>
    public int KeyCount => _apiKeys.Length;

    /// <summary>Gets the zero-based index of the currently active API key in the pool.</summary>
    public int ActiveKeyIndex
    {
        get
        {
            lock (_keyRotationLock)
            {
                return _activeKeyIndex;
            }
        }
    }

    /// <summary>Splits comma-, semicolon-, or newline-separated API keys cleanly while preserving order.</summary>
    public static IReadOnlyList<string> ParseApiKeys(string? rawKeys)
    {
        if (string.IsNullOrWhiteSpace(rawKeys))
        {
            return [];
        }

        string[] tokens = rawKeys.Split(['\r', '\n', ',', ';'], StringSplitOptions.RemoveEmptyEntries);
        var unique = new List<string>(tokens.Length);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string token in tokens)
        {
            string cleaned = token.Trim().Trim('"', '\'');
            if (cleaned.Length > 0 && seen.Add(cleaned))
            {
                unique.Add(cleaned);
            }
        }

        return unique;
    }

    /// <summary>Normalizes base localhost URLs (e.g. Ollama <c>:11434</c>, LM Studio <c>:1234</c>) to chat-completions routes.</summary>
    public static string NormalizeEndpointUrl(string rawUrl) =>
        NormalizeEndpointUrl(rawUrl, modelName: null);

    /// <summary>Normalizes LLM endpoints including base Google AI Studio and Vertex AI hosts.</summary>
    public static string NormalizeEndpointUrl(string rawUrl, string? modelName)
    {
        string trimmed = rawUrl.Trim();
        int queryIndex = trimmed.IndexOf('?');
        string query = queryIndex >= 0 ? trimmed[queryIndex..] : string.Empty;
        trimmed = (queryIndex >= 0 ? trimmed[..queryIndex] : trimmed).TrimEnd('/');
        if (trimmed.Length == 0)
        {
            return trimmed;
        }

        if (!trimmed.Contains("://", StringComparison.Ordinal))
        {
            string scheme = trimmed.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) ||
                            trimmed.StartsWith("127.0.0.1", StringComparison.Ordinal)
                ? "http://"
                : "https://";
            trimmed = scheme + trimmed;
        }

        bool isGenerativeLanguageHost = trimmed.Contains("generativelanguage.googleapis.com", StringComparison.OrdinalIgnoreCase);
        bool isAiPlatformHost = trimmed.Contains("aiplatform.googleapis.com", StringComparison.OrdinalIgnoreCase);

        if (isGenerativeLanguageHost || isAiPlatformHost)
        {
            string? urlModel = TryExtractModelFromGenerateContentUrl(trimmed);
            string resolvedModel = !string.IsNullOrWhiteSpace(modelName)
                ? modelName.Trim()
                : !string.IsNullOrWhiteSpace(urlModel)
                    ? urlModel
                    : "gemini-2.5-flash";

            if (trimmed.Contains(":generateContent", StringComparison.OrdinalIgnoreCase))
            {
                string normalized = !string.IsNullOrWhiteSpace(modelName)
                    ? GeminiModelPathRegex().Replace(trimmed, $"/models/{resolvedModel}:generateContent")
                    : trimmed;
                return normalized + query;
            }

            if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            {
                return trimmed;
            }

            return isAiPlatformHost
                ? $"https://aiplatform.googleapis.com/v1/publishers/google/models/{resolvedModel}:generateContent{query}"
                : $"https://generativelanguage.googleapis.com/v1beta/models/{resolvedModel}:generateContent{query}";
        }

        if (trimmed.Contains(":generateContent", StringComparison.OrdinalIgnoreCase) ||
            trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed + query;
        }

        if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            return $"{trimmed}/chat/completions{query}";
        }

        return $"{trimmed}/v1/chat/completions{query}";
    }

    private static string? TryExtractModelFromGenerateContentUrl(string url)
    {
        Match m = GeminiModelPathRegex().Match(url);
        return m.Success ? m.Groups["model"].Value : null;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> TranslateBatchAsync(
        IReadOnlyList<string> lines,
        string sourceLanguage,
        string targetLanguage,
        IReadOnlyList<string>? contextLines = null,
        string? glossaryPrompt = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (lines.Count == 0)
        {
            return [];
        }

        const int maxRequestLines = 16;
        if (lines.Count > maxRequestLines)
        {
            var bounded = new List<string>(lines.Count);
            for (int offset = 0; offset < lines.Count; offset += maxRequestLines)
            {
                int count = Math.Min(maxRequestLines, lines.Count - offset);
                IReadOnlyList<string> part = await TranslateBatchAsync(
                    lines.Skip(offset).Take(count).ToArray(), sourceLanguage, targetLanguage, contextLines, glossaryPrompt, ct).ConfigureAwait(false);
                bounded.AddRange(part);
            }

            return bounded;
        }

        string systemPrompt = BuildSystemPrompt(sourceLanguage, targetLanguage, glossaryPrompt);
        string userPrompt = BuildUserPrompt(lines, contextLines);
        string rawResponse = await ExecuteWithKeyRotationAsync(systemPrompt, userPrompt, ct).ConfigureAwait(false);

        if (TryParseNumberedLines(rawResponse, lines.Count, out string[] parsed))
        {
            return parsed;
        }

        throw new InvalidOperationException($"LLM response did not return {lines.Count} aligned subtitle lines.");
    }

    public async Task<VideoGlossaryResult> ExtractGlossaryAsync(string sampleTranscript, string sourceLanguage, string targetLanguage, string? existingGlossary = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sampleTranscript)) return new VideoGlossaryResult(string.Empty, []);
        try
        {
            string prompt = $"Extract a compact video-wide scene summary and at most 15 recurring terms, names, relationship/pronoun/register rules for translation from {sourceLanguage} to {targetLanguage}. Preserve rules such as Vietnamese anh/em. Return strict JSON only: {{ \"summary\": \"...\", \"terms\": [{{ \"source\": \"...\", \"target\": \"...\", \"note\": \"...\" }}] }}. Existing glossary, if any: {existingGlossary ?? string.Empty}\nTranscript sample:\n{sampleTranscript}";
            string raw = await ExecuteWithKeyRotationAsync("You extract translation continuity metadata. Return JSON only.", prompt, ct).ConfigureAwait(false);
            string json = StripJsonFence(raw);
            using JsonDocument doc = JsonDocument.Parse(json);
            string summary = doc.RootElement.TryGetProperty("summary", out JsonElement summaryEl) && summaryEl.ValueKind == JsonValueKind.String ? summaryEl.GetString() ?? string.Empty : string.Empty;
            var terms = new List<(string Source, string Target, string Note)>();
            if (doc.RootElement.TryGetProperty("terms", out JsonElement termsEl) && termsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement term in termsEl.EnumerateArray().Take(15))
                {
                    string source = term.TryGetProperty("source", out JsonElement s) ? s.GetString() ?? string.Empty : string.Empty;
                    string target = term.TryGetProperty("target", out JsonElement t) ? t.GetString() ?? string.Empty : string.Empty;
                    string note = term.TryGetProperty("note", out JsonElement n) ? n.GetString() ?? string.Empty : string.Empty;
                    if (source.Length > 0) terms.Add((source, target, note));
                }
            }
            return new VideoGlossaryResult(summary, terms);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return new VideoGlossaryResult(string.Empty, []); }
    }

    public async Task<IReadOnlyList<string>> TranslateCinemaBatchAsync(IReadOnlyList<CinemaCueInput> batch, IReadOnlyList<string> priorContext, IReadOnlyList<string> lookaheadContext, string sourceLanguage, string targetLanguage, string? glossaryAndSummary = null, bool enableReflectPass = true, CancellationToken ct = default)
    {
        if (batch.Count == 0) return [];
        string system = BuildSystemPrompt(sourceLanguage, targetLanguage, glossaryAndSummary) + " Speak naturally and concisely for cinema dubbing; preserve exact cue count and meaning.";
        var prompt = new StringBuilder();
        prompt.AppendLine("<glossary_and_scene>").AppendLine(glossaryAndSummary ?? string.Empty).AppendLine("</glossary_and_scene>");
        prompt.AppendLine("<previous_content>").AppendLine(string.Join("\n", priorContext)).AppendLine("</previous_content>");
        prompt.AppendLine("<subsequent_content>").AppendLine(string.Join("\n", lookaheadContext)).AppendLine("</subsequent_content>");
        prompt.AppendLine("Translate each cue one-for-one:");
        prompt.AppendLine("Output ONLY [0] <translation> — DO NOT echo any duration hint (like | 2.4s) in your output.");
        for (int i = 0; i < batch.Count; i++)
        {
            prompt.Append('[').Append(i).Append(" | ").Append(batch[i].SlotSeconds.ToString("0.###", CultureInfo.InvariantCulture)).Append('s');
            if (!string.IsNullOrWhiteSpace(batch[i].SpeakerId))
            {
                prompt.Append(" | ").Append(batch[i].SpeakerId);
                if (batch[i].GenderHint is "M" or "F") prompt.Append('(').Append(batch[i].GenderHint).Append(')');
            }
            prompt.Append("] ").AppendLine(batch[i].Text);
        }
        string firstRaw = await ExecuteWithKeyRotationAsync(system, prompt.ToString(), ct).ConfigureAwait(false);
        if (!TryParseNumberedLines(firstRaw, batch.Count, out string[] first)) throw new InvalidOperationException("Cinema translation response was not aligned.");
        if (!enableReflectPass) return first;
        try
        {
            string reflectPrompt = "Polish these cinema dubbing lines for natural, concise, speakable delivery. Preserve meaning and exact numbered line count.\n" + string.Join("\n", first.Select((line, i) => $"[{i}] {line}"));
            string reflectedRaw = await ExecuteWithKeyRotationAsync(system, reflectPrompt, ct).ConfigureAwait(false);
            return TryParseNumberedLines(reflectedRaw, batch.Count, out string[] reflected) ? reflected : first;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return first; }
    }

    public async Task<string> TrimCueForDurationAsync(string translatedText, double targetSlotSeconds, string targetLanguage, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(translatedText)) return translatedText;
        translatedText = StripLeadingBatchBracketPrefix(translatedText);
        try
        {
            string raw = await ExecuteWithKeyRotationAsync("You tighten dubbed dialogue without changing its core meaning.", $"Rewrite this {targetLanguage} line naturally to fit {targetSlotSeconds.ToString("0.###", CultureInfo.InvariantCulture)} seconds. Return only the revised line:\n{translatedText}", ct).ConfigureAwait(false);
            string result = StripLeadingBatchBracketPrefix(StripJsonFence(raw).Trim());
            return !string.IsNullOrWhiteSpace(result) && result.Length <= translatedText.Trim().Length ? result : translatedText;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return translatedText; }
    }

    private static string StripJsonFence(string text)
    {
        string value = text.Trim();
        if (value.StartsWith("```", StringComparison.Ordinal))
        {
            int newline = value.IndexOf('\n');
            int end = value.LastIndexOf("```", StringComparison.Ordinal);
            if (newline >= 0 && end > newline) value = value[(newline + 1)..end].Trim();
        }
        return value;
    }

    private async Task<string> ExecuteWithKeyRotationAsync(string systemPrompt, string userPrompt, CancellationToken ct)
    {
        bool isGemini = IsGeminiNativeEndpoint(_endpointUrl);
        if (_apiKeys.Length == 0)
        {
            return isGemini
                ? await SendGeminiGenerateContentAsync(systemPrompt, userPrompt, string.Empty, ct).ConfigureAwait(false)
                : await SendOpenAiChatCompletionsAsync(systemPrompt, userPrompt, string.Empty, ct).ConfigureAwait(false);
        }

        List<int> candidates = GetCandidateKeyIndices();
        LlmHttpException? lastRotatableError = null;

        foreach (int idx in candidates)
        {
            string key = _apiKeys[idx];
            try
            {
                string responseText = isGemini
                    ? await SendGeminiGenerateContentAsync(systemPrompt, userPrompt, key, ct).ConfigureAwait(false)
                    : await SendOpenAiChatCompletionsAsync(systemPrompt, userPrompt, key, ct).ConfigureAwait(false);

                lock (_keyRotationLock)
                {
                    _activeKeyIndex = idx;
                    _keyCooldownUntilTickCount64[idx] = 0;
                }

                return responseText;
            }
            catch (LlmHttpException ex) when (IsRotatableKeyError(ex.StatusCode))
            {
                lastRotatableError = ex;
                lock (_keyRotationLock)
                {
                    _keyCooldownUntilTickCount64[idx] = Math.Max(1L, Environment.TickCount64 + ex.SuggestedCooldownMs);
                    if (_apiKeys.Length > 1)
                    {
                        _activeKeyIndex = (idx + 1) % _apiKeys.Length;
                    }
                }
            }
        }

        throw lastRotatableError!;
    }

    private List<int> GetCandidateKeyIndices()
    {
        long now = Environment.TickCount64;
        var ready = new List<int>(_apiKeys.Length);
        int earliestIdx = 0;
        long earliestUntil = long.MaxValue;

        lock (_keyRotationLock)
        {
            for (int offset = 0; offset < _apiKeys.Length; offset++)
            {
                int idx = (_activeKeyIndex + offset) % _apiKeys.Length;
                long until = _keyCooldownUntilTickCount64[idx];
                if (until <= 0 || now >= until)
                {
                    ready.Add(idx);
                }
                else if (until < earliestUntil)
                {
                    earliestUntil = until;
                    earliestIdx = idx;
                }
            }
        }

        if (ready.Count == 0)
        {
            long remaining = Math.Max(1L, earliestUntil - now);
            throw new LlmHttpException(
                $"All configured LLM API keys are cooling down; retry in {remaining} ms.",
                null,
                remaining);
        }

        return ready;
    }

    private static bool IsRotatableKeyError(System.Net.HttpStatusCode? statusCode) =>
        statusCode is System.Net.HttpStatusCode.TooManyRequests
            or System.Net.HttpStatusCode.Unauthorized
            or System.Net.HttpStatusCode.Forbidden
            or System.Net.HttpStatusCode.PaymentRequired;

    private async Task<string> SendOpenAiChatCompletionsAsync(
        string systemPrompt,
        string userPrompt,
        string apiKey,
        CancellationToken ct)
    {
        var payload = new
        {
            model = _modelName,
            temperature = 0.1,
            messages = new object[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userPrompt }
            }
        };

        string json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        using var request = new HttpRequestMessage(HttpMethod.Post, _endpointUrl)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

        if (!string.IsNullOrEmpty(apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        using HttpResponseMessage response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
        await EnsureSuccessOrThrowDetailedAsync(response, ct).ConfigureAwait(false);

        string responseBody = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using JsonDocument doc = JsonDocument.Parse(responseBody);
        return doc.RootElement
            .GetProperty("choices")[0]
            .GetProperty("message")
            .GetProperty("content")
            .GetString() ?? string.Empty;
    }

    private async Task<string> SendGeminiGenerateContentAsync(
        string systemPrompt,
        string userPrompt,
        string apiKey,
        CancellationToken ct)
    {
        var payload = new
        {
            systemInstruction = new { parts = new[] { new { text = systemPrompt } } },
            contents = new[] { new { role = "user", parts = new[] { new { text = userPrompt } } } },
            generationConfig = new
            {
                temperature = 0.1,
                thinkingConfig = _modelName.StartsWith("gemini-2.5-", StringComparison.OrdinalIgnoreCase)
                    ? new { thinkingBudget = 0 }
                    : null
            }
        };

        string json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        using var request = new HttpRequestMessage(HttpMethod.Post, _endpointUrl)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

        if (!string.IsNullOrEmpty(apiKey))
        {
            request.Headers.Add("x-goog-api-key", apiKey);
        }

        using HttpResponseMessage response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
        await EnsureSuccessOrThrowDetailedAsync(response, ct).ConfigureAwait(false);

        string responseBody = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using JsonDocument doc = JsonDocument.Parse(responseBody);
        if (!doc.RootElement.TryGetProperty("candidates", out JsonElement candidates) ||
            candidates.ValueKind != JsonValueKind.Array || candidates.GetArrayLength() == 0 ||
            !candidates[0].TryGetProperty("content", out JsonElement content) ||
            content.ValueKind != JsonValueKind.Object ||
            !content.TryGetProperty("parts", out JsonElement parts) ||
            parts.ValueKind != JsonValueKind.Array)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        foreach (JsonElement part in parts.EnumerateArray())
        {
            if (part.TryGetProperty("thought", out JsonElement thoughtEl) &&
                thoughtEl.ValueKind == JsonValueKind.True)
            {
                continue;
            }

            if (part.TryGetProperty("text", out JsonElement textEl) &&
                textEl.ValueKind == JsonValueKind.String)
            {
                sb.Append(textEl.GetString());
            }
        }

        return sb.ToString();
    }

    private static async Task EnsureSuccessOrThrowDetailedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        string detail = string.Empty;
        try
        {
            string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(body))
            {
                using JsonDocument doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("error", out JsonElement err) &&
                    err.ValueKind == JsonValueKind.Object &&
                    err.TryGetProperty("message", out JsonElement msgEl) &&
                    msgEl.ValueKind == JsonValueKind.String)
                {
                    detail = msgEl.GetString() ?? string.Empty;
                }
                else
                {
                    detail = body.Length > 220 ? body[..220] : body;
                }
            }
        }
        catch (JsonException)
        {
            // Fall through to HTTP reason status below when error response isn't JSON.
        }

        long cooldownMs = ResolveCooldownMs(response);
        string message = string.IsNullOrWhiteSpace(detail)
            ? $"HTTP {(int)response.StatusCode} ({response.ReasonPhrase})"
            : $"HTTP {(int)response.StatusCode}: {detail}";
        throw new LlmHttpException(message, response.StatusCode, cooldownMs);
    }

    private static long ResolveCooldownMs(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter is { } retryAfter)
        {
            if (retryAfter.Delta is { } delta)
            {
                return Math.Clamp((long)delta.TotalMilliseconds, 5_000L, MaxHeaderCooldownMs);
            }

            if (retryAfter.Date is { } retryDate)
            {
                double diffMs = (retryDate - DateTimeOffset.UtcNow).TotalMilliseconds;
                return Math.Clamp((long)diffMs, 5_000L, MaxHeaderCooldownMs);
            }
        }

        return response.StatusCode == System.Net.HttpStatusCode.TooManyRequests
            ? DefaultRateLimitCooldownMs
            : AuthErrorCooldownMs;
    }

    private sealed class LlmHttpException(
        string message,
        System.Net.HttpStatusCode? statusCode,
        long suggestedCooldownMs)
        : HttpRequestException(message, null, statusCode)
    {
        public long SuggestedCooldownMs { get; } = suggestedCooldownMs;
    }

    private static string BuildSystemPrompt(string sourceLanguage, string targetLanguage, string? glossaryPrompt)
    {
        string sourceName = TranslationLanguages.GetPromptLanguageName(sourceLanguage);
        string targetName = TranslationLanguages.GetPromptLanguageName(targetLanguage);
        string normTarget = TranslationLanguages.NormalizeTargetLanguage(targetLanguage);

        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture,
            $"You are an expert drama and video subtitle translator translating dialogue from {sourceName} into natural, idiomatic {targetName}. ");
        sb.Append("Inputs come from speech recognition (ASR) or burned-in subtitle OCR, so Chinese spoken 'ta' may be mis-transcribed as 他 instead of 她, or subjects and objects (I/you/he/she/they) may be omitted. ");
        sb.Append("Use the prior dialogue context and character names or hints to resolve who is speaking to whom, accurately distinguish 'he/him/his' vs 'she/her/hers' (never default blindly to 'he/his' or literal 'yourself' when context clearly refers to a woman/third party), and keep gender and perspective strictly consistent across lines. ");
        if (string.Equals(normTarget, "vi", StringComparison.OrdinalIgnoreCase))
        {
            sb.Append(
                "For Vietnamese: AVOID stiff textbook 'tôi / bạn' in casual, romantic, family, or peer dialogue. " +
                "Infer relationship, age, and gender from scene context and stay strictly consistent across lines: use natural 'anh / em' for couples, flirtation, affectionate teasing, or older-male/younger-female (or 'chị / em' if female is older), casual 'tao / mày' or 'mình / cậu' for close peers, 'con / bố / mẹ' in family talk, and 'tôi / anh / chị / cô / sếp / ngài' (not 'bạn') with strangers or superiors. ");
        }

        if (!string.IsNullOrWhiteSpace(glossaryPrompt))
        {
            sb.Append("Keep these character names, genders, pronouns, and terms consistent: ").Append(glossaryPrompt.Trim()).Append(". ");
        }

        sb.Append("Output ONLY the translated lines in exact format [0] <translation>, [1] <translation>, one per input index, without commentary or markdown.");
        return sb.ToString();
    }

    private static string BuildUserPrompt(IReadOnlyList<string> lines, IReadOnlyList<string>? contextLines)
    {
        var sb = new StringBuilder();
        if (contextLines is { Count: > 0 })
        {
            sb.AppendLine("Recent prior dialogue context (for pronoun/tone continuity only, DO NOT output these):");
            foreach (string ctx in contextLines)
            {
                if (!string.IsNullOrWhiteSpace(ctx))
                {
                    sb.Append("- ").AppendLine(ctx.Trim());
                }
            }

            sb.AppendLine();
        }

        sb.AppendLine("Translate each numbered line below 1-for-1:");
        for (int i = 0; i < lines.Count; i++)
        {
            sb.Append('[').Append(i).Append("] ").AppendLine(lines[i]);
        }

        return sb.ToString().TrimEnd();
    }

    internal static bool TryParseNumberedLines(string rawResponse, int expectedCount, out string[] parsed)
    {
        parsed = new string[expectedCount];
        rawResponse = StripThinkingBlocks(rawResponse);
        if (string.IsNullOrWhiteSpace(rawResponse))
        {
            return false;
        }

        var map = new Dictionary<int, string>(expectedCount);
        foreach (string rawLine in rawResponse.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            Match m = NumberedLineRegex().Match(line);
            if (m.Success &&
                int.TryParse(m.Groups["idx"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx) &&
                idx >= 0 && idx < expectedCount)
            {
                map[idx] = StripLeadingBatchBracketPrefix(m.Groups["text"].Value.Trim());
            }
        }

        if (map.Count == expectedCount)
        {
            for (int i = 0; i < expectedCount; i++)
            {
                parsed[i] = map[i];
            }

            return true;
        }

        string[] plain = rawResponse
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(static l => StripLeadingBatchBracketPrefix(l.Trim()))
            .Where(static l => l.Length > 0 && !l.StartsWith("```", StringComparison.Ordinal))
            .ToArray();

        if (plain.Length == expectedCount)
        {
            parsed = plain;
            return true;
        }

        return false;
    }

    internal static string StripThinkingBlocks(string text) =>
        Regex.Replace(text, @"<think>.*?</think>", string.Empty, RegexOptions.IgnoreCase | RegexOptions.Singleline).Trim();

    private static bool IsGeminiNativeEndpoint(string url) =>
        url.Contains(":generateContent", StringComparison.OrdinalIgnoreCase);

    private static string ResolveRawApiKey(string? explicitKey)
    {
        if (!string.IsNullOrWhiteSpace(explicitKey))
        {
            return explicitKey.Trim();
        }

        return Environment.GetEnvironmentVariable("LUMEN2_TRANSLATE_API_KEY")?.Trim() ?? string.Empty;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && _ownsHttpClient)
        {
            _httpClient.Dispose();
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Caching, fault-tolerant Stage-2 translator coordinating primary LLM/WebNeural backends with zero-overhead line cache.
/// </summary>
public sealed class SmartResilientTextTranslator : IAdvancedLlmTextTranslator
{
    private const int MaxCacheEntries = 8_000;
    private readonly ITextTranslator? _primaryLlm;
    private readonly ITextTranslator? _webFallback;
    private readonly SecondaryTranslationBackend _mode;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly ConcurrentDictionary<(string SourceLang, string TargetLang, string GlossaryTag, string Text), (string Translated, bool FromMultiLineBatch)> _cache = new();
    private string? _lastError;
    private string? _fallbackWarning;
    private long _primaryCooldownUntilTicks;
    private int _disposed;

    public SmartResilientTextTranslator(
        SecondaryTranslationBackend mode = SecondaryTranslationBackend.Auto,
        ITextTranslator? primaryLlm = null,
        ITextTranslator? webFallback = null,
        Func<DateTimeOffset>? utcNow = null)
    {
        _mode = mode;
        _primaryLlm = primaryLlm;
        _webFallback = webFallback;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    /// <inheritdoc />
    public string BackendName => (_mode, _primaryLlm) switch
    {
        (SecondaryTranslationBackend.LlmEndpoint, { } llm) => llm.BackendName,
        (SecondaryTranslationBackend.Auto, { } llm) => $"{llm.BackendName} + Web",
        _ => _webFallback?.BackendName ?? "None"
    };

    /// <summary>Last non-cancellation error message observed when Stage-2 backend failed, or null.</summary>
    public string? LastError => Volatile.Read(ref _lastError);

    public string? FallbackWarning => Volatile.Read(ref _fallbackWarning);

    private bool PrimaryAvailable =>
        _primaryLlm is IAdvancedLlmTextTranslator &&
        _mode is SecondaryTranslationBackend.Auto or SecondaryTranslationBackend.LlmEndpoint &&
        !(_utcNow().UtcTicks < Volatile.Read(ref _primaryCooldownUntilTicks));

    public async Task<VideoGlossaryResult> ExtractGlossaryAsync(string sampleTranscript, string sourceLanguage, string targetLanguage, string? existingGlossary = null, CancellationToken ct = default)
    {
        if (!PrimaryAvailable) return new VideoGlossaryResult(string.Empty, []);
        try { var result = await ((IAdvancedLlmTextTranslator)_primaryLlm!).ExtractGlossaryAsync(sampleTranscript, sourceLanguage, targetLanguage, existingGlossary, ct).ConfigureAwait(false); Volatile.Write(ref _fallbackWarning, null); return result; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { RecordPrimaryFailure(ex); return new VideoGlossaryResult(string.Empty, []); }
    }

    public async Task<IReadOnlyList<string>> TranslateCinemaBatchAsync(IReadOnlyList<CinemaCueInput> batch, IReadOnlyList<string> priorContext, IReadOnlyList<string> lookaheadContext, string sourceLanguage, string targetLanguage, string? glossaryAndSummary = null, bool enableReflectPass = true, CancellationToken ct = default)
    {
        if (PrimaryAvailable)
        {
            try { var result = await ((IAdvancedLlmTextTranslator)_primaryLlm!).TranslateCinemaBatchAsync(batch, priorContext, lookaheadContext, sourceLanguage, targetLanguage, glossaryAndSummary, enableReflectPass, ct).ConfigureAwait(false); Volatile.Write(ref _fallbackWarning, null); return result; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { RecordPrimaryFailure(ex); }
        }
        if (_webFallback is not null)
            return await _webFallback.TranslateBatchAsync(batch.Select(c => c.Text).ToArray(), sourceLanguage, targetLanguage, priorContext, glossaryAndSummary, ct).ConfigureAwait(false);
        return batch.Select(c => c.Text).ToArray();
    }

    public async Task<string> TrimCueForDurationAsync(string translatedText, double targetSlotSeconds, string targetLanguage, CancellationToken ct = default)
    {
        if (!PrimaryAvailable) return translatedText;
        try { return await ((IAdvancedLlmTextTranslator)_primaryLlm!).TrimCueForDurationAsync(translatedText, targetSlotSeconds, targetLanguage, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { RecordPrimaryFailure(ex); return translatedText; }
    }

    private void RecordPrimaryFailure(Exception ex)
    {
        Volatile.Write(ref _lastError, ex.Message);
        int cooldownSeconds = ex.Message.Contains("429", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("quota", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("404", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("401", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("403", StringComparison.OrdinalIgnoreCase) ? 120 : 30;
        Volatile.Write(ref _primaryCooldownUntilTicks, _utcNow().AddSeconds(cooldownSeconds).UtcTicks);
        Volatile.Write(ref _fallbackWarning, SummarizeFallbackReason(ex));
    }

    internal static string SummarizeFallbackReason(Exception ex)
    {
        string message = ex.Message;
        if (message.Contains("429", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("quota", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("rate limit", StringComparison.OrdinalIgnoreCase))
        {
            return "LLM quota/rate limit (HTTP 429) — using Web MT";
        }

        if (message.Contains("404", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            return "LLM model/endpoint error (HTTP 404) — using Web MT";
        }

        if (message.Contains("401", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("403", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("unauthor", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("forbidden", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("authentication", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("auth", StringComparison.OrdinalIgnoreCase))
        {
            return "LLM auth error — using Web MT";
        }

        return "LLM fallback — using Web MT";
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> TranslateBatchAsync(
        IReadOnlyList<string> lines,
        string sourceLanguage,
        string targetLanguage,
        IReadOnlyList<string>? contextLines = null,
        string? glossaryPrompt = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (lines.Count == 0)
        {
            return [];
        }

        string normSrc = TranslationLanguages.NormalizeSourceLanguage(sourceLanguage);
        string normTgt = TranslationLanguages.NormalizeTargetLanguage(targetLanguage);
        string glossaryTag = ComputeGlossaryTag(glossaryPrompt);
        bool isBatchLlmPass = lines.Count > 1 &&
                              _mode is SecondaryTranslationBackend.Auto or SecondaryTranslationBackend.LlmEndpoint &&
                              _primaryLlm is not null;

        string[] result = new string[lines.Count];
        var uncachedIndices = new List<int>(lines.Count);
        var uncachedLines = new List<string>(lines.Count);

        for (int i = 0; i < lines.Count; i++)
        {
            string line = lines[i]?.Trim() ?? string.Empty;
            if (line.Length == 0)
            {
                result[i] = string.Empty;
                continue;
            }

            if (_cache.TryGetValue((normSrc, normTgt, glossaryTag, line), out var cached) &&
                (!isBatchLlmPass || cached.FromMultiLineBatch))
            {
                result[i] = cached.Translated;
            }
            else
            {
                uncachedIndices.Add(i);
                uncachedLines.Add(line);
            }
        }

        if (uncachedLines.Count == 0)
        {
            return result;
        }

        (IReadOnlyList<string> translated, bool degraded) = await ExecuteWithFallbackAsync(
            uncachedLines, normSrc, normTgt, contextLines, glossaryPrompt, ct).ConfigureAwait(false);

        if (_cache.Count > MaxCacheEntries)
        {
            _cache.Clear();
        }

        bool fromMultiLineBatch = lines.Count > 1;
        for (int j = 0; j < uncachedIndices.Count && j < translated.Count; j++)
        {
            int idx = uncachedIndices[j];
            string cleanOut = string.IsNullOrWhiteSpace(translated[j]) ? uncachedLines[j] : translated[j].Trim();
            result[idx] = cleanOut;
            _cache[(normSrc, normTgt, glossaryTag, uncachedLines[j])] =
                (cleanOut, degraded ? false : fromMultiLineBatch);
        }

        Volatile.Write(ref _lastError, null);
        return result;
    }

    private async Task<(IReadOnlyList<string> Lines, bool Degraded)> ExecuteWithFallbackAsync(
        IReadOnlyList<string> uncachedLines,
        string sourceLanguage,
        string targetLanguage,
        IReadOnlyList<string>? contextLines,
        string? glossaryPrompt,
        CancellationToken ct)
    {
        Exception? primaryError = null;
        if (_mode is SecondaryTranslationBackend.Auto or SecondaryTranslationBackend.LlmEndpoint &&
            _primaryLlm is not null &&
            !(_mode == SecondaryTranslationBackend.Auto && _webFallback is not null &&
              _utcNow().UtcTicks < Volatile.Read(ref _primaryCooldownUntilTicks)))
        {
            try
            {
                IReadOnlyList<string> translated = await _primaryLlm.TranslateBatchAsync(
                    uncachedLines, sourceLanguage, targetLanguage, contextLines, glossaryPrompt, ct).ConfigureAwait(false);
                Volatile.Write(ref _fallbackWarning, null);
                Volatile.Write(ref _primaryCooldownUntilTicks, 0);
                return (translated, false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (_mode == SecondaryTranslationBackend.Auto && _webFallback is not null)
            {
                primaryError = ex;
                int cooldownSeconds = ex.Message.Contains("429", StringComparison.OrdinalIgnoreCase) ||
                                      ex.Message.Contains("quota", StringComparison.OrdinalIgnoreCase) ||
                                      ex.Message.Contains("404", StringComparison.OrdinalIgnoreCase) ||
                                      ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
                                      ex.Message.Contains("401", StringComparison.OrdinalIgnoreCase) ||
                                      ex.Message.Contains("403", StringComparison.OrdinalIgnoreCase)
                    ? 120
                    : 30;
                Volatile.Write(ref _primaryCooldownUntilTicks, _utcNow().AddSeconds(cooldownSeconds).UtcTicks);
                Volatile.Write(ref _fallbackWarning, SummarizeFallbackReason(ex));
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _lastError, ex.Message);
                throw;
            }
        }

        if (_webFallback is not null)
        {
            try
            {
                return (await _webFallback.TranslateBatchAsync(
                    uncachedLines, sourceLanguage, targetLanguage, contextLines, glossaryPrompt, ct).ConfigureAwait(false), true);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _lastError, primaryError is not null
                    ? $"LLM error ({primaryError.Message}); Web fallback error ({ex.Message})"
                    : ex.Message);
                throw;
            }
        }

        throw new InvalidOperationException("No Stage-2 text translation backend is configured.");
    }

    private static string ComputeGlossaryTag(string? glossaryPrompt)
    {
        if (string.IsNullOrWhiteSpace(glossaryPrompt))
        {
            return string.Empty;
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(glossaryPrompt.Trim())))[..12];
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_primaryLlm is not null)
        {
            await _primaryLlm.DisposeAsync().ConfigureAwait(false);
        }

        if (_webFallback is not null)
        {
            await _webFallback.DisposeAsync().ConfigureAwait(false);
        }
    }
}
