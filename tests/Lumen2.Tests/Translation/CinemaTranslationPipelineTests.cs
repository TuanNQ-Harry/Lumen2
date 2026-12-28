using System.Net;
using System.Text;
using FluentAssertions;
using Lumen2.Core.Models;
using Lumen2.Translation;

namespace Lumen2.Tests.Translation;

public sealed class CinemaTranslationPipelineTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BatchMetadataIsRemovedWithoutLosingSpeakerTags(bool aligned)
    {
        const string first = "[0 | 2.4] [spk0|F] Hello";
        const string second = "[1 | 7.14s] World";
        const string third = "[2 | 3.0 | spk0(F)] Goodbye";
        string raw = aligned ? $"{third}\n{first}\n{second}" : $"{first}\n{second}\n{third}\nPlain";
        LlmDialogueTextTranslator.TryParseNumberedLines(raw, aligned ? 3 : 4, out var parsed).Should().BeTrue();
        parsed.Take(3).Should().Equal("[spk0|F] Hello", "World", "Goodbye");
        if (!aligned) parsed[3].Should().Be("Plain");
    }

    [Fact]
    public async Task TrimRemovesEchoedMetadataBeforeComparingLength()
    {
        using var client = new HttpClient(new Handler(_ => Task.FromResult(Json("[1 | 7.14s] Hi"))));
        await using var translator = new LlmDialogueTextTranslator("http://test/v1/chat/completions", "test", httpClient: client);
        (await translator.TrimCueForDurationAsync("Hello", 1, "en")).Should().Be("Hi");
    }

    [Theory]
    [InlineData(null, "spk0")]
    [InlineData("F", "spk0(F)")]
    public async Task CinemaPayloadContainsPriorAndLookaheadContext(string? gender, string label)
    {
        string? payload = null;
        using var client = new HttpClient(new Handler(async request => { payload = await request.Content!.ReadAsStringAsync(); return Json("[0] natural line"); }));
        await using var translator = new LlmDialogueTextTranslator("http://test/v1/chat/completions", "test", httpClient: client);
        await translator.TranslateCinemaBatchAsync([new CinemaCueInput("source", 2.4, "spk0", gender)], ["previous"], ["next"], "zh", "en", enableReflectPass: false);
        payload.Should().Contain("DO NOT echo any duration hint").And.Contain($"[0 | 2.4s | {label}] source");
        payload.Should().Contain("<previous_content>").And.Contain("previous").And.Contain("<subsequent_content>").And.Contain("next");
    }

    [Fact]
    public async Task GlossaryParsesFenceAndMalformedOrRateLimitedResponsesAreEmpty()
    {
        using var goodClient = new HttpClient(new Handler(_ => Task.FromResult(Json("```json\n{\"summary\":\"scene\",\"terms\":[{\"source\":\"哥\",\"target\":\"anh\",\"note\":\"register\"}]}\n```"))));
        await using var good = new LlmDialogueTextTranslator("http://test/v1/chat/completions", "test", httpClient: goodClient);
        (await good.ExtractGlossaryAsync("sample", "zh", "vi")).Terms.Should().ContainSingle();

        using var badClient = new HttpClient(new Handler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests))));
        await using var bad = new LlmDialogueTextTranslator("http://test/v1/chat/completions", "test", httpClient: badClient);
        (await bad.ExtractGlossaryAsync("sample", "zh", "vi")).Summary.Should().BeEmpty();
    }

    [Fact]
    public void MergeShortAdjacentCuesPreservesPausesAndSentenceBreaks()
    {
        var cues = new[]
        {
            new TranslatedCue(TimeSpan.Zero, TimeSpan.FromSeconds(.5), "hello", "a"),
            new TranslatedCue(TimeSpan.FromSeconds(.6), TimeSpan.FromSeconds(1), "there", "b"),
            new TranslatedCue(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2.4), "pause", "c"),
            new TranslatedCue(TimeSpan.FromSeconds(2.5), TimeSpan.FromSeconds(3), "break.", "d"),
            new TranslatedCue(TimeSpan.FromSeconds(3.1), TimeSpan.FromSeconds(3.5), "later", "e")
        };
        var result = VideoDubPreprocessor.MergeShortAdjacentCues(cues);
        result.Should().HaveCount(3);
        result[0].EnglishText.Should().Be("hello there");
        result[1].EnglishText.Should().Be("pause break.");
        result[2].EnglishText.Should().Be("later");
    }

    private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK) { Content = new StringContent($"{{\"choices\":[{{\"message\":{{\"content\":{System.Text.Json.JsonSerializer.Serialize(content)}}}}}]}}", Encoding.UTF8, "application/json") };
    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> callback) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => callback(request);
    }
}
