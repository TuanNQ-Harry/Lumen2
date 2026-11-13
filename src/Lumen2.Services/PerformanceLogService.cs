using System.Collections.Frozen;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lumen2.Services;

/// <summary>
/// Source metadata block matching <c>contracts/structured-log-event.schema.json</c>.
/// </summary>
public sealed record StructuredLogSource(
    [property: JsonPropertyName("system")] string System,
    [property: JsonPropertyName("component")] string Component,
    [property: JsonPropertyName("version"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Version = null,
    [property: JsonPropertyName("environment"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Environment = null);

/// <summary>
/// Traceability block matching <c>contracts/structured-log-event.schema.json</c>.
/// </summary>
public sealed record StructuredLogTraceability(
    [property: JsonPropertyName("trace_id")] string TraceId,
    [property: JsonPropertyName("correlation_id")] string CorrelationId,
    [property: JsonPropertyName("span_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SpanId = null,
    [property: JsonPropertyName("parent_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ParentId = null);

/// <summary>
/// Structured log event conforming strictly to <c>contracts/structured-log-event.schema.json</c>.
/// </summary>
public sealed record StructuredLogEvent(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("timestamp")] string Timestamp,
    [property: JsonPropertyName("source")] StructuredLogSource Source,
    [property: JsonPropertyName("level")] string Level,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("traceability")] StructuredLogTraceability Traceability,
    [property: JsonPropertyName("evidence_references")] IReadOnlyList<string> EvidenceReferences,
    [property: JsonPropertyName("context"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, object?>? Context = null);

/// <summary>
/// Thread-safe performance logger writing fast human-readable lines to <c>%LOCALAPPDATA%\Lumen2\logs\performance.log</c>
/// and optional schema-compliant JSONL events.
/// </summary>
public sealed class PerformanceLogService : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonLineOptions = new()
    {
        WriteIndented = false
    };

    private static readonly FrozenSet<string> AllowedLevels = new[]
    {
        "DEBUG", "INFO", "WARN", "ERROR", "FATAL"
    }.ToFrozenSet(StringComparer.Ordinal);

    private readonly object _lock = new();
    private readonly string _logPath;
    private readonly string? _structuredLogPath;
    private readonly string _sessionTraceId = Guid.NewGuid().ToString("N");
    private bool _logDirectoryCreated;
    private bool _structuredDirectoryCreated;
    private bool _disposed;

    /// <summary>
    /// Initializes a new <see cref="PerformanceLogService"/> writing to <paramref name="logPath"/>
    /// and optionally emitting schema-compliant JSONL lines to <paramref name="structuredLogPath"/>.
    /// </summary>
    public PerformanceLogService(string? logPath = null, string? structuredLogPath = null)
    {
        _logPath = string.IsNullOrWhiteSpace(logPath) ? GetDefaultLogPath() : logPath;
        _structuredLogPath = string.IsNullOrWhiteSpace(structuredLogPath) ? null : structuredLogPath;
    }

    /// <summary>Full path to the text performance log file.</summary>
    public string LogPath => _logPath;

    /// <summary>Optional path to the JSONL structured log file.</summary>
    public string? StructuredLogPath => _structuredLogPath;

    /// <summary>
    /// Returns the default log file path under <c>%LOCALAPPDATA%\Lumen2\logs\performance.log</c>.
    /// </summary>
    public static string GetDefaultLogPath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "Lumen2", "logs", "performance.log");
    }

    /// <summary>Records an instantaneous performance marker.</summary>
    public void Mark(string area, string message)
    {
        Write(area, message, elapsed: null, level: "INFO", evidenceReferences: null, extraContext: null);
    }

    /// <summary>Records a structured event (and text entry) at the specified level.</summary>
    public void LogEvent(
        string level,
        string component,
        string message,
        IReadOnlyList<string>? evidenceReferences = null,
        IReadOnlyDictionary<string, object?>? context = null)
    {
        Write(component, message, elapsed: null, level: level, evidenceReferences: evidenceReferences, extraContext: context);
    }

    /// <summary>Starts a scoped operation timer that logs elapsed duration on disposal.</summary>
    public IDisposable Measure(string area, string operation)
    {
        return new Measurement(this, area, operation);
    }

    /// <summary>Measures an asynchronous operation returning <typeparamref name="T"/>.</summary>
    public async Task<T> MeasureAsync<T>(string area, string operation, Func<Task<T>> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var sw = Stopwatch.StartNew();
        try
        {
            return await action().ConfigureAwait(false);
        }
        finally
        {
            sw.Stop();
            Write(area, operation, sw.Elapsed, level: "INFO", evidenceReferences: null, extraContext: null);
        }
    }

    /// <summary>Measures an asynchronous operation.</summary>
    public async Task MeasureAsync(string area, string operation, Func<Task> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var sw = Stopwatch.StartNew();
        try
        {
            await action().ConfigureAwait(false);
        }
        finally
        {
            sw.Stop();
            Write(area, operation, sw.Elapsed, level: "INFO", evidenceReferences: null, extraContext: null);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
        }
    }

    private void Write(
        string area,
        string operation,
        TimeSpan? elapsed,
        string level,
        IReadOnlyList<string>? evidenceReferences,
        IReadOnlyDictionary<string, object?>? extraContext)
    {
        try
        {
            var now = DateTimeOffset.UtcNow;
            string safeComponent = string.IsNullOrWhiteSpace(area) ? "general" : area;
            string safeMessage = string.IsNullOrWhiteSpace(operation) ? "(event)" : operation;
            string normalizedLevel = NormalizeLevel(level);
            double memoryMb = GC.GetTotalMemory(forceFullCollection: false) / (1024.0 * 1024.0);

            string elapsedText = elapsed.HasValue
                ? string.Create(CultureInfo.InvariantCulture, $" elapsed_ms={elapsed.Value.TotalMilliseconds:F1}")
                : string.Empty;

            string textLine = string.Create(
                CultureInfo.InvariantCulture,
                $"{now:O} area={safeComponent} op=\"{safeMessage}\"{elapsedText} managed_mb={memoryMb:F1}{Environment.NewLine}");

            string? jsonLine = null;
            if (_structuredLogPath is not null)
            {
                var context = BuildContext(elapsed, memoryMb, extraContext);
                var evt = new StructuredLogEvent(
                    Id: Guid.NewGuid().ToString("N"),
                    Timestamp: now.ToString("O", CultureInfo.InvariantCulture),
                    Source: new StructuredLogSource("Lumen2", safeComponent),
                    Level: normalizedLevel,
                    Message: safeMessage,
                    Traceability: new StructuredLogTraceability(_sessionTraceId, Guid.NewGuid().ToString("N")),
                    EvidenceReferences: evidenceReferences ?? Array.Empty<string>(),
                    Context: context);

                jsonLine = JsonSerializer.Serialize(evt, JsonLineOptions) + Environment.NewLine;
            }

            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                EnsureDirectory(_logPath, ref _logDirectoryCreated);
                File.AppendAllText(_logPath, textLine, Utf8NoBom);

                if (_structuredLogPath is not null && jsonLine is not null)
                {
                    EnsureDirectory(_structuredLogPath, ref _structuredDirectoryCreated);
                    File.AppendAllText(_structuredLogPath, jsonLine, Utf8NoBom);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Performance logging must never interfere with playback or UI responsiveness.
        }
    }

    private static void EnsureDirectory(string filePath, ref bool createdFlag)
    {
        if (createdFlag)
        {
            return;
        }

        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        createdFlag = true;
    }

    private static Dictionary<string, object?> BuildContext(
        TimeSpan? elapsed,
        double memoryMb,
        IReadOnlyDictionary<string, object?>? extraContext)
    {
        var context = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["managed_mb"] = Math.Round(memoryMb, 2)
        };

        if (elapsed.HasValue)
        {
            context["elapsed_ms"] = Math.Round(elapsed.Value.TotalMilliseconds, 2);
        }

        if (extraContext is not null)
        {
            foreach (var kvp in extraContext)
            {
                context[kvp.Key] = kvp.Value;
            }
        }

        return context;
    }

    private static string NormalizeLevel(string? level)
    {
        if (string.IsNullOrWhiteSpace(level))
        {
            return "INFO";
        }

        string upper = level.Trim().ToUpperInvariant();
        return AllowedLevels.Contains(upper) ? upper : "INFO";
    }

    private sealed class Measurement : IDisposable
    {
        private readonly PerformanceLogService _owner;
        private readonly string _area;
        private readonly string _operation;
        private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
        private bool _disposed;

        public Measurement(PerformanceLogService owner, string area, string operation)
        {
            _owner = owner;
            _area = area;
            _operation = operation;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _stopwatch.Stop();
            _owner.Write(_area, _operation, _stopwatch.Elapsed, level: "INFO", evidenceReferences: null, extraContext: null);
        }
    }
}
