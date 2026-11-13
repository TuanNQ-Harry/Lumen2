using System.Windows.Media.Imaging;

namespace Lumen2.App.ViewModels;

/// <summary>Represents one image entry in the PhotoViewer bottom filmstrip.</summary>
public sealed class PhotoStripItem : ViewModelBase
{
    private BitmapSource? _thumbnail;
    private bool _isCurrent;

    /// <summary>Full path to the image file.</summary>
    public string FilePath { get; init; } = string.Empty;

    /// <summary>Display file name.</summary>
    public string FileName { get; init; } = string.Empty;

    /// <summary>Decoded thumbnail image.</summary>
    public BitmapSource? Thumbnail
    {
        get => _thumbnail;
        set => SetField(ref _thumbnail, value);
    }

    /// <summary>True when this image is the currently viewed photo.</summary>
    public bool IsCurrent
    {
        get => _isCurrent;
        set => SetField(ref _isCurrent, value);
    }
}
