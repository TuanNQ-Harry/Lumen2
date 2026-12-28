using FluentAssertions;
using Lumen2.Services;
using Lumen2.Translation;

namespace Lumen2.Tests.Translation;

public sealed class LocalPythonTtsProviderTests
{
    [Fact]
    public async Task ChatterboxRejectsVietnameseBeforeStartingPython()
    {
        LocalPythonTtsProvider.SupportsLanguage(LocalPythonTtsEngine.Chatterbox, "vi").Should().BeFalse();
        LocalPythonTtsProvider.SupportsLanguage(LocalPythonTtsEngine.Chatterbox, "en-US").Should().BeTrue();
        LocalPythonTtsProvider.SupportsLanguage(LocalPythonTtsEngine.Chatterbox, "pl").Should().BeTrue();
        LocalPythonTtsProvider.SupportsLanguage(LocalPythonTtsEngine.VieNeu, "vi").Should().BeTrue();
        var provider = new LocalPythonTtsProvider(LocalPythonTtsEngine.Chatterbox, "missing-python.exe");
        Func<Task> act = () => provider.SynthesizeAsync(new DubbingOptions("hello", "vi"), "out.wav");
        await act.Should().ThrowAsync<NotSupportedException>();
    }
    [Theory]
    [InlineData(LocalPythonTtsEngine.VieNeu, "from vieneu import Vieneu")]
    [InlineData(LocalPythonTtsEngine.Chatterbox, "from chatterbox.mtl_tts import ChatterboxMultilingualTTS")]
    public void BuildWorkerScript_ContainsExpectedEngineImportsAndProtocolMarker(LocalPythonTtsEngine engine, string expectedImport)
    {
        var script = LocalPythonTtsProvider.BuildWorkerScript(engine);

        script.Should().Contain(expectedImport);
        script.Should().Contain("LUMEN2_TTS_JSON:");
        script.Should().Contain("sys.stdout.flush()");
        script.Should().Contain("json.loads(line)");
    }

    [Fact]
    public void SerializeAndParseProtocol_HandlesUnicodeAndIgnoresChatter()
    {
        var request = LocalPythonTtsProvider.SerializeRequestJson("Zażółć gęślą jaźń 你好", "out.wav", "ref.wav", "pl");

        request.Should().Contain("text");
        LocalPythonTtsProvider.TryParseResponseLine("library chatter", out _, out _, out _).Should().BeFalse();
        LocalPythonTtsProvider.TryParseResponseLine("LUMEN2_TTS_JSON:{\"ok\":true,\"path\":\"out.wav\"}", out var ok, out var error, out var ready).Should().BeTrue();
        ok.Should().BeTrue();
        error.Should().BeNull();
        ready.Should().BeFalse();
        LocalPythonTtsProvider.TryParseResponseLine("LUMEN2_TTS_JSON:{\"ready\":true}", out _, out _, out ready).Should().BeTrue();
        ready.Should().BeTrue();
    }

    [Fact]
    public void CreateStartInfo_ConfiguresUtf8AndEspeakForVieNeu()
    {
        var espeak = Path.Combine(Path.GetTempPath(), "Lumen2-espeak-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(espeak);
        try
        {
            var info = LocalPythonTtsProvider.CreateStartInfo(LocalPythonTtsEngine.VieNeu, "python.exe", "worker.py", espeak);

            info.UseShellExecute.Should().BeFalse();
            info.CreateNoWindow.Should().BeTrue();
            info.RedirectStandardInput.Should().BeTrue();
            info.RedirectStandardOutput.Should().BeTrue();
            info.RedirectStandardError.Should().BeTrue();
            info.Environment["PYTHONUTF8"].Should().Be("1");
            info.Environment["PYTHONIOENCODING"].Should().Be("utf-8");
            info.Environment["PATH"].Should().StartWith(espeak + Path.PathSeparator);
            info.Environment["PHONEMIZER_ESPEAK_LIBRARY"].Should().Be(Path.Combine(espeak, "libespeak-ng.dll"));
        }
        finally { Directory.Delete(espeak, recursive: true); }
    }

    [Fact]
    public void IsAvailable_ChecksPythonAndReferenceAudio()
    {
        var root = CreateTempDirectory();
        try
        {
            var python = Path.Combine(root, "python.exe");
            var reference = Path.Combine(root, "reference.wav");
            File.WriteAllBytes(reference, [1]);
            var provider = new LocalPythonTtsProvider(LocalPythonTtsEngine.VieNeu, python, reference);
            provider.IsAvailable.Should().BeFalse();
            File.WriteAllBytes(python, [1]);
            provider.IsAvailable.Should().BeTrue();
            provider.DefaultReferenceAudioPathResolved.Should().Be(reference);
            File.Delete(reference);
            provider.IsAvailable.Should().BeFalse();
        }
        finally { DeleteTempDirectory(root); }
    }

    [Fact]
    public async Task SynthesizeAsync_ThrowsWhenUnavailable_AndRejectsBlankInput()
    {
        var root = CreateTempDirectory();
        try
        {
            await using var provider = new LocalPythonTtsProvider(
                LocalPythonTtsEngine.Chatterbox,
                Path.Combine(root, "missing-python.exe"),
                Path.Combine(root, "missing-reference.wav"));

            await Assert.ThrowsAsync<ArgumentException>(() => provider.SynthesizeAsync(new DubbingOptions(" ", "pl"), Path.Combine(root, "out.wav")));
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.SynthesizeAsync(new DubbingOptions("hello", "pl"), Path.Combine(root, "out.wav")));
            error.Message.Should().Contain("Python executable");
        }
        finally { DeleteTempDirectory(root); }
    }

    [Theory]
    [InlineData("VieNeuLocal")]
    [InlineData("ChatterboxLocal")]
    public void ConfigService_AcceptsVieNeuAndChatterboxBackends(string backend)
    {
        var root = CreateTempDirectory();
        try
        {
            var service = new ConfigService(Path.Combine(root, "config.json"));
            service.Update(config => config.DubbingBackend = backend);
            service.GetSnapshot().DubbingBackend.Should().Be(backend);
        }
        finally { DeleteTempDirectory(root); }
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "Lumen2-PythonTts-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTempDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch (IOException) { }
    }
}
