using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Lumen2.Translation;

/// <summary>Thread-safe disk-backed LRU cache for synthesized dubbing clips.</summary>
public sealed class DubbingClipCache
{
    private readonly object gate = new();
    private readonly Dictionary<string, Entry> entries = new(StringComparer.OrdinalIgnoreCase);
    private long sequence;
    private sealed record Entry(string Path, long Bytes, long Sequence);

    /// <summary>Creates a cache.</summary>
    public DubbingClipCache(string? cacheDirectory = null, long maxBytes = 200L * 1024 * 1024)
    {
        CacheDirectory = string.IsNullOrWhiteSpace(cacheDirectory) ? Path.Combine(Path.GetTempPath(), "Lumen2", "dub-cache") : Path.GetFullPath(cacheDirectory);
        MaxBytes = Math.Max(0, maxBytes);
        lock (gate) { Scan(); Evict(); }
    }

    /// <summary>Gets the cache directory.</summary>
    public string CacheDirectory { get; }

    /// <summary>Gets the maximum cache size in bytes.</summary>
    public long MaxBytes { get; }

    /// <summary>Computes a deterministic cache key.</summary>
    public static string ComputeKey(string backendName, string voiceId, string targetLanguage, string text, double baseRate, string? referenceAudioPath = null)
    {
        var normalized = string.Join(' ', (text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var input = string.Join("\n", backendName ?? string.Empty, voiceId ?? string.Empty, (targetLanguage ?? string.Empty).ToLowerInvariant(), normalized, baseRate.ToString("F2", CultureInfo.InvariantCulture), referenceAudioPath ?? string.Empty);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
    }

    /// <summary>Returns the expected cache path for a key.</summary>
    public string GetCachePath(string key, string extension = ".mp3")
    {
        var safeExtension = string.IsNullOrWhiteSpace(extension) ? ".mp3" : extension.Trim();
        if (!safeExtension.StartsWith('.')) safeExtension = "." + safeExtension;
        return Path.Combine(CacheDirectory, key + safeExtension);
    }

    /// <summary>Looks up and touches a cached file.</summary>
    public bool TryGet(string key, out string path)
    {
        lock (gate)
        {
            if (!entries.TryGetValue(key, out var entry)) { path = string.Empty; return false; }
            try
            {
                if (File.Exists(entry.Path) && new FileInfo(entry.Path).Length > 0)
                { entries[key] = entry with { Sequence = ++sequence }; path = entry.Path; return true; }
            }
            catch (IOException) { }
            entries.Remove(key); path = string.Empty; return false;
        }
    }

    /// <summary>Registers a generated file and evicts old entries as needed.</summary>
    public void Register(string key, string path)
    {
        lock (gate)
        {
            try
            {
                if (!File.Exists(path)) return;
                var length = new FileInfo(path).Length;
                if (length <= 0) return;
                Directory.CreateDirectory(CacheDirectory);
                entries[key] = new Entry(Path.GetFullPath(path), length, ++sequence);
                Evict();
            }
            catch (IOException) { }
        }
    }

    /// <summary>Prunes stale and oversized entries.</summary>
    public void Prune() { lock (gate) { ScanMissing(); Evict(); } }

    /// <summary>Clears tracked entries and deletes their files when possible.</summary>
    public void Clear()
    {
        lock (gate)
        {
            foreach (var entry in entries.Values) TryDelete(entry.Path);
            entries.Clear();
        }
    }

    private void Scan()
    {
        try
        {
            if (!Directory.Exists(CacheDirectory)) return;
            foreach (var file in Directory.EnumerateFiles(CacheDirectory).OrderBy(File.GetLastWriteTimeUtc))
            {
                try { var info = new FileInfo(file); if (info.Length > 0) entries[Path.GetFileNameWithoutExtension(file)] = new Entry(file, info.Length, ++sequence); } catch (IOException) { }
            }
        }
        catch (IOException) { }
    }

    private void ScanMissing()
    { foreach (var pair in entries.ToArray()) { try { if (!File.Exists(pair.Value.Path) || new FileInfo(pair.Value.Path).Length <= 0) entries.Remove(pair.Key); } catch (IOException) { } } }

    private void Evict()
    {
        ScanMissing();
        long total = entries.Values.Sum(e => e.Bytes);
        foreach (var pair in entries.OrderBy(e => e.Value.Sequence).ToArray())
        {
            if (total <= MaxBytes) break;
            if (entries.Remove(pair.Key)) { total -= pair.Value.Bytes; TryDelete(pair.Value.Path); }
        }
    }

    private static void TryDelete(string path) { try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
}
