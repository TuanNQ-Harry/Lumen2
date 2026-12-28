using Lumen2.Translation;

namespace Lumen2.Tests.Translation;

public sealed class AudioCppLocatorTests
{
    [Fact]
    public void ExplicitThenPrimaryThenFallbackWithoutHostFiles()
    {
        var root = Directory.CreateTempSubdirectory("lumen-locator-");
        try
        {
            string primary = root.CreateSubdirectory("primary").FullName;
            string fallback = root.CreateSubdirectory("fallback").FullName;
            string[] dirs = [primary, fallback];
            string exe = Path.Combine(root.FullName, "audiocpp_cli.exe");
            const string mel = "mel-band-roformer-q8_0.gguf";
            const string bs = "bs-roformer-ep368-q8_0.gguf";
            const string diar = "nemotron-3-diarization-q8_0.gguf";
            Assert.Null(AudioCppLocator.FindExecutable(null, dirs, includeDefaultDirectories: false));
            foreach (string dir in new[] { fallback, primary, root.FullName })
            {
                string cli = Path.Combine(dir, "audiocpp_cli.exe");
                File.WriteAllBytes(cli, []);
                File.WriteAllBytes(Path.Combine(dir, bs), []);
                File.WriteAllBytes(Path.Combine(dir, diar), []);
                Assert.Equal(cli, AudioCppLocator.FindExecutable(exe, dirs, false));
                Assert.Equal(Path.Combine(dir, bs), AudioCppLocator.FindSeparationModel(exe, dirs, false));
                Assert.Equal(Path.Combine(dir, diar), AudioCppLocator.FindDiarizationModel(exe, dirs, false));
                File.WriteAllBytes(Path.Combine(dir, mel), []);
                Assert.Equal(Path.Combine(dir, mel), AudioCppLocator.FindSeparationModel(exe, dirs, false));
            }
            Assert.Equal("AudioCpp Vulkan (mel_band_roformer)", new AudioCppVulkanSeparator(exe).BackendName);
        }
        finally { root.Delete(true); }
    }
}
