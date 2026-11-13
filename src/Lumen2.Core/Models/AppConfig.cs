namespace Lumen2.Core.Models;

/// <summary>
/// Application configuration persisted as JSON.
/// </summary>
public sealed class AppConfig
{
    /// <summary>Number of Favorite folder slots (Numpad 1-9).</summary>
    public const int FavoriteSlotCount = 9;

    // Player settings
    public int SeekSeconds { get; set; } = 5;
    public int VolumeStep { get; set; } = 5;

    // Sort/group
    public SortMode LastSortMode { get; set; } = SortMode.NameAsc;

    // GPU
    public string GpuAdapter { get; set; } = "Auto";

    // Performance profile
    public PerformanceProfile PlaybackProfile { get; set; } = PerformanceProfile.Balanced;

    // Favorites (1-9), index 0 = Favorite 1
    public string?[] FavoriteFolders { get; set; } = new string?[FavoriteSlotCount];

    // Safety
    public bool ConfirmBeforeMove { get; set; } = false;

    // Thumbnail cache
    public int ThumbnailCacheMaxMB { get; set; } = 500;

    // Subtitle style
    public int SubFontSize { get; set; } = 0; // 0 = mpv default
    public string SubFontName { get; set; } = string.Empty;
    public string SubColor { get; set; } = string.Empty; // e.g. "#FFFFFF00" (ARGB)

    // Window layout
    public double WindowLeft { get; set; } = double.NaN;
    public double WindowTop { get; set; } = double.NaN;
    public double WindowWidth { get; set; } = 1280;
    public double WindowHeight { get; set; } = 720;
    public double FolderTreeWidth { get; set; } = 200;
    public double PlaylistWidth { get; set; } = 300;

    // Live ZH -> EN translation
    public string TranslationModel { get; set; } = TranslationModelOption.DefaultModelFileName;
    public bool TranslationUseVulkan { get; set; } = true;
    public int TranslationLookaheadSeconds { get; set; } = 20;

    /// <summary>
    /// Returns a deep copy of this configuration with normalized favorite slots.
    /// </summary>
    public AppConfig Clone()
    {
        var clone = (AppConfig)MemberwiseClone();
        var favoritesCopy = new string?[FavoriteSlotCount];
        if (FavoriteFolders is { Length: > 0 })
        {
            Array.Copy(FavoriteFolders, favoritesCopy, Math.Min(FavoriteFolders.Length, FavoriteSlotCount));
        }

        clone.FavoriteFolders = favoritesCopy;
        return clone;
    }
}
