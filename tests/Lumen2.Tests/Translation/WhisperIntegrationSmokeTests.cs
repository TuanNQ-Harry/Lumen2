using FluentAssertions;
using Lumen2.Core.Models;
using Lumen2.Translation;
using Whisper.net.LibraryLoader;
using Xunit.Abstractions;

namespace Lumen2.Tests.Translation;

public sealed class WhisperIntegrationSmokeTests(ITestOutputHelper output)
{
    [Fact]
    public void WhisperRuntimeConfigurator_ConfiguresExpectedOrderAndGuardsMissingModels()
    {
        WhisperRuntimeConfigurator.ConfigureRuntimeOrder(useVulkan: true);
        RuntimeOptions.RuntimeLibraryOrder.Should().Equal(RuntimeLibrary.Vulkan, RuntimeLibrary.Cpu);

        Action missingModel = () => WhisperRuntimeConfigurator.CreateFactoryWithFallback(
            Path.Combine(Path.GetTempPath(), $"missing_{Guid.NewGuid():N}.bin"),
            useVulkan: true);
        missingModel.Should().Throw<FileNotFoundException>();
    }

    [Fact]
    public void WhisperRuntimeConfigurator_InitializeWithFallback_FallsBackToCpuOnVulkanException()
    {
        var attempts = new List<bool>();
        var logs = new List<string>();
        var expectedEx = new InvalidOperationException("Simulated Vulkan device failure");

        var result = WhisperRuntimeConfigurator.InitializeWithFallback(
            "dummy-model.bin",
            preferVulkan: true,
            preferGpu =>
            {
                attempts.Add(preferGpu);
                if (preferGpu)
                {
                    throw expectedEx;
                }

                return "cpu-factory";
            },
            logs.Add);

        attempts.Should().Equal(true, false);
        result.Result.Should().Be("cpu-factory");
        result.ActiveRuntime.Should().Be(WhisperActiveRuntime.Cpu);
        result.FellBackToCpu.Should().BeTrue();
        result.FallbackException.Should().BeSameAs(expectedEx);
        logs.Should().ContainSingle(l => l.Contains("Simulated Vulkan device failure", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LocalBaseModel_LoadsWithVulkanOrCpuFallbackAndDisposesAsynchronously()
    {
        var modelManager = new WhisperModelManager();
        string baseModelPath = modelManager.GetModelPath(TranslationModelOption.FallbackModelFileName);
        if (!File.Exists(baseModelPath))
        {
            output.WriteLine($"Skipping Whisper smoke test; model not found at {baseModelPath}.");
            return;
        }

        string? vadPath = modelManager.IsVadModelInstalled()
            ? modelManager.GetVadModelPath()
            : null;

        var logs = new List<string>();
        var translator = new WhisperChineseTranslator(
            baseModelPath,
            vadPath,
            useVulkan: true,
            log: logs.Add);

        output.WriteLine($"ActiveRuntime={translator.ActiveRuntime}, LoadedLibrary={RuntimeOptions.LoadedLibrary}, FellBackToCpu={translator.FellBackToCpu}");
        foreach (string entry in logs)
        {
            output.WriteLine($"Log: {entry}");
        }

        translator.ActiveRuntime.Should().BeOneOf(WhisperActiveRuntime.Vulkan, WhisperActiveRuntime.Cpu);

        // Silent buffer skips Whisper cleanly via VAD and produces zero cues.
        IReadOnlyList<TranslatedCue> silentCues = await translator.TranslateChunkAsync(
            new float[16_000],
            TimeSpan.Zero);
        silentCues.Should().BeEmpty();

        // Synthesized non-silent PCM exercises WhisperProcessor.ProcessAsync end-to-end.
        float[] tonePcm = BuildSpeechAmplitudeTone(sampleRate: 16_000, durationSeconds: 1.5);
        TimeSpan chunkOffset = TimeSpan.FromSeconds(10);
        IReadOnlyList<TranslatedCue> toneCues = await translator.TranslateChunkAsync(
            tonePcm,
            chunkOffset);
        toneCues.Should().OnlyContain(c => c.Start >= chunkOffset && c.End > c.Start);

        // If ffmpeg is available, verify full FFmpeg f32le pipe -> WhisperChineseTranslator round-trip.
        string? ffmpegPath = FfmpegAudioExtractor.FindFfmpegExecutable();
        if (ffmpegPath is not null)
        {
            string tempWav = Path.Combine(Path.GetTempPath(), $"lumen2_whisper_roundtrip_{Guid.NewGuid():N}.wav");
            try
            {
                FfmpegAudioExtractorTests.WriteSineWaveFile(
                    tempWav,
                    sampleRate: 44_100,
                    durationSeconds: 2,
                    frequencyHz: 320.0,
                    amplitude: 0.3);

                var extractor = new FfmpegAudioExtractor(ffmpegPath);
                float[] extracted = await extractor.ExtractPcm16kMonoAsync(
                    tempWav,
                    TimeSpan.Zero,
                    TimeSpan.FromSeconds(1.5));
                extracted.Should().NotBeEmpty();

                IReadOnlyList<TranslatedCue> roundTripCues = await translator.TranslateChunkAsync(
                    extracted,
                    TimeSpan.FromSeconds(5));
                roundTripCues.Should().OnlyContain(c => c.Start >= TimeSpan.FromSeconds(5) && c.End > c.Start);
            }
            finally
            {
                if (File.Exists(tempWav))
                {
                    File.Delete(tempWav);
                }
            }
        }

        // Async disposal must unwind cleanly and remain idempotent.
        await translator.DisposeAsync();
        await translator.DisposeAsync();

        Func<Task> afterDispose = () => translator.TranslateChunkAsync(tonePcm, TimeSpan.Zero);
        await afterDispose.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task LocalBaseModel_InitializesJapaneseKoreanAndAutoDetectCleanly()
    {
        var modelManager = new WhisperModelManager();
        string baseModelPath = modelManager.GetModelPath(TranslationModelOption.FallbackModelFileName);
        if (!File.Exists(baseModelPath))
        {
            output.WriteLine($"Skipping Whisper multi-language smoke test; model not found at {baseModelPath}.");
            return;
        }

        string? vadPath = modelManager.IsVadModelInstalled() ? modelManager.GetVadModelPath() : null;
        float[] tonePcm = BuildSpeechAmplitudeTone(16_000, 1.5);

        await using var jaTranslator = new WhisperChineseTranslator(
            baseModelPath,
            vadPath,
            useVulkan: true,
            glossaryPrompt: "ユミ",
            sourceLanguage: "ja",
            translateToEnglish: false);
        jaTranslator.SourceLanguage.Should().Be("ja");
        jaTranslator.TranslatesToEnglish.Should().BeFalse();
        _ = await jaTranslator.TranslateChunkAsync(tonePcm, TimeSpan.Zero);

        await using var koTranslator = new WhisperChineseTranslator(
            baseModelPath,
            vadPath,
            useVulkan: true,
            glossaryPrompt: "민수",
            sourceLanguage: "ko",
            translateToEnglish: true);
        koTranslator.SourceLanguage.Should().Be("ko");
        koTranslator.TranslatesToEnglish.Should().BeTrue();
        _ = await koTranslator.TranslateChunkAsync(tonePcm, TimeSpan.Zero);

        await using var autoTranslator = new WhisperChineseTranslator(
            baseModelPath,
            vadPath,
            useVulkan: true,
            sourceLanguage: "auto",
            translateToEnglish: true);
        autoTranslator.SourceLanguage.Should().Be("auto");
        _ = await autoTranslator.TranslateChunkAsync(tonePcm, TimeSpan.Zero);
    }

    private static float[] BuildSpeechAmplitudeTone(int sampleRate, double durationSeconds)
    {
        int count = (int)(sampleRate * durationSeconds);
        float[] buffer = new float[count];
        for (int i = 0; i < count; i++)
        {
            buffer[i] = 0.25f * MathF.Sin(2.0f * MathF.PI * 320.0f * i / sampleRate);
        }

        return buffer;
    }
}
