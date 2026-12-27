using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Lumen2.Translation;

/// <summary>Edge Read Aloud WebSocket text-to-speech provider.</summary>
public sealed class EdgeWsTtsProvider : IDubbingTtsProvider
{
    /// <summary>Trusted Edge client token.</summary>
    public const string TrustedClientToken = "6A5AA1D4EAFF4E9FB37E23D68491D6F4";
    /// <summary>Edge Sec-MS-GEC version.</summary>
    public const string SecMsGecVersion = "1-130.0.2849.68";
    /// <summary>Default request user agent.</summary>
    public const string DefaultUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Safari/537.36 Edg/130.0.0.0";
    /// <summary>Default request origin.</summary>
    public const string DefaultOrigin = "chrome-extension://jdiccldimpdaibmpdkjnbmckianbfold";
    /// <summary>Requested Edge audio format.</summary>
    public const string OutputFormat = "audio-24khz-48kbitrate-mono-mp3";
    /// <summary>Seconds between Unix and Windows epochs.</summary>
    public const long WindowsEpochOffsetSeconds = 11_644_473_600L;

    /// <summary>Maximum duration of one synthesis request.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(20);
    /// <inheritdoc />
    public string BackendName => "EdgeWs";
    /// <inheritdoc />
    public bool IsAvailable => true;

    internal static ulong ComputeEdgeTimestamp100ns(DateTimeOffset utcNow)
    {
        var winSecs = (ulong)(utcNow.ToUnixTimeSeconds() + WindowsEpochOffsetSeconds);
        var rounded = winSecs - winSecs % 300;
        return rounded * 10_000_000UL;
    }

    internal static string ComputeSecMsGec(ulong timestamp100ns)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{timestamp100ns}{TrustedClientToken}")));

    internal static string FormatProsodyRate(double baseRate)
    {
        var clamped = Math.Clamp(baseRate, 0.5, 2.0);
        var pct = (int)Math.Round((clamped - 1.0) * 100.0);
        return pct >= 0 ? $"+{pct}%" : $"{pct}%";
    }

    internal static string BuildSpeechConfigMessage(ulong timestamp100ns)
        => $"X-Timestamp:{timestamp100ns}\r\nContent-Type:application/json; charset=utf-8\r\nPath:speech.config\r\n\r\n{{\"context\":{{\"synthesis\":{{\"audio\":{{\"metadataoptions\":{{\"sentenceBoundaryEnabled\":false,\"wordBoundaryEnabled\":true}},\"outputFormat\":\"{OutputFormat}\"}}}}}}}}";

    internal static string BuildSsmlMessage(string requestId, string ssml)
        => $"X-RequestId:{requestId}\r\nContent-Type:application/ssml+xml\r\nPath:ssml\r\n\r\n{ssml}";

    internal static string BuildSsml(string text, string voiceId, string rate, string? xmlLang = null)
    {
        var lang = Escape(xmlLang ?? VoiceCatalog.ResolveXmlLang(voiceId));
        return $"<speak version=\"1.0\" xmlns=\"http://www.w3.org/2001/10/synthesis\" xml:lang=\"{lang}\"><voice name=\"{Escape(voiceId)}\"><prosody rate=\"{Escape(rate)}\">{Escape(text)}</prosody></voice></speak>";
    }

    internal static ReadOnlyMemory<byte>? ExtractAudioPayload(ReadOnlyMemory<byte> frame)
    {
        if (frame.Length < 2) return null;
        var headerLength = BinaryPrimitives.ReadUInt16BigEndian(frame.Span);
        if (2 + headerLength > frame.Length) return null;
        var header = Encoding.UTF8.GetString(frame.Slice(2, headerLength).Span);
        if (!header.Contains("Path:audio", StringComparison.Ordinal)) return null;
        return frame[(2 + headerLength)..];
    }

    internal static IReadOnlyList<WordTiming> ParseMetadataWords(string textMessage)
    {
        try
        {
            var jsonStart = textMessage.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            jsonStart = jsonStart >= 0 ? jsonStart + 4 : textMessage.IndexOf('{');
            if (jsonStart < 0) return Array.Empty<WordTiming>();
            using var document = JsonDocument.Parse(textMessage[jsonStart..]);
            if (!document.RootElement.TryGetProperty("Metadata", out var metadata) || metadata.ValueKind != JsonValueKind.Array) return Array.Empty<WordTiming>();
            var words = new List<WordTiming>();
            foreach (var item in metadata.EnumerateArray())
            {
                if (!item.TryGetProperty("Type", out var type) || type.GetString() != "WordBoundary" || !item.TryGetProperty("Data", out var data)) continue;
                if (!data.TryGetProperty("Offset", out var offset) || !data.TryGetProperty("Duration", out var duration) || !data.TryGetProperty("text", out var wordText) || !wordText.TryGetProperty("Text", out var text)) continue;
                words.Add(new WordTiming(text.GetString() ?? string.Empty, TimeSpan.FromTicks(offset.GetInt64()), TimeSpan.FromTicks(duration.GetInt64())));
            }
            return words;
        }
        catch (JsonException) { return Array.Empty<WordTiming>(); }
        catch (InvalidOperationException) { return Array.Empty<WordTiming>(); }
        catch (FormatException) { return Array.Empty<WordTiming>(); }
    }

