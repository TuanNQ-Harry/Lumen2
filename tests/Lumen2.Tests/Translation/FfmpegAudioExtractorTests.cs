using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using FluentAssertions;
using Lumen2.Translation;

namespace Lumen2.Tests.Translation;

public sealed class FfmpegAudioExtractorTests
{
    [Theory]
    [InlineData("fr-FR")]
    [InlineData("de-DE")]
    public void BuildArguments_UsesInvariantCultureAndRawFloat32Pipe(string cultureName)
    {
        CultureInfo originalCulture = CultureInfo.CurrentCulture;
        CultureInfo originalUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            var culture = CultureInfo.GetCultureInfo(cultureName);
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = culture;

            IReadOnlyList<string> args = FfmpegAudioExtractor.BuildArguments(
                @"C:\media\clip 01.mp4",
                TimeSpan.FromSeconds(12.5),
                TimeSpan.FromSeconds(20.25));

            args.Should().Equal(
                "-nostdin",
                "-v",
                "error",
                "-ss",
                "12.5",
                "-t",
                "20.25",
                "-i",
                @"C:\media\clip 01.mp4",
                "-vn",
                "-ac",
                "1",
                "-ar",
                "16000",
                "-f",
                "f32le",
                "-acodec",
                "pcm_f32le",
                "pipe:1");

            args.Should().NotContain("-af");
            args.Should().NotContain("wav");

            IReadOnlyList<string> mappedArgs = FfmpegAudioExtractor.BuildArguments(
                @"C:\media\clip 01.mp4",
                TimeSpan.FromSeconds(2),
                TimeSpan.FromSeconds(10),
                ffmpegStreamIndex: 2,
                speechFilter: true);

            mappedArgs.Should().ContainInOrder("-i", @"C:\media\clip 01.mp4", "-vn", "-map", "0:2", "-af", "highpass=f=80,lowpass=f=7600");

            IReadOnlyList<string> enhancedArgs = FfmpegAudioExtractor.BuildArguments(
                @"C:\media\clip 01.mp4",
                TimeSpan.FromSeconds(2),
                TimeSpan.FromSeconds(10),
                ffmpegStreamIndex: 1,
                speechFilter: true,
                enhancedVoice: true);

            enhancedArgs.Should().ContainInOrder("-af", "highpass=f=100,lowpass=f=7200");
            enhancedArgs.Should().NotContain(a => a.Contains("dynaudnorm", StringComparison.OrdinalIgnoreCase));

            IReadOnlyList<string> enhancedWithoutSpeechFilter = FfmpegAudioExtractor.BuildArguments(
                @"C:\media\clip 01.mp4",
                TimeSpan.FromSeconds(2),
                TimeSpan.FromSeconds(10),
                ffmpegStreamIndex: null,
                speechFilter: false,
                enhancedVoice: true);
            enhancedWithoutSpeechFilter.Should().ContainInOrder("-af", "highpass=f=100,lowpass=f=7200");
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    [Fact]
    public void BytesToFloatPcm_ConvertsLittleEndianBytesAndTruncatesTrailingPartialSample()
    {
        float[] expected = [0.0f, 0.5f, -0.75f, 1.0f];
        ReadOnlySpan<byte> alignedBytes = MemoryMarshal.AsBytes(expected.AsSpan());

        byte[] withTrailing = new byte[alignedBytes.Length + 3];
        alignedBytes.CopyTo(withTrailing);
        withTrailing[^1] = 0xFF;

        float[] decoded = FfmpegAudioExtractor.BytesToFloatPcm(withTrailing);
        decoded.Should().Equal(expected);
        FfmpegAudioExtractor.BytesToFloatPcm([]).Should().BeEmpty();
        FfmpegAudioExtractor.BytesToFloatPcm([1, 2, 3]).Should().BeEmpty();
    }

    [Fact]
    public async Task ExtractPcm16kMonoAsync_DecodesRealAudioViaFfmpegWhenInstalled()
    {
        string? ffmpegPath = FfmpegAudioExtractor.FindFfmpegExecutable();
        if (ffmpegPath is null)
        {
            return;
        }

        string tempWav = Path.Combine(Path.GetTempPath(), $"lumen2_ffmpeg_test_{Guid.NewGuid():N}.wav");
        try
        {
            WriteSineWaveFile(tempWav, sampleRate: 48_000, durationSeconds: 2, frequencyHz: 440.0, amplitude: 0.4);

            var extractor = new FfmpegAudioExtractor(ffmpegPath);
            float[] samples = await extractor.ExtractPcm16kMonoAsync(
                tempWav,
                TimeSpan.FromSeconds(0.25),
                TimeSpan.FromSeconds(1.0));

            samples.Length.Should().BeInRange(15_000, 17_000);
            samples.Should().OnlyContain(s => float.IsFinite(s) && s >= -1.01f && s <= 1.01f);

            double rms = Math.Sqrt(samples.Sum(s => (double)s * s) / samples.Length);
            rms.Should().BeGreaterThan(0.15);
        }
        finally
        {
            if (File.Exists(tempWav))
            {
                File.Delete(tempWav);
            }
        }
    }

    internal static void WriteSineWaveFile(
        string path,
        int sampleRate,
        int durationSeconds,
        double frequencyHz,
        double amplitude)
    {
        int totalSamples = sampleRate * durationSeconds;
        int dataSize = totalSamples * 2;
        byte[] wav = new byte[44 + dataSize];

        "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4, 4), 36 + dataSize);
        "WAVE"u8.CopyTo(wav.AsSpan(8, 4));
        "fmt "u8.CopyTo(wav.AsSpan(12, 4));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20, 2), 1);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22, 2), 1);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24, 4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28, 4), sampleRate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32, 2), 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34, 2), 16);
        "data"u8.CopyTo(wav.AsSpan(36, 4));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40, 4), dataSize);

        Span<byte> pcmOut = wav.AsSpan(44);
        for (int i = 0; i < totalSamples; i++)
        {
            double sample = amplitude * Math.Sin(2.0 * Math.PI * frequencyHz * i / sampleRate);
            short quantized = (short)Math.Clamp(Math.Round(sample * short.MaxValue), short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(pcmOut.Slice(i * 2, 2), quantized);
        }

        File.WriteAllBytes(path, wav);
    }
}
