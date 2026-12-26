using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Input;
using Lumen2.App.Helpers;
using Lumen2.Core.Models;

namespace Lumen2.App.ViewModels;

/// <summary>Row ViewModel in the playlist panel representing either a media item or a folder group header.</summary>
public sealed class PlaylistItemViewModel : ViewModelBase
{
    private bool _isPlaying;
    private bool _isSelected;
    private bool _isExpanded;
    private double _watchProgress;
    private string? _durationText;
    private string? _resolutionText;
    private string? _sizeText;

    /// <summary>Creates a media item row ViewModel.</summary>
    public PlaylistItemViewModel(PlaylistItem item, int index, double watchProgress = 0d, int groupDepth = 0)
    {
        ArgumentNullException.ThrowIfNull(item);
        Item = item;
        VisibleIndex = index;
        GroupDepth = Math.Max(0, groupDepth);
        _watchProgress = Math.Clamp(watchProgress, 0d, 1d);
    }

    /// <summary>Creates a folder group header row ViewModel.</summary>
    public PlaylistItemViewModel(
        string groupFolderPath,
        int itemCount,
        bool isExpanded,
        Action<string> toggleExpandAction,
        int groupDepth = 0,
        string? displayTitleOverride = null,
        long totalSizeBytes = 0,
        int directFileCount = 0,
        int subfolderCount = 0,
        double totalDurationSeconds = 0d)
    {
        ArgumentNullException.ThrowIfNull(toggleExpandAction);
        IsGroupHeader = true;
        GroupFolderPath = groupFolderPath;
        GroupDepth = Math.Max(0, groupDepth);
        GroupTotalSizeBytes = Math.Max(0L, totalSizeBytes);
        GroupDirectFileCount = Math.Max(0, directFileCount);
        GroupSubfolderCount = Math.Max(0, subfolderCount);
        GroupTotalDurationSeconds = double.IsFinite(totalDurationSeconds) && totalDurationSeconds > 0
            ? totalDurationSeconds
            : 0d;
        var folderName = Path.GetFileName(groupFolderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        GroupTitle = !string.IsNullOrWhiteSpace(displayTitleOverride)
            ? displayTitleOverride
            : (string.IsNullOrWhiteSpace(folderName) ? groupFolderPath : folderName);
        GroupSizeText = Lumen2.Core.FormatHelpers.FormatSize(GroupTotalSizeBytes);
        GroupCountText = string.IsNullOrEmpty(GroupSizeText)
            ? string.Create(CultureInfo.InvariantCulture, $"({itemCount})")
            : string.Create(CultureInfo.InvariantCulture, $"({itemCount}) \u2022 {GroupSizeText}");
        var durationText = GroupTotalDurationSeconds > 0
            ? $" \u2022 {DisplayFormatHelper.FormatDuration(GroupTotalDurationSeconds)}"
            : string.Empty;
        GroupSummaryTooltip = string.Create(
            CultureInfo.InvariantCulture,
            $"{groupFolderPath}\n{itemCount} recursive items \u2022 {GroupDirectFileCount} direct files \u2022 {GroupSubfolderCount} subfolders\n{GroupSizeText}{durationText}");
        _isExpanded = isExpanded;
        ToggleExpandCommand = new RelayCommand(() => toggleExpandAction(GroupFolderPath));
    }

    /// <summary>Underlying media item, or null for group headers.</summary>
    public PlaylistItem? Item { get; }

    /// <summary>True when this row is a collapsible folder group header.</summary>
    public bool IsGroupHeader { get; }

    /// <summary>Full folder path represented by a group header.</summary>
    public string GroupFolderPath { get; } = string.Empty;

    /// <summary>Short folder name shown on a group header.</summary>
    public string GroupTitle { get; } = string.Empty;

    /// <summary>Formatted item count and total size shown on a group header.</summary>
    public string GroupCountText { get; } = string.Empty;

    /// <summary>Combined byte size across all items belonging to a group header.</summary>
    public long GroupTotalSizeBytes { get; }

    /// <summary>Number of files directly in this folder.</summary>
    public int GroupDirectFileCount { get; }

    /// <summary>Number of immediate child folders.</summary>
    public int GroupSubfolderCount { get; }

    /// <summary>Recursive duration in seconds when known.</summary>
    public double GroupTotalDurationSeconds { get; }

    /// <summary>Formatted total size shown on a group header when non-zero.</summary>
    public string GroupSizeText { get; } = string.Empty;

    /// <summary>Detailed tooltip showing folder path, item count, and total size.</summary>
    public string GroupSummaryTooltip { get; } = string.Empty;

    /// <summary>Command toggling group expansion on header rows.</summary>
    public ICommand? ToggleExpandCommand { get; }

    /// <summary>Nesting level for grouped rows (<c>0</c> = flat / parent header, <c>1</c> = subfolder, <c>2</c> = nested file).</summary>
    public int GroupDepth { get; }

    /// <summary>Left-indentation margin reflecting <see cref="GroupDepth"/> in the playlist view.</summary>
    public Thickness RowIndentMargin => new(GroupDepth * 14, 0, 0, 0);

    /// <summary>0-based visible row index.</summary>
    public int VisibleIndex { get; }

    /// <summary>Full path to the underlying file (empty for group headers).</summary>
    public string FilePath => Item?.FilePath ?? string.Empty;

    /// <summary>File name without directory.</summary>
    public string FileName => Item?.FileName ?? string.Empty;

    /// <summary>Detected media category.</summary>
    public MediaType MediaType => Item?.Type ?? MediaType.Video;

    /// <summary>Formatted media duration.</summary>
    public string DurationText => _durationText ??= Item is null ? string.Empty : FormatPlaylistDuration(Item);

    /// <summary>Formatted resolution text when known.</summary>
    public string ResolutionText => _resolutionText ??= Item is null ? string.Empty : DisplayFormatHelper.FormatResolution(Item.PixelWidth, Item.PixelHeight);

    /// <summary>Formatted file size when known.</summary>
    public string SizeText => _sizeText ??= Item is null ? string.Empty : Lumen2.Core.FormatHelpers.FormatSize(Item.FileSize);

    /// <summary>True when this item is currently active in the player.</summary>
    public bool IsPlaying
    {
        get => _isPlaying;
        set => SetField(ref _isPlaying, value);
    }

    /// <summary>True when this row is selected in the playlist.</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set => SetField(ref _isSelected, value);
    }

    /// <summary>Expansion state for group headers.</summary>
    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetField(ref _isExpanded, value);
    }

    /// <summary>Normalized playback progress (0.0 to 1.0).</summary>
    public double WatchProgress
    {
        get => _watchProgress;
        set => SetField(ref _watchProgress, Math.Clamp(value, 0d, 1d));
    }

    /// <summary>Refreshes formatted metadata strings from <see cref="Item"/>.</summary>
    public void RefreshMetadata()
    {
        if (Item is null)
        {
            return;
        }

        _durationText = FormatPlaylistDuration(Item);
        OnPropertyChanged(nameof(DurationText));

        _resolutionText = DisplayFormatHelper.FormatResolution(Item.PixelWidth, Item.PixelHeight);
        OnPropertyChanged(nameof(ResolutionText));

        _sizeText = Lumen2.Core.FormatHelpers.FormatSize(Item.FileSize);
        OnPropertyChanged(nameof(SizeText));
    }

    private static string FormatPlaylistDuration(PlaylistItem item) =>
        !item.IsImage && !item.IsDocument && item.Duration is > 0
            ? DisplayFormatHelper.FormatDuration(item.Duration)
            : string.Empty;
}
