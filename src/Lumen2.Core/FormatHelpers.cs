using System.Globalization;

namespace Lumen2.Core;

/// <summary>
/// Shared formatting utilities used across services and ViewModels.
/// </summary>
public static class FormatHelpers
{
    /// <summary>
    /// Formats a byte count into a human-readable string (B, KB, MB, GB) using invariant culture.
    /// </summary>
    public static string FormatSize(long bytes)
    {
        if (bytes <= 0) return string.Empty;
        if (bytes < 1024) return $"{bytes.ToString(CultureInfo.InvariantCulture)} B";
        if (bytes < 1024 * 1024) return $"{(bytes / 1024.0).ToString("F1", CultureInfo.InvariantCulture)} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{(bytes / (1024.0 * 1024)).ToString("F1", CultureInfo.InvariantCulture)} MB";
        return $"{(bytes / (1024.0 * 1024 * 1024)).ToString("F2", CultureInfo.InvariantCulture)} GB";
    }
}
