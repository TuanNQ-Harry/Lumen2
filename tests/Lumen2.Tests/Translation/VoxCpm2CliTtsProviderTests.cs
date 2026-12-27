using System.Buffers.Binary;
using FluentAssertions;
using Lumen2.Translation;

namespace Lumen2.Tests.Translation;

public sealed class VoxCpm2CliTtsProviderTests
{
    [Fact]
    public void BuildArguments_OmitsMissingReference_AndIncludesExistingReference()
    {
        var root = CreateTempDirectory();
        try
        {
            var reference = Path.Combine(root, "reference.wav");
            var missing = Path.Combine(root, "missing.wav");
            File.WriteAllBytes(reference, [1]);

            VoxCpm2CliTtsProvider.BuildArguments("hello world", "out.wav", "base.gguf", "acoustic.gguf", missing)
                .Should().Equal("-t", "hello world", "-o", "out.wav", "base.gguf", "acoustic.gguf");
            VoxCpm2CliTtsProvider.BuildArguments("hello", "out.wav", "base.gguf", "acoustic.gguf", reference)
                .Should().Equal("-t", "hello", "-o", "out.wav", "-r", reference, "base.gguf", "acoustic.gguf");
        }
        finally { DeleteTempDirectory(root); }
    }

    [Fact]
    public void CreateStartInfo_SetsRequiredVulkanEnvVarsAndNoWindow()
    {
        var info = VoxCpm2CliTtsProvider.CreateStartInfo("voxcpm2-cli.exe", "hello", "out.wav", "base.gguf", "acoustic.gguf");

        info.UseShellExecute.Should().BeFalse();
        info.CreateNoWindow.Should().BeTrue();
        info.RedirectStandardOutput.Should().BeTrue();
        info.RedirectStandardError.Should().BeTrue();
        info.Environment["GGML_VK_DISABLE_ASYNC"].Should().Be("1");
        info.Environment["GGML_VK_DISABLE_COOPMAT"].Should().Be("1");
        info.ArgumentList.Should().Equal("-t", "hello", "-o", "out.wav", "base.gguf", "acoustic.gguf");
    }

    [Fact]
    public void IsAvailable_ReturnsFalseWhenFilesMissing_AndTrueWhenPresent()
    {
        var root = CreateTempDirectory();
        try
        {
            var executable = Path.Combine(root, "voxcpm2-cli.exe");
            var provider = new VoxCpm2CliTtsProvider(executable, root);
            provider.IsAvailable.Should().BeFalse();

            File.WriteAllBytes(executable, [1]);
            File.WriteAllBytes(provider.BaseLmPath, [1]);
            File.WriteAllBytes(provider.AcousticPath, [1]);
            provider.IsAvailable.Should().BeTrue();
        }
        finally { DeleteTempDirectory(root); }
    }

    [Fact]
    public async Task SynthesizeAsync_ThrowsClearErrorWhenUnavailable_AndRejectsBlankInput()
    {
        var root = CreateTempDirectory();
        try
        {
            var provider = new VoxCpm2CliTtsProvider(Path.Combine(root, "missing.exe"), root);
            await Assert.ThrowsAsync<ArgumentException>(() => provider.SynthesizeAsync(new DubbingOptions(" ", "en"), Path.Combine(root, "out.wav")));
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.SynthesizeAsync(new DubbingOptions("hello", "en"), Path.Combine(root, "out.wav")));
            error.Message.Should().Contain("VoxCPM2").And.Contain("Missing executable or model weights");
        }
        finally { DeleteTempDirectory(root); }
    }

    [Fact]
    public void EstimateWavDuration_ReadsValidPcmWavHeader_AndFallsBackForInvalid()
    {
        var root = CreateTempDirectory();
        try
        {
            var wav = Path.Combine(root, "valid.wav");
            WritePcmWav(wav, byteRate: 16_000, dataSize: 32_000);

            VoxCpm2CliTtsProvider.EstimateWavDuration(wav, "ignored").Should().Be(TimeSpan.FromSeconds(2));
            File.WriteAllBytes(wav, [1, 2, 3]);
            VoxCpm2CliTtsProvider.EstimateWavDuration(wav, "one two").Should().Be(TimeSpan.FromSeconds(0.8));
        }
        finally { DeleteTempDirectory(root); }
    }

    private static void WritePcmWav(string path, int byteRate, int dataSize)
    {
        var bytes = new byte[44 + dataSize];
        "RIFF"u8.CopyTo(bytes);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), (uint)(bytes.Length - 8));
        "WAVE"u8.CopyTo(bytes.AsSpan(8));
        "fmt "u8.CopyTo(bytes.AsSpan(12));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(20), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(22), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24), 16_000);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28), (uint)byteRate);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(32), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(34), 16);
        "data"u8.CopyTo(bytes.AsSpan(36));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(40), (uint)dataSize);
        File.WriteAllBytes(path, bytes);
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "Lumen2-VoxCpm2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTempDirectory(string path)
    {
        try { Directory.Delete(path, recursive: true); } catch (IOException) { }
    }
}
