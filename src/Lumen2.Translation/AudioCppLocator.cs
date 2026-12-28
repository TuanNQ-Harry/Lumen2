namespace Lumen2.Translation;

public static class AudioCppLocator
{
    private const string LegacyRoot = @"C:\Users\quoct\.gemini\PROJECTS\Github\video-dubbing\pyvideotrans";
    public static string DefaultAudioCppDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lumen", "Models", "AudioCpp");

    public static string? FindExecutable(string? configuredPath = null, IReadOnlyList<string>? extraSearchDirectories = null,
        bool includeDefaultDirectories = true) =>
        Find(configuredPath, extraSearchDirectories, includeDefaultDirectories, true, ["audiocpp_cli.exe"]);

    public static string? FindSeparationModel(string? configuredPath = null, IReadOnlyList<string>? extraSearchDirectories = null,
        bool includeDefaultDirectories = true) =>
        Find(configuredPath, extraSearchDirectories, includeDefaultDirectories, false,
            ["mel-band-roformer-q8_0.gguf", "bs-roformer-ep368-q8_0.gguf"]);

    public static string? FindDiarizationModel(string? configuredPath = null, IReadOnlyList<string>? extraSearchDirectories = null,
        bool includeDefaultDirectories = true) =>
        Find(configuredPath, extraSearchDirectories, includeDefaultDirectories, false, ["nemotron-3-diarization-q8_0.gguf"]);

    private static string? Find(string? configuredPath, IReadOnlyList<string>? extra, bool defaults, bool executable, string[] names)
    {
        foreach (string dir in Directories())
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            foreach (string name in names)
            {
                string candidate = Path.Combine(dir, name);
                if (File.Exists(candidate)) return Path.GetFullPath(candidate);
            }
        }
        return null;

        IEnumerable<string> Directories()
        {
            if (Directory.Exists(configuredPath)) yield return configuredPath;
            else if (File.Exists(configuredPath)) yield return Path.GetDirectoryName(Path.GetFullPath(configuredPath))!;
            foreach (string dir in extra ?? []) yield return dir;
            if (!defaults) yield break;
            yield return DefaultAudioCppDirectory;
            yield return Path.Combine(LegacyRoot, "audio_cpp");
            yield return Path.Combine(LegacyRoot, "models");
            yield return @"H:\Models";
            yield return AppContext.BaseDirectory;
            if (executable)
                foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
                    yield return dir.Trim().Trim('"');
        }
    }
}
