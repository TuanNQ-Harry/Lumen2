using System.Buffers.Binary;
using System.Text;
using FluentAssertions;
using Lumen2.Translation;

namespace Lumen2.Tests.Translation;

public sealed class DubbingFoundationTests
{
    [Fact]
    public void BuildSsml_EscapesXmlSpecialCharactersAndUsesResolvedLang()
    {
        var ssml = EdgeWsTtsProvider.BuildSsml("A & <B> \"C\" 'D'", "vi-VN-NamMinhNeural", "+5%", "vi-VN");
        ssml.Should().Contain("xml:lang=\"vi-VN\"").And.Contain("voice name=\"vi-VN-NamMinhNeural\"")
            .And.Contain("A &amp; &lt;B&gt; &quot;C&quot; &apos;D&apos;");
    }

    [Fact]
    public void BuildProtocolMessages_MatchEdgeReadAloudHeaders()
    {
        const string jsDate = "Tue Dec 27 2026 12:34:56 GMT+0000 (Coordinated Universal Time)";
        const string requestId = "request-id";
        const string ssml = "<speak>payload</speak>";

        var speechConfig = EdgeWsTtsProvider.BuildSpeechConfigMessage(jsDate);
        var ssmlMessage = EdgeWsTtsProvider.BuildSsmlMessage(requestId, jsDate, ssml);

        speechConfig.Should().StartWith($"X-Timestamp:{jsDate}")
            .And.Contain("Content-Type:application/json; charset=utf-8\r\nPath:speech.config\r\n\r\n")
            .And.Contain("\"sentenceBoundaryEnabled\":\"false\",\"wordBoundaryEnabled\":\"true\"")
            .And.Contain(EdgeWsTtsProvider.OutputFormat)
            .And.NotContain("||");
        ssmlMessage.Should().StartWith($"X-RequestId:{requestId}")
            .And.Contain($"Content-Type:application/ssml+xml\r\nX-Timestamp:{jsDate}Z\r\nPath:ssml\r\n\r\n")
            .And.EndWith(ssml)
            .And.NotContain("||");
    }

    [Fact]
    public void ComputeEdgeTimestamp100ns_RoundsDownToFiveMinuteBuckets()
    {
        var timestamp = EdgeWsTtsProvider.ComputeEdgeTimestamp100ns(new DateTimeOffset(2026, 12, 27, 12, 4, 59, TimeSpan.Zero));
        timestamp.Should().Be((ulong)(DateTimeOffset.Parse("2026-12-27T12:00:00Z").ToUnixTimeSeconds() + EdgeWsTtsProvider.WindowsEpochOffsetSeconds) * 10_000_000UL);
    }

    [Fact]
    public void ComputeSecMsGecV2_MatchesGoldenVectors()
    {
        EdgeWsTtsProvider.ComputeSecMsGecV2(ComputeTimestamp(1700000000))
            .Should().Be("2CD23A2CA0B2595A-F3C846C370E05F9CC83ACC5F995C5F5D87A4D0F14CE8936A0F902E64099E38A2");
        EdgeWsTtsProvider.ComputeSecMsGecV2(ComputeTimestamp(1798412000))
            .Should().Be("76F9C3DB1CEC53F9-34E1FFC608174D2AB2EBC4998970461B25A21FD65A722A8DC43CCBDD533BF83E");
    }

    [Fact]
    public void FormatEdgeDate_UsesUtcJavascriptFormat()
    {
        EdgeWsTtsProvider.FormatEdgeDate(new DateTimeOffset(2026, 12, 27, 14, 34, 56, TimeSpan.FromHours(2)))
            .Should().Be("Sun Dec 27 2026 12:34:56 GMT+0000 (Coordinated Universal Time)");
    }

    [Fact]
    public void GenerateMuid_Returns32UppercaseHexChars()
    {
        var muid = EdgeWsTtsProvider.GenerateMuid();
        muid.Should().MatchRegex("^[0-9A-F]{32}$");
    }

    [Fact]
    public void FormatProsodyRate_FormatsAndClamps()
    {
        EdgeWsTtsProvider.FormatProsodyRate(1.25).Should().Be("+25%");
        EdgeWsTtsProvider.FormatProsodyRate(.5).Should().Be("-50%");
        EdgeWsTtsProvider.FormatProsodyRate(3).Should().Be("+100%");
        EdgeWsTtsProvider.FormatProsodyRate(.1).Should().Be("-50%");
    }

