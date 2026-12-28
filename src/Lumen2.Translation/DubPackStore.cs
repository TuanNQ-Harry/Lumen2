using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lumen2.Core.Models;

namespace Lumen2.Translation;

public sealed class DubPackStore
{
    public const int CurrentSchemaVersion = 3;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public DubPackStore(string? rootDirectory = null)
    {
        RootDirectory = Path.GetFullPath(string.IsNullOrWhiteSpace(rootDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lumen2", "dub-packs")
            : rootDirectory);
    }

    public string RootDirectory { get; }

    public static string ComputeMediaFingerprint(string mediaPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaPath);
        string fullPath = Path.GetFullPath(mediaPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string input = fullPath;
        try
        {
            var info = new FileInfo(fullPath);
            if (info.Exists) input = string.Join("\n", fullPath, info.Length, info.LastWriteTimeUtc.Ticks);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return ShortHash(input, 16);
    }

    public string GetPackDirectory(string mediaPath, string targetLanguage, string backendName, string? voiceId)
    {
        string variant = ShortHash(string.Join("\n", targetLanguage ?? string.Empty, backendName ?? string.Empty, voiceId ?? string.Empty), 16);
        return Path.Combine(RootDirectory, $"{ComputeMediaFingerprint(mediaPath)}-{variant}");
    }

    public void SaveManifestAtomic(string packDir, DubPackManifest manifest)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packDir);
        ArgumentNullException.ThrowIfNull(manifest);
        Directory.CreateDirectory(packDir);
        string target = Path.Combine(packDir, "manifest.json");
        string temporary = target + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(manifest, JsonOptions), new UTF8Encoding(false));
        File.Move(temporary, target, overwrite: true);
    }

    public bool TryLoadManifest(string packDir, out DubPackManifest? manifest)
    {
        manifest = null;
        try
        {
            string path = Path.Combine(packDir, "manifest.json");
            if (!File.Exists(path)) return false;
            manifest = JsonSerializer.Deserialize<DubPackManifest>(File.ReadAllText(path));
            return manifest is { SchemaVersion: 2 or CurrentSchemaVersion, Cues: not null };
        }
        catch (JsonException) { return false; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public (string? VocalsPath, string? InstrumentalPath) ResolveStemPaths(string packDir, DubPackManifest manifest)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packDir);
        ArgumentNullException.ThrowIfNull(manifest);
        static string? Resolve(string dir, string? relative)
        {
            if (string.IsNullOrWhiteSpace(relative)) return null;
            try
            {
                string path = Path.GetFullPath(Path.Combine(dir, relative));
                return File.Exists(path) && new FileInfo(path).Length > 0 ? path : null;
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }
        return (Resolve(packDir, manifest.VocalsRelativePath), Resolve(packDir, manifest.InstrumentalRelativePath));
    }

    public (IReadOnlyList<TranslatedCue> Cues, IReadOnlyDictionary<string, (string AudioPath, TimeSpan Duration)> ReadyClips)
        LoadReadyClips(string packDir, DubPackManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var cues = new List<TranslatedCue>(manifest.Cues.Count);
        var ready = new Dictionary<string, (string AudioPath, TimeSpan Duration)>(StringComparer.Ordinal);
        foreach (DubPackCueEntry entry in manifest.Cues)
        {
            var cue = new TranslatedCue(TimeSpan.FromSeconds(entry.StartSeconds), TimeSpan.FromSeconds(entry.EndSeconds), entry.TranslatedText, entry.SourceText, entry.SpeakerId);
            cues.Add(cue);
            if (string.IsNullOrWhiteSpace(entry.ClipRelativePath)) continue;
            string clip = Path.GetFullPath(Path.Combine(packDir, entry.ClipRelativePath));
            try
            {
                if (File.Exists(clip) && new FileInfo(clip).Length > 0)
                    ready[LiveDubbingCoordinator.ComputeCueKey(cue, manifest.TargetLanguage)] = (clip, TimeSpan.FromSeconds(Math.Max(0, entry.ClipDurationSeconds)));
            }
            catch (IOException) { }
        }
        return (cues, ready);
    }

    private static string ShortHash(string input, int length) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant()[..length];
}
