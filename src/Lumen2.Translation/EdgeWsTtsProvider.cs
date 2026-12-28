using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Globalization;

namespace Lumen2.Translation;

/// <summary>Edge Read Aloud WebSocket text-to-speech provider.</summary>
public sealed class EdgeWsTtsProvider : IDubbingTtsProvider
{
    internal const int ConsecutiveFailuresThreshold = 5;
    internal static readonly TimeSpan CooldownDuration = TimeSpan.FromSeconds(20);
    private readonly object _breakerGate = new();
    private readonly Func<DateTimeOffset> _utcNow;
    private int _consecutiveFailures;
    private DateTimeOffset? _circuitOpenedAt;

    /// <summary>Creates an Edge WebSocket provider.</summary>
    public EdgeWsTtsProvider(Func<DateTimeOffset>? utcNow = null) => _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);

    /// <summary>Trusted Edge client token.</summary>
    public const string TrustedClientToken = "6A5AA1D4EAFF4E9FB37E23D68491D6F4";
    /// <summary>Edge Sec-MS-GEC version.</summary>
    public const string SecMsGecVersion = "2-143.0.3650.75";
    /// <summary>Default request user agent.</summary>
    public const string DefaultUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Safari/537.36 Edg/143.0.0.0";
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

    /// <summary>Gets whether repeated failures currently pause Edge synthesis.</summary>
    public bool IsCircuitOpen
    {
        get
        {
            lock (_breakerGate)
            {
                if (_circuitOpenedAt is null) return false;
                if (_utcNow() - _circuitOpenedAt.Value >= CooldownDuration)
                { _circuitOpenedAt = null; _consecutiveFailures = 0; return false; }
                return true;
            }
        }
    }

    internal static TimeSpan ComputeRetryDelay(int attempt, double jitterSample)
    {
        double boundedAttempt = Math.Clamp(attempt, 0, 4);
        double baseMs = Math.Min(4000.0, 300.0 * Math.Pow(2.0, boundedAttempt));
        double jitter = 0.8 + (Math.Clamp(jitterSample, 0.0, 1.0) * 0.4);
        return TimeSpan.FromMilliseconds(baseMs * jitter);
    }

    internal void RecordFailureForTest() => RecordFailure();
    internal void RecordSuccessForTest() => RecordSuccess();

    private void RecordFailure()
    {
        lock (_breakerGate)
        {
            _consecutiveFailures++;
            if (_consecutiveFailures >= ConsecutiveFailuresThreshold) _circuitOpenedAt ??= _utcNow();
        }
    }

    private void RecordSuccess()
    { lock (_breakerGate) { _consecutiveFailures = 0; _circuitOpenedAt = null; } }

    private static bool IsRetryable(Exception ex) => ex is WebSocketException or IOException or TimeoutException ||
        (ex is HttpRequestException http && (http.StatusCode == HttpStatusCode.TooManyRequests || (int?)http.StatusCode is >= 500 and <= 599)) ||
        ex.Message.Contains("429", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("5xx", StringComparison.OrdinalIgnoreCase) ||
        ex.Message.Contains("503", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("502", StringComparison.OrdinalIgnoreCase);

    internal static ulong ComputeEdgeTimestamp100ns(DateTimeOffset utcNow)
    {
        var winSecs = (ulong)(utcNow.ToUnixTimeSeconds() + WindowsEpochOffsetSeconds);
        var rounded = winSecs - winSecs % 300;
        return rounded * 10_000_000UL;
    }

    internal static string ComputeSecMsGec(ulong timestamp100ns)
        => ComputeSecMsGecV2(timestamp100ns);

    internal static string ComputeSecMsGecV2(ulong timestamp100ns)
        => EdgeSecMsGecV2.Compute(Encoding.ASCII.GetBytes($"{timestamp100ns}{TrustedClientToken}"));

    internal static string FormatEdgeDate(DateTimeOffset utcNow)
        => utcNow.ToUniversalTime().ToString("ddd MMM dd yyyy HH:mm:ss 'GMT+0000 (Coordinated Universal Time)'", CultureInfo.InvariantCulture);

    internal static string GenerateMuid()
        => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    internal static string FormatProsodyRate(double baseRate)
    {
        var clamped = Math.Clamp(baseRate, 0.5, 2.0);
        var pct = (int)Math.Round((clamped - 1.0) * 100.0);
        return pct >= 0 ? $"+{pct}%" : $"{pct}%";
    }

    internal static string BuildSpeechConfigMessage(ulong timestamp100ns)
        => BuildSpeechConfigMessage(timestamp100ns.ToString(CultureInfo.InvariantCulture));

    internal static string BuildSpeechConfigMessage(string jsDate)
        => $"X-Timestamp:{jsDate}\r\nContent-Type:application/json; charset=utf-8\r\nPath:speech.config\r\n\r\n{{\"context\":{{\"synthesis\":{{\"audio\":{{\"metadataoptions\":{{\"sentenceBoundaryEnabled\":\"false\",\"wordBoundaryEnabled\":\"true\"}},\"outputFormat\":\"{OutputFormat}\"}}}}}}}}\r\n";

    internal static string BuildSsmlMessage(string requestId, string ssml)
        => BuildSsmlMessage(requestId, string.Empty, ssml);

    internal static string BuildSsmlMessage(string requestId, string jsDate, string ssml)
        => $"X-RequestId:{requestId}\r\nContent-Type:application/ssml+xml\r\nX-Timestamp:{jsDate}Z\r\nPath:ssml\r\n\r\n{ssml}";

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
        if (IsCircuitOpen) throw new InvalidOperationException("Edge TTS temporarily paused after repeated failures; retry after the circuit cooldown.");
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                DubbedClip result = await SynthesizeAttemptAsync(options, outputPath, ct).ConfigureAwait(false);
                RecordSuccess();
                return result;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when ((IsRetryable(ex) || ex is OperationCanceledException) && attempt < 2)
            { await Task.Delay(ComputeRetryDelay(attempt, Random.Shared.NextDouble()), ct).ConfigureAwait(false); }
            catch (Exception)
            {
                RecordFailure();
                throw;
            }
        }
    }

    private async Task<DubbedClip> SynthesizeAttemptAsync(DubbingOptions options, string outputPath, CancellationToken callerToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        timeout.CancelAfter(RequestTimeout);
        var ct = timeout.Token;
        var voiceId = VoiceCatalog.ResolveVoiceId(options.TargetLanguage, options.VoiceId);
        var timestamp = ComputeEdgeTimestamp100ns(DateTimeOffset.UtcNow);
        var connectionId = Guid.NewGuid().ToString("N");
        var uri = new Uri($"wss://speech.platform.bing.com/consumer/speech/synthesize/readaloud/edge/v1?TrustedClientToken={TrustedClientToken}&ConnectionId={connectionId}&Sec-MS-GEC={ComputeSecMsGec(timestamp)}&Sec-MS-GEC-Version={SecMsGecVersion}");
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("User-Agent", DefaultUserAgent);
        socket.Options.SetRequestHeader("Origin", DefaultOrigin);
        socket.Options.SetRequestHeader("Pragma", "no-cache");
        socket.Options.SetRequestHeader("Cache-Control", "no-cache");
        socket.Options.SetRequestHeader("Accept-Language", "en-US,en;q=0.9");
        socket.Options.Cookies = new CookieContainer();
        socket.Options.Cookies.Add(new Cookie("muid", GenerateMuid(), "/", "speech.platform.bing.com"));
        await socket.ConnectAsync(uri, ct).ConfigureAwait(false);
        var jsDate = FormatEdgeDate(DateTimeOffset.UtcNow);
        await SendTextAsync(socket, BuildSpeechConfigMessage(jsDate), ct).ConfigureAwait(false);
        await SendTextAsync(socket, BuildSsmlMessage(connectionId, jsDate, BuildSsml(options.Text, voiceId, FormatProsodyRate(options.BaseRate))), ct).ConfigureAwait(false);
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

internal static class EdgeSecMsGecV2
{
    private const uint Cs64Factor = 0x82893933;
    private const uint Cs64Adjustment0 = 0xF2F90B1A;
    private const uint Cs64Adjustment1 = 0x0B1A0000;

    private static readonly (uint Coefficient, uint Offset)[] Cs64Coefficients = [
        (0xE82E91B1, 0xB32700D0), (0x44DE24C6, 0x88DFF51D), (0x3BEB65BC, 0x29514038), (0xC89C5933, 0xB328CBDF),
        (0x8D1EC211, 0xD405B4D5), (0x314EF5D5, 0x26E55F3C), (0xE92491B1, 0x607801C6), (0xF0A5B9D5, 0x82B2C1FB),
        (0x06064CF3, 0xFA51A3DA), (0xDA79FA60, 0x207CC464), (0xBED20560, 0x3C3C74F3), (0x89F9C9F8, 0xD2D14B61),
        (0x35FA38C6, 0xBB04A2C1), (0xCB49E3C6, 0xC5626167)];

    internal static string Compute(byte[] data)
    {
        var sha = Sha256Digest(data);
        var cs64Words = Cs64Digest(data, sha);
        var a = cs64Words[0];
        var b = cs64Words[1];
        var cs64 = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(cs64, a);
        BinaryPrimitives.WriteUInt32LittleEndian(cs64.AsSpan(4), b);
        return $"{Convert.ToHexString(cs64)}-{Convert.ToHexString(sha)}";
    }

    private static byte[] Sha256Digest(byte[] data)
    {
        const string prefix = "Copyright (C) Microsoft Corporation. All rights reserved.";
        var input = new byte[prefix.Length + data.Length];
        Encoding.ASCII.GetBytes(prefix, input);
        data.CopyTo(input, prefix.Length);
        return SHA256.HashData(input);
    }

    private static uint[] Cs64Digest(byte[] data, byte[] digest)
    {
        var keyA = BinaryPrimitives.ReadUInt32LittleEndian(digest) | 1u;
        var keyB = BinaryPrimitives.ReadUInt32LittleEndian(digest.AsSpan(4)) | 1u;
        var factorA = unchecked(keyA * Cs64Factor); var factorB = unchecked(keyB * Cs64Factor);
        var terms = new List<uint>(16); var offsets = new List<uint>(16);
        for (var i = 0; i < Cs64Coefficients.Length; i++) { terms.Add(unchecked(Cs64Coefficients[i].Coefficient * (i % 2 == 0 ? factorA : factorB))); offsets.Add(Cs64Coefficients[i].Offset); }
        var csData = new byte[data.Length + 1]; data.CopyTo(csData, 1);
        while (csData.Length % 4 != 0) Array.Resize(ref csData, csData.Length + 1);
        var wordCount = csData.Length / 4;
        if (wordCount % 2 != 0) wordCount++;
        for (var i = 0; i < wordCount; i++)
        {
            var word = i * 4 < csData.Length ? BinaryPrimitives.ReadUInt32LittleEndian(csData.AsSpan(i * 4, 4)) : 0u;
            var term = unchecked(word * (i % 2 == 0 ? keyA : keyB));
            var offset = unchecked(Rol16(word) * (i % 2 == 0 ? 0xEF0569FBu : 0xC31713DBu));
            if (i == 0) { term = unchecked(term + Cs64Adjustment0 * factorA); offset = unchecked(offset + Cs64Adjustment1); }
            terms.Add(term); offsets.Add(offset);
        }
        uint swapAcc = 0, swapLast = 0, state = 0, acc = 0;
        for (var i = 0; i < terms.Count; i += 2)
        {
            var x = terms[i]; var y = terms[i + 1];
            var t = Rol16(unchecked(offsets[i] + x)); var q = unchecked(t * 0x76F50F34u);
            swapAcc = unchecked(swapAcc + unchecked(Rol16(q) * 0xC3EFEA97u + q));
            t = Rol16(unchecked(offsets[i + 1] + y)); q = unchecked(t * 0x1881CE3Cu);
            swapLast = unchecked(Rol16(q) * 0x35BD1EC9u + q); swapAcc = unchecked(swapAcc + swapLast);
            state = unchecked(state * keyA + x); state = unchecked(Rol16(state) * 0xCF98B111u); state = unchecked(Rol16(state) * 0x87085B9Fu);
            state = unchecked(Rol16(state) * 0x12CEB96Du); state = unchecked(Rol16(state) * 0x257E1D83u); acc = unchecked(acc + state);
            t = unchecked(state * keyB + y); t = unchecked(Rol16(t) * 0xA27416F5u); t = unchecked(Rol16(t) * 0xD38396FFu);
            state = unchecked(Rol16(unchecked(Rol16(t) * 0x7C932B89u)) * 0xBFA49F69u); acc = unchecked(acc + state);
        }
        return [unchecked(swapLast ^ state), unchecked(swapAcc ^ acc)];
    }

    private static uint Rol16(uint value) => (value << 16) | (value >> 16);
}
