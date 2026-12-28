using System.Text.Json;
using System.Text.Json.Serialization;
using Lumen2.Core.Models;

namespace Lumen2.Services;

/// <summary>
/// Thread-safe, atomic JSON configuration manager holding a single authoritative in-memory <see cref="AppConfig"/>.
/// Stored at <c>%LOCALAPPDATA%\Lumen2\config.json</c> by default.
/// </summary>
public sealed class ConfigService
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _syncRoot = new();
    private AppConfig _current;

    /// <summary>
    /// Initializes a new <see cref="ConfigService"/> loading from <paramref name="configPath"/> or the default path.
    /// </summary>
    public ConfigService(string? configPath = null)
    {
        ConfigPath = string.IsNullOrWhiteSpace(configPath) ? GetDefaultConfigPath() : configPath;
        _current = LoadFromDisk(ConfigPath);
    }

    /// <summary>Full path to the backing JSON configuration file.</summary>
    public string ConfigPath { get; }

    /// <summary>Raised outside the internal lock whenever configuration is updated or saved.</summary>
    public event EventHandler<AppConfig>? ConfigChanged;

    /// <summary>
    /// Returns the default configuration file path under <c>%LOCALAPPDATA%\Lumen2\config.json</c>.
    /// </summary>
    public static string GetDefaultConfigPath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "Lumen2", "config.json");
    }

    /// <summary>
    /// Returns an isolated deep clone of the current authoritative configuration.
    /// </summary>
    public AppConfig GetSnapshot()
    {
        lock (_syncRoot)
        {
            return _current.Clone();
        }
    }

    /// <summary>
    /// Applies a mutation to a copy of the authoritative configuration, saves it atomically,
    /// updates the in-memory state, and raises <see cref="ConfigChanged"/>.
    /// </summary>
    public AppConfig Update(Action<AppConfig> mutator)
    {
        ArgumentNullException.ThrowIfNull(mutator);

        AppConfig eventSnapshot;
        lock (_syncRoot)
        {
            var next = _current.Clone();
            mutator(next);
            next = NormalizeClone(next);
            SaveAtomic(ConfigPath, next);
            _current = next.Clone();
            eventSnapshot = next.Clone();
        }

        ConfigChanged?.Invoke(this, eventSnapshot);
        return eventSnapshot.Clone();
    }

    /// <summary>
    /// Persists <paramref name="config"/> atomically, updates the authoritative in-memory snapshot,
    /// and raises <see cref="ConfigChanged"/>.
    /// </summary>
    public void Save(AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        AppConfig eventSnapshot;
        lock (_syncRoot)
        {
            var normalized = NormalizeClone(config);
            SaveAtomic(ConfigPath, normalized);
            _current = normalized.Clone();
            eventSnapshot = normalized.Clone();
        }

        ConfigChanged?.Invoke(this, eventSnapshot);
    }

    /// <summary>
    /// Reloads configuration from disk into the authoritative snapshot.
    /// </summary>
    public AppConfig Reload()
    {
        lock (_syncRoot)
        {
            _current = LoadFromDisk(ConfigPath);
            return _current.Clone();
        }
    }

    private static AppConfig LoadFromDisk(string path)
    {
        if (!File.Exists(path))
        {
            return NormalizeClone(new AppConfig());
        }

        try
        {
            var json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json))
            {
                return NormalizeClone(new AppConfig());
            }

            var loaded = JsonSerializer.Deserialize<AppConfig>(json, SerializerOptions);
            return NormalizeClone(loaded ?? new AppConfig());
        }
        catch (Exception ex) when (
            ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return NormalizeClone(new AppConfig());
        }
    }

    private static AppConfig NormalizeClone(AppConfig config)
    {
        var clone = config.Clone();
        for (int i = 0; i < clone.FavoriteFolders.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(clone.FavoriteFolders[i]))
            {
                clone.FavoriteFolders[i] = null;
            }
        }

        if (string.IsNullOrWhiteSpace(clone.GpuAdapter))
        {
            clone.GpuAdapter = "Auto";
        }

        clone.StudioWindowWidth = double.IsFinite(clone.StudioWindowWidth) && clone.StudioWindowWidth >= 640
            ? clone.StudioWindowWidth
            : 980;
        clone.StudioWindowHeight = double.IsFinite(clone.StudioWindowHeight) && clone.StudioWindowHeight >= 480
            ? clone.StudioWindowHeight
            : 700;

        if (string.IsNullOrWhiteSpace(clone.TranslationModel))
        {
            clone.TranslationModel = TranslationModelOption.DefaultModelFileName;
        }

        if (!Enum.IsDefined(clone.TranslationInputMode))
        {
            clone.TranslationInputMode = TranslationInputMode.SpeechWhisper;
        }

        clone.TranslationSourceLanguage = TranslationLanguages.NormalizeSourceLanguage(clone.TranslationSourceLanguage);
        clone.TranslationTargetLanguage = TranslationLanguages.NormalizeTargetLanguage(clone.TranslationTargetLanguage);
        clone.TranslationLlmEndpoint = clone.TranslationLlmEndpoint?.Trim() ?? string.Empty;
        clone.TranslationLlmModel = clone.TranslationLlmModel?.Trim() ?? string.Empty;
        clone.TranslationLlmKey = clone.TranslationLlmKey?.Trim() ?? string.Empty;

        clone.DubbingOutputMode = clone.DubbingOutputMode is "SubtitlesOnly" or "DubbingOnly" or "DubbingAndSubtitles"
            ? clone.DubbingOutputMode : "DubbingAndSubtitles";
        clone.DubbingBackend = clone.DubbingBackend is "EdgeWs" or "VoxCpm2Local" or "VieNeuLocal" or "ChatterboxLocal" or "GeminiTts" or "OpenAiCompat"
            ? clone.DubbingBackend : "EdgeWs";
        clone.DubbingVoiceId = clone.DubbingVoiceId?.Trim() ?? string.Empty;
        clone.DubbingDuckLevelPercent = Math.Clamp(clone.DubbingDuckLevelPercent, 0, 100);
        clone.DubbingVolumePercent = Math.Clamp(clone.DubbingVolumePercent, 0, 200);
        clone.DubbingAudioProfile = clone.DubbingAudioProfile is "CinemaBroadcast" or "CleanLoud" or "Raw"
            ? clone.DubbingAudioProfile : "CinemaBroadcast";
        clone.DubbingMaxSpeed = double.IsFinite(clone.DubbingMaxSpeed) ? Math.Clamp(clone.DubbingMaxSpeed, 1.0, 2.0) : 1.35;
        clone.DubbingRefAudioPath = clone.DubbingRefAudioPath?.Trim() ?? string.Empty;
        clone.DubbingStylePrompt = clone.DubbingStylePrompt?.Trim() ?? string.Empty;
        clone.DubbingVocalSeparatorPath = clone.DubbingVocalSeparatorPath?.Trim() ?? string.Empty;
        clone.DubbingOpenAiCompatEndpoint = string.IsNullOrWhiteSpace(clone.DubbingOpenAiCompatEndpoint)
            ? "http://127.0.0.1:17493/v1" : clone.DubbingOpenAiCompatEndpoint.Trim();
        clone.DubbingOpenAiCompatModel = string.IsNullOrWhiteSpace(clone.DubbingOpenAiCompatModel)
            ? "tts-1" : clone.DubbingOpenAiCompatModel.Trim();
        clone.DubbingOpenAiCompatApiKey = clone.DubbingOpenAiCompatApiKey?.Trim() ?? string.Empty;

        if (clone.SubDubPresets is null || clone.SubDubPresets.Count == 0)
        {
            clone.SubDubPresets = SubDubPresetCatalog.CreateDefaultPresets().ToList();
        }
        else
        {
            var normalizedPresets = new List<SubDubPreset>();
            foreach (var preset in clone.SubDubPresets)
            {
                if (preset is null)
                {
                    continue;
                }

                SubDubPresetCatalog.NormalizePreset(preset);
                normalizedPresets.Add(preset);
            }

            clone.SubDubPresets = normalizedPresets;
        }

        return clone;
    }

    private static void SaveAtomic(string targetPath, AppConfig config)
    {
        var dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var fileName = Path.GetFileName(targetPath);
        var tempPath = string.IsNullOrEmpty(dir)
            ? $".{fileName}.{Guid.NewGuid():N}.tmp"
            : Path.Combine(dir, $".{fileName}.{Guid.NewGuid():N}.tmp");

        var json = JsonSerializer.Serialize(config, SerializerOptions);
        try
        {
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, targetPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Ignore cleanup failure when preserving original save exception.
            }

            throw;
        }
    }
}
