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
    private const uint Mask = 0xFFFFFFFF;
    private const uint ShaAdjustment = 0xC9DC06A7;
    private const uint Sigma0Adjustment = 0x059C0B80;
    private const uint Sigma1Adjustment = 0x000B92C0;
    private const uint Cs64Factor = 0x82893933;
    private const uint Cs64Adjustment0 = 0xF2F90B1A;
    private const uint Cs64Adjustment1 = 0x0B1A0000;

    private static readonly uint[] Sha256Initial = [0x6A09E667, 0xBB67AE85, 0x3C6EF372, 0xA54FF53A, 0x510E527F, 0x9B05688C, 0x1F83D9AB, 0x5BE0CD19];
    private static readonly uint[] Sha256State = [0xFD9FBEA2, 0x91243CE7, 0xBE499094, 0xCD2E1E0A, 0x6C006F49, 0x04BD35AB, 0xFEB0A7E4, 0x03EFFBD2];
    private static readonly uint[] Sha256Schedule = [0xEB24BF9E, 0x1558691F, 0xA0C09EE2, 0x0CFA32BA, 0xA622EE8C, 0xD1DD9491, 0xC0DD25A0, 0xF9E70AB6, 0xF0C31573, 0x7058CE4E, 0x7188E606, 0x00E5AB33, 0xD258B060, 0x72766564];
    private static readonly uint[] Sha256RoundConstants = [
        0x428A2F98, 0x71374491, 0xB5C0FBCF, 0xE9B5DBA5, 0x3956C25B, 0x59F111F1, 0x923F82A4, 0xAB1C5ED5,
        0xD807AA98, 0x12835B01, 0x243185BE, 0x550C7DC3, 0x72BE5D74, 0x80DEB1FE, 0x9BDC06A7, 0xC19BF174,
        0xE49B69C1, 0xEFBE4786, 0x0FC19DC6, 0x240CA1CC, 0x2DE92C6F, 0x4A7484AA, 0x5CB0A9DC, 0x76F988DA,
        0x983E5152, 0xA831C66D, 0xB00327C8, 0xBF597FC7, 0xC6E00BF3, 0xD5A79147, 0x06CA6351, 0x14292967,
        0x27B70A85, 0x2E1B2138, 0x4D2C6DFC, 0x53380D13, 0x650A7354, 0x766A0ABB, 0x81C2C92E, 0x92722C85,
        0xA2BFE8A1, 0xA81A664B, 0xC24B8B70, 0xC76C51A3, 0xD192E819, 0xD6990624, 0xF40E3585, 0x106AA070,
        0x19A4C116, 0x1E376C08, 0x2748774C, 0x34B0BCB5, 0x391C0CB3, 0x4ED8AA4A, 0x5B9CCA4F, 0x682E6FF3,
        0x748F82EE, 0x78A5636F, 0x84C87814, 0x8CC70208, 0x90BEFFFA, 0xA4506CEB, 0xBEF9A3F7, 0xC67178F2];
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

    private static byte[] Sha256DigestCustom(byte[] data)
    {
        if (data.Length < 7) throw new ArgumentException("Token salt must contain at least seven bytes.", nameof(data));
        var words = new uint[64];
        words[14] = (uint)(data[0] << 16 | data[1] << 8 | data[2]);
        words[15] = (uint)(data[3] << 24 | data[4] << 16 | data[5] << 8 | data[6]);
        for (var i = 16; i < 30; i++)
        {
            var value = Sha256Schedule[i - 16];
            if (i - 2 >= 14) value = unchecked(value + (i == 16 ? Sigma1(words[i - 2]) ^ Sigma1Adjustment : Sigma1(words[i - 2])));
            if (i - 7 >= 14) value = unchecked(value + words[i - 7]);
            if (i - 15 >= 14) value = unchecked(value + (i == 29 ? Sigma0(words[i - 15]) ^ Sigma0Adjustment : Sigma0(words[i - 15])));
            words[i] = value;
        }
        words[30] = unchecked(Sigma1(words[28]) + words[23] + Sigma0(words[15]) + words[14] + ShaAdjustment - Sha256RoundConstants[14]);
        ExpandSchedule(words, 31);
        var state = Compress(Sha256State, words, true);
        for (var i = 0; i < 8; i++) state[i] = unchecked(state[i] + Sha256Initial[i]);

        var padded = new List<byte>(data.Length + 64);
        padded.AddRange(data.AsSpan(7).ToArray());
        padded.Add(0x80);
        while ((padded.Count + 8) % 64 != 0) padded.Add(0);
        var bitLength = (ulong)(57 + data.Length) * 8;
        var lengthBytes = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(lengthBytes, bitLength);
        padded.AddRange(lengthBytes);
        for (var offset = 0; offset < padded.Count; offset += 64)
        {
            Array.Clear(words);
            var paddedBytes = padded.ToArray();
            for (var i = 0; i < 16; i++) words[i] = BinaryPrimitives.ReadUInt32BigEndian(paddedBytes.AsSpan(offset + i * 4, 4));
            ExpandSchedule(words, 16);
            var working = Compress(state, words, false);
            for (var i = 0; i < 8; i++) state[i] = unchecked(state[i] + working[i]);
        }
        var result = new byte[32];
        for (var i = 0; i < 8; i++) BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(i * 4), state[i]);
        return result;
    }

    private static void ExpandSchedule(uint[] words, int firstWord)
    {
        for (var i = firstWord; i < 64; i++) words[i] = unchecked(Sigma1(words[i - 2]) + words[i - 7] + Sigma0(words[i - 15]) + words[i - 16]);
    }

    private static uint[] Compress(uint[] input, uint[] words, bool adjusted)
    {
        var a = input[0]; var b = input[1]; var c = input[2]; var d = input[3];
        var e = input[4]; var f = input[5]; var g = input[6]; var h = input[7];
        for (var i = 0; i < 64; i++)
        {
            var k = adjusted && i == 14 ? ShaAdjustment : Sha256RoundConstants[i];
            var t1 = unchecked(h + BigSigma1(e) + (g ^ (e & (f ^ g))) + k + words[i]);
            var t2 = unchecked(BigSigma0(a) + ((a & b) | (c & (a | b))));
            h = g; g = f; f = e; e = unchecked(d + t1); d = c; c = b; b = a; a = unchecked(t1 + t2);
        }
        return [a, b, c, d, e, f, g, h];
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
    private static uint Sigma0(uint x) => (x >> 7) ^ (x << 25) ^ (x >> 18) ^ (x << 14) ^ (x >> 3);
    private static uint Sigma1(uint x) => (x >> 17) ^ (x << 15) ^ (x >> 19) ^ (x << 13) ^ (x >> 10);
    private static uint BigSigma0(uint x)
    {
        var repeated = (ulong)x * 0x100000001UL;
        return (uint)((repeated >> 2) ^ (repeated >> 13) ^ (repeated >> 22));
    }

    private static uint BigSigma1(uint x)
    {
        var repeated = (ulong)x * 0x100000001UL;
        return (uint)((repeated >> 6) ^ (repeated >> 11) ^ (repeated >> 25));
    }
}
