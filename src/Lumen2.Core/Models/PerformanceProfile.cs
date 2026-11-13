namespace Lumen2.Core.Models;

/// <summary>
/// Defines the playback performance/quality tier for mpv rendering.
/// </summary>
public enum PerformanceProfile
{
    /// <summary>
    /// Smooth playback with minimal GPU load: D3D11VA hardware decoding and basic scaling.
    /// </summary>
    Balanced = 0,

    /// <summary>
    /// High-quality scaling filters, debanding, and optimized caching.
    /// </summary>
    HighQuality = 1,

    /// <summary>
    /// Enthusiast tier: frame interpolation, display-synced rendering, and highest-quality scaling.
    /// </summary>
    Maximum = 2
}
