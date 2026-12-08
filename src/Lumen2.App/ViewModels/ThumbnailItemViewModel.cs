using System.Windows.Media.Imaging;
using Lumen2.App.Helpers;
using Lumen2.Core.Models;

namespace Lumen2.App.ViewModels;

/// <summary>Grid card ViewModel representing a single media item in the thumbnail browser.</summary>
public sealed class ThumbnailItemViewModel : ViewModelBase
{
    private BitmapSource? _thumbnail;
    private bool _isPlaying;
    private bool _isSelected;
    private string _durationText;
    private double _watchProgress;

    /// <summary>Creates a thumbnail card bound to a <see cref="PlaylistItem"/>.</summary>
    public ThumbnailItemViewModel(PlaylistItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        Item = item;
        _durationText = DisplayFormatHelper.FormatDuration(item.Duration);
    }

    /// <summary>Underlying core playlist model item.</summary>
    public PlaylistItem Item { get; }

    /// <summary>Full path to the media file.</summary>
    public string FilePath => Item.FilePath;

    /// <summary>Display file name.</summary>
    public string FileName => Item.FileName;

    /// <summary>Media kind (Video, Image, Audio, Document).</summary>
    public MediaType MediaType => Item.Type;

    /// <summary>True when item is a video.</summary>
    public bool IsVideo => Item.IsVideo;

    /// <summary>True when item is a document (e.g., PDF).</summary>
    public bool IsDocument => Item.IsDocument;

    /// <summary>True when the bottom-right corner badge should display duration or document label.</summary>
    public bool ShowBadge => Item.IsVideo || Item.IsDocument;

    /// <summary>Badge text rendered over video or document thumbnails.</summary>
    public string BadgeText => Item.IsDocument ? "PDF" : DurationText;

    /// <summary>Decoded card preview bitmap.</summary>
    public BitmapSource? Thumbnail
    {
        get => _thumbnail;
        set => SetField(ref _thumbnail, value);
    }

    /// <summary>True if currently active in playback.</summary>
    public bool IsPlaying
    {
        get => _isPlaying;
        set => SetField(ref _isPlaying, value);
    }

    /// <summary>True if selected in the thumbnail grid.</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set => SetField(ref _isSelected, value);
    }

    /// <summary>Formatted duration badge text.</summary>
    public string DurationText
    {
        get => _durationText;
        private set => SetField(ref _durationText, value);
    }

    /// <summary>Normalized playback progress (0.0 to 1.0).</summary>
    public double WatchProgress
    {
        get => _watchProgress;
        set => SetField(ref _watchProgress, Math.Clamp(value, 0d, 1d));
    }

    /// <summary>Refreshes derived display strings from the underlying <see cref="PlaylistItem"/>.</summary>
    public void RefreshMetadata()
    {
        DurationText = DisplayFormatHelper.FormatDuration(Item.Duration);
        OnPropertyChanged(nameof(BadgeText));
    }
}
