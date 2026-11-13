using System.Globalization;
using System.IO;
using Lumen2.Core.Models;

namespace Lumen2.App.Helpers;

/// <summary>Shared UI formatting and item-creation helpers avoiding duplication across ViewModels and Views.</summary>
public static class DisplayFormatHelper
{
    /// <summary>Formats nullable seconds into "HH:MM:SS" or "MM:SS".</summary>
    public static string FormatDuration(double? seconds)
    {
        if (seconds is not { } val || double.IsNaN(val) || double.IsInfinity(val) || val <= 0)
        {
            return "00:00";
        }

        var ts = TimeSpan.FromSeconds(val);
        return ts.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}")
            : string.Create(CultureInfo.InvariantCulture, $"{ts.Minutes:D2}:{ts.Seconds:D2}");
    }

    /// <summary>Formats resolution pixels as "W x H" or returns empty/fallback when unknown.</summary>
    public static string FormatResolution(int? width, int? height, string fallback = "") =>
        width is > 0 && height is > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{width.Value} x {height.Value}")
            : fallback;

    /// <summary>Constructs a <see cref="PlaylistItem"/> from an existing file path safely.</summary>
    public static PlaylistItem CreatePlaylistItem(string filePath)
    {
        var fi = new FileInfo(filePath);
        return new PlaylistItem(filePath, fi.Exists ? fi.Length : 0);
    }
}
