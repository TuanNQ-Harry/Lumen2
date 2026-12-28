using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Lumen2.Translation;

namespace Lumen2.Tests.Translation;

public sealed class OpenAiCompatTtsProviderTests
{
    [Fact]
    public async Task ProbeReachable_ReturnsFalseForClosedLoopbackPort()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        await using var provider = new OpenAiCompatTtsProvider($"http://127.0.0.1:{port}/v1");
        provider.ProbeReachable(TimeSpan.FromMilliseconds(350)).Should().BeFalse();
    }
    [Fact]
    public async Task PostsExactPayloadWritesAtomicallyAndMeasuresWavDuration()
    {
        var handler = new RecordingHandler((request, _) =>
        {
            request.RequestUri!.AbsolutePath.Should().Be("/v1/audio/speech");
            request.Headers.Authorization!.Scheme.Should().Be("Bearer");
            request.Headers.Authorization.Parameter.Should().Be("test-key");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(CreateWav(seconds: 2)) });
        });
        string output = Path.Combine(Path.GetTempPath(), $"lumen2-openai-{Guid.NewGuid():N}.wav");
        try
        {
            await using var provider = new OpenAiCompatTtsProvider("http://localhost:17493/v1/", "tts-test", "test-key", handler);
            DubbedClip clip = await provider.SynthesizeAsync(new DubbingOptions("Xin chào", "vi", "nova", BaseRate: 4.5, StylePrompt: "Warm delivery"), output);

            using JsonDocument json = JsonDocument.Parse(handler.RequestBody!);
            json.RootElement.GetProperty("model").GetString().Should().Be("tts-test");
            json.RootElement.GetProperty("input").GetString().Should().Be("Xin chào");
            json.RootElement.GetProperty("voice").GetString().Should().Be("nova");
            json.RootElement.GetProperty("response_format").GetString().Should().Be("wav");
            json.RootElement.GetProperty("speed").GetDouble().Should().Be(4.0);
            json.RootElement.GetProperty("instructions").GetString().Should().Be("Warm delivery");
            File.Exists(output).Should().BeTrue();
            clip.EstimatedDuration.TotalSeconds.Should().BeApproximately(2, 0.01);
            Directory.GetFiles(Path.GetDirectoryName(output)!, Path.GetFileName(output) + ".*.tmp").Should().BeEmpty();
        }
        finally { if (File.Exists(output)) File.Delete(output); }
    }

    [Fact]
    public async Task OmitsInstructionsAndDoesNotSendBearerWithoutKey()
    {
        var handler = new RecordingHandler((request, _) =>
        {
            request.Headers.Authorization.Should().BeNull();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(CreateWav(1)) });
        });
        string output = Path.Combine(Path.GetTempPath(), $"lumen2-openai-{Guid.NewGuid():N}.wav");
        try
        {
            await using var provider = new OpenAiCompatTtsProvider("http://localhost:17493/v1/audio/speech", "tts-1", string.Empty, handler);
            await provider.SynthesizeAsync(new DubbingOptions("hello", "en", BaseRate: 1, StylePrompt: "  "), output);
            using JsonDocument json = JsonDocument.Parse(handler.RequestBody!);
            json.RootElement.TryGetProperty("instructions", out _).Should().BeFalse();
        }
        finally { if (File.Exists(output)) File.Delete(output); }
    }

    [Fact]
    public async Task ParsesVoiceboxVoicesAndOpenAiErrors()
    {
        var voices = new RecordingHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent("{\"object\":\"list\",\"data\":[{\"id\":\"v1\",\"name\":\"Voice One\",\"language\":\"vi\",\"engine\":\"x\",\"kind\":\"neural\"}]}", Encoding.UTF8, "application/json") }));
        await using var provider = new OpenAiCompatTtsProvider("http://localhost:17493/v1", handler: voices);
        (await provider.FetchVoicesAsync()).Should().ContainSingle().Which.Should().Be(new VoiceInfo("v1", "Voice One", "vi", "Neutral"));

        var errors = new RecordingHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
        { Content = new StringContent("{\"error\":{\"message\":\"bad voice\"}}", Encoding.UTF8, "application/json") }));
        await using var errorProvider = new OpenAiCompatTtsProvider(handler: errors);
        Func<Task> act = () => errorProvider.FetchVoicesAsync();
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*bad voice*");
    }

    private static byte[] CreateWav(int seconds)
    {
        int sampleRate = 8000, dataLength = sampleRate * seconds * 2;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        writer.Write(Encoding.ASCII.GetBytes("RIFF")); writer.Write(36 + dataLength); writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(sampleRate); writer.Write(sampleRate * 2); writer.Write((short)2); writer.Write((short)16);
        writer.Write(Encoding.ASCII.GetBytes("data")); writer.Write(dataLength); writer.Write(new byte[dataLength]);
        return stream.ToArray();
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        public string? RequestBody { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return await responder(request, cancellationToken);
        }
    }
}
