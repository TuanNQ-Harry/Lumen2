using System.Globalization;
using System.IO;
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

    /// <summary>Creates a media item row ViewModel.</summary>
    public PlaylistItemViewModel(PlaylistItem item, int index, double watchProgress = 0d)
    {
        ArgumentNullException.ThrowIfNull(item);
        Item = item;
        VisibleIndex = index;
        _watchProgress = Math.Clamp(watchProgress, 0d, 1d);
        DurationText = FormatPlaylistDuration(item);
        ResolutionText = DisplayFormatHelper.FormatResolution(item.PixelWidth, item.PixelHeight);
        SizeText = Lumen2.Core.FormatHelpers.FormatSize(item.FileSize);
    }

    /// <summary>Creates a folder group header row ViewModel.</summary>
    public PlaylistItemViewModel(
        string groupFolderPath,
        int itemCount,
        bool isExpanded,
        Action<string> toggleExpandAction)
    {
        ArgumentNullException.ThrowIfNull(toggleExpandAction);
        IsGroupHeader = true;
        GroupFolderPath = groupFolderPath;
        var folderName = Path.GetFileName(groupFolderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        GroupTitle = string.IsNullOrWhiteSpace(folderName) ? groupFolderPath : folderName;
        GroupCountText = string.Create(CultureInfo.InvariantCulture, $"({itemCount})");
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

    /// <summary>Formatted item count shown on a group header.</summary>
    public string GroupCountText { get; } = string.Empty;

    /// <summary>Command toggling group expansion on header rows.</summary>
    public ICommand? ToggleExpandCommand { get; }

    /// <summary>0-based visible row index.</summary>
    public int VisibleIndex { get; }

    /// <summary>Full path to the underlying file (empty for group headers).</summary>
    public string FilePath => Item?.FilePath ?? string.Empty;

    /// <summary>File name without directory.</summary>
    public string FileName => Item?.FileName ?? string.Empty;

    /// <summary>Detected media category.</summary>
    public MediaType MediaType => Item?.Type ?? MediaType.Video;

    /// <summary>Formatted media duration.</summary>
    public string DurationText { get; private set; } = string.Empty;

    /// <summary>Formatted resolution text when known.</summary>
    public string ResolutionText { get; private set; } = string.Empty;

    /// <summary>Formatted file size when known.</summary>
    public string SizeText { get; private set; } = string.Empty;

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

        DurationText = FormatPlaylistDuration(Item);
        OnPropertyChanged(nameof(DurationText));

        ResolutionText = DisplayFormatHelper.FormatResolution(Item.PixelWidth, Item.PixelHeight);
        OnPropertyChanged(nameof(ResolutionText));

        SizeText = Lumen2.Core.FormatHelpers.FormatSize(Item.FileSize);
        OnPropertyChanged(nameof(SizeText));
    }

    private static string FormatPlaylistDuration(PlaylistItem item) =>
        !item.IsImage && item.Duration is > 0
            ? DisplayFormatHelper.FormatDuration(item.Duration)
            : string.Empty;
}