    internal static TimeSpan EstimateDuration(IReadOnlyList<WordTiming> words, int mp3ByteCount)
        => words.Count > 0 ? words.Max(w => w.Offset + w.Duration) : TimeSpan.FromSeconds(mp3ByteCount * 8.0 / 48000.0);

    /// <inheritdoc />
    public async Task<DubbedClip> SynthesizeAsync(DubbingOptions options, string outputPath, CancellationToken ct = default)
    {
        if (options is null || string.IsNullOrWhiteSpace(options.Text)) throw new ArgumentException("Text is required.", nameof(options));
        if (string.IsNullOrWhiteSpace(outputPath)) throw new ArgumentException("Output path is required.", nameof(outputPath));
        for (var attempt = 0; ; attempt++)
        {
            try { return await SynthesizeAttemptAsync(options, outputPath, ct).ConfigureAwait(false); }
            catch (WebSocketException) when (attempt < 2) { await Task.Delay(attempt == 0 ? 250 : 750, ct).ConfigureAwait(false); }
            catch (IOException) when (attempt < 2) { await Task.Delay(attempt == 0 ? 250 : 750, ct).ConfigureAwait(false); }
        }
    }

    private async Task<DubbedClip> SynthesizeAttemptAsync(DubbingOptions options, string outputPath, CancellationToken callerToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        timeout.CancelAfter(RequestTimeout);
        var ct = timeout.Token;
        var voiceId = VoiceCatalog.ResolveVoiceId(options.TargetLanguage, options.VoiceId);
        var timestamp = ComputeEdgeTimestamp100ns(DateTimeOffset.UtcNow);
        var uri = new Uri($"wss://speech.platform.bing.com/consumer/speech/synthesize/readaloud/edge/v1?TrustedClientToken={TrustedClientToken}&Sec-MS-GEC={ComputeSecMsGec(timestamp)}&Sec-MS-GEC-Version={SecMsGecVersion}");
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("User-Agent", DefaultUserAgent);
        socket.Options.SetRequestHeader("Origin", DefaultOrigin);
        await socket.ConnectAsync(uri, ct).ConfigureAwait(false);
        await SendTextAsync(socket, BuildSpeechConfigMessage(timestamp), ct).ConfigureAwait(false);
        var requestId = Guid.NewGuid().ToString("N");
        await SendTextAsync(socket, BuildSsmlMessage(requestId, BuildSsml(options.Text, voiceId, FormatProsodyRate(options.BaseRate))), ct).ConfigureAwait(false);
        using var audio = new MemoryStream();
        var words = new List<WordTiming>();
        var buffer = new byte[16 * 1024];
        while (socket.State == WebSocketState.Open)
        {
            using var message = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) break;
                message.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);
            if (result.MessageType == WebSocketMessageType.Close) break;
            var payload = message.ToArray();
            if (result.MessageType == WebSocketMessageType.Binary)
            {
                var audioPayload = ExtractAudioPayload(payload);
                if (audioPayload is not null) audio.Write(audioPayload.Value.Span);
            }
            else
            {
                var text = Encoding.UTF8.GetString(payload);
                if (text.Contains("Path:audio.metadata", StringComparison.Ordinal)) words.AddRange(ParseMetadataWords(text));
                if (text.Contains("Path:turn.end", StringComparison.Ordinal)) break;
            }
        }
        if (audio.Length == 0) throw new InvalidOperationException("Edge TTS returned no audio.");
        var fullOutputPath = Path.GetFullPath(outputPath);
        var directory = Path.GetDirectoryName(fullOutputPath) ?? Directory.GetCurrentDirectory();
        Directory.CreateDirectory(directory);
        var tempPath = Path.Combine(directory, $".{Path.GetFileName(fullOutputPath)}.{Guid.NewGuid():N}.tmp");
        try { await File.WriteAllBytesAsync(tempPath, audio.ToArray(), ct).ConfigureAwait(false); File.Move(tempPath, fullOutputPath, true); }
        finally { try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch (IOException) { } }
        return new DubbedClip(fullOutputPath, EstimateDuration(words, checked((int)audio.Length)), voiceId, BackendName, words, false);
    }

    private static async Task SendTextAsync(ClientWebSocket socket, string text, CancellationToken ct)
        => await socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);

    private static string Escape(string value) => value.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal).Replace("\"", "&quot;", StringComparison.Ordinal).Replace("'", "&apos;", StringComparison.Ordinal);

    /// <inheritdoc />
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
