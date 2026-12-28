using System.Buffers.Binary;
using System.Text.Json;
using FluentAssertions;
using Lumen2.Translation;

namespace Lumen2.Tests.Translation;

public sealed class ExternalVocalSeparatorTests
{
    [Fact]
    public void AudioCppArgumentsAndVulkanEnvironmentAreStable()
    {
        AudioCppVulkanSeparator.BuildArguments("family", "model.gguf", "vulkan", "in.wav", "out")
            .Should().Equal("--task", "sep", "--family", "family", "--model", "model.gguf", "--backend", "vulkan", "--device", "0", "--audio", "in.wav", "--out-dir", "out");
        AudioCppVulkanSeparator.BuildArguments("family", "model.gguf", "cpu", "in.wav", "out").Should().NotContain("--device");
        AudioCppVulkanSeparator.BuildEnvironmentVariables("vulkan").Should().BeEquivalentTo(new Dictionary<string, string>
        { ["GGML_VK_DISABLE_ASYNC"] = "1", ["GGML_VK_DISABLE_COOPMAT"] = "1" });
        AudioCppVulkanSeparator.BuildEnvironmentVariables("cpu").Should().BeEmpty();
    }

    [Fact]
    public void UvrArgumentsPutOptionalCpuBeforeTheSource()
    {
        Uvr6CliVocalSeparator.BuildArguments("in.wav", "out", "My model").Should()
            .Equal("separate", "--method", "mdx", "--model", "My model", "--format", "wav", "--output", "out", "in.wav");
        Uvr6CliVocalSeparator.BuildArguments("in.wav", "out", useCpu: true).Last().Should().Be("in.wav");
    }

    [Fact]
    public void ValidateStemsChecksExistenceAndDuration()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lumen2-m3-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string source = Path.Combine(dir, "source.wav"), vocals = Path.Combine(dir, "vocals.wav"), instrumental = Path.Combine(dir, "instrumental.wav");
            WritePcmWav(source, 48_000); WritePcmWav(vocals, 48_000); WritePcmWav(instrumental, 48_000);
            ExternalVocalSeparator.ValidateStems(source, vocals, instrumental, out _).Should().BeTrue();
            File.WriteAllBytes(instrumental, []);
            ExternalVocalSeparator.ValidateStems(source, vocals, instrumental, out _).Should().BeFalse();
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void ExplicitMissingSeparatorDoesNotThrow()
    {
        ExternalVocalSeparator.CreateDefault(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".exe")).Should().BeNull();
    }

    [Fact]
    public void RemuxArgumentsSelectTheThreeInputGraphAndGuardOverwrite()
    {
        var args = VideoDubPreprocessor.BuildDualTrackRemuxArguments("source.mkv", "dub.wav", "out.mkv", instrumentalAudioPath: "bgm.wav");
        args.Should().Contain("-i").And.Contain("bgm.wav");
        args.Single(a => a.Contains("[2:a]", StringComparison.Ordinal)).Should().Contain("ratio=2.2");
        args.Should().ContainInOrder("-c:v", "copy", "-disposition:a:0", "default", "-disposition:a:1", "0");
        FluentActions.Invoking(() => VideoDubPreprocessor.BuildDualTrackRemuxArguments("source.mkv", "dub.wav", "source.mkv"))
            .Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void ManifestSchemaV2IsReadableAndV3StemsRoundTrip()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lumen2-pack-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var store = new DubPackStore(dir);
            var manifest = new DubPackManifest(3, "fp", "media.mkv", 1, 1, "zh", "en", "test", "voice", "", true, DateTimeOffset.UtcNow, [], "summary", "stems/vocals.wav", "stems/instrumental.wav");
            store.SaveManifestAtomic(dir, manifest);
            store.TryLoadManifest(dir, out var loaded).Should().BeTrue();
            loaded!.VocalsRelativePath.Should().Be("stems/vocals.wav");
            loaded.AutoGlossarySummary.Should().Be("summary");
            var v2 = manifest with { SchemaVersion = 2, VocalsRelativePath = null, InstrumentalRelativePath = null };
            File.WriteAllText(Path.Combine(dir, "manifest.json"), JsonSerializer.Serialize(v2));
            store.TryLoadManifest(dir, out var old).Should().BeTrue();
            File.WriteAllText(Path.Combine(dir, "manifest.json"), JsonSerializer.Serialize(v2 with { SchemaVersion = 1 }));
            store.TryLoadManifest(dir, out _).Should().BeFalse();
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void WritePcmWav(string path, int samples)
    {
        int dataBytes = samples * 2 * 2;
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8.ToArray()); writer.Write(36 + dataBytes); writer.Write("WAVE"u8.ToArray());
        writer.Write("fmt "u8.ToArray()); writer.Write(16); writer.Write((short)1); writer.Write((short)2); writer.Write(48_000); writer.Write(192_000); writer.Write((short)4); writer.Write((short)16);
        writer.Write("data"u8.ToArray()); writer.Write(dataBytes); writer.Write(new byte[dataBytes]);
    }
}
