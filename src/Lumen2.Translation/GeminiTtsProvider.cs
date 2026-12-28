using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lumen2.Translation;

/// <summary>Gemini native audio TTS provider using the configured API key(s).</summary>
public sealed class GeminiTtsProvider : IDubbingTtsProvider
{
    public const string DefaultModelName = "gemini-2.5-flash-preview-tts";
    public const string DefaultVoiceName = "Charon";
    private static readonly string[] KnownVoices = ["Charon", "Fenrir", "Orus", "Kore", "Aoede", "Puck"];
    private readonly string[] _apiKeys;
    private readonly string _endpointUrl;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _modelName;

    public GeminiTtsProvider(string? apiKey = null, string? endpointUrl = null, string? modelName = null, HttpClient? httpClient = null)
    {
        string rawKeys = string.IsNullOrWhiteSpace(apiKey) ? (Environment.GetEnvironmentVariable("GEMINI_API_KEY") ?? string.Empty) : apiKey;
        _apiKeys = rawKeys.Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        _modelName = string.IsNullOrWhiteSpace(modelName) ? DefaultModelName : modelName.Trim();
        _endpointUrl = BuildEndpointUrl(endpointUrl, _modelName);
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
        _ownsHttpClient = httpClient is null;
    }

    public string BackendName => "GeminiTts";
    public bool IsAvailable => _apiKeys.Length > 0;

    internal static string BuildEndpointUrl(string? endpointUrl, string modelName)
    {
        if (string.IsNullOrWhiteSpace(endpointUrl) || endpointUrl.Contains("generativelanguage.googleapis.com", StringComparison.OrdinalIgnoreCase))
            return $"https://generativelanguage.googleapis.com/v1beta/models/{modelName}:generateContent";
        var trimmed = endpointUrl.TrimEnd('/');
        return trimmed.EndsWith(":generateContent", StringComparison.OrdinalIgnoreCase)
            ? trimmed : $"{trimmed}/v1beta/models/{modelName}:generateContent";
    }

    internal static string ResolveVoiceName(string? voiceId)
    {
        var value = voiceId?.Trim();
        return !string.IsNullOrWhiteSpace(value) && (KnownVoices.Contains(value, StringComparer.OrdinalIgnoreCase) ||
            (!value.Contains('-') && value.All(char.IsLetter))) ? value : DefaultVoiceName;
    }

    internal static string BuildRequestPayloadJson(DubbingOptions options)
    {
        var director = !string.IsNullOrWhiteSpace(options.StylePrompt)
            ? $"{options.StylePrompt!.Trim()}: {options.Text}"
            : options.TargetLanguage.StartsWith("vi", StringComparison.OrdinalIgnoreCase)
                ? $"Deliver in natural, expressive Vietnamese cinema dubbing style with warm pacing and clear emotion: {options.Text}"
                : $"Deliver in natural, expressive cinema dubbing style: {options.Text}";
        return JsonSerializer.Serialize(new
        {
            contents = new[] { new { parts = new[] { new { text = director } } } },
            generationConfig = new
            {
                responseModalities = new[] { "AUDIO" },
                speechConfig = new { voiceConfig = new { prebuiltVoiceConfig = new { voiceName = ResolveVoiceName(options.VoiceId) } } }
            }
        });
    }

    internal static bool TryExtractAudioPayload(string responseJson, out byte[] audioBytes, out string mimeType)
    {
        audioBytes = []; mimeType = string.Empty;
        try
        {
            using var document = JsonDocument.Parse(responseJson);
            if (!document.RootElement.TryGetProperty("candidates", out var candidates) || candidates.GetArrayLength() == 0 ||
                !candidates[0].TryGetProperty("content", out var content) || !content.TryGetProperty("parts", out var parts)) return false;
            foreach (var part in parts.EnumerateArray())
            {
                if (!part.TryGetProperty("inlineData", out var inline) || !inline.TryGetProperty("data", out var data)) continue;
                audioBytes = Convert.FromBase64String(data.GetString() ?? string.Empty);
                mimeType = inline.TryGetProperty("mimeType", out var mime) ? mime.GetString() ?? string.Empty : string.Empty;
                return audioBytes.Length > 0;
            }
        }
        catch (JsonException) { }
        catch (FormatException) { }
        catch (InvalidOperationException) { }
        catch (KeyNotFoundException) { }
        return false;
    }

