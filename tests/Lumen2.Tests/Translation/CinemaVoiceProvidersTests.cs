using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Lumen2.Core.Models;
using Lumen2.Services;
using Lumen2.Translation;

namespace Lumen2.Tests.Translation;

public sealed class CinemaVoiceProvidersTests
{
    [Fact]
    public void VoiceCatalog_ReturnsStudioPresetsAndCinemaVoicesPerBackend()
    {
        VoiceCatalog.GetVieNeuStudioPresets().Should().HaveCount(3);
        VoiceCatalog.GetVoicesForBackendAndLanguage("VieNeuLocal", "vi").Select(v => v.VoiceId)
            .Should().ContainInOrder("studio-calm", "studio-hook", "studio-encouraging");
        VoiceCatalog.GetVoicesForBackendAndLanguage("VoxCpm2Local", "en").Should().Contain(v => v.VoiceId == "vox-cinema-male");
        VoiceCatalog.GetVoicesForBackendAndLanguage("GeminiTts", "vi").Should().Contain(v => v.VoiceId == "Charon");
        VoiceCatalog.ResolveVoxCpm2VoiceDesignPrompt("vox-dramatic").Should().Contain("dramatic");
    }

    [Fact]
    public async Task GeminiTtsProvider_BlankKeyWithoutEnvVar_IsUnavailableWithoutThrowing()
    {
        string? originalKey = Environment.GetEnvironmentVariable("GEMINI_API_KEY");
        try
        {
            Environment.SetEnvironmentVariable("GEMINI_API_KEY", null);
            await using var provider = new GeminiTtsProvider("   ");
            provider.IsAvailable.Should().BeFalse();
        }
        finally
        {
            Environment.SetEnvironmentVariable("GEMINI_API_KEY", originalKey);
        }
    }

    [Fact]
    public void VoxCpm2CliTtsProvider_BuildArguments_SupportsVoiceDesignAndUltimateCloning()
    {
        string directory = Directory.CreateTempSubdirectory("lumen2-vox-").FullName;
        try
        {
            string reference = Path.Combine(directory, "reference.wav");
            File.WriteAllBytes(reference, [1]);
            File.WriteAllText(Path.ChangeExtension(reference, ".txt"), "spoken reference transcript");
            var clone = VoxCpm2CliTtsProvider.BuildArguments("Line", "out.wav", "base.gguf", "acoustic.gguf", reference);
            clone.Should().ContainInOrder("--prompt-wav", reference, "--prompt-text", "spoken reference transcript");

            var designed = VoxCpm2CliTtsProvider.BuildArguments("Line", "out.wav", "base.gguf", "acoustic.gguf", null, null, "cinematic actor");
            designed[1].Should().Be("(cinematic actor) Line");
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task GeminiTtsProvider_SynthesizesPcmToValidWavWithHeaderAuthAndNoKeyLeak()
    {
        const string key = "test-secret-key";
        byte[] pcm = new byte[48_000];
        string? requestKey = null;
        string? requestUrl = null;
        string? requestJson = null;
        using var handler = new FakeHandler(async request =>
        {
            requestKey = request.Headers.GetValues("x-goog-api-key").Single();
            requestUrl = request.RequestUri?.ToString();
            requestJson = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { candidates = new[] { new { content = new { parts = new[] { new { inlineData = new { data = Convert.ToBase64String(pcm), mimeType = "audio/pcm;rate=24000" } } } } } } }))
            };
        });
        using var client = new HttpClient(handler);
        await using var provider = new GeminiTtsProvider(key, null, null, client);
        string output = Path.Combine(Path.GetTempPath(), $"lumen2-gemini-{Guid.NewGuid():N}.wav");
        try
        {
            var clip = await provider.SynthesizeAsync(new DubbingOptions("Hello cinema", "en", "Charon"), output);
            requestKey.Should().Be(key);
            requestUrl.Should().NotContain(key);
            requestJson.Should().Contain("\"AUDIO\"");
            File.ReadAllBytes(output).Take(4).Should().Equal(Encoding.ASCII.GetBytes("RIFF"));
            clip.EstimatedDuration.Should().Be(TimeSpan.FromSeconds(1));
        }
        finally { try { File.Delete(output); } catch { } }

        using var errorClient = new HttpClient(new FakeHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest))));
        await using var errorProvider = new GeminiTtsProvider(key, null, null, errorClient);
        Func<Task> action = async () => await errorProvider.SynthesizeAsync(new DubbingOptions("x", "en"), output);
        (await action.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().NotContain(key);
    }

    [Fact]
    public void ConfigService_SanitizesGeminiTtsBackendAndStylePrompt()
    {
        string path = Path.Combine(Path.GetTempPath(), $"lumen2-config-{Guid.NewGuid():N}.json");
        try
        {
            var service = new ConfigService(path);
            var snapshot = service.Update(c => { c.DubbingBackend = "GeminiTts"; c.DubbingStylePrompt = "  warm cinema  "; });
            snapshot.DubbingBackend.Should().Be("GeminiTts");
            snapshot.DubbingStylePrompt.Should().Be("warm cinema");
        }
        finally { try { File.Delete(path); } catch { } }
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => handler(request);
    }
}
