using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Lumen2.Core.Models;

namespace Lumen2.Services;

/// <summary>
/// Thread-safe bounded diagnostic log for the Sub &amp; Dub Studio pipeline.
/// Snapshots are returned in chronological order, oldest entry first.
/// </summary>
public sealed class PipelineEventLog
{
    private const string RedactedText = "[REDACTED]";

    private static readonly Regex BearerTokenPattern = new(
        @"\bBearer\s+\S+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex GoogleApiKeyPattern = new(
        @"\bx-goog-api-key\s*(?:[:=]\s*|\s+)\S+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex GoogleTokenPattern = new(
        @"AIza[A-Za-z0-9_-]{12,}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex AccessTokenPattern = new(
        @"AQ\.[A-Za-z0-9_.-]{12,}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex OpenAiTokenPattern = new(
        @"sk-[A-Za-z0-9_-]{12,}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly object _syncRoot = new();
    private readonly Queue<PipelineLogEntry> _entries = new();
    private readonly int _maxEntries;

    public PipelineEventLog(int maxEntries = 300, Func<IEnumerable<string>>? secretProvider = null)
    {
        if (maxEntries <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntries), maxEntries, "The log capacity must be positive.");
        }

        _maxEntries = maxEntries;
        SecretProvider = secretProvider;
    }

    /// <summary>Maximum number of entries retained by this log.</summary>
    public int MaxEntries => _maxEntries;

    /// <summary>Optional provider for configured secrets that should be redacted from messages.</summary>
    public Func<IEnumerable<string>>? SecretProvider { get; set; }

    /// <summary>Raised after an entry is added or the log is cleared, outside the internal lock.</summary>
    public event Action? Changed;

    /// <summary>Adds a redacted diagnostic entry and evicts the oldest entry when the cap is reached.</summary>
    public void Add(string stage, string severity, string message)
    {
        var knownSecrets = GetKnownSecrets();
        var entry = new PipelineLogEntry(
            DateTimeOffset.UtcNow,
            Redact(stage ?? string.Empty, knownSecrets),
            Redact(severity ?? string.Empty, knownSecrets),
            Redact(message, knownSecrets));

        lock (_syncRoot)
        {
            _entries.Enqueue(entry);
            while (_entries.Count > _maxEntries)
            {
                _entries.Dequeue();
            }
        }

        Changed?.Invoke();
    }

    /// <summary>
    /// Redacts configured secret fragments and common bearer/API token forms.
    /// Blank and shorter-than-four configured fragments are ignored to avoid changing ordinary text.
    /// </summary>
    public static string Redact(string? message, IEnumerable<string>? knownSecrets = null)
    {
        if (string.IsNullOrEmpty(message))
        {
            return message ?? string.Empty;
        }

        string redacted = message;
        if (knownSecrets is not null)
        {
            IEnumerable<string> secrets = knownSecrets
                .Where(secret => !string.IsNullOrWhiteSpace(secret))
                .Select(secret => secret.Trim())
                .Where(secret => secret.Length >= 4)
                .Distinct(StringComparer.Ordinal)
                .OrderByDescending(secret => secret.Length);

            foreach (string secret in secrets)
            {
                redacted = redacted.Replace(secret, RedactedText, StringComparison.Ordinal);
            }
        }

        redacted = BearerTokenPattern.Replace(redacted, "Bearer " + RedactedText);
        redacted = GoogleApiKeyPattern.Replace(redacted, RedactedText);
        redacted = GoogleTokenPattern.Replace(redacted, RedactedText);
        redacted = AccessTokenPattern.Replace(redacted, RedactedText);
        redacted = OpenAiTokenPattern.Replace(redacted, RedactedText);
        return redacted;
    }

    /// <summary>Returns a chronological oldest-to-newest copy of the retained entries.</summary>
    public IReadOnlyList<PipelineLogEntry> GetSnapshot()
    {
        lock (_syncRoot)
        {
            return _entries.ToArray();
        }
    }

    /// <summary>Removes all retained entries and raises <see cref="Changed"/> outside the lock.</summary>
    public void Clear()
    {
        lock (_syncRoot)
        {
            _entries.Clear();
        }

        Changed?.Invoke();
    }

    /// <summary>Formats the chronological snapshot as timestamped, copy-ready diagnostic lines.</summary>
    public string FormatAsText()
    {
        var snapshot = GetSnapshot();
        if (snapshot.Count == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        foreach (var entry in snapshot)
        {
            builder.Append(entry.TimestampUtc.ToString("O", CultureInfo.InvariantCulture));
            builder.Append(" [");
            builder.Append(entry.Stage);
            builder.Append("] ");
            builder.Append(entry.Severity);
            builder.Append(": ");
            builder.AppendLine(entry.Message);
        }

        return builder.ToString();
    }

    private IEnumerable<string> GetKnownSecrets()
    {
        var provider = SecretProvider;
        if (provider is null)
        {
            return Array.Empty<string>();
        }

        try
        {
            return provider()?.Where(secret => !string.IsNullOrWhiteSpace(secret)).ToArray()
                ?? Array.Empty<string>();
        }
        catch
        {
            // Logging should remain available even if a credentials provider is unavailable.
            return Array.Empty<string>();
        }
    }
}
