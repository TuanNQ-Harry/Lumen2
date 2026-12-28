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
    public SortMode? LastGroupSortMode { get; set; } = null;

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
    public bool SubPositionTop { get; set; } = false;
    public bool SubBackgroundBox { get; set; } = false;
    public int SubMarginVertical { get; set; } = 0;
    public int SubVerticalPositionPercent { get; set; } = 0;

    // Window layout
    public double WindowLeft { get; set; } = double.NaN;
    public double WindowTop { get; set; } = double.NaN;
    public double WindowWidth { get; set; } = 1280;
    public double WindowHeight { get; set; } = 720;
    public double FolderTreeWidth { get; set; } = 200;
    public double PlaylistWidth { get; set; } = 300;

    // Sub & Dub Studio window layout
    public double StudioWindowLeft { get; set; } = double.NaN;
    public double StudioWindowTop { get; set; } = double.NaN;
    public double StudioWindowWidth { get; set; } = 980;
    public double StudioWindowHeight { get; set; } = 700;

    // Playlist state persistence
    public bool PlaylistShuffle { get; set; } = false;
    public int PlaylistRepeatMode { get; set; } = 1; // 0 = None, 1 = All, 2 = One
    public bool PlaylistGroupByFolder { get; set; } = false;
    public bool PlaylistGroupByParentFolder { get; set; } = false;
    public List<string> RecentPlaylists { get; set; } = [];

    // Live audio processing
    public bool DialogueNormalize { get; set; } = false;

    // Live translation (multi-language + ZH/JA/KO -> EN/VI/... + Speech/OCR)
    public TranslationInputMode TranslationInputMode { get; set; } = TranslationInputMode.SpeechWhisper;
    public string TranslationSourceLanguage { get; set; } = TranslationLanguages.DefaultSourceCode;
    public string TranslationTargetLanguage { get; set; } = TranslationLanguages.DefaultTargetCode;
    public SecondaryTranslationBackend TranslationSecondaryBackend { get; set; } = SecondaryTranslationBackend.Auto;
    public TranslationPivotMode TranslationPivotMode { get; set; } = TranslationPivotMode.SmartNativeFirst;
    public string TranslationLlmEndpoint { get; set; } = string.Empty;
    public string TranslationLlmModel { get; set; } = string.Empty;
    public string TranslationLlmKey { get; set; } = string.Empty;
    public string TranslationModel { get; set; } = TranslationModelOption.DefaultModelFileName;
    public bool TranslationUseVulkan { get; set; } = true;
    public int TranslationLookaheadSeconds { get; set; } = 20;
    public bool TranslationKeepEnabledAcrossVideos { get; set; } = true;
    public bool TranslationSpeechFilter { get; set; } = true;
    public bool TranslationEnhancedAudio { get; set; } = false;
    public int TranslationTimingOffsetMs { get; set; } = 0;
    public string TranslationGlossaryPrompt { get; set; } = string.Empty;
    public bool TranslationShowBilingualOverlay { get; set; } = false;

    // Live dubbing (kept as primitives so Core does not reference Translation)
    public bool DubbingEnabled { get; set; } = false;
    public string DubbingOutputMode { get; set; } = "DubbingAndSubtitles";
    public string DubbingBackend { get; set; } = "EdgeWs";
    public string DubbingVoiceId { get; set; } = string.Empty;
    public int DubbingDuckLevelPercent { get; set; } = 15;
    public int DubbingVolumePercent { get; set; } = 100;
    public string DubbingAudioProfile { get; set; } = "CinemaBroadcast";
    public double DubbingMaxSpeed { get; set; } = 1.35;
    public string DubbingRefAudioPath { get; set; } = string.Empty;
    public string DubbingStylePrompt { get; set; } = string.Empty;
    public bool DubbingPreprocessCinemaRewrite { get; set; } = true;
    public bool DubbingAutoExtractGlossary { get; set; } = true;
    public bool DubbingEnableVocalSeparation { get; set; } = true;
    public string DubbingVocalSeparatorPath { get; set; } = string.Empty;
    public bool DubbingUseSeparatedBgmInPlayer { get; set; } = true;
    public bool DubbingEnableSpeakerDiarization { get; set; } = true;
    public bool DubbingEnablePerSpeakerCloning { get; set; } = false;
    public string DubbingOpenAiCompatEndpoint { get; set; } = "http://127.0.0.1:17493/v1";
    public string DubbingOpenAiCompatModel { get; set; } = "tts-1";
    public string DubbingOpenAiCompatApiKey { get; set; } = string.Empty;

    // Editable Sub & Dub Studio presets
    public List<SubDubPreset> SubDubPresets { get; set; } = [];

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
        clone.RecentPlaylists = RecentPlaylists is { Count: > 0 } ? [.. RecentPlaylists] : [];
        clone.SubDubPresets = [];
        if (SubDubPresets is not null)
        {
            foreach (var preset in SubDubPresets)
            {
                clone.SubDubPresets.Add(preset?.Clone()!);
            }
        }

        return clone;
    }
}