    internal static void WriteAudioAsWavAtomic(string outputPath, byte[] rawBytes, string mimeType)
    {
        var fullPath = Path.GetFullPath(outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath) ?? Directory.GetCurrentDirectory());
        var tempPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            if (mimeType.Contains("wav", StringComparison.OrdinalIgnoreCase) || (rawBytes.Length >= 12 && rawBytes[0] == 'R' && rawBytes[1] == 'I' && rawBytes[2] == 'F' && rawBytes[3] == 'F'))
            {
                File.WriteAllBytes(tempPath, rawBytes);
            }
            else
            {
                var match = Regex.Match(mimeType, @"rate=(\d+)", RegexOptions.IgnoreCase);
                var rate = match.Success && int.TryParse(match.Groups[1].Value, out var parsed) ? parsed : 24000;
                using var stream = File.Create(tempPath);
                using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
                writer.Write(Encoding.ASCII.GetBytes("RIFF")); writer.Write(36 + rawBytes.Length); writer.Write(Encoding.ASCII.GetBytes("WAVE"));
                writer.Write(Encoding.ASCII.GetBytes("fmt ")); writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(rate);
                writer.Write(rate * 2); writer.Write((short)2); writer.Write((short)16); writer.Write(Encoding.ASCII.GetBytes("data")); writer.Write(rawBytes.Length); writer.Write(rawBytes);
            }
            File.Move(tempPath, fullPath, true);
        }
        finally { try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { } }
    }

    public async Task<DubbedClip> SynthesizeAsync(DubbingOptions options, string outputPath, CancellationToken ct = default)
    {
        if (options is null || string.IsNullOrWhiteSpace(options.Text)) throw new ArgumentException("Text is required.", nameof(options));
        if (!IsAvailable) throw new InvalidOperationException("Gemini TTS is unavailable because no API key is configured.");
        Exception? last = null;
        for (var attempt = 0; attempt < _apiKeys.Length; attempt++)
        {
            var key = _apiKeys[attempt];
            using var request = new HttpRequestMessage(HttpMethod.Post, _endpointUrl);
            request.Headers.TryAddWithoutValidation("x-goog-api-key", key);
            request.Content = new StringContent(BuildRequestPayloadJson(options), Encoding.UTF8, "application/json");
            try
            {
                using var response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
                if ((int)response.StatusCode == 429 || (int)response.StatusCode >= 500) { last = new HttpRequestException($"Gemini TTS request failed with HTTP {(int)response.StatusCode}."); continue; }
                if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"Gemini TTS request failed with HTTP {(int)response.StatusCode}.");
                var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!TryExtractAudioPayload(json, out var audio, out var mime)) throw new InvalidOperationException("Gemini TTS response did not contain audio data.");
                var fullPath = Path.GetFullPath(outputPath); WriteAudioAsWavAtomic(fullPath, audio, mime);
                return new DubbedClip(fullPath, VoxCpm2CliTtsProvider.EstimateWavDuration(fullPath, options.Text), options.VoiceId ?? DefaultVoiceName, BackendName, [], false);
            }
            catch (HttpRequestException ex) when (attempt + 1 < _apiKeys.Length) { last = ex; }
        }
        throw new InvalidOperationException("Gemini TTS request failed after trying the configured API keys.", last);
    }

    public ValueTask DisposeAsync()
    {
        if (_ownsHttpClient) _httpClient.Dispose();
        return ValueTask.CompletedTask;
    }
}
