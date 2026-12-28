using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Lumen2.Translation;

/// <summary>OpenAI-compatible speech provider, including Voicebox.</summary>
public sealed class OpenAiCompatTtsProvider : IDubbingTtsProvider
{
    public const string DefaultEndpoint = "http://127.0.0.1:17493/v1";
    public const string DefaultModel = "tts-1";

    private readonly string _baseUrl;
    private readonly string _model;
    private readonly string _apiKey;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;

    public OpenAiCompatTtsProvider(string? endpoint = null, string? model = null, string? apiKey = null, HttpMessageHandler? handler = null)
    {
        _baseUrl = NormalizeBaseUrl(string.IsNullOrWhiteSpace(endpoint) ? DefaultEndpoint : endpoint);
        _model = string.IsNullOrWhiteSpace(model) ? DefaultModel : model.Trim();
        _apiKey = string.IsNullOrWhiteSpace(apiKey) ? Environment.GetEnvironmentVariable("OPENAI_API_KEY")?.Trim() ?? string.Empty : apiKey.Trim();
        _httpClient = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _ownsHttpClient = handler is null;
    }

    public string BackendName => "OpenAiCompat";
    public bool IsAvailable => Uri.TryCreate(_baseUrl, UriKind.Absolute, out _);

    public bool ProbeReachable(TimeSpan? timeout = null)
    {
        if (!Uri.TryCreate(_baseUrl, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) return false;

        try
        {
            using var client = new TcpClient();
            client.ConnectAsync(uri.Host, uri.Port).Wait(timeout ?? TimeSpan.FromMilliseconds(350));
            return client.Connected;
        }
        catch (Exception ex) when (ex is TimeoutException or SocketException or InvalidOperationException or UriFormatException)
        {
            return false;
        }
        catch (AggregateException ex) when (ex.InnerExceptions.Any(e => e is SocketException))
        {
            return false;
        }
    }

    internal static string NormalizeBaseUrl(string endpoint)
    {
        string value = endpoint.Trim().TrimEnd('/');
        foreach (string suffix in new[] { "/audio/speech", "/audio/voices" })
        {
            if (value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return value[..^suffix.Length].TrimEnd('/');
        }
        return value;
    }

    public async Task<DubbedClip> SynthesizeAsync(DubbingOptions options, string outputPath, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.Text)) throw new ArgumentException("Text is required.", nameof(options));
        if (!IsAvailable) throw new InvalidOperationException($"OpenAI-compatible endpoint is invalid: {_baseUrl}");

        var payload = new Dictionary<string, object?>
        {
            ["model"] = _model,
            ["input"] = options.Text,
            ["voice"] = string.IsNullOrWhiteSpace(options.VoiceId) ? "alloy" : options.VoiceId.Trim(),
            ["response_format"] = "wav",
            ["speed"] = Math.Clamp(options.BaseRate, 0.25, 4.0)
        };
        if (!string.IsNullOrWhiteSpace(options.StylePrompt)) payload["instructions"] = options.StylePrompt.Trim();

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/audio/speech")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        AddAuthorization(request);
        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.InnerException is SocketException || ex.Message.Contains("connection refused", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"OpenAI-compatible server is not reachable at {_baseUrl}: {ex.Message}", ex);
        }
        using (response)
        {
        if (!response.IsSuccessStatusCode) throw await CreateHttpErrorAsync(response, ct).ConfigureAwait(false);
        byte[] audio = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        string fullPath = Path.GetFullPath(outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath) ?? Directory.GetCurrentDirectory());
        string tempPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllBytesAsync(tempPath, audio, ct).ConfigureAwait(false);
            File.Move(tempPath, fullPath, overwrite: true);
        }
        finally { try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { } }
        return new DubbedClip(fullPath, AudioDurationProbe.MeasureDuration(fullPath, TimeSpan.Zero), payload["voice"]!.ToString()!, BackendName, [], false);
        }
    }

    public async Task<IReadOnlyList<VoiceInfo>> FetchVoicesAsync(CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{_baseUrl}/audio/voices");
        AddAuthorization(request);
        using HttpResponseMessage response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw await CreateHttpErrorAsync(response, ct).ConfigureAwait(false);
        try
        {
            using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (!document.RootElement.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("OpenAI-compatible voice response did not contain a data array.");
            return data.EnumerateArray().Select(v => new VoiceInfo(
                v.GetProperty("id").GetString() ?? string.Empty,
                v.TryGetProperty("name", out var name) ? name.GetString() ?? v.GetProperty("id").GetString() ?? string.Empty : v.GetProperty("id").GetString() ?? string.Empty,
                v.TryGetProperty("language", out var language) ? language.GetString() ?? "multi" : "multi", "Neutral"))
                .Where(v => !string.IsNullOrWhiteSpace(v.VoiceId)).ToArray();
        }
        catch (JsonException ex) { throw new InvalidOperationException("OpenAI-compatible voice response was not valid JSON.", ex); }
        catch (KeyNotFoundException ex) { throw new InvalidOperationException("OpenAI-compatible voice response was missing a voice id.", ex); }
    }

    private void AddAuthorization(HttpRequestMessage request)
    {
        if (!string.IsNullOrWhiteSpace(_apiKey)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
    }

    private static async Task<InvalidOperationException> CreateHttpErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        try
        {
            using JsonDocument json = JsonDocument.Parse(body);
            if (json.RootElement.TryGetProperty("error", out var error) && error.TryGetProperty("message", out var message))
                return new InvalidOperationException($"OpenAI-compatible TTS request failed: {message.GetString() ?? "Unknown error"}");
        }
        catch (JsonException) { }
        string detail = body.Length > 300 ? body[..300] + "…" : body;
        return new InvalidOperationException($"OpenAI-compatible TTS request failed with HTTP {(int)response.StatusCode} ({response.StatusCode}).{(string.IsNullOrWhiteSpace(detail) ? string.Empty : $" {detail}")}");
    }

    public ValueTask DisposeAsync()
    {
        if (_ownsHttpClient) _httpClient.Dispose();
        return ValueTask.CompletedTask;
    }
}
