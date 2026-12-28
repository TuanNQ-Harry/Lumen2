using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Lumen2.Translation;

/// <summary>Thread-safe disk-backed LRU cache for synthesized dubbing clips.</summary>
public sealed class DubbingClipCache
{
    private readonly object gate = new();
    private readonly Dictionary<string, Entry> entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TimeSpan> _durationCache = new(StringComparer.OrdinalIgnoreCase);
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

    /// <summary>Gets the number of successful cache lookups.</summary>
    public long HitCount { get { lock (gate) return _hitCount; } }
    /// <summary>Gets the number of cache misses.</summary>
    public long MissCount { get { lock (gate) return _missCount; } }
    /// <summary>Gets the number of entries evicted due to the size cap.</summary>
    public long EvictionCount { get { lock (gate) return _evictionCount; } }
    /// <summary>Gets the current total size of tracked cache files.</summary>
    public long TotalBytes { get { lock (gate) return entries.Values.Sum(e => e.Bytes); } }
    /// <summary>Gets the current number of tracked cache entries.</summary>
    public int EntryCount { get { lock (gate) return entries.Count; } }

    public TimeSpan GetOrMeasureDuration(string path, TimeSpan fallback)
    {
        if (string.IsNullOrWhiteSpace(path)) return fallback;
        string fullPath;
        try { fullPath = Path.GetFullPath(path); } catch { return fallback; }
        lock (gate)
        {
            if (_durationCache.TryGetValue(fullPath, out TimeSpan cached)) return cached;
        }
        TimeSpan measured = AudioDurationProbe.MeasureDuration(fullPath, fallback);
        if (measured > TimeSpan.Zero)
        {
            lock (gate) _durationCache[fullPath] = measured;
        }
        return measured;
    }

    private long _hitCount;
    private long _missCount;
    private long _evictionCount;

    /// <summary>Computes a deterministic cache key.</summary>
    public static string ComputeKey(string backendName, string voiceId, string targetLanguage, string text, double baseRate, string? referenceAudioPath = null, string? videoNamespace = null)
    {
        var normalized = string.Join(' ', (text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var input = string.Join("\n", backendName ?? string.Empty, voiceId ?? string.Empty, (targetLanguage ?? string.Empty).ToLowerInvariant(), normalized, baseRate.ToString("F2", CultureInfo.InvariantCulture), referenceAudioPath ?? string.Empty);
        if (!string.IsNullOrWhiteSpace(videoNamespace)) input += "\n" + videoNamespace;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
    }

    /// <summary>Computes a stable short namespace from a media file's normalized full path.</summary>
    public static string ComputeVideoNamespace(string mediaPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaPath);
        string normalized = Path.GetFullPath(mediaPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant()[..12];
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
            if (!entries.TryGetValue(key, out var entry)) { _missCount++; path = string.Empty; return false; }
            try
            {
                if (File.Exists(entry.Path) && new FileInfo(entry.Path).Length > 0)
                { entries[key] = entry with { Sequence = ++sequence }; _hitCount++; path = entry.Path; return true; }
            }
            catch (IOException) { }
            entries.Remove(key); _missCount++; path = string.Empty; return false;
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
            _durationCache.Clear();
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
    {
        foreach (var pair in entries.ToArray())
        {
            try { if (!File.Exists(pair.Value.Path) || new FileInfo(pair.Value.Path).Length <= 0) { entries.Remove(pair.Key); _durationCache.Remove(Path.GetFullPath(pair.Value.Path)); } } catch (IOException) { }
        }
        foreach (string path in _durationCache.Keys.ToArray())
        {
            try { if (!File.Exists(path) || new FileInfo(path).Length <= 0) _durationCache.Remove(path); } catch (IOException) { }
        }
    }

    private void Evict()
    {
        ScanMissing();
        long total = entries.Values.Sum(e => e.Bytes);
        foreach (var pair in entries.OrderBy(e => e.Value.Sequence).ToArray())
        {
            if (total <= MaxBytes) break;
            if (entries.Remove(pair.Key)) { total -= pair.Value.Bytes; _evictionCount++; _durationCache.Remove(Path.GetFullPath(pair.Value.Path)); TryDelete(pair.Value.Path); }
        }
    }

    private static void TryDelete(string path) { try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
}