    [Fact]
    public void ExtractAudioPayload_HandlesAudioNonAudioAndTruncatedFrames()
    {
        var audio = Frame("Path:audio\r\n\r\n", [1, 2, 3]);
        EdgeWsTtsProvider.ExtractAudioPayload(audio)!.Value.ToArray().Should().Equal(1, 2, 3);
        EdgeWsTtsProvider.ExtractAudioPayload(Frame("Path:turn.end", [1])).Should().BeNull();
        EdgeWsTtsProvider.ExtractAudioPayload(new byte[] { 0, 10, 1 }).Should().BeNull();
    }

    [Fact]
    public void ParseMetadataWords_ParsesWordBoundaryAndIgnoresMalformed()
    {
        const string message = "Path:audio.metadata\r\n\r\n{\"Metadata\":[{\"Type\":\"WordBoundary\",\"Data\":{\"Offset\":10000000,\"Duration\":5000000,\"text\":{\"Text\":\"hello\"}}},{\"Type\":\"SentenceBoundary\"}]}";
        var words = EdgeWsTtsProvider.ParseMetadataWords(message);
        words.Should().ContainSingle().Which.Should().Be(new WordTiming("hello", TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(.5)));
        EdgeWsTtsProvider.ParseMetadataWords("not json").Should().BeEmpty();
    }

    [Fact]
    public void EstimateDuration_PrefersWordTimingsAndFallsBackToBitrate()
    {
        EdgeWsTtsProvider.EstimateDuration([new WordTiming("one", TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2))], 1).Should().Be(TimeSpan.FromSeconds(3));
        EdgeWsTtsProvider.EstimateDuration(Array.Empty<WordTiming>(), 48000).Should().Be(TimeSpan.FromSeconds(8));
    }

    [Fact]
    public void VoiceCatalog_ResolvesLanguagesAndFallback()
    {
        VoiceCatalog.GetVoicesForLanguage("vi-VN").Should().HaveCount(2);
        VoiceCatalog.GetVoicesForLanguage("zh-Hans").Select(v => v.LanguageCode).Should().AllBe("zh");
        VoiceCatalog.ResolveVoiceId("unknown").Should().Be("en-US-AndrewMultilingualNeural");
        VoiceCatalog.ResolveVoiceId("vi", "  custom-voice  ").Should().Be("custom-voice");
        VoiceCatalog.ResolveXmlLang("vi-VN-NamMinhNeural").Should().Be("vi-VN");
    }

    [Fact]
    public void DubbingClipCache_ComputesDeterministicKeys_HitsAndEvictsLru()
    {
        var root = Path.Combine(Path.GetTempPath(), "Lumen2-D1-" + Guid.NewGuid().ToString("N"));
        try
        {
            var key1 = DubbingClipCache.ComputeKey("EdgeWs", "voice", "VI-VN", " hello   world ", 1);
            var key2 = DubbingClipCache.ComputeKey("EdgeWs", "voice", "vi-vn", "hello world", 1.004);
            key1.Should().Be(key2).And.HaveLength(64);
            var cache = new DubbingClipCache(root, 6);
            Directory.CreateDirectory(root);
            var first = cache.GetCachePath("first"); var second = cache.GetCachePath("second");
            File.WriteAllBytes(first, [1, 2, 3]); File.WriteAllBytes(second, [4, 5, 6]);
            cache.Register("first", first); cache.Register("second", second);
            cache.TryGet("first", out _).Should().BeTrue();
            var third = cache.GetCachePath("third"); File.WriteAllBytes(third, [7, 8, 9]); cache.Register("third", third);
            cache.TryGet("first", out _).Should().BeTrue();
            cache.TryGet("second", out _).Should().BeFalse();
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task EdgeWsTtsProvider_RejectsEmptyTextAndEmptyOutputPath()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => new EdgeWsTtsProvider().SynthesizeAsync(new DubbingOptions(" ", "en"), "out.mp3"));
        await Assert.ThrowsAsync<ArgumentException>(() => new EdgeWsTtsProvider().SynthesizeAsync(new DubbingOptions("hello", "en"), " "));
    }

    private static byte[] Frame(string header, byte[] payload)
    {
        var headerBytes = Encoding.UTF8.GetBytes(header);
        var result = new byte[2 + headerBytes.Length + payload.Length];
        BinaryPrimitives.WriteUInt16BigEndian(result, (ushort)headerBytes.Length);
        headerBytes.CopyTo(result, 2); payload.CopyTo(result, 2 + headerBytes.Length);
        return result;
    }

    private static ulong ComputeTimestamp(long unixSeconds)
    {
        var winSecs = (ulong)(unixSeconds + EdgeWsTtsProvider.WindowsEpochOffsetSeconds);
        var rounded = winSecs - winSecs % 300UL;
        return rounded * 10_000_000UL;
    }
}
