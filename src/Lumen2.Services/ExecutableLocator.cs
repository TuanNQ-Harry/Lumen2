namespace Lumen2.Services;

/// <summary>
/// Resolves native CLI binaries (such as ffmpeg.exe and ffprobe.exe) across PATH and well-known Windows install directories.
/// </summary>
internal static class ExecutableLocator
{
    public static string? FindExecutable(string executableName)
    {
        var directCandidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, executableName),
            Path.Combine(@"C:\ffmpeg\bin", executableName),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ffmpeg", executableName)
        };

        foreach (var candidate in directCandidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return null;
        }

        foreach (var segment in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var candidate = Path.Combine(segment.Trim('"'), executableName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
            {
                // Skip malformed PATH entries safely.
            }
        }

        return null;
    }
}
