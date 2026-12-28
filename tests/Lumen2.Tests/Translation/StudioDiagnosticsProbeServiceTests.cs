using FluentAssertions;
using Lumen2.Core.Models;
using Lumen2.Translation;

namespace Lumen2.Tests.Translation;

public sealed class StudioDiagnosticsProbeServiceTests
{
    [Theory]
    [InlineData(null, 0)]
    [InlineData("", 0)]
    [InlineData("a,b;c\nd", 4)]
    [InlineData(" first ; second\r\n third ", 3)]
    public void CountConfiguredKeys_ReportsOnlyTheNumber(string? raw, int expected)
    {
        StudioDiagnosticsProbeService.CountConfiguredKeys(raw).Should().Be(expected);
    }

    [Fact]
    public void EvaluateMemoryStatus_UsesFourGbBoundary()
    {
        StudioDiagnosticsProbeService.EvaluateMemoryStatus(3.99, 16).Should().Be(DiagnosticProbeStatus.Warning);
        StudioDiagnosticsProbeService.EvaluateMemoryStatus(4.0, 16).Should().Be(DiagnosticProbeStatus.Ok);
    }

    [Fact]
    public void ReportText_DoesNotContainConfiguredApiKey()
    {
        const string secret = "sample-secret-value";
        var report = new StudioDiagnosticsReport(DateTimeOffset.UtcNow,
            [new DiagnosticProbeItem("LLM", "Keys", DiagnosticProbeStatus.Ok, "1 key(s)", "Key values are redacted")], 8, 16);
        report.FormatAsText().Should().NotContain(secret).And.Contain("1 key(s)");
    }

    [Fact]
    public async Task AudioAddonsReportInstalledNativeFamilies()
    {
        var service = new StudioDiagnosticsProbeService(ramProbe: () => (8, 16), tcpProbe: (_, _) => false);
        var report = await service.RunAllProbesAsync(new AppConfig());
        var separator = report.Items.Single(i => i.Name == "Vocal Separator");
        var diarizer = report.Items.Single(i => i.Name == "Acoustic Diarizer");
        separator.Status.Should().BeOneOf(DiagnosticProbeStatus.Ok, DiagnosticProbeStatus.Warning);
        diarizer.Status.Should().BeOneOf(DiagnosticProbeStatus.Ok, DiagnosticProbeStatus.Warning);
        if (AudioCppLocator.FindExecutable() is null) return;
        if (AudioCppLocator.FindSeparationModel() is { } model)
        {
            separator.Status.Should().Be(DiagnosticProbeStatus.Ok);
            separator.Value.Should().Be(Path.GetFileName(model).StartsWith("bs-", StringComparison.Ordinal)
                ? "AudioCpp Vulkan (bs_roformer)" : "AudioCpp Vulkan (mel_band_roformer)");
        }
        if (AudioCppLocator.FindDiarizationModel() is not null && new FfmpegAudioExtractor().ResolvedFfmpegPath is not null)
        {
            diarizer.Status.Should().Be(DiagnosticProbeStatus.Ok);
            diarizer.Value.Should().Be("AudioCpp Vulkan (nemotron_3_diar)");
        }
    }

    [Fact]
    public async Task RunAllProbesAsync_IsBestEffortForMissingTools()
    {
        var config = new AppConfig
        {
            DubbingVocalSeparatorPath = Path.Combine(Path.GetTempPath(), "missing-lumen-separator.exe"),
            DubbingOpenAiCompatEndpoint = "http://127.0.0.1:1",
            TranslationLlmKey = "first-secret;second-secret"
        };
        var service = new StudioDiagnosticsProbeService(ramProbe: () => (8, 16), tcpProbe: (_, _) => false);
        var report = await service.RunAllProbesAsync(config);
        report.Items.Should().Contain(x => x.Name == "Vocal Separator" && x.Status == DiagnosticProbeStatus.Error);
        report.Items.Should().Contain(x => x.Name == "OpenAiCompat" && x.Status == DiagnosticProbeStatus.Warning);
        report.FormatAsText().Should().NotContain("first-secret").And.NotContain("second-secret");
    }
}
