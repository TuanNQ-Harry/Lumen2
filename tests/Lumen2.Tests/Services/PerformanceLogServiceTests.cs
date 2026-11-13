using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Lumen2.Services;

namespace Lumen2.Tests.Services;

public sealed class PerformanceLogServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _logPath;
    private readonly string _jsonlPath;

    public PerformanceLogServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"lumen2_perf_{Guid.NewGuid():N}");
        _logPath = Path.Combine(_tempDir, "logs", "performance.log");
        _jsonlPath = Path.Combine(_tempDir, "logs", "events.jsonl");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task MarkMeasureAndLogEvent_WriteValidPerformanceLogAndSchemaCompliantJsonl()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("fr-FR");

            using (var logger = new PerformanceLogService(_logPath, _jsonlPath))
            {
                logger.Mark("startup", "main_window_shown");

                using (logger.Measure("scanner", "scan_folder"))
                {
                    await Task.Delay(5);
                }

                await logger.MeasureAsync("probe", "probe_item", () => Task.FromResult(42));

                logger.LogEvent(
                    level: "warn",
                    component: "translation",
                    message: "vulkan_fallback_cpu",
                    evidenceReferences: new[] { "rx6600_device_0" },
                    context: new Dictionary<string, object?> { ["model"] = "ggml-base.bin" });
            }

            var logLines = File.ReadAllLines(_logPath);
            logLines.Should().HaveCount(4);
            logLines[0].Should().Contain("area=startup op=\"main_window_shown\"");
            logLines[1].Should().Contain("area=scanner op=\"scan_folder\" elapsed_ms=");
            logLines[1].Should().NotContain(",", "InvariantCulture dot decimal must be used even under fr-FR");

            var jsonLines = File.ReadAllLines(_jsonlPath);
            jsonLines.Should().HaveCount(4);

            var allowedRootProps = new HashSet<string>(StringComparer.Ordinal)
            {
                "id", "timestamp", "source", "level", "message", "traceability", "evidence_references", "context"
            };
            var allowedSourceProps = new HashSet<string>(StringComparer.Ordinal)
            {
                "system", "component", "version", "environment"
            };
            var allowedTraceProps = new HashSet<string>(StringComparer.Ordinal)
            {
                "trace_id", "span_id", "correlation_id", "parent_id"
            };
            var allowedLevels = new HashSet<string>(StringComparer.Ordinal)
            {
                "DEBUG", "INFO", "WARN", "ERROR", "FATAL"
            };

            foreach (var rawLine in jsonLines)
            {
                using var doc = JsonDocument.Parse(rawLine);
                var root = doc.RootElement;
                root.ValueKind.Should().Be(JsonValueKind.Object);

                var rootNames = root.EnumerateObject().Select(p => p.Name).ToList();
                rootNames.Should().OnlyContain(name => allowedRootProps.Contains(name));
                rootNames.Should().Contain(new[]
                {
                    "id", "timestamp", "source", "level", "message", "traceability", "evidence_references"
                });

                root.GetProperty("id").GetString().Should().NotBeNullOrWhiteSpace();
                DateTimeOffset.TryParse(root.GetProperty("timestamp").GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _)
                    .Should().BeTrue();
                allowedLevels.Should().Contain(root.GetProperty("level").GetString());
                root.GetProperty("message").GetString().Should().NotBeNullOrWhiteSpace();

                var source = root.GetProperty("source");
                var sourceNames = source.EnumerateObject().Select(p => p.Name).ToList();
                sourceNames.Should().OnlyContain(name => allowedSourceProps.Contains(name));
                source.GetProperty("system").GetString().Should().Be("Lumen2");
                source.GetProperty("component").GetString().Should().NotBeNullOrWhiteSpace();

                var trace = root.GetProperty("traceability");
                var traceNames = trace.EnumerateObject().Select(p => p.Name).ToList();
                traceNames.Should().OnlyContain(name => allowedTraceProps.Contains(name));
                trace.GetProperty("trace_id").GetString().Should().NotBeNullOrWhiteSpace();
                trace.GetProperty("correlation_id").GetString().Should().NotBeNullOrWhiteSpace();

                var evidence = root.GetProperty("evidence_references");
                evidence.ValueKind.Should().Be(JsonValueKind.Array);
            }

            using var lastEvent = JsonDocument.Parse(jsonLines[3]);
            lastEvent.RootElement.GetProperty("level").GetString().Should().Be("WARN");
            lastEvent.RootElement.GetProperty("evidence_references").EnumerateArray().Single().GetString()
                .Should().Be("rx6600_device_0");
            lastEvent.RootElement.GetProperty("context").GetProperty("model").GetString()
                .Should().Be("ggml-base.bin");
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }
}
